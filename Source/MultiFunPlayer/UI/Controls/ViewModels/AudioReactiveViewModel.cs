using MultiFunPlayer.AiControl;
using MultiFunPlayer.AudioReactive;
using MultiFunPlayer.Common;
using MultiFunPlayer.Settings;
using MultiFunPlayer.Shortcut;
using Newtonsoft.Json.Linq;
using NLog;
using PropertyChanged;
using Stylet;
using StyletIoC;
using System.Collections.ObjectModel;
using System.Windows.Media;

namespace MultiFunPlayer.UI.Controls.ViewModels;

/// <summary>
/// 左侧栏「音频律动」内置面板视图模型：
/// - 实时捕获系统默认输出 / 指定声卡 / 指定软件进程（Windows Process Loopback）
/// - 三种体感模式一键切换（Ayva 多轴招式调制 / 音量包络跟随 / 鼓点瞬态触发）
/// - 针对无脚本视频 / 直播 / ASMR（人声、喘息、环境音）优化默认频段与自适应增益
/// - 高优先级控制源（视频脚本 / AI / Buttplug / 脚本预设与 Ayva 随机）接管时自动让位并平滑恢复
/// </summary>
internal sealed class AudioReactiveViewModel : Screen, IHandle<SettingsMessage>, IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private static readonly Brush RunningBrush = CreateFrozenBrush(0x2E, 0x7D, 0x32);
    private static readonly Brush YieldedBrush = CreateFrozenBrush(0xEF, 0x6C, 0x00);
    private static readonly Brush SilentBrush = CreateFrozenBrush(0x19, 0x76, 0xD2);
    private static readonly Brush ErrorBrush = CreateFrozenBrush(0xC6, 0x28, 0x28);
    private static readonly Brush IdleBrush = CreateFrozenBrush(0x75, 0x75, 0x75);

    private readonly IContainer _container;
    private readonly AiStrokeLibrary _strokeLibrary = new();
    private AudioReactiveEngine _engine;
    private bool _loading;
    private bool _syncingAxes;
    private bool _disposed;

    public ObservableCollection<AudioDeviceDescriptor> OutputDevices { get; } = [];
    public ObservableCollection<AudioProcessDescriptor> AudioProcesses { get; } = [];
    public List<AudioAxisOption> AxisOptions { get; } = [];
    public IReadOnlyList<AudioStrokeChoice> StrokeChoices { get; }
    public List<AudioBandRowViewModel> BandRows { get; } =
    [
        new(AudioBandFocus.BassBeat, "低音鼓点", "20–160Hz", CreateFrozenBrush(0x3F, 0x51, 0xB5)),
        new(AudioBandFocus.VoiceAsmr, "人声 / ASMR", "150–3.5kHz", CreateFrozenBrush(0x00, 0x89, 0x7B)),
        new(AudioBandFocus.TrebleBreath, "高频气声", "2–8kHz", CreateFrozenBrush(0xFB, 0x8C, 0x00)),
        new(AudioBandFocus.FullBalanced, "全频综合", "60–4kHz", CreateFrozenBrush(0x7E, 0x57, 0xC2)),
    ];

    public IReadOnlyList<AudioChoiceItem<AudioCaptureSourceKind>> SourceKindChoices { get; } =
    [
        new(AudioCaptureSourceKind.DefaultOutput, "默认系统输出"),
        new(AudioCaptureSourceKind.OutputDevice, "指定输出设备"),
        new(AudioCaptureSourceKind.Process, "指定软件进程"),
    ];

    public IReadOnlyList<AudioChoiceItem<AudioMotionMode>> MotionModeChoices { get; } =
    [
        new(AudioMotionMode.AyvaModulation, "Ayva 多轴调制"),
        new(AudioMotionMode.EnvelopeFollow, "音量包络跟随"),
        new(AudioMotionMode.BeatTrigger, "鼓点 / 瞬态触发"),
    ];

    public IReadOnlyList<AudioChoiceItem<AudioBandFocus>> BandFocusChoices { get; } =
    [
        new(AudioBandFocus.VoiceAsmr, "人声 / ASMR (150–3500Hz)"),
        new(AudioBandFocus.FullBalanced, "全频综合 (60–4000Hz)"),
        new(AudioBandFocus.BassBeat, "低音鼓点 (20–160Hz)"),
        new(AudioBandFocus.TrebleBreath, "高频气声 (2000–8000Hz)"),
    ];

    public bool IsEnabled { get; set; }
    public AudioCaptureSourceKind SourceKind { get; set; } = AudioCaptureSourceKind.DefaultOutput;
    public AudioDeviceDescriptor SelectedOutputDevice { get; set; }
    public AudioProcessDescriptor SelectedAudioProcess { get; set; }
    private string _savedDeviceId;
    private string _savedProcessName;

    public AudioMotionMode MotionMode { get; set; } = AudioMotionMode.AyvaModulation;
    public AudioBandFocus BandFocus { get; set; } = AudioBandFocus.VoiceAsmr;
    public string SelectedStrokeKey { get; set; } = "orbit-tease";
    public bool AutoCycleStroke { get; set; } = true;

    public List<AudioMultiplierPreset> StrokeMultiplierPresets { get; } =
    [
        new(1.0, "1.0x"),
        new(1.25, "1.25x"),
        new(1.5, "1.5x"),
        new(2.0, "2.0x"),
        new(2.5, "2.5x"),
        new(3.0, "3.0x"),
    ];

    public double Sensitivity { get; set; } = 1.15;
    public double NoiseGate { get; set; } = 0.06;
    public double Smoothness { get; set; } = 0.55;
    public double MinBpm { get; set; } = 18.0;
    public double MaxBpm { get; set; } = 105.0;
    public double MinAmplitude { get; set; } = 0.18;
    public double MaxAmplitude { get; set; } = 0.85;
    public double StrokeMultiplier { get; set; } = 1.0;
    public int BeatCooldownMs { get; set; } = 220;
    public bool EnableAgc { get; set; } = true;
    public bool AutoYield { get; set; } = true;
    public bool AutoBestBand { get; set; }

    // 实时遥测（20Hz 更新）
    public double BassPercent { get; private set; }
    public double MidPercent { get; private set; }
    public double TreblePercent { get; private set; }
    public double EnvelopePercent { get; private set; }
    public double ActualDeviceStrokePercent { get; private set; }
    public bool BeatPulse { get; private set; }
    public double CurrentBpm { get; private set; }
    public double CurrentAmplitudePercent { get; private set; }
    public AudioBandFocus ActiveBandFocus { get; private set; } = AudioBandFocus.VoiceAsmr;
    public AudioBandFocus? BestStrokeBand { get; private set; }
    public double BestStrokePercent { get; private set; }
    public string BestStrokeSummaryText => !IsEnabled
        ? "开启后实时对比各频段对设备的实际行程"
        : BestStrokeBand.HasValue
            ? $"最大行程：{FormatBandShortName(BestStrokeBand.Value)}（预计行程 {BestStrokePercent:0}%）"
            : "最大行程：等待音频信号…";
    public bool CanSwitchToBestBand => IsEnabled && !AutoBestBand && BestStrokeBand.HasValue && BestStrokeBand.Value != ActiveBandFocus;
    public string ActiveStrokeName { get; private set; } = "环绕挑逗";
    public string ActiveSourceDescription { get; private set; } = "默认系统输出";
    public string LastError { get; private set; }
    public bool HasError => !string.IsNullOrWhiteSpace(LastError);

    public string StatusBadgeText { get; private set; } = "未启动";
    public Brush StatusBadgeBrush { get; private set; } = IdleBrush;
    public string TabStatusContent { get; private set; } = string.Empty;
    public Brush TabStatusForeground { get; private set; } = IdleBrush;

    public bool IsOutputDeviceMode => SourceKind == AudioCaptureSourceKind.OutputDevice;
    public bool IsProcessMode => SourceKind == AudioCaptureSourceKind.Process;
    public bool IsAyvaMode => MotionMode == AudioMotionMode.AyvaModulation;
    public bool IsManualStrokeVisible => IsAyvaMode && !AutoCycleStroke;
    public bool IsBeatMode => MotionMode == AudioMotionMode.BeatTrigger;

    public string SensitivityText => $"{Sensitivity:F2}x";
    public string NoiseGateText => $"{NoiseGate * 100:0}%";
    public string SmoothnessText => $"{Smoothness * 100:0}%";
    public string AmplitudeRangeText => $"{MinAmplitude * 100:0}% – {MaxAmplitude * 100:0}%";
    public string StrokeMultiplierText => $"{StrokeMultiplier:F2}x";
    public string BpmRangeText => $"{MinBpm:0} – {MaxBpm:0} BPM";
    public string LiveMotionText => !IsEnabled
        ? "开启后实时分析电脑音频并驱动所选轴"
        : $"{ActiveStrokeName} · {CurrentBpm:0} BPM · 幅度 {CurrentAmplitudePercent:0}%";

    public AudioReactiveViewModel(IContainer container, IEventAggregator eventAggregator, IShortcutManager shortcutManager)
    {
        _container = container;
        StrokeChoices = _strokeLibrary.Descriptors
            .Select(d => new AudioStrokeChoice(d.Key, $"{d.ChineseName} ({d.Key})"))
            .ToList();

        RebuildAxisOptions(["L0", "R0", "R1", "R2"]);
        SyncActiveBandRowHighlight();
        SyncStrokeMultiplierPresetHighlight();
        RefreshAudioSources();

        eventAggregator.Subscribe(this);
        RegisterShortcuts(shortcutManager);
    }

    private AudioReactiveEngine EnsureEngine()
    {
        if (_engine != null)
            return _engine;

        var host = new AudioReactiveHostBridge(
            _container.Get<ScriptViewModel>(),
            _container.Get<AiControlSettingsViewModel>(),
            _container.Get<ButtplugServerSettingsViewModel>(),
            _container.Get<TCodeUdpServerSettingsViewModel>());
        _engine = new AudioReactiveEngine(new WasapiAudioCaptureProvider(), host, _strokeLibrary);
        _engine.TelemetryUpdated += HandleTelemetryUpdated;
        return _engine;
    }

    public void OnIsEnabledChanged()
    {
        if (_loading)
            return;

        if (IsEnabled)
            StartEngine();
        else
            StopEngine();
    }

    public void OnSourceKindChanged()
    {
        if (!_loading && (IsOutputDeviceMode || IsProcessMode))
            RefreshAudioSources();

        PushOptionsHotUpdate();
    }

    public void OnSelectedOutputDeviceChanged()
    {
        if (SelectedOutputDevice != null)
            _savedDeviceId = SelectedOutputDevice.Id;
        PushOptionsHotUpdate();
    }

    public void OnSelectedAudioProcessChanged()
    {
        if (SelectedAudioProcess != null)
            _savedProcessName = SelectedAudioProcess.ProcessName;
        PushOptionsHotUpdate();
    }

    public void OnMotionModeChanged() => PushOptionsHotUpdate();
    public void OnBandFocusChanged()
    {
        if (!AutoBestBand)
            ActiveBandFocus = BandFocus;
        SyncActiveBandRowHighlight();
        NotifyOfPropertyChange(nameof(CanSwitchToBestBand));
        PushOptionsHotUpdate();
    }

    public void OnAutoBestBandChanged()
    {
        if (!AutoBestBand)
            ActiveBandFocus = BandFocus;
        SyncActiveBandRowHighlight();
        NotifyOfPropertyChange(nameof(CanSwitchToBestBand));
        PushOptionsHotUpdate();
    }

    public void OnSelectBandRow(AudioBandFocus band)
    {
        if (AutoBestBand)
            AutoBestBand = false;
        BandFocus = band;
    }

    public void OnSwitchToBestBand()
    {
        if (BestStrokeBand.HasValue)
            BandFocus = BestStrokeBand.Value;
    }
    public void OnSelectedStrokeKeyChanged() => PushOptionsHotUpdate();
    public void OnAutoCycleStrokeChanged() => PushOptionsHotUpdate();
    public void OnSensitivityChanged() => PushOptionsHotUpdate();
    public void OnNoiseGateChanged() => PushOptionsHotUpdate();
    public void OnSmoothnessChanged() => PushOptionsHotUpdate();

    public void OnMinBpmChanged()
    {
        if (MaxBpm < MinBpm + 5)
            MaxBpm = Math.Min(240, MinBpm + 5);
        PushOptionsHotUpdate();
    }

    public void OnMaxBpmChanged()
    {
        if (MinBpm > MaxBpm - 5)
            MinBpm = Math.Max(5, MaxBpm - 5);
        PushOptionsHotUpdate();
    }

    public void OnMinAmplitudeChanged()
    {
        if (MaxAmplitude < MinAmplitude + 0.05)
            MaxAmplitude = Math.Min(1.0, MinAmplitude + 0.05);
        PushOptionsHotUpdate();
    }

    public void OnMaxAmplitudeChanged()
    {
        if (MinAmplitude > MaxAmplitude - 0.05)
            MinAmplitude = Math.Max(0.05, MaxAmplitude - 0.05);
        PushOptionsHotUpdate();
    }

    public void OnStrokeMultiplierChanged()
    {
        SyncStrokeMultiplierPresetHighlight();
        PushOptionsHotUpdate();
    }

    public void OnSelectStrokeMultiplier(double multiplier)
    {
        StrokeMultiplier = Math.Clamp(multiplier, 0.5, 3.0);
    }

    private void SyncStrokeMultiplierPresetHighlight()
    {
        foreach (var p in StrokeMultiplierPresets)
            p.IsSelected = Math.Abs(p.Value - StrokeMultiplier) < 0.03;
    }

    public void OnBeatCooldownMsChanged() => PushOptionsHotUpdate();
    public void OnEnableAgcChanged() => PushOptionsHotUpdate();
    public void OnAutoYieldChanged() => PushOptionsHotUpdate();

    public void OnRefreshSources() => RefreshAudioSources();

    public void OnApplyPresetAsmr()
    {
        ApplyScenePreset(
            mode: AudioMotionMode.AyvaModulation,
            band: AudioBandFocus.VoiceAsmr,
            sensitivity: 1.35,
            noiseGate: 0.05,
            smoothness: 0.68,
            minBpm: 16,
            maxBpm: 78,
            minAmp: 0.16,
            maxAmp: 0.78,
            cooldownMs: 260,
            enableAgc: true);
    }

    public void OnApplyPresetVideo()
    {
        ApplyScenePreset(
            mode: AudioMotionMode.AyvaModulation,
            band: AudioBandFocus.FullBalanced,
            sensitivity: 1.15,
            noiseGate: 0.06,
            smoothness: 0.52,
            minBpm: 20,
            maxBpm: 105,
            minAmp: 0.20,
            maxAmp: 0.85,
            cooldownMs: 220,
            enableAgc: true);
    }

    public void OnApplyPresetMusic()
    {
        ApplyScenePreset(
            mode: AudioMotionMode.BeatTrigger,
            band: AudioBandFocus.BassBeat,
            sensitivity: 1.10,
            noiseGate: 0.08,
            smoothness: 0.35,
            minBpm: 35,
            maxBpm: 140,
            minAmp: 0.25,
            maxAmp: 0.90,
            cooldownMs: 190,
            enableAgc: true);
    }

    public void OnSelectAllAxes()
    {
        _syncingAxes = true;
        foreach (var opt in AxisOptions)
            opt.IsSelected = true;
        _syncingAxes = false;
        PushOptionsHotUpdate();
    }

    public void OnSelectL0Only()
    {
        _syncingAxes = true;
        foreach (var opt in AxisOptions)
            opt.IsSelected = opt.AxisName.Equals("L0", StringComparison.OrdinalIgnoreCase);
        _syncingAxes = false;
        PushOptionsHotUpdate();
    }

    private void ApplyScenePreset(
        AudioMotionMode mode,
        AudioBandFocus band,
        double sensitivity,
        double noiseGate,
        double smoothness,
        double minBpm,
        double maxBpm,
        double minAmp,
        double maxAmp,
        int cooldownMs,
        bool enableAgc)
    {
        var prevLoading = _loading;
        _loading = true;
        try
        {
            MotionMode = mode;
            BandFocus = band;
            Sensitivity = sensitivity;
            NoiseGate = noiseGate;
            Smoothness = smoothness;
            MinBpm = minBpm;
            MaxBpm = maxBpm;
            MinAmplitude = minAmp;
            MaxAmplitude = maxAmp;
            BeatCooldownMs = cooldownMs;
            EnableAgc = enableAgc;
        }
        finally
        {
            _loading = prevLoading;
        }

        PushOptionsHotUpdate();
    }

    private void RefreshAudioSources()
    {
        var provider = new WasapiAudioCaptureProvider();
        var devices = provider.EnumerateOutputDevices();
        var processes = provider.EnumerateAudioProcesses();

        var prevDeviceId = SelectedOutputDevice?.Id ?? _savedDeviceId;
        var prevPid = SelectedAudioProcess?.ProcessId ?? 0;
        var prevProcName = SelectedAudioProcess?.ProcessName ?? _savedProcessName;

        OutputDevices.Clear();
        foreach (var d in devices)
            OutputDevices.Add(d);

        SelectedOutputDevice = OutputDevices.FirstOrDefault(d => string.Equals(d.Id, prevDeviceId, StringComparison.OrdinalIgnoreCase))
                            ?? OutputDevices.FirstOrDefault(d => d.IsDefault)
                            ?? OutputDevices.FirstOrDefault();

        AudioProcesses.Clear();
        foreach (var p in processes)
            AudioProcesses.Add(p);

        SelectedAudioProcess = AudioProcesses.FirstOrDefault(p => prevPid > 0 && p.ProcessId == prevPid)
                            ?? AudioProcesses.FirstOrDefault(p => !string.IsNullOrWhiteSpace(prevProcName) && p.ProcessName.Equals(prevProcName, StringComparison.OrdinalIgnoreCase))
                            ?? AudioProcesses.FirstOrDefault();
    }

    private void StartEngine()
    {
        if (IsProcessMode && SelectedAudioProcess == null)
            RefreshAudioSources();

        EnsureEngine().Start(BuildOptions());
    }

    private void StopEngine()
    {
        _engine?.Stop();
        ResetMetersToIdle();
    }

    private void PushOptionsHotUpdate()
    {
        if (_loading || !IsEnabled)
            return;

        _engine?.UpdateOptions(BuildOptions());
    }

    private AudioReactiveOptions BuildOptions()
    {
        var selectedAxes = AxisOptions.Where(a => a.IsSelected).Select(a => a.AxisName).ToList();
        if (selectedAxes.Count == 0)
            selectedAxes.Add("L0");

        return new AudioReactiveOptions
        {
            SourceKind = SourceKind,
            DeviceId = SelectedOutputDevice?.Id ?? _savedDeviceId,
            TargetProcessId = SelectedAudioProcess?.ProcessId ?? 0,
            TargetProcessName = SelectedAudioProcess?.ProcessName ?? _savedProcessName,
            MotionMode = MotionMode,
            BandFocus = BandFocus,
            StrokeKey = SelectedStrokeKey,
            AutoCycleStroke = AutoCycleStroke,
            Sensitivity = Sensitivity,
            NoiseGate = NoiseGate,
            Smoothness = Smoothness,
            MinBpm = MinBpm,
            MaxBpm = MaxBpm,
            MinAmplitude = MinAmplitude,
            MaxAmplitude = MaxAmplitude,
            StrokeMultiplier = StrokeMultiplier,
            BeatCooldownMs = BeatCooldownMs,
            EnableAgc = EnableAgc,
            AutoYield = AutoYield,
            AutoBestBand = AutoBestBand,
            EnabledAxes = selectedAxes,
        };
    }

    private void HandleTelemetryUpdated(AudioReactiveTelemetry telemetry)
    {
        if (_disposed)
            return;

        Execute.PostToUIThread(() =>
        {
            if (_disposed)
                return;

            BassPercent = Math.Clamp(telemetry.BassLevel * 100.0, 0, 100);
            MidPercent = Math.Clamp(telemetry.MidLevel * 100.0, 0, 100);
            TreblePercent = Math.Clamp(telemetry.TrebleLevel * 100.0, 0, 100);
            EnvelopePercent = Math.Clamp(telemetry.EnvelopeLevel * 100.0, 0, 100);
            ActualDeviceStrokePercent = Math.Clamp(telemetry.ActualDeviceStroke * 100.0, 0, 100);
            BeatPulse = telemetry.BeatPulse;
            CurrentBpm = telemetry.CurrentBpm;
            CurrentAmplitudePercent = Math.Clamp(telemetry.CurrentAmplitude * 100.0, 0, 100);
            ActiveBandFocus = telemetry.ActiveBandFocus;
            BestStrokeBand = telemetry.BestStrokeBand;
            BestStrokePercent = Math.Clamp(telemetry.BestStrokeAmount * 100.0, 0, 100);
            if (telemetry.BandStrokeMetrics != null && telemetry.BandStrokeMetrics.Count > 0)
            {
                foreach (var metric in telemetry.BandStrokeMetrics)
                {
                    var row = BandRows.FirstOrDefault(r => r.Band == metric.Band);
                    if (row != null)
                    {
                        row.LevelPercent = Math.Clamp(metric.Level * 100.0, 0, 100);
                        row.EstimatedStrokePercent = Math.Clamp(metric.EstimatedDeviceStroke * 100.0, 0, 100);
                        row.IsBestStroke = metric.IsBestStroke;
                        row.IsActiveBand = metric.IsActiveBand;
                    }
                }
            }
            NotifyOfPropertyChange(nameof(BestStrokeSummaryText));
            NotifyOfPropertyChange(nameof(CanSwitchToBestBand));
            ActiveStrokeName = string.IsNullOrWhiteSpace(telemetry.ActiveStrokeName) ? "待机" : telemetry.ActiveStrokeName;
            ActiveSourceDescription = telemetry.SourceDescription;
            LastError = telemetry.LastError;

            if (!telemetry.IsRunning)
            {
                StatusBadgeText = string.IsNullOrWhiteSpace(telemetry.LastError) ? "未启动" : "启动失败";
                StatusBadgeBrush = string.IsNullOrWhiteSpace(telemetry.LastError) ? IdleBrush : ErrorBrush;
                TabStatusContent = string.Empty;
                TabStatusForeground = IdleBrush;
            }
            else if (!string.IsNullOrWhiteSpace(telemetry.LastError))
            {
                StatusBadgeText = "捕获异常";
                StatusBadgeBrush = ErrorBrush;
                TabStatusContent = "异常";
                TabStatusForeground = ErrorBrush;
            }
            else if (telemetry.YieldReason != AudioYieldReason.None)
            {
                var reasonText = telemetry.YieldReason switch
                {
                    AudioYieldReason.VideoScript => "视频脚本",
                    AudioYieldReason.AiControl => "AI 控制",
                    AudioYieldReason.Buttplug => "Buttplug",
                    _ => "其他插件",
                };
                StatusBadgeText = $"已让位：{reasonText}";
                StatusBadgeBrush = YieldedBrush;
                TabStatusContent = "已让位";
                TabStatusForeground = YieldedBrush;
            }
            else if (telemetry.IsSilent)
            {
                StatusBadgeText = "聆听中（静音待机）";
                StatusBadgeBrush = SilentBrush;
                TabStatusContent = "静音待机";
                TabStatusForeground = SilentBrush;
            }
            else
            {
                StatusBadgeText = "律动运行中";
                StatusBadgeBrush = RunningBrush;
                TabStatusContent = "运行中";
                TabStatusForeground = RunningBrush;
            }
        });
    }

    private void ResetMetersToIdle()
    {
        BassPercent = 0;
        MidPercent = 0;
        TreblePercent = 0;
        EnvelopePercent = 0;
        ActualDeviceStrokePercent = 0;
        BestStrokeBand = null;
        BestStrokePercent = 0;
        ActiveBandFocus = BandFocus;
        foreach (var row in BandRows)
        {
            row.LevelPercent = 0;
            row.EstimatedStrokePercent = 0;
            row.IsBestStroke = false;
            row.IsActiveBand = row.Band == BandFocus;
        }
        NotifyOfPropertyChange(nameof(BestStrokeSummaryText));
        NotifyOfPropertyChange(nameof(CanSwitchToBestBand));
        BeatPulse = false;
        CurrentBpm = 0;
        CurrentAmplitudePercent = 0;
        LastError = null;
        StatusBadgeText = "未启动";
        StatusBadgeBrush = IdleBrush;
        TabStatusContent = string.Empty;
        TabStatusForeground = IdleBrush;
    }

    private void SyncActiveBandRowHighlight()
    {
        foreach (var row in BandRows)
            row.IsActiveBand = row.Band == ActiveBandFocus;
    }

    private static string FormatBandShortName(AudioBandFocus band) => band switch
    {
        AudioBandFocus.BassBeat => "低音鼓点 (20–160Hz)",
        AudioBandFocus.TrebleBreath => "高频气声 (2–8kHz)",
        AudioBandFocus.FullBalanced => "全频综合 (60–4kHz)",
        _ => "人声 / ASMR (150–3.5kHz)",
    };

    private void RebuildAxisOptions(IEnumerable<string> selectedNames)
    {
        var selected = new HashSet<string>(selectedNames ?? [], StringComparer.OrdinalIgnoreCase);

        foreach (var existing in AxisOptions)
            existing.SelectionChanged -= HandleAxisSelectionChanged;
        AxisOptions.Clear();

        foreach (var axis in DeviceAxis.All)
        {
            var option = new AudioAxisOption(axis.Name, FormatAxisLabel(axis.Name), selected.Contains(axis.Name));
            option.SelectionChanged += HandleAxisSelectionChanged;
            AxisOptions.Add(option);
        }
    }

    private void HandleAxisSelectionChanged()
    {
        if (_syncingAxes)
            return;

        PushOptionsHotUpdate();
    }

    private static string FormatAxisLabel(string axisName) => axisName.ToUpperInvariant() switch
    {
        "L0" => "L0 上下",
        "L1" => "L1 前后",
        "L2" => "L2 左右",
        "R0" => "R0 扭转",
        "R1" => "R1 翻滚",
        "R2" => "R2 俯仰",
        "V0" => "V0 振动",
        "A0" => "A0 气阀",
        "A1" => "A1 吸力",
        _ => axisName,
    };

    private void RegisterShortcuts(IShortcutManager s)
    {
        s.RegisterAction("AudioReactive::Toggle", () => Execute.PostToUIThread(() => IsEnabled = !IsEnabled));
        s.RegisterAction("AudioReactive::Start", () => Execute.PostToUIThread(() => IsEnabled = true));
        s.RegisterAction("AudioReactive::Stop", () => Execute.PostToUIThread(() => IsEnabled = false));
    }

    public void Handle(SettingsMessage message)
    {
        const string key = "AudioReactive";
        if (message.Action == SettingsAction.Saving)
        {
            var obj = new JObject
            {
                [nameof(SourceKind)] = SourceKind.ToString(),
                ["DeviceId"] = SelectedOutputDevice?.Id ?? _savedDeviceId ?? string.Empty,
                ["TargetProcessName"] = SelectedAudioProcess?.ProcessName ?? _savedProcessName ?? string.Empty,
                [nameof(MotionMode)] = MotionMode.ToString(),
                [nameof(BandFocus)] = BandFocus.ToString(),
                [nameof(SelectedStrokeKey)] = SelectedStrokeKey ?? "orbit-tease",
                [nameof(AutoCycleStroke)] = AutoCycleStroke,
                [nameof(Sensitivity)] = Sensitivity,
                [nameof(NoiseGate)] = NoiseGate,
                [nameof(Smoothness)] = Smoothness,
                [nameof(MinBpm)] = MinBpm,
                [nameof(MaxBpm)] = MaxBpm,
                [nameof(MinAmplitude)] = MinAmplitude,
                [nameof(MaxAmplitude)] = MaxAmplitude,
                [nameof(StrokeMultiplier)] = StrokeMultiplier,
                [nameof(BeatCooldownMs)] = BeatCooldownMs,
                [nameof(EnableAgc)] = EnableAgc,
                [nameof(AutoYield)] = AutoYield,
                [nameof(AutoBestBand)] = AutoBestBand,
                ["EnabledAxes"] = new JArray(AxisOptions.Where(a => a.IsSelected).Select(a => a.AxisName)),
            };
            message.Settings[key] = obj;
        }
        else if (message.Action == SettingsAction.Loading)
        {
            if (message.Settings[key] is not JObject obj)
                return;

            _loading = true;
            try
            {
                if (Enum.TryParse<AudioCaptureSourceKind>(obj.Value<string>(nameof(SourceKind)), true, out var sourceKind))
                    SourceKind = sourceKind;
                _savedDeviceId = obj.Value<string>("DeviceId");
                _savedProcessName = obj.Value<string>("TargetProcessName");

                if (Enum.TryParse<AudioMotionMode>(obj.Value<string>(nameof(MotionMode)), true, out var mode))
                    MotionMode = mode;
                if (Enum.TryParse<AudioBandFocus>(obj.Value<string>(nameof(BandFocus)), true, out var band))
                    BandFocus = band;

                if (obj.TryGetValue(nameof(SelectedStrokeKey), out var strokeTok) && !string.IsNullOrWhiteSpace(strokeTok.Value<string>()))
                    SelectedStrokeKey = strokeTok.Value<string>();
                if (obj.TryGetValue(nameof(AutoCycleStroke), out var autoCycleTok))
                    AutoCycleStroke = autoCycleTok.Value<bool>();
                if (obj.TryGetValue(nameof(Sensitivity), out var sensTok))
                    Sensitivity = Math.Clamp(sensTok.Value<double>(), 0.2, 3.0);
                if (obj.TryGetValue(nameof(NoiseGate), out var gateTok))
                    NoiseGate = Math.Clamp(gateTok.Value<double>(), 0.0, 0.45);
                if (obj.TryGetValue(nameof(Smoothness), out var smoothTok))
                    Smoothness = Math.Clamp(smoothTok.Value<double>(), 0.05, 0.95);
                if (obj.TryGetValue(nameof(MinBpm), out var minBpmTok))
                    MinBpm = Math.Clamp(minBpmTok.Value<double>(), 5, 240);
                if (obj.TryGetValue(nameof(MaxBpm), out var maxBpmTok))
                    MaxBpm = Math.Clamp(maxBpmTok.Value<double>(), 10, 260);
                if (obj.TryGetValue(nameof(MinAmplitude), out var minAmpTok))
                    MinAmplitude = Math.Clamp(minAmpTok.Value<double>(), 0.05, 1.0);
                if (obj.TryGetValue(nameof(MaxAmplitude), out var maxAmpTok))
                    MaxAmplitude = Math.Clamp(maxAmpTok.Value<double>(), 0.10, 1.0);
                if (obj.TryGetValue(nameof(StrokeMultiplier), out var multTok))
                    StrokeMultiplier = Math.Clamp(multTok.Value<double>(), 0.5, 3.0);
                SyncStrokeMultiplierPresetHighlight();
                if (obj.TryGetValue(nameof(BeatCooldownMs), out var cdTok))
                    BeatCooldownMs = Math.Clamp(cdTok.Value<int>(), 80, 1500);
                if (obj.TryGetValue(nameof(EnableAgc), out var agcTok))
                    EnableAgc = agcTok.Value<bool>();
                if (obj.TryGetValue(nameof(AutoYield), out var yieldTok))
                    AutoYield = yieldTok.Value<bool>();
                if (obj.TryGetValue(nameof(AutoBestBand), out var autoBandTok))
                    AutoBestBand = autoBandTok.Value<bool>();

                ActiveBandFocus = BandFocus;
                SyncActiveBandRowHighlight();

                if (obj["EnabledAxes"] is JArray axesArr && axesArr.Count > 0)
                    RebuildAxisOptions(axesArr.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)));

                RefreshAudioSources();
            }
            catch (Exception e)
            {
                Logger.Warn(e, "加载音频律动配置失败，已保留默认值");
            }
            finally
            {
                _loading = false;
            }
        }
    }

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_engine != null)
        {
            _engine.TelemetryUpdated -= HandleTelemetryUpdated;
            _engine.Dispose();
            _engine = null;
        }
    }
}

internal sealed record AudioChoiceItem<T>(T Value, string Label);
internal sealed record AudioStrokeChoice(string Key, string Label);

internal sealed class AudioMultiplierPreset : PropertyChangedBase
{
    public double Value { get; }
    public string Label { get; }
    public bool IsSelected { get; set; }

    public AudioMultiplierPreset(double value, string label)
    {
        Value = value;
        Label = label;
    }
}

internal sealed class AudioBandRowViewModel : PropertyChangedBase
{
    public AudioBandFocus Band { get; }
    public string Name { get; }
    public string RangeText { get; }
    public Brush AccentBrush { get; }

    public double LevelPercent { get; set; }
    public double EstimatedStrokePercent { get; set; }
    public bool IsBestStroke { get; set; }
    public bool IsActiveBand { get; set; }

    public AudioBandRowViewModel(AudioBandFocus band, string name, string rangeText, Brush accentBrush)
    {
        Band = band;
        Name = name;
        RangeText = rangeText;
        AccentBrush = accentBrush;
    }
}

internal sealed class AudioAxisOption : PropertyChangedBase
{
    public string AxisName { get; }
    public string Label { get; }
    public bool IsSelected { get; set; }

    public event Action SelectionChanged;

    public AudioAxisOption(string axisName, string label, bool isSelected)
    {
        AxisName = axisName;
        Label = label;
        IsSelected = isSelected;
    }

    public void OnIsSelectedChanged() => SelectionChanged?.Invoke();
}
