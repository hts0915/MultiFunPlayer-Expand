using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MultiFunPlayer.ScreenRecognition;

// The player owns a single interpreter. Reusing its thread keeps native
// extensions and Tcl thread affinity valid across stop/start cycles.
internal static class RecognitionEngine
{
    private static readonly BlockingCollection<Action> Jobs = new();
    private static nint _runtime;
    private static nint _threadState;

    static RecognitionEngine()
    {
        var thread = new Thread(() =>
        {
            foreach (var job in Jobs.GetConsumingEnumerable()) job();
        }) { IsBackground = true, Name = "Screen recognition" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Exchange(nint message);

    public static Task RunAsync(CancellationToken stop, Func<int> layers, Action<string> preview)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Jobs.Add(() =>
        {
            try
            {
                stop.ThrowIfCancellationRequested();
                Run(stop, layers, preview);
                done.TrySetResult();
            }
            catch (OperationCanceledException) { done.TrySetCanceled(stop); }
            catch (Exception e) { done.TrySetException(e); }
        });
        return done.Task;
    }

    private static unsafe void Run(CancellationToken stop, Func<int> layers, Action<string> preview)
    {
        string error = null;
        Exchange exchange = message =>
        {
            try
            {
                if (stop.IsCancellationRequested) return -1;
                if (message != 0)
                {
                    var json = Marshal.PtrToStringUTF8(message);
                    if (json.StartsWith('!'))
                        error = json[1..];
                    else preview(json);
                }
                return layers();
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return -1;
            }
        };
        if (_runtime == 0)
        {
            var home = PrepareRuntime(stop);
            stop.ThrowIfCancellationRequested();
            var handle = NativeLibrary.Load(Path.Combine(home, "python312.dll"));
            if (((delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(handle, "Py_IsInitialized"))() != 0)
                throw new InvalidOperationException("已有其他组件初始化了 Python 运行库。");
            var init = (delegate* unmanaged[Cdecl]<int, void>)NativeLibrary.GetExport(handle, "Py_InitializeEx");
            init(0);
            _runtime = handle;
        }
        else
        {
            var restore = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(_runtime, "PyEval_RestoreThread");
            restore(_threadState);
        }
        try
        {
            var run = (delegate* unmanaged[Cdecl]<byte*, nint, int>)NativeLibrary.GetExport(_runtime, "PyRun_SimpleStringFlags");
            var address = Marshal.GetFunctionPointerForDelegate(exchange);
            var source = System.Text.Encoding.UTF8.GetBytes(
                $"import sys\nsys.dont_write_bytecode = True\nimport player_link\nplayer_link.run({address})\n\0");
            fixed (byte* script = source)
                if (run(script, 0) != 0)
                    throw new InvalidOperationException("无法载入内置识别模块。");
            if (error != null) throw new InvalidOperationException(error);
        }
        finally
        {
            var save = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(_runtime, "PyEval_SaveThread");
            _threadState = save();
            GC.KeepAlive(exchange);
        }
    }

    private static string PrepareRuntime(CancellationToken stop)
    {
        var assembly = typeof(RecognitionEngine).Assembly;
        Stream Resource(string name) => assembly.GetManifestResourceStream("Recognition." + name)
            ?? throw new InvalidDataException($"内置资源缺失 {name}");
        using var input = new StreamReader(Resource("files.sha256"));
        var manifest = input.ReadToEnd().Replace("\r\n", "\n");
        const string prefix = "Recognition.Engine.";
        var scripts = assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal).ToArray();
        foreach (var script in scripts)
        {
            using var data = assembly.GetManifestResourceStream(script);
            manifest += Convert.ToHexString(SHA256.HashData(data)) + " " + script[prefix.Length..] + "\n";
        }
        var id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(manifest)))[..24];
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                "MultiFunPlayer", "ScreenRecognition");
        Directory.CreateDirectory(root);
        var home = Path.Combine(root, id);
        var files = manifest.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        bool Valid(string folder)
        {
            foreach (var line in files)
            {
                stop.ThrowIfCancellationRequested();
                var path = Path.Combine(folder, line[65..]);
                if (!File.Exists(path)) return false;
                using var file = File.OpenRead(path);
                if (Convert.ToHexString(SHA256.HashData(file)) != line[..64]) return false;
            }
            return true;
        }
        using var mutex = new Mutex(false, @"Local\MultiFunPlayer.ScreenRecognition." + id);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(45))) throw new TimeoutException(); }
        catch (AbandonedMutexException) { }
        try
        {
            if (Valid(home)) return home;
            var temp = Directory.CreateDirectory(Path.Combine(root, ".new-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                foreach (var name in new[] { "Runtime.zip", "Vision.zip", "Models.zip" })
                {
                    using var archive = new ZipArchive(Resource(name), ZipArchiveMode.Read);
                    foreach (var entry in archive.Entries)
                    {
                        stop.ThrowIfCancellationRequested();
                        var target = Path.GetFullPath(Path.Combine(temp, entry.FullName));
                        if (!target.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("内置资源路径不正确。");
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        entry.ExtractToFile(target);
                    }
                }
                foreach (var script in scripts)
                {
                    using var data = assembly.GetManifestResourceStream(script);
                    using var output = File.Create(Path.Combine(temp, script[prefix.Length..]));
                    data.CopyTo(output);
                }
                if (!Valid(temp)) throw new InvalidDataException("识别资源校验失败。");
                if (Directory.Exists(home))
                    Directory.Move(home, home + ".invalid-" + Guid.NewGuid().ToString("N"));
                Directory.Move(temp, home);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
            return home;
        }
        finally { mutex.ReleaseMutex(); }
    }
}
