using MultiFunPlayer.AiControl;
using MultiFunPlayer.Common;
using NLog;
using System.Diagnostics;

namespace MultiFunPlayer.AudioReactive;

/// <summary>
/// 系统音频实时律动总控引擎（50Hz 驱动循环）：
/// - 衔接 <see cref="IAudioCaptureSession"/> → <see cref="AudioSpectrumAnalyzer"/> → <see cref="AudioMotionGenerator"/> → <see cref="IAudioReactiveHost"/>
/// - 支持热更新所有参数（只有切换音频源/设备/进程时才重建捕获会话）
/// - 支持高优先级控制源自动让位（视频脚本 / AI 控制 / Buttplug / 脚本预设与 Ayva 随机），对方结束后 0.35s 平滑接回
/// </summary>
internal sealed class AudioReactiveEngine : IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly IAudioCaptureProvider _captureProvider;
    private readonly IAudioReactiveHost _host;
    private readonly AudioSpectrumAnalyzer _analyzer = new();
    private readonly AudioMotionGenerator _generator;
    private readonly object _sync = new();

    private AudioReactiveOptions _options = new();
    private IAudioCaptureSession _session;
    private CancellationTokenSource _loopCts;
    private Task _loopTask;

    private IReadOnlyDictionary<DeviceAxis, double> _lastOwnedFrame;
    private AudioYieldReason _yieldReason = AudioYieldReason.None;
    private bool _isActivelyDriving;
    private bool _pendingBeatPulse;
    private double _pendingBeatStrength;
    private double _beatPulseRemaining;
    private long _lastSampleTicks;
    private string _lastError;
    private bool _disposed;

    public bool IsRunning => _loopTask != null && !_loopTask.IsCompleted;
    public event Action<AudioReactiveTelemetry> TelemetryUpdated;

    public AudioReactiveEngine(
        IAudioCaptureProvider captureProvider,
        IAudioReactiveHost host,
        AiStrokeLibrary strokeLibrary = null)
    {
        _captureProvider = captureProvider;
        _host = host;
        _generator = new AudioMotionGenerator(strokeLibrary);
    }

    public IReadOnlyList<AudioDeviceDescriptor> EnumerateOutputDevices()
        => _captureProvider.EnumerateOutputDevices();

    public IReadOnlyList<AudioProcessDescriptor> EnumerateAudioProcesses()
        => _captureProvider.EnumerateAudioProcesses();

    public void Start(AudioReactiveOptions options)
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            StopInternal();

            _options = (options ?? new AudioReactiveOptions()).Clone();
            _lastError = null;
            _yieldReason = AudioYieldReason.None;
            _isActivelyDriving = false;
            _pendingBeatPulse = false;
            _pendingBeatStrength = 0;
            _beatPulseRemaining = 0;
            _lastSampleTicks = Environment.TickCount64;
            _analyzer.Reset();

            try
            {
                _session = _captureProvider.CreateSession(_options);
                _session.SamplesAvailable += OnSamplesAvailable;
                _session.CaptureFaulted += OnCaptureFaulted;
                _session.Start();
            }
            catch (Exception e)
            {
                _lastError = e.Message;
                Logger.Warn(e, "启动系统音频律动捕获失败");
                CleanupSession();
                EmitTelemetryLocked();
                return;
            }

            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(token), token);
            EmitTelemetryLocked();
        }
    }

    public void Stop()
    {
        Task taskToWait;
        lock (_sync)
        {
            taskToWait = StopInternal();
            EmitTelemetryLocked();
        }

        if (taskToWait != null)
        {
            try { taskToWait.Wait(1000); } catch { }
        }
    }

    /// <summary>
    /// 热更新配置：模式、频段、灵敏度、噪音门限、平滑度、BPM/幅度、轴勾选、自动让位均即时生效；
    /// 仅当音频源类型、输出设备或目标进程变更时才无缝重建音频捕获会话。
    /// </summary>
    public void UpdateOptions(AudioReactiveOptions newOptions)
    {
        if (newOptions == null)
            return;

        lock (_sync)
        {
            var next = newOptions.Clone();
            var sourceChanged = _options.SourceKind != next.SourceKind
                || !string.Equals(_options.DeviceId, next.DeviceId, StringComparison.OrdinalIgnoreCase)
                || _options.TargetProcessId != next.TargetProcessId;

            _options = next;

            if (!IsRunning || !sourceChanged)
                return;

            Logger.Info("音频律动源变更，热重建捕获会话：{0}", next.SourceKind);
            _lastError = null;
            _analyzer.Reset();
            _lastSampleTicks = Environment.TickCount64;
            CleanupSession();

            try
            {
                _session = _captureProvider.CreateSession(_options);
                _session.SamplesAvailable += OnSamplesAvailable;
                _session.CaptureFaulted += OnCaptureFaulted;
                _session.Start();
            }
            catch (Exception e)
            {
                _lastError = e.Message;
                Logger.Warn(e, "重建音频捕获会话失败");
                CleanupSession();
            }

            EmitTelemetryLocked();
        }
    }

    /// <summary>单步推进（同时供 50Hz 主循环与单元测试直接驱动）。</summary>
    internal AudioReactiveTelemetry StepOnce(double deltaSeconds)
    {
        lock (_sync)
        {
            var dt = Math.Clamp(deltaSeconds, 0.001, 0.1);

            // 若超过 45ms 没有收到音频包（WASAPI 静音时不发包），主动推进静音衰减
            if (Environment.TickCount64 - Volatile.Read(ref _lastSampleTicks) > 45)
                _analyzer.PushSilence(dt, _options);

            var frame = _analyzer.LatestFrame;
            if (_pendingBeatPulse)
            {
                frame = frame with
                {
                    BeatTriggered = true,
                    BeatStrength = Math.Max(frame.BeatStrength, _pendingBeatStrength),
                };
                _pendingBeatPulse = false;
                _pendingBeatStrength = 0;
                _beatPulseRemaining = 0.16;
            }
            else if (_beatPulseRemaining > 0)
            {
                _beatPulseRemaining = Math.Max(0, _beatPulseRemaining - dt);
            }

            var yieldReason = DetermineYieldReason();
            _yieldReason = yieldReason;

            if (yieldReason != AudioYieldReason.None)
            {
                if (_isActivelyDriving)
                {
                    _isActivelyDriving = false;
                    ReleaseOwnedOverrideLocked();
                }

                return BuildTelemetryLocked(frame);
            }

            if (!_isActivelyDriving)
            {
                // 首次接管或让位后恢复：从硬件当前轴位置平滑融合 0.35s
                _generator.BeginSmoothBlendFrom(_host.GetCurrentAxisValues(), 0.35);
                _isActivelyDriving = true;
            }

            var axisValues = _generator.Step(frame, _options, dt);
            if (axisValues.Count > 0)
            {
                _lastOwnedFrame = axisValues;
                _host.ApplyLiveValues(axisValues);
            }

            return BuildTelemetryLocked(frame);
        }
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        var lastTick = sw.Elapsed.TotalSeconds;
        var lastTelemetry = lastTick;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(20, token).ConfigureAwait(false);
                var now = sw.Elapsed.TotalSeconds;
                var dt = Math.Clamp(now - lastTick, 0.005, 0.1);
                lastTick = now;

                var telemetry = StepOnce(dt);

                // 20Hz 推送 UI 电平表与状态，流畅又不占 CPU
                if (now - lastTelemetry >= 0.05)
                {
                    lastTelemetry = now;
                    TelemetryUpdated?.Invoke(telemetry);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception e)
        {
            Logger.Warn(e, "音频律动主循环异常退出");
        }
    }

    private void OnSamplesAvailable(float[] buffer, int count, int sampleRate)
    {
        if (count <= 0)
            return;

        lock (_sync)
        {
            Volatile.Write(ref _lastSampleTicks, Environment.TickCount64);
            var frame = _analyzer.PushSamples(buffer.AsSpan(0, count), sampleRate, _options);
            if (frame.BeatTriggered)
            {
                _pendingBeatPulse = true;
                _pendingBeatStrength = Math.Max(_pendingBeatStrength, frame.BeatStrength);
            }
        }
    }

    private void OnCaptureFaulted(string message)
    {
        lock (_sync)
        {
            _lastError = message;
            EmitTelemetryLocked();
        }
    }

    private AudioYieldReason DetermineYieldReason()
    {
        if (!_options.AutoYield)
            return AudioYieldReason.None;

        if (_host.IsVideoScriptPlaying)
            return AudioYieldReason.VideoScript;

        if (_host.IsAiControlActive)
            return AudioYieldReason.AiControl;

        if (_host.IsButtplugActive)
            return AudioYieldReason.Buttplug;

        if (_host.HasExternalOverride(_lastOwnedFrame))
            return AudioYieldReason.OtherOverride;

        return AudioYieldReason.None;
    }

    private void ReleaseOwnedOverrideLocked()
    {
        var owned = _lastOwnedFrame;
        _lastOwnedFrame = null;
        if (owned != null)
            _host.ReleaseLiveValues(owned);
    }

    private Task StopInternal()
    {
        var cts = _loopCts;
        var task = _loopTask;
        _loopCts = null;
        _loopTask = null;

        try { cts?.Cancel(); } catch { }
        cts?.Dispose();

        CleanupSession();
        _isActivelyDriving = false;
        _yieldReason = AudioYieldReason.None;
        ReleaseOwnedOverrideLocked();
        _analyzer.Reset();

        return task;
    }

    private void CleanupSession()
    {
        if (_session == null)
            return;

        _session.SamplesAvailable -= OnSamplesAvailable;
        _session.CaptureFaulted -= OnCaptureFaulted;
        try { _session.Dispose(); } catch { }
        _session = null;
    }

    private AudioReactiveTelemetry BuildTelemetryLocked(AudioAnalysisFrame frame) => new()
    {
        IsRunning = IsRunning,
        IsActivelyDriving = _isActivelyDriving,
        IsSilent = frame.IsSilent,
        YieldReason = _yieldReason,
        SourceDescription = _session?.SourceDescription ?? "默认系统输出",
        ActiveStrokeName = _generator.ActiveStrokeName,
        CurrentBpm = _generator.CurrentBpm,
        CurrentAmplitude = _generator.CurrentAmplitude,
        BassLevel = frame.BassLevel,
        MidLevel = frame.MidLevel,
        TrebleLevel = frame.TrebleLevel,
        EnvelopeLevel = frame.Envelope,
        BeatPulse = _beatPulseRemaining > 0,
        LastError = _lastError,
    };

    private void EmitTelemetryLocked()
        => TelemetryUpdated?.Invoke(BuildTelemetryLocked(_analyzer.LatestFrame));

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Stop();
    }
}
