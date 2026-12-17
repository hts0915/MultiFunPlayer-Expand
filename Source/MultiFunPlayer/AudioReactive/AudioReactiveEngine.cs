using MultiFunPlayer.AiControl;
using MultiFunPlayer.Common;
using NLog;
using System.Diagnostics;

namespace MultiFunPlayer.AudioReactive;

/// <summary>
/// 系统音频实时律动总控引擎（50Hz 驱动循环）：
/// - 衔接 <see cref="IAudioCaptureSession"/> → <see cref="AudioSpectrumAnalyzer"/> → <see cref="AudioMotionGenerator"/> → <see cref="IAudioReactiveHost"/>
/// - 并行仿真评估 4 个频段在当前模式与参数下能反应到设备 L0 的实际运动行程（2.5s 峰峰值），实时标出最大行程频段
/// - 支持热更新所有参数与可选的“自动切换最大行程频段”
/// - 支持高优先级控制源自动让位（视频脚本 / AI 控制 / Buttplug / 脚本预设与 Ayva 随机），对方结束后 0.35s 平滑接回
/// </summary>
internal sealed class AudioReactiveEngine : IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private static readonly DeviceAxis L0Axis = DeviceAxis.Parse("L0");
    private const double StrokeWindowSeconds = 1.8;

    private sealed class BandStrokeProbe
    {
        public readonly AudioBandFocus Band;
        public readonly AudioMotionGenerator Generator;
        public readonly Queue<(double TimeSec, double Value)> L0Window = new();
        public bool PendingBeat;
        public double PendingBeatStrength;
        public bool LastStepBeat;
        public double LastStepBeatStrength;
        public double SmoothedStroke;
        public double RawStroke;

        public BandStrokeProbe(AudioBandFocus band, AiStrokeLibrary strokeLibrary)
        {
            Band = band;
            Generator = new AudioMotionGenerator(strokeLibrary, seed: 1);
        }

        public void Reset()
        {
            L0Window.Clear();
            PendingBeat = false;
            PendingBeatStrength = 0;
            LastStepBeat = false;
            LastStepBeatStrength = 0;
            SmoothedStroke = 0;
            RawStroke = 0;
        }
    }

    private readonly IAudioCaptureProvider _captureProvider;
    private readonly IAudioReactiveHost _host;
    private readonly AiStrokeLibrary _strokeLibrary;
    private readonly AudioSpectrumAnalyzer _analyzer = new();
    private readonly AudioMotionGenerator _generator;
    private readonly Dictionary<AudioBandFocus, BandStrokeProbe> _bandProbes = [];
    private readonly Queue<(double TimeSec, double Value)> _actualL0Window = new();
    private readonly object _sync = new();

    private AudioReactiveOptions _options = new();
    private AudioBandFocus _effectiveBandFocus = AudioBandFocus.VoiceAsmr;
    private AudioBandFocus? _bestStrokeBand;
    private AudioBandFocus? _bestChallengerBand;
    private double _bestChallengerHeldSeconds;
    private double _autoSwitchHeldSeconds;
    private double _simClockSeconds;
    private double _actualDeviceStroke;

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
        _strokeLibrary = strokeLibrary ?? new AiStrokeLibrary();
        _generator = new AudioMotionGenerator(_strokeLibrary);

        foreach (var band in AudioSpectrumAnalyzer.AllBands)
            _bandProbes[band] = new BandStrokeProbe(band, _strokeLibrary);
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
            _effectiveBandFocus = _options.BandFocus;
            _lastError = null;
            _yieldReason = AudioYieldReason.None;
            _isActivelyDriving = false;
            _pendingBeatPulse = false;
            _pendingBeatStrength = 0;
            _beatPulseRemaining = 0;
            _lastSampleTicks = Environment.TickCount64;
            _analyzer.Reset();
            ResetStrokeEvaluatorsLocked();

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
    /// 热更新配置：模式、频段、灵敏度、噪音门限、平滑度、BPM/幅度、轴勾选、自动让位、自动最大行程频段均即时生效；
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
            var modeChanged = _options.MotionMode != next.MotionMode;

            _options = next;
            if (!_options.AutoBestBand)
                _effectiveBandFocus = _options.BandFocus;

            if (modeChanged)
                ResetStrokeEvaluatorsLocked();

            if (!IsRunning || !sourceChanged)
                return;

            Logger.Info("音频律动源变更，热重建捕获会话：{0}", next.SourceKind);
            _lastError = null;
            _analyzer.Reset();
            ResetStrokeEvaluatorsLocked();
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
            _simClockSeconds += dt;

            // 若超过 45ms 没有收到音频包（WASAPI 静音时不发包），主动推进静音衰减
            if (Environment.TickCount64 - Volatile.Read(ref _lastSampleTicks) > 45)
                _analyzer.PushSilence(dt, _options);

            var rawFrame = _analyzer.LatestFrame;

            // 1. 更新 4 个频段的并行 L0 设备行程仿真评估，找出当前反应到设备行程最大的频段
            UpdateBandStrokeProbesLocked(rawFrame, dt);

            // 2. 确定实际用于驱动的频段（支持手动选择或自动追随最大行程频段）
            var activeBand = _options.AutoBestBand ? _effectiveBandFocus : _options.BandFocus;
            _effectiveBandFocus = activeBand;

            var driveFrame = BuildFrameForBand(rawFrame, activeBand, consumeMainBeat: true, dt);

            var yieldReason = DetermineYieldReason();
            _yieldReason = yieldReason;

            if (yieldReason != AudioYieldReason.None)
            {
                if (_isActivelyDriving)
                {
                    _isActivelyDriving = false;
                    ReleaseOwnedOverrideLocked();
                }

                return BuildTelemetryLocked(driveFrame);
            }

            if (!_isActivelyDriving)
            {
                // 首次接管或让位后恢复：从硬件当前轴位置平滑融合 0.35s
                _generator.BeginSmoothBlendFrom(_host.GetCurrentAxisValues(), 0.35);
                _isActivelyDriving = true;
            }

            var axisValues = _generator.Step(driveFrame, _options, dt);
            if (axisValues.Count > 0)
            {
                _lastOwnedFrame = axisValues;
                _host.ApplyLiveValues(axisValues);

                if (axisValues.TryGetValue(L0Axis, out var l0Val))
                    RecordWindowValue(_actualL0Window, _simClockSeconds, l0Val, out _actualDeviceStroke);
            }

            return BuildTelemetryLocked(driveFrame);
        }
    }

    private AudioAnalysisFrame BuildFrameForBand(AudioAnalysisFrame rawFrame, AudioBandFocus band, bool consumeMainBeat, double dt)
    {
        var frame = rawFrame;
        if (rawFrame.BandAnalyses != null && rawFrame.BandAnalyses.TryGetValue(band, out var ba))
        {
            frame = rawFrame with
            {
                FocusLevel = ba.FocusLevel,
                Envelope = ba.Envelope,
                Flux = ba.Flux,
                BeatStrength = ba.BeatStrength,
                BeatTriggered = ba.BeatTriggered,
                IsSilent = ba.IsSilent,
                AgcGain = ba.AgcGain,
            };
        }

        if (consumeMainBeat)
        {
            var probeBeat = _bandProbes.TryGetValue(band, out var bp) && bp.LastStepBeat;
            var probeStrength = probeBeat ? bp.LastStepBeatStrength : 0.0;

            if (probeBeat || frame.BeatTriggered || (_pendingBeatPulse && band == _options.BandFocus))
            {
                var combinedStrength = Math.Max(frame.BeatStrength, Math.Max(probeStrength, band == _options.BandFocus ? _pendingBeatStrength : 0.0));
                frame = frame with
                {
                    BeatTriggered = true,
                    BeatStrength = Math.Max(0.25, combinedStrength),
                };
                _pendingBeatPulse = false;
                _pendingBeatStrength = 0;
                _beatPulseRemaining = 0.16;
            }
            else
            {
                _pendingBeatPulse = false;
                _pendingBeatStrength = 0;
                if (_beatPulseRemaining > 0)
                    _beatPulseRemaining = Math.Max(0, _beatPulseRemaining - dt);
            }
        }

        return frame;
    }

    private void UpdateBandStrokeProbesLocked(AudioAnalysisFrame rawFrame, double dt)
    {
        var probeOptions = new AudioReactiveOptions
        {
            MotionMode = _options.MotionMode,
            StrokeKey = _options.AutoCycleStroke ? "long-stroke-1" : (_options.StrokeKey ?? "long-stroke-1"),
            AutoCycleStroke = false,
            Sensitivity = _options.Sensitivity,
            NoiseGate = _options.NoiseGate,
            Smoothness = _options.Smoothness,
            MinBpm = _options.MinBpm,
            MaxBpm = _options.MaxBpm,
            MinAmplitude = _options.MinAmplitude,
            MaxAmplitude = _options.MaxAmplitude,
            StrokeMultiplier = _options.StrokeMultiplier,
            BeatCooldownMs = _options.BeatCooldownMs,
            EnableAgc = _options.EnableAgc,
            AutoYield = false,
            EnabledAxes = ["L0"],
        };

        var smoothAlpha = 1.0 - Math.Exp(-dt / 0.18);

        AudioBandFocus? topCandidate = null;
        double topScore = 0.0;

        foreach (var band in AudioSpectrumAnalyzer.AllBands)
        {
            var probe = _bandProbes[band];
            AudioBandAnalysis ba;
            if (rawFrame.BandAnalyses != null && rawFrame.BandAnalyses.TryGetValue(band, out var found))
            {
                ba = found;
            }
            else
            {
                ba = new AudioBandAnalysis(band, 0, 0, 0, 0, 0, false, true, 1.0);
            }

            var beatTriggered = ba.BeatTriggered || probe.PendingBeat;
            var beatStrength = Math.Max(ba.BeatStrength, probe.PendingBeatStrength);
            probe.LastStepBeat = beatTriggered;
            probe.LastStepBeatStrength = beatStrength;
            probe.PendingBeat = false;
            probe.PendingBeatStrength = 0;

            var bandFrame = new AudioAnalysisFrame(
                TotalLevel: rawFrame.TotalLevel,
                BassLevel: rawFrame.BassLevel,
                MidLevel: rawFrame.MidLevel,
                TrebleLevel: rawFrame.TrebleLevel,
                FocusLevel: ba.FocusLevel,
                Envelope: ba.Envelope,
                Flux: ba.Flux,
                BeatStrength: beatStrength,
                BeatTriggered: beatTriggered,
                IsSilent: ba.IsSilent,
                AgcGain: ba.AgcGain,
                FullLevel: rawFrame.FullLevel);

            var values = probe.Generator.Step(bandFrame, probeOptions, dt);
            var l0 = values.TryGetValue(L0Axis, out var v) ? v : 0.5;
            RecordWindowValue(probe.L0Window, _simClockSeconds, l0, out var windowSpan);

            // 若该频段已经静音且包络几乎归零，快速收敛行程显示避免残留旧窗值过久
            var effectiveSpan = ba.IsSilent && ba.Envelope < 0.015 ? windowSpan * 0.5 : windowSpan;
            probe.RawStroke = effectiveSpan;
            probe.SmoothedStroke += (effectiveSpan - probe.SmoothedStroke) * smoothAlpha;
            if (probe.SmoothedStroke < 0.002)
                probe.SmoothedStroke = 0.0;

            // 当窄频段与全频综合行程几乎并列时，略微偏好具体窄频段以便直观指出主驱动频段
            var rankScore = band == AudioBandFocus.FullBalanced
                ? probe.SmoothedStroke * 0.96
                : probe.SmoothedStroke;

            if (probe.SmoothedStroke >= 0.03 && rankScore > topScore)
            {
                topScore = rankScore;
                topCandidate = band;
            }
        }

        // 防闪烁滞回更新 BestStrokeBand
        if (!topCandidate.HasValue)
        {
            _bestStrokeBand = null;
            _bestChallengerBand = null;
            _bestChallengerHeldSeconds = 0;
            _autoSwitchHeldSeconds = 0;
            return;
        }

        if (!_bestStrokeBand.HasValue)
        {
            _bestStrokeBand = topCandidate;
            _bestChallengerBand = null;
            _bestChallengerHeldSeconds = 0;
        }
        else if (_bestStrokeBand.Value == topCandidate.Value)
        {
            _bestChallengerBand = null;
            _bestChallengerHeldSeconds = 0;
        }
        else
        {
            var curStroke = _bandProbes[_bestStrokeBand.Value].SmoothedStroke;
            var nextStroke = _bandProbes[topCandidate.Value].SmoothedStroke;
            var clearLead = curStroke < 0.035 || (nextStroke >= curStroke * 1.12 && nextStroke - curStroke >= 0.03);
            if (clearLead)
            {
                if (_bestChallengerBand == topCandidate)
                    _bestChallengerHeldSeconds += dt;
                else
                {
                    _bestChallengerBand = topCandidate;
                    _bestChallengerHeldSeconds = dt;
                }

                if (_bestChallengerHeldSeconds >= 0.35)
                {
                    _bestStrokeBand = topCandidate;
                    _bestChallengerBand = null;
                    _bestChallengerHeldSeconds = 0;
                }
            }
            else
            {
                _bestChallengerBand = null;
                _bestChallengerHeldSeconds = 0;
            }
        }

        // 若开启「自动切换最大行程频段」，持续领先 0.9s 后平滑切换实际驱动频段
        if (_options.AutoBestBand && _bestStrokeBand.HasValue && _bestStrokeBand.Value != _effectiveBandFocus)
        {
            var curDriveStroke = _bandProbes[_effectiveBandFocus].SmoothedStroke;
            var bestDriveStroke = _bandProbes[_bestStrokeBand.Value].SmoothedStroke;
            if (curDriveStroke < 0.05 || (bestDriveStroke >= curDriveStroke * 1.18 && bestDriveStroke - curDriveStroke >= 0.05))
            {
                _autoSwitchHeldSeconds += dt;
                if (_autoSwitchHeldSeconds >= 0.9)
                {
                    _effectiveBandFocus = _bestStrokeBand.Value;
                    _autoSwitchHeldSeconds = 0;
                }
            }
            else
            {
                _autoSwitchHeldSeconds = 0;
            }
        }
        else
        {
            _autoSwitchHeldSeconds = 0;
        }
    }

    private static void RecordWindowValue(Queue<(double TimeSec, double Value)> window, double nowSec, double value, out double span)
    {
        window.Enqueue((nowSec, value));
        var cutoff = nowSec - StrokeWindowSeconds;
        while (window.Count > 1 && window.Peek().TimeSec < cutoff)
            window.Dequeue();

        if (window.Count < 2)
        {
            span = 0.0;
            return;
        }

        double minV = double.MaxValue, maxV = double.MinValue;
        foreach (var item in window)
        {
            if (item.Value < minV) minV = item.Value;
            if (item.Value > maxV) maxV = item.Value;
        }

        span = Math.Clamp(maxV - minV, 0.0, 1.0);
    }

    private void ResetStrokeEvaluatorsLocked()
    {
        _simClockSeconds = 0;
        _actualDeviceStroke = 0;
        _actualL0Window.Clear();
        _bestStrokeBand = null;
        _bestChallengerBand = null;
        _bestChallengerHeldSeconds = 0;
        _autoSwitchHeldSeconds = 0;
        foreach (var probe in _bandProbes.Values)
            probe.Reset();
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

            if (frame.BandAnalyses != null)
            {
                foreach (var (band, ba) in frame.BandAnalyses)
                {
                    if (ba.BeatTriggered && _bandProbes.TryGetValue(band, out var probe))
                    {
                        probe.PendingBeat = true;
                        probe.PendingBeatStrength = Math.Max(probe.PendingBeatStrength, ba.BeatStrength);
                    }
                }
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
        ResetStrokeEvaluatorsLocked();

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

    private AudioReactiveTelemetry BuildTelemetryLocked(AudioAnalysisFrame frame)
    {
        var metrics = new List<AudioBandStrokeMetric>(AudioSpectrumAnalyzer.AllBands.Count);
        foreach (var band in AudioSpectrumAnalyzer.AllBands)
        {
            var probe = _bandProbes[band];
            var level = band switch
            {
                AudioBandFocus.BassBeat => frame.BassLevel,
                AudioBandFocus.TrebleBreath => frame.TrebleLevel,
                AudioBandFocus.FullBalanced => frame.FullLevel,
                _ => frame.MidLevel,
            };

            metrics.Add(new AudioBandStrokeMetric(
                Band: band,
                Level: Math.Clamp(level, 0, 1),
                EstimatedDeviceStroke: Math.Clamp(probe.SmoothedStroke, 0, 1),
                IsBestStroke: _bestStrokeBand.HasValue && _bestStrokeBand.Value == band,
                IsActiveBand: _effectiveBandFocus == band));
        }

        var bestAmount = _bestStrokeBand.HasValue
            ? Math.Clamp(_bandProbes[_bestStrokeBand.Value].SmoothedStroke, 0, 1)
            : 0.0;

        return new AudioReactiveTelemetry
        {
            IsRunning = IsRunning,
            IsActivelyDriving = _isActivelyDriving,
            IsSilent = frame.IsSilent,
            YieldReason = _yieldReason,
            SourceDescription = _session?.SourceDescription ?? "默认系统输出",
            ActiveStrokeName = _generator.ActiveStrokeName,
            CurrentBpm = _generator.CurrentBpm,
            CurrentAmplitude = _generator.CurrentAmplitude,
            ActualDeviceStroke = Math.Clamp(_actualDeviceStroke, 0, 1),
            BassLevel = frame.BassLevel,
            MidLevel = frame.MidLevel,
            TrebleLevel = frame.TrebleLevel,
            FullLevel = frame.FullLevel,
            EnvelopeLevel = frame.Envelope,
            BeatPulse = _beatPulseRemaining > 0,
            ActiveBandFocus = _effectiveBandFocus,
            BestStrokeBand = _bestStrokeBand,
            BestStrokeAmount = bestAmount,
            BandStrokeMetrics = metrics,
            LastError = _lastError,
        };
    }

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
