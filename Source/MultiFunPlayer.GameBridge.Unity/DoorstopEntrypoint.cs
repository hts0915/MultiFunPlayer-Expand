using MultiFunPlayer.GameBridge.Unity;
using System;
using System.IO;
using System.Reflection;
using System.Threading;
using UnityEngine;

namespace Doorstop
{
    /// <summary>
    /// Doorstop 直接入口点：
    /// 完全绕过 BepInEx.Preloader / Harmony / MonoMod，彻底消除 Unity 2018-2022 .NET Standard 游戏的
    /// Harmony StackTraceFixes 崩溃，并保证游戏目录零污染。
    /// 通过订阅纯托管静态事件 SceneManager.sceneLoaded，在首个场景加载时于 Unity 主线程挂载桥接组件。
    /// </summary>
    internal static class Entrypoint
    {
        private static int _hooked;
        private static UnitySkeletonBridgePlugin _instance;

        public static void Start()
        {
            try
            {
                BridgeLog.Init();
                BridgeLog.Info("Doorstop.Entrypoint.Start() pid=" + TryGetPid());
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
                TryAttachSceneHooks();
            }
            catch (Exception ex)
            {
                BridgeLog.Error("Doorstop.Entrypoint.Start failed: " + ex);
            }
        }

        private static int TryGetPid()
        {
            try { return System.Diagnostics.Process.GetCurrentProcess().Id; }
            catch { return 0; }
        }

        private static bool IsHooked() => Interlocked.CompareExchange(ref _hooked, 0, 0) != 0;

        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
        {
            if (IsHooked())
                return;

            try
            {
                var name = args.LoadedAssembly?.GetName().Name ?? "";
                if (name == "UnityEngine.CoreModule" || name == "UnityEngine")
                    TryAttachSceneHooks();
            }
            catch { }
        }

        private static void TryAttachSceneHooks()
        {
            if (IsHooked())
                return;

            Type sceneMgr = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    sceneMgr = asm.GetType("UnityEngine.SceneManagement.SceneManager", false);
                    if (sceneMgr != null)
                        break;
                }
                catch { }
            }

            if (sceneMgr == null)
                return;

            if (Interlocked.Exchange(ref _hooked, 1) != 0)
                return;

            try
            {
                bool attached = false;
                var evLoaded = sceneMgr.GetEvent("sceneLoaded", BindingFlags.Public | BindingFlags.Static);
                if (evLoaded != null)
                {
                    var handler = CreateVoidEventHandler(evLoaded.EventHandlerType, nameof(OnSceneEvent));
                    if (handler != null)
                    {
                        evLoaded.AddEventHandler(null, handler);
                        attached = true;
                        BridgeLog.Info("Hooked SceneManager.sceneLoaded");
                    }
                }

                var evChanged = sceneMgr.GetEvent("activeSceneChanged", BindingFlags.Public | BindingFlags.Static);
                if (evChanged != null)
                {
                    var handler = CreateVoidEventHandler(evChanged.EventHandlerType, nameof(OnSceneEvent));
                    if (handler != null)
                    {
                        evChanged.AddEventHandler(null, handler);
                        attached = true;
                        BridgeLog.Info("Hooked SceneManager.activeSceneChanged");
                    }
                }

                if (!attached)
                    BridgeLog.Error("SceneManager found, but no scene events could be attached.");
            }
            catch (Exception ex)
            {
                BridgeLog.Error("TryAttachSceneHooks failed: " + ex);
            }
        }

        private static Delegate CreateVoidEventHandler(Type delegateType, string methodName)
        {
            if (delegateType == null)
                return null;

            var invoke = delegateType.GetMethod("Invoke");
            if (invoke == null)
                return null;

            var parameters = invoke.GetParameters();
            if (parameters.Length != 2)
                return null;

            var genericMethod = typeof(Entrypoint).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static);
            if (genericMethod == null)
                return null;

            var closed = genericMethod.MakeGenericMethod(parameters[0].ParameterType, parameters[1].ParameterType);
            return Delegate.CreateDelegate(delegateType, closed);
        }

        private static void OnSceneEvent<T1, T2>(T1 _a, T2 _b)
        {
            try
            {
                if (_instance != null)
                    return;

                var go = new GameObject("MFP_SkeletonBridge");
                go.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(go);
                _instance = go.AddComponent<UnitySkeletonBridgePlugin>();
                BridgeLog.Info("Mounted UnitySkeletonBridgePlugin on Unity main thread.");
            }
            catch (Exception ex)
            {
                BridgeLog.Error("Failed to mount UnitySkeletonBridgePlugin: " + ex);
            }
        }
    }
}

namespace MultiFunPlayer.GameBridge.Unity
{
    internal static class BridgeLog
    {
        private static readonly object Sync = new object();
        private static string _logPath;

        public static void Init()
        {
            try
            {
                var asmDir = Path.GetDirectoryName(typeof(BridgeLog).Assembly.Location);
                var baseDir = !string.IsNullOrEmpty(asmDir) ? asmDir : Path.GetTempPath();
                _logPath = Path.Combine(baseDir, "MFP_GameBridge.log");
                File.WriteAllText(_logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] MultiFunPlayer GameBridge starting...\r\n");
            }
            catch
            {
                _logPath = Path.Combine(Path.GetTempPath(), "MFP_GameBridge.log");
            }
        }

        public static void Info(string msg) => Write("INFO", msg);
        public static void Warn(string msg) => Write("WARN", msg);
        public static void Error(string msg) => Write("ERROR", msg);

        private static void Write(string level, string msg)
        {
            try
            {
                if (string.IsNullOrEmpty(_logPath))
                    return;

                lock (Sync)
                {
                    File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {msg}\r\n");
                }
            }
            catch { }
        }
    }
}
