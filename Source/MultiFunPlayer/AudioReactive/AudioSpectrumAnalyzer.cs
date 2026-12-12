using System.Numerics;

namespace MultiFunPlayer.AudioReactive;

/// <summary>
/// 实时音频频谱与包络分析器（零第三方依赖，1024 点 Hann 窗基-2 FFT）。
/// 针对无脚本视频 / 直播 / ASMR（人声、气声、大动态范围、长静音间隔）与节奏音乐做了专门调优：
/// - 三频段分离（低音 20-160Hz / 人声中频 150-3500Hz / 高频气声 2000-8000Hz）
/// - 带底噪地板保护的自适应增益（AGC），轻声耳语能响应、房间底噪不被放大
/// - 软拐点噪音门限 + 快起慢落包络跟踪 + 防抖瞬态/鼓点检测
/// </summary>
internal sealed class AudioSpectrumAnalyzer
{
    public const int FftSize = 1024;
    private const int HopSize = 512;

    private readonly float[] _ringBuffer = new float[FftSize];
    private readonly double[] _hannWindow = new double[FftSize];
    private readonly Complex[] _fftBuffer = new Complex[FftSize];
    private readonly double[] _prevBinMags = new double[FftSize / 2];

    private int _writeIndex;
    private int _samplesSinceLastFft;

    private double _agcPeak = 0.08;
    private double _envelope;
    private double _bassSmoothed;
    private double _midSmoothed;
    private double _trebleSmoothed;
    private double _totalSmoothed;
    private double _rawFocusFast;
    private double _rawFocusSlow = 0.01;
    private double _spectralFluxSlow = 0.01;
    private double _secondsSinceLastBeat = 10.0;
    private double _silenceDurationSeconds = 10.0;

    private AudioAnalysisFrame _latestFrame = new(0, 0, 0, 0, 0, 0, 0, 0, false, true, 1.0);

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
        _agcPeak = 0.08;
        _envelope = 0;
        _bassSmoothed = 0;
        _midSmoothed = 0;
        _trebleSmoothed = 0;
        _totalSmoothed = 0;
        _rawFocusFast = 0;
        _rawFocusSlow = 0.01;
        _spectralFluxSlow = 0.01;
        _secondsSinceLastBeat = 10.0;
        _silenceDurationSeconds = 10.0;
        _latestFrame = new(0, 0, 0, 0, 0, 0, 0, 0, false, true, 1.0);
    }

    /// <summary>
    /// 推送单声道归一化浮点音频帧（[-1, 1]）。每次满 512 采样（48kHz 下约 10.6ms）更新一次频谱与包络。
    /// </summary>
    public AudioAnalysisFrame PushSamples(ReadOnlySpan<float> monoSamples, int sampleRate, AudioReactiveOptions options)
    {
        if (monoSamples.IsEmpty || sampleRate <= 0)
            return _latestFrame;

        var beatDetectedInChunk = false;
        var maxBeatStrength = 0.0;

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
                if (frame.BeatTriggered)
                {
                    beatDetectedInChunk = true;
                    maxBeatStrength = Math.Max(maxBeatStrength, frame.BeatStrength);
                }
            }
        }

        if (beatDetectedInChunk && !_latestFrame.BeatTriggered)
        {
            _latestFrame = _latestFrame with
            {
                BeatTriggered = true,
                BeatStrength = Math.Max(_latestFrame.BeatStrength, maxBeatStrength),
            };
        }

        return _latestFrame;
    }

    /// <summary>
    /// WASAPI Loopback 在完全无声时不回调新数据包；调用此方法让各指示条与包络平滑回落到静音状态。
    /// </summary>
    public AudioAnalysisFrame PushSilence(double deltaSeconds, AudioReactiveOptions options)
    {
        var dt = Math.Clamp(deltaSeconds, 0.001, 0.25);
        _secondsSinceLastBeat += dt;
        _silenceDurationSeconds += dt;

        var releaseTau = 0.14 + (options.Smoothness * 0.48);
        var decay = Math.Exp(-dt / releaseTau);

        _bassSmoothed *= decay;
        _midSmoothed *= decay;
        _trebleSmoothed *= decay;
        _totalSmoothed *= decay;
        _envelope *= decay;
        _rawFocusFast *= decay;
        _rawFocusSlow = Math.Max(0.005, _rawFocusSlow * decay);
        _spectralFluxSlow = Math.Max(0.005, _spectralFluxSlow * decay);
        Array.Clear(_prevBinMags);

        // 静音时让 AGC 参考峰值缓慢回到中等基线，避免下次一有小声音就过载
        _agcPeak = Math.Max(0.06, _agcPeak * Math.Exp(-dt / 6.0));

        if (_envelope < 0.002)
            _envelope = 0;

        _latestFrame = new AudioAnalysisFrame(
            TotalLevel: _totalSmoothed,
            BassLevel: _bassSmoothed,
            MidLevel: _midSmoothed,
            TrebleLevel: _trebleSmoothed,
            FocusLevel: 0,
            Envelope: _envelope,
            Flux: 0,
            BeatStrength: 0,
            BeatTriggered: false,
            IsSilent: _envelope < 0.01,
            AgcGain: ComputeAgcGain(options));

        return _latestFrame;
    }

    private AudioAnalysisFrame AnalyzeWindow(int sampleRate, double hopDt, AudioReactiveOptions options)
    {
        _secondsSinceLastBeat += hopDt;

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

        // 对数感知压缩，符合人耳对响度的听感（兼顾轻声耳语和大声高潮）
        var bassPerceptual = ToPerceptual(bassEnergy);
        var midPerceptual = ToPerceptual(midEnergy);
        var treblePerceptual = ToPerceptual(trebleEnergy);
        var fullPerceptual = ToPerceptual(fullEnergy);
        var totalPerceptual = ToPerceptual(rms * 1.45);

        var rawFocus = options.BandFocus switch
        {
            AudioBandFocus.BassBeat => bassPerceptual,
            AudioBandFocus.TrebleBreath => treblePerceptual,
            AudioBandFocus.FullBalanced => fullPerceptual,
            _ => midPerceptual, // VoiceAsmr
        };

        // 自适应增益（AGC）：快上升、慢回落，底部设 0.055 地板防止把纯底噪放大成 1.0
        if (options.EnableAgc)
        {
            const double agcFloor = 0.055;
            if (rawFocus > _agcPeak)
            {
                var riseAlpha = 1.0 - Math.Exp(-hopDt / 0.12);
                _agcPeak += (rawFocus - _agcPeak) * riseAlpha;
            }
            else
            {
                var fallAlpha = 1.0 - Math.Exp(-hopDt / 4.5);
                _agcPeak += (Math.Max(agcFloor, rawFocus) - _agcPeak) * fallAlpha;
            }
            _agcPeak = Math.Clamp(_agcPeak, agcFloor, 1.0);
        }
        else
        {
            _agcPeak = 0.45;
        }

        var agcGain = ComputeAgcGain(options);

        var bassNorm = Math.Clamp(bassPerceptual * agcGain, 0, 1);
        var midNorm = Math.Clamp(midPerceptual * agcGain, 0, 1);
        var trebleNorm = Math.Clamp(treblePerceptual * agcGain, 0, 1);
        var totalNorm = Math.Clamp(totalPerceptual * agcGain, 0, 1);
        var focusScaled = Math.Clamp(rawFocus * agcGain, 0, 1);

        // 噪音门限（软拐点）：既防止底噪触发，也避免临界音量处阶跃抖动
        var gate = Math.Clamp(options.NoiseGate, 0, 0.45);
        var gatedFocus = focusScaled <= gate
            ? 0.0
            : Math.Clamp((focusScaled - gate) / Math.Max(0.05, 1.0 - gate), 0, 1);

        // 原始 RMS 极低时强制判定静音（防止超低底噪在 AGC 下漏过门限）
        if (rms < 0.0008)
            gatedFocus = 0.0;

        if (gatedFocus <= 0.005)
            _silenceDurationSeconds += hopDt;
        else
            _silenceDurationSeconds = 0;

        // 快起慢落非对称包络（ASMR/人声需要柔和的落尾，不能掉得太硬）
        var attackTau = 0.025 + (options.Smoothness * 0.085);
        var releaseTau = 0.14 + (options.Smoothness * 0.50);
        var envTau = gatedFocus >= _envelope ? attackTau : releaseTau;
        var envAlpha = 1.0 - Math.Exp(-hopDt / envTau);
        _envelope += (gatedFocus - _envelope) * envAlpha;

        // 频段条平滑显示
        var meterAlpha = 1.0 - Math.Exp(-hopDt / 0.065);
        _bassSmoothed += (bassNorm - _bassSmoothed) * meterAlpha;
        _midSmoothed += (midNorm - _midSmoothed) * meterAlpha;
        _trebleSmoothed += (trebleNorm - _trebleSmoothed) * meterAlpha;
        _totalSmoothed += (totalNorm - _totalSmoothed) * meterAlpha;

        // 瞬态 / 鼓点检测：直接基于未削顶的原始 FFT 逐频点正谱通量（Spectral Flux）+ 快/慢原始频段能量比。
        // 避免受 AGC 削顶和对数压缩影响，即使在响度饱满的音乐或带 BGM 的视频中也能稳定抓到鼓点与瞬态起音。
        var (focusMinHz, focusMaxHz) = options.BandFocus switch
        {
            AudioBandFocus.BassBeat => (20.0, 160.0),
            AudioBandFocus.TrebleBreath => (2000.0, 8000.0),
            AudioBandFocus.FullBalanced => (60.0, 4000.0),
            _ => (150.0, 3500.0), // VoiceAsmr
        };
        var rawFocusLinear = options.BandFocus switch
        {
            AudioBandFocus.BassBeat => bassEnergy,
            AudioBandFocus.TrebleBreath => trebleEnergy,
            AudioBandFocus.FullBalanced => fullEnergy,
            _ => midEnergy,
        };

        var spectralFlux = ComputeBandSpectralFlux(focusMinHz, focusMaxHz, binHz, half);

        // 快包络（22ms，能接住 2~3 帧长的低音鼓起音）vs 慢基线（360ms）
        var fastAlpha = 1.0 - Math.Exp(-hopDt / 0.022);
        var slowAlpha = 1.0 - Math.Exp(-hopDt / 0.36);
        _rawFocusFast += (rawFocusLinear - _rawFocusFast) * fastAlpha;
        _rawFocusSlow += (Math.Max(0.004, rawFocusLinear) - _rawFocusSlow) * slowAlpha;

        var fluxSlowAlpha = 1.0 - Math.Exp(-hopDt / 0.40);
        var prevFluxSlow = _spectralFluxSlow;
        _spectralFluxSlow += (Math.Max(0.004, spectralFlux) - _spectralFluxSlow) * fluxSlowAlpha;

        // 灵敏度适当降低触发门槛，让轻柔的 ASMR/人声也能轻松调出踩点感
        var sensFactor = Math.Clamp(1.0 / Math.Sqrt(Math.Max(0.3, options.Sensitivity)), 0.65, 1.45);
        var energyRatio = _rawFocusFast / Math.Max(0.004, _rawFocusSlow);
        var energyJump = _rawFocusFast - _rawFocusSlow;
        var energyOnset = energyRatio > (1.22 * sensFactor) && energyJump > (0.006 * sensFactor);
        var fluxOnset = spectralFlux > Math.Max(0.010 * sensFactor, prevFluxSlow * (1.55 * sensFactor));

        var cooldownSeconds = Math.Max(0.08, options.BeatCooldownMs / 1000.0);
        var beatTriggered = rms >= 0.0012
            && gatedFocus > 0.04
            && (energyOnset || fluxOnset)
            && _secondsSinceLastBeat >= cooldownSeconds;

        var beatStrength = 0.0;
        if (beatTriggered)
        {
            _secondsSinceLastBeat = 0;
            var ratioScore = Math.Clamp((energyRatio - 1.0) * 0.75, 0.0, 1.0);
            var fluxScore = Math.Clamp(spectralFlux / Math.Max(0.015, prevFluxSlow * 2.8), 0.0, 1.0);
            beatStrength = Math.Clamp(Math.Max(gatedFocus, Math.Max(ratioScore, fluxScore)), 0.25, 1.0);
        }

        var isSilent = _silenceDurationSeconds > 0.35 && _envelope < 0.015;

        _latestFrame = new AudioAnalysisFrame(
            TotalLevel: _totalSmoothed,
            BassLevel: _bassSmoothed,
            MidLevel: _midSmoothed,
            TrebleLevel: _trebleSmoothed,
            FocusLevel: gatedFocus,
            Envelope: Math.Clamp(_envelope, 0, 1),
            Flux: spectralFlux,
            BeatStrength: beatStrength,
            BeatTriggered: beatTriggered,
            IsSilent: isSilent,
            AgcGain: agcGain);

        return _latestFrame;
    }

    private double ComputeBandSpectralFlux(double minHz, double maxHz, double binHz, int half)
    {
        var startBin = Math.Clamp((int)Math.Floor(minHz / binHz), 1, half - 1);
        var endBin = Math.Clamp((int)Math.Ceiling(maxHz / binHz), startBin, half - 1);

        var fluxSum = 0.0;
        for (var bin = 1; bin < half; bin++)
        {
            var mag = _fftBuffer[bin].Magnitude / (FftSize * 0.25);
            if (bin >= startBin && bin <= endBin)
            {
                var diff = mag - _prevBinMags[bin];
                if (diff > 0)
                    fluxSum += diff;
            }
            _prevBinMags[bin] = mag;
        }

        // 按频段 bin 数量的平方根归一，避免宽频段（人声）比窄频段（低音）天然大很多倍
        var binCount = Math.Max(1, endBin - startBin + 1);
        return fluxSum / Math.Sqrt(binCount);
    }

    private double ComputeAgcGain(AudioReactiveOptions options)
    {
        var baseGain = options.EnableAgc ? (0.72 / Math.Max(0.055, _agcPeak)) : 1.35;
        return Math.Clamp(baseGain * options.Sensitivity, 0.25, 10.0);
    }

    private double ComputeBandRms(double minHz, double maxHz, double binHz, int half)
    {
        var startBin = Math.Clamp((int)Math.Floor(minHz / binHz), 1, half - 1);
        var endBin = Math.Clamp((int)Math.Ceiling(maxHz / binHz), startBin, half - 1);

        var sumSq = 0.0;
        for (var bin = startBin; bin <= endBin; bin++)
        {
            // 按单边幅值谱归一（除以 FftSize/4 补偿 Hann 窗 0.5 增益）
            var mag = _fftBuffer[bin].Magnitude / (FftSize * 0.25);
            sumSq += mag * mag;
        }

        // Parseval 频段能量（开根号得该频段等效振幅）
        return Math.Sqrt(sumSq);
    }

    private static double ToPerceptual(double amplitude)
    {
        if (amplitude <= 1e-6)
            return 0;

        // log1p 压缩：小音量灵敏、大音量不轻易顶死
        return Math.Clamp(Math.Log(1.0 + (amplitude * 14.0)) / Math.Log(15.0), 0, 1);
    }

    private static void ComputeFftInPlace(Complex[] buffer)
    {
        var n = buffer.Length;

        // 位反转重排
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

        // Cooley-Tukey 蝶形运算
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
