using System.Numerics;

namespace MultiFunPlayer.AudioReactive;

/// <summary>
/// 实时音频频谱与包络分析器（零第三方依赖，1024 点 Hann 窗基-2 FFT）。
/// 针对无脚本视频 / 直播 / ASMR（人声、气声、大动态范围、长静音间隔）与节奏音乐做了专门调优：
/// - 四频段独立并行分析（低音 20-160Hz / 人声中频 150-3500Hz / 高频气声 2000-8000Hz / 全频 60-4000Hz）
/// - 带底噪地板保护的自适应增益（AGC），轻声耳语能响应、房间底噪不被放大
/// - 软拐点噪音门限 + 快起慢落包络跟踪 + 防抖瞬态/鼓点检测
/// </summary>
internal sealed class AudioSpectrumAnalyzer
{
    public const int FftSize = 1024;
    private const int HopSize = 512;

    public static readonly IReadOnlyList<AudioBandFocus> AllBands =
    [
        AudioBandFocus.BassBeat,
        AudioBandFocus.VoiceAsmr,
        AudioBandFocus.TrebleBreath,
        AudioBandFocus.FullBalanced,
    ];

    private sealed class BandChannelState
    {
        public readonly AudioBandFocus Band;
        public readonly double MinHz;
        public readonly double MaxHz;

        public double AgcPeak = 0.08;
        public double Envelope;
        public double RawFast;
        public double RawSlow = 0.01;
        public double FluxSlow = 0.01;
        public double SecondsSinceLastBeat = 10.0;
        public double SilenceDurationSeconds = 10.0;

        public BandChannelState(AudioBandFocus band, double minHz, double maxHz)
        {
            Band = band;
            MinHz = minHz;
            MaxHz = maxHz;
        }

        public void Reset()
        {
            AgcPeak = 0.08;
            Envelope = 0;
            RawFast = 0;
            RawSlow = 0.01;
            FluxSlow = 0.01;
            SecondsSinceLastBeat = 10.0;
            SilenceDurationSeconds = 10.0;
        }
    }

    private readonly float[] _ringBuffer = new float[FftSize];
    private readonly double[] _hannWindow = new double[FftSize];
    private readonly Complex[] _fftBuffer = new Complex[FftSize];
    private readonly double[] _prevBinMags = new double[FftSize / 2];

    private readonly BandChannelState[] _bandStates =
    [
        new(AudioBandFocus.BassBeat, 20.0, 160.0),
        new(AudioBandFocus.VoiceAsmr, 150.0, 3500.0),
        new(AudioBandFocus.TrebleBreath, 2000.0, 8000.0),
        new(AudioBandFocus.FullBalanced, 60.0, 4000.0),
    ];

    private int _writeIndex;
    private int _samplesSinceLastFft;

    private double _bassSmoothed;
    private double _midSmoothed;
    private double _trebleSmoothed;
    private double _fullSmoothed;
    private double _totalSmoothed;

    private AudioAnalysisFrame _latestFrame = CreateSilentFrame();

    public AudioAnalysisFrame LatestFrame => _latestFrame;

    public AudioSpectrumAnalyzer()
    {
        for (var i = 0; i < FftSize; i++)
            _hannWindow[i] = 0.5 * (1.0 - Math.Cos((2.0 * Math.PI * i) / (FftSize - 1)));
    }

    public void Reset()
    {
        Array.Clear(_ringBuffer);
        Array.Clear(_prevBinMags);
        _writeIndex = 0;
        _samplesSinceLastFft = 0;
        _bassSmoothed = 0;
        _midSmoothed = 0;
        _trebleSmoothed = 0;
        _fullSmoothed = 0;
        _totalSmoothed = 0;
        foreach (var st in _bandStates)
            st.Reset();
        _latestFrame = CreateSilentFrame();
    }

    /// <summary>
    /// 推送单声道归一化浮点音频帧（[-1, 1]）。每次满 512 采样（48kHz 下约 10.6ms）更新一次频谱与包络。
    /// </summary>
    public AudioAnalysisFrame PushSamples(ReadOnlySpan<float> monoSamples, int sampleRate, AudioReactiveOptions options)
    {
        if (monoSamples.IsEmpty || sampleRate <= 0)
            return _latestFrame;

        var beatInChunk = new Dictionary<AudioBandFocus, double>(4);

        for (var i = 0; i < monoSamples.Length; i++)
        {
            var s = monoSamples[i];
            if (!float.IsFinite(s))
                s = 0f;

            _ringBuffer[_writeIndex] = Math.Clamp(s, -1f, 1f);
            _writeIndex = (_writeIndex + 1) % FftSize;
            _samplesSinceLastFft++;

            if (_samplesSinceLastFft >= HopSize)
            {
                _samplesSinceLastFft = 0;
                var hopDt = (double)HopSize / sampleRate;
                var frame = AnalyzeWindow(sampleRate, hopDt, options);
                if (frame.BandAnalyses != null)
                {
                    foreach (var (band, ba) in frame.BandAnalyses)
                    {
                        if (ba.BeatTriggered)
                        {
                            beatInChunk[band] = beatInChunk.TryGetValue(band, out var prev)
                                ? Math.Max(prev, ba.BeatStrength)
                                : ba.BeatStrength;
                        }
                    }
                }
            }
        }

        if (beatInChunk.Count > 0 && _latestFrame.BandAnalyses != null)
        {
            var merged = new Dictionary<AudioBandFocus, AudioBandAnalysis>(_latestFrame.BandAnalyses);
            var changed = false;
            foreach (var (band, strength) in beatInChunk)
            {
                if (merged.TryGetValue(band, out var ba) && !ba.BeatTriggered)
                {
                    merged[band] = ba with
                    {
                        BeatTriggered = true,
                        BeatStrength = Math.Max(ba.BeatStrength, strength),
                    };
                    changed = true;
                }
            }

            if (changed)
            {
                var activeBand = merged.TryGetValue(options.BandFocus, out var ab) ? ab : default;
                _latestFrame = _latestFrame with
                {
                    BeatTriggered = activeBand.BeatTriggered,
                    BeatStrength = activeBand.BeatStrength,
                    BandAnalyses = merged,
                };
            }
        }

        return _latestFrame;
    }

    /// <summary>
    /// WASAPI Loopback 在完全无声时不回调新数据包；调用此方法让各指示条与包络平滑回落到静音状态。
    /// </summary>
    public AudioAnalysisFrame PushSilence(double deltaSeconds, AudioReactiveOptions options)
    {
        var dt = Math.Clamp(deltaSeconds, 0.001, 0.25);
        var releaseTau = 0.14 + (options.Smoothness * 0.48);
        var decay = Math.Exp(-dt / releaseTau);

        _bassSmoothed *= decay;
        _midSmoothed *= decay;
        _trebleSmoothed *= decay;
        _fullSmoothed *= decay;
        _totalSmoothed *= decay;
        Array.Clear(_prevBinMags);

        var bandMap = new Dictionary<AudioBandFocus, AudioBandAnalysis>(_bandStates.Length);
        foreach (var st in _bandStates)
        {
            st.SecondsSinceLastBeat += dt;
            st.SilenceDurationSeconds += dt;
            st.Envelope *= decay;
            st.RawFast *= decay;
            st.RawSlow = Math.Max(0.005, st.RawSlow * decay);
            st.FluxSlow = Math.Max(0.005, st.FluxSlow * decay);
            st.AgcPeak = Math.Max(0.06, st.AgcPeak * Math.Exp(-dt / 6.0));
            if (st.Envelope < 0.002)
                st.Envelope = 0;

            var bandLevel = GetSmoothedMeterForBand(st.Band);
            bandMap[st.Band] = new AudioBandAnalysis(
                Band: st.Band,
                Level: bandLevel,
                FocusLevel: 0,
                Envelope: st.Envelope,
                Flux: 0,
                BeatStrength: 0,
                BeatTriggered: false,
                IsSilent: st.Envelope < 0.01,
                AgcGain: ComputeAgcGain(st.AgcPeak, options));
        }

        var active = bandMap[options.BandFocus];
        _latestFrame = new AudioAnalysisFrame(
            TotalLevel: _totalSmoothed,
            BassLevel: _bassSmoothed,
            MidLevel: _midSmoothed,
            TrebleLevel: _trebleSmoothed,
            FocusLevel: 0,
            Envelope: active.Envelope,
            Flux: 0,
            BeatStrength: 0,
            BeatTriggered: false,
            IsSilent: active.IsSilent,
            AgcGain: active.AgcGain,
            FullLevel: _fullSmoothed,
            BandAnalyses: bandMap);

        return _latestFrame;
    }

    private AudioAnalysisFrame AnalyzeWindow(int sampleRate, double hopDt, AudioReactiveOptions options)
    {
        // 从环形缓冲区按时间顺序取出 1024 点并加 Hann 窗
        var sumSq = 0.0;
        for (var i = 0; i < FftSize; i++)
        {
            var sample = _ringBuffer[(_writeIndex + i) % FftSize];
            sumSq += sample * sample;
            _fftBuffer[i] = new Complex(sample * _hannWindow[i], 0);
        }

        var rms = Math.Sqrt(sumSq / FftSize);

        ComputeFftInPlace(_fftBuffer);

        var half = FftSize / 2;
        var binHz = (double)sampleRate / FftSize;

        var bassEnergy = ComputeBandRms(20.0, 160.0, binHz, half);
        var midEnergy = ComputeBandRms(150.0, 3500.0, binHz, half);
        var trebleEnergy = ComputeBandRms(2000.0, 8000.0, binHz, half);
        var fullEnergy = ComputeBandRms(60.0, 4000.0, binHz, half);

        var bassPerceptual = ToPerceptual(bassEnergy);
        var midPerceptual = ToPerceptual(midEnergy);
        var treblePerceptual = ToPerceptual(trebleEnergy);
        var fullPerceptual = ToPerceptual(fullEnergy);
        var totalPerceptual = ToPerceptual(rms * 1.45);

        // 单遍扫描 FFT 计算全部 4 个频段的正谱通量（Spectral Flux）
        ComputeAllBandSpectralFlux(binHz, half, out var bassFlux, out var midFlux, out var trebleFlux, out var fullFlux);

        var gate = Math.Clamp(options.NoiseGate, 0, 0.45);
        var attackTau = 0.025 + (options.Smoothness * 0.085);
        var releaseTau = 0.14 + (options.Smoothness * 0.50);
        var sensFactor = Math.Clamp(1.0 / Math.Sqrt(Math.Max(0.3, options.Sensitivity)), 0.65, 1.45);
        var cooldownSeconds = Math.Max(0.08, options.BeatCooldownMs / 1000.0);

        var bandMap = new Dictionary<AudioBandFocus, AudioBandAnalysis>(_bandStates.Length);

        foreach (var st in _bandStates)
        {
            var (rawLinear, rawPerceptual, spectralFlux) = st.Band switch
            {
                AudioBandFocus.BassBeat => (bassEnergy, bassPerceptual, bassFlux),
                AudioBandFocus.TrebleBreath => (trebleEnergy, treblePerceptual, trebleFlux),
                AudioBandFocus.FullBalanced => (fullEnergy, fullPerceptual, fullFlux),
                _ => (midEnergy, midPerceptual, midFlux),
            };

            st.SecondsSinceLastBeat += hopDt;

            if (options.EnableAgc)
            {
                const double agcFloor = 0.055;
                if (rawPerceptual > st.AgcPeak)
                {
                    var riseAlpha = 1.0 - Math.Exp(-hopDt / 0.12);
                    st.AgcPeak += (rawPerceptual - st.AgcPeak) * riseAlpha;
                }
                else
                {
                    var fallAlpha = 1.0 - Math.Exp(-hopDt / 4.5);
                    st.AgcPeak += (Math.Max(agcFloor, rawPerceptual) - st.AgcPeak) * fallAlpha;
                }
                st.AgcPeak = Math.Clamp(st.AgcPeak, agcFloor, 1.0);
            }
            else
            {
                st.AgcPeak = 0.45;
            }

            var bandAgcGain = ComputeAgcGain(st.AgcPeak, options);
            var focusScaled = Math.Clamp(rawPerceptual * bandAgcGain, 0, 1);

            var gatedFocus = focusScaled <= gate
                ? 0.0
                : Math.Clamp((focusScaled - gate) / Math.Max(0.05, 1.0 - gate), 0, 1);

            // 整体 RMS 或该频段线性幅值极低时强制判静音（避免纯底噪或频谱旁瓣泄漏被 AGC 放大）
            if (rms < 0.0008 || rawLinear < 0.0012)
                gatedFocus = 0.0;

            if (gatedFocus <= 0.005)
                st.SilenceDurationSeconds += hopDt;
            else
                st.SilenceDurationSeconds = 0;

            var envTau = gatedFocus >= st.Envelope ? attackTau : releaseTau;
            var envAlpha = 1.0 - Math.Exp(-hopDt / envTau);
            st.Envelope += (gatedFocus - st.Envelope) * envAlpha;

            var fastAlpha = 1.0 - Math.Exp(-hopDt / 0.022);
            var slowAlpha = 1.0 - Math.Exp(-hopDt / 0.36);
            st.RawFast += (rawLinear - st.RawFast) * fastAlpha;
            st.RawSlow += (Math.Max(0.004, rawLinear) - st.RawSlow) * slowAlpha;

            var fluxSlowAlpha = 1.0 - Math.Exp(-hopDt / 0.40);
            var prevFluxSlow = st.FluxSlow;
            st.FluxSlow += (Math.Max(0.004, spectralFlux) - st.FluxSlow) * fluxSlowAlpha;

            var energyRatio = st.RawFast / Math.Max(0.004, st.RawSlow);
            var energyJump = st.RawFast - st.RawSlow;
            var energyOnset = energyRatio > (1.22 * sensFactor) && energyJump > (0.006 * sensFactor);
            var fluxOnset = spectralFlux > Math.Max(0.010 * sensFactor, prevFluxSlow * (1.55 * sensFactor));

            var beatTriggered = rms >= 0.0012
                && rawLinear >= 0.0020
                && gatedFocus > 0.04
                && (energyOnset || fluxOnset)
                && st.SecondsSinceLastBeat >= cooldownSeconds;

            var beatStrength = 0.0;
            if (beatTriggered)
            {
                st.SecondsSinceLastBeat = 0;
                var ratioScore = Math.Clamp((energyRatio - 1.0) * 0.75, 0.0, 1.0);
                var fluxScore = Math.Clamp(spectralFlux / Math.Max(0.015, prevFluxSlow * 2.8), 0.0, 1.0);
                beatStrength = Math.Clamp(Math.Max(gatedFocus, Math.Max(ratioScore, fluxScore)), 0.25, 1.0);
            }

            var isSilent = st.SilenceDurationSeconds > 0.35 && st.Envelope < 0.015;

            bandMap[st.Band] = new AudioBandAnalysis(
                Band: st.Band,
                Level: focusScaled,
                FocusLevel: gatedFocus,
                Envelope: Math.Clamp(st.Envelope, 0, 1),
                Flux: spectralFlux,
                BeatStrength: beatStrength,
                BeatTriggered: beatTriggered,
                IsSilent: isSilent,
                AgcGain: bandAgcGain);
        }

        // 界面 4 个电平条按当前聚焦频段增益统一归一化，保留各频段间的真实相对能量大小
        var activeAnalysis = bandMap[options.BandFocus];
        var displayGain = activeAnalysis.AgcGain;
        var bassNorm = Math.Clamp(bassPerceptual * displayGain, 0, 1);
        var midNorm = Math.Clamp(midPerceptual * displayGain, 0, 1);
        var trebleNorm = Math.Clamp(treblePerceptual * displayGain, 0, 1);
        var fullNorm = Math.Clamp(fullPerceptual * displayGain, 0, 1);
        var totalNorm = Math.Clamp(totalPerceptual * displayGain, 0, 1);

        var meterAlpha = 1.0 - Math.Exp(-hopDt / 0.065);
        _bassSmoothed += (bassNorm - _bassSmoothed) * meterAlpha;
        _midSmoothed += (midNorm - _midSmoothed) * meterAlpha;
        _trebleSmoothed += (trebleNorm - _trebleSmoothed) * meterAlpha;
        _fullSmoothed += (fullNorm - _fullSmoothed) * meterAlpha;
        _totalSmoothed += (totalNorm - _totalSmoothed) * meterAlpha;

        _latestFrame = new AudioAnalysisFrame(
            TotalLevel: _totalSmoothed,
            BassLevel: _bassSmoothed,
            MidLevel: _midSmoothed,
            TrebleLevel: _trebleSmoothed,
            FocusLevel: activeAnalysis.FocusLevel,
            Envelope: activeAnalysis.Envelope,
            Flux: activeAnalysis.Flux,
            BeatStrength: activeAnalysis.BeatStrength,
            BeatTriggered: activeAnalysis.BeatTriggered,
            IsSilent: activeAnalysis.IsSilent,
            AgcGain: activeAnalysis.AgcGain,
            FullLevel: _fullSmoothed,
            BandAnalyses: bandMap);

        return _latestFrame;
    }

    private double GetSmoothedMeterForBand(AudioBandFocus band) => band switch
    {
        AudioBandFocus.BassBeat => _bassSmoothed,
        AudioBandFocus.TrebleBreath => _trebleSmoothed,
        AudioBandFocus.FullBalanced => _fullSmoothed,
        _ => _midSmoothed,
    };

    private void ComputeAllBandSpectralFlux(
        double binHz,
        int half,
        out double bassFlux,
        out double midFlux,
        out double trebleFlux,
        out double fullFlux)
    {
        var bassStart = Math.Clamp((int)Math.Floor(20.0 / binHz), 1, half - 1);
        var bassEnd = Math.Clamp((int)Math.Ceiling(160.0 / binHz), bassStart, half - 1);
        var midStart = Math.Clamp((int)Math.Floor(150.0 / binHz), 1, half - 1);
        var midEnd = Math.Clamp((int)Math.Ceiling(3500.0 / binHz), midStart, half - 1);
        var trebleStart = Math.Clamp((int)Math.Floor(2000.0 / binHz), 1, half - 1);
        var trebleEnd = Math.Clamp((int)Math.Ceiling(8000.0 / binHz), trebleStart, half - 1);
        var fullStart = Math.Clamp((int)Math.Floor(60.0 / binHz), 1, half - 1);
        var fullEnd = Math.Clamp((int)Math.Ceiling(4000.0 / binHz), fullStart, half - 1);

        double bSum = 0, mSum = 0, tSum = 0, fSum = 0;
        for (var bin = 1; bin < half; bin++)
        {
            var mag = _fftBuffer[bin].Magnitude / (FftSize * 0.25);
            var diff = mag - _prevBinMags[bin];
            if (diff > 0)
            {
                if (bin >= bassStart && bin <= bassEnd) bSum += diff;
                if (bin >= midStart && bin <= midEnd) mSum += diff;
                if (bin >= trebleStart && bin <= trebleEnd) tSum += diff;
                if (bin >= fullStart && bin <= fullEnd) fSum += diff;
            }
            _prevBinMags[bin] = mag;
        }

        bassFlux = bSum / Math.Sqrt(Math.Max(1, bassEnd - bassStart + 1));
        midFlux = mSum / Math.Sqrt(Math.Max(1, midEnd - midStart + 1));
        trebleFlux = tSum / Math.Sqrt(Math.Max(1, trebleEnd - trebleStart + 1));
        fullFlux = fSum / Math.Sqrt(Math.Max(1, fullEnd - fullStart + 1));
    }

    private static double ComputeAgcGain(double agcPeak, AudioReactiveOptions options)
    {
        var baseGain = options.EnableAgc ? (0.72 / Math.Max(0.055, agcPeak)) : 1.35;
        return Math.Clamp(baseGain * options.Sensitivity, 0.25, 10.0);
    }

    private double ComputeBandRms(double minHz, double maxHz, double binHz, int half)
    {
        var startBin = Math.Clamp((int)Math.Floor(minHz / binHz), 1, half - 1);
        var endBin = Math.Clamp((int)Math.Ceiling(maxHz / binHz), startBin, half - 1);

        var sumSq = 0.0;
        for (var bin = startBin; bin <= endBin; bin++)
        {
            var mag = _fftBuffer[bin].Magnitude / (FftSize * 0.25);
            sumSq += mag * mag;
        }

        return Math.Sqrt(sumSq);
    }

    private static double ToPerceptual(double amplitude)
    {
        if (amplitude <= 1e-6)
            return 0;

        return Math.Clamp(Math.Log(1.0 + (amplitude * 14.0)) / Math.Log(15.0), 0, 1);
    }

    private static AudioAnalysisFrame CreateSilentFrame() => new(0, 0, 0, 0, 0, 0, 0, 0, false, true, 1.0, 0.0, null);

    private static void ComputeFftInPlace(Complex[] buffer)
    {
        var n = buffer.Length;

        var j = 0;
        for (var i = 0; i < n; i++)
        {
            if (i < j)
                (buffer[i], buffer[j]) = (buffer[j], buffer[i]);

            var bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j |= bit;
        }

        for (var len = 2; len <= n; len <<= 1)
        {
            var angle = -2.0 * Math.PI / len;
            var wLen = new Complex(Math.Cos(angle), Math.Sin(angle));

            for (var i = 0; i < n; i += len)
            {
                var w = Complex.One;
                var halfLen = len >> 1;
                for (var k = 0; k < halfLen; k++)
                {
                    var u = buffer[i + k];
                    var v = buffer[i + k + halfLen] * w;
                    buffer[i + k] = u + v;
                    buffer[i + k + halfLen] = u - v;
                    w *= wLen;
                }
            }
        }
    }
}
