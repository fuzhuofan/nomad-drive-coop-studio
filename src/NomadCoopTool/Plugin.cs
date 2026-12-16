using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using NomadCoopTool;

namespace Doorstop
{
    // Keep free of non-mscorlib references so Mono loads Doorstop.Entrypoint cleanly before AssemblyResolve.
    public static class Entrypoint
    {
        private static bool _started;
        private static string _managedDir;

        public static void Start()
        {
            if (_started) return;
            _started = true;

            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                _managedDir = Path.Combine(baseDir, "Nomad Drive_Data", "Managed");
                AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;

                StartBootstrap();
            }
            catch (Exception ex)
            {
                try
                {
                    string logDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NomadCoopTool", "logs");
                    Directory.CreateDirectory(logDir);
                    File.AppendAllText(Path.Combine(logDir, "coop.log"),
                        $"[{DateTime.Now:HH:mm:ss.fff}] [FATAL] Doorstop.Entrypoint.Start: {ex}\n");
                }
                catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StartBootstrap()
        {
            CoopBootstrap.Run();
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string shortName = new AssemblyName(args.Name).Name + ".dll";
                if (!string.IsNullOrEmpty(_managedDir))
                {
                    string p = Path.Combine(_managedDir, shortName);
                    if (File.Exists(p)) return Assembly.LoadFrom(p);
                }
            }
            catch { }
            return null;
        }
    }
}

namespace NomadCoopTool
{
    internal static class CoopBootstrap
    {
        private static CoopConfig _config;
        private static bool _sceneHooked;

        public static void Run()
        {
            CoopLogger.Init();
            CoopLogger.Info($"NomadCoopTool v{CoopConfig.ModVersion} bootstrap running via Unity Doorstop (zero-detour mode)");

            _config = CoopConfig.Load();
            CoopLogger.Info($"Config loaded: mode={_config.mode}, transport={_config.transport}, port={_config.hostBindPort}, sandbox={_config.useSaveSandbox}");

            CoopPatches.Init(_config);

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                HandleLoadedAssembly(asm);
            }

            AppDomain.CurrentDomain.AssemblyLoad += (sender, args) =>
            {
                if (args != null && args.LoadedAssembly != null)
                {
                    HandleLoadedAssembly(args.LoadedAssembly);
                }
            };
        }

        private static void HandleLoadedAssembly(Assembly asm)
        {
            try
            {
                string name = asm.GetName().Name;
                if (string.Equals(name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase))
                {
                    HookSceneLoaded();
                }
            }
            catch (Exception ex)
            {
                CoopLogger.Warn("HandleLoadedAssembly error: " + ex.Message);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void HookSceneLoaded()
        {
            if (_sceneHooked) return;
            _sceneHooked = true;
            try
            {
                UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, mode) =>
                {
                    CoopPatches.EnsureControllerSpawned();
                };
                CoopLogger.Info("Subscribed to SceneManager.sceneLoaded.");
            }
            catch (Exception ex)
            {
                CoopLogger.Warn("HookSceneLoaded error: " + ex.Message);
            }
        }
    }
}
