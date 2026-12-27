using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using UnityEngine;
using UnitySceneManager = UnityEngine.SceneManagement.SceneManager;

namespace HpSync {
    /// <summary>
    /// Vertical lift (elevator) platform synchronization.
    ///
    /// Only lifts in the current scene whose PlayMaker FSM is "Lift Control" (City of Tears
    /// Ruins Lifts, Stag Station lifts, Mines lifts) or "Control" on "White Palace Lift"
    /// are tracked; all of them have HeroPlatformStick on the same GameObject. Scene
    /// transitions, trams and non-lift moving platforms are deliberately not touched.
    ///
    /// Solo (fewer than two players in the scene) every lift is fully local. With two or
    /// more players the scene host sends its platforms' Y positions in unreliable
    /// ElevatorFrame packets. A non-host freezes the local playmaker FSM in its neutral
    /// waiting state (Idle/Up/Down/Bot) by stripping transitions and blocking SwitchState,
    /// then drives the Transform Y towards the host position. Because the platform
    /// Transform itself moves, HeroPlatformStick (which parents the hero to the lift on
    /// collision) carries a client hero standing on the lift automatically. If host data
    /// stops for 2 seconds (or the scene loses its second player / authority changes) the
    /// transitions are restored and the lift returns to local control.
    /// </summary>
    public partial class ClientSyncEngine {
        private sealed class ElevatorBinding {
            public ulong Id;
            public Transform Transform;
            public Rigidbody2D Body;
            public PlayMakerFSM Component;
            public Fsm Fsm;
            public bool BodyFrozen;
            public bool SavedKinematic;
            public bool Frozen;
            public bool AllowNextSwitch;
            public float BaseX;
            // Companion "Control Lever" FSMs (children of Ruins lifts). While the lift is
            // frozen on a client, the lever must not get stuck waiting for a lift event
            // ("CAN HIT"/"MOVE UP"/"MOVE DOWN") that the frozen lift will never send.
            public List<Fsm> LeverFsms;
            public Dictionary<FsmState, FsmTransition[]> SavedTransitions;
            public FsmTransition[] SavedGlobalTransitions;
            // Last neutral waiting state observed on the local FSM.
            public string NeutralState;
            // Host-side sample tracking for VelocityY calculation.
            public bool HostHasSample;
            public float HostLastSampleY;
            public float HostLastSampleTime = -999f;
            // Client-side latest host target.
            public bool HasHostTarget;
            public float TargetY;
            public float TargetVelocityY;
            public float TargetReceivedTime = -999f;
            public float LastHostDataTime = -999f;
            public byte LastHostStateKind;
        }

        private enum ElevatorNeutralKind : byte {
            None = 0,
            Up = 1,
            Down = 2,
            Idle = 3,
            Bot = 4
        }

        // Matches BossHostDataTimeout: without fresh host data a frozen lift is released
        // back to its local FSM instead of staying a puppet forever.
        private const float ElevatorHostDataTimeout = 2f;
        private const float ElevatorUpdateIntervalSeconds = 0.05f;
        private const float ElevatorScanInterval = 1f;
        // Scenes without any lift are common; do not walk all PlayMakerFSMs several
        // times per second there. An incoming host frame for an unknown lift asks for a
        // faster on-demand scan (throttled by ElevatorOnDemandScanInterval).
        private const float ElevatorEmptyScanInterval = 2f;
        private const float ElevatorOnDemandScanInterval = 0.25f;
        private const float ElevatorSnapDistance = 8f;
        private const float ElevatorMaxVelocity = 30f;
        private const float ElevatorMaxPredictionAge = 0.1f;
        private const float ElevatorMaxPredictionOffset = 0.35f;
        private const float ElevatorLerpRate = 20f;
        private const int ElevatorFrameMaxEntries = 32;
        private const int ElevatorFrameByteBudget = 8000;
        // ulong Id (8) + float Y (4) + float VelocityY (4) + byte StateKind (1).
        private const int ElevatorEntryEstimateBytes = 17;

        private readonly Dictionary<ulong, ElevatorBinding> _elevatorBindings =
            new Dictionary<ulong, ElevatorBinding>();
        private readonly Dictionary<Fsm, ElevatorBinding> _elevatorFsms =
            new Dictionary<Fsm, ElevatorBinding>(ReferenceComparer<Fsm>.Instance);
        private readonly Dictionary<Fsm, ElevatorBinding> _elevatorLeverFsms =
            new Dictionary<Fsm, ElevatorBinding>(ReferenceComparer<Fsm>.Instance);
        private readonly HashSet<ulong> _elevatorSeenIds = new HashSet<ulong>();
        private readonly List<ElevatorBinding> _elevatorScratch = new List<ElevatorBinding>();

        private float _lastElevatorScanTime = -999f;
        private float _lastElevatorFrameSentTime = -999f;
        private uint _elevatorFrameSequence;
        private uint _lastElevatorFrameReceived;
        private int _diagElevatorFramesSent;
        private int _diagElevatorFramesApplied;
        private int _diagElevatorFrozen;

        private void InitializeElevatorSync() {
            _receiver.RegisterPacketHandler<ElevatorFrameData>(
                S2CPacketId.ElevatorFrame,
                OnElevatorFrameReceived
            );
        }

        private bool IsElevatorSyncEnabled() {
            return _config != null && _config.SyncElevators;
        }

        private void ClearElevatorSyncState() {
            ResetElevatorSyncState();
        }

        private void ResetElevatorSyncState() {
            try {
                foreach (ElevatorBinding binding in _elevatorBindings.Values) {
                    ReleaseElevatorBinding(binding);
                }
            } catch (Exception e) {
                LogErrorThrottled("releasing elevator sync state", e);
            }
            _elevatorBindings.Clear();
            _elevatorFsms.Clear();
            _elevatorLeverFsms.Clear();
            _elevatorSeenIds.Clear();
            _elevatorScratch.Clear();
            _lastElevatorScanTime = -999f;
            _lastElevatorFrameSentTime = -999f;
            _elevatorFrameSequence = 0;
            _lastElevatorFrameReceived = 0;
        }

        #region State names and hooks

        private static bool IsNeutralElevatorStateName(string stateName) {
            return string.Equals(stateName, "Idle", StringComparison.Ordinal) ||
                   string.Equals(stateName, "Up", StringComparison.Ordinal) ||
                   string.Equals(stateName, "Down", StringComparison.Ordinal) ||
                   string.Equals(stateName, "Bot", StringComparison.Ordinal);
        }

        private static byte ElevatorStateKindForName(string stateName) {
            if (string.Equals(stateName, "Up", StringComparison.Ordinal)) {
                return (byte)ElevatorNeutralKind.Up;
            }
            if (string.Equals(stateName, "Down", StringComparison.Ordinal)) {
                return (byte)ElevatorNeutralKind.Down;
            }
            if (string.Equals(stateName, "Idle", StringComparison.Ordinal)) {
                return (byte)ElevatorNeutralKind.Idle;
            }
            if (string.Equals(stateName, "Bot", StringComparison.Ordinal)) {
                return (byte)ElevatorNeutralKind.Bot;
            }
            return (byte)ElevatorNeutralKind.None;
        }

        private static string ElevatorStateNameForKind(byte kind) {
            if (kind == (byte)ElevatorNeutralKind.Up) {
                return "Up";
            }
            if (kind == (byte)ElevatorNeutralKind.Down) {
                return "Down";
            }
            if (kind == (byte)ElevatorNeutralKind.Idle) {
                return "Idle";
            }
            if (kind == (byte)ElevatorNeutralKind.Bot) {
                return "Bot";
            }
            return null;
        }

        private static string GetElevatorStateName(ElevatorBinding binding) {
            if (binding == null || binding.Fsm == null) {
                return string.Empty;
            }
            try {
                return binding.Fsm.ActiveStateName ?? string.Empty;
            } catch (Exception) {
                return string.Empty;
            }
        }

        private static bool HasElevatorState(Fsm fsm, string stateName) {
            if (fsm == null || string.IsNullOrEmpty(stateName)) {
                return false;
            }
            try {
                return fsm.GetState(stateName) != null;
            } catch (Exception) {
                return false;
            }
        }

        private static bool IsElevatorHostDataFresh(float receivedTime, float now) {
            return receivedTime > -999f && now - receivedTime <= ElevatorHostDataTimeout;
        }

        /// <summary>
        /// Called from the shared FSM state-enter hook. Remembers the last neutral waiting
        /// state so a lift caught mid-move can be returned to a valid waiting state.
        /// </summary>
        private void ObserveElevatorFsmState(FsmState state) {
            if (state == null || _elevatorFsms.Count == 0) {
                return;
            }
            Fsm fsm = state.Fsm;
            if (fsm == null) {
                return;
            }
            ElevatorBinding binding;
            if (!_elevatorFsms.TryGetValue(fsm, out binding) || binding == null) {
                return;
            }
            string name = state.Name;
            if (IsNeutralElevatorStateName(name)) {
                binding.NeutralState = name;
            }
        }

        /// <summary>
        /// Called from the shared FSM SwitchState hook. While a lift is frozen as a client
        /// puppet, local transitions are blocked; ForceElevatorState opens exactly one call.
        /// </summary>
        private bool IsElevatorFsmSwitchBlocked(Fsm self, FsmState toState) {
            if (self == null || _elevatorFsms.Count == 0 || !IsElevatorSyncEnabled()) {
                return false;
            }
            ElevatorBinding binding;
            if (_elevatorFsms.TryGetValue(self, out binding) && binding != null) {
                if (!binding.Frozen) {
                    return false;
                }
                if (binding.AllowNextSwitch) {
                    binding.AllowNextSwitch = false;
                    return false;
                }
                return true;
            }
            // The Ruins lift lever ("Control Lever" FSM on a child of the lift) sends
            // CONTROL UP/DOWN to the lift and then waits in "Wait For Lift Move" until
            // the lift sends CAN HIT/MOVE UP/MOVE DOWN. A frozen client lift never sends
            // those events, so block the lever while it is in its idle state and let it
            // work normally again once the lift is released.
            if (_elevatorLeverFsms.TryGetValue(self, out binding) && binding != null && binding.Frozen) {
                try {
                    if (!string.Equals(self.ActiveStateName, "Idle", StringComparison.Ordinal)) {
                        return false;
                    }
                    try {
                        RequestLiftCall(self, toState);
                    } catch (Exception e) {
                        LogErrorThrottled("requesting lift call", e);
                    }
                    return true;
                } catch (Exception) {
                    return false;
                }
            }
            return false;
        }

        #endregion

        #region Binding discovery

        private void UpdateElevatorTracking(float now) {
            float interval = _elevatorBindings.Count == 0 ? ElevatorEmptyScanInterval : ElevatorScanInterval;
            if (now - _lastElevatorScanTime >= interval) {
                ScanElevators(now);
            }
        }

        private void RequestElevatorScan(float now) {
            if (now - _lastElevatorScanTime >= ElevatorOnDemandScanInterval) {
                ScanElevators(now);
            }
        }

        /// <summary>
        /// True for the vanilla vertical lifts: "Lift Control" (Ruins / Stag / Mines lifts)
        /// or "Control" on "White Palace Lift", always with HeroPlatformStick on the same
        /// object. Trams ("Tram Control"), inter-scene elevators and non-lift platforms do
        /// not match.
        /// </summary>
        private static bool IsElevatorFsmCandidate(PlayMakerFSM component, GameObject go) {
            if (component == null || go == null) {
                return false;
            }
            string fsmName = GetBossFsmComponentName(component);
            if (string.IsNullOrEmpty(fsmName)) {
                return false;
            }
            bool lift = string.Equals(fsmName, "Lift Control", StringComparison.Ordinal);
            bool whitePalace = string.Equals(fsmName, "Control", StringComparison.Ordinal) &&
                string.Equals(go.name, "White Palace Lift", StringComparison.Ordinal);
            if (!lift && !whitePalace) {
                return false;
            }
            try {
                return go.GetComponent<HeroPlatformStick>() != null;
            } catch (Exception) {
                return false;
            }
        }

        private void ScanElevators(float now) {
            _lastElevatorScanTime = now;
            _elevatorSeenIds.Clear();
            bool completed = false;
            try {
                UnityEngine.SceneManagement.Scene scene = UnitySceneManager.GetActiveScene();
                string sceneName = scene.name ?? string.Empty;
                if (string.IsNullOrEmpty(sceneName)) {
                    sceneName = _lastSceneName ?? string.Empty;
                }
                GameObject[] roots = scene.GetRootGameObjects();
                // Every synced lift has HeroPlatformStick; most scenes have none, so avoid
                // enumerating thousands of PlayMakerFSMs there.
                List<PlayMakerFSM> components = new List<PlayMakerFSM>();
                HeroPlatformStick[] sticks = UnityEngine.Object.FindObjectsOfType<HeroPlatformStick>();
                for (int s = 0; s < sticks.Length; s++) {
                    components.AddRange(sticks[s].GetComponents<PlayMakerFSM>());
                }
                {
                    for (int i = 0; i < components.Count; i++) {
                        PlayMakerFSM component = components[i];
                        if (component == null) {
                            continue;
                        }
                        GameObject go = component.gameObject;
                        if (go == null || !go.activeInHierarchy) {
                            continue;
                        }
                        if (go.scene.handle != scene.handle) {
                            continue;
                        }
                        if (!IsElevatorFsmCandidate(component, go)) {
                            continue;
                        }
                        Transform transform = go.transform;
                        Fsm fsm = null;
                        try {
                            fsm = component.Fsm;
                        } catch (Exception) {
                            fsm = null;
                        }
                        if (transform == null || fsm == null) {
                            continue;
                        }
                        string path = BuildEntityPath(transform, roots);
                        ulong id = ComputeEntityId(sceneName, path);
                        if (id == 0 || _elevatorSeenIds.Contains(id)) {
                            continue;
                        }
                        ElevatorBinding existing;
                        if (_elevatorBindings.TryGetValue(id, out existing) && existing != null) {
                            if (object.ReferenceEquals(existing.Component, component) &&
                                object.ReferenceEquals(existing.Fsm, fsm) &&
                                object.ReferenceEquals(existing.Transform, transform)) {
                                _elevatorSeenIds.Add(id);
                                if (!existing.Frozen) {
                                    string current = GetElevatorStateName(existing);
                                    if (IsNeutralElevatorStateName(current)) {
                                        existing.NeutralState = current;
                                    }
                                }
                                RegisterElevatorLeverFsms(existing);
                                continue;
                            }
                            RemoveElevatorBinding(existing);
                        }
                        ElevatorBinding binding = new ElevatorBinding();
                        binding.Id = id;
                        binding.Transform = transform;
                        binding.Component = component;
                        binding.Fsm = fsm;
                        try {
                            binding.Body = go.GetComponent<Rigidbody2D>();
                        } catch (Exception) {
                            binding.Body = null;
                        }
                        try {
                            Vector3 initialPosition = transform.position;
                            binding.BaseX = initialPosition.x;
                        } catch (Exception) {
                            binding.BaseX = 0f;
                        }
                        string initialState = GetElevatorStateName(binding);
                        if (IsNeutralElevatorStateName(initialState)) {
                            binding.NeutralState = initialState;
                        }
                        _elevatorBindings[id] = binding;
                        _elevatorFsms[fsm] = binding;
                        _elevatorSeenIds.Add(id);
                        RegisterElevatorLeverFsms(binding);
                    }
                }
                // Some scenes keep the Ruins lift lever outside the lift hierarchy. If
                // there is only one lift in the scene, associate every scene "Control
                // Lever" FSM with it.
                if (_elevatorBindings.Count == 1) {
                    ElevatorBinding sole = null;
                    foreach (ElevatorBinding candidate in _elevatorBindings.Values) {
                        sole = candidate;
                        break;
                    }
                    // Only while no lever is known yet: this search is expensive.
                    if (sole != null && sole.LeverFsms == null) {
                        PlayMakerFSM[] all = UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>();
                        for (int i = 0; i < all.Length; i++) {
                            PlayMakerFSM component = all[i];
                            if (component == null) {
                                continue;
                            }
                            GameObject go = component.gameObject;
                            if (go == null || go.scene.handle != scene.handle) {
                                continue;
                            }
                            if (!string.Equals(GetBossFsmComponentName(component), "Control Lever", StringComparison.Ordinal)) {
                                continue;
                            }
                            Fsm leverFsm = null;
                            try {
                                leverFsm = component.Fsm;
                            } catch (Exception) {
                                leverFsm = null;
                            }
                            if (leverFsm != null) {
                                RegisterElevatorLeverFsm(sole, leverFsm);
                            }
                        }
                    }
                }
                completed = true;
            } catch (Exception e) {
                LogErrorThrottled("scanning scene elevators", e);
            }
            if (!completed) {
                return;
            }
            _elevatorScratch.Clear();
            foreach (KeyValuePair<ulong, ElevatorBinding> pair in _elevatorBindings) {
                if (!_elevatorSeenIds.Contains(pair.Key)) {
                    _elevatorScratch.Add(pair.Value);
                }
            }
            for (int i = 0; i < _elevatorScratch.Count; i++) {
                ElevatorBinding gone = _elevatorScratch[i];
                if (gone != null) {
                    RemoveElevatorBinding(gone);
                }
            }
            _elevatorScratch.Clear();
        }

        private void RegisterElevatorLeverFsms(ElevatorBinding binding) {
            if (binding == null || binding.Transform == null) {
                return;
            }
            PlayMakerFSM[] childComponents = null;
            try {
                childComponents = binding.Transform.GetComponentsInChildren<PlayMakerFSM>(true);
            } catch (Exception) {
                childComponents = null;
            }
            if (childComponents == null) {
                return;
            }
            for (int i = 0; i < childComponents.Length; i++) {
                PlayMakerFSM component = childComponents[i];
                if (component == null) {
                    continue;
                }
                if (!string.Equals(GetBossFsmComponentName(component), "Control Lever", StringComparison.Ordinal)) {
                    continue;
                }
                Fsm fsm = null;
                try {
                    fsm = component.Fsm;
                } catch (Exception) {
                    fsm = null;
                }
                if (fsm != null) {
                    RegisterElevatorLeverFsm(binding, fsm);
                }
            }
        }

        private void RegisterElevatorLeverFsm(ElevatorBinding binding, Fsm leverFsm) {
            if (binding == null || leverFsm == null) {
                return;
            }
            if (binding.LeverFsms == null) {
                binding.LeverFsms = new List<Fsm>();
            }
            for (int i = 0; i < binding.LeverFsms.Count; i++) {
                if (object.ReferenceEquals(binding.LeverFsms[i], leverFsm)) {
                    return;
                }
            }
            binding.LeverFsms.Add(leverFsm);
            _elevatorLeverFsms[leverFsm] = binding;
        }

        #endregion

        #region Freeze and release

        private bool FreezeElevatorFsmTransitions(ElevatorBinding binding) {
            if (binding == null || binding.Fsm == null || binding.Frozen) {
                return false;
            }
            Fsm fsm = binding.Fsm;
            Dictionary<FsmState, FsmTransition[]> saved =
                new Dictionary<FsmState, FsmTransition[]>(ReferenceComparer<FsmState>.Instance);
            try {
                FsmState[] states = fsm.States;
                if (states != null) {
                    for (int i = 0; i < states.Length; i++) {
                        FsmState state = states[i];
                        if (state == null || saved.ContainsKey(state)) {
                            continue;
                        }
                        saved[state] = state.Transitions;
                        state.Transitions = new FsmTransition[0];
                    }
                }
                binding.SavedGlobalTransitions = fsm.GlobalTransitions;
                fsm.GlobalTransitions = new FsmTransition[0];
                binding.SavedTransitions = saved;
                binding.Frozen = true;
                return true;
            } catch (Exception e) {
                LogErrorThrottled("freezing elevator FSM transitions", e);
                try {
                    foreach (KeyValuePair<FsmState, FsmTransition[]> pair in saved) {
                        if (pair.Key != null) {
                            pair.Key.Transitions = pair.Value;
                        }
                    }
                    if (binding.SavedGlobalTransitions != null) {
                        fsm.GlobalTransitions = binding.SavedGlobalTransitions;
                    }
                } catch (Exception) {
                    // Best effort rollback.
                }
                binding.SavedTransitions = null;
                binding.SavedGlobalTransitions = null;
                binding.Frozen = false;
                return false;
            }
        }

        private void RestoreElevatorFsmTransitions(ElevatorBinding binding) {
            if (binding == null || !binding.Frozen) {
                return;
            }
            try {
                Fsm fsm = binding.Fsm;
                if (fsm != null) {
                    if (binding.SavedTransitions != null) {
                        foreach (KeyValuePair<FsmState, FsmTransition[]> pair in binding.SavedTransitions) {
                            if (pair.Key != null) {
                                pair.Key.Transitions = pair.Value;
                            }
                        }
                    }
                    if (binding.SavedGlobalTransitions != null) {
                        fsm.GlobalTransitions = binding.SavedGlobalTransitions;
                    }
                }
            } catch (Exception) {
                // Restoring is best-effort during scene teardown or object destruction.
            }
            binding.SavedTransitions = null;
            binding.SavedGlobalTransitions = null;
            binding.Frozen = false;
            binding.AllowNextSwitch = false;
        }

        private bool ForceElevatorState(ElevatorBinding binding, string stateName) {
            if (binding == null || binding.Fsm == null || string.IsNullOrEmpty(stateName)) {
                return false;
            }
            Fsm fsm = binding.Fsm;
            FsmState state;
            try {
                state = fsm.GetState(stateName);
            } catch (Exception) {
                state = null;
            }
            if (state == null) {
                return false;
            }
            binding.AllowNextSwitch = true;
            try {
                fsm.SetState(stateName);
                return true;
            } catch (Exception e) {
                LogErrorThrottled("forcing elevator FSM state", e);
                return false;
            } finally {
                binding.AllowNextSwitch = false;
            }
        }

        private void FreezeElevatorBody(ElevatorBinding binding) {
            if (binding == null || binding.Body == null || binding.BodyFrozen) {
                return;
            }
            try {
                binding.SavedKinematic = binding.Body.isKinematic;
                binding.Body.isKinematic = true;
                binding.Body.velocity = Vector2.zero;
                binding.BodyFrozen = true;
            } catch (Exception e) {
                LogErrorThrottled("freezing elevator Rigidbody2D", e);
            }
        }

        private void UnfreezeElevatorBody(ElevatorBinding binding) {
            if (binding == null) {
                return;
            }
            if (binding.BodyFrozen && binding.Body != null) {
                try {
                    binding.Body.isKinematic = binding.SavedKinematic;
                } catch (Exception) {
                    // The lift may already be destroyed during a scene change.
                }
            }
            binding.BodyFrozen = false;
        }

        private void KeepElevatorBodyFrozen(ElevatorBinding binding) {
            if (binding == null || binding.Body == null || !binding.BodyFrozen) {
                return;
            }
            try {
                if (!binding.Body.isKinematic) {
                    binding.Body.isKinematic = true;
                }
                binding.Body.velocity = Vector2.zero;
            } catch (Exception) {
                // Ignore a body destroyed with the lift.
            }
        }

        private static string ResolveFallbackElevatorState(ElevatorBinding binding) {
            if (binding == null || binding.Fsm == null) {
                return null;
            }
            Fsm fsm = binding.Fsm;
            if (IsNeutralElevatorStateName(binding.NeutralState) &&
                HasElevatorState(fsm, binding.NeutralState)) {
                return binding.NeutralState;
            }
            if (HasElevatorState(fsm, "Idle")) {
                return "Idle";
            }
            if (HasElevatorState(fsm, "Bot")) {
                return "Bot";
            }
            if (HasElevatorState(fsm, "Up")) {
                return "Up";
            }
            if (HasElevatorState(fsm, "Down")) {
                return "Down";
            }
            return null;
        }

        private static void StopElevatorTweens(ElevatorBinding binding) {
            if (binding == null || binding.Transform == null) {
                return;
            }
            try {
                iTween.Stop(binding.Transform.gameObject);
            } catch (Exception) {
                // iTween is optional; the per-frame transform drive still works without it.
            }
        }

        /// <summary>
        /// Takes control of a local lift: strips outgoing transitions (and global
        /// transitions), switches to a neutral waiting state if needed and freezes the
        /// Rigidbody2D. Returns false while the local FSM is still in a startup/transient
        /// state and no valid neutral state is known yet; the caller retries later.
        /// </summary>
        private bool TryFreezeElevator(ElevatorBinding binding) {
            if (binding == null || binding.Frozen || binding.Fsm == null || binding.Transform == null) {
                return false;
            }
            Fsm fsm = binding.Fsm;
            string current = GetElevatorStateName(binding);
            bool currentNeutral = IsNeutralElevatorStateName(current) && HasElevatorState(fsm, current);
            bool knownNeutral = IsNeutralElevatorStateName(binding.NeutralState) &&
                HasElevatorState(fsm, binding.NeutralState);
            if (!currentNeutral && !knownNeutral) {
                // The local lift FSM is still in its startup sequence (Pause/Init/...).
                // Forcing a neutral state now would skip SetParent and variable setup
                // actions; wait until the local lift reaches a waiting state once.
                return false;
            }
            string target = null;
            string hostNeutral = ElevatorStateNameForKind(binding.LastHostStateKind);
            if (!string.IsNullOrEmpty(hostNeutral) && HasElevatorState(fsm, hostNeutral)) {
                target = hostNeutral;
            } else if (currentNeutral) {
                target = current;
            } else {
                target = binding.NeutralState;
            }
            if (string.IsNullOrEmpty(target)) {
                return false;
            }
            if (!FreezeElevatorFsmTransitions(binding)) {
                return false;
            }
            // Mines/Stag lifts use iTweenMoveBy in Bob / Reached Top / Reached Bot and
            // the Ruins lift uses iTweenShakePosition in Swerve states. Stop any tween
            // still running on the lift before forcing the neutral state, otherwise it
            // would keep rewriting Transform.position while the client follows the host.
            StopElevatorTweens(binding);
            if (!string.Equals(current, target, StringComparison.Ordinal)) {
                if (!ForceElevatorState(binding, target)) {
                    RestoreElevatorFsmTransitions(binding);
                    return false;
                }
            }
            binding.NeutralState = target;
            FreezeElevatorBody(binding);
            _diagElevatorFrozen++;
            return true;
        }

        /// <summary>
        /// Releases a binding back to local FSM control. The binding itself stays tracked
        /// so a later host frame can freeze it again.
        /// </summary>
        private void ReleaseElevatorBinding(ElevatorBinding binding) {
            if (binding == null) {
                return;
            }
            if (binding.Frozen) {
                string current = GetElevatorStateName(binding);
                RestoreElevatorFsmTransitions(binding);
                if (!IsNeutralElevatorStateName(current)) {
                    // Should not normally happen (freeze only succeeds in a neutral state),
                    // but never resume local AI from the middle of a moving state.
                    string fallback = ResolveFallbackElevatorState(binding);
                    if (!string.IsNullOrEmpty(fallback) && binding.Fsm != null) {
                        try {
                            binding.Fsm.SetState(fallback);
                        } catch (Exception) {
                            // Best effort.
                        }
                    }
                }
            }
            UnfreezeElevatorBody(binding);
            binding.Frozen = false;
            binding.AllowNextSwitch = false;
            binding.HasHostTarget = false;
            binding.TargetVelocityY = 0f;
            binding.TargetReceivedTime = -999f;
            binding.LastHostDataTime = -999f;
            binding.LastHostStateKind = 0;
            binding.HostHasSample = false;
            binding.HostLastSampleY = 0f;
            binding.HostLastSampleTime = -999f;
        }

        private void RemoveElevatorBinding(ElevatorBinding binding) {
            if (binding == null) {
                return;
            }
            _elevatorBindings.Remove(binding.Id);
            ReleaseElevatorBinding(binding);
            if (binding.Fsm != null) {
                ElevatorBinding mapped;
                if (_elevatorFsms.TryGetValue(binding.Fsm, out mapped) &&
                    object.ReferenceEquals(mapped, binding)) {
                    _elevatorFsms.Remove(binding.Fsm);
                }
            }
            if (binding.LeverFsms != null) {
                for (int i = 0; i < binding.LeverFsms.Count; i++) {
                    Fsm leverFsm = binding.LeverFsms[i];
                    if (leverFsm == null) {
                        continue;
                    }
                    ElevatorBinding mappedLever;
                    if (_elevatorLeverFsms.TryGetValue(leverFsm, out mappedLever) &&
                        object.ReferenceEquals(mappedLever, binding)) {
                        _elevatorLeverFsms.Remove(leverFsm);
                    }
                }
                binding.LeverFsms.Clear();
            }
        }

        /// <summary>
        /// Immediately returns every frozen lift to local FSM control. Used when the
        /// connection or scene authority is lost mid-session, so a client cannot stay
        /// stuck with stripped transitions and no host to follow.
        /// </summary>
        private void ReleaseAllFrozenElevators() {
            if (_elevatorBindings.Count == 0) {
                return;
            }
            try {
                _elevatorScratch.Clear();
                foreach (ElevatorBinding binding in _elevatorBindings.Values) {
                    if (binding != null && binding.Frozen) {
                        _elevatorScratch.Add(binding);
                    }
                }
                for (int i = 0; i < _elevatorScratch.Count; i++) {
                    ReleaseElevatorBinding(_elevatorScratch[i]);
                }
                _elevatorScratch.Clear();
            } catch (Exception e) {
                LogErrorThrottled("releasing frozen elevators", e);
            }
        }

        private static void SnapElevatorToTarget(ElevatorBinding binding, float y) {
            if (binding == null || binding.Transform == null) {
                return;
            }
            Vector3 position = binding.Transform.position;
            // Undo any small leftover X offset from an interrupted shake tween: the
            // lifts are strictly vertical.
            position.x = binding.BaseX;
            position.y = y;
            binding.Transform.position = position;
        }

        private void ApplyElevatorHostState(ElevatorBinding binding, byte stateKind) {
            if (binding == null || binding.Fsm == null || !binding.Frozen) {
                return;
            }
            string stateName = ElevatorStateNameForKind(stateKind);
            if (string.IsNullOrEmpty(stateName) || !HasElevatorState(binding.Fsm, stateName)) {
                return;
            }
            string current = GetElevatorStateName(binding);
            if (string.Equals(current, stateName, StringComparison.Ordinal)) {
                binding.NeutralState = stateName;
                return;
            }
            if (ForceElevatorState(binding, stateName)) {
                binding.NeutralState = stateName;
            }
        }

        #endregion

        #region Host side

        private void HostElevatorTick(float now) {
            if (!IsElevatorSyncEnabled()) {
                if (_elevatorBindings.Count > 0 || _elevatorFsms.Count > 0) {
                    ResetElevatorSyncState();
                }
                return;
            }
            if (!_hostKnown || !_isHost || _sender == null) {
                return;
            }
            // Solo lifts are fully local: no frames are sent until a second player joins.
            if (_sceneMemberCount <= 1) {
                return;
            }
            UpdateElevatorTracking(now);
            if (now - _lastElevatorFrameSentTime < ElevatorUpdateIntervalSeconds) {
                return;
            }
            _lastElevatorFrameSentTime = now;
            if (_elevatorBindings.Count == 0) {
                return;
            }

            ElevatorFrameData frame = new ElevatorFrameData();
            frame.SceneName = TruncateUtf8(_lastSceneName ?? string.Empty, 128);
            frame.SenderId = 0;
            _elevatorFrameSequence++;
            if (_elevatorFrameSequence == 0) {
                _elevatorFrameSequence = 1;
            }
            frame.Sequence = _elevatorFrameSequence;
            int frameBytes = 64 + EstimateUtf8Bytes(frame.SceneName);
            foreach (ElevatorBinding binding in _elevatorBindings.Values) {
                if (binding == null || binding.Transform == null || binding.Fsm == null) {
                    continue;
                }
                if (frame.Elevators.Count >= ElevatorFrameMaxEntries ||
                    frameBytes + ElevatorEntryEstimateBytes > ElevatorFrameByteBudget) {
                    break;
                }
                Vector3 position = binding.Transform.position;
                float y = position.y;
                if (float.IsNaN(y) || float.IsInfinity(y)) {
                    continue;
                }
                float velocityY = 0f;
                float dt = now - binding.HostLastSampleTime;
                if (binding.HostHasSample && dt > 0.0005f) {
                    float delta = y - binding.HostLastSampleY;
                    if (delta > 0.01f || delta < -0.01f) {
                        velocityY = delta / dt;
                        if (velocityY > ElevatorMaxVelocity) {
                            velocityY = ElevatorMaxVelocity;
                        } else if (velocityY < -ElevatorMaxVelocity) {
                            velocityY = -ElevatorMaxVelocity;
                        }
                    }
                }
                binding.HostLastSampleY = y;
                binding.HostLastSampleTime = now;
                binding.HostHasSample = true;

                ElevatorTransformEntry entry = new ElevatorTransformEntry();
                entry.Id = binding.Id;
                entry.Y = y;
                entry.VelocityY = velocityY;
                entry.StateKind = ElevatorStateKindForName(GetElevatorStateName(binding));
                frame.Elevators.Add(entry);
                frameBytes += ElevatorEntryEstimateBytes;
            }
            if (frame.Elevators.Count == 0) {
                return;
            }
            try {
                _sender.SendSingleData(C2SPacketId.ElevatorFrame, frame);
                _diagElevatorFramesSent++;
            } catch (Exception e) {
                LogErrorThrottled("sending elevator frame", e);
            }
        }

        #endregion

        #region Client side

        private void OnElevatorFrameReceived(ElevatorFrameData data) {
            try {
                if (data == null || !IsElevatorSyncEnabled() || !IsNetworkReady()) {
                    return;
                }
                if (!_hostKnown || _isHost || data.SenderId != _hostId) {
                    return;
                }
                if (string.IsNullOrEmpty(data.SceneName) ||
                    !string.Equals(data.SceneName, _lastSceneName, StringComparison.Ordinal)) {
                    return;
                }
                if (_sceneMemberCount <= 1) {
                    return;
                }
                if (data.Sequence == 0) {
                    return;
                }
                if (_lastElevatorFrameReceived != 0 &&
                    unchecked((int)(data.Sequence - _lastElevatorFrameReceived)) <= 0) {
                    return;
                }
                _lastElevatorFrameReceived = data.Sequence;

                List<ElevatorTransformEntry> entries = data.Elevators;
                if (entries == null) {
                    return;
                }
                float now = Time.unscaledTime;
                bool requestedScan = false;
                for (int i = 0; i < entries.Count; i++) {
                    ElevatorTransformEntry entry = entries[i];
                    if (entry.Id == 0) {
                        continue;
                    }
                    if (float.IsNaN(entry.Y) || float.IsInfinity(entry.Y)) {
                        continue;
                    }
                    ElevatorBinding binding;
                    if (!_elevatorBindings.TryGetValue(entry.Id, out binding) || binding == null ||
                        binding.Transform == null || binding.Fsm == null) {
                        if (!requestedScan) {
                            requestedScan = true;
                            RequestElevatorScan(now);
                        }
                        if (!_elevatorBindings.TryGetValue(entry.Id, out binding) || binding == null ||
                            binding.Transform == null || binding.Fsm == null) {
                            continue;
                        }
                    }
                    float velocity = entry.VelocityY;
                    if (float.IsNaN(velocity) || float.IsInfinity(velocity)) {
                        velocity = 0f;
                    } else if (velocity > ElevatorMaxVelocity) {
                        velocity = ElevatorMaxVelocity;
                    } else if (velocity < -ElevatorMaxVelocity) {
                        velocity = -ElevatorMaxVelocity;
                    }
                    binding.HasHostTarget = true;
                    binding.TargetY = entry.Y;
                    binding.TargetVelocityY = velocity;
                    binding.TargetReceivedTime = now;
                    binding.LastHostDataTime = now;
                    binding.LastHostStateKind = entry.StateKind;
                    if (!binding.Frozen) {
                        if (TryFreezeElevator(binding)) {
                            SnapElevatorToTarget(binding, entry.Y);
                        }
                    } else {
                        ApplyElevatorHostState(binding, entry.StateKind);
                    }
                }
                _diagElevatorFramesApplied++;
            } catch (Exception e) {
                LogErrorThrottled("applying elevator frame", e);
            }
        }

        private void ClientElevatorTick() {
            if (!IsElevatorSyncEnabled()) {
                if (_elevatorBindings.Count > 0 || _elevatorFsms.Count > 0) {
                    ResetElevatorSyncState();
                }
                return;
            }
            if (!_hostKnown || _isHost) {
                return;
            }
            float now = Time.unscaledTime;
            if (_sceneMemberCount <= 1) {
                // Solo: release anything still frozen back to local control.
                ReleaseAllFrozenElevators();
                return;
            }
            UpdateElevatorTracking(now);

            float dt = Time.unscaledDeltaTime;
            float factor = 1f;
            if (dt > 0f) {
                factor = 1f - Mathf.Exp(-ElevatorLerpRate * dt);
                if (factor < 0f) {
                    factor = 0f;
                } else if (factor > 1f) {
                    factor = 1f;
                }
            }

            _elevatorScratch.Clear();
            foreach (ElevatorBinding binding in _elevatorBindings.Values) {
                if (binding == null) {
                    continue;
                }
                if (!binding.Frozen) {
                    // Retry a freeze that was deferred while the local FSM was still
                    // starting up or the host lift was mid-travel.
                    if (binding.HasHostTarget && binding.Transform != null &&
                        IsElevatorHostDataFresh(binding.TargetReceivedTime, now)) {
                        if (TryFreezeElevator(binding)) {
                            SnapElevatorToTarget(binding, binding.TargetY);
                        }
                    }
                    continue;
                }
                if (binding.Transform == null || binding.Fsm == null ||
                    !binding.HasHostTarget ||
                    !IsElevatorHostDataFresh(binding.TargetReceivedTime, now)) {
                    _elevatorScratch.Add(binding);
                    continue;
                }
                KeepElevatorBodyFrozen(binding);

                float age = now - binding.TargetReceivedTime;
                if (age < 0f) {
                    age = 0f;
                } else if (age > ElevatorMaxPredictionAge) {
                    age = ElevatorMaxPredictionAge;
                }
                float offset = binding.TargetVelocityY * age;
                if (offset > ElevatorMaxPredictionOffset) {
                    offset = ElevatorMaxPredictionOffset;
                } else if (offset < -ElevatorMaxPredictionOffset) {
                    offset = -ElevatorMaxPredictionOffset;
                }
                float targetY = binding.TargetY + offset;
                Vector3 position = binding.Transform.position;
                float diff = targetY - position.y;
                if (diff > ElevatorSnapDistance || diff < -ElevatorSnapDistance) {
                    position.y = targetY;
                } else {
                    position.y = position.y + diff * factor;
                }
                binding.Transform.position = position;
            }
            if (_elevatorScratch.Count > 0) {
                for (int i = 0; i < _elevatorScratch.Count; i++) {
                    ElevatorBinding binding = _elevatorScratch[i];
                    if (binding != null) {
                        ReleaseElevatorBinding(binding);
                    }
                }
                _elevatorScratch.Clear();
            }
        }

        #endregion

        #region Diagnostics

        private string GetElevatorDiagSuffix() {
            int frozen = 0;
            foreach (ElevatorBinding binding in _elevatorBindings.Values) {
                if (binding != null && binding.Frozen) {
                    frozen++;
                }
            }
            return ", elevators=" + _elevatorBindings.Count +
                   ", elevFrozen=" + frozen +
                   ", elevFramesSent=" + _diagElevatorFramesSent +
                   ", elevFramesApplied=" + _diagElevatorFramesApplied +
                   ", elevFreezes=" + _diagElevatorFrozen;
        }

        #endregion
    }
}
