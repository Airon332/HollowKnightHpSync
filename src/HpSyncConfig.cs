using System;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;

namespace HpSync {
    /// <summary>
    /// JSON config stored next to HpSync.dll as HpSync.json.
    /// Public fields are intentional: they are simple to edit by hand and serialize with Newtonsoft.Json.
    /// </summary>
    public class HpSyncConfig {
        // Allowed values: "All" (default), "BossesAndLarge", "BossesOnly".
        public string Scope = "All";

        // In BossesAndLarge mode any entity whose observed HP reaches this value is synced.
        public int LargeHpThreshold = 80;

        // Full snapshot keep-alive interval in milliseconds.
        public int SnapshotIntervalMs = 250;

        // Minimum delay between snapshots triggered by an HP change.
        public int MinSnapshotIntervalMs = 50;

        // How often the active scene is rescanned for HealthManager components.
        // Scanning every frame was the main source of stutter and HKMP timeouts.
        public int ScanIntervalMs = 1000;

        // While sitting at a bench (including the charm menu) skip the periodic
        // scene scan. On-demand scans for incoming damage still work.
        public bool SkipScanAtBench = true;

        // Prevent the scene host from gaining soul when applying another player's nail hit.
        public bool SuppressHostSoulGain = true;

        // Sync position/rotation/scale of every scoped enemy (bosses/mini-bosses and, with
        // Scope=All, regular enemies such as City of Tears guards). The scene host is
        // authoritative; other clients freeze their local Rigidbody2D and interpolate
        // toward the host's transform.
        public bool SyncBossMovement = true;

        // Sync PlayMaker FSM state entries of every scoped enemy (attacks, shockwaves,
        // falling rocks, phase changes) plus primitive FSM variables. Non-host copies get
        // their outgoing FSM transitions stripped and replay the host's states, so local
        // AI cannot start attacks at different times or in different directions.
        public bool SyncBossAttacks = true;

        // Also sync PlayMaker FSMs on child objects of the boss root. Disabled by default:
        // Hollow Knight has around 30 FSMs (effects, hitboxes, animation helpers), and
        // replaying every one of them can spawn the same effect repeatedly and exhaust
        // Unity object pools. The root/HealthManager FSMs are enough for the main AI.
        public bool SyncBossSubFsms = false;

        // Boss transform/state keep-alive interval in milliseconds. State transitions
        // themselves are sent immediately in separate reliable BossEvent packets.
        public int BossUpdateIntervalMs = 50;

        // Sync vertical lift platforms (City of Tears / Stag Station / Mines / White Palace
        // lifts) between players in the same scene. Solo the lift stays fully local; with two
        // or more players in the scene the scene host publishes its lift positions and other
        // clients follow them (carrying a client hero standing on the lift). If host data
        // stops for 2 seconds the client returns to its local lift FSM.
        public bool SyncElevators = true;

        // Experimental: a warrior dream started by one player appears for the others.
        public bool SyncGhostStart = true;

        // Experimental: a Hornet barb broken by one player breaks for the others.
        public bool SyncHornetBarbs = true;

        // false: ordinary (non-boss) enemies attack locally on each client.
        public bool SyncRegularEnemyAttacks = false;

        // Extra boss toughness per additional player in the room (0.5 = +50% each).
        // Applied by the scene host; 0 disables.
        public float BossHpPerExtraPlayer = 0.5f;

        // Experimental: every N seconds bosses switch to another player. 0 disables.
        public float BossTargetSwitchSeconds = 0f;

        // Writes boss victory flags into the saves of everyone who was in the room. Must be
        // enabled by both sender and receiver. Back up saves first: rewards are not given.
        public bool ShareBossCredit = false;

        // Let a client pull a Ruins lift lever while the host drives the lift.
        public bool ClientLiftCall = true;

        // Extra case-insensitive substrings matched against the enemy GameObject name and
        // its hierarchy path. Useful for enemies not covered by the built-in name list.
        public string[] ExtraSyncedNames = new string[0];

        // Verbose diagnostics: scene/host changes and a [HpSync] diag summary every 5 seconds.
        public bool VerboseLogging = false;

        /// <summary>
        /// Last exception thrown while loading the config, if any. Not serialized/read from JSON.
        /// </summary>
        [JsonIgnore]
        public static Exception LastLoadError;

        private static volatile HpSyncConfig _current;
        private static volatile bool _loaded;
        private static readonly object LoadLock = new object();

        public static HpSyncConfig Current {
            get {
                EnsureLoaded();
                return _current;
            }
        }

        public static string ConfigPath {
            get {
                string dir = null;
                try {
                    dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                } catch (Exception) {
                    dir = null;
                }
                if (string.IsNullOrEmpty(dir)) {
                    dir = AppDomain.CurrentDomain.BaseDirectory;
                }
                return Path.Combine(dir, "HpSync.json");
            }
        }

        public static void EnsureLoaded() {
            if (_loaded) {
                return;
            }
            LoadOrCreate();
        }

        public static HpSyncConfig LoadOrCreate() {
            lock (LoadLock) {
                if (_loaded && _current != null) {
                    return _current;
                }

                Exception error = null;
                HpSyncConfig config = new HpSyncConfig();
                try {
                    string path = ConfigPath;
                    if (File.Exists(path)) {
                        string json = File.ReadAllText(path);
                        HpSyncConfig loaded = JsonConvert.DeserializeObject<HpSyncConfig>(json);
                        if (loaded != null) {
                            config = loaded;
                        }
                    } else {
                        string json = JsonConvert.SerializeObject(config, Formatting.Indented);
                        File.WriteAllText(path, json);
                    }
                } catch (Exception e) {
                    error = e;
                    config = new HpSyncConfig();
                }

                config.Normalize();
                LastLoadError = error;
                _current = config;
                _loaded = true;
                return config;
            }
        }

        public void Normalize() {
            string raw = (Scope ?? string.Empty).Trim();
            if (string.Equals(raw, "All", StringComparison.OrdinalIgnoreCase)) {
                Scope = "All";
            } else if (string.Equals(raw, "BossesOnly", StringComparison.OrdinalIgnoreCase)) {
                Scope = "BossesOnly";
            } else {
                Scope = "BossesAndLarge";
            }

            if (LargeHpThreshold < 1) {
                LargeHpThreshold = 1;
            }
            if (SnapshotIntervalMs < 50) {
                SnapshotIntervalMs = 50;
            }
            if (SnapshotIntervalMs > 10000) {
                SnapshotIntervalMs = 10000;
            }
            if (MinSnapshotIntervalMs < 10) {
                MinSnapshotIntervalMs = 10;
            }
            if (MinSnapshotIntervalMs > SnapshotIntervalMs) {
                MinSnapshotIntervalMs = SnapshotIntervalMs;
            }
            if (ScanIntervalMs < 250) {
                ScanIntervalMs = 250;
            }
            if (ScanIntervalMs > 5000) {
                ScanIntervalMs = 5000;
            }
            if (ExtraSyncedNames == null) {
                ExtraSyncedNames = new string[0];
            }
            if (!(BossHpPerExtraPlayer >= 0f)) {
                BossHpPerExtraPlayer = 0f;
            }
            if (BossHpPerExtraPlayer > 5f) {
                BossHpPerExtraPlayer = 5f;
            }
            if (BossTargetSwitchSeconds > 0f && BossTargetSwitchSeconds < 2f) {
                BossTargetSwitchSeconds = 2f;
            }
            if (BossUpdateIntervalMs < 20) {
                BossUpdateIntervalMs = 20;
            }
            if (BossUpdateIntervalMs > 500) {
                BossUpdateIntervalMs = 500;
            }
        }
    }
}
