using MultiFunPlayer.Common;

namespace MultiFunPlayer.AudioReactive;

internal enum AudioCaptureSourceKind
{
    DefaultOutput,
    OutputDevice,
    Process,
}

internal enum AudioMotionMode
{
    /// <summary>用音频能量动态调制 42 种 Ayva 多轴招式的速度与幅度。</summary>
    AyvaModulation,

    /// <summary>音量包络平滑跟随（专为 ASMR / 人声 / 喘息与环境音优化）。</summary>
    EnvelopeFollow,

    /// <summary>鼓点与声音瞬态触发平滑往复冲程。</summary>
    BeatTrigger,
}

internal enum AudioBandFocus
{
    /// <summary>人声 / ASMR 主频段（150–3500 Hz），默认。</summary>
    VoiceAsmr,

    /// <summary>全频综合（60–4000 Hz），适合无脚本视频 / 直播。</summary>
    FullBalanced,

    /// <summary>低音鼓点（20–160 Hz），适合电音 / 节奏音乐 / 打击音效。</summary>
    BassBeat,

    /// <summary>高频气声与细节（2000–8000 Hz），适合耳语 / 呼吸 / 细微声响。</summary>
    TrebleBreath,
}

internal enum AudioYieldReason
{
    None,
    VideoScript,
    AiControl,
    Buttplug,
    OtherOverride,
}

internal sealed record AudioDeviceDescriptor(string Id, string Name, bool IsDefault)
{
    public string DisplayLabel => IsDefault ? $"{Name}（默认）" : Name;
}

internal sealed record AudioProcessDescriptor(int ProcessId, string ProcessName, string DisplayTitle, bool HasActiveAudio)
{
    public string DisplayLabel
    {
        get
        {
            var tag = HasActiveAudio ? "🔊 " : string.Empty;
            var title = string.IsNullOrWhiteSpace(DisplayTitle) || DisplayTitle.Equals(ProcessName, StringComparison.OrdinalIgnoreCase)
                ? ProcessName
                : $"{ProcessName} — {DisplayTitle}";
            return $"{tag}{title} (PID {ProcessId})";
        }
    }
}

internal sealed class AudioReactiveOptions
{
    public AudioCaptureSourceKind SourceKind { get; set; } = AudioCaptureSourceKind.DefaultOutput;
    public string DeviceId { get; set; }
    public int TargetProcessId { get; set; }
    public string TargetProcessName { get; set; }

    public AudioMotionMode MotionMode { get; set; } = AudioMotionMode.AyvaModulation;
    public AudioBandFocus BandFocus { get; set; } = AudioBandFocus.VoiceAsmr;

    public string StrokeKey { get; set; } = "orbit-tease";
    public bool AutoCycleStroke { get; set; } = true;

    /// <summary>灵敏度/增益倍率（0.2 ~ 3.0）。</summary>
    public double Sensitivity { get; set; } = 1.15;

    /// <summary>噪音门限（0.0 ~ 0.45），低于此值视为静音。</summary>
    public double NoiseGate { get; set; } = 0.06;

    /// <summary>平滑度（0.05 ~ 0.95），越大越柔缓，越小响应越跟手。</summary>
    public double Smoothness { get; set; } = 0.55;

    /// <summary>Ayva 调制模式最小 BPM。</summary>
    public double MinBpm { get; set; } = 18.0;

    /// <summary>Ayva 调制模式最大 BPM（亦作为鼓点触发的最大速率保护）。</summary>
    public double MaxBpm { get; set; } = 105.0;

    /// <summary>最小行程幅度（0.05 ~ 1.0）。</summary>
    public double MinAmplitude { get; set; } = 0.18;

    /// <summary>最大行程幅度（0.10 ~ 1.0）。</summary>
    public double MaxAmplitude { get; set; } = 0.85;

    /// <summary>行程扩大倍率（0.5 ~ 3.0，默认 1.0），在不改变灵敏度与 BPM 的前提下直接放大设备运动行程。</summary>
    public double StrokeMultiplier { get; set; } = 1.0;

    /// <summary>鼓点/瞬态触发最小防抖间隔（毫秒）。</summary>
    public int BeatCooldownMs { get; set; } = 220;

    /// <summary>是否启用自适应增益（AGC），让轻声耳语与大音量视频都能保持舒适动态。</summary>
    public bool EnableAgc { get; set; } = true;

    /// <summary>有视频脚本 / AI 控制 / Buttplug / 其他插件接管时自动让位，停止后自动恢复。</summary>
    public bool AutoYield { get; set; } = true;

    /// <summary>自动切换到当前能让设备产生最大行程的频段（带防抖滞回）。</summary>
    public bool AutoBestBand { get; set; }

    /// <summary>参与律动驱动的轴名列表。</summary>
    public List<string> EnabledAxes { get; set; } = ["L0", "R0", "R1", "R2"];

    public AudioReactiveOptions Clone() => new()
    {
        SourceKind = SourceKind,
        DeviceId = DeviceId,
        TargetProcessId = TargetProcessId,
        TargetProcessName = TargetProcessName,
        MotionMode = MotionMode,
        BandFocus = BandFocus,
        StrokeKey = StrokeKey,
        AutoCycleStroke = AutoCycleStroke,
        Sensitivity = Math.Clamp(Sensitivity, 0.2, 3.0),
        NoiseGate = Math.Clamp(NoiseGate, 0.0, 0.45),
        Smoothness = Math.Clamp(Smoothness, 0.05, 0.95),
        MinBpm = Math.Clamp(MinBpm, 5.0, 240.0),
        MaxBpm = Math.Clamp(Math.Max(MaxBpm, MinBpm + 1.0), 10.0, 260.0),
        MinAmplitude = Math.Clamp(MinAmplitude, 0.05, 1.0),
        MaxAmplitude = Math.Clamp(Math.Max(MaxAmplitude, MinAmplitude), 0.10, 1.0),
        StrokeMultiplier = Math.Clamp(StrokeMultiplier, 0.5, 3.0),
        BeatCooldownMs = Math.Clamp(BeatCooldownMs, 80, 1500),
        EnableAgc = EnableAgc,
        AutoYield = AutoYield,
        AutoBestBand = AutoBestBand,
        EnabledAxes = EnabledAxes?.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? ["L0"],
    };
}

internal readonly record struct AudioBandAnalysis(
    AudioBandFocus Band,
    double Level,
    double FocusLevel,
    double Envelope,
    double Flux,
    double BeatStrength,
    bool BeatTriggered,
    bool IsSilent,
    double AgcGain);

internal readonly record struct AudioBandStrokeMetric(
    AudioBandFocus Band,
    double Level,
    double EstimatedDeviceStroke,
    bool IsBestStroke,
    bool IsActiveBand);

internal readonly record struct AudioAnalysisFrame(
    double TotalLevel,
    double BassLevel,
    double MidLevel,
    double TrebleLevel,
    double FocusLevel,
    double Envelope,
    double Flux,
    double BeatStrength,
    bool BeatTriggered,
    bool IsSilent,
    double AgcGain,
    double FullLevel = 0.0,
    IReadOnlyDictionary<AudioBandFocus, AudioBandAnalysis> BandAnalyses = null);

internal sealed class AudioReactiveTelemetry
{
    public bool IsRunning { get; init; }
    public bool IsActivelyDriving { get; init; }
    public bool IsSilent { get; init; } = true;
    public AudioYieldReason YieldReason { get; init; } = AudioYieldReason.None;
    public string SourceDescription { get; init; } = "默认系统输出";
    public string ActiveStrokeName { get; init; } = string.Empty;
    public double CurrentBpm { get; init; }
    public double CurrentAmplitude { get; init; }
    public double ActualDeviceStroke { get; init; }
    public double BassLevel { get; init; }
    public double MidLevel { get; init; }
    public double TrebleLevel { get; init; }
    public double FullLevel { get; init; }
    public double EnvelopeLevel { get; init; }
    public bool BeatPulse { get; init; }
    public AudioBandFocus ActiveBandFocus { get; init; } = AudioBandFocus.VoiceAsmr;
    public AudioBandFocus? BestStrokeBand { get; init; }
    public double BestStrokeAmount { get; init; }
    public IReadOnlyList<AudioBandStrokeMetric> BandStrokeMetrics { get; init; } = [];
    public string LastError { get; init; }
}

internal interface IAudioCaptureSession : IDisposable
{
    string SourceDescription { get; }
    event Action<float[], int, int> SamplesAvailable;
    event Action<string> CaptureFaulted;
    void Start();
}

internal interface IAudioCaptureProvider
{
    IReadOnlyList<AudioDeviceDescriptor> EnumerateOutputDevices();
    IReadOnlyList<AudioProcessDescriptor> EnumerateAudioProcesses();
    IAudioCaptureSession CreateSession(AudioReactiveOptions options);
}

internal interface IAudioReactiveHost
{
    bool IsVideoScriptPlaying { get; }
    bool IsAiControlActive { get; }
    bool IsButtplugActive { get; }
    bool HasExternalOverride(IReadOnlyDictionary<DeviceAxis, double> ownedReference);

    IReadOnlyDictionary<DeviceAxis, double> GetCurrentAxisValues();
    void ApplyLiveValues(IReadOnlyDictionary<DeviceAxis, double> values);
    void ReleaseLiveValues(IReadOnlyDictionary<DeviceAxis, double> ownedReference);
}
