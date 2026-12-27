using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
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

                Assembly hkmp = FindHkmpAssembly();
                if (hkmp == null) {
                    Log("[HpSync] ERROR: HKMP assembly was not found. Install HKMP v2.4.3 and " +
                        "make sure HpSync.dll is loaded by the Modding API (for example in " +
                        "hollow_knight_Data\\Managed\\Mods\\HpSync\\).");
                    return;
                }

                Assembly self = typeof(HpSyncMod).Assembly;
                RegisterAddon(
                    hkmp,
                    "Hkmp.Api.Client.ClientAddon",
                    self.GetType("HpSync.HpSyncClientAddon", true),
                    "client"
                );
                RegisterAddon(
                    hkmp,
                    "Hkmp.Api.Server.ServerAddon",
                    self.GetType("HpSync.HpSyncServerAddon", true),
                    "server"
                );
                Log("[HpSync] Addons registered with HKMP v" + hkmp.GetName().Version);
            } catch (Exception e) {
                Log("[HpSync] ERROR during mod initialization: " + e);
            }
        }

        private void RegisterAddon(
            Assembly hkmp,
            string baseTypeName,
            Type addonType,
            string label
        ) {
            Type baseType = hkmp.GetType(baseTypeName, false);
            if (baseType == null) {
                Log("[HpSync] ERROR: " + baseTypeName + " was not found in HKMP.dll. " +
                    "This build targets HKMP v2.4.3.");
                return;
            }

            MethodInfo register = baseType.GetMethod(
                "RegisterAddon",
                BindingFlags.Public | BindingFlags.Static
            );
            if (register == null) {
                Log("[HpSync] ERROR: " + baseTypeName + ".RegisterAddon was not found.");
                return;
            }

            try {
                object addon = Activator.CreateInstance(addonType);
                register.Invoke(null, new object[] { addon });
                Log("[HpSync] Registered " + label + " addon " + AddonInfo.Name + " v" + AddonInfo.Version);
            } catch (TargetInvocationException tie) {
                if (tie.InnerException != null) {
                    throw tie.InnerException;
                }
                throw;
            }
        }

        /// <summary>
        /// Usually the Modding API has already loaded HKMP.dll before mods are initialized.
        /// If not, look next to this DLL and in the usual HKMP locations relative to it.
        /// </summary>
        private static Assembly FindHkmpAssembly() {
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++) {
                try {
                    if (string.Equals(loaded[i].GetName().Name, "HKMP", StringComparison.OrdinalIgnoreCase)) {
                        return loaded[i];
                    }
                } catch (Exception) {
                }
            }

            List<string> candidates = new List<string>();
            try {
                string selfDir = Path.GetDirectoryName(typeof(HpSyncMod).Assembly.Location);
                if (!string.IsNullOrEmpty(selfDir)) {
                    DirectoryInfo dir = new DirectoryInfo(selfDir);
                    for (int depth = 0; depth < 5 && dir != null; depth++) {
                        string root = dir.FullName;
                        candidates.Add(Path.Combine(root, "HKMP.dll"));
                        candidates.Add(Path.Combine(root, "HKMP", "HKMP.dll"));
                        candidates.Add(Path.Combine(root, "Mods", "HKMP", "HKMP.dll"));
                        candidates.Add(Path.Combine(root, "Mods", "HKMP", "HKMP", "HKMP.dll"));
                        dir = dir.Parent;
                    }
                }
            } catch (Exception) {
            }

            for (int i = 0; i < candidates.Count; i++) {
                try {
                    if (!File.Exists(candidates[i])) {
                        continue;
                    }
                    Assembly assembly = Assembly.LoadFrom(candidates[i]);
                    if (string.Equals(assembly.GetName().Name, "HKMP", StringComparison.OrdinalIgnoreCase)) {
                        return assembly;
                    }
                } catch (Exception) {
                }
            }
            return null;
        }
    }
}
