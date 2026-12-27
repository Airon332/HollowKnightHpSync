using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Hkmp.Api.Client;
using Hkmp.Api.Client.Networking;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using Modding;
using On;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnitySceneManager = UnityEngine.SceneManagement.SceneManager;

namespace HpSync {
    /// <summary>
    /// Client-side runtime for HKMP v2.4.3.
    ///
    /// HKMP 2.4.3 only syncs player entities and the False Knight; it has no public API for
    /// arbitrary enemies' HP. This engine adds host-authoritative health on top of it:
    ///  - the addon server picks the lowest player ID in each gameplay scene as HP-sync host;
    ///  - enemy identity is a stable 64-bit hash of (scene name, GameObject hierarchy path);
    ///  - only the host applies damage requests and publishes complete HP snapshots;
    ///  - non-hosts let their local puppet play the hit feedback, restore the puppet's HP and
    ///    ask the host to adjudicate; snapshots then apply authoritative HP and deaths.
    /// </summary>
    public partial class ClientSyncEngine {
        private readonly ClientAddon _addon;
        private readonly IClientApi _api;
        private readonly Hkmp.Logging.ILogger _log;
        private readonly HpSyncConfig _config;

        private IClientAddonNetworkSender<C2SPacketId> _sender;
        private IClientAddonNetworkReceiver<S2CPacketId> _receiver;

        // The only HKMP reflection used: Addon.Id tells us whether addon negotiation with the
        // server has finished, so we do not attempt to send before HKMP is ready.
        private bool _addonReady;
        private PropertyInfo _addonIdProp;
        private FieldInfo _addonIdField;

        private Dictionary<ulong, EntityRef> _entities = new Dictionary<ulong, EntityRef>();
        private Dictionary<HealthManager, ulong> _hmIds =
            new Dictionary<HealthManager, ulong>(ReferenceComparer<HealthManager>.Instance);
        // Reused scan buffers so the periodic refresh does not allocate new dictionaries.
        private Dictionary<ulong, EntityRef> _scratchEntities = new Dictionary<ulong, EntityRef>();
        private Dictionary<HealthManager, ulong> _scratchHmIds =
            new Dictionary<HealthManager, ulong>(ReferenceComparer<HealthManager>.Instance);
        // Building a hierarchy path is the expensive part of a scan. Cache it per
        // HealthManager and only recompute when the object is newly discovered or reparented.
        private readonly Dictionary<HealthManager, EntityRef> _entityCache =
            new Dictionary<HealthManager, EntityRef>(ReferenceComparer<HealthManager>.Instance);
        private readonly List<HealthManager> _scanBuffer = new List<HealthManager>();
        private readonly HashSet<ulong> _presentIds = new HashSet<ulong>();
        private readonly Stopwatch _scanWatch = new Stopwatch();
        private float _lastScanMs;
        private int _lastScanHealthManagers;
        private int _lastScanNewEntities;
        private int _diagScans;
        private int _diagSkippedBench;
        private int _diagSnapshotsSent;
        private int _diagSnapshotsApplied;
        private int _diagRequestsSent;
        private int _diagRequestsApplied;
        private float _lastDiagLogTime = -999f;
        private const float OnDemandScanMinInterval = 0.25f;

        // Server-assigned scene state.
        private bool _hostKnown;
        private bool _isHost;
        private ushort _hostId;
        private int _sceneMemberCount = -1;
        private uint _lastSnapshotSeq;

        // Host-only state.
        private readonly Dictionary<ulong, int> _knownMaxHp = new Dictionary<ulong, int>();
        private readonly HashSet<ulong> _syncedIds = new HashSet<ulong>();
        private readonly HashSet<ulong> _promotedIds = new HashSet<ulong>();
        private readonly Dictionary<ulong, int> _lastSentHp = new Dictionary<ulong, int>();
        // Entities for which the host observed a death. They stay in the snapshot table as
        // dead even if the host's GameObject is destroyed before the next snapshot is built.
        private readonly HashSet<ulong> _pendingDead = new HashSet<ulong>();
        private bool _wasHost;
        private bool _forceSnapshot;
        private uint _snapshotSequence;
        private float _lastSnapshotSentTime = -999f;

        // Non-host-only state.
        private Dictionary<ulong, AuthHp> _authoritative = new Dictionary<ulong, AuthHp>();
        private bool _applyingRemoteHit;
        // Bosses with a scripted "special death" (hasSpecialDeath) do not set isDead when
        // Die() is called; make sure a repeated dead snapshot does not re-trigger their
        // NonFatalHit/death sequence over and over.
        private readonly HashSet<HealthManager> _deathTriggered =
            new HashSet<HealthManager>(ReferenceComparer<HealthManager>.Instance);

        // Bookkeeping.
        private string _lastSceneName = string.Empty;
        private string _lastRegisteredScene = string.Empty;
        private float _lastRegisterTime = -999f;
        private float _lastRefreshTime = -999f;
        private float _lastActualScanTime = -999f;
        private int _lastErrorLogTick;

        private struct AuthHp {
            public int Hp;
            public bool IsDead;
        }

        private sealed class EntityRef {
            public ulong Id;
            public HealthManager Hm;
            public string Name;
            public string Path;
            public Transform Transform;
            public Transform Parent;
            public bool IsBossLike;
            public bool IsLarge;
            public bool IsExtra;
            public bool IsPassive;
            public Transform MotionTransform;
            public Rigidbody2D Body;
            public int MotionDepth;
        }

        private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class {
            public static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();

            public bool Equals(T x, T y) {
                return object.ReferenceEquals(x, y);
            }

            public int GetHashCode(T obj) {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }

        public ClientSyncEngine(ClientAddon addon, IClientApi api, Hkmp.Logging.ILogger log) {
            _addon = addon;
            _api = api;
            _log = log;
            _config = HpSyncConfig.Current;
            _lastErrorLogTick = Environment.TickCount - 5000;
            ResolveAddonIdMembers();
        }

        private void ResolveAddonIdMembers() {
            try {
                Type addonBase = typeof(Hkmp.Api.Addon.Addon);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _addonIdProp = addonBase.GetProperty("Id", flags);
                _addonIdField = addonBase.GetField("<Id>k__BackingField", flags);
                if (_addonIdProp == null && _addonIdField == null) {
                    LogErrorThrottled(
                        "reflecting HKMP Addon.Id",
                        new InvalidOperationException("Addon.Id property/backing field was not found")
                    );
                }
            } catch (Exception e) {
                LogErrorThrottled("resolving HKMP addon members", e);
            }
        }

        /// <summary>
        /// Registers network handlers, game hooks and events. Called once from the addon.
        /// </summary>
        public void Initialize() {
            _sender = _api.NetClient.GetNetworkSender<C2SPacketId>(_addon);
            _receiver = _api.NetClient.GetNetworkReceiver<S2CPacketId>(
                _addon,
                new Func<S2CPacketId, IPacketData>(InstantiateS2C)
            );

            _receiver.RegisterPacketHandler<DamageRequestData>(
                S2CPacketId.DamageRequest,
                OnDamageRequest
            );
            _receiver.RegisterPacketHandler<HpSnapshotData>(
                S2CPacketId.HpSnapshot,
                OnHpSnapshot
            );
            _receiver.RegisterPacketHandler<SceneStateData>(
                S2CPacketId.SceneState,
                OnSceneState
            );

            _api.ClientManager.ConnectEvent += OnConnectionChanged;
            _api.ClientManager.DisconnectEvent += OnConnectionChanged;

            UnitySceneManager.activeSceneChanged += OnActiveSceneChanged;
            ModHooks.HeroUpdateHook += OnHeroUpdate;

            On.HealthManager.Hit += OnHealthManagerHit;
            On.HealthManager.ApplyExtraDamage += OnHealthManagerApplyExtraDamage;
            On.HealthManager.Die += OnHealthManagerDie;

            if (_config.SuppressHostSoulGain) {
                ModHooks.SoulGainHook += OnSoulGainHook;
            }

            InitializeBossSync();
            InitializeEncounterSync();
            InitializeElevatorSync();
            InitializeCoopFeatures();

            _log.Info(
                "[HpSync] Client engine initialized. scope=" + _config.Scope +
                ", snapshotInterval=" + _config.SnapshotIntervalMs + "ms, " +
                "largeHpThreshold=" + _config.LargeHpThreshold +
                ", scanInterval=" + _config.ScanIntervalMs + "ms, " +
                "skipScanAtBench=" + _config.SkipScanAtBench +
                ", bossMovement=" + _config.SyncBossMovement +
                ", bossAttacks=" + _config.SyncBossAttacks +
                ", bossSubFsms=" + _config.SyncBossSubFsms +
                ", bossInterval=" + _config.BossUpdateIntervalMs + "ms" +
                ", syncElevators=" + _config.SyncElevators +
                ", diagnostics=" + _config.VerboseLogging
            );
        }

        private static IPacketData InstantiateS2C(S2CPacketId id) {
            switch (id) {
                case S2CPacketId.DamageRequest:
                    return new PacketDataCollection<DamageRequestData>();
                case S2CPacketId.HpSnapshot:
                    return new HpSnapshotData();
                case S2CPacketId.SceneState:
                    return new SceneStateData();
                case S2CPacketId.BossFrame:
                    return new BossFrameData();
                case S2CPacketId.BossEvent:
                    return new PacketDataCollection<BossEventData>();
                case S2CPacketId.EncounterStartRequest:
                    return new EncounterStartRequestData();
                case S2CPacketId.EncounterState:
                    return new EncounterStateData();
                case S2CPacketId.EncounterReward:
                    return new EncounterRewardData();
                case S2CPacketId.ElevatorFrame:
                    return new ElevatorFrameData();
                case S2CPacketId.BossCredit:
                    return new PacketDataCollection<BossCreditData>();
                case S2CPacketId.ElevatorCall:
                    return new PacketDataCollection<ElevatorCallData>();
                case S2CPacketId.CoopSignal:
                    return new PacketDataCollection<CoopSignalData>();
                default:
                    throw new ArgumentOutOfRangeException("id");
            }
        }

        #region Connection, scene and update loop

        private bool IsNetworkReady() {
            try {
                if (_api == null || _api.NetClient == null || !_api.NetClient.IsConnected) {
                    return false;
                }
                if (_addonReady) {
                    return true;
                }
                if (_addonIdProp == null && _addonIdField == null) {
                    // Still allow attempts; HKMP will report errors if it really is not ready.
                    return true;
                }
                object id = _addonIdProp != null
                    ? _addonIdProp.GetValue(_addon, null)
                    : _addonIdField.GetValue(_addon);
                _addonReady = id != null;
                return _addonReady;
            } catch (Exception) {
                return false;
            }
        }

        private static string GetActiveSceneName() {
            try {
                string name = UnitySceneManager.GetActiveScene().name;
                return name ?? string.Empty;
            } catch (Exception) {
                return string.Empty;
            }
        }

        private void OnConnectionChanged() {
            _addonReady = false;
            ClearGameplayState();
            ClearEncounterNetworkState();
            _lastSceneName = string.Empty;
            _lastRegisteredScene = string.Empty;
            _lastRegisterTime = -999f;
        }

        private void OnActiveSceneChanged(Scene oldScene, Scene newScene) {
            ResetSceneState();
        }

        private void ResetSceneState() {
            try {
                // Victory flags set right before a warp still belong to the old room.
                if (_config.ShareBossCredit) {
                    PollBossCredit(_lastSceneName);
                }
            } catch (Exception e) {
                LogErrorThrottled("flushing boss credit", e);
            }
            ClearGameplayState();
            _lastSceneName = GetActiveSceneName();
            _lastRegisteredScene = string.Empty;
            _lastRegisterTime = -999f;
        }

        private void ClearGameplayState() {
            ClearBossSyncState();
            ClearElevatorSyncState();
            ClearEncounterSceneState();
            ClearCoopSceneState();
            _entities.Clear();
            _hmIds.Clear();
            _scratchEntities.Clear();
            _scratchHmIds.Clear();
            _entityCache.Clear();
            _presentIds.Clear();
            _hostKnown = false;
            _isHost = false;
            _hostId = 0;
            _sceneMemberCount = -1;
            _lastSnapshotSeq = 0;

            _knownMaxHp.Clear();
            _syncedIds.Clear();
            _promotedIds.Clear();
            _lastSentHp.Clear();
            _pendingDead.Clear();
            _wasHost = false;
            _forceSnapshot = false;
            _snapshotSequence = 0;
            _lastSnapshotSentTime = -999f;

            _authoritative.Clear();
            _deathTriggered.Clear();
            _lastRefreshTime = -999f;
            _lastActualScanTime = -999f;
            _lastScanMs = 0f;
            _lastScanHealthManagers = 0;
            _lastScanNewEntities = 0;
        }

        private static bool IsAtBench() {
            try {
                PlayerData data = PlayerData.instance;
                return data != null && data.atBench;
            } catch (Exception) {
                return false;
            }
        }

        private void OnHeroUpdate() {
            try {
                string sceneName = GetActiveSceneName();
                if (!string.Equals(sceneName, _lastSceneName, StringComparison.Ordinal)) {
                    ResetSceneState();
                }

                if (!IsNetworkReady()) {
                    _hostKnown = false;
                    _isHost = false;
                    _wasHost = false;
                    ReleaseAllFrozenElevators();
                    // Victories earned while offline must not be shared after reconnecting.
                    ForgetBossCredit();
                    return;
                }
                if (string.IsNullOrEmpty(sceneName)) {
                    return;
                }

                float now = Time.unscaledTime;

                // Register immediately on scene entry, retry quickly until the server answers,
                // then send a low-frequency heartbeat so a missed state message can never
                // leave us without a host role.
                float registerInterval = _hostKnown ? 10f : 0.5f;
                bool sceneChanged = !string.Equals(_lastRegisteredScene, sceneName, StringComparison.Ordinal);
                if (sceneChanged || now - _lastRegisterTime >= registerInterval) {
                    _lastRegisterTime = now;
                    _lastRegisteredScene = sceneName;
                    SendSceneRegister(sceneName);
                }

                EncounterTick(sceneName, now);
                BossCreditTick(sceneName, now);
                GhostStartTick(sceneName, now);

                // Do not run the expensive whole-scene walk every frame or during the
                // bench/charm-menu pause. Hits from entities we have not seen yet still
                // trigger a throttled on-demand refresh.
                float scanInterval = _config.ScanIntervalMs / 1000f;
                if (now - _lastRefreshTime >= scanInterval) {
                    if (_config.SkipScanAtBench && IsAtBench()) {
                        _diagSkippedBench++;
                        _lastRefreshTime = now;
                    } else {
                        RefreshEntities();
                    }
                }

                if (!_hostKnown) {
                    _wasHost = false;
                    ReleaseAllFrozenElevators();
                    return;
                }

                if (_isHost) {
                    bool becameHost = !_wasHost;
                    _wasHost = true;
                    if (becameHost) {
                        PrepareHostTakeover();
                    }
                    HostTick(becameHost);
                } else {
                    _wasHost = false;
                    ClientBossTick();
                    ClientElevatorTick();
                }
            } catch (Exception e) {
                LogErrorThrottled("update", e);
            } finally {
                LogDiagnosticsIfDue();
            }
        }

        private void SendSceneRegister(string sceneName) {
            if (_sender == null) {
                return;
            }
            try {
                SceneRegisterData data = new SceneRegisterData();
                data.SceneName = sceneName;
                _sender.SendSingleData(C2SPacketId.SceneRegister, data);
            } catch (Exception e) {
                LogErrorThrottled("sending scene registration", e);
            }
        }

        private void OnSceneState(SceneStateData data) {
            try {
                if (data == null || _config == null) {
                    return;
                }
                if (!IsNetworkReady()) {
                    return;
                }
                string activeScene = GetActiveSceneName();
                if (string.IsNullOrEmpty(activeScene) || string.IsNullOrEmpty(data.SceneName) ||
                    !string.Equals(data.SceneName, activeScene, StringComparison.Ordinal)) {
                    return;
                }

                bool hadHost = _hostKnown;
                bool wasHost = _isHost;
                ushort oldHostId = _hostId;
                int oldCount = _sceneMemberCount;
                bool stateChanged = !hadHost || wasHost != data.IsHost ||
                                    oldHostId != data.HostId || oldCount != data.MemberCount;

                _hostKnown = true;
                _isHost = data.IsHost;
                _hostId = data.HostId;
                _sceneMemberCount = data.MemberCount;

                if (hadHost && (wasHost != data.IsHost ||
                    (!data.IsHost && oldHostId != data.HostId))) {
                    // Restore the local boss copies before taking a different role: the
                    // new host must run its own AI, and a client of a new host must not
                    // keep frozen transitions from the previous authority.
                    ResetBossSyncState();
                    RestoreBossTargets();
                    // Same for lifts: becoming the host must release frozen lift FSMs so
                    // local call levers work again, and a new client host resets targets
                    // and sequence tracking.
                    ResetElevatorSyncState();
                }

                if (_isHost) {
                    bool hostChanged = !hadHost || !wasHost;
                    bool membershipChanged = hadHost && wasHost && data.MemberCount != oldCount;
                    if (hostChanged || membershipChanged) {
                        _forceSnapshot = true;
                        _lastSentHp.Clear();
                        _lastSnapshotSentTime = -999f;
                    }
                } else {
                    bool hostChanged = !hadHost || wasHost || oldHostId != data.HostId;
                    if (wasHost) {
                        // Drop host-only tracking when another player takes authority. Keep
                        // _knownMaxHp: it is the observed max HP of this scene's entities and
                        // is also used by the client to evaluate the HP threshold scope.
                        _syncedIds.Clear();
                        _promotedIds.Clear();
                        _pendingDead.Clear();
                    }
                    _wasHost = false;
                    _forceSnapshot = false;
                    _lastSentHp.Clear();
                    _lastSnapshotSentTime = -999f;
                    if (hostChanged) {
                        // Ignore remaining snapshots/requests from the previous authority
                        // until the new host has published a complete table.
                        _lastSnapshotSeq = 0;
                        _authoritative.Clear();
                    }
                }

                if (_config.VerboseLogging && stateChanged) {
                    _log.Info(
                        "[HpSync] Scene state: scene=" + data.SceneName + ", members=" + data.MemberCount +
                        ", hostId=" + data.HostId + ", localIsHost=" + data.IsHost
                    );
                }
            } catch (Exception e) {
                LogErrorThrottled("handling scene state", e);
            }
        }

        private void PrepareHostTakeover() {
            // We may have been a non-host receiving authoritative HP from the previous host.
            // Keep those entities in scope and seed their observed max HP, otherwise an
            // entity that is now below LargeHpThreshold would silently stop syncing.
            foreach (KeyValuePair<ulong, AuthHp> pair in _authoritative) {
                ulong id = pair.Key;
                AuthHp auth = pair.Value;
                if (auth.IsDead) {
                    // Local copies of dead entities are often already destroyed, so retain
                    // the death entry without requiring a live HealthManager here.
                    _promotedIds.Add(id);
                    _pendingDead.Add(id);
                    _syncedIds.Add(id);
                    continue;
                }
                EntityRef refs;
                if (!_entities.TryGetValue(id, out refs) || refs == null || refs.Hm == null) {
                    continue;
                }
                _promotedIds.Add(id);
                int maxSeen;
                if (!_knownMaxHp.TryGetValue(id, out maxSeen)) {
                    maxSeen = 0;
                }
                if (auth.Hp > maxSeen) {
                    maxSeen = auth.Hp;
                }
                _knownMaxHp[id] = maxSeen;
            }
            _authoritative.Clear();
            _lastSnapshotSeq = 0;
            _snapshotSequence = 0;
            _lastSentHp.Clear();
            _forceSnapshot = true;
            _lastSnapshotSentTime = -999f;

            if (_config.VerboseLogging) {
                _log.Info("[HpSync] Local player became HP-sync host; publishing snapshots");
            }
        }

        #endregion

        #region Entity discovery and stable identity

        private void RefreshEntities() {
            _lastRefreshTime = Time.unscaledTime;
            _scratchEntities.Clear();
            _scratchHmIds.Clear();
            _lastScanNewEntities = 0;
            _scanWatch.Reset();
            _scanWatch.Start();
            bool completed = false;

            try {
                // Walk every loaded scene: Hollow Knight loads many boss arenas ("*_boss")
                // additively next to the active room scene.
                int sceneCount = UnitySceneManager.sceneCount;
                for (int s = 0; s < sceneCount; s++) {
                    Scene scene = UnitySceneManager.GetSceneAt(s);
                    if (!scene.isLoaded) {
                        continue;
                    }
                    ScanScene(scene);
                }
                completed = true;
            } catch (Exception e) {
                LogErrorThrottled("scanning scene entities", e);
            } finally {
                _scanWatch.Stop();
            }

            _lastActualScanTime = Time.unscaledTime;
            _lastScanMs = (float)_scanWatch.Elapsed.TotalMilliseconds;
            if (!completed) {
                // Keep the last valid table if the scene could not be enumerated.
                return;
            }

            // Swap the preallocated buffers instead of allocating new dictionaries every scan.
            Dictionary<ulong, EntityRef> oldEntities = _entities;
            _entities = _scratchEntities;
            _scratchEntities = oldEntities;
            Dictionary<HealthManager, ulong> oldHmIds = _hmIds;
            _hmIds = _scratchHmIds;
            _scratchHmIds = oldHmIds;
            _scratchEntities.Clear();
            _scratchHmIds.Clear();

            _lastScanHealthManagers = _entities.Count;
            _diagScans++;
            PruneEntityCacheIfNeeded();

            if (!_isHost && _authoritative.Count > 0) {
                foreach (KeyValuePair<ulong, EntityRef> pair in _entities) {
                    AuthHp auth;
                    if (pair.Value != null && pair.Value.Hm != null &&
                        _authoritative.TryGetValue(pair.Key, out auth)) {
                        ApplyAuthoritative(pair.Value.Hm, auth);
                    }
                }
            }

            // Track the highest HP ever observed on every peer. The host needs it for the
            // HP-threshold scope, and a non-host needs the same value to agree with the
            // host about which enemies are eligible for movement/FSM sync.
            foreach (KeyValuePair<ulong, EntityRef> pair in _entities) {
                EntityRef refs = pair.Value;
                if (refs == null || refs.Hm == null) {
                    continue;
                }
                int observedHp = 0;
                try {
                    observedHp = refs.Hm.hp;
                } catch (Exception) {
                    observedHp = 0;
                }
                if (observedHp < 0) {
                    observedHp = 0;
                }
                int maxSeen;
                if (!_knownMaxHp.TryGetValue(pair.Key, out maxSeen) || observedHp > maxSeen) {
                    _knownMaxHp[pair.Key] = observedHp;
                }
            }
        }

        /// <summary>
        /// A hit for an entity not present in the cached table asks for an immediate scan,
        /// but never more often than a few times per second. Before this throttle a burst of
        /// hits (for example from damage-dealing charms) could walk the whole scene per hit.
        /// </summary>
        private void RequestOnDemandRefresh() {
            if (Time.unscaledTime - _lastActualScanTime >= OnDemandScanMinInterval) {
                RefreshEntities();
            }
        }

        private EntityRef GetOrBuildEntityRef(
            HealthManager hm,
            Transform transform,
            GameObject go,
            GameObject[] roots,
            string sceneName
        ) {
            string currentName = go.name ?? string.Empty;
            Transform parent = transform.parent;
            EntityRef cached;
            if (_entityCache.TryGetValue(hm, out cached) && cached != null &&
                object.ReferenceEquals(cached.Transform, transform) &&
                object.ReferenceEquals(cached.Parent, parent) &&
                string.Equals(cached.Name, currentName, StringComparison.Ordinal)) {
                return cached;
            }

            string path = BuildEntityPath(transform, roots);
            ulong id = ComputeEntityId(sceneName, path);
            EntityRef refs = new EntityRef();
            refs.Id = id;
            refs.Hm = hm;
            refs.Name = currentName;
            refs.Path = path;
            refs.Transform = transform;
            refs.Parent = parent;
            refs.IsBossLike = BossTypes.IsBoss(currentName) || BossTypes.IsBoss(path);
            refs.IsLarge = BossTypes.IsLarge(currentName) || BossTypes.IsLarge(path);
            refs.IsPassive = BossTypes.IsPassiveEnemy(currentName);
            refs.IsExtra = MatchesExtraNames(refs);
            refs.MotionTransform = ResolveBossMotionTransform(transform, out refs.Body);
            refs.MotionDepth = ComputeMotionDepth(transform, refs.MotionTransform);
            _entityCache[hm] = refs;
            _lastScanNewEntities++;
            return refs;
        }

        private static int ComputeMotionDepth(Transform origin, Transform motion) {
            if (origin == null || motion == null || object.ReferenceEquals(origin, motion)) {
                return 0;
            }
            Transform current = origin;
            int depth = 0;
            while (current != null && depth < 32) {
                if (object.ReferenceEquals(current, motion)) {
                    return depth;
                }
                current = current.parent;
                depth++;
            }
            return depth;
        }

        private void PruneEntityCacheIfNeeded() {
            if (_entityCache.Count <= _hmIds.Count * 2 + 64) {
                return;
            }
            List<HealthManager> gone = new List<HealthManager>();
            foreach (HealthManager hm in _entityCache.Keys) {
                if (!_hmIds.ContainsKey(hm)) {
                    gone.Add(hm);
                }
            }
            for (int i = 0; i < gone.Count; i++) {
                _entityCache.Remove(gone[i]);
            }
        }

        private void ScanScene(Scene scene) {
            string sceneName = scene.name ?? string.Empty;
            GameObject[] roots = scene.GetRootGameObjects();
            for (int r = 0; r < roots.Length; r++) {
                GameObject root = roots[r];
                if (root == null || !root.activeInHierarchy) {
                    continue;
                }
                // Native lookup into a reused list instead of a managed walk over every
                // Transform; includeInactive=false keeps the old activeInHierarchy rule.
                root.GetComponentsInChildren<HealthManager>(false, _scanBuffer);
                for (int i = 0; i < _scanBuffer.Count; i++) {
                    HealthManager hm = _scanBuffer[i];
                    if (hm == null || !hm.enabled) {
                        continue;
                    }
                    try {
                        EntityRef refs = GetOrBuildEntityRef(
                            hm, hm.transform, hm.gameObject, roots, sceneName);
                        if (refs != null && !_scratchEntities.ContainsKey(refs.Id)) {
                            _scratchEntities[refs.Id] = refs;
                            _scratchHmIds[hm] = refs.Id;
                        }
                    } catch (Exception) {
                        // Object destroyed mid-scan; the next refresh picks it up.
                    }
                }
            }
            _scanBuffer.Clear();
        }

        /// <summary>
        /// Builds a hierarchy key that is identical on every client: parent path plus each
        /// object's name and its ordinal among siblings that have the same name. Absolute
        /// sibling indexes are avoided so unrelated spawned objects do not shift keys.
        /// </summary>
        private static string BuildEntityPath(Transform transform, GameObject[] roots) {
            List<string> parts = new List<string>();
            Transform current = transform;
            int guard = 0;
            while (current != null && guard < 256) {
                guard++;
                GameObject go = current.gameObject;
                string name = go == null ? string.Empty : (go.name ?? string.Empty);

                int ordinal = 0;
                Transform parent = current.parent;
                if (parent != null) {
                    int siblings = parent.childCount;
                    for (int i = 0; i < siblings; i++) {
                        Transform sibling = parent.GetChild(i);
                        if (sibling == current) {
                            break;
                        }
                        if (sibling == null) {
                            continue;
                        }
                        GameObject siblingGo = sibling.gameObject;
                        if (siblingGo != null && string.Equals(siblingGo.name ?? string.Empty, name, StringComparison.Ordinal)) {
                            ordinal++;
                        }
                    }
                } else if (roots != null) {
                    for (int i = 0; i < roots.Length; i++) {
                        GameObject root = roots[i];
                        if (root == null) {
                            continue;
                        }
                        if (root.transform == current) {
                            break;
                        }
                        if (string.Equals(root.name ?? string.Empty, name, StringComparison.Ordinal)) {
                            ordinal++;
                        }
                    }
                }

                parts.Add(name.Length.ToString() + ":" + name + "#" + ordinal.ToString());
                current = parent;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private static ulong ComputeEntityId(string sceneName, string path) {
            // FNV-1a 64-bit over scene name + hierarchy path (UTF-16 code units).
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offset;
            string key = (sceneName ?? string.Empty) + "|" + (path ?? string.Empty);
            for (int i = 0; i < key.Length; i++) {
                char c = key[i];
                hash ^= (byte)(c & 0xFF);
                hash *= prime;
                hash ^= (byte)((c >> 8) & 0xFF);
                hash *= prime;
            }
            return hash;
        }

        #endregion

        #region Host: scope and snapshots

        private bool IsInScope(EntityRef refs, int maxHp) {
            if (refs == null) {
                return false;
            }
            string scope = _config.Scope ?? string.Empty;
            if (string.Equals(scope, "All", StringComparison.OrdinalIgnoreCase)) {
                return true;
            }

            bool boss = refs.IsBossLike;
            bool large = refs.IsLarge;
            bool extra = refs.IsExtra;

            if (string.Equals(scope, "BossesOnly", StringComparison.OrdinalIgnoreCase)) {
                return boss || extra;
            }
            return boss || large || extra || maxHp >= _config.LargeHpThreshold;
        }

        private int GetEffectiveMaxHp(EntityRef refs) {
            int max = 0;
            if (refs == null) {
                return 0;
            }
            int stored;
            if (_knownMaxHp.TryGetValue(refs.Id, out stored) && stored > max) {
                max = stored;
            }
            AuthHp auth;
            if (_authoritative.TryGetValue(refs.Id, out auth) && auth.Hp > max) {
                max = auth.Hp;
            }
            if (refs.Hm != null) {
                try {
                    int hp = refs.Hm.hp;
                    if (hp > max) {
                        max = hp;
                    }
                } catch (Exception) {
                    // Ignore a destroyed HealthManager; the entity is about to be pruned.
                }
            }
            return max;
        }

        /// <summary>
        /// An entity that is alive and is an actual enemy/actor rather than ambient scenery.
        /// Passive targets still follow the normal HP scope, but never movement/FSM sync.
        /// </summary>
        private bool IsBossSyncTrackable(EntityRef refs) {
            if (refs == null || refs.Hm == null || _config == null) {
                return false;
            }
            HealthManager hm = refs.Hm;
            if (hm.isDead || hm.hp <= 0) {
                return false;
            }
            if (refs.IsPassive) {
                return false;
            }
            return true;
        }

        /// <summary>
        /// Whether an entity may have movement/FSM synchronization. This mirrors the HP
        /// scope (plus host takeover promotions) and excludes ambient/passive targets.
        /// HP snapshots themselves remain governed by the existing scope rules.
        /// </summary>
        private bool IsBossSyncEligible(EntityRef refs) {
            if (!IsBossSyncTrackable(refs)) {
                return false;
            }
            if (_promotedIds.Contains(refs.Id)) {
                return true;
            }
            return IsInScope(refs, GetEffectiveMaxHp(refs));
        }

        private bool MatchesExtraNames(EntityRef refs) {
            string[] extras = _config.ExtraSyncedNames;
            if (extras == null) {
                return false;
            }
            for (int i = 0; i < extras.Length; i++) {
                string extra = extras[i];
                if (string.IsNullOrEmpty(extra)) {
                    continue;
                }
                extra = extra.Trim();
                if (extra.Length == 0) {
                    continue;
                }
                if (refs.Name != null && refs.Name.IndexOf(extra, StringComparison.OrdinalIgnoreCase) >= 0) {
                    return true;
                }
                if (refs.Path != null && refs.Path.IndexOf(extra, StringComparison.OrdinalIgnoreCase) >= 0) {
                    return true;
                }
            }
            return false;
        }

        private static int CompareHpEntries(HpEntry a, HpEntry b) {
            return a.Id.CompareTo(b.Id);
        }

        private void HostTick(bool becameHost) {
            float now = Time.unscaledTime;

            // Encounter state is server-global and must be maintained even with one local
            // player in the arena: it is what locks the boss room for other players.
            HostEncounterTick(now);
            // Vertical lifts are published only while at least two players share the
            // scene; HostElevatorTick checks the member count and SyncElevators itself.
            HostElevatorTick(now);

            // With no other players in the scene nobody can consume a snapshot. Avoid all
            // per-frame table construction on a solo host; when somebody joins, the server
            // sends a new SceneState with a larger MemberCount and _forceSnapshot is set.
            if (_sceneMemberCount <= 1) {
                _pendingBossEvents.Clear();
                RestoreBossTargets();
                return;
            }

            _presentIds.Clear();

            // Update maximum observed HP and re-evaluate the scope for each present entity.
            foreach (KeyValuePair<ulong, EntityRef> pair in _entities) {
                EntityRef refs = pair.Value;
                if (refs == null || refs.Hm == null) {
                    continue;
                }
                HealthManager hm = refs.Hm;
                if (hm == null) {
                    continue;
                }
                ulong id = refs.Id;
                _presentIds.Add(id);

                int hp = hm.hp;
                if (hm.isDead || hp < 0) {
                    hp = 0;
                }
                int maxSeen;
                if (!_knownMaxHp.TryGetValue(id, out maxSeen)) {
                    maxSeen = 0;
                }
                if (hp > maxSeen) {
                    maxSeen = hp;
                }
                _knownMaxHp[id] = maxSeen;

                bool inScope = _promotedIds.Contains(id) || IsInScope(refs, maxSeen);
                if (inScope) {
                    _syncedIds.Add(id);
                } else {
                    _syncedIds.Remove(id);
                }
            }

            // A death observed while the entity still exists is recorded here as well.
            // Disappearance alone is NOT treated as death: Hollow Knight deactivates rooms
            // within the same scene, and marking those enemies dead would kill the copies
            // that another player still has active in that room.
            foreach (ulong id in _syncedIds) {
                EntityRef refs;
                if (_entities.TryGetValue(id, out refs) && refs != null && refs.Hm != null) {
                    HealthManager hm = refs.Hm;
                    if (hm.isDead || hm.hp <= 0) {
                        _pendingDead.Add(id);
                    } else {
                        _pendingDead.Remove(id);
                    }
                }
            }
            // Pending dead entities count as present so their table entry is retained until
            // the scene changes, even if the host's copy no longer exists.
            foreach (ulong id in _pendingDead) {
                _presentIds.Add(id);
            }

            // Drop entities that disappeared from the local scene.
            PruneMissing(_knownMaxHp, _presentIds);
            PruneMissing(_lastSentHp, _presentIds);
            PruneMissing(_syncedIds, _presentIds);
            PruneMissing(_promotedIds, _presentIds);

            // Boss transforms and FSM transitions are independent of HP snapshot timing.
            // Run after the scope/known-HP table was refreshed so tracking sees the same
            // in-scope set as the snapshot table on this tick.
            HostBossTick(now);
            HostTargetTick(now);

            // Nothing can be sent before the minimum interval: skip building the table.
            if (!_forceSnapshot && !becameHost &&
                now - _lastSnapshotSentTime < _config.MinSnapshotIntervalMs / 1000f) {
                return;
            }

            List<HpEntry> items = new List<HpEntry>(_syncedIds.Count);
            foreach (ulong id in _syncedIds) {
                EntityRef refs;
                bool hasRef = _entities.TryGetValue(id, out refs) && refs != null && refs.Hm != null;
                bool pendingDead = _pendingDead.Contains(id);
                if (!hasRef && !pendingDead) {
                    continue;
                }
                HpEntry entry = new HpEntry();
                entry.Id = id;
                if (pendingDead) {
                    entry.Hp = 0;
                    entry.IsDead = true;
                } else {
                    HealthManager hm = refs.Hm;
                    int hp = hm.hp;
                    if (hp < 0) {
                        hp = 0;
                    }
                    bool dead = hm.isDead || hp == 0;
                    entry.Hp = dead ? 0 : hp;
                    entry.IsDead = dead;
                }
                items.Add(entry);
            }
            items.Sort(CompareHpEntries);

            bool changed = items.Count != _lastSentHp.Count;
            if (!changed) {
                for (int i = 0; i < items.Count; i++) {
                    int lastHp;
                    if (!_lastSentHp.TryGetValue(items[i].Id, out lastHp) || lastHp != items[i].Hp) {
                        changed = true;
                        break;
                    }
                }
            }

            float intervalSeconds = _config.SnapshotIntervalMs / 1000f;
            float minIntervalSeconds = _config.MinSnapshotIntervalMs / 1000f;
            bool force = _forceSnapshot || becameHost;
            bool intervalElapsed = force || (now - _lastSnapshotSentTime >= intervalSeconds);
            bool minElapsed = force || (now - _lastSnapshotSentTime >= minIntervalSeconds);

            if (items.Count == 0 && _lastSentHp.Count == 0) {
                return;
            }
            if (!intervalElapsed && !(changed && minElapsed)) {
                return;
            }

            HpSnapshotData snapshot = new HpSnapshotData();
            snapshot.SceneName = _lastSceneName;
            snapshot.SenderId = 0; // overwritten by the server with our player ID
            _snapshotSequence++;
            if (_snapshotSequence == 0) {
                _snapshotSequence = 1;
            }
            snapshot.Sequence = _snapshotSequence;
            snapshot.Items = items;

            if (!TrySendSnapshot(snapshot)) {
                return;
            }
            _diagSnapshotsSent++;

            _forceSnapshot = false;
            _lastSnapshotSentTime = now;
            _lastSentHp.Clear();
            for (int i = 0; i < items.Count; i++) {
                _lastSentHp[items[i].Id] = items[i].Hp;
            }
        }

        private static void PruneMissing<T>(Dictionary<ulong, T> dictionary, HashSet<ulong> presentIds) {
            List<ulong> gone = null;
            foreach (ulong id in dictionary.Keys) {
                if (!presentIds.Contains(id)) {
                    if (gone == null) {
                        gone = new List<ulong>();
                    }
                    gone.Add(id);
                }
            }
            if (gone != null) {
                for (int i = 0; i < gone.Count; i++) {
                    dictionary.Remove(gone[i]);
                }
            }
        }

        private static void PruneMissing(HashSet<ulong> set, HashSet<ulong> presentIds) {
            List<ulong> gone = null;
            foreach (ulong id in set) {
                if (!presentIds.Contains(id)) {
                    if (gone == null) {
                        gone = new List<ulong>();
                    }
                    gone.Add(id);
                }
            }
            if (gone != null) {
                for (int i = 0; i < gone.Count; i++) {
                    set.Remove(gone[i]);
                }
            }
        }

        private bool TrySendSnapshot(HpSnapshotData snapshot) {
            if (_sender == null) {
                return false;
            }
            try {
                _sender.SendSingleData(C2SPacketId.HpSnapshot, snapshot);
                return true;
            } catch (Exception e) {
                LogErrorThrottled("sending HP snapshot", e);
                return false;
            }
        }

        #endregion

        #region Non-host: puppet hits become requests

        private bool ShouldIntercept(HealthManager self, out ulong id, out AuthHp auth) {
            id = 0;
            auth = new AuthHp();
            if (self == null || _config == null || _applyingRemoteHit) {
                return false;
            }
            if (self.isDead) {
                return false;
            }
            if (!IsNetworkReady()) {
                return false;
            }
            if (!_hostKnown || _isHost) {
                return false;
            }

            if (!_hmIds.TryGetValue(self, out id)) {
                RequestOnDemandRefresh();
                if (self == null || self.isDead || !_hmIds.TryGetValue(self, out id)) {
                    return false;
                }
            }

            if (!_authoritative.TryGetValue(id, out auth)) {
                return false;
            }
            // Only entities for which the host already published a live authoritative
            // state are intercepted. Unsynced enemies keep their normal local behaviour.
            return !auth.IsDead && auth.Hp > 0;
        }

        private static int ComputeBoostedHp(int authHp, int damage) {
            long value = (long)authHp + 1000000L + (damage > 0 ? damage : 0);
            if (value > int.MaxValue) {
                value = int.MaxValue;
            }
            if (value < 1) {
                value = 1;
            }
            return (int)value;
        }

        private void OnHealthManagerHit(On.HealthManager.orig_Hit orig, HealthManager self, HitInstance hitInstance) {
            bool intercept = false;
            ulong id = 0;
            AuthHp auth = new AuthHp();
            try {
                intercept = ShouldIntercept(self, out id, out auth);
            } catch (Exception e) {
                LogErrorThrottled("hit pre-processing", e);
                intercept = false;
            }

            if (!intercept) {
                hitInstance = ScaleBossHit(self, hitInstance);
                orig(self, hitInstance);
                return;
            }

            // Let the local puppet play hit feedback and generate soul for the attacker, but
            // give it enough temporary HP that it cannot die before the host confirms the hit.
            // Afterwards restore the last authoritative HP and ask the host to adjudicate.
            try {
                self.hp = ComputeBoostedHp(auth.Hp, hitInstance.DamageDealt);
                try {
                    orig(self, hitInstance);
                } finally {
                    if (self != null && !self.isDead) {
                        self.hp = auth.Hp;
                    }
                }

                DamageRequestData request = BuildDamageRequest(id, self, hitInstance);
                SendDamageRequest(request);
            } catch (Exception e) {
                LogErrorThrottled("hit post-processing", e);
            }
        }

        private void OnHealthManagerApplyExtraDamage(
            On.HealthManager.orig_ApplyExtraDamage orig,
            HealthManager self,
            int damageAmount
        ) {
            bool intercept = false;
            ulong id = 0;
            AuthHp auth = new AuthHp();
            try {
                intercept = ShouldIntercept(self, out id, out auth);
            } catch (Exception e) {
                LogErrorThrottled("extra damage pre-processing", e);
                intercept = false;
            }

            if (!intercept) {
                try {
                    damageAmount = ScaleBossDamage(self, damageAmount);
                } catch (Exception e) {
                    LogErrorThrottled("scaling extra damage", e);
                }
                orig(self, damageAmount);
                return;
            }

            try {
                self.hp = ComputeBoostedHp(auth.Hp, damageAmount);
                try {
                    orig(self, damageAmount);
                } finally {
                    if (self != null && !self.isDead) {
                        self.hp = auth.Hp;
                    }
                }

                if (damageAmount <= 0) {
                    return;
                }
                DamageRequestData request = new DamageRequestData();
                request.EntityId = id;
                request.SenderId = 0; // overwritten by the server
                request.SceneName = _lastSceneName;
                request.IsExtra = true;
                request.ExtraDamage = damageAmount;
                request.Hit = new HitPayload();
                SendDamageRequest(request);
            } catch (Exception e) {
                LogErrorThrottled("extra damage post-processing", e);
            }
        }

        private void OnHealthManagerDie(
            On.HealthManager.orig_Die orig,
            HealthManager self,
            float? attackDirection,
            AttackTypes attackType,
            bool ignoreEvasion
        ) {
            bool host = false;
            bool tracked = false;
            ulong id = 0;
            try {
                host = _hostKnown && _isHost && IsNetworkReady();
                if (host && self != null && !_hmIds.ContainsKey(self)) {
                    RequestOnDemandRefresh();
                }
                if (host && self != null && _hmIds.TryGetValue(self, out id)) {
                    tracked = _syncedIds.Contains(id) ||
                              _promotedIds.Contains(id) ||
                              _authoritative.ContainsKey(id);
                    // A solo host builds no snapshot table, but a player who joins later
                    // still has to learn about this death.
                    EntityRef refs;
                    if (!tracked && _entities.TryGetValue(id, out refs) && refs != null) {
                        tracked = IsInScope(refs, GetEffectiveMaxHp(refs));
                    }
                }
            } catch (Exception) {
                tracked = false;
            }

            try {
                orig(self, attackDirection, attackType, ignoreEvasion);
            } finally {
                if (host && tracked) {
                    bool dead = true;
                    try {
                        // Unity's overloaded null check is intentional: the death sequence
                        // may already have destroyed the GameObject.
                        dead = self == null || self.isDead || self.hp <= 0;
                    } catch (Exception) {
                        dead = true;
                    }
                    if (dead) {
                        // Record the death immediately, before a room unload or death effect
                        // can destroy the local GameObject and lose the snapshot entry.
                        _pendingDead.Add(id);
                        _syncedIds.Add(id);
                        _forceSnapshot = true;
                    }
                }
            }
        }

        private DamageRequestData BuildDamageRequest(ulong id, HealthManager target, HitInstance hitInstance) {
            DamageRequestData request = new DamageRequestData();
            request.EntityId = id;
            request.SenderId = 0; // overwritten by the server
            request.SceneName = _lastSceneName;
            request.IsExtra = false;
            request.ExtraDamage = 0;

            float actualDirection = hitInstance.Direction;
            try {
                // Equivalent to what the local TakeDamage would have computed from the
                // attacker's transform. Store the final angle, not the raw CircleDirection.
                actualDirection = hitInstance.GetActualDirection(target.transform);
            } catch (Exception) {
                actualDirection = hitInstance.Direction;
            }

            HitPayload payload = new HitPayload();
            payload.AttackType = (int)hitInstance.AttackType;
            payload.DamageDealt = hitInstance.DamageDealt;
            payload.Direction = actualDirection;
            payload.IgnoreInvulnerable = hitInstance.IgnoreInvulnerable;
            payload.MagnitudeMultiplier = hitInstance.MagnitudeMultiplier;
            payload.MoveAngle = hitInstance.MoveAngle;
            payload.MoveDirection = hitInstance.MoveDirection;
            payload.Multiplier = hitInstance.Multiplier;
            payload.SpecialType = (int)hitInstance.SpecialType;
            payload.IsExtraDamage = hitInstance.IsExtraDamage;
            request.Hit = payload;
            return request;
        }

        private void SendDamageRequest(DamageRequestData request) {
            if (_sender == null) {
                return;
            }
            try {
                // Collection data: multiple hits in the same network tick are all preserved.
                _sender.SendCollectionData<DamageRequestData>(C2SPacketId.DamageRequest, request);
                _diagRequestsSent++;
            } catch (Exception e) {
                LogErrorThrottled("sending damage request", e);
            }
        }

        #endregion

        #region Host: applying remote requests

        private void OnDamageRequest(DamageRequestData data) {
            try {
                if (data == null || _config == null || _applyingRemoteHit) {
                    return;
                }
                if (!IsNetworkReady()) {
                    return;
                }
                if (!_hostKnown || !_isHost) {
                    // Only the server-assigned scene host may apply requests.
                    return;
                }
                if (string.IsNullOrEmpty(data.SceneName) ||
                    !string.Equals(data.SceneName, _lastSceneName, StringComparison.Ordinal)) {
                    return;
                }

                if (!_entities.ContainsKey(data.EntityId)) {
                    // Possibly an entity spawned since the last periodic scan.
                    RequestOnDemandRefresh();
                }

                ulong id = data.EntityId;
                EntityRef refs;
                if (!_entities.TryGetValue(id, out refs) || refs == null || refs.Hm == null) {
                    return;
                }
                HealthManager hm = refs.Hm;
                if (hm == null || hm.isDead || hm.hp <= 0) {
                    return;
                }

                if (!_syncedIds.Contains(id)) {
                    int maxSeen;
                    if (!_knownMaxHp.TryGetValue(id, out maxSeen)) {
                        maxSeen = 0;
                    }
                    if (hm.hp > maxSeen) {
                        maxSeen = hm.hp;
                    }
                    // A client only requests entities that the previous host synced. Keep
                    // syncing such an entity after a host transfer, but still reject random
                    // requests for out-of-scope enemies. _authoritative covers a request
                    // arriving between the host role assignment and PrepareHostTakeover.
                    bool wasAuthoritative = _authoritative.ContainsKey(id);
                    if (!wasAuthoritative && !_promotedIds.Contains(id) && !IsInScope(refs, maxSeen)) {
                        return;
                    }
                    _promotedIds.Add(id);
                    _syncedIds.Add(id);
                }

                _applyingRemoteHit = true;
                try {
                    if (data.IsExtra) {
                        if (data.ExtraDamage > 0) {
                            hm.ApplyExtraDamage(data.ExtraDamage);
                        }
                    } else if (data.Hit.DamageDealt > 0) {
                        GameObject source = FindSourceObject(data.SenderId, hm);
                        HitInstance hit = new HitInstance();
                        hit.Source = source;
                        hit.AttackType = (AttackTypes)data.Hit.AttackType;
                        hit.CircleDirection = false;
                        hit.DamageDealt = data.Hit.DamageDealt;
                        hit.Direction = data.Hit.Direction;
                        hit.IgnoreInvulnerable = data.Hit.IgnoreInvulnerable;
                        hit.MagnitudeMultiplier = data.Hit.MagnitudeMultiplier;
                        hit.MoveAngle = data.Hit.MoveAngle;
                        hit.MoveDirection = data.Hit.MoveDirection;
                        hit.Multiplier = data.Hit.Multiplier;
                        hit.SpecialType = (SpecialTypes)data.Hit.SpecialType;
                        hit.IsExtraDamage = data.Hit.IsExtraDamage;
                        hm.Hit(hit);
                    }
                } finally {
                    _applyingRemoteHit = false;
                }

                _diagRequestsApplied++;
            } catch (Exception e) {
                _applyingRemoteHit = false;
                LogErrorThrottled("applying remote damage request", e);
            }
        }

        private GameObject FindSourceObject(ushort senderId, HealthManager hostHm) {
            try {
                IClientPlayer sender = _api.ClientManager.GetPlayer(senderId);
                if (sender != null) {
                    GameObject playerObject = sender.PlayerObject;
                    if (playerObject != null) {
                        return playerObject;
                    }
                    GameObject container = sender.PlayerContainer;
                    if (container != null) {
                        return container;
                    }
                }
            } catch (Exception) {
                // Fall through to local fallbacks.
            }
            try {
                if (HeroController.instance != null) {
                    return HeroController.instance.gameObject;
                }
            } catch (Exception) {
                // Fall through.
            }
            return hostHm != null ? hostHm.gameObject : null;
        }

        #endregion

        #region Non-host: applying snapshots

        private void OnHpSnapshot(HpSnapshotData data) {
            try {
                if (data == null || _config == null) {
                    return;
                }
                if (!IsNetworkReady()) {
                    return;
                }
                if (!_hostKnown || _isHost) {
                    // We are the authority for this scene; ignore relayed snapshots.
                    return;
                }
                if (data.SenderId != _hostId) {
                    // Only the current server-assigned host is authoritative.
                    return;
                }
                if (string.IsNullOrEmpty(data.SceneName) ||
                    !string.Equals(data.SceneName, _lastSceneName, StringComparison.Ordinal)) {
                    return;
                }
                if (data.Sequence == 0) {
                    return;
                }
                // Sequence 1 is always accepted so a restarted host resets our sequence.
                if (data.Sequence != 1 && _lastSnapshotSeq != 0 && data.Sequence <= _lastSnapshotSeq) {
                    return;
                }
                _lastSnapshotSeq = data.Sequence;

                List<HpEntry> items = data.Items;
                if (items == null) {
                    items = new List<HpEntry>();
                }

                Dictionary<ulong, AuthHp> fresh = new Dictionary<ulong, AuthHp>(items.Count);
                _authoritative = fresh;
                for (int i = 0; i < items.Count; i++) {
                    HpEntry entry = items[i];
                    int hp = entry.Hp < 0 ? 0 : entry.Hp;
                    AuthHp auth = new AuthHp();
                    auth.Hp = hp;
                    auth.IsDead = entry.IsDead || hp == 0;
                    fresh[entry.Id] = auth;
                    int knownMax;
                    if (!_knownMaxHp.TryGetValue(entry.Id, out knownMax) || hp > knownMax) {
                        _knownMaxHp[entry.Id] = hp;
                    }

                    EntityRef refs;
                    if (_entities.TryGetValue(entry.Id, out refs) && refs != null && refs.Hm != null) {
                        ApplyAuthoritative(refs.Hm, auth);
                    }
                }

                // Never walk the whole scene just because an entry is not present locally:
                // the table legitimately contains dead/room-inactive entities, and doing a
                // scan here made every snapshot walk the scene. Periodic scans discover new
                // local objects and RefreshEntities applies the stored _authoritative table.
                _diagSnapshotsApplied++;
            } catch (Exception e) {
                LogErrorThrottled("applying HP snapshot", e);
            }
        }

        private void ApplyAuthoritative(HealthManager hm, AuthHp auth) {
            if (hm == null) {
                return;
            }
            if (auth.IsDead) {
                // Let the vanilla death sequence use its original FSM transitions.
                ReleaseBossActorByHealthManager(hm);
                hm.hp = 0;
                if (!hm.isDead && !_deathTriggered.Contains(hm)) {
                    _deathTriggered.Add(hm);
                    try {
                        // Same call ApplyExtraDamage makes on a lethal hit: ZERO HP event,
                        // death effects, and normal removal of the local enemy. For bosses
                        // with hasSpecialDeath this starts the scripted death phase once.
                        hm.Die(null, AttackTypes.Generic, true);
                    } catch (Exception e) {
                        LogErrorThrottled("killing puppet from snapshot", e);
                    }
                }
                return;
            }
            _deathTriggered.Remove(hm);
            if (hm.isDead) {
                // A dead local puppet is never silently revived mid-scene. This can only be
                // a stale state; the next authoritative snapshot will carry the death.
                return;
            }
            if (hm.hp != auth.Hp) {
                hm.hp = auth.Hp;
            }
        }

        #endregion

        #region Misc

        private int OnSoulGainHook(int amount) {
            if (_applyingRemoteHit && _config != null && _config.SuppressHostSoulGain) {
                return 0;
            }
            return amount;
        }

        private void LogDiagnosticsIfDue() {
            if (_config == null || !_config.VerboseLogging) {
                return;
            }
            float now;
            try {
                now = Time.unscaledTime;
            } catch (Exception) {
                return;
            }
            if (now - _lastDiagLogTime < 5f) {
                return;
            }
            _lastDiagLogTime = now;
            try {
                _log.Info(
                    "[HpSync] diag: scene=" + _lastSceneName +
                    ", host=" + (_isHost ? "yes" : "no") +
                    ", members=" + _sceneMemberCount +
                    ", scans=" + _diagScans +
                    " (last=" + _lastScanMs.ToString("0.00") + "ms, hm=" + _lastScanHealthManagers + ", new=" + _lastScanNewEntities + ")" +
                    ", entities=" + _entities.Count +
                    ", auth=" + _authoritative.Count +
                    ", benchSkipped=" + _diagSkippedBench +
                    ", snapSent=" + _diagSnapshotsSent +
                    ", snapApplied=" + _diagSnapshotsApplied +
                    ", reqSent=" + _diagRequestsSent +
                    ", reqApplied=" + _diagRequestsApplied +
                    GetBossDiagSuffix() +
                    GetElevatorDiagSuffix()
                );
            } catch (Exception) {
                // Never let logging break game or network callbacks.
            }
        }

        private void LogErrorThrottled(string where, Exception e) {
            int now = Environment.TickCount;
            if (unchecked(now - _lastErrorLogTick) < 5000) {
                return;
            }
            _lastErrorLogTick = now;
            try {
                _log.Error("[HpSync] " + where + ": " + e);
            } catch (Exception) {
                // Never let logging break game or network callbacks.
            }
        }

        #endregion
    }
}
