using System;
using System.Collections.Generic;
using Hkmp.Networking.Packet;
using HutongGames.PlayMaker;
using UnityEngine;
using UnitySceneManager = UnityEngine.SceneManagement.SceneManager;

namespace HpSync {
    /// <summary>
    /// Boss encounter coordination shared by all clients:
    ///  - Mantis Lords: any player who challenges the throne starts the fight for everyone
    ///    in the arena; the scene host is the authority and reports the start to the server;
    ///  - the server keeps an authoritative scene lock and participant list so these survive
    ///    host changes, player deaths and respawns;
    ///  - players entering a scene with an active encounter are started automatically if the
    ///    start state is still idle (normally task 2's transition lock prevents late entry);
    ///  - a completed encounter is reported by the host and rewarded to every participant,
    ///    including players who died and are no longer in the arena (task 3).
    /// </summary>
    public partial class ClientSyncEngine {
        private const string MantisBossScene = "Fungus2_15_boss";
        private const string MantisBossKey = "mantis_lords";
        // Room that hosts the arena when "*_boss" is loaded additively.
        private const string MantisRoomScene = "Fungus2_15";
        private const string MantisChallengeEvent = "MLORD CHALLENGE";
        private const byte MantisRewardKind = 1;

        // Server-authoritative encounter state, keyed by scene name. _lockedScenes is the
        // fast lookup used by scene-transition hooks.
        private readonly Dictionary<string, EncounterStateData> _encounterStates =
            new Dictionary<string, EncounterStateData>(StringComparer.Ordinal);
        private readonly HashSet<string> _lockedScenes = new HashSet<string>(StringComparer.Ordinal);

        // Cached Mantis Lords FSMs for the active scene.
        private Fsm _mantisBattleControlFsm;
        private Fsm _mantisThroneMainFsm;
        private string _mantisFsmScene = string.Empty;
        private bool _mantisFsmsSearched;
        private float _nextMantisFsmSearchTime = -999f;

        // Local request/status bookkeeping.
        private string _hostEncounterScene = string.Empty;
        private bool _hostEncounterActiveSent;
        private bool _hostEncounterClearedSent;
        private float _lastHostEncounterSendTime = -999f;
        private string _pendingEncounterRequestScene = string.Empty;
        private float _lastEncounterRequestTime = -999f;
        private float _lastLockedSceneLogTime = -999f;
        private readonly HashSet<uint> _appliedRewardVersions = new HashSet<uint>();

        private void InitializeEncounterSync() {
            _receiver.RegisterPacketHandler<EncounterStartRequestData>(
                S2CPacketId.EncounterStartRequest,
                OnEncounterStartRequestReceived
            );
            _receiver.RegisterPacketHandler<EncounterStateData>(
                S2CPacketId.EncounterState,
                OnEncounterStateReceived
            );
            _receiver.RegisterPacketHandler<EncounterRewardData>(
                S2CPacketId.EncounterReward,
                OnEncounterRewardReceived
            );

            // Task 2: while a boss encounter is active, prevent other players from entering
            // its scene. TransitionPoint.OnTriggerEnter2D is hooked BEFORE TransitionPoint
            // sets activated=true, so when the lock is released while a player is still
            // standing on the door, OnTriggerStay2D retries and lets them through.
            On.TransitionPoint.OnTriggerEnter2D += OnTransitionPointTriggerEnter2D;
            // GameManager transitions are deliberately not blocked: respawns and dream
            // warps use them, and cancelling those leaves the game stuck on a black screen.
        }

        private void OnTransitionPointTriggerEnter2D(
            On.TransitionPoint.orig_OnTriggerEnter2D orig,
            TransitionPoint self,
            Collider2D movingObj
        ) {
            try {
                if (self != null && IsSceneLocked(self.targetScene)) {
                    LogBlockedLockedScene(self.targetScene);
                    return;
                }
            } catch (Exception e) {
                LogErrorThrottled("checking locked transition point", e);
            }
            if (orig != null) {
                orig(self, movingObj);
            }
        }

        private void LogBlockedLockedScene(string sceneName) {
            float now;
            try {
                now = Time.unscaledTime;
            } catch (Exception) {
                now = _lastLockedSceneLogTime + 2f;
            }
            if (now - _lastLockedSceneLogTime < 1.5f) {
                return;
            }
            _lastLockedSceneLogTime = now;
            try {
                _log.Info("[HpSync] Blocked entry into boss scene while its encounter is active: " +
                          NormalizeEncounterSceneName(sceneName));
            } catch (Exception) {
            }
        }

        /// <summary>
        /// Clears per-scene runtime resources. Server-authoritative locks and encounter data
        /// are intentionally kept: a player may leave and later approach a still-locked boss
        /// scene, and that lock has to remain effective.
        /// </summary>
        private void ClearEncounterSceneState() {
            _mantisBattleControlFsm = null;
            _mantisThroneMainFsm = null;
            _mantisFsmScene = string.Empty;
            _mantisFsmsSearched = false;
            _nextMantisFsmSearchTime = -999f;
            _hostEncounterScene = string.Empty;
            _hostEncounterActiveSent = false;
            _hostEncounterClearedSent = false;
            _lastHostEncounterSendTime = -999f;
            _pendingEncounterRequestScene = string.Empty;
            _lastEncounterRequestTime = -999f;
            _lastLockedSceneLogTime = -999f;
        }

        private void ClearEncounterNetworkState() {
            _encounterStates.Clear();
            _lockedScenes.Clear();
            _appliedRewardVersions.Clear();
            _hostEncounterScene = string.Empty;
            _hostEncounterActiveSent = false;
            _hostEncounterClearedSent = false;
            _lastHostEncounterSendTime = -999f;
            _pendingEncounterRequestScene = string.Empty;
            _lastEncounterRequestTime = -999f;
        }

        private bool IsSceneLocked(string sceneName) {
            string scene = NormalizeEncounterSceneName(sceneName);
            return scene.Length > 0 && _lockedScenes.Contains(scene);
        }

        private static string NormalizeEncounterSceneName(string sceneName) {
            if (string.IsNullOrEmpty(sceneName)) {
                return string.Empty;
            }
            string scene = sceneName.Trim();
            if (scene.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) {
                scene = scene.Substring(0, scene.Length - 6);
            }
            return scene;
        }

        private static string SafeFsmStateName(Fsm fsm) {
            if (fsm == null) {
                return string.Empty;
            }
            try {
                return fsm.ActiveStateName ?? string.Empty;
            } catch (Exception) {
                return string.Empty;
            }
        }

        private static string SafeFsmName(Fsm fsm) {
            if (fsm == null) {
                return string.Empty;
            }
            try {
                return fsm.Name ?? string.Empty;
            } catch (Exception) {
                return string.Empty;
            }
        }

        private static string SafeComponentFsmName(PlayMakerFSM component) {
            if (component == null) {
                return string.Empty;
            }
            try {
                if (!string.IsNullOrEmpty(component.FsmName)) {
                    return component.FsmName;
                }
            } catch (Exception) {
            }
            try {
                return component.Fsm == null ? string.Empty : (component.Fsm.Name ?? string.Empty);
            } catch (Exception) {
                return string.Empty;
            }
        }

        /// <summary>
        /// True when "scene" (the active scene, which is also what HKMP reports to the
        /// server) contains the Mantis Lords arena, directly or additively.
        /// </summary>
        private static bool IsMantisScene(string scene) {
            if (string.Equals(scene, MantisBossScene, StringComparison.Ordinal)) {
                return true;
            }
            return string.Equals(scene, MantisRoomScene, StringComparison.Ordinal) &&
                   UnitySceneManager.GetSceneByName(MantisBossScene).isLoaded;
        }

        private void EnsureMantisFsms() {
            string scene = GetActiveSceneName();
            if (!string.Equals(scene, _mantisFsmScene, StringComparison.Ordinal)) {
                _mantisFsmScene = scene;
                _mantisBattleControlFsm = null;
                _mantisThroneMainFsm = null;
                _mantisFsmsSearched = false;
                _nextMantisFsmSearchTime = -999f;
            }
            if (!IsMantisScene(scene)) {
                return;
            }
            if (_mantisBattleControlFsm != null && _mantisThroneMainFsm != null) {
                _mantisFsmsSearched = true;
                return;
            }
            float now;
            try {
                now = Time.unscaledTime;
            } catch (Exception) {
                return;
            }
            if (_mantisFsmsSearched && now < _nextMantisFsmSearchTime) {
                return;
            }
            _nextMantisFsmSearchTime = now + 0.5f;
            try {
                GameObject root = GameObject.Find("Mantis Battle");
                if (root == null) {
                    return;
                }
                if (_mantisBattleControlFsm == null) {
                    PlayMakerFSM[] rootComponents = root.GetComponents<PlayMakerFSM>();
                    for (int i = 0; i < rootComponents.Length; i++) {
                        PlayMakerFSM component = rootComponents[i];
                        if (component == null ||
                            !string.Equals(SafeComponentFsmName(component), "Battle Control",
                                StringComparison.Ordinal)) {
                            continue;
                        }
                        Fsm fsm = null;
                        try {
                            fsm = component.Fsm;
                        } catch (Exception) {
                            fsm = null;
                        }
                        if (fsm != null) {
                            _mantisBattleControlFsm = fsm;
                            break;
                        }
                    }
                }
                if (_mantisThroneMainFsm == null) {
                    PlayMakerFSM[] allComponents = root.GetComponentsInChildren<PlayMakerFSM>(true);
                    for (int i = 0; i < allComponents.Length; i++) {
                        PlayMakerFSM component = allComponents[i];
                        if (component == null ||
                            !string.Equals(SafeComponentFsmName(component), "Mantis Throne Main",
                                StringComparison.Ordinal)) {
                            continue;
                        }
                        Fsm fsm = null;
                        try {
                            fsm = component.Fsm;
                        } catch (Exception) {
                            fsm = null;
                        }
                        if (fsm != null) {
                            _mantisThroneMainFsm = fsm;
                            break;
                        }
                    }
                }
                _mantisFsmsSearched = _mantisBattleControlFsm != null && _mantisThroneMainFsm != null;
            } catch (Exception e) {
                LogErrorThrottled("finding Mantis Lords FSMs", e);
            }
        }

        /// <summary>
        /// Called from the global FsmState.OnEnter hook before the boss-sync handler. Works
        /// even when general boss attack sync is disabled, because encounter start must not
        /// silently depend on that option.
        /// </summary>
        private void ObserveEncounterFsmState(FsmState state) {
            if (state == null) {
                return;
            }
            Fsm fsm = state.Fsm;
            if (fsm == null) {
                return;
            }
            // This hook runs for every FSM state in the game: check the cheap FSM name
            // first, because reading Scene.name allocates a new string each time.
            string fsmName = SafeFsmName(fsm);
            if (!string.Equals(fsmName, "Mantis Throne Main", StringComparison.Ordinal) &&
                !string.Equals(fsmName, "Battle Control", StringComparison.Ordinal)) {
                return;
            }
            string scene = GetActiveSceneName();
            if (!IsMantisScene(scene)) {
                return;
            }
            string stateName = state.Name ?? string.Empty;
            if (string.Equals(fsmName, "Mantis Throne Main", StringComparison.Ordinal)) {
                _mantisThroneMainFsm = fsm;
                if (string.Equals(stateName, "Music", StringComparison.Ordinal)) {
                    OnMantisFightStartedLocally(scene);
                }
            } else if (string.Equals(fsmName, "Battle Control", StringComparison.Ordinal)) {
                _mantisBattleControlFsm = fsm;
                if (string.Equals(stateName, "Journal", StringComparison.Ordinal) ||
                    string.Equals(stateName, "Return 2", StringComparison.Ordinal)) {
                    OnMantisFightClearedLocally(scene);
                }
            }
        }

        /// <summary>
        /// The local throne FSM normally leaves Idle only when the player challenges it.
        /// The host reports/requests synchronization; non-hosts ask the server to tell the
        /// host. If this Music entry was itself caused by the server's Active broadcast, the
        /// scene is already locked locally and no request is sent.
        /// </summary>
        private void OnMantisFightStartedLocally(string scene) {
            if (_isHost && _hostKnown) {
                if (!_hostEncounterActiveSent || !string.Equals(_hostEncounterScene, scene, StringComparison.Ordinal)) {
                    _hostEncounterClearedSent = false;
                    SendHostEncounterState(scene, true, false);
                    _hostEncounterActiveSent = true;
                    _hostEncounterScene = scene;
                }
                return;
            }
            if (!_hostKnown) {
                _pendingEncounterRequestScene = scene;
                return;
            }
            if (IsSceneLocked(scene)) {
                return;
            }
            _pendingEncounterRequestScene = scene;
            TrySendEncounterStartRequest(scene);
        }

        private void TrySendEncounterStartRequest(string scene) {
            if (_sender == null || !IsNetworkReady() || string.IsNullOrEmpty(scene) ||
                _isHost || !_hostKnown || IsSceneLocked(scene)) {
                return;
            }
            float now;
            try {
                now = Time.unscaledTime;
            } catch (Exception) {
                now = _lastEncounterRequestTime + 1f;
            }
            if (now - _lastEncounterRequestTime < 0.75f) {
                return;
            }
            _lastEncounterRequestTime = now;
            try {
                EncounterStartRequestData request = new EncounterStartRequestData();
                request.SceneName = scene;
                request.BossKey = MantisBossKey;
                request.SenderId = 0; // overwritten by the server
                _sender.SendSingleData(C2SPacketId.EncounterStartRequest, request);
                if (_config.VerboseLogging) {
                    _log.Info("[HpSync] Requested boss encounter start: scene=" + scene +
                              ", boss=" + MantisBossKey);
                }
            } catch (Exception e) {
                LogErrorThrottled("sending encounter start request", e);
            }
        }

        private void OnEncounterStartRequestReceived(EncounterStartRequestData data) {
            try {
                if (data == null || !IsNetworkReady() || !_hostKnown || !_isHost) {
                    return;
                }
                string scene = NormalizeEncounterSceneName(data.SceneName);
                if (!string.Equals(scene, GetActiveSceneName(), StringComparison.Ordinal)) {
                    return;
                }
                if (string.Equals(data.BossKey, MantisBossKey, StringComparison.Ordinal)) {
                    StartMantisFightFromNetwork(scene, data.SenderId);
                }
            } catch (Exception e) {
                LogErrorThrottled("handling encounter start request", e);
            }
        }

        private void StartMantisFightFromNetwork(string scene, ushort requesterId) {
            if (!IsMantisScene(scene)) {
                return;
            }
            EnsureMantisFsms();
            if (_mantisBattleControlFsm == null || _mantisThroneMainFsm == null) {
                return;
            }
            string state = SafeFsmStateName(_mantisThroneMainFsm);
            if (string.Equals(state, "Idle", StringComparison.Ordinal)) {
                if (_config.VerboseLogging) {
                    _log.Info("[HpSync] Starting Mantis Lords encounter on host for player " + requesterId);
                }
                try {
                    _mantisBattleControlFsm.BroadcastEvent(MantisChallengeEvent, false);
                } catch (Exception e) {
                    LogErrorThrottled("broadcasting Mantis challenge event", e);
                }
            }
        }

        private void OnEncounterStateReceived(EncounterStateData data) {
            try {
                if (data == null || !IsNetworkReady()) {
                    return;
                }
                string scene = NormalizeEncounterSceneName(data.SceneName);
                if (scene.Length == 0) {
                    return;
                }
                bool wasLocked = _lockedScenes.Contains(scene);
                if (data.Active) {
                    _lockedScenes.Add(scene);
                    _encounterStates[scene] = data;
                } else {
                    _lockedScenes.Remove(scene);
                    _encounterStates.Remove(scene);
                }
                bool activeScene = string.Equals(scene, GetActiveSceneName(), StringComparison.Ordinal);
                if (activeScene && IsMantisScene(scene)) {
                    if (data.Active) {
                        _pendingEncounterRequestScene = string.Empty;
                        EnsureMantisEncounterStarted();
                    }
                }
                if (_config.VerboseLogging && (wasLocked != data.Active || activeScene)) {
                    _log.Info("[HpSync] Encounter state: scene=" + scene +
                              ", active=" + data.Active +
                              ", cleared=" + data.Cleared +
                              ", boss=" + data.BossKey +
                              ", participants=" + data.ParticipantCount +
                              ", version=" + data.Version);
                }
            } catch (Exception e) {
                LogErrorThrottled("handling encounter state", e);
            }
        }

        private void EnsureMantisEncounterStarted() {
            string scene = GetActiveSceneName();
            if (!IsMantisScene(scene) ||
                !_lockedScenes.Contains(scene)) {
                return;
            }
            EnsureMantisFsms();
            if (_mantisBattleControlFsm == null || _mantisThroneMainFsm == null) {
                return;
            }
            if (!string.Equals(SafeFsmStateName(_mantisThroneMainFsm), "Idle", StringComparison.Ordinal)) {
                return;
            }
            try {
                _mantisBattleControlFsm.BroadcastEvent(MantisChallengeEvent, false);
            } catch (Exception e) {
                LogErrorThrottled("starting Mantis encounter from server state", e);
            }
        }

        /// <summary>
        /// Per-frame lightweight encounter maintenance. Runs for both host and clients.
        /// </summary>
        private void EncounterTick(string sceneName, float now) {
            if (!IsMantisScene(sceneName)) {
                if (!string.IsNullOrEmpty(_pendingEncounterRequestScene)) {
                    _pendingEncounterRequestScene = string.Empty;
                }
                return;
            }
            if (_lockedScenes.Contains(sceneName)) {
                // Covers the short window where the arena root or its throne FSM was not yet
                // ready when the server's Active state arrived, and lets a new host resume
                // an encounter it inherited after a host change.
                EnsureMantisEncounterStarted();
            } else if (!string.IsNullOrEmpty(_pendingEncounterRequestScene) &&
                       string.Equals(_pendingEncounterRequestScene, sceneName, StringComparison.Ordinal) &&
                       _hostKnown && !_isHost) {
                EnsureMantisFsms();
                string state = SafeFsmStateName(_mantisThroneMainFsm);
                if (state.Length > 0 &&
                    !string.Equals(state, "Init", StringComparison.Ordinal) &&
                    !string.Equals(state, "Idle", StringComparison.Ordinal)) {
                    TrySendEncounterStartRequest(sceneName);
                } else {
                    _pendingEncounterRequestScene = string.Empty;
                }
            }
        }

        /// <summary>
        /// Host-side safety net, also called when memberCount is 1: the local throne FSM may
        /// already be past Idle (for example if the host started the fight before becoming
        /// host), or the host may have inherited an active encounter. Re-asserts Active
        /// periodically so the server has up-to-date state even after packet loss/host change.
        /// </summary>
        private static bool IsMantisFightActiveState(string state) {
            switch (state) {
                case "Music":
                case "Stand":
                case "Cage":
                case "Floors":
                case "End Challenge":
                case "Flip Back":
                case "Regain Control":
                case "Leave":
                case "Wake":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsMantisBattleControlClearedState(string state) {
            return string.Equals(state, "Journal", StringComparison.Ordinal) ||
                   string.Equals(state, "Return 2", StringComparison.Ordinal) ||
                   string.Equals(state, "Bow", StringComparison.Ordinal) ||
                   string.Equals(state, "Floor + Cage", StringComparison.Ordinal);
        }

        private void OnMantisFightClearedLocally(string scene) {
            if (!_isHost || !_hostKnown) {
                return;
            }
            if (!IsMantisScene(scene)) {
                return;
            }
            if (_hostEncounterClearedSent &&
                string.Equals(_hostEncounterScene, scene, StringComparison.Ordinal)) {
                return;
            }
            _hostEncounterClearedSent = true;
            _hostEncounterActiveSent = true;
            _hostEncounterScene = scene;
            SendHostEncounterState(scene, false, true);
            if (_config.VerboseLogging) {
                _log.Info("[HpSync] Mantis Lords encounter cleared on host; reporting victory to server");
            }
        }

        private void HostEncounterTick(float now) {
            if (!_hostKnown || !_isHost) {
                return;
            }
            string scene = GetActiveSceneName();
            if (!IsMantisScene(scene)) {
                return;
            }
            EnsureMantisFsms();

            // Battle Control owns the real outcome. Once it reaches Journal (or any later
            // victory state), report the win exactly once. This also covers a host that took
            // over after the fight had already been won.
            if (_mantisBattleControlFsm != null) {
                string controlState = SafeFsmStateName(_mantisBattleControlFsm);
                if (IsMantisBattleControlClearedState(controlState)) {
                    OnMantisFightClearedLocally(scene);
                    return;
                }
            }

            if (_mantisThroneMainFsm == null || _hostEncounterClearedSent) {
                return;
            }
            string throneState = SafeFsmStateName(_mantisThroneMainFsm);
            if (!IsMantisFightActiveState(throneState)) {
                return;
            }
            if (!_hostEncounterActiveSent || !string.Equals(_hostEncounterScene, scene, StringComparison.Ordinal)) {
                _hostEncounterClearedSent = false;
                SendHostEncounterState(scene, true, false);
                _hostEncounterActiveSent = true;
                _hostEncounterScene = scene;
                return;
            }
            // Keepalive/re-assert, including after a handover where the new host inherited
            // an already running fight. A cleared encounter never sends Active again.
            if (now - _lastHostEncounterSendTime >= 3f) {
                SendHostEncounterState(scene, true, false);
            }
        }

        private void SendHostEncounterState(string scene, bool active, bool cleared) {
            if (_sender == null || !IsNetworkReady() || !_isHost) {
                return;
            }
            try {
                EncounterStateData state = new EncounterStateData();
                state.SceneName = scene;
                state.BossKey = MantisBossKey;
                state.SenderId = 0; // overwritten by the server
                state.Active = active;
                state.Cleared = cleared;
                state.RewardKind = MantisRewardKind;
                _sender.SendSingleData(C2SPacketId.EncounterStateUpdate, state);
                _lastHostEncounterSendTime = Time.unscaledTime;
            } catch (Exception e) {
                LogErrorThrottled("sending encounter host state", e);
            }
        }

        /// <summary>
        /// Task 3: server-granted kill credit for every recorded participant. A player who
        /// died and respawned outside the arena never receives the host's Battle Control
        /// Journal/Bow states, so the same PlayerData changes and achievement are applied
        /// here explicitly. Idempotent: duplicate/old reward versions are ignored.
        /// </summary>
        private void OnEncounterRewardReceived(EncounterRewardData data) {
            try {
                if (data == null || !IsNetworkReady()) {
                    return;
                }
                if (data.RewardKind != MantisRewardKind) {
                    return;
                }
                if (data.Version != 0 && !_appliedRewardVersions.Add(data.Version)) {
                    return;
                }
                ApplyMantisLordsReward(data);
            } catch (Exception e) {
                LogErrorThrottled("applying encounter reward", e);
            }
        }

        private void ApplyMantisLordsReward(EncounterRewardData data) {
            PlayerData playerData = PlayerData.instance;
            if (playerData == null) {
                return;
            }
            bool alreadyKilled = false;
            try {
                alreadyKilled = playerData.GetBool("killedMantisLord");
            } catch (Exception) {
                alreadyKilled = playerData.killedMantisLord;
            }
            // Same persistent fields that the vanilla Battle Control FSMs set:
            //   Journal  : killedMantisLord=true, newDataMantisLord=true, killsMantisLord
            //   Return 2 : defeatedMantisLords=true (plus the bow/audio/achievement sequence)
            playerData.SetBool("killedMantisLord", true);
            playerData.SetBool("newDataMantisLord", true);
            if (!alreadyKilled || playerData.GetInt("killsMantisLord") < 1) {
                playerData.SetInt("killsMantisLord", 1);
            }
            playerData.SetBool("defeatedMantisLords", true);

            GameManager gameManager = GameManager.instance;
            if (gameManager != null) {
                try {
                    if (!gameManager.IsAchievementAwarded("MANTIS_LORDS")) {
                        gameManager.AwardAchievement("MANTIS_LORDS");
                    }
                } catch (Exception e) {
                    LogErrorThrottled("awarding Mantis Lords achievement", e);
                }
            }
            try {
                _log.Info("[HpSync] Granted Mantis Lords kill credit: scene=" +
                          (data.SceneName ?? string.Empty) + ", alreadyKilled=" + alreadyKilled +
                          ", inScene=" + IsMantisScene(GetActiveSceneName()));
            } catch (Exception) {
            }
        }
    }
}
