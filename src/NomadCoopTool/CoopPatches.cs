using System;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace NomadCoopTool
{
    public static class CoopPatches
    {
        public static bool SandboxActive { get; private set; }
        public static bool SandboxApplied { get; private set; }
        public static string SandboxSaveDir { get; private set; }

        private static CoopConfig _config;
        private static bool _controllerSpawned;

        public static void Init(CoopConfig config)
        {
            _config = config;
            SandboxActive = config.useSaveSandbox;
            SandboxSaveDir = config.sandboxSaveDir;

            if (SandboxActive)
            {
                try { Directory.CreateDirectory(SandboxSaveDir); }
                catch (Exception ex) { CoopLogger.Error("Failed to create sandbox save dir: " + ex.Message); }
            }
        }

        /// <summary>
        /// Natively configures EvilSaveSettings.Instance to use CustomSavePath + disables CloudSync.
        /// Zero IL detouring required; works cleanly on Unity 6 stripped Mono.
        /// </summary>
        public static void ApplyNativeSaveSandbox()
        {
            if (!SandboxActive || SandboxApplied) return;
            try
            {
                Type settingsType = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    settingsType = asm.GetType("EvilCore.EvilSave.EvilSaveSettings", false);
                    if (settingsType != null) break;
                }
                if (settingsType == null) return;

                var instProp = settingsType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                object inst = instProp != null ? instProp.GetValue(null, null) : null;
                if (inst == null) return;

                // GetSaveRootPath() does Path.Combine(CustomSavePath, "EvilSave") when SaveLocation == 2 (Custom).
                string customBase = SandboxSaveDir.TrimEnd('\\', '/');
                if (string.Equals(Path.GetFileName(customBase), "EvilSave", StringComparison.OrdinalIgnoreCase))
                {
                    customBase = Path.GetDirectoryName(customBase);
                }

                var fLoc = settingsType.GetField("SaveLocation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var fCustom = settingsType.GetField("CustomSavePath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var fCloud = settingsType.GetField("EnableCloudSync", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (fLoc != null && fLoc.FieldType.IsEnum)
                {
                    fLoc.SetValue(inst, Enum.ToObject(fLoc.FieldType, 2)); // SaveLocation.Custom
                }
                if (fCustom != null) fCustom.SetValue(inst, customBase);
                if (fCloud != null) fCloud.SetValue(inst, false);

                var getRoot = settingsType.GetMethod("GetSaveRootPath", BindingFlags.Public | BindingFlags.Instance);
                string resolved = getRoot != null ? (string)getRoot.Invoke(inst, null) : "(unknown)";
                SandboxApplied = true;
                CoopLogger.Info($"Native EvilSave sandbox active! GetSaveRootPath()='{resolved}', EnableCloudSync=false");
            }
            catch (Exception ex)
            {
                CoopLogger.Warn("ApplyNativeSaveSandbox deferred/error: " + ex.Message);
            }
        }

        public static void EnsureControllerSpawned()
        {
            ApplyNativeSaveSandbox();

            if (_controllerSpawned) return;
            _controllerSpawned = true;
            try
            {
                var go = new GameObject("NomadCoopTool_Controller");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideAndDontSave;
                var ctrl = go.AddComponent<CoopSessionController>();
                ctrl.Initialize(_config);
                go.AddComponent<CoopVehicleStudio>();
                CoopLogger.Info($"CoopSessionController + CoopVehicleStudio spawned (Game={Application.version}, Unity={Application.unityVersion}).");
            }
            catch (Exception ex)
            {
                _controllerSpawned = false;
                CoopLogger.Error("Failed to spawn CoopSessionController: " + ex);
            }
        }
    }
}
