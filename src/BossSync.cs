using System;
using System.Collections.Generic;
using System.Text;
using Hkmp.Networking.Packet;
using HutongGames.PlayMaker;
using On;
using UnityEngine;

namespace HpSync {
    /// <summary>
    /// Boss / mini-boss movement and PlayMaker FSM synchronization.
    ///
    /// The scene host is authoritative. It sends periodic transform snapshots and reliable
    /// state-entry events. A non-host freezes its Rigidbody2D, strips outgoing transitions
    /// from the tracked main boss FSM(s) (root/HealthManager FSMs by default) and replays the
    /// host's state entries (plus primitive FSM variables). Child/effect sub-FSMs are opt-in
    /// via SyncBossSubFsms because replaying all of them can flood Unity's object pools.
    /// This makes local attack actions run at the host's timing and with the host's target
    /// coordinates, instead of letting two independent AIs drift apart.
    /// </summary>
    public partial class ClientSyncEngine {
        private sealed class BossActor {
            public ulong Id;
            public HealthManager Hm;
            public Transform Transform;
            public Transform MotionTransform;
            public Rigidbody2D Body;
            public bool BodyFrozen;
            public bool SavedKinematic;
            public float LastReconcileTime = -999f;
            public readonly List<BossFsmBinding> Fsms = new List<BossFsmBinding>();
            public readonly Dictionary<string, BossFsmBinding> ByKey =
                new Dictionary<string, BossFsmBinding>(StringComparer.Ordinal);
            public bool HasTarget;
            public Vector2 TargetPosition;
            public Vector2 TargetVelocity;
            public float TargetRotationZ;
            public float TargetScaleX;
            public float TargetReceivedTime;
            // Last time any authoritative host packet (frame/event) addressed this actor.
            public float LastHostDataTime = -999f;
            // Per-actor attack replay safety valve state.
            public bool AttackSyncSuspended;
            public float StateWindowStart = -999f;
            public int StateEventsInWindow;
            public int StateForcesInWindow;
            public int StateBreachWindows;
        }

        private sealed class BossFsmBinding {
            public BossActor Actor;
            public Fsm Fsm;
            public string Key;
            public bool IsAuxiliary;
            public readonly Dictionary<string, FsmState> StateByName =
                new Dictionary<string, FsmState>(StringComparer.Ordinal);
            public Dictionary<FsmState, FsmTransition[]> SavedTransitions;
            public FsmTransition[] SavedGlobalTransitions;
            public bool Frozen;
            public bool Applying;
            public bool ApplyTopSeen;
            public bool AllowNextSwitch;
            public bool LastEntryForcedByHost;
            public float LastLocalEntryTime;
            public uint HostStateVersion;
            public uint LastAppliedHostVersion;
            public string PendingRecoveryState;
            public uint PendingRecoveryVersion;
            public float PendingRecoveryTime;
            // Client-side authority gate: transitions are only frozen after the host has
            // actually sent state data for this FSM. If data stops arriving, local AI resumes.
            public bool HasHostData;
            public float LastHostDataTime = -999f;
            // Host-side reliable variable snapshot pacing (per FSM, staggered across ticks).
            public float LastSnapshotSentTime = -999f;
            // Local entries produced immediately after a host-forced entry (for example
            // PlayMaker SetState actions). The matching host events arrive a moment later
            // and must not execute those entries a second time.
            public readonly List<LocalBossStateEntry> LocalEntries =
                new List<LocalBossStateEntry>();
        }

        private sealed class PendingBossEvent {
            public BossFsmBinding Binding;
            public string StateName;
            public uint StateVersion;
        }

        private sealed class LocalBossStateEntry {
            public string StateName;
            public float Time;
        }

        private sealed class PendingBossTarget {
            public BossTransformEntry Entry;
            public float Time;
        }

        private readonly Dictionary<ulong, BossActor> _bossActors = new Dictionary<ulong, BossActor>();
        private readonly Dictionary<ulong, PendingBossTarget> _pendingBossTargets =
            new Dictionary<ulong, PendingBossTarget>();
        private readonly Dictionary<Fsm, BossFsmBinding> _bossFsms =
            new Dictionary<Fsm, BossFsmBinding>(ReferenceComparer<Fsm>.Instance);
        private readonly List<PendingBossEvent> _pendingBossEvents = new List<PendingBossEvent>();
        private readonly Dictionary<Transform, EntityRef> _bossPrimaryByMotion =
            new Dictionary<Transform, EntityRef>(ReferenceComparer<Transform>.Instance);
        private readonly HashSet<ulong> _bossDesiredIds = new HashSet<ulong>();

        // If the host stops sending fresh data for an enemy (different active room, host
        // despawn/scope, packet blackout) the client must release its puppet and let local
        // AI continue instead of leaving the enemy frozen forever.
        private const float BossHostDataTimeout = 2f;

        // Packet limits (BossFrameData enforces the same hard caps on read). Vanilla scenes
        // after motion-root deduplication/passive filtering peak at ~40 actors and ~44 FSM
        // states, well inside these and inside the 65535-byte HKMP packet limit.
        private const int BossFrameMaxTransforms = 64;
        private const int BossFrameMaxFsmStates = 256;
        // Frame + events share one HKMP addon block (ushort length, max 65535 bytes).
        private const int BossFrameByteBudget = 24000;
        // Event bytes allowed per window. The window is longer than HKMP's slowest send
        // interval (50 ms), and the count stays below the 255-item collection limit.
        private const int BossEventWindowByteBudget = 16000;
        private const int BossEventWindowMaxCount = 200;
        private const float BossEventWindow = 0.06f;
        private const int BossVarByteBudget = 36000;
        private const int BossVarMaxCount = 512;
        private const float BossSnapshotInterval = 5f;
        private const int BossSnapshotMaxPerTick = 4;

        private float _lastBossFrameSentTime = -999f;
        private uint _bossFrameSequence;
        private uint _bossEventSequence;
        private uint _lastBossFrameReceived;
        private float _lastBossFrameReceivedTime = -999f;

        private float _bossWindowStart = -999f;
        private int _bossWindowBytes;
        private int _bossWindowCount;

        private int _diagBossFramesSent;
        private int _diagBossFramesApplied;
        private int _diagBossEventsSent;
        private int _diagBossEventsApplied;
        private int _diagBossSnapshotsSent;
        private int _diagBossSnapshotsApplied;
        private int _diagBossStateForced;
        private int _diagBossStateSkipped;

        // Per-actor safety valve for FSM replay loops. A few phases legitimately enter many
        // states, but sustained rates above these limits mean a single enemy is re-running
        // effect/attack states faster than the game can retire them. Only that enemy's
        // attack sync is suspended; other enemies and movement sync keep working.
        private const int BossStateEventLimitPerSecond = 30;
        private const int BossStateForceLimitPerSecond = 15;
        private const int BossStateBreachWindowsBeforeSuspend = 2;
        // Real boss fights legitimately reach ~60 state changes per second (measured in
        // player logs), so bosses get a much higher ceiling than ordinary enemies.
        private const int MajorBossStateLimitPerSecond = 150;
        private const int MajorBossBreachWindowsBeforeSuspend = 3;

        // Helper/effect FSMs that must not be treated as an enemy's main AI FSM. Freezing
        // and replaying them wastes bandwidth and can spawn duplicate effects or fight the
        // transform sync. The actual AI FSM (Control, Mozzie, Control-like names, boss AI)
        // stays tracked.
        private static readonly HashSet<string> ServiceBossFsmNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "FSM",
                "flyer_receive_direction_msg",
                "hp_scaler",
                "disable_special_death",
                "Fall Check",
                "Lost Hero Check",
                "Dreamnail Kill",
                "Dreamnail Reject",
                "Hit Launch",
                "Hit Crystals",
                "Tink Hit",
                "Random Frame",
                "Miner FX",
                "Slam Effects",
                "damages_enemy",
                "Health Check",
                "Check Health",
                "Set Invincible",
                "Invincibility Control",
                "Go Upper",
                "Remove on battle start",
                "Boss Deactivate",
                "Unparent, follow and notify",
                "Block Bounce",
                "Des",
                "Glob Audio",
                "Broadcast Ghost Death",
                "Set Ghost PD Int",
                "check_enemy_message",
                "enemy_corpse",
                "Death Cry",
                "Destroy If Defeated",
                "Remove if Grub Saved",
                "Remove if plat fallen",
                "destroy_if_playerdatabool",
                "Set Battle Scene"
            };

        private void InitializeBossSync() {
            _receiver.RegisterPacketHandler<BossFrameData>(S2CPacketId.BossFrame, OnBossFrameReceived);
            _receiver.RegisterPacketHandler<BossEventData>(S2CPacketId.BossEvent, OnBossEventReceived);
            On.HutongGames.PlayMaker.FsmState.OnEnter += OnFsmStateEnter;
            On.HutongGames.PlayMaker.Fsm.SwitchState += OnFsmSwitchState;
        }

        private bool IsBossSyncEnabled() {
            return _config != null && (_config.SyncBossMovement || _config.SyncBossAttacks);
        }

        private bool IsBossAttackSyncActive() {
            return _config != null && _config.SyncBossAttacks;
        }

        private void ClearBossSyncState() {
            ResetBossSyncState();
        }

        private void ResetBossSyncState() {
            try {
                foreach (BossActor actor in _bossActors.Values) {
                    ReleaseBossActor(actor);
                }
            } catch (Exception e) {
                LogErrorThrottled("releasing boss sync state", e);
            }
            _bossActors.Clear();
            _bossFsms.Clear();
            _pendingBossTargets.Clear();
            _pendingBossEvents.Clear();
            _lastBossFrameSentTime = -999f;
            _bossFrameSequence = 0;
            _bossEventSequence = 0;
            _lastBossFrameReceived = 0;
            _lastBossFrameReceivedTime = -999f;
            _bossPrimaryByMotion.Clear();
            _bossDesiredIds.Clear();
        }

        #region Hooks and tracking

        /// <summary>
        /// Blocks automatic client-side state changes while the FSM is a puppet. All
        /// PlayMaker transitions (SetState action, SendEvent, GotoPreviousState, ...)
        /// eventually pass through SwitchState. ForceBossState opens exactly one call;
        /// nested SetState actions triggered by the forced state's OnEnter stay blocked,
        /// so the host's next state event drives the next entry at most once.
        /// </summary>
        private void OnFsmSwitchState(
            On.HutongGames.PlayMaker.Fsm.orig_SwitchState orig,
            Fsm self,
            FsmState toState
        ) {
            try {
                // Client-frozen lift FSMs must stay in their neutral waiting state. This
                // is independent of SyncBossAttacks and of boss tracking, because lifts
                // have no HealthManager. ForceElevatorState opens exactly one call.
                if (self != null && IsElevatorFsmSwitchBlocked(self, toState)) {
                    return;
                }
            } catch (Exception e) {
                LogErrorThrottled("blocking local elevator FSM transition", e);
            }
            try {
                if (self != null && IsBossAttackSyncActive() &&
                    _hostKnown && !_isHost) {
                    BossFsmBinding binding;
                    if (_bossFsms.TryGetValue(self, out binding) && binding != null &&
                        binding.Frozen) {
                        if (binding.AllowNextSwitch) {
                            binding.AllowNextSwitch = false;
                        } else {
                            return;
                        }
                    }
                }
            } catch (Exception e) {
                LogErrorThrottled("blocking local boss FSM transition", e);
            }
            if (orig != null) {
                orig(self, toState);
            }
        }

        private void OnFsmStateEnter(
            On.HutongGames.PlayMaker.FsmState.orig_OnEnter orig,
            FsmState state
        ) {
            try {
                ObserveEncounterFsmState(state);
            } catch (Exception e) {
                LogErrorThrottled("observing encounter FSM state entry", e);
            }
            try {
                ObserveElevatorFsmState(state);
            } catch (Exception e) {
                LogErrorThrottled("observing elevator FSM state entry", e);
            }
            try {
                CoopObserveState(state);
            } catch (Exception e) {
                LogErrorThrottled("observing co-op FSM state", e);
            }
            try {
                NotifyBossFsmStateEntered(state);
            } catch (Exception e) {
                LogErrorThrottled("handling boss FSM state entry", e);
            }
            if (orig != null) {
                orig(state);
            }
        }

        private void NotifyBossFsmStateEntered(FsmState state) {
            if (state == null || !IsBossAttackSyncActive()) {
                return;
            }
            Fsm fsm = state.Fsm;
            if (fsm == null) {
                return;
            }
            BossFsmBinding binding;
            if (!_bossFsms.TryGetValue(fsm, out binding) || binding == null) {
                return;
            }
            if (binding.Applying) {
                // The first OnEnter is the state requested by ForceBossState. Nested
                // OnEnter calls are local follow-up entries we predict in LocalEntries.
                if (!binding.ApplyTopSeen) {
                    binding.ApplyTopSeen = true;
                    return;
                }
                RecordLocalBossState(binding, state.Name);
                return;
            }
            BossActor actor = binding.Actor;
            if (actor == null || actor.Hm == null || actor.Hm.isDead || actor.Hm.hp <= 0) {
                return;
            }
            EntityRef traced;
            if (_config.VerboseLogging && _entities.TryGetValue(actor.Id, out traced) &&
                traced != null && traced.IsBossLike) {
                _log.Info("[HpSync] bossfsm scene=" + _lastSceneName + " object=" + traced.Name +
                          " fsm=" + binding.Key + " state=" + state.Name);
            }

            if (_isHost && _hostKnown) {
                if (binding.Frozen || _sceneMemberCount <= 1) {
                    return;
                }
                string stateName = state.Name;
                if (string.IsNullOrEmpty(stateName)) {
                    return;
                }
                if (_pendingBossEvents.Count >= 1024) {
                    return;
                }
                binding.HostStateVersion++;
                if (binding.HostStateVersion == 0) {
                    binding.HostStateVersion = 1;
                }
                PendingBossEvent pending = new PendingBossEvent();
                pending.Binding = binding;
                pending.StateName = stateName;
                pending.StateVersion = binding.HostStateVersion;
                _pendingBossEvents.Add(pending);
            } else {
                // The local FSM reached this state through its own action (not through
                // ApplyBossState). A matching host event can skip re-entering it.
                RecordLocalBossState(binding, state.Name);
                binding.LastEntryForcedByHost = false;
                binding.LastLocalEntryTime = Time.unscaledTime;
            }
        }

        private static void RecordLocalBossState(BossFsmBinding binding, string stateName) {
            if (binding == null || string.IsNullOrEmpty(stateName)) {
                return;
            }
            float now = Time.unscaledTime;
            PurgeLocalBossStates(binding, now);
            if (binding.LocalEntries.Count >= 64) {
                binding.LocalEntries.RemoveAt(0);
            }
            LocalBossStateEntry entry = new LocalBossStateEntry();
            entry.StateName = stateName;
            entry.Time = now;
            binding.LocalEntries.Add(entry);
        }

        private static void PurgeLocalBossStates(BossFsmBinding binding, float now) {
            if (binding == null) {
                return;
            }
            while (binding.LocalEntries.Count > 0 &&
                   now - binding.LocalEntries[0].Time > 1.5f) {
                binding.LocalEntries.RemoveAt(0);
            }
        }

        private static bool ConsumeLocalBossState(BossFsmBinding binding, string stateName) {
            if (binding == null) {
                return false;
            }
            float now = Time.unscaledTime;
            PurgeLocalBossStates(binding, now);
            int count = binding.LocalEntries.Count;
            if (count == 0) {
                return false;
            }
            for (int i = 0; i < count; i++) {
                if (string.Equals(binding.LocalEntries[i].StateName, stateName,
                        StringComparison.Ordinal)) {
                    // Drop any extra local-only entries before this host-confirmed one.
                    binding.LocalEntries.RemoveRange(0, i + 1);
                    return true;
                }
            }
            // The local follow-up chain diverged from the host's chain. Forget stale
            // predictions and let the authoritative event apply normally.
            binding.LocalEntries.Clear();
            return false;
        }

        private static bool IsBetterBossPrimary(EntityRef candidate, EntityRef current) {
            if (current == null) {
                return true;
            }
            if (candidate.MotionDepth != current.MotionDepth) {
                return candidate.MotionDepth < current.MotionDepth;
            }
            // Deterministic tie-breaker shared by host and client: the HealthManager on the
            // motion root itself wins; otherwise use the stable entity id.
            return candidate.Id < current.Id;
        }

        private static bool IsBossHostDataFresh(float lastDataTime, float now) {
            return lastDataTime > -999f && now - lastDataTime <= BossHostDataTimeout;
        }

        private bool IsClientHostBackedOrPending(EntityRef refs, float now) {
            if (refs == null) {
                return false;
            }
            BossActor actor;
            if (_bossActors.TryGetValue(refs.Id, out actor) && actor != null &&
                IsBossHostDataFresh(actor.LastHostDataTime, now)) {
                return true;
            }
            PendingBossTarget pending;
            if (_pendingBossTargets.TryGetValue(refs.Id, out pending) && pending != null &&
                now - pending.Time <= BossHostDataTimeout) {
                return true;
            }
            return false;
        }

        private void UpdateBossTracking() {
            if (!IsBossSyncEnabled()) {
                if (_bossActors.Count > 0 || _bossFsms.Count > 0 ||
                    _pendingBossTargets.Count > 0) {
                    ResetBossSyncState();
                }
                return;
            }
            if (!_hostKnown) {
                if (_bossActors.Count > 0 || _bossFsms.Count > 0 ||
                    _pendingBossTargets.Count > 0) {
                    ResetBossSyncState();
                }
                return;
            }

            float now = Time.unscaledTime;
            if (_pendingBossTargets.Count > 0) {
                List<ulong> staleTargets = null;
                foreach (KeyValuePair<ulong, PendingBossTarget> pair in _pendingBossTargets) {
                    PendingBossTarget pending = pair.Value;
                    bool keep = false;
                    if (pending != null && now - pending.Time <= BossHostDataTimeout) {
                        EntityRef targetRefs;
                        if (!_entities.TryGetValue(pair.Key, out targetRefs) || targetRefs == null) {
                            // The entity may simply not be in the periodic scan table yet
                            // (spawned this frame, bench scan skip, etc.). Keep the latest
                            // host target until it times out so EnsureBossActor can adopt it.
                            keep = true;
                        } else if (IsBossSyncTrackable(targetRefs)) {
                            keep = true;
                        }
                    }
                    if (!keep) {
                        if (staleTargets == null) {
                            staleTargets = new List<ulong>();
                        }
                        staleTargets.Add(pair.Key);
                    }
                }
                if (staleTargets != null) {
                    for (int i = 0; i < staleTargets.Count; i++) {
                        _pendingBossTargets.Remove(staleTargets[i]);
                    }
                }
            }

            // Deduplicate HealthManagers that share one motion root (child hitboxes such as
            // False Knight Head/Tinger, Acid Walker Shell, Mushroom Brawler Cap Hit). All
            // HMs keep their own HP sync entry; only the HM closest to the physics root
            // owns the single movement/FSM actor.
            bool clientMode = !_isHost;
            _bossPrimaryByMotion.Clear();
            _bossDesiredIds.Clear();
            foreach (KeyValuePair<ulong, EntityRef> pair in _entities) {
                EntityRef refs = pair.Value;
                bool hostBacked = false;
                bool eligible = IsBossSyncEligible(refs);
                if (clientMode && IsBossSyncTrackable(refs)) {
                    hostBacked = IsClientHostBackedOrPending(refs, now);
                    if (!eligible && hostBacked) {
                        // The host decides the actual scope (for example the HP threshold of
                        // BossesAndLarge). Once it sends authoritative data for a local enemy,
                        // keep that actor alive for as long as the host keeps updating it.
                        eligible = true;
                    }
                }
                if (!eligible) {
                    continue;
                }
                Transform motion = refs.MotionTransform ?? refs.Transform;
                if (motion == null) {
                    continue;
                }
                EntityRef current;
                if (!_bossPrimaryByMotion.TryGetValue(motion, out current) || current == null) {
                    _bossPrimaryByMotion[motion] = refs;
                } else {
                    bool better;
                    if (clientMode) {
                        // On a client the actor the host actually addresses must own the
                        // shared motion root; otherwise the packet handler would recreate
                        // it every frame while tracking releases it as a duplicate.
                        bool currentBacked = IsClientHostBackedOrPending(current, now);
                        better = hostBacked != currentBacked
                            ? hostBacked
                            : IsBetterBossPrimary(refs, current);
                    } else {
                        better = IsBetterBossPrimary(refs, current);
                    }
                    if (better) {
                        _bossPrimaryByMotion[motion] = refs;
                    }
                }
            }

            foreach (KeyValuePair<Transform, EntityRef> pair in _bossPrimaryByMotion) {
                EntityRef primary = pair.Value;
                if (primary == null) {
                    continue;
                }
                _bossDesiredIds.Add(primary.Id);
                EnsureBossActor(primary, clientMode);
            }

            List<ulong> gone = null;
            foreach (KeyValuePair<ulong, BossActor> pair in _bossActors) {
                if (!_bossDesiredIds.Contains(pair.Key) || pair.Value == null) {
                    if (gone == null) {
                        gone = new List<ulong>();
                    }
                    gone.Add(pair.Key);
                }
            }
            if (gone != null) {
                for (int i = 0; i < gone.Count; i++) {
                    BossActor actor;
                    if (_bossActors.TryGetValue(gone[i], out actor)) {
                        ReleaseBossActor(actor);
                        _bossActors.Remove(gone[i]);
                    }
                    _pendingBossTargets.Remove(gone[i]);
                }
            }
        }

        private static void MarkBossBindingHostData(BossFsmBinding binding, float now) {
            if (binding == null) {
                return;
            }
            if (!binding.HasHostData) {
                // We are (re)acquiring authority from the host. Local entries recorded
                // while running without host data are not predicted follow-ups of the
                // host's state sequence, so discard them.
                binding.LocalEntries.Clear();
                binding.PendingRecoveryState = null;
                binding.LastEntryForcedByHost = false;
                binding.LastAppliedHostVersion = 0;
            }
            binding.HasHostData = true;
            binding.LastHostDataTime = now;
        }

        private void UpdateBossActorFreezeState(BossActor actor, float now) {
            if (actor == null) {
                return;
            }
            if (_config.SyncBossMovement) {
                bool freshTarget = actor.HasTarget &&
                    now - actor.TargetReceivedTime <= BossHostDataTimeout;
                if (freshTarget) {
                    FreezeBossBody(actor);
                } else {
                    actor.HasTarget = false;
                    UnfreezeBossBody(actor);
                }
            } else {
                actor.HasTarget = false;
                UnfreezeBossBody(actor);
            }

            for (int i = 0; i < actor.Fsms.Count; i++) {
                BossFsmBinding binding = actor.Fsms[i];
                if (binding == null) {
                    continue;
                }
                bool fresh = _config.SyncBossAttacks && !actor.AttackSyncSuspended &&
                    binding.HasHostData &&
                    now - binding.LastHostDataTime <= BossHostDataTimeout;
                if (fresh) {
                    FreezeBossFsm(binding);
                } else {
                    if (binding.HasHostData &&
                        now - binding.LastHostDataTime > BossHostDataTimeout) {
                        // Host stopped updating this enemy (other active room/despawn).
                        // Release the puppet and let local AI resume normally.
                        binding.HasHostData = false;
                        binding.PendingRecoveryState = null;
                        binding.LocalEntries.Clear();
                        binding.LastAppliedHostVersion = 0;
                        binding.LastEntryForcedByHost = false;
                    }
                    RestoreBossFsm(binding);
                }
            }
        }

        private BossActor EnsureBossActor(EntityRef refs, bool clientMode) {
            BossActor actor;
            if (!_bossActors.TryGetValue(refs.Id, out actor) || actor == null ||
                !object.ReferenceEquals(actor.Transform, refs.Transform)) {
                if (actor != null) {
                    ReleaseBossActor(actor);
                }
                actor = new BossActor();
                actor.Id = refs.Id;
                actor.Hm = refs.Hm;
                actor.Transform = refs.Transform;
                actor.Body = null;
                actor.MotionTransform = ResolveBossMotionTransform(refs.Transform, out actor.Body);
                _bossActors[refs.Id] = actor;
                // Ordinary enemies keep their own AI for attacks (projectiles are lost when
                // the FSM is replayed remotely); only movement and HP are synchronized.
                // Uses the same "attacks not synced" path as the flood safety valve.
                if (!_config.SyncRegularEnemyAttacks && !refs.IsBossLike &&
                    !_lastSceneName.StartsWith("GG_", StringComparison.Ordinal) &&
                    GetEffectiveMaxHp(refs) < 200) {
                    actor.AttackSyncSuspended = true;
                }
            } else {
                actor.Hm = refs.Hm;
            }

            float now = Time.unscaledTime;
            if (now - actor.LastReconcileTime >= 0.5f) {
                actor.LastReconcileTime = now;
                if (actor.Body == null && actor.Transform != null) {
                    try {
                        actor.MotionTransform = ResolveBossMotionTransform(
                            actor.Transform, out actor.Body);
                    } catch (Exception) {
                        actor.Body = null;
                        if (actor.MotionTransform == null) {
                            actor.MotionTransform = actor.Transform;
                        }
                    }
                }
                ReconcileBossFsms(actor);
            }

            if (clientMode) {
                // Never freeze an actor merely because it exists locally: the host may be
                // in another room or may not have this enemy active at all. Only adopt a
                // pending host transform if one actually arrived for this entity.
                PendingBossTarget pending;
                if (!actor.HasTarget && _config.SyncBossMovement &&
                    _pendingBossTargets.TryGetValue(refs.Id, out pending) && pending != null &&
                    now - pending.Time <= BossHostDataTimeout) {
                    SetBossActorTarget(actor, pending.Entry, pending.Time);
                    if (pending.Time > actor.LastHostDataTime) {
                        actor.LastHostDataTime = pending.Time;
                    }
                    _pendingBossTargets.Remove(refs.Id);
                }
                UpdateBossActorFreezeState(actor, now);
            }
            return actor;
        }

        private static Transform ResolveBossMotionTransform(
            Transform origin,
            out Rigidbody2D body
        ) {
            body = null;
            if (origin == null) {
                return null;
            }
            try {
                body = origin.GetComponent<Rigidbody2D>();
            } catch (Exception) {
                body = null;
            }
            if (body != null) {
                return origin;
            }
            Transform current = origin.parent;
            int guard = 0;
            while (current != null && guard < 6) {
                try {
                    body = current.GetComponent<Rigidbody2D>();
                } catch (Exception) {
                    body = null;
                }
                if (body != null) {
                    // The health manager can sit on a child hitbox; in that case the
                    // physics body (and its root FSM) lives on an ancestor.
                    return current;
                }
                current = current.parent;
                guard++;
            }
            return origin;
        }

        private PlayMakerFSM[] CollectBossFsms(Transform searchRoot, Transform healthTransform) {
            List<PlayMakerFSM> result = new List<PlayMakerFSM>();
            if (searchRoot == null) {
                return result.ToArray();
            }
            if (_config != null && _config.SyncBossSubFsms) {
                AddBossFsmsFromChildren(searchRoot, result);
            } else {
                // The main boss AI is on the physics root or on the HealthManager object.
                // Do not walk into children by default: Hollow Knight has ~30 FSMs there
                // (hitboxes, particles, animation helpers) and replaying all of them is
                // what can flood object pools and freeze the client.
                AddBossFsmsFromObject(searchRoot, result);
                if (healthTransform != null &&
                    !object.ReferenceEquals(healthTransform, searchRoot)) {
                    AddBossFsmsFromObject(healthTransform, result);
                }
                if (result.Count == 0) {
                    // Some bosses keep the control FSM on an immediate child. Include just
                    // that level, never the whole subtree, when the root has no FSM at all.
                    AddBossFsmsFromDirectChildren(searchRoot, result);
                    if (healthTransform != null &&
                        !object.ReferenceEquals(healthTransform, searchRoot)) {
                        AddBossFsmsFromDirectChildren(healthTransform, result);
                    }
                }
            }
            return result.ToArray();
        }

        private static void AddBossFsmsFromChildren(Transform root, List<PlayMakerFSM> result) {
            if (root == null) {
                return;
            }
            PlayMakerFSM[] components = root.GetComponentsInChildren<PlayMakerFSM>(true);
            AddBossFsms(components, result);
        }

        private static void AddBossFsmsFromObject(Transform target, List<PlayMakerFSM> result) {
            if (target == null) {
                return;
            }
            PlayMakerFSM[] components = target.GetComponents<PlayMakerFSM>();
            AddBossFsms(components, result);
        }

        private static void AddBossFsmsFromDirectChildren(
            Transform root,
            List<PlayMakerFSM> result
        ) {
            if (root == null) {
                return;
            }
            int childCount = root.childCount;
            for (int i = 0; i < childCount; i++) {
                Transform child = root.GetChild(i);
                if (child == null) {
                    continue;
                }
                PlayMakerFSM[] components = child.GetComponents<PlayMakerFSM>();
                AddBossFsms(components, result);
            }
        }

        private static void AddBossFsms(PlayMakerFSM[] components, List<PlayMakerFSM> result) {
            if (components == null) {
                return;
            }
            for (int i = 0; i < components.Length; i++) {
                PlayMakerFSM component = components[i];
                if (component == null || IsServiceBossFsm(component)) {
                    continue;
                }
                bool duplicate = false;
                for (int j = 0; j < result.Count; j++) {
                    if (object.ReferenceEquals(result[j], component)) {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate) {
                    result.Add(component);
                }
            }
        }

        private static string GetBossFsmComponentName(PlayMakerFSM component) {
            if (component == null) {
                return null;
            }
            string name = null;
            try {
                name = component.FsmName;
            } catch (Exception) {
                name = null;
            }
            if (string.IsNullOrEmpty(name)) {
                try {
                    Fsm fsm = component.Fsm;
                    if (fsm != null) {
                        name = fsm.Name;
                    }
                } catch (Exception) {
                    name = null;
                }
            }
            return name;
        }

        private static bool IsServiceBossFsm(PlayMakerFSM component) {
            string name = GetBossFsmComponentName(component);
            return !string.IsNullOrEmpty(name) && ServiceBossFsmNames.Contains(name);
        }

        private void ReconcileBossFsms(BossActor actor) {
            if (actor == null || actor.Transform == null) {
                return;
            }
            Transform searchRoot = actor.MotionTransform ?? actor.Transform;
            PlayMakerFSM[] components = null;
            try {
                components = CollectBossFsms(searchRoot, actor.Transform);
            } catch (Exception e) {
                LogErrorThrottled("enumerating boss PlayMaker FSMs", e);
                return;
            }
            if (components != null) {
                for (int i = 0; i < components.Length; i++) {
                    PlayMakerFSM component = components[i];
                    if (component == null) {
                        continue;
                    }
                    Fsm fsm = null;
                    try {
                        fsm = component.Fsm;
                    } catch (Exception) {
                        fsm = null;
                    }
                    if (fsm == null) {
                        continue;
                    }
                    string baseKey = BuildBossFsmKey(searchRoot, component, fsm);
                    EnsureBossFsmBinding(actor, component, fsm, baseKey, false);
                }
            }
            ReconcileBossAuxiliaryFsms(actor);
        }

        /// <summary>
        /// Hollow Knight's starting chains live in a sibling "break_chains" object under
        /// the same "Boss Control" parent as the boss, so the main root/HealthManager
        /// collector cannot see them. Their Control FSM owns the real chain break, glow
        /// and debris actions. Track only these explicit optional FSMs; never turn on the
        /// broad SyncBossSubFsms walk for this fight.
        /// </summary>
        private void ReconcileBossAuxiliaryFsms(BossActor actor) {
            if (actor == null || actor.Transform == null) {
                return;
            }
            Transform ancestor = actor.Transform;
            int guard = 0;
            while (ancestor != null && guard < 6) {
                Transform chains = null;
                try {
                    chains = ancestor.Find("break_chains");
                } catch (Exception) {
                    chains = null;
                }
                if (chains != null) {
                    int childCount = 0;
                    try {
                        childCount = chains.childCount;
                    } catch (Exception) {
                        childCount = 0;
                    }
                    for (int i = 0; i < childCount; i++) {
                        Transform chain = null;
                        try {
                            chain = chains.GetChild(i);
                        } catch (Exception) {
                            chain = null;
                        }
                        if (chain == null) {
                            continue;
                        }
                        PlayMakerFSM[] components = null;
                        try {
                            components = chain.GetComponents<PlayMakerFSM>();
                        } catch (Exception) {
                            components = null;
                        }
                        if (components == null) {
                            continue;
                        }
                        for (int c = 0; c < components.Length; c++) {
                            PlayMakerFSM component = components[c];
                            if (component == null) {
                                continue;
                            }
                            Fsm fsm = null;
                            try {
                                fsm = component.Fsm;
                            } catch (Exception) {
                                fsm = null;
                            }
                            if (fsm == null) {
                                continue;
                            }
                            string fsmName = null;
                            try {
                                fsmName = component.FsmName;
                            } catch (Exception) {
                                fsmName = null;
                            }
                            if (string.IsNullOrEmpty(fsmName)) {
                                try {
                                    fsmName = fsm.Name;
                                } catch (Exception) {
                                    fsmName = null;
                                }
                            }
                            if (!string.Equals(fsmName, "Control", StringComparison.Ordinal)) {
                                continue;
                            }
                            string relative = GetRelativeTransformPath(chains, component.transform);
                            string key = TruncateUtf8("@break_chains/" + relative + "|" + fsmName, 256);
                            EnsureBossFsmBinding(actor, component, fsm, key, true);
                        }
                    }
                    return;
                }
                ancestor = ancestor.parent;
                guard++;
            }
        }

        private void EnsureBossFsmBinding(
            BossActor actor,
            PlayMakerFSM component,
            Fsm fsm,
            string baseKey,
            bool auxiliary
        ) {
            if (actor == null || component == null || fsm == null) {
                return;
            }
            BossFsmBinding existing;
            if (_bossFsms.TryGetValue(fsm, out existing) && existing != null) {
                if (object.ReferenceEquals(existing.Actor, actor) &&
                    !actor.ByKey.ContainsKey(existing.Key)) {
                    actor.Fsms.Add(existing);
                    actor.ByKey[existing.Key] = existing;
                }
                return;
            }

            if (string.IsNullOrEmpty(baseKey)) {
                baseKey = BuildBossFsmKey(actor.MotionTransform ?? actor.Transform, component, fsm);
            }
            string key = baseKey;
            int suffix = 2;
            while (actor.ByKey.ContainsKey(key)) {
                string tag = "#" + suffix;
                int maxBase = 256 - EstimateUtf8Bytes(tag);
                if (maxBase < 1) {
                    maxBase = 1;
                }
                key = TruncateUtf8(baseKey, maxBase) + tag;
                suffix++;
            }

            BossFsmBinding binding = new BossFsmBinding();
            binding.Actor = actor;
            binding.Fsm = fsm;
            binding.Key = key;
            binding.IsAuxiliary = auxiliary;
            // The initial state entry event already carries the variables; schedule the
            // first periodic reliable snapshot one interval after the FSM starts tracking.
            binding.LastSnapshotSentTime = Time.unscaledTime;
            FsmState[] states = null;
            try {
                states = fsm.States;
            } catch (Exception) {
                states = null;
            }
            if (states != null) {
                for (int s = 0; s < states.Length; s++) {
                    FsmState fs = states[s];
                    if (fs == null || string.IsNullOrEmpty(fs.Name)) {
                        continue;
                    }
                    if (!binding.StateByName.ContainsKey(fs.Name)) {
                        binding.StateByName[fs.Name] = fs;
                    }
                }
            }
            _bossFsms[fsm] = binding;
            actor.Fsms.Add(binding);
            actor.ByKey[key] = binding;
            // Client-side freezing happens only once authoritative host data arrives for
            // this binding (see OnBossFrameReceived / OnBossEventReceived).
        }

        private static string BuildBossFsmKey(Transform root, PlayMakerFSM component, Fsm fsm) {
            string relative = GetRelativeTransformPath(root, component.transform);
            string name = GetBossFsmComponentName(component);
            if (string.IsNullOrEmpty(name)) {
                try {
                    name = fsm != null ? fsm.Name : null;
                } catch (Exception) {
                    name = "FSM";
                }
            }
            if (string.IsNullOrEmpty(name)) {
                name = "FSM";
            }
            return TruncateUtf8(relative + "|" + name, 256);
        }

        private static string GetRelativeTransformPath(Transform root, Transform target) {
            if (root == null || target == null || object.ReferenceEquals(root, target)) {
                return ".";
            }
            List<string> parts = new List<string>();
            Transform current = target;
            int guard = 0;
            while (current != null && !object.ReferenceEquals(current, root) && guard < 64) {
                parts.Add(current.name ?? string.Empty);
                current = current.parent;
                guard++;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private void FreezeBossBody(BossActor actor) {
            if (actor == null || actor.Body == null || actor.BodyFrozen) {
                return;
            }
            try {
                actor.SavedKinematic = actor.Body.isKinematic;
                actor.Body.isKinematic = true;
                actor.Body.velocity = Vector2.zero;
                actor.BodyFrozen = true;
            } catch (Exception e) {
                LogErrorThrottled("freezing boss Rigidbody2D", e);
            }
        }

        private void UnfreezeBossBody(BossActor actor) {
            if (actor == null) {
                return;
            }
            if (actor.BodyFrozen && actor.Body != null) {
                try {
                    actor.Body.isKinematic = actor.SavedKinematic;
                } catch (Exception) {
                    // The actor may already be destroyed during a scene change.
                }
            }
            actor.BodyFrozen = false;
        }

        private void FreezeBossFsm(BossFsmBinding binding) {
            if (binding == null || binding.Fsm == null || binding.Frozen) {
                return;
            }
            try {
                Fsm fsm = binding.Fsm;
                Dictionary<FsmState, FsmTransition[]> saved =
                    new Dictionary<FsmState, FsmTransition[]>(ReferenceComparer<FsmState>.Instance);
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
            } catch (Exception e) {
                LogErrorThrottled("freezing boss FSM transitions", e);
            }
        }

        /// <summary>
        /// Called just before an authoritative death is applied to a local boss. Restoring
        /// its original outgoing transitions first is essential: Die() sends the vanilla
        /// death FSM event while our stripped puppet transitions would silently drop it.
        /// </summary>
        private void ReleaseBossActorByHealthManager(HealthManager hm) {
            if (hm == null || _bossActors.Count == 0) {
                return;
            }
            ulong foundId = 0;
            BossActor found = null;
            foreach (KeyValuePair<ulong, BossActor> pair in _bossActors) {
                BossActor actor = pair.Value;
                if (actor != null && object.ReferenceEquals(actor.Hm, hm)) {
                    foundId = pair.Key;
                    found = actor;
                    break;
                }
            }
            if (found != null) {
                ReleaseBossActor(found);
                _bossActors.Remove(foundId);
                _pendingBossTargets.Remove(foundId);
            }
        }

        private void ReleaseBossActor(BossActor actor) {
            if (actor == null) {
                return;
            }
            if (actor.Fsms != null) {
                for (int i = 0; i < actor.Fsms.Count; i++) {
                    BossFsmBinding binding = actor.Fsms[i];
                    if (binding == null) {
                        continue;
                    }
                    RestoreBossFsm(binding);
                    if (binding.Fsm != null) {
                        BossFsmBinding mapped;
                        if (_bossFsms.TryGetValue(binding.Fsm, out mapped) &&
                            object.ReferenceEquals(mapped, binding)) {
                            _bossFsms.Remove(binding.Fsm);
                        }
                    }
                }
                actor.Fsms.Clear();
                actor.ByKey.Clear();
            }
            UnfreezeBossBody(actor);
        }

        private void RestoreBossFsm(BossFsmBinding binding) {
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
                    fsm.GlobalTransitions = binding.SavedGlobalTransitions ?? new FsmTransition[0];
                }
            } catch (Exception) {
                // Restoring is best-effort during scene teardown.
            }
            binding.SavedTransitions = null;
            binding.SavedGlobalTransitions = null;
            binding.Frozen = false;
        }

        private static string GetBossFsmStateName(BossFsmBinding binding) {
            if (binding == null || binding.Fsm == null) {
                return string.Empty;
            }
            try {
                return binding.Fsm.ActiveStateName ?? string.Empty;
            } catch (Exception) {
                return string.Empty;
            }
        }

        #endregion

        #region Host side

        private void HostBossTick(float now) {
            if (!IsBossSyncEnabled()) {
                return;
            }
            UpdateBossTracking();
            if (_sender == null) {
                _pendingBossEvents.Clear();
                return;
            }

            if (_config.SyncBossAttacks && _pendingBossEvents.Count > 0) {
                int handled = 0;
                for (int i = 0; i < _pendingBossEvents.Count; i++, handled++) {
                    PendingBossEvent pending = _pendingBossEvents[i];
                    if (pending == null || pending.Binding == null ||
                        pending.Binding.Frozen || pending.Binding.Actor == null) {
                        continue;
                    }
                    BossActor actor = pending.Binding.Actor;
                    if (actor.AttackSyncSuspended || actor.Hm == null ||
                        actor.Hm.isDead || actor.Hm.hp <= 0) {
                        continue;
                    }
                    if (!SendBossStatePacket(pending.Binding, pending.StateName,
                            pending.StateVersion, false)) {
                        break; // window is full: keep the rest queued, in order
                    }
                }
                _pendingBossEvents.RemoveRange(0, handled);
            }

            float interval = _config.BossUpdateIntervalMs / 1000f;
            if (now - _lastBossFrameSentTime < interval) {
                return;
            }
            _lastBossFrameSentTime = now;

            BossFrameData frame = new BossFrameData();
            frame.SceneName = TruncateUtf8(_lastSceneName ?? string.Empty, 128);
            frame.SenderId = 0;
            _bossFrameSequence++;
            if (_bossFrameSequence == 0) {
                _bossFrameSequence = 1;
            }
            frame.Sequence = _bossFrameSequence;
            int frameBytes = 64 + EstimateUtf8Bytes(frame.SceneName);

            foreach (BossActor actor in _bossActors.Values) {
                if (actor == null || actor.Transform == null || actor.Hm == null ||
                    actor.Hm.isDead || actor.Hm.hp <= 0) {
                    continue;
                }
                Transform motion = actor.MotionTransform ?? actor.Transform;
                if (motion == null) {
                    continue;
                }
                if (_config.SyncBossMovement &&
                    frame.Transforms.Count < BossFrameMaxTransforms) {
                    Vector3 pos = motion.position;
                    Vector3 euler = motion.eulerAngles;
                    Vector2 velocity = Vector2.zero;
                    if (actor.Body != null) {
                        try {
                            velocity = actor.Body.velocity;
                        } catch (Exception) {
                            velocity = Vector2.zero;
                        }
                    }
                    BossTransformEntry entry = new BossTransformEntry();
                    entry.Id = actor.Id;
                    entry.X = pos.x;
                    entry.Y = pos.y;
                    entry.VelocityX = velocity.x;
                    entry.VelocityY = velocity.y;
                    entry.RotationZ = euler.z;
                    entry.ScaleX = motion.localScale.x;
                    if (frameBytes + 32 <= BossFrameByteBudget) {
                        frame.Transforms.Add(entry);
                        frameBytes += 32;
                    }
                }
                if (_config.SyncBossAttacks && !actor.AttackSyncSuspended) {
                    for (int i = 0; i < actor.Fsms.Count; i++) {
                        if (frame.FsmStates.Count >= BossFrameMaxFsmStates) {
                            break;
                        }
                        BossFsmBinding binding = actor.Fsms[i];
                        if (binding == null) {
                            continue;
                        }
                        string stateName = GetBossFsmStateName(binding);
                        if (string.IsNullOrEmpty(stateName)) {
                            continue;
                        }
                        BossFsmStateEntry stateEntry = new BossFsmStateEntry();
                        stateEntry.Id = actor.Id;
                        stateEntry.StateVersion = binding.HostStateVersion;
                        stateEntry.FsmKey = TruncateUtf8(binding.Key, 256);
                        stateEntry.StateName = TruncateUtf8(stateName, 128);
                        int entryBytes = EstimateBossFsmStateBytes(stateEntry);
                        if (frameBytes + entryBytes > BossFrameByteBudget) {
                            continue;
                        }
                        frame.FsmStates.Add(stateEntry);
                        frameBytes += entryBytes;
                    }
                }
            }

            try {
                _sender.SendSingleData(C2SPacketId.BossFrame, frame);
                _diagBossFramesSent++;
            } catch (Exception e) {
                LogErrorThrottled("sending boss frame", e);
            }

            // Frames only carry the current state name. Reliable variable snapshots every
            // ~5 seconds let a client that joined mid-fight recover the host's current FSM
            // variables even though it missed the original state-entry events. Stagger
            // them across ticks (a few per frame) so tracking every regular enemy does not
            // produce a large burst of reliable packets at once.
            if (_config.SyncBossAttacks && _sceneMemberCount > 1) {
                int snapshotsSent = 0;
                foreach (BossActor actor in _bossActors.Values) {
                    if (snapshotsSent >= BossSnapshotMaxPerTick) {
                        break;
                    }
                    if (actor == null || actor.AttackSyncSuspended ||
                        actor.Hm == null || actor.Hm.isDead || actor.Hm.hp <= 0) {
                        continue;
                    }
                    for (int i = 0; i < actor.Fsms.Count &&
                        snapshotsSent < BossSnapshotMaxPerTick; i++) {
                        BossFsmBinding binding = actor.Fsms[i];
                        if (binding == null ||
                            now - binding.LastSnapshotSentTime < BossSnapshotInterval) {
                            continue;
                        }
                        string stateName = GetBossFsmStateName(binding);
                        if (string.IsNullOrEmpty(stateName)) {
                            continue;
                        }
                        // Snapshots never jump ahead of queued state events.
                        if (_pendingBossEvents.Count > 0 || !SendBossStatePacket(
                                binding, stateName, binding.HostStateVersion, true)) {
                            return;
                        }
                        binding.LastSnapshotSentTime = now;
                        snapshotsSent++;
                    }
                }
            }
        }

        /// <summary>Returns false only when the send window is full (retry later).</summary>
        private bool SendBossStatePacket(
            BossFsmBinding binding,
            string stateName,
            uint stateVersion,
            bool isSnapshot
        ) {
            if (binding == null || binding.Actor == null || binding.Fsm == null ||
                string.IsNullOrEmpty(stateName)) {
                return true;
            }
            float now = Time.unscaledTime;
            if (now - _bossWindowStart >= BossEventWindow) {
                _bossWindowStart = now;
                _bossWindowBytes = 0;
                _bossWindowCount = 0;
            }
            if (_bossWindowCount >= BossEventWindowMaxCount) {
                return false;
            }
            BossEventData data = new BossEventData();
            data.SceneName = TruncateUtf8(_lastSceneName ?? string.Empty, 128);
            data.SenderId = 0;
            _bossEventSequence++;
            if (_bossEventSequence == 0) {
                _bossEventSequence = 1;
            }
            data.Sequence = _bossEventSequence;
            data.EntityId = binding.Actor.Id;
            data.StateVersion = stateVersion;
            data.FsmKey = TruncateUtf8(binding.Key, 256);
            data.StateName = TruncateUtf8(stateName, 128);
            data.IsSnapshot = isSnapshot;
            data.Variables = CaptureBossVariables(binding.Fsm);
            int size = 600;
            for (int i = 0; i < data.Variables.Count; i++) {
                size += EstimateBossVarBytes(data.Variables[i]);
            }
            // A single oversized event is allowed only into an empty window.
            if (_bossWindowCount > 0 && _bossWindowBytes + size > BossEventWindowByteBudget) {
                return false;
            }
            _bossWindowBytes += size;
            _bossWindowCount++;
            try {
                _sender.SendCollectionData<BossEventData>(C2SPacketId.BossEvent, data);
                if (isSnapshot) {
                    _diagBossSnapshotsSent++;
                } else {
                    _diagBossEventsSent++;
                }
            } catch (Exception e) {
                LogErrorThrottled(isSnapshot ? "sending boss variable snapshot" :
                    "sending boss state event", e);
            }
            return true;
        }

        private static bool TryAddBossVariable(
            List<BossVarEntry> result,
            BossVarEntry entry,
            ref int bytes
        ) {
            int size = EstimateBossVarBytes(entry);
            if (result.Count >= BossVarMaxCount || bytes + size > BossVarByteBudget) {
                return false;
            }
            result.Add(entry);
            bytes += size;
            return true;
        }

        private static List<BossVarEntry> CaptureBossVariables(Fsm fsm) {
            List<BossVarEntry> result = new List<BossVarEntry>();
            if (fsm == null) {
                return result;
            }
            FsmVariables vars = fsm.Variables;
            if (vars == null) {
                return result;
            }
            // Reserve the fixed BossEventData header (scene/key/state strings are
            // bounded to 128/256/128 bytes) plus a small safety margin.
            int bytes = 600;
            FsmFloat[] floats = vars.FloatVariables;
            if (floats != null) {
                for (int i = 0; i < floats.Length; i++) {
                    FsmFloat v = floats[i];
                    if (v == null || string.IsNullOrEmpty(v.Name)) {
                        continue;
                    }
                    BossVarEntry e = new BossVarEntry();
                    e.Kind = 1;
                    e.Name = TruncateUtf8(v.Name, 96);
                    e.F1 = v.Value;
                    if (!TryAddBossVariable(result, e, ref bytes)) {
                        break;
                    }
                }
            }
            FsmInt[] ints = vars.IntVariables;
            if (ints != null) {
                for (int i = 0; i < ints.Length; i++) {
                    FsmInt v = ints[i];
                    if (v == null || string.IsNullOrEmpty(v.Name)) {
                        continue;
                    }
                    BossVarEntry e = new BossVarEntry();
                    e.Kind = 2;
                    e.Name = TruncateUtf8(v.Name, 96);
                    e.I1 = v.Value;
                    if (!TryAddBossVariable(result, e, ref bytes)) {
                        break;
                    }
                }
            }
            FsmBool[] bools = vars.BoolVariables;
            if (bools != null) {
                for (int i = 0; i < bools.Length; i++) {
                    FsmBool v = bools[i];
                    if (v == null || string.IsNullOrEmpty(v.Name)) {
                        continue;
                    }
                    BossVarEntry e = new BossVarEntry();
                    e.Kind = 3;
                    e.Name = TruncateUtf8(v.Name, 96);
                    e.I1 = v.Value ? 1 : 0;
                    if (!TryAddBossVariable(result, e, ref bytes)) {
                        break;
                    }
                }
            }
            FsmString[] strings = vars.StringVariables;
            if (strings != null) {
                for (int i = 0; i < strings.Length; i++) {
                    FsmString v = strings[i];
                    if (v == null || string.IsNullOrEmpty(v.Name)) {
                        continue;
                    }
                    BossVarEntry e = new BossVarEntry();
                    e.Kind = 4;
                    e.Name = TruncateUtf8(v.Name, 96);
                    e.S1 = TruncateUtf8(v.Value ?? string.Empty, 256);
                    if (!TryAddBossVariable(result, e, ref bytes)) {
                        break;
                    }
                }
            }
            FsmVector2[] vectors2 = vars.Vector2Variables;
            if (vectors2 != null) {
                for (int i = 0; i < vectors2.Length; i++) {
                    FsmVector2 v = vectors2[i];
                    if (v == null || string.IsNullOrEmpty(v.Name)) {
                        continue;
                    }
                    BossVarEntry e = new BossVarEntry();
                    e.Kind = 5;
                    e.Name = TruncateUtf8(v.Name, 96);
                    Vector2 value = v.Value;
                    e.F1 = value.x;
                    e.F2 = value.y;
                    if (!TryAddBossVariable(result, e, ref bytes)) {
                        break;
                    }
                }
            }
            FsmVector3[] vectors3 = vars.Vector3Variables;
            if (vectors3 != null) {
                for (int i = 0; i < vectors3.Length; i++) {
                    FsmVector3 v = vectors3[i];
                    if (v == null || string.IsNullOrEmpty(v.Name)) {
                        continue;
                    }
                    BossVarEntry e = new BossVarEntry();
                    e.Kind = 6;
                    e.Name = TruncateUtf8(v.Name, 96);
                    Vector3 value = v.Value;
                    e.F1 = value.x;
                    e.F2 = value.y;
                    e.F3 = value.z;
                    if (!TryAddBossVariable(result, e, ref bytes)) {
                        break;
                    }
                }
            }
            FsmColor[] colors = vars.ColorVariables;
            if (colors != null) {
                for (int i = 0; i < colors.Length; i++) {
                    FsmColor v = colors[i];
                    if (v == null || string.IsNullOrEmpty(v.Name)) {
                        continue;
                    }
                    BossVarEntry e = new BossVarEntry();
                    e.Kind = 7;
                    e.Name = TruncateUtf8(v.Name, 96);
                    Color value = v.Value;
                    e.F1 = value.r;
                    e.F2 = value.g;
                    e.F3 = value.b;
                    e.F4 = value.a;
                    if (!TryAddBossVariable(result, e, ref bytes)) {
                        break;
                    }
                }
            }
            FsmQuaternion[] quaternions = vars.QuaternionVariables;
            if (quaternions != null) {
                for (int i = 0; i < quaternions.Length; i++) {
                    FsmQuaternion v = quaternions[i];
                    if (v == null || string.IsNullOrEmpty(v.Name)) {
                        continue;
                    }
                    BossVarEntry e = new BossVarEntry();
                    e.Kind = 8;
                    e.Name = TruncateUtf8(v.Name, 96);
                    Quaternion value = v.Value;
                    e.F1 = value.x;
                    e.F2 = value.y;
                    e.F3 = value.z;
                    e.F4 = value.w;
                    if (!TryAddBossVariable(result, e, ref bytes)) {
                        break;
                    }
                }
            }
            return result;
        }

        #endregion

        #region Client side

        private void OnBossFrameReceived(BossFrameData data) {
            try {
                if (data == null || !IsBossSyncEnabled() || !IsNetworkReady()) {
                    return;
                }
                if (!_hostKnown || _isHost || data.SenderId != _hostId) {
                    return;
                }
                if (string.IsNullOrEmpty(data.SceneName) ||
                    !string.Equals(data.SceneName, _lastSceneName, StringComparison.Ordinal)) {
                    return;
                }
                if (data.Sequence == 0) {
                    return;
                }
                if (_lastBossFrameReceived != 0 && data.Sequence <= _lastBossFrameReceived) {
                    return;
                }
                _lastBossFrameReceived = data.Sequence;
                _lastBossFrameReceivedTime = Time.unscaledTime;

                float now = _lastBossFrameReceivedTime;
                if (_config.SyncBossMovement && data.Transforms != null) {
                    List<BossTransformEntry> transforms = data.Transforms;
                    bool requestedRefresh = false;
                    for (int i = 0; i < transforms.Count; i++) {
                        BossTransformEntry entry = transforms[i];
                        if (entry.Id == 0) {
                            continue;
                        }
                        EntityRef refs;
                        bool hasRef = _entities.TryGetValue(entry.Id, out refs) && refs != null;
                        if (hasRef && !IsBossSyncTrackable(refs)) {
                            _pendingBossTargets.Remove(entry.Id);
                            continue;
                        }
                        BossActor actor;
                        if (!_bossActors.TryGetValue(entry.Id, out actor) || actor == null) {
                            if (hasRef) {
                                actor = EnsureBossActor(refs, true);
                            } else {
                                PendingBossTarget existingPending;
                                bool hadFreshPending =
                                    _pendingBossTargets.TryGetValue(entry.Id, out existingPending) &&
                                    existingPending != null &&
                                    now - existingPending.Time <= BossHostDataTimeout;
                                if (!hadFreshPending && !requestedRefresh) {
                                    // Ask for one scan when an unknown enemy id appears; if the
                                    // entity is still absent, the periodic scan will attach it
                                    // to the pending target. Do not force a scene scan on every
                                    // frame (20 Hz) for an id that never matches locally.
                                    requestedRefresh = true;
                                    RequestOnDemandRefresh();
                                    if (_entities.TryGetValue(entry.Id, out refs) && refs != null &&
                                        IsBossSyncTrackable(refs)) {
                                        hasRef = true;
                                        actor = EnsureBossActor(refs, true);
                                    }
                                }
                            }
                        }
                        if (actor != null) {
                            actor.LastHostDataTime = now;
                            _pendingBossTargets.Remove(entry.Id);
                            SetBossActorTarget(actor, entry, now);
                            FreezeBossBody(actor);
                        } else if (!_entities.ContainsKey(entry.Id)) {
                            // Keep the target briefly so a periodic scan that discovers the
                            // entity can attach it without waiting for the next frame.
                            PendingBossTarget pending = new PendingBossTarget();
                            pending.Entry = entry;
                            pending.Time = now;
                            _pendingBossTargets[entry.Id] = pending;
                        }
                    }
                }

                if (IsBossAttackSyncActive() && data.FsmStates != null) {
                    List<BossFsmStateEntry> states = data.FsmStates;
                    for (int i = 0; i < states.Count; i++) {
                        BossFsmStateEntry entry = states[i];
                        if (entry.Id == 0) {
                            continue;
                        }
                        BossActor actor;
                        if (!_bossActors.TryGetValue(entry.Id, out actor) || actor == null) {
                            EntityRef refs;
                            if (_entities.TryGetValue(entry.Id, out refs) &&
                                IsBossSyncTrackable(refs)) {
                                actor = EnsureBossActor(refs, true);
                            }
                        }
                        if (actor == null) {
                            continue;
                        }
                        // The host is actively addressing this actor even while its attack
                        // replay is suspended locally, so keep it host-backed and tracked.
                        actor.LastHostDataTime = now;
                        if (actor.AttackSyncSuspended) {
                            continue;
                        }
                        BossFsmBinding binding;
                        if (!actor.ByKey.TryGetValue(entry.FsmKey, out binding) || binding == null) {
                            continue;
                        }
                        MarkBossBindingHostData(binding, now);
                        FreezeBossFsm(binding);
                        if (!string.Equals(GetBossFsmStateName(binding), entry.StateName,
                                StringComparison.Ordinal)) {
                            ApplyBossState(binding, entry.StateName, null, true, false,
                                entry.StateVersion);
                        }
                    }
                }
                _diagBossFramesApplied++;
            } catch (Exception e) {
                LogErrorThrottled("applying boss frame", e);
            }
        }

        private void OnBossEventReceived(BossEventData data) {
            try {
                if (data == null || !IsBossSyncEnabled() || !IsNetworkReady()) {
                    return;
                }
                if (!IsBossAttackSyncActive()) {
                    return;
                }
                if (!_hostKnown || _isHost || data.SenderId != _hostId) {
                    return;
                }
                if (string.IsNullOrEmpty(data.SceneName) ||
                    !string.Equals(data.SceneName, _lastSceneName, StringComparison.Ordinal)) {
                    return;
                }
                if (data.EntityId == 0 || string.IsNullOrEmpty(data.StateName) ||
                    string.IsNullOrEmpty(data.FsmKey)) {
                    return;
                }

                BossActor actor;
                if (!_bossActors.TryGetValue(data.EntityId, out actor) || actor == null) {
                    if (!_entities.ContainsKey(data.EntityId)) {
                        float refreshNow = Time.unscaledTime;
                        PendingBossTarget existingPending;
                        bool hadFreshPending =
                            _pendingBossTargets.TryGetValue(data.EntityId, out existingPending) &&
                            existingPending != null &&
                            refreshNow - existingPending.Time <= BossHostDataTimeout;
                        if (!hadFreshPending) {
                            RequestOnDemandRefresh();
                        }
                    }
                    EntityRef refs;
                    if (_entities.TryGetValue(data.EntityId, out refs) &&
                        IsBossSyncTrackable(refs)) {
                        actor = EnsureBossActor(refs, true);
                    }
                }
                if (actor == null) {
                    return;
                }
                float now = Time.unscaledTime;
                actor.LastHostDataTime = now;
                if (actor.AttackSyncSuspended) {
                    return;
                }
                BossFsmBinding binding;
                if (!actor.ByKey.TryGetValue(data.FsmKey, out binding) || binding == null) {
                    return;
                }
                MarkBossBindingHostData(binding, now);
                FreezeBossFsm(binding);
                if (!data.IsSnapshot) {
                    // Optional chain sub-FSMs can legitimately see many short Hit states
                    // while players strike the chains. Do not let those visual events
                    // trip the main boss attack replay safety valve.
                    if (!binding.IsAuxiliary) {
                        TrackBossStateLoad(actor, false);
                    }
                    if (actor.AttackSyncSuspended) {
                        return;
                    }
                }
                ApplyBossState(binding, data.StateName, data.Variables, false,
                    data.IsSnapshot, data.StateVersion);
                if (data.IsSnapshot) {
                    _diagBossSnapshotsApplied++;
                } else {
                    _diagBossEventsApplied++;
                }
            } catch (Exception e) {
                LogErrorThrottled("applying boss state event", e);
            }
        }

        private void SetBossActorTarget(BossActor actor, BossTransformEntry entry, float now) {
            if (actor == null) {
                return;
            }
            actor.TargetPosition = new Vector2(entry.X, entry.Y);
            actor.TargetVelocity = new Vector2(entry.VelocityX, entry.VelocityY);
            actor.TargetRotationZ = entry.RotationZ;
            actor.TargetScaleX = entry.ScaleX;
            actor.TargetReceivedTime = now;
            actor.HasTarget = true;
        }

        private static bool IsNewerBossStateVersion(uint version, uint lastApplied) {
            if (version == 0 || lastApplied == 0) {
                return true;
            }
            return unchecked((int)(version - lastApplied)) > 0;
        }

        private void ApplyBossState(
            BossFsmBinding binding,
            string stateName,
            List<BossVarEntry> variables,
            bool fromFrame,
            bool isSnapshot,
            uint stateVersion
        ) {
            if (binding == null || binding.Fsm == null || string.IsNullOrEmpty(stateName) ||
                !IsBossAttackSyncActive()) {
                return;
            }
            if (binding.Actor != null && binding.Actor.AttackSyncSuspended) {
                return;
            }
            FsmState target;
            if (!binding.StateByName.TryGetValue(stateName, out target) || target == null) {
                return;
            }
            if (isSnapshot) {
                ApplyBossVariableSnapshot(binding, stateName, variables, stateVersion);
                return;
            }
            if (stateVersion != 0 &&
                !IsNewerBossStateVersion(stateVersion, binding.LastAppliedHostVersion)) {
                // A state frame that carries the latest applied version but a different
                // state name means the host changed state without bumping the version
                // (for example while this client was alone in the scene and the host
                // skipped event capture). The frame is the authoritative current state,
                // so allow the normal frame recovery below. An older version, on the
                // other hand, is a delayed frame and must never roll us back.
                bool staleVersionFrame = !(fromFrame &&
                    stateVersion == binding.LastAppliedHostVersion &&
                    !string.Equals(GetBossFsmStateName(binding), stateName,
                        StringComparison.Ordinal));
                if (staleVersionFrame) {
                    // A state frame may have won the race against its reliable event. The
                    // frame cannot carry variables, so apply them if the matching event is
                    // the duplicate, but never execute the state entry a second time.
                    if (!fromFrame && variables != null &&
                        stateVersion == binding.LastAppliedHostVersion) {
                        ApplyBossVariables(binding.Fsm, variables);
                    }
                    return;
                }
            }
            if (!fromFrame && !string.IsNullOrEmpty(binding.PendingRecoveryState) &&
                (stateVersion == 0 ||
                 !IsNewerBossStateVersion(binding.PendingRecoveryVersion, stateVersion))) {
                binding.PendingRecoveryState = null;
            }

            if (!fromFrame && variables != null) {
                ApplyBossVariables(binding.Fsm, variables);
            }

            if (!fromFrame && ConsumeLocalBossState(binding, stateName)) {
                // This entry already ran as a local follow-up (for example a SetState
                // action) of the previous host-forced state. Keep its effects, but do
                // not enter the state and run its actions a second time.
                binding.LastEntryForcedByHost = true;
                binding.LastLocalEntryTime = Time.unscaledTime;
                if (stateVersion != 0) {
                    binding.LastAppliedHostVersion = stateVersion;
                }
                _diagBossStateSkipped++;
                return;
            }

            string current = GetBossFsmStateName(binding);
            bool same = string.Equals(current, stateName, StringComparison.Ordinal);
            if (fromFrame) {
                // Periodic frame is only a state keep-alive / recovery path. Repeated
                // entries of the same state are delivered by reliable BossEvent packets.
                if (!same) {
                    float now = Time.unscaledTime;
                    bool missingIntermediate = stateVersion != 0 &&
                        (binding.LastAppliedHostVersion == 0 ||
                         stateVersion - binding.LastAppliedHostVersion > 1);
                    if (missingIntermediate) {
                        // Reliable state events for intermediate states can arrive just
                        // after the unreliable frame. Give them a short window so an
                        // attack state is not skipped by forcing the final idle state.
                        if (string.IsNullOrEmpty(binding.PendingRecoveryState) ||
                            IsNewerBossStateVersion(stateVersion,
                                binding.PendingRecoveryVersion)) {
                            binding.PendingRecoveryState = stateName;
                            binding.PendingRecoveryVersion = stateVersion;
                            binding.PendingRecoveryTime = now;
                        }
                        return;
                    }
                    if (ForceBossState(binding, stateName) && stateVersion != 0) {
                        binding.LastAppliedHostVersion = stateVersion;
                    }
                }
                return;
            }
            if (!same) {
                if (ForceBossState(binding, stateName) && stateVersion != 0) {
                    binding.LastAppliedHostVersion = stateVersion;
                }
                return;
            }
            if (binding.LastEntryForcedByHost) {
                // Host entered this state again without any client-local entry in between.
                if (ForceBossState(binding, stateName) && stateVersion != 0) {
                    binding.LastAppliedHostVersion = stateVersion;
                }
            } else {
                // The local state action chain already reached this exact state after the
                // previous forced state; replaying it would execute its actions twice.
                _diagBossStateSkipped++;
                if (stateVersion != 0) {
                    binding.LastAppliedHostVersion = stateVersion;
                }
            }
        }

        private void ApplyBossVariableSnapshot(
            BossFsmBinding binding,
            string stateName,
            List<BossVarEntry> variables,
            uint stateVersion
        ) {
            bool newer = IsNewerBossStateVersion(stateVersion, binding.LastAppliedHostVersion);
            if (stateVersion == 0) {
                if (binding.LastAppliedHostVersion != 0) {
                    return;
                }
            } else if (!newer && stateVersion != binding.LastAppliedHostVersion) {
                // A delayed snapshot from before the last applied transition.
                return;
            }
            if (!string.IsNullOrEmpty(binding.PendingRecoveryState) &&
                (stateVersion == 0 ||
                 !IsNewerBossStateVersion(binding.PendingRecoveryVersion, stateVersion))) {
                binding.PendingRecoveryState = null;
            }

            if (variables != null) {
                ApplyBossVariables(binding.Fsm, variables);
            }
            string current = GetBossFsmStateName(binding);
            if (!string.Equals(current, stateName, StringComparison.Ordinal)) {
                // Visibility gap / packet loss or local divergence: restore the host's
                // current state, but do not replay it if we are already in that state.
                if (ForceBossState(binding, stateName) && stateVersion != 0 && newer) {
                    binding.LastAppliedHostVersion = stateVersion;
                }
            } else if (stateVersion != 0 && newer) {
                binding.LastAppliedHostVersion = stateVersion;
            }
        }

        private bool ForceBossState(BossFsmBinding binding, string stateName) {
            if (binding == null || binding.Fsm == null || !IsBossAttackSyncActive()) {
                return false;
            }
            binding.PendingRecoveryState = null;
            binding.LocalEntries.Clear();
            binding.ApplyTopSeen = false;
            binding.AllowNextSwitch = true;
            binding.Applying = true;
            try {
                binding.Fsm.SetState(stateName);
            } catch (Exception e) {
                LogErrorThrottled("forcing boss FSM state", e);
                return false;
            } finally {
                binding.Applying = false;
                binding.ApplyTopSeen = false;
                binding.AllowNextSwitch = false;
            }
            // If the state immediately redirected itself on entry, subsequent host events
            // for that redirected state must be treated as already reached locally.
            binding.LastEntryForcedByHost = string.Equals(
                GetBossFsmStateName(binding),
                stateName,
                StringComparison.Ordinal
            );
            binding.LastLocalEntryTime = Time.unscaledTime;
            _diagBossStateForced++;
            if (!binding.IsAuxiliary && binding.Actor != null) {
                TrackBossStateLoad(binding.Actor, true);
            }
            return true;
        }

        private void TrackBossStateLoad(BossActor actor, bool forced) {
            if (actor == null || actor.AttackSyncSuspended) {
                return;
            }
            float now = Time.unscaledTime;
            float elapsed = now - actor.StateWindowStart;
            if (elapsed >= 1f) {
                // Only adjacent one-second windows count as a sustained breach. A long
                // pause in state traffic resets the streak instead of suspending later
                // because of an old burst.
                if (actor.StateWindowStart > -999f && elapsed <= 2f) {
                    EntityRef loadRefs;
                    bool major = _lastSceneName.StartsWith("GG_", StringComparison.Ordinal) ||
                        (_entities.TryGetValue(actor.Id, out loadRefs) && loadRefs != null &&
                         loadRefs.IsBossLike);
                    bool breach = actor.StateEventsInWindow >
                            (major ? MajorBossStateLimitPerSecond : BossStateEventLimitPerSecond) ||
                        actor.StateForcesInWindow >
                            (major ? MajorBossStateLimitPerSecond : BossStateForceLimitPerSecond);
                    if (breach) {
                        actor.StateBreachWindows++;
                    } else {
                        actor.StateBreachWindows = 0;
                    }
                    if (actor.StateBreachWindows >= (major
                            ? MajorBossBreachWindowsBeforeSuspend
                            : BossStateBreachWindowsBeforeSuspend)) {
                        SuspendBossActorAttackSync(
                            actor,
                            "state flood: events=" + actor.StateEventsInWindow +
                            "/s, forced=" + actor.StateForcesInWindow + "/s"
                        );
                        return;
                    }
                } else {
                    actor.StateBreachWindows = 0;
                }
                actor.StateWindowStart = now;
                actor.StateEventsInWindow = 0;
                actor.StateForcesInWindow = 0;
            }
            if (forced) {
                actor.StateForcesInWindow++;
            } else {
                actor.StateEventsInWindow++;
            }
        }

        private void SuspendBossActorAttackSync(BossActor actor, string reason) {
            if (actor == null || actor.AttackSyncSuspended) {
                return;
            }
            actor.AttackSyncSuspended = true;
            actor.StateWindowStart = -999f;
            actor.StateEventsInWindow = 0;
            actor.StateForcesInWindow = 0;
            actor.StateBreachWindows = 0;
            int restored = 0;
            if (actor.Fsms != null) {
                for (int i = 0; i < actor.Fsms.Count; i++) {
                    BossFsmBinding binding = actor.Fsms[i];
                    if (binding == null) {
                        continue;
                    }
                    binding.PendingRecoveryState = null;
                    binding.LocalEntries.Clear();
                    binding.HasHostData = false;
                    binding.LastEntryForcedByHost = false;
                    if (binding.Frozen) {
                        RestoreBossFsm(binding);
                        restored++;
                    }
                }
            }
            try {
                _log.Warn(
                    "[HpSync] Enemy attack sync suspended in scene " + _lastSceneName +
                    " for entity " + actor.Id + " (" + reason + "). Restored " + restored +
                    " FSM(s); this enemy's movement sync keeps working, its attacks and other enemies run normally."
                );
            } catch (Exception) {
                // Never let a failed safety warning break the game loop.
            }
        }

        private static void ApplyBossVariables(Fsm fsm, List<BossVarEntry> entries) {
            if (fsm == null || entries == null) {
                return;
            }
            FsmVariables vars = fsm.Variables;
            if (vars == null) {
                return;
            }
            for (int i = 0; i < entries.Count; i++) {
                BossVarEntry entry = entries[i];
                if (string.IsNullOrEmpty(entry.Name)) {
                    continue;
                }
                try {
                    switch (entry.Kind) {
                        case 1: {
                            FsmFloat v = vars.FindFsmFloat(entry.Name);
                            if (v != null) {
                                v.Value = entry.F1;
                            }
                            break;
                        }
                        case 2: {
                            FsmInt v = vars.FindFsmInt(entry.Name);
                            if (v != null) {
                                v.Value = entry.I1;
                            }
                            break;
                        }
                        case 3: {
                            FsmBool v = vars.FindFsmBool(entry.Name);
                            if (v != null) {
                                v.Value = entry.I1 != 0;
                            }
                            break;
                        }
                        case 4: {
                            FsmString v = vars.FindFsmString(entry.Name);
                            if (v != null) {
                                v.Value = entry.S1 ?? string.Empty;
                            }
                            break;
                        }
                        case 5: {
                            FsmVector2 v = vars.FindFsmVector2(entry.Name);
                            if (v != null) {
                                v.Value = new Vector2(entry.F1, entry.F2);
                            }
                            break;
                        }
                        case 6: {
                            FsmVector3 v = vars.FindFsmVector3(entry.Name);
                            if (v != null) {
                                v.Value = new Vector3(entry.F1, entry.F2, entry.F3);
                            }
                            break;
                        }
                        case 7: {
                            FsmColor v = vars.FindFsmColor(entry.Name);
                            if (v != null) {
                                v.Value = new Color(entry.F1, entry.F2, entry.F3, entry.F4);
                            }
                            break;
                        }
                        case 8: {
                            FsmQuaternion v = vars.FindFsmQuaternion(entry.Name);
                            if (v != null) {
                                v.Value = new Quaternion(entry.F1, entry.F2, entry.F3, entry.F4);
                            }
                            break;
                        }
                    }
                } catch (Exception) {
                    // A single unexpected variable type must not prevent the state entry.
                }
            }
        }

        private void ProcessPendingBossRecoveries() {
            if (!IsBossAttackSyncActive()) {
                return;
            }
            float now = Time.unscaledTime;
            foreach (BossActor actor in _bossActors.Values) {
                if (actor == null || actor.AttackSyncSuspended) {
                    continue;
                }
                for (int i = 0; i < actor.Fsms.Count; i++) {
                    BossFsmBinding binding = actor.Fsms[i];
                    if (binding == null || binding.Fsm == null || !binding.HasHostData ||
                        string.IsNullOrEmpty(binding.PendingRecoveryState)) {
                        continue;
                    }
                    if (now - binding.PendingRecoveryTime < 0.25f) {
                        continue;
                    }
                    string target = binding.PendingRecoveryState;
                    uint version = binding.PendingRecoveryVersion;
                    binding.PendingRecoveryState = null;
                    if (string.Equals(GetBossFsmStateName(binding), target,
                            StringComparison.Ordinal)) {
                        continue;
                    }
                    if (ForceBossState(binding, target) && version != 0 &&
                        IsNewerBossStateVersion(version, binding.LastAppliedHostVersion)) {
                        binding.LastAppliedHostVersion = version;
                    }
                }
            }
        }

        private void ClientBossTick() {
            if (!IsBossSyncEnabled()) {
                return;
            }
            if (!_hostKnown || _isHost) {
                return;
            }
            UpdateBossTracking();
            ProcessPendingBossRecoveries();
            if (!_config.SyncBossMovement) {
                return;
            }
            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f) {
                return;
            }
            float factor = 1f - Mathf.Exp(-18f * dt);
            if (factor < 0f) {
                factor = 0f;
            } else if (factor > 1f) {
                factor = 1f;
            }
            float now = Time.unscaledTime;
            foreach (BossActor actor in _bossActors.Values) {
                Transform motion = actor == null ? null :
                    (actor.MotionTransform ?? actor.Transform);
                if (motion == null) {
                    continue;
                }
                // A replayed FSM state can assign Rigidbody2D.isKinematic/velocity itself.
                // Keep the puppet kinematic for as long as movement sync owns it.
                if (actor.Body != null && actor.BodyFrozen) {
                    try {
                        if (!actor.Body.isKinematic) {
                            actor.Body.isKinematic = true;
                        }
                        actor.Body.velocity = Vector2.zero;
                    } catch (Exception) {
                        // Ignore a body that was destroyed with the boss.
                    }
                }
                if (!actor.HasTarget ||
                    now - actor.TargetReceivedTime > BossHostDataTimeout) {
                    continue;
                }
                Vector3 position = motion.position;
                float age = now - actor.TargetReceivedTime;
                if (age < 0f) {
                    age = 0f;
                } else if (age > 0.15f) {
                    age = 0.15f;
                }
                Vector2 predicted = actor.TargetPosition + actor.TargetVelocity * age;
                Vector3 target = new Vector3(predicted.x, predicted.y, position.z);
                if ((position - target).sqrMagnitude > 64f) {
                    motion.position = target;
                } else {
                    motion.position = Vector3.Lerp(position, target, factor);
                }

                Vector3 euler = motion.eulerAngles;
                euler.z = Mathf.LerpAngle(euler.z, actor.TargetRotationZ, factor);
                motion.eulerAngles = euler;

                Vector3 scale = motion.localScale;
                if ((scale.x < 0f) != (actor.TargetScaleX < 0f)) {
                    scale.x = actor.TargetScaleX;
                } else {
                    scale.x = Mathf.Lerp(scale.x, actor.TargetScaleX, factor);
                }
                motion.localScale = scale;
            }
        }

        #endregion

        #region Helpers and diagnostics

        private static int EstimateUtf8Bytes(string value) {
            if (string.IsNullOrEmpty(value)) {
                return 0;
            }
            return Encoding.UTF8.GetByteCount(value);
        }

        /// <summary>
        /// Truncates by UTF-8 byte length because the HKMP packet reader rejects strings
        /// whose encoded length exceeds the field's ReadString(maxLength) limit.
        /// </summary>
        private static string TruncateUtf8(string value, int maxBytes) {
            if (string.IsNullOrEmpty(value) || maxBytes <= 0) {
                return string.Empty;
            }
            if (EstimateUtf8Bytes(value) <= maxBytes) {
                return value;
            }
            int bytes = 0;
            int chars = 0;
            while (chars < value.Length) {
                char c = value[chars];
                if (char.IsHighSurrogate(c) && chars + 1 < value.Length &&
                    char.IsLowSurrogate(value[chars + 1])) {
                    if (bytes + 4 > maxBytes) {
                        break;
                    }
                    bytes += 4;
                    chars += 2;
                    continue;
                }
                int size = c < 0x80 ? 1 : (c < 0x800 ? 2 : 3);
                if (bytes + size > maxBytes) {
                    break;
                }
                bytes += size;
                chars++;
            }
            return value.Substring(0, chars);
        }

        private static int EstimateBossFsmStateBytes(BossFsmStateEntry entry) {
            // ulong Id (8) + uint StateVersion (4) + FsmKey string (2 + bytes) +
            // StateName string (2 + bytes).
            return 8 + 4 + 2 + EstimateUtf8Bytes(entry.FsmKey) +
                   2 + EstimateUtf8Bytes(entry.StateName);
        }

        private static int EstimateBossVarBytes(BossVarEntry entry) {
            // Kind (1), Name string (2 + bytes), 4 floats (16), int (4),
            // S1 string (2 + bytes).
            return 1 + 2 + EstimateUtf8Bytes(entry.Name) + 16 + 4 +
                   2 + EstimateUtf8Bytes(entry.S1);
        }

        private string GetBossDiagSuffix() {
            int suspended = 0;
            foreach (BossActor actor in _bossActors.Values) {
                if (actor != null && actor.AttackSyncSuspended) {
                    suspended++;
                }
            }
            return ", bossActors=" + _bossActors.Count +
                   ", bossFsms=" + _bossFsms.Count +
                   ", bossFramesSent=" + _diagBossFramesSent +
                   ", bossFramesApplied=" + _diagBossFramesApplied +
                   ", bossEventsSent=" + _diagBossEventsSent +
                   ", bossEventsApplied=" + _diagBossEventsApplied +
                   ", bossSnapshotsSent=" + _diagBossSnapshotsSent +
                   ", bossSnapshotsApplied=" + _diagBossSnapshotsApplied +
                   ", bossStateForced=" + _diagBossStateForced +
                   ", bossStateSkipped=" + _diagBossStateSkipped +
                   ", bossAttackSuspendedActors=" + suspended;
        }

        #endregion
    }
}
