using System;
using Hkmp.Api.Client;

namespace HpSync {
    /// <summary>
    /// HKMP client addon entry point. HKMP either constructs this via the addon loader
    /// (public parameterless constructor) or receives a manually registered instance
    /// from HpSyncMod.
    /// </summary>
    public class HpSyncClientAddon : ClientAddon {
        private ClientSyncEngine _engine;

        public HpSyncClientAddon() {
        }

        protected override string Name {
            get { return AddonInfo.Name; }
        }

        protected override string Version {
            get { return AddonInfo.Version; }
        }

        public override bool NeedsNetwork {
            get { return true; }
        }

        public override void Initialize(IClientApi clientApi) {
            try {
                HpSyncConfig.EnsureLoaded();
                _engine = new ClientSyncEngine(this, clientApi, Logger);
                _engine.Initialize();
            } catch (Exception e) {
                try {
                    Logger.Error("[HpSync] Failed to initialize client addon: " + e);
                } catch (Exception) {
                }
            }
        }
    }
}
