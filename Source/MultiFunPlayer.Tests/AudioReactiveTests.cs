using MultiFunPlayer.AudioReactive;
using MultiFunPlayer.Common;
using Xunit;

namespace MultiFunPlayer.Tests;

public class AudioReactiveTests
{
    private const int SampleRate = 48000;

    [Fact]
    public void Analyzer_SeparatesBassMidAndTrebleSineWaves()
    {
        var opts = new AudioReactiveOptions
        {
            EnableAgc = false,
            Sensitivity = 1.0,
            NoiseGate = 0.01,
            Smoothness = 0.1,
            BandFocus = AudioBandFocus.FullBalanced,
        };

        var bassAnalyzer = new AudioSpectrumAnalyzer();
        var bassFrame = FeedSine(bassAnalyzer, freqHz: 80, amplitude: 0.4f, durationSec: 0.25, opts);
        Assert.True(bassFrame.BassLevel > bassFrame.MidLevel * 1.5, $"Expected Bass > Mid for 80Hz, got Bass={bassFrame.BassLevel:F3}, Mid={bassFrame.MidLevel:F3}");
        Assert.True(bassFrame.BassLevel > bassFrame.TrebleLevel * 2.0, $"Expected Bass > Treble for 80Hz, got Bass={bassFrame.BassLevel:F3}, Treble={bassFrame.TrebleLevel:F3}");

        var midAnalyzer = new AudioSpectrumAnalyzer();
        var midFrame = FeedSine(midAnalyzer, freqHz: 900, amplitude: 0.4f, durationSec: 0.25, opts);
        Assert.True(midFrame.MidLevel > midFrame.BassLevel * 2.0, $"Expected Mid > Bass for 900Hz, got Mid={midFrame.MidLevel:F3}, Bass={midFrame.BassLevel:F3}");
        Assert.True(midFrame.MidLevel > midFrame.TrebleLevel * 2.0, $"Expected Mid > Treble for 900Hz, got Mid={midFrame.MidLevel:F3}, Treble={midFrame.TrebleLevel:F3}");

        var trebleAnalyzer = new AudioSpectrumAnalyzer();
        var trebleFrame = FeedSine(trebleAnalyzer, freqHz: 5000, amplitude: 0.4f, durationSec: 0.25, opts);
        Assert.True(trebleFrame.TrebleLevel > trebleFrame.BassLevel * 2.0, $"Expected Treble > Bass for 5000Hz, got Treble={trebleFrame.TrebleLevel:F3}, Bass={trebleFrame.BassLevel:F3}");
        Assert.True(trebleFrame.TrebleLevel > trebleFrame.MidLevel * 1.5, $"Expected Treble > Mid for 5000Hz, got Treble={trebleFrame.TrebleLevel:F3}, Mid={trebleFrame.MidLevel:F3}");
    }

    [Fact]
    public void Analyzer_SilenceAndNoiseGateSuppressMicroNoise()
    {
        var analyzer = new AudioSpectrumAnalyzer();
        var opts = new AudioReactiveOptions
        {
            EnableAgc = true,
            Sensitivity = 1.5,
            NoiseGate = 0.08,
            BandFocus = AudioBandFocus.VoiceAsmr,
        };

        // 极微弱底噪（0.0002）不应被 AGC 放大触发动作
        var frame = FeedSine(analyzer, freqHz: 800, amplitude: 0.0002f, durationSec: 0.5, opts);
        Assert.True(frame.IsSilent);
        Assert.True(frame.Envelope < 0.02);

        // 先给一段正常人声，再推进静音衰减，确认包络平滑归零
        var active = FeedSine(analyzer, freqHz: 700, amplitude: 0.25f, durationSec: 0.3, opts);
        Assert.False(active.IsSilent);
        Assert.True(active.Envelope > 0.3);

        AudioAnalysisFrame silent = active;
        for (var i = 0; i < 120; i++)
            silent = analyzer.PushSilence(0.05, opts);

        Assert.True(silent.IsSilent);
        Assert.True(silent.Envelope < 0.01);
    }

    [Fact]
    public void Analyzer_DetectsBeatBurstAndRespectsCooldown()
    {
        var analyzer = new AudioSpectrumAnalyzer();
        var opts = new AudioReactiveOptions
        {
            EnableAgc = false,
            Sensitivity = 1.2,
            NoiseGate = 0.05,
            Smoothness = 0.2,
            BandFocus = AudioBandFocus.BassBeat,
            BeatCooldownMs = 300,
        };

        // 先喂 0.2s 静音建立基线
        var silence = new float[512];
        for (var i = 0; i < 20; i++)
            analyzer.PushSamples(silence, SampleRate, opts);

        // 突发 80Hz 鼓点，触发一次 BeatTriggered
        var burst = GenerateSine(80, 0.7f, 1024);
        var first = analyzer.PushSamples(burst, SampleRate, opts);
        Assert.True(first.BeatTriggered, "Expected initial bass burst to trigger beat");

        // 冷却期内（仅隔 ~40ms）再次突发不应重复触发
        analyzer.PushSamples(silence, SampleRate, opts);
        analyzer.PushSamples(silence, SampleRate, opts);
        var duringCooldown = analyzer.PushSamples(burst, SampleRate, opts);
        Assert.False(duringCooldown.BeatTriggered, "Beat should be suppressed during cooldown");
    }

    [Fact]
    public void BeatTrigger_MovesL0ReliablyUnderLoudContinuousMusicWithAgc()
    {
        var fakeProvider = new FakeCaptureProvider();
        var fakeHost = new FakeAudioReactiveHost();
        using var engine = new AudioReactiveEngine(fakeProvider, fakeHost);

        var opts = new AudioReactiveOptions
        {
            MotionMode = AudioMotionMode.BeatTrigger,
            BandFocus = AudioBandFocus.BassBeat,
            EnableAgc = true,
            Sensitivity = 1.15,
            NoiseGate = 0.08,
            MinAmplitude = 0.25,
            MaxAmplitude = 0.90,
            MinBpm = 35,
            MaxBpm = 140,
            BeatCooldownMs = 200,
            EnabledAxes = ["L0", "R0"],
        };

        engine.Start(opts);

        // 构造 2.5 秒带持续背景音（让 AGC 饱和）+ 120 BPM 真实包络低音鼓（25ms 起音 / 120ms 衰减）的音频
        var l0Axis = DeviceAxis.Parse("L0");
        var l0History = new List<double>();
        var chunkSamples = SampleRate / 50; // 每步 20ms = 960 采样
        var totalSteps = 125; // 2.5 秒

        for (var step = 0; step < totalSteps; step++)
        {
            var chunk = new float[chunkSamples];
            for (var i = 0; i < chunkSamples; i++)
            {
                var sampleIndex = (step * chunkSamples) + i;
                var t = (double)sampleIndex / SampleRate;
                var beatPhase = t % 0.5; // 120 BPM（每 0.5 秒一拍）

                // 持续背景和弦（让 AGC 与对数电平保持高位）
                var bg = (0.28 * Math.Sin(2 * Math.PI * 110 * t))
                       + (0.22 * Math.Sin(2 * Math.PI * 440 * t));

                // 真实鼓点：25ms 渐起 + 120ms 指数衰减的 70Hz 低音冲击
                var kickEnv = beatPhase < 0.025
                    ? beatPhase / 0.025
                    : Math.Exp(-(beatPhase - 0.025) / 0.09);
                var kick = 0.55 * kickEnv * Math.Sin(2 * Math.PI * 70 * t);

                chunk[i] = (float)Math.Clamp(bg + kick, -1.0, 1.0);
            }

            fakeProvider.CurrentSession.Emit(chunk, SampleRate);
            engine.StepOnce(0.02);

            if (fakeHost.CurrentLiveFrame != null && fakeHost.CurrentLiveFrame.TryGetValue(l0Axis, out var l0))
                l0History.Add(l0);
        }

        Assert.NotEmpty(l0History);
        var span = l0History.Max() - l0History.Min();
        Assert.True(span > 0.35, $"Expected BeatTrigger L0 to swing significantly under continuous music + AGC, got span={span:F3}");
    }

    [Theory]
    [InlineData("AyvaModulation")]
    [InlineData("EnvelopeFollow")]
    [InlineData("BeatTrigger")]
    public void MotionGenerator_AllThreeModesProduceValidBoundedMultiAxisMotion(string modeName)
    {
        var mode = Enum.Parse<AudioMotionMode>(modeName);
        var generator = new AudioMotionGenerator(seed: 42);
        var opts = new AudioReactiveOptions
        {
            MotionMode = mode,
            AutoCycleStroke = false,
            StrokeKey = "orbit-tease",
            MinBpm = 30,
            MaxBpm = 120,
            MinAmplitude = 0.2,
            MaxAmplitude = 0.85,
            EnabledAxes = ["L0", "R0", "R1"],
        };

        var l0Values = new List<double>();
        for (var i = 0; i < 100; i++)
        {
            var beat = mode == AudioMotionMode.BeatTrigger && (i % 20 == 2);
            var frame = new AudioAnalysisFrame(
                TotalLevel: 0.7,
                BassLevel: 0.6,
                MidLevel: 0.75,
                TrebleLevel: 0.4,
                FocusLevel: 0.75,
                Envelope: 0.75,
                Flux: beat ? 0.5 : 0.02,
                BeatStrength: beat ? 0.8 : 0.0,
                BeatTriggered: beat,
                IsSilent: false,
                AgcGain: 1.0);

            var values = generator.Step(frame, opts, 0.02);
            Assert.Equal(3, values.Count);
            Assert.All(values.Values, v => Assert.InRange(v, 0.0, 1.0));
            l0Values.Add(values[DeviceAxis.Parse("L0")]);
        }

        // 所有模式在有声音时都应产生明显的物理运动变化，而非静止不动
        var span = l0Values.Max() - l0Values.Min();
        Assert.True(span > 0.05, $"Mode {mode} produced too little L0 movement: span={span:F4}");
    }

    [Fact]
    public void Engine_AutoYieldsToScriptAiButtplugAndResumesSmoothly()
    {
        var fakeProvider = new FakeCaptureProvider();
        var fakeHost = new FakeAudioReactiveHost();
        using var engine = new AudioReactiveEngine(fakeProvider, fakeHost);

        var opts = new AudioReactiveOptions
        {
            MotionMode = AudioMotionMode.EnvelopeFollow,
            BandFocus = AudioBandFocus.VoiceAsmr,
            AutoYield = true,
            EnabledAxes = ["L0", "R0"],
        };

        engine.Start(opts);

        // 喂入有效人声，驱动应激活
        fakeProvider.CurrentSession.Emit(GenerateSine(800, 0.45f, 2048), SampleRate);
        var running = engine.StepOnce(0.02);
        Assert.Equal(AudioYieldReason.None, running.YieldReason);
        Assert.True(running.IsActivelyDriving);
        Assert.NotNull(fakeHost.CurrentLiveFrame);

        // 1. 模拟观看带脚本视频：应让位并释放实时覆盖
        fakeHost.IsVideoScriptPlaying = true;
        var yieldedVideo = engine.StepOnce(0.02);
        Assert.Equal(AudioYieldReason.VideoScript, yieldedVideo.YieldReason);
        Assert.False(yieldedVideo.IsActivelyDriving);
        Assert.Null(fakeHost.CurrentLiveFrame);

        // 2. 暂停视频 / 切到无脚本视频：自动恢复驱动
        fakeHost.IsVideoScriptPlaying = false;
        fakeProvider.CurrentSession.Emit(GenerateSine(800, 0.45f, 2048), SampleRate);
        var resumed = engine.StepOnce(0.02);
        Assert.Equal(AudioYieldReason.None, resumed.YieldReason);
        Assert.True(resumed.IsActivelyDriving);
        Assert.NotNull(fakeHost.CurrentLiveFrame);

        // 3. AI 控制激活：自动让位
        fakeHost.IsAiControlActive = true;
        var yieldedAi = engine.StepOnce(0.02);
        Assert.Equal(AudioYieldReason.AiControl, yieldedAi.YieldReason);
        Assert.Null(fakeHost.CurrentLiveFrame);

        // 4. AI 停止但 Buttplug 接管：依然让位给 Buttplug
        fakeHost.IsAiControlActive = false;
        fakeHost.IsButtplugActive = true;
        var yieldedBp = engine.StepOnce(0.02);
        Assert.Equal(AudioYieldReason.Buttplug, yieldedBp.YieldReason);
        Assert.Null(fakeHost.CurrentLiveFrame);

        // 5. Buttplug 释放，且更新为热修改模式：无需重启即可平滑恢复
        fakeHost.IsButtplugActive = false;
        opts.MotionMode = AudioMotionMode.AyvaModulation;
        engine.UpdateOptions(opts);
        Assert.Equal(1, fakeProvider.CreatedSessionCount); // 仅改模式不重建音频捕获会话

        var resumedAgain = engine.StepOnce(0.02);
        Assert.Equal(AudioYieldReason.None, resumedAgain.YieldReason);
        Assert.True(resumedAgain.IsActivelyDriving);
        Assert.NotNull(fakeHost.CurrentLiveFrame);

        // 6. 切换音频捕获源类型时，应热重建捕获会话
        opts.SourceKind = AudioCaptureSourceKind.OutputDevice;
        opts.DeviceId = "dev-2";
        engine.UpdateOptions(opts);
        Assert.Equal(2, fakeProvider.CreatedSessionCount);

        engine.Stop();
        Assert.Null(fakeHost.CurrentLiveFrame);
    }

    [Fact]
    public void Engine_IdentifiesBandWithLargestDeviceStrokeOverConstantHum()
    {
        var fakeProvider = new FakeCaptureProvider();
        var fakeHost = new FakeAudioReactiveHost();
        using var engine = new AudioReactiveEngine(fakeProvider, fakeHost);

        var opts = new AudioReactiveOptions
        {
            MotionMode = AudioMotionMode.EnvelopeFollow,
            BandFocus = AudioBandFocus.BassBeat,
            EnableAgc = false,
            Sensitivity = 1.2,
            NoiseGate = 0.05,
            Smoothness = 0.25,
            MaxAmplitude = 0.85,
            AutoBestBand = false,
            EnabledAxes = ["L0"],
        };

        engine.Start(opts);

        // 3.2 秒测试信号（越过初始启动斜坡）：持续恒定的 80Hz 低音嗡鸣（音量高但几乎无起伏）+ 1.2Hz 周期起伏的 900Hz 人声
        var chunkSamples = SampleRate / 50; // 20ms
        AudioReactiveTelemetry lastTelemetry = null;
        for (var step = 0; step < 160; step++)
        {
            var chunk = new float[chunkSamples];
            for (var i = 0; i < chunkSamples; i++)
            {
                var t = (double)((step * chunkSamples) + i) / SampleRate;
                var constantBassHum = 0.35 * Math.Sin(2 * Math.PI * 80 * t);
                var voiceGate = Math.Sin(2 * Math.PI * 1.2 * t) > 0 ? 1.0 : 0.0;
                var rhythmicVoice = 0.35 * voiceGate * Math.Sin(2 * Math.PI * 900 * t);
                chunk[i] = (float)Math.Clamp(constantBassHum + rhythmicVoice, -1.0, 1.0);
            }

            fakeProvider.CurrentSession.Emit(chunk, SampleRate);
            lastTelemetry = engine.StepOnce(0.02);
        }

        Assert.NotNull(lastTelemetry);
        Assert.Equal(4, lastTelemetry.BandStrokeMetrics.Count);
        var bassMetric = lastTelemetry.BandStrokeMetrics.Single(m => m.Band == AudioBandFocus.BassBeat);
        var voiceMetric = lastTelemetry.BandStrokeMetrics.Single(m => m.Band == AudioBandFocus.VoiceAsmr);

        Assert.True(voiceMetric.EstimatedDeviceStroke > bassMetric.EstimatedDeviceStroke * 2.0,
            $"预期起伏人声行程远大于恒定低音嗡鸣，实际 Voice={voiceMetric.EstimatedDeviceStroke:F3}, Bass={bassMetric.EstimatedDeviceStroke:F3}");
        Assert.Equal(AudioBandFocus.VoiceAsmr, lastTelemetry.BestStrokeBand);
        Assert.True(voiceMetric.IsBestStroke);
    }

    [Fact]
    public void Engine_AutoBestBandSwitchesToBandProducingLargestDeviceStroke()
    {
        var fakeProvider = new FakeCaptureProvider();
        var fakeHost = new FakeAudioReactiveHost();
        using var engine = new AudioReactiveEngine(fakeProvider, fakeHost);

        // 初始选高频气声，开启自动追随最大行程频段，实际输入 70Hz 节奏低音鼓
        var opts = new AudioReactiveOptions
        {
            MotionMode = AudioMotionMode.BeatTrigger,
            BandFocus = AudioBandFocus.TrebleBreath,
            AutoBestBand = true,
            EnableAgc = true,
            Sensitivity = 1.15,
            NoiseGate = 0.06,
            MinAmplitude = 0.25,
            MaxAmplitude = 0.90,
            MinBpm = 35,
            MaxBpm = 140,
            BeatCooldownMs = 200,
            EnabledAxes = ["L0"],
        };

        engine.Start(opts);

        var chunkSamples = SampleRate / 50;
        AudioReactiveTelemetry lastTelemetry = null;
        for (var step = 0; step < 150; step++) // 3.0 秒
        {
            var chunk = new float[chunkSamples];
            for (var i = 0; i < chunkSamples; i++)
            {
                var t = (double)((step * chunkSamples) + i) / SampleRate;
                var beatPhase = t % 0.5;
                var kickEnv = beatPhase < 0.025
                    ? beatPhase / 0.025
                    : Math.Exp(-(beatPhase - 0.025) / 0.09);
                chunk[i] = (float)(0.65 * kickEnv * Math.Sin(2 * Math.PI * 70 * t));
            }

            fakeProvider.CurrentSession.Emit(chunk, SampleRate);
            lastTelemetry = engine.StepOnce(0.02);
        }

        Assert.NotNull(lastTelemetry);
        Assert.Equal(AudioBandFocus.BassBeat, lastTelemetry.BestStrokeBand);
        Assert.Equal(AudioBandFocus.BassBeat, lastTelemetry.ActiveBandFocus);
        Assert.True(lastTelemetry.ActualDeviceStroke > 0.30,
            $"预期自动切到低音频段后实测设备行程 > 0.30，实际 {lastTelemetry.ActualDeviceStroke:F3}");
    }

    [Theory]
    [InlineData("AyvaModulation")]
    [InlineData("EnvelopeFollow")]
    [InlineData("BeatTrigger")]
    public void MotionGenerator_StrokeMultiplierExpandsDeviceStrokeWithinBounds(string modeName)
    {
        var mode = Enum.Parse<AudioMotionMode>(modeName);
        var l0Axis = DeviceAxis.Parse("L0");

        double MeasureSpan(double multiplier)
        {
            var gen = new AudioMotionGenerator(seed: 7);
            var opts = new AudioReactiveOptions
            {
                MotionMode = mode,
                AutoCycleStroke = false,
                StrokeKey = "long-stroke-1",
                MinBpm = 45,
                MaxBpm = 110,
                MinAmplitude = 0.15,
                MaxAmplitude = 0.50,
                StrokeMultiplier = multiplier,
                EnabledAxes = ["L0"],
            };

            var vals = new List<double>();
            for (var i = 0; i < 100; i++)
            {
                var env = mode == AudioMotionMode.EnvelopeFollow
                    ? (0.20 + 0.20 * Math.Sin(i * 0.25))
                    : 0.35;
                var beat = mode == AudioMotionMode.BeatTrigger && (i % 20 == 2);
                var frame = new AudioAnalysisFrame(
                    TotalLevel: env,
                    BassLevel: env,
                    MidLevel: env,
                    TrebleLevel: env,
                    FocusLevel: env,
                    Envelope: env,
                    Flux: beat ? 0.4 : 0.01,
                    BeatStrength: beat ? 0.4 : 0.0,
                    BeatTriggered: beat,
                    IsSilent: false,
                    AgcGain: 1.0);

                var outMap = gen.Step(frame, opts, 0.02);
                var l0 = outMap[l0Axis];
                Assert.InRange(l0, 0.0, 1.0);
                if (i >= 10)
                    vals.Add(l0);
            }

            return vals.Max() - vals.Min();
        }

        var span1x = MeasureSpan(1.0);
        var span2x = MeasureSpan(2.0);
        Assert.True(span2x > span1x * 1.45,
            $"模式 {mode} 预期 2.0x 行程倍率明显大于 1.0x，实际 1x={span1x:F3}, 2x={span2x:F3}");
    }

    [Fact]
    public void WasapiProvider_EnumeratesDevicesProcessesAndRunsDefaultLoopbackWithoutComErrors()
    {
        var provider = new WasapiAudioCaptureProvider();
        var devices = provider.EnumerateOutputDevices();
        var processes = provider.EnumerateAudioProcesses();

        Assert.NotNull(devices);
        Assert.NotNull(processes);

        if (devices.Count == 0)
            return;

        string fault = null;
        using var session = provider.CreateSession(new AudioReactiveOptions
        {
            SourceKind = AudioCaptureSourceKind.DefaultOutput,
        });
        session.CaptureFaulted += err => fault = err;
        session.Start();
        Thread.Sleep(150);

        Assert.Null(fault);

        // 同时验证 Windows Process Loopback（ActivateAudioInterfaceAsync + VT_BLOB）COM 激活与启停正常
        string procFault = null;
        using var procSession = provider.CreateSession(new AudioReactiveOptions
        {
            SourceKind = AudioCaptureSourceKind.Process,
            TargetProcessId = Environment.ProcessId,
            TargetProcessName = "dotnet",
        });
        procSession.CaptureFaulted += err => procFault = err;
        procSession.Start();
        Thread.Sleep(150);

        Assert.Null(procFault);
    }

    private static AudioAnalysisFrame FeedSine(AudioSpectrumAnalyzer analyzer, double freqHz, float amplitude, double durationSec, AudioReactiveOptions opts)
    {
        var totalSamples = (int)(SampleRate * durationSec);
        var samples = GenerateSine(freqHz, amplitude, totalSamples);
        AudioAnalysisFrame last = analyzer.LatestFrame;
        for (var offset = 0; offset < samples.Length; offset += 512)
        {
            var len = Math.Min(512, samples.Length - offset);
            last = analyzer.PushSamples(samples.AsSpan(offset, len), SampleRate, opts);
        }
        return last;
    }

    private static float[] GenerateSine(double freqHz, float amplitude, int count)
    {
        var buf = new float[count];
        for (var i = 0; i < count; i++)
            buf[i] = amplitude * (float)Math.Sin(2.0 * Math.PI * freqHz * i / SampleRate);
        return buf;
    }

    private sealed class FakeCaptureSession : IAudioCaptureSession
    {
        public string SourceDescription => "Fake Audio";
        public event Action<float[], int, int> SamplesAvailable;
        public event Action<string> CaptureFaulted;

        public void Start() { }
        public void Emit(float[] samples, int sampleRate) => SamplesAvailable?.Invoke(samples, samples.Length, sampleRate);
        public void TriggerFault(string err) => CaptureFaulted?.Invoke(err);
        public void Dispose() { }
    }

    private sealed class FakeCaptureProvider : IAudioCaptureProvider
    {
        public int CreatedSessionCount { get; private set; }
        public FakeCaptureSession CurrentSession { get; private set; }

        public IReadOnlyList<AudioDeviceDescriptor> EnumerateOutputDevices() => [];
        public IReadOnlyList<AudioProcessDescriptor> EnumerateAudioProcesses() => [];

        public IAudioCaptureSession CreateSession(AudioReactiveOptions options)
        {
            CreatedSessionCount++;
            CurrentSession = new FakeCaptureSession();
            return CurrentSession;
        }
    }

    private sealed class FakeAudioReactiveHost : IAudioReactiveHost
    {
        public bool IsVideoScriptPlaying { get; set; }
        public bool IsAiControlActive { get; set; }
        public bool IsButtplugActive { get; set; }
        public bool ExternalOverrideActive { get; set; }

        public IReadOnlyDictionary<DeviceAxis, double> CurrentLiveFrame { get; private set; }

        public bool HasExternalOverride(IReadOnlyDictionary<DeviceAxis, double> ownedReference)
            => ExternalOverrideActive;

        public IReadOnlyDictionary<DeviceAxis, double> GetCurrentAxisValues() => new Dictionary<DeviceAxis, double>
        {
            [DeviceAxis.Parse("L0")] = 0.5,
            [DeviceAxis.Parse("R0")] = 0.5,
        };

        public void ApplyLiveValues(IReadOnlyDictionary<DeviceAxis, double> values)
            => CurrentLiveFrame = values;

        public void ReleaseLiveValues(IReadOnlyDictionary<DeviceAxis, double> ownedReference)
        {
            if (ReferenceEquals(CurrentLiveFrame, ownedReference))
                CurrentLiveFrame = null;
        }
    }
}
