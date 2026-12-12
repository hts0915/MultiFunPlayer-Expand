using NLog;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MultiFunPlayer.GameSkeleton;

internal sealed record GameLaunchResult(bool Success, int ProcessId, string Message);

/// <summary>
/// Unity (Mono / IL2CPP) & Unreal Engine (4/5) 零污染注入启动器：
/// 在游戏目录零改动的前提下，以挂起状态启动游戏（或附加到已运行的 UE/IL2CPP 进程），通过 CreateRemoteThread(LoadLibraryW) 注入：
/// - Unity Mono：注入 Doorstop（winhttp.dll）并直接指向托管桥接 MultiFunPlayer.GameBridge.Unity.dll
/// - Unity IL2CPP：直接注入原生 C++ 桥接 MultiFunPlayer.GameBridge.IL2CPP.dll
/// - Unreal Engine 4/5：直接注入 MultiFunPlayer.GameBridge.UE.dll（从载荷目录拉起 UE4SS v4 + 3D 骨骼 Mod）
/// </summary>
internal static class UnityGameInjector
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint MEM_COMMIT = 0x00001000;
    private const uint MEM_RESERVE = 0x00002000;
    private const uint MEM_RELEASE = 0x00008000;
    private const uint PAGE_READWRITE = 0x04;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const int ProcessWow64Information = 26;
    private const uint PROCESS_INJECT_ACCESS = 0x0002 | 0x0008 | 0x0010 | 0x0020 | 0x0400; // CREATE_THREAD | VM_OP | VM_READ | VM_WRITE | QUERY_INFO

    private static IntPtr _cachedWow64LoadLibraryW = IntPtr.Zero;

    public static string ResolveDefaultPayloadRoot()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", "GameBridge"),
            Path.Combine(AppContext.BaseDirectory, "GameBridge"),
        };

        foreach (var dir in candidates)
        {
            if (Directory.Exists(Path.Combine(dir, "payload-x64")) || Directory.Exists(Path.Combine(dir, "payload-x86")))
                return dir;
        }

        return candidates[0];
    }

    public static UnityGameEntry InspectExecutable(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return null;

        var dir = Path.GetDirectoryName(exePath) ?? string.Empty;
        var baseName = Path.GetFileNameWithoutExtension(exePath);
        var dataDir = Path.Combine(dir, $"{baseName}_Data");
        if (Directory.Exists(dataDir))
        {
            var bits = ReadPeBitness(exePath);
            var arch = bits == 32 ? "x86" : bits == 64 ? "x64" : "?";

            var managedDir = Path.Combine(dataDir, "Managed");
            var hasMono = Directory.Exists(managedDir) && Directory.EnumerateFiles(managedDir, "*.dll").Any();
            var hasIl2Cpp = File.Exists(Path.Combine(dir, "GameAssembly.dll"))
                         || Directory.Exists(Path.Combine(dataDir, "il2cpp_data"));

            var engineKind = hasMono ? "Unity Mono" : hasIl2Cpp ? "Unity IL2CPP" : "Unity 未知";
            var supported = (hasMono || hasIl2Cpp) && (bits == 32 || bits == 64);

            var hints = new List<string>();
            if (hasMono)
            {
                var dllNames = Directory.EnumerateFiles(managedDir, "*.dll")
                    .Select(Path.GetFileName)
                    .ToList();

                if (dllNames.Any(n => n.Contains("spine", StringComparison.OrdinalIgnoreCase)))
                    hints.Add("Spine");
                if (dllNames.Any(n => n.Contains("live2d", StringComparison.OrdinalIgnoreCase) || n.Contains("cubism", StringComparison.OrdinalIgnoreCase)))
                    hints.Add("Live2D");
                if (hints.Count == 0)
                    hints.Add("3D/Transform");
            }
            else if (hasIl2Cpp)
            {
                hints.Add("IL2CPP 3D/2D");
            }

            return new UnityGameEntry(
                Name: baseName,
                ExecutablePath: exePath,
                Architecture: arch,
                EngineKind: engineKind,
                IsSupported: supported,
                AnimationHints: hints.Count > 0 ? string.Join("+", hints) : "—");
        }

        // Unreal Engine 4/5 检测（支持直接选 *-Win64-Shipping.exe，也支持选根目录引导 EXE 自动解析到 Shipping EXE）
        var resolvedUeShipping = TryResolveUnrealShippingExe(exePath, out var ueDisplayName);
        if (!string.IsNullOrEmpty(resolvedUeShipping))
        {
            var bits = ReadPeBitness(resolvedUeShipping);
            var arch = bits == 64 ? "x64" : bits == 32 ? "x86" : "?";
            return new UnityGameEntry(
                Name: ueDisplayName,
                ExecutablePath: resolvedUeShipping,
                Architecture: arch,
                EngineKind: "Unreal Engine",
                IsSupported: bits == 64,
                AnimationHints: "UE 3D 骨骼");
        }

        return null;
    }

    private static string TryResolveUnrealShippingExe(string exePath, out string displayName)
    {
        displayName = string.Empty;
        try
        {
            var dir = Path.GetDirectoryName(exePath) ?? string.Empty;
            var fileName = Path.GetFileName(exePath);
            var baseName = Path.GetFileNameWithoutExtension(exePath);

            // 情况 1：本身就是 <GameRoot>\<Project>\Binaries\Win64\*-Win64-Shipping.exe
            if (fileName.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase)
                || (Path.GetFileName(dir).Equals("Win64", StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(Path.GetDirectoryName(dir) ?? "").Equals("Binaries", StringComparison.OrdinalIgnoreCase)))
            {
                var binariesDir = Path.GetDirectoryName(dir);       // ...\Binaries
                var projectDir = binariesDir != null ? Path.GetDirectoryName(binariesDir) : null; // ...\<Project>
                var gameRoot = projectDir != null ? Path.GetDirectoryName(projectDir) : null;     // ...\<GameRoot>
                var hasEngineDir = gameRoot != null && Directory.Exists(Path.Combine(gameRoot, "Engine"));
                if (hasEngineDir || fileName.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var folderName = gameRoot != null ? Path.GetFileName(gameRoot) : string.Empty;
                    var cleanProj = baseName.EndsWith("-Win64-Shipping", StringComparison.OrdinalIgnoreCase)
                        ? baseName[..^"-Win64-Shipping".Length]
                        : baseName;
                    displayName = !string.IsNullOrWhiteSpace(folderName) ? folderName : cleanProj;
                    return exePath;
                }
            }

            // 情况 2：Unreal 根目录引导 EXE（旁边存在 Engine\ 目录与 <Project>\Binaries\Win64\*-Win64-Shipping.exe）
            if (Directory.Exists(Path.Combine(dir, "Engine")))
            {
                var directCandidate = Path.Combine(dir, baseName, "Binaries", "Win64", $"{baseName}-Win64-Shipping.exe");
                if (File.Exists(directCandidate))
                {
                    displayName = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(displayName)) displayName = baseName;
                    return directCandidate;
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var subName = Path.GetFileName(sub);
                    if (subName.Equals("Engine", StringComparison.OrdinalIgnoreCase)) continue;
                    var win64 = Path.Combine(sub, "Binaries", "Win64");
                    if (!Directory.Exists(win64)) continue;
                    var shipping = Directory.EnumerateFiles(win64, "*-Win64-Shipping.exe").FirstOrDefault();
                    if (!string.IsNullOrEmpty(shipping))
                    {
                        displayName = Path.GetFileName(dir);
                        if (string.IsNullOrWhiteSpace(displayName)) displayName = baseName;
                        return shipping;
                    }
                }
            }
        }
        catch { }

        return null;
    }

    public static IReadOnlyList<UnityGameEntry> ScanDirectory(string rootDir, int maxDepth = 4)
    {
        var results = new List<UnityGameEntry>();
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ScanRecursive(rootDir, 0, maxDepth, results, seen);
        return results
            .OrderByDescending(g => g.IsSupported)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ScanRecursive(string dir, int depth, int maxDepth, List<UnityGameEntry> results, HashSet<string> seen)
    {
        if (depth > maxDepth)
            return;

        try
        {
            foreach (var exe in Directory.EnumerateFiles(dir, "*.exe"))
            {
                var fileName = Path.GetFileName(exe);
                if (fileName.Equals("UnityCrashHandler64.exe", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("UnityCrashHandler32.exe", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase))
                    continue;

                var entry = InspectExecutable(exe);
                if (entry != null && seen.Add(entry.ExecutablePath))
                    results.Add(entry);
            }

            if (depth == maxDepth)
                return;

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var subName = Path.GetFileName(sub);
                if (subName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)
                    || subName.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
                    || subName.Equals("MonoBleedingEdge", StringComparison.OrdinalIgnoreCase)
                    || subName.Equals("Mono", StringComparison.OrdinalIgnoreCase)
                    || subName.Equals("Engine", StringComparison.OrdinalIgnoreCase)
                    || subName.Equals("Content", StringComparison.OrdinalIgnoreCase)
                    || subName.Equals("Saved", StringComparison.OrdinalIgnoreCase))
                    continue;

                ScanRecursive(sub, depth + 1, maxDepth, results, seen);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "扫描游戏目录跳过: {0}", dir);
        }
    }

    public static int ReadPeBitness(string exePath)
    {
        try
        {
            using var fs = File.OpenRead(exePath);
            using var br = new BinaryReader(fs);
            if (fs.Length < 64 || br.ReadUInt16() != 0x5A4D) // MZ
                return 0;

            fs.Seek(0x3C, SeekOrigin.Begin);
            var peOffset = br.ReadInt32();
            if (peOffset < 0 || peOffset + 6 > fs.Length)
                return 0;

            fs.Seek(peOffset, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x00004550) // PE\0\0
                return 0;

            var machine = br.ReadUInt16();
            return machine switch
            {
                0x8664 => 64,
                0x014C => 32,
                _ => 0,
            };
        }
        catch
        {
            return 0;
        }
    }

    public static GameLaunchResult LaunchAndInject(
        string exePath,
        string payloadRoot,
        int dataPort,
        int commandPort)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return new(false, 0, "游戏可执行文件不存在");

        var entry = InspectExecutable(exePath);
        if (entry == null)
            return new(false, 0, "未检测到受支持的 Unity (*_Data) 或 Unreal (Binaries\\Win64) 游戏结构");

        if (!entry.IsSupported)
            return new(false, 0, $"检测到 {entry.EngineKind} ({entry.Architecture})，当前仅支持 Unity Mono / IL2CPP (x64/x86) 与 Unreal Engine (x64)");

        // 若选了 Unreal 根目录引导 EXE，自动改用解析出的真实 *-Win64-Shipping.exe
        exePath = entry.ExecutablePath;

        var root = string.IsNullOrWhiteSpace(payloadRoot) ? ResolveDefaultPayloadRoot() : payloadRoot;
        var payloadDir = Path.Combine(root, entry.Architecture == "x86" ? "payload-x86" : "payload-x64");
        var isIl2Cpp = entry.EngineKind.Equals("Unity IL2CPP", StringComparison.OrdinalIgnoreCase);
        var isUnreal = entry.EngineKind.Equals("Unreal Engine", StringComparison.OrdinalIgnoreCase);

        string injectDllPath;
        string commandLine;
        if (isUnreal)
        {
            var ueDir = Path.Combine(root, "payload-ue");
            injectDllPath = Path.Combine(ueDir, "MultiFunPlayer.GameBridge.UE.dll");
            var ue4ssDll = Path.Combine(ueDir, "UE4SS.dll");
            if (!File.Exists(injectDllPath))
                return new(false, 0, $"缺少 Unreal 桥接载荷：{injectDllPath}");
            if (!File.Exists(ue4ssDll))
                return new(false, 0, $"缺少 UE4SS 运行时：{ue4ssDll}");

            commandLine = $"\"{exePath}\"";
        }
        else if (isIl2Cpp)
        {
            injectDllPath = Path.Combine(payloadDir, "MultiFunPlayer.GameBridge.IL2CPP.dll");
            if (!File.Exists(injectDllPath))
                return new(false, 0, $"缺少 Unity IL2CPP 原生桥接载荷：{injectDllPath}");

            commandLine = $"\"{exePath}\"";
        }
        else
        {
            var proxyDll = Path.Combine(payloadDir, "winhttp.dll");
            var bridgeDll = Path.Combine(payloadDir, "BepInEx", "plugins", "MultiFunPlayer.GameBridge.Unity.dll");

            if (!File.Exists(proxyDll))
                return new(false, 0, $"缺少 Doorstop 代理载荷：{proxyDll}");

            if (!File.Exists(bridgeDll))
                return new(false, 0, $"缺少骨架桥接插件：{bridgeDll}");

            injectDllPath = proxyDll;
            // 直接把 Doorstop 入口指向 MultiFunPlayer.GameBridge.Unity.dll（自带 Doorstop.Entrypoint.Start），
            // 彻底绕开 BepInEx.Preloader 与 Harmony 运行时补丁，兼容 Unity 5.x–Unity 6 且不往游戏目录写日志。
            commandLine = $"\"{exePath}\" --doorstop-enabled true --doorstop-target-assembly \"{bridgeDll}\"";
        }

        var workingDir = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory;

        var envBlock = BuildUnicodeEnvironmentBlock(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MFP_BRIDGE_DATA_PORT"] = dataPort.ToString(),
            ["MFP_BRIDGE_CMD_PORT"] = commandPort.ToString(),
        });

        var si = new STARTUPINFOW { cb = (uint)Marshal.SizeOf<STARTUPINFOW>() };
        var cmdBuilder = new StringBuilder(commandLine);
        var envHandle = GCHandle.Alloc(envBlock, GCHandleType.Pinned);
        PROCESS_INFORMATION pi = default;

        try
        {
            var created = CreateProcessW(
                exePath,
                cmdBuilder,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT,
                envHandle.AddrOfPinnedObject(),
                workingDir,
                ref si,
                out pi);

            if (!created)
            {
                var err = Marshal.GetLastWin32Error();
                return new(false, 0, $"启动游戏进程失败 (Win32={err}: {new Win32Exception(err).Message})");
            }

            var targetBits = entry.Architecture == "x86" ? 32 : 64;
            var loadLibraryAddr = ResolveRemoteLoadLibraryW(pi.hProcess, targetBits);
            if (loadLibraryAddr == IntPtr.Zero)
            {
                TerminateProcess(pi.hProcess, 1);
                return new(false, 0, $"无法解析目标进程 ({entry.Architecture}) 的 LoadLibraryW 地址");
            }

            var injectErr = InjectDll(pi.hProcess, loadLibraryAddr, injectDllPath);
            if (!string.IsNullOrEmpty(injectErr))
            {
                TerminateProcess(pi.hProcess, 1);
                return new(false, 0, injectErr);
            }

            if (ResumeThread(pi.hThread) == uint.MaxValue)
            {
                var err = Marshal.GetLastWin32Error();
                TerminateProcess(pi.hProcess, 1);
                return new(false, 0, $"恢复游戏主线程失败 (Win32={err})");
            }

            Logger.Info("已无侵入注入并启动 {0} 游戏: {1} (PID={2}, {3})", entry.EngineKind, entry.Name, pi.dwProcessId, entry.Architecture);
            return new(true, (int)pi.dwProcessId, $"已启动 {entry.Name} ({entry.EngineKind} · PID {pi.dwProcessId})，等待游戏加载骨架…");
        }
        finally
        {
            envHandle.Free();
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
        }
    }

    /// <summary>
    /// 实时附加到已经运行的 Unreal Engine (x64) 或 Unity IL2CPP (x64/x86) 游戏进程。
    /// 适用于通过 Steam、自定义 .cmd/.bat 启动器（如 Fallen Doll.cmd）拉起的游戏。
    /// </summary>
    public static GameLaunchResult AttachToRunningGame(string payloadRoot)
    {
        var root = string.IsNullOrWhiteSpace(payloadRoot) ? ResolveDefaultPayloadRoot() : payloadRoot;
        var selfPid = Environment.ProcessId;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == selfPid || proc.MainWindowHandle == IntPtr.Zero)
                    continue;

                string exePath;
                try { exePath = proc.MainModule?.FileName; }
                catch { continue; }
                if (string.IsNullOrWhiteSpace(exePath))
                    continue;

                var entry = InspectExecutable(exePath);
                if (entry == null || !entry.IsSupported)
                    continue;

                var isUnreal = entry.EngineKind.Equals("Unreal Engine", StringComparison.OrdinalIgnoreCase);
                var isIl2Cpp = entry.EngineKind.Equals("Unity IL2CPP", StringComparison.OrdinalIgnoreCase);
                if (!isUnreal && !isIl2Cpp)
                    continue;

                var dllPath = isUnreal
                    ? Path.Combine(root, "payload-ue", "MultiFunPlayer.GameBridge.UE.dll")
                    : Path.Combine(root, entry.Architecture == "x86" ? "payload-x86" : "payload-x64", "MultiFunPlayer.GameBridge.IL2CPP.dll");

                if (!File.Exists(dllPath))
                    return new(false, 0, $"找到运行中的 {entry.Name} ({entry.EngineKind})，但缺少桥接载荷：{dllPath}");

                var dllName = Path.GetFileName(dllPath);
                var alreadyLoaded = false;
                try
                {
                    foreach (ProcessModule mod in proc.Modules)
                    {
                        if (mod.ModuleName.Equals(dllName, StringComparison.OrdinalIgnoreCase))
                        {
                            alreadyLoaded = true;
                            break;
                        }
                    }
                }
                catch { }

                if (alreadyLoaded)
                    return new(true, proc.Id, $"{entry.Name} (PID {proc.Id}) 已加载骨架桥接，正在等待数据…");

                var hProc = OpenProcess(PROCESS_INJECT_ACCESS, false, (uint)proc.Id);
                if (hProc == IntPtr.Zero)
                    return new(false, 0, $"无法打开运行中的 {entry.Name} (Win32={Marshal.GetLastWin32Error()}，若游戏为管理员权限请以管理员身份运行 MultiFunPlayer)");

                try
                {
                    var bits = entry.Architecture == "x86" ? 32 : 64;
                    var loadLib = ResolveRemoteLoadLibraryW(hProc, bits);
                    if (loadLib == IntPtr.Zero)
                        return new(false, 0, $"无法解析 {entry.Name} ({entry.Architecture}) 的 LoadLibraryW 地址");

                    var err = InjectDll(hProc, loadLib, dllPath);
                    if (!string.IsNullOrEmpty(err))
                        return new(false, 0, err);

                    Logger.Info("已实时附加到运行中的 {0} 游戏: {1} (PID={2})", entry.EngineKind, entry.Name, proc.Id);
                    return new(true, proc.Id, $"已附加到 {entry.Name} ({entry.EngineKind} · PID {proc.Id})，等待骨架上报…");
                }
                finally
                {
                    CloseHandle(hProc);
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        return new(false, 0, "未检测到运行中的 Unreal Engine 或 Unity IL2CPP 游戏窗口（Unity Mono 游戏请点「注入启动」）");
    }

    internal static string InjectDll(IntPtr hProcess, IntPtr loadLibraryAddr, string dllPath)
    {
        var pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
        var remoteMem = VirtualAllocEx(hProcess, IntPtr.Zero, (nuint)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (remoteMem == IntPtr.Zero)
            return $"远程内存分配失败 (Win32={Marshal.GetLastWin32Error()})";

        IntPtr hThread = IntPtr.Zero;
        try
        {
            if (!WriteProcessMemory(hProcess, remoteMem, pathBytes, (nuint)pathBytes.Length, out _))
                return $"写入注入路径失败 (Win32={Marshal.GetLastWin32Error()})";

            hThread = CreateRemoteThread(hProcess, IntPtr.Zero, 0, loadLibraryAddr, remoteMem, 0, out _);
            if (hThread == IntPtr.Zero)
                return $"创建远程注入线程失败 (Win32={Marshal.GetLastWin32Error()})";

            var wait = WaitForSingleObject(hThread, 8000);
            if (wait != WAIT_OBJECT_0)
                return "等待游戏加载桥接代理超时";

            GetExitCodeThread(hThread, out var exitCode);
            if (exitCode == 0)
                return $"目标进程加载 {Path.GetFileName(dllPath)} 失败（请检查位数匹配或杀毒软件拦截）";

            return null;
        }
        finally
        {
            if (hThread != IntPtr.Zero) CloseHandle(hThread);
            VirtualFreeEx(hProcess, remoteMem, 0, MEM_RELEASE);
        }
    }

    internal static IntPtr ResolveRemoteLoadLibraryW(IntPtr hProcess, int targetBits)
    {
        if (targetBits == 64 && Environment.Is64BitProcess)
        {
            var hKernel = GetModuleHandleW("kernel32.dll");
            return hKernel == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(hKernel, "LoadLibraryW");
        }

        // 32 位 WOW64 目标：
        // 1. 先尝试直接读目标进程 PEB32（若进程已初始化则直接命中）
        if (hProcess != IntPtr.Zero)
        {
            var direct = TryReadLoadLibraryW32FromProcess(hProcess);
            if (direct != IntPtr.Zero)
            {
                _cachedWow64LoadLibraryW = direct;
                return direct;
            }
        }

        // 2. 挂起态新建的 32 位进程 PEB32.Ldr 尚未初始化；
        //    Windows 在同一次开机周期内把 SysWOW64\kernel32.dll 映射到完全相同的 32 位基址，
        //    因此复用缓存或通过极短生命周期的隐藏 32 位系统辅助进程解析一次即可（零竞态、不提前放行游戏）。
        if (_cachedWow64LoadLibraryW != IntPtr.Zero)
            return _cachedWow64LoadLibraryW;

        var probed = ProbeSessionWow64LoadLibraryW();
        if (probed != IntPtr.Zero)
            _cachedWow64LoadLibraryW = probed;
        return probed;
    }

    private static IntPtr TryReadLoadLibraryW32FromProcess(IntPtr hProcess)
    {
        var peb32 = QueryWow64Peb(hProcess);
        if (peb32 == 0)
            return IntPtr.Zero;

        var kernelBase = FindModuleBase32(hProcess, peb32, "kernel32.dll");
        if (kernelBase == 0)
            return IntPtr.Zero;

        var rva = FindExportRva32(hProcess, kernelBase, "LoadLibraryW");
        return rva == 0 ? IntPtr.Zero : new IntPtr(checked((long)(kernelBase + rva)));
    }

    internal static string ProbeInjectIntoSuspendedProcessForTest(string exePath, string dllPath, int targetBits)
    {
        var si = new STARTUPINFOW { cb = (uint)Marshal.SizeOf<STARTUPINFOW>() };
        var cmd = new StringBuilder($"\"{exePath}\" /c exit");
        if (!CreateProcessW(exePath, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED | CREATE_NO_WINDOW, IntPtr.Zero, Path.GetDirectoryName(exePath), ref si, out var pi))
            return $"CreateProcessW failed ({Marshal.GetLastWin32Error()})";

        try
        {
            var addr = ResolveRemoteLoadLibraryW(pi.hProcess, targetBits);
            if (addr == IntPtr.Zero)
                return "ResolveRemoteLoadLibraryW returned 0";
            return InjectDll(pi.hProcess, addr, dllPath);
        }
        finally
        {
            try { TerminateProcess(pi.hProcess, 0); } catch { }
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
        }
    }

    private static IntPtr ProbeSessionWow64LoadLibraryW()
    {
        var sysWow64 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        var helperExe = Path.Combine(sysWow64, "cmd.exe");
        if (!File.Exists(helperExe))
            return IntPtr.Zero;

        var si = new STARTUPINFOW { cb = (uint)Marshal.SizeOf<STARTUPINFOW>() };
        var cmdLine = new StringBuilder($"\"{helperExe}\" /c ping -n 2 127.0.0.1 >nul");
        if (!CreateProcessW(
                helperExe,
                cmdLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CREATE_NO_WINDOW,
                IntPtr.Zero,
                sysWow64,
                ref si,
                out var pi))
        {
            return IntPtr.Zero;
        }

        try
        {
            var deadline = Environment.TickCount64 + 2500;
            while (Environment.TickCount64 < deadline)
            {
                var addr = TryReadLoadLibraryW32FromProcess(pi.hProcess);
                if (addr != IntPtr.Zero)
                    return addr;
                Thread.Sleep(10);
            }
            return IntPtr.Zero;
        }
        finally
        {
            try { TerminateProcess(pi.hProcess, 0); } catch { }
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
        }
    }

    private static uint QueryWow64Peb(IntPtr hProcess)
    {
        var size = IntPtr.Size;
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            var status = NtQueryInformationProcess(hProcess, ProcessWow64Information, ptr, (uint)size, out _);
            if (status != 0)
                return 0;

            return unchecked((uint)Marshal.ReadIntPtr(ptr).ToInt64());
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static uint FindModuleBase32(IntPtr hProcess, uint peb32, string moduleName)
    {
        // PEB32.Ldr at offset 0x0C; PEB_LDR_DATA32.InMemoryOrderModuleList at offset 0x14
        if (!ReadUInt32(hProcess, peb32 + 0x0C, out var ldr) || ldr == 0)
            return 0;

        var listHead = ldr + 0x14;
        if (!ReadUInt32(hProcess, listHead, out var cur) || cur == 0)
            return 0;

        for (int i = 0; i < 256 && cur != 0 && cur != listHead; i++)
        {
            // LDR_DATA_TABLE_ENTRY32: InMemoryOrderLinks is at +0x08 -> entryBase = cur - 0x08
            // DllBase at +0x18 (cur + 0x10), BaseDllName UNICODE_STRING32 at +0x2C (cur + 0x24): Length(2), MaxLen(2), Buffer(4)
            if (ReadUInt32(hProcess, cur + 0x10, out var dllBase)
                && ReadBytes(hProcess, cur + 0x24, 8, out var ustr))
            {
                var byteLen = BitConverter.ToUInt16(ustr, 0);
                var bufAddr = BitConverter.ToUInt32(ustr, 4);
                if (byteLen > 0 && byteLen <= 512 && bufAddr != 0 && ReadBytes(hProcess, bufAddr, byteLen, out var nameBytes))
                {
                    var name = Encoding.Unicode.GetString(nameBytes);
                    if (string.Equals(name, moduleName, StringComparison.OrdinalIgnoreCase))
                        return dllBase;
                }
            }

            if (!ReadUInt32(hProcess, cur, out var next) || next == cur)
                break;
            cur = next;
        }

        return 0;
    }

    private static uint FindExportRva32(IntPtr hProcess, uint moduleBase, string exportName)
    {
        if (!ReadBytes(hProcess, moduleBase, 0x40, out var dos) || BitConverter.ToUInt16(dos, 0) != 0x5A4D)
            return 0;

        var peOff = BitConverter.ToUInt32(dos, 0x3C);
        if (!ReadBytes(hProcess, moduleBase + peOff, 0x80, out var nt) || BitConverter.ToUInt32(nt, 0) != 0x00004550)
            return 0;

        // PE32 OptionalHeader starts at +0x18; DataDirectory[0] (Export) at +0x78
        var exportRva = BitConverter.ToUInt32(nt, 0x78);
        if (exportRva == 0)
            return 0;

        if (!ReadBytes(hProcess, moduleBase + exportRva, 40, out var expDir))
            return 0;

        var numNames = BitConverter.ToUInt32(expDir, 24);
        var funcsRva = BitConverter.ToUInt32(expDir, 28);
        var namesRva = BitConverter.ToUInt32(expDir, 32);
        var ordsRva = BitConverter.ToUInt32(expDir, 36);

        if (numNames == 0 || numNames > 16384)
            return 0;

        if (!ReadBytes(hProcess, moduleBase + namesRva, (int)(numNames * 4), out var nameRvas))
            return 0;

        for (uint i = 0; i < numNames; i++)
        {
            var nRva = BitConverter.ToUInt32(nameRvas, (int)(i * 4));
            if (!ReadBytes(hProcess, moduleBase + nRva, 64, out var nameBuf))
                continue;

            var nul = Array.IndexOf(nameBuf, (byte)0);
            var name = Encoding.ASCII.GetString(nameBuf, 0, nul >= 0 ? nul : nameBuf.Length);
            if (!string.Equals(name, exportName, StringComparison.Ordinal))
                continue;

            if (!ReadBytes(hProcess, moduleBase + ordsRva + i * 2, 2, out var ordBuf))
                return 0;
            var ord = BitConverter.ToUInt16(ordBuf, 0);

            if (!ReadUInt32(hProcess, moduleBase + funcsRva + (uint)ord * 4, out var funcRva))
                return 0;

            return funcRva;
        }

        return 0;
    }

    private static bool ReadUInt32(IntPtr hProcess, uint address, out uint value)
    {
        value = 0;
        if (!ReadBytes(hProcess, address, 4, out var buf))
            return false;
        value = BitConverter.ToUInt32(buf, 0);
        return true;
    }

    private static bool ReadBytes(IntPtr hProcess, uint address, int size, out byte[] buffer)
    {
        buffer = new byte[size];
        return ReadProcessMemory(hProcess, new IntPtr(address), buffer, (nuint)size, out var read) && (int)read == size;
    }

    private static byte[] BuildUnicodeEnvironmentBlock(IReadOnlyDictionary<string, string> overrides)
    {
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v)
                env[k] = v;
        }

        foreach (var (k, v) in overrides)
            env[k] = v;

        var sb = new StringBuilder();
        foreach (var (k, v) in env)
            sb.Append(k).Append('=').Append(v).Append('\0');
        sb.Append('\0');
        return Encoding.Unicode.GetBytes(sb.ToString());
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public uint cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, nuint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, nuint dwStackSize, IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out uint lpThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, IntPtr processInformation, uint processInformationLength, out uint returnLength);
}
