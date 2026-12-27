using System;
using Hkmp.Api.Client;
using Hkmp.Api.Server;
using Modding;

namespace HpSync {
    /// <summary>
    /// Modding API entry point. Registers the HKMP client and server addons during mod
    /// initialization (the only time HKMP accepts manual addon registration).
    /// </summary>
    public class HpSyncMod : Mod {
        public HpSyncMod() : base(AddonInfo.Name) {
        }

        public override string GetVersion() {
            return AddonInfo.Version;
        }

        public override void Initialize() {
            try {
                HpSyncConfig.LoadOrCreate();
                string configNote = HpSyncConfig.LastLoadError == null
                    ? "loaded/created " + HpSyncConfig.ConfigPath
                    : "could not read " + HpSyncConfig.ConfigPath +
                      " (" + HpSyncConfig.LastLoadError.Message + "); using defaults";
                Log("[HpSync] Config: " + configNote);

                // The Modding API loads HKMP itself; only check that the mod is available.
                // Loading HKMP.dll manually could create a second copy of HKMP.
                IMod hkmp = ModHooks.GetMod("HKMP");
                if (hkmp == null) {
                    Log("[HpSync] ERROR: HKMP v2.4.3 is not installed, disabled or failed to load. " +
                        "Make sure HKMP 2.4.3 is enabled and that HpSync.dll is inside " +
                        "hollow_knight_Data\\Managed\\Mods\\.");
                    return;
                }

                ClientAddon.RegisterAddon(new HpSyncClientAddon());
                Log("[HpSync] Registered client addon " + AddonInfo.Name + " v" + AddonInfo.Version);

                ServerAddon.RegisterAddon(new HpSyncServerAddon());
                Log("[HpSync] Registered server addon " + AddonInfo.Name + " v" + AddonInfo.Version);

                Log("[HpSync] Addons registered with HKMP v" + hkmp.GetVersion());
            } catch (Exception e) {
                Log("[HpSync] ERROR during mod initialization: " + e);
            }
        }
    }
}
