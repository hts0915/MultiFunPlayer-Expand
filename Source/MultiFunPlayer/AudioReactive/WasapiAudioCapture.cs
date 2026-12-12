using NLog;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MultiFunPlayer.AudioReactive;

/// <summary>
/// 原生 Windows WASAPI 系统音频与按进程捕获提供器（零外部依赖）：
/// - 默认输出设备回环（WASAPI Loopback）
/// - 指定输出声卡/耳机回环
/// - 按指定进程树回环（Windows 10 2004+ / Windows 11 Process Loopback，精准过滤微信/系统提示音）
/// </summary>
internal sealed class WasapiAudioCaptureProvider : IAudioCaptureProvider
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    public IReadOnlyList<AudioDeviceDescriptor> EnumerateOutputDevices()
    {
        var result = new List<AudioDeviceDescriptor>();
        IMMDeviceEnumerator enumerator = null;
        IMMDeviceCollection collection = null;
        IMMDevice defaultDevice = null;

        try
        {
            enumerator = WasapiNative.CreateDeviceEnumerator();
            string defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out defaultDevice) == 0 && defaultDevice != null)
            {
                defaultDevice.GetId(out defaultId);
                Marshal.ReleaseComObject(defaultDevice);
                defaultDevice = null;
            }

            if (enumerator.EnumAudioEndpoints(EDataFlow.eRender, WasapiNative.DEVICE_STATE_ACTIVE, out collection) == 0 && collection != null)
            {
                collection.GetCount(out var count);
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev = null;
                    try
                    {
                        if (collection.Item(i, out dev) != 0 || dev == null)
                            continue;

                        dev.GetId(out var id);
                        var name = WasapiNative.GetDeviceFriendlyName(dev);
                        if (string.IsNullOrWhiteSpace(name))
                            name = id;

                        var isDefault = !string.IsNullOrEmpty(defaultId)
                            && string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                        result.Add(new AudioDeviceDescriptor(id, name, isDefault));
                    }
                    finally
                    {
                        if (dev != null)
                            Marshal.ReleaseComObject(dev);
                    }
                }
            }
        }
        catch (Exception e)
        {
            Logger.Warn(e, "枚举 WASAPI 输出设备失败");
        }
        finally
        {
            if (defaultDevice != null) Marshal.ReleaseComObject(defaultDevice);
            if (collection != null) Marshal.ReleaseComObject(collection);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }

        return result.OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public IReadOnlyList<AudioProcessDescriptor> EnumerateAudioProcesses()
    {
        var currentPid = Environment.ProcessId;
        var audioPids = new Dictionary<int, bool>();

        // 1. 优先通过 IAudioSessionManager2 找当前有音频会话的进程
        IMMDeviceEnumerator enumerator = null;
        IMMDevice defaultDevice = null;
        IAudioSessionManager2 sessionManager = null;
        IAudioSessionEnumerator sessionEnum = null;

        try
        {
            enumerator = WasapiNative.CreateDeviceEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out defaultDevice) == 0 && defaultDevice != null)
            {
                var iid = WasapiNative.IID_IAudioSessionManager2;
                if (defaultDevice.Activate(ref iid, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out var obj) == 0 && obj is IAudioSessionManager2 mgr)
                {
                    sessionManager = mgr;
                    if (sessionManager.GetSessionEnumerator(out sessionEnum) == 0 && sessionEnum != null)
                    {
                        sessionEnum.GetCount(out var count);
                        for (var i = 0; i < count; i++)
                        {
                            IAudioSessionControl ctrl = null;
                            try
                            {
                                if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl == null)
                                    continue;

                                if (ctrl is not IAudioSessionControl2 ctrl2)
                                    continue;

                                if (ctrl2.IsSystemSoundsSession() == 0)
                                    continue;

                                ctrl2.GetProcessId(out var pid);
                                if (pid == 0 || pid == currentPid)
                                    continue;

                                ctrl.GetState(out var state);
                                var isActive = state == AudioSessionState.AudioSessionStateActive;
                                if (!audioPids.TryGetValue((int)pid, out var existing) || isActive)
                                    audioPids[(int)pid] = existing || isActive;
                            }
                            finally
                            {
                                if (ctrl != null)
                                    Marshal.ReleaseComObject(ctrl);
                            }
                        }
                    }
                }
            }
        }
        catch (Exception e)
        {
            Logger.Debug(e, "枚举活动音频会话失败，将回退到窗口进程列表");
        }
        finally
        {
            if (sessionEnum != null) Marshal.ReleaseComObject(sessionEnum);
            if (sessionManager != null) Marshal.ReleaseComObject(sessionManager);
            if (defaultDevice != null) Marshal.ReleaseComObject(defaultDevice);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }

        // 2. 合并当前音频会话进程 + 带主窗口的常规前台软件（方便在视频还没点播放前就先选好播放器/浏览器）
        var map = new Dictionary<int, AudioProcessDescriptor>();
        foreach (var (pid, isActive) in audioPids)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                    continue;

                var title = SafeGetMainWindowTitle(proc);
                map[pid] = new AudioProcessDescriptor(pid, proc.ProcessName, title, isActive);
            }
            catch
            {
                // 进程刚退出或无权限读取
            }
        }

        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == currentPid || proc.Id == 0 || map.ContainsKey(proc.Id))
                        continue;

                    if (proc.MainWindowHandle == IntPtr.Zero)
                        continue;

                    var title = SafeGetMainWindowTitle(proc);
                    if (string.IsNullOrWhiteSpace(title))
                        continue;

                    map[proc.Id] = new AudioProcessDescriptor(proc.Id, proc.ProcessName, title, false);
                }
                catch
                {
                    // 忽略无权限访问的系统进程
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch (Exception e)
        {
            Logger.Debug(e, "枚举窗口进程失败");
        }

        return map.Values
            .OrderByDescending(p => p.HasActiveAudio)
            .ThenBy(p => p.ProcessName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p.ProcessId)
            .ToList();
    }

    public IAudioCaptureSession CreateSession(AudioReactiveOptions options)
        => new WasapiLoopbackSession(options.Clone());

    private static string SafeGetMainWindowTitle(Process proc)
    {
        try
        {
            var title = proc.MainWindowTitle?.Trim();
            if (!string.IsNullOrEmpty(title) && title.Length > 36)
                title = title[..36] + "…";
            return title ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

internal sealed class WasapiLoopbackSession : IAudioCaptureSession
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly AudioReactiveOptions _options;
    private readonly CancellationTokenSource _cts = new();
    private Thread _captureThread;
    private bool _disposed;

    public string SourceDescription { get; private set; } = "默认系统输出";
    public event Action<float[], int, int> SamplesAvailable;
    public event Action<string> CaptureFaulted;

    public WasapiLoopbackSession(AudioReactiveOptions options)
    {
        _options = options;
        SourceDescription = options.SourceKind switch
        {
            AudioCaptureSourceKind.Process => string.IsNullOrWhiteSpace(options.TargetProcessName)
                ? $"进程 PID {options.TargetProcessId}"
                : $"{options.TargetProcessName} (PID {options.TargetProcessId})",
            AudioCaptureSourceKind.OutputDevice => "指定输出设备",
            _ => "默认系统输出",
        };
    }

    public void Start()
    {
        if (_disposed || _captureThread != null)
            return;

        _captureThread = new Thread(CaptureLoop)
        {
            Name = "AudioReactive-WASAPI",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        // ActivateAudioInterfaceAsync 必须在 MTA 线程调用
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();
    }

    private void CaptureLoop()
    {
        IAudioClient audioClient = null;
        IAudioCaptureClient captureClient = null;
        IntPtr formatPtr = IntPtr.Zero;
        bool formatFromCoTaskMem = false;
        bool started = false;

        try
        {
            WaveFormatInfo fmt;
            if (_options.SourceKind == AudioCaptureSourceKind.Process)
            {
                if (_options.TargetProcessId <= 0)
                    throw new InvalidOperationException("请先选择要捕获音频的目标软件/进程。");

                audioClient = ActivateProcessLoopbackClient((uint)_options.TargetProcessId);

                // Process Loopback 不支持 GetMixFormat，直接指定 48kHz 立体声 32-bit float
                var waveFmt = new WAVEFORMATEX
                {
                    wFormatTag = WasapiNative.WAVE_FORMAT_IEEE_FLOAT,
                    nChannels = 2,
                    nSamplesPerSec = 48000,
                    wBitsPerSample = 32,
                    nBlockAlign = 8,
                    nAvgBytesPerSec = 48000 * 8,
                    cbSize = 0,
                };
                formatPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
                Marshal.StructureToPtr(waveFmt, formatPtr, false);
                fmt = new WaveFormatInfo(48000, 2, 32, IsFloat: true);

                var flags = WasapiNative.AUDCLNT_STREAMFLAGS_LOOPBACK
                          | WasapiNative.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                          | WasapiNative.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                var hr = audioClient.Initialize(
                    AudioClientShareMode.AUDCLNT_SHAREMODE_SHARED,
                    flags,
                    bufferDurationHns: 500_000, // 50ms
                    periodicityHns: 0,
                    formatPtr,
                    IntPtr.Zero);
                if (hr < 0)
                    Marshal.ThrowExceptionForHR(hr);
            }
            else
            {
                audioClient = ActivateDeviceAudioClient(_options.SourceKind == AudioCaptureSourceKind.OutputDevice ? _options.DeviceId : null, out var deviceName);
                if (!string.IsNullOrWhiteSpace(deviceName))
                    SourceDescription = deviceName;

                var hr = audioClient.GetMixFormat(out formatPtr);
                if (hr < 0)
                    Marshal.ThrowExceptionForHR(hr);
                formatFromCoTaskMem = true;

                fmt = ParseWaveFormat(formatPtr);

                hr = audioClient.Initialize(
                    AudioClientShareMode.AUDCLNT_SHAREMODE_SHARED,
                    WasapiNative.AUDCLNT_STREAMFLAGS_LOOPBACK,
                    bufferDurationHns: 500_000, // 50ms
                    periodicityHns: 0,
                    formatPtr,
                    IntPtr.Zero);
                if (hr < 0)
                    Marshal.ThrowExceptionForHR(hr);
            }

            var iidCapture = WasapiNative.IID_IAudioCaptureClient;
            var serviceHr = audioClient.GetService(ref iidCapture, out var capObj);
            if (serviceHr < 0)
                Marshal.ThrowExceptionForHR(serviceHr);
            captureClient = (IAudioCaptureClient)capObj;

            var startHr = audioClient.Start();
            if (startHr < 0)
                Marshal.ThrowExceptionForHR(startHr);
            started = true;

            Logger.Info("WASAPI 音频捕获已启动：{0}（{1}Hz, {2}ch, {3}-bit {4}）",
                SourceDescription, fmt.SampleRate, fmt.Channels, fmt.BitsPerSample, fmt.IsFloat ? "Float" : "PCM");

            var monoScratch = new float[4096];
            var token = _cts.Token;

            while (!token.IsCancellationRequested)
            {
                var nextHr = captureClient.GetNextPacketSize(out var packetFrames);
                if (nextHr < 0)
                    Marshal.ThrowExceptionForHR(nextHr);

                if (packetFrames == 0)
                {
                    if (token.WaitHandle.WaitOne(10))
                        break;
                    continue;
                }

                while (packetFrames > 0 && !token.IsCancellationRequested)
                {
                    var getHr = captureClient.GetBuffer(out var dataPtr, out var numFrames, out var flags, out _, out _);
                    if (getHr == WasapiNative.AUDCLNT_S_BUFFER_EMPTY)
                        break;
                    if (getHr < 0)
                        Marshal.ThrowExceptionForHR(getHr);

                    try
                    {
                        if (numFrames > 0)
                        {
                            var count = (int)numFrames;
                            if (monoScratch.Length < count)
                                monoScratch = new float[Math.Max(count, monoScratch.Length * 2)];

                            if ((flags & WasapiNative.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero)
                            {
                                Array.Clear(monoScratch, 0, count);
                            }
                            else
                            {
                                DownmixToMono(dataPtr, count, fmt, monoScratch);
                            }

                            SamplesAvailable?.Invoke(monoScratch, count, fmt.SampleRate);
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(numFrames);
                    }

                    nextHr = captureClient.GetNextPacketSize(out packetFrames);
                    if (nextHr < 0)
                        Marshal.ThrowExceptionForHR(nextHr);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception e)
        {
            if (!_cts.IsCancellationRequested)
            {
                var msg = FriendlyError(e);
                Logger.Warn(e, "WASAPI 音频捕获异常：{0}", msg);
                CaptureFaulted?.Invoke(msg);
            }
        }
        finally
        {
            if (started && audioClient != null)
            {
                try { audioClient.Stop(); } catch { }
            }

            if (formatPtr != IntPtr.Zero)
            {
                if (formatFromCoTaskMem)
                    Marshal.FreeCoTaskMem(formatPtr);
                else
                    Marshal.FreeHGlobal(formatPtr);
            }

            if (captureClient != null) Marshal.ReleaseComObject(captureClient);
            if (audioClient != null) Marshal.ReleaseComObject(audioClient);
        }
    }

    private static IAudioClient ActivateDeviceAudioClient(string deviceId, out string friendlyName)
    {
        friendlyName = "默认系统输出";
        IMMDeviceEnumerator enumerator = null;
        IMMDevice device = null;

        try
        {
            enumerator = WasapiNative.CreateDeviceEnumerator();
            int hr;
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                hr = enumerator.GetDevice(deviceId, out device);
                if (hr < 0 || device == null)
                    hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
            }
            else
            {
                hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
            }

            if (hr < 0 || device == null)
                Marshal.ThrowExceptionForHR(hr < 0 ? hr : unchecked((int)0x80070490));

            friendlyName = WasapiNative.GetDeviceFriendlyName(device) ?? "默认系统输出";
            var iidAudioClient = WasapiNative.IID_IAudioClient;
            hr = device.Activate(ref iidAudioClient, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out var obj);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            return (IAudioClient)obj;
        }
        finally
        {
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static IAudioClient ActivateProcessLoopbackClient(uint targetPid)
    {
        var paramsSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        var paramsPtr = Marshal.AllocHGlobal(paramsSize);
        IActivateAudioInterfaceAsyncOperation operation = null;

        try
        {
            var activation = new AUDIOCLIENT_ACTIVATION_PARAMS
            {
                ActivationType = WasapiNative.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
                TargetProcessId = targetPid,
                ProcessLoopbackMode = WasapiNative.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE,
            };
            Marshal.StructureToPtr(activation, paramsPtr, false);

            var propVariant = new PROPVARIANT
            {
                vt = WasapiNative.VT_BLOB,
                blobSize = (uint)paramsSize,
                blobData = paramsPtr,
            };

            var completion = new ProcessLoopbackCompletionHandler();
            var iid = WasapiNative.IID_IAudioClient;
            var hr = WasapiNative.ActivateAudioInterfaceAsync(
                WasapiNative.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                ref iid,
                ref propVariant,
                completion,
                out operation);

            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            return completion.WaitForClient(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (operation != null)
                Marshal.ReleaseComObject(operation);
            Marshal.FreeHGlobal(paramsPtr);
        }
    }

    private static WaveFormatInfo ParseWaveFormat(IntPtr ptr)
    {
        var baseFmt = Marshal.PtrToStructure<WAVEFORMATEX>(ptr);
        var isFloat = baseFmt.wFormatTag == WasapiNative.WAVE_FORMAT_IEEE_FLOAT;

        if (baseFmt.wFormatTag == WasapiNative.WAVE_FORMAT_EXTENSIBLE && baseFmt.cbSize >= 22)
        {
            var ext = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(ptr);
            isFloat = ext.SubFormat == WasapiNative.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
        }

        return new WaveFormatInfo(
            (int)baseFmt.nSamplesPerSec,
            Math.Max(1, (int)baseFmt.nChannels),
            baseFmt.wBitsPerSample,
            isFloat);
    }

    private static unsafe void DownmixToMono(IntPtr dataPtr, int frames, WaveFormatInfo fmt, float[] dest)
    {
        var channels = fmt.Channels;
        var invChannels = 1.0f / channels;

        if (fmt.IsFloat && fmt.BitsPerSample == 32)
        {
            var src = (float*)dataPtr.ToPointer();
            for (var i = 0; i < frames; i++)
            {
                var sum = 0f;
                var offset = i * channels;
                for (var c = 0; c < channels; c++)
                    sum += src[offset + c];
                dest[i] = sum * invChannels;
            }
        }
        else if (!fmt.IsFloat && fmt.BitsPerSample == 16)
        {
            var src = (short*)dataPtr.ToPointer();
            const float scale = 1.0f / 32768f;
            for (var i = 0; i < frames; i++)
            {
                var sum = 0f;
                var offset = i * channels;
                for (var c = 0; c < channels; c++)
                    sum += src[offset + c] * scale;
                dest[i] = sum * invChannels;
            }
        }
        else if (!fmt.IsFloat && fmt.BitsPerSample == 32)
        {
            var src = (int*)dataPtr.ToPointer();
            const float scale = 1.0f / 2147483648f;
            for (var i = 0; i < frames; i++)
            {
                var sum = 0f;
                var offset = i * channels;
                for (var c = 0; c < channels; c++)
                    sum += src[offset + c] * scale;
                dest[i] = sum * invChannels;
            }
        }
        else if (!fmt.IsFloat && fmt.BitsPerSample == 24)
        {
            var src = (byte*)dataPtr.ToPointer();
            const float scale = 1.0f / 8388608f;
            for (var i = 0; i < frames; i++)
            {
                var sum = 0f;
                var baseByte = i * channels * 3;
                for (var c = 0; c < channels; c++)
                {
                    var o = baseByte + (c * 3);
                    int sample = src[o] | (src[o + 1] << 8) | ((sbyte)src[o + 2] << 16);
                    sum += sample * scale;
                }
                dest[i] = sum * invChannels;
            }
        }
        else
        {
            Array.Clear(dest, 0, frames);
        }
    }

    private static string FriendlyError(Exception e)
    {
        if (e is COMException com)
        {
            return (uint)com.HResult switch
            {
                0x88890004 => "音频设备已断开或被重置（请重新开启或切换设备）",
                0x80070057 => "目标进程无法按进程回环捕获（请确认目标软件仍在运行或改用默认系统输出）",
                0x80070490 => "未找到可用的音频输出设备",
                _ => $"音频捕获错误 (0x{com.HResult:X8})",
            };
        }

        return e.Message;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _cts.Cancel();

        if (_captureThread != null && _captureThread.IsAlive && _captureThread != Thread.CurrentThread)
            _captureThread.Join(1500);

        _cts.Dispose();
    }

    private readonly record struct WaveFormatInfo(int SampleRate, int Channels, int BitsPerSample, bool IsFloat);
}

[ComVisible(true)]
internal sealed class ProcessLoopbackCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
{
    private readonly ManualResetEventSlim _done = new(false);
    private int _activateHr;
    private object _activatedInterface;
    private Exception _callbackException;

    public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
    {
        try
        {
            activateOperation.GetActivateResult(out _activateHr, out _activatedInterface);
        }
        catch (Exception e)
        {
            _callbackException = e;
        }
        finally
        {
            _done.Set();
        }
    }

    public IAudioClient WaitForClient(TimeSpan timeout)
    {
        if (!_done.Wait(timeout))
            throw new TimeoutException("等待按进程音频捕获接口激活超时（需要 Windows 10 2004 或更高版本）。");

        if (_callbackException != null)
            throw _callbackException;

        if (_activateHr < 0)
            Marshal.ThrowExceptionForHR(_activateHr);

        return _activatedInterface as IAudioClient
            ?? throw new InvalidOperationException("按进程音频捕获激活失败，未返回 IAudioClient。");
    }
}

internal static class WasapiNative
{
    public const uint CLSCTX_ALL = 0x17;
    public const uint DEVICE_STATE_ACTIVE = 0x00000001;
    public const uint STGM_READ = 0x00000000;

    public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    public const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    public const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    public const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;

    public const ushort WAVE_FORMAT_PCM = 1;
    public const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    public const ushort VT_LPWSTR = 31;
    public const ushort VT_BLOB = 65;

    public const int AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
    public const int PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0;
    public const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";

    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    public static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    public static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14,
    };

    public static IMMDeviceEnumerator CreateDeviceEnumerator()
    {
        var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)
            ?? throw new InvalidOperationException("无法创建 MMDeviceEnumerator COM 对象。");
        return (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
    }

    public static string GetDeviceFriendlyName(IMMDevice device)
    {
        IPropertyStore store = null;
        try
        {
            if (device.OpenPropertyStore(STGM_READ, out store) != 0 || store == null)
                return null;

            var key = PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out var pv) != 0)
                return null;

            try
            {
                return pv.vt == VT_LPWSTR && pv.ptr != IntPtr.Zero
                    ? Marshal.PtrToStringUni(pv.ptr)
                    : null;
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }
        finally
        {
            if (store != null)
                Marshal.ReleaseComObject(store);
        }
    }

    [DllImport("ole32.dll")]
    public static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    public static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        ref PROPVARIANT activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);
}

internal enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
internal enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }
internal enum AudioClientShareMode { AUDCLNT_SHAREMODE_SHARED = 0, AUDCLNT_SHAREMODE_EXCLUSIVE = 1 }
internal enum AudioSessionState { AudioSessionStateInactive = 0, AudioSessionStateActive = 1, AudioSessionStateExpired = 2 }

[StructLayout(LayoutKind.Sequential)]
internal struct PROPERTYKEY
{
    public Guid fmtid;
    public uint pid;
}

// x64 PROPVARIANT 固定 24 字节：VT_LPWSTR 指针在 offset 8，VT_BLOB 的 cbSize 在 offset 8、pBlobData 在 offset 16
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PROPVARIANT
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(2)] public ushort wReserved1;
    [FieldOffset(4)] public ushort wReserved2;
    [FieldOffset(6)] public ushort wReserved3;
    [FieldOffset(8)] public IntPtr ptr;
    [FieldOffset(8)] public uint blobSize;
    [FieldOffset(16)] public IntPtr blobData;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct AUDIOCLIENT_ACTIVATION_PARAMS
{
    public int ActivationType;
    public uint TargetProcessId;
    public int ProcessLoopbackMode;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WAVEFORMATEX
{
    public ushort wFormatTag;
    public ushort nChannels;
    public uint nSamplesPerSec;
    public uint nAvgBytesPerSec;
    public ushort nBlockAlign;
    public ushort wBitsPerSample;
    public ushort cbSize;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WAVEFORMATEXTENSIBLE
{
    public WAVEFORMATEX Format;
    public ushort wValidBitsPerSample;
    public uint dwChannelMask;
    public Guid SubFormat;
}

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
    [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
    [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint pcDevices);
    [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    [PreserveSig] int GetState(out uint pdwState);
}

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint cProps);
    [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
    [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
    [PreserveSig] int Commit();
}

[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig] int Initialize(AudioClientShareMode shareMode, uint streamFlags, long bufferDurationHns, long periodicityHns, IntPtr pFormat, IntPtr audioSessionGuid);
    [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
    [PreserveSig] int GetStreamLatency(out long phnsLatency);
    [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
    [PreserveSig] int IsFormatSupported(AudioClientShareMode shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
    [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
    [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QpcPosition);
    [PreserveSig] int ReleaseBuffer(uint numFramesRead);
    [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
}

[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    // IAudioSessionManager 基类槽位（不可省略）
    [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);
    [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);

    // IAudioSessionManager2 自身槽位
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    [PreserveSig] int RegisterSessionNotification(IntPtr sessionNotification);
    [PreserveSig] int UnregisterSessionNotification(IntPtr sessionNotification);
    [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);
    [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int sessionCount);
    [PreserveSig] int GetSession(int sessionCount, out IAudioSessionControl session);
}

[ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl
{
    [PreserveSig] int GetState(out AudioSessionState pRetVal);
    [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
    [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
    [PreserveSig] int GetGroupingParam(out Guid pRetVal);
    [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
}

[ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2
{
    // IAudioSessionControl 基类 9 个槽位
    [PreserveSig] int GetState(out AudioSessionState pRetVal);
    [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
    [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
    [PreserveSig] int GetGroupingParam(out Guid pRetVal);
    [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);

    // IAudioSessionControl2 自身槽位
    [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
    [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
    [PreserveSig] int GetProcessId(out uint pRetVal);
    [PreserveSig] int IsSystemSoundsSession();
    [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
}

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceAsyncOperation
{
    void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
}

[ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAgileObject
{
}
