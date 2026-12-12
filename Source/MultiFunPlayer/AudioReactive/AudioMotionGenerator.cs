using MultiFunPlayer.AiControl;
using MultiFunPlayer.Common;

namespace MultiFunPlayer.AudioReactive;

/// <summary>
/// 音频特征 → 多轴平滑运动生成器（50Hz 步进）。
/// 支持三种模式并可随时热切换：
/// 1. <see cref="AudioMotionMode.AyvaModulation"/>：用音量/频段包络实时调制 42 种 Ayva 多轴招式的 BPM 和幅度；
/// 2. <see cref="AudioMotionMode.EnvelopeFollow"/>：包络平滑跟随（专为 ASMR / 人声优化），并自动派生轻微 R0/R1/R2 立体感；
/// 3. <see cref="AudioMotionMode.BeatTrigger"/>：检测到鼓点/声音瞬态时触发平滑正弦半行程冲程。
/// </summary>
internal sealed class AudioMotionGenerator
{
    private static readonly string[] GentleStrokes =
    [
        "orbit-tease", "vortex-tease", "left-right-tease", "forward-back-tease",
        "tease-orbit-right", "tease-orbit-left", "orbit-grind", "grind-circular",
    ];

    private static readonly string[] EnergeticStrokes =
    [
        "down-forward", "back-thrust-down-swirl", "thrust-forward-swirl",
        "lean-forward-thrust-down-swirl", "grind-vortex", "long-stroke-1", "long-stroke-2",
    ];

    private readonly AiStrokeLibrary _strokeLibrary;
    private readonly Random _random;

    // Ayva 调制状态
    private string _currentStrokeKey = "orbit-tease";
    private string _currentStrokeDisplayName = "环绕挑逗";
    private IReadOnlyDictionary<string, AiStrokeAxisParameter> _currentStrokeParams;
    private IReadOnlyDictionary<string, AiStrokeAxisParameter> _previousStrokeParams;
    private double _strokeCrossfade = 1.0;
    private double _strokeElapsedSeconds;
    private double _nextAutoCycleSeconds = 20.0;
    private double _phase;
    private double _currentBpm;
    private double _currentAmplitude;
    private double _beatBoost;

    // 包络跟随状态
    private double _secondaryPhase;

    // 鼓点触发状态
    private bool _beatTargetHigh = true;
    private double _beatFromPos = 0.5;
    private double _beatToPos = 0.5;
    private double _beatProgress = 1.0;
    private double _beatDuration = 0.35;
    private double _beatCurrentL0 = 0.5;
    private double _beatSecondaryAngle;

    // 恢复 / 切入平滑融合
    private Dictionary<DeviceAxis, double> _blendStartValues;
    private double _blendElapsed;
    private double _blendDuration;

    public string ActiveStrokeName => _currentStrokeDisplayName;
    public double CurrentBpm => _currentBpm;
    public double CurrentAmplitude => _currentAmplitude;

    public AudioMotionGenerator(AiStrokeLibrary strokeLibrary = null, int? seed = null)
    {
        _strokeLibrary = strokeLibrary ?? new AiStrokeLibrary();
        _random = seed.HasValue ? new Random(seed.Value) : new Random();
        SelectStroke("orbit-tease", crossfade: false);
    }

    /// <summary>
    /// 从硬件当前位置开始做短暂（默认 0.35s）平滑切入，避免启动或让位恢复时发生突变。
    /// </summary>
    public void BeginSmoothBlendFrom(IReadOnlyDictionary<DeviceAxis, double> currentValues, double durationSeconds = 0.35)
    {
        if (currentValues == null || currentValues.Count == 0 || durationSeconds <= 0.01)
        {
            _blendStartValues = null;
            return;
        }

        _blendStartValues = new Dictionary<DeviceAxis, double>(currentValues);
        _blendElapsed = 0;
        _blendDuration = durationSeconds;

        if (currentValues.TryGetValue(DeviceAxis.Parse("L0"), out var l0))
        {
            _beatCurrentL0 = l0;
            _beatFromPos = l0;
            _beatToPos = l0;
            _beatProgress = 1.0;
        }
    }

    public IReadOnlyDictionary<DeviceAxis, double> Step(AudioAnalysisFrame frame, AudioReactiveOptions options, double deltaSeconds)
    {
        var dt = Math.Clamp(deltaSeconds, 0.001, 0.1);
        var enabledAxes = ResolveEnabledAxes(options.EnabledAxes);
        if (enabledAxes.Count == 0)
            return new Dictionary<DeviceAxis, double>();

        var raw = options.MotionMode switch
        {
            AudioMotionMode.EnvelopeFollow => StepEnvelopeFollow(frame, options, enabledAxes, dt),
            AudioMotionMode.BeatTrigger => StepBeatTrigger(frame, options, enabledAxes, dt),
            _ => StepAyvaModulation(frame, options, enabledAxes, dt),
        };

        if (_blendStartValues != null)
        {
            _blendElapsed += dt;
            var t = Math.Clamp(_blendElapsed / _blendDuration, 0, 1);
            var smooth = t * t * (3.0 - (2.0 * t));

            foreach (var axis in enabledAxes)
            {
                if (raw.TryGetValue(axis, out var target) && _blendStartValues.TryGetValue(axis, out var start))
                    raw[axis] = Math.Clamp(start + ((target - start) * smooth), 0, 1);
            }

            if (t >= 1.0)
                _blendStartValues = null;
        }

        return raw;
    }

    private Dictionary<DeviceAxis, double> StepAyvaModulation(
        AudioAnalysisFrame frame,
        AudioReactiveOptions options,
        List<DeviceAxis> enabledAxes,
        double dt)
    {
        // 手动指定招式时立即平滑切过去
        if (!options.AutoCycleStroke && !string.IsNullOrWhiteSpace(options.StrokeKey)
            && !_currentStrokeKey.Equals(options.StrokeKey, StringComparison.OrdinalIgnoreCase))
        {
            SelectStroke(options.StrokeKey, crossfade: true);
        }

        // 自动轮换：每隔 16~26 秒在当前能量档位的招式间平滑交叉淡变
        if (options.AutoCycleStroke && !frame.IsSilent)
        {
            _strokeElapsedSeconds += dt;
            if (_strokeElapsedSeconds >= _nextAutoCycleSeconds)
            {
                _strokeElapsedSeconds = 0;
                _nextAutoCycleSeconds = 16.0 + (_random.NextDouble() * 10.0);
                var pool = frame.Envelope >= 0.55 ? EnergeticStrokes : GentleStrokes;
                var nextKey = pool[_random.Next(pool.Length)];
                if (nextKey.Equals(_currentStrokeKey, StringComparison.OrdinalIgnoreCase))
                    nextKey = pool[(_random.Next(pool.Length - 1) + 1) % pool.Length];
                SelectStroke(nextKey, crossfade: true);
            }
        }

        if (_strokeCrossfade < 1.0)
            _strokeCrossfade = Math.Min(1.0, _strokeCrossfade + (dt / 1.4));

        // 鼓点给一个短促的速度弹性加成，让律动更有呼吸感
        if (frame.BeatTriggered)
            _beatBoost = Math.Max(_beatBoost, frame.BeatStrength * 0.35);
        _beatBoost *= Math.Exp(-dt / 0.25);

        var energy = Math.Clamp(frame.Envelope + (_beatBoost * 0.5), 0, 1);

        var targetBpm = frame.IsSilent
            ? 0.0
            : Lerp(options.MinBpm, options.MaxBpm, Math.Pow(energy, 0.85));

        var strokeMult = Math.Clamp(options.StrokeMultiplier, 0.5, 3.0);
        var targetAmp = frame.IsSilent
            ? 0.0
            : Math.Clamp(Lerp(options.MinAmplitude, options.MaxAmplitude, Math.Pow(frame.Envelope, 0.8)) * strokeMult, 0.0, 1.0);

        var speedTau = targetBpm > _currentBpm ? 0.08 : (0.20 + (options.Smoothness * 0.45));
        _currentBpm += (targetBpm - _currentBpm) * (1.0 - Math.Exp(-dt / speedTau));
        if (_currentBpm < 0.3)
            _currentBpm = 0;

        var ampTau = targetAmp > _currentAmplitude ? 0.09 : (0.25 + (options.Smoothness * 0.50));
        _currentAmplitude += (targetAmp - _currentAmplitude) * (1.0 - Math.Exp(-dt / ampTau));

        // 相位推进：BPM 表示每分钟往复周期数
        _phase += (_currentBpm / 60.0) * 2.0 * Math.PI * dt;
        if (_phase > 1e6)
            _phase %= 2.0 * Math.PI;

        var result = new Dictionary<DeviceAxis, double>(enabledAxes.Count);
        foreach (var axis in enabledAxes)
        {
            var val = EvaluateStrokeAxis(_currentStrokeParams, axis, _phase);
            if (_strokeCrossfade < 1.0 && _previousStrokeParams != null)
            {
                var prevVal = EvaluateStrokeAxis(_previousStrokeParams, axis, _phase);
                var blend = _strokeCrossfade * _strokeCrossfade * (3.0 - (2.0 * _strokeCrossfade));
                val = Lerp(prevVal, val, blend);
            }

            // 以轴默认中位（通常 0.5）为中心按当前幅度缩放
            var center = axis.DefaultValue;
            var scaled = center + ((val - center) * _currentAmplitude);

            // 高频气声/中频给 R0/R1 轻微细节起伏，增强多轴层次
            if (!frame.IsSilent && axis.Name.Equals("R0", StringComparison.OrdinalIgnoreCase))
                scaled += (frame.TrebleLevel - 0.5) * 0.06 * _currentAmplitude;

            result[axis] = Math.Clamp(scaled, 0, 1);
        }

        return result;
    }

    private Dictionary<DeviceAxis, double> StepEnvelopeFollow(
        AudioAnalysisFrame frame,
        AudioReactiveOptions options,
        List<DeviceAxis> enabledAxes,
        double dt)
    {
        _currentStrokeDisplayName = "音量包络跟随";

        var strokeMult = Math.Clamp(options.StrokeMultiplier, 0.5, 3.0);
        var env = frame.IsSilent ? 0.0 : frame.Envelope;
        var scaledEnv = Math.Clamp(env * strokeMult, 0.0, 1.0);
        var ampSpan = Math.Clamp(options.MaxAmplitude * Math.Max(1.0, Math.Min(1.35, strokeMult)), 0.1, 1.0);
        if (strokeMult < 1.0)
            ampSpan = Math.Clamp(options.MaxAmplitude * strokeMult, 0.05, 1.0);
        _currentAmplitude = scaledEnv * ampSpan;

        // 持续发声时加一点非常轻柔的呼吸微摆，避免声音稳定时机械完全僵死在一个点
        var breathHz = 0.35 + (env * 1.1);
        _currentBpm = frame.IsSilent ? 0 : breathHz * 60.0;
        _secondaryPhase += 2.0 * Math.PI * breathHz * dt;
        if (_secondaryPhase > 1e6)
            _secondaryPhase %= 2.0 * Math.PI;

        var baseCenter = 0.5;
        var minPos = Math.Clamp(baseCenter - (ampSpan * 0.5), 0.02, 0.95);
        var maxPos = Math.Clamp(baseCenter + (ampSpan * 0.5), minPos + 0.05, 0.98);
        var microBreath = env > 0.04 ? Math.Sin(_secondaryPhase) * 0.055 * scaledEnv * ampSpan : 0.0;
        var l0Target = Math.Clamp(Lerp(minPos, maxPos, scaledEnv) + microBreath, 0, 1);

        var result = new Dictionary<DeviceAxis, double>(enabledAxes.Count);
        foreach (var axis in enabledAxes)
        {
            var name = axis.Name.ToUpperInvariant();
            double value;
            if (name == "L0")
            {
                value = l0Target;
            }
            else if (name == "R0")
            {
                // 扭转随中频/高频柔缓左右摆动
                var sway = Math.Sin(_secondaryPhase * 0.7) * 0.32 * scaledEnv * ampSpan;
                value = 0.5 + sway;
            }
            else if (name == "R1")
            {
                var sway = Math.Cos(_secondaryPhase * 0.55) * 0.28 * scaledEnv * ampSpan;
                value = 0.5 + sway;
            }
            else if (name == "R2")
            {
                var sway = Math.Sin((_secondaryPhase * 0.85) + 0.8) * 0.30 * scaledEnv * ampSpan;
                value = 0.5 + sway;
            }
            else if (name is "L1" or "L2")
            {
                var phaseOffset = name == "L1" ? 0.4 : 1.7;
                value = 0.5 + (Math.Sin((_secondaryPhase * 0.6) + phaseOffset) * 0.22 * scaledEnv * ampSpan);
            }
            else
            {
                // V0/A0 等标量轴直接跟随包络
                value = Math.Clamp(scaledEnv * ampSpan, 0, 1);
            }

            result[axis] = Math.Clamp(value, 0, 1);
        }

        return result;
    }

    private Dictionary<DeviceAxis, double> StepBeatTrigger(
        AudioAnalysisFrame frame,
        AudioReactiveOptions options,
        List<DeviceAxis> enabledAxes,
        double dt)
    {
        _currentStrokeDisplayName = "鼓点 / 瞬态触发";

        // 触发新半行程：交替上下，幅度随瞬态强度变化，速度受 MaxBpm 保护
        if (frame.BeatTriggered)
        {
            var strokeMult = Math.Clamp(options.StrokeMultiplier, 0.5, 3.0);
            var strength = Math.Clamp(Math.Max(frame.BeatStrength, frame.Envelope), 0.15, 1.0);
            var amp = Math.Clamp(Lerp(options.MinAmplitude, options.MaxAmplitude, strength) * strokeMult, 0.05, 1.0);
            _currentAmplitude = amp;

            var halfSpan = amp * 0.5;
            _beatFromPos = _beatCurrentL0;
            _beatToPos = _beatTargetHigh
                ? Math.Clamp(0.5 + halfSpan, 0.05, 0.98)
                : Math.Clamp(0.5 - halfSpan, 0.02, 0.95);
            _beatTargetHigh = !_beatTargetHigh;

            // 半行程持续时间受 MaxBpm 限制（每分钟 MaxBpm 个完整往复 = 每半程 30/MaxBpm 秒）
            var minHalfStrokeSec = 30.0 / Math.Max(20.0, options.MaxBpm);
            var maxHalfStrokeSec = 30.0 / Math.Max(10.0, options.MinBpm);
            _beatDuration = Math.Clamp(Lerp(maxHalfStrokeSec * 0.65, minHalfStrokeSec, strength), minHalfStrokeSec, 1.1);
            _beatProgress = 0.0;
            _currentBpm = 30.0 / _beatDuration;
        }

        if (_beatProgress < 1.0)
        {
            _beatProgress = Math.Min(1.0, _beatProgress + (dt / Math.Max(0.06, _beatDuration)));
            // 正弦 S 曲线缓动：起止加速度均为 0，物理手感丝滑
            var eased = 0.5 - (0.5 * Math.Cos(Math.PI * _beatProgress));
            _beatCurrentL0 = Lerp(_beatFromPos, _beatToPos, eased);
            _beatSecondaryAngle += (Math.PI / Math.Max(0.06, _beatDuration)) * dt;
        }
        else if (frame.IsSilent)
        {
            // 静音一段时间后温和减速回中，避免停在极限行程
            _currentBpm *= Math.Exp(-dt / 0.35);
            _currentAmplitude *= Math.Exp(-dt / 0.6);
            _beatCurrentL0 += (0.5 - _beatCurrentL0) * (1.0 - Math.Exp(-dt / 1.2));
        }

        var secAmp = Math.Clamp(_currentAmplitude * 0.32, 0, 0.38);
        var result = new Dictionary<DeviceAxis, double>(enabledAxes.Count);
        foreach (var axis in enabledAxes)
        {
            var name = axis.Name.ToUpperInvariant();
            var value = name switch
            {
                "L0" => _beatCurrentL0,
                "R0" => 0.5 + (Math.Sin(_beatSecondaryAngle * 0.5) * secAmp),
                "R1" => 0.5 + (Math.Cos(_beatSecondaryAngle * 0.5) * secAmp * 0.8),
                "R2" => 0.5 + (Math.Sin(_beatSecondaryAngle + 0.5) * secAmp * 0.85),
                "L1" => 0.5 + (Math.Cos(_beatSecondaryAngle * 0.6) * secAmp * 0.6),
                "L2" => 0.5 + (Math.Sin(_beatSecondaryAngle * 0.6) * secAmp * 0.6),
                _ => Math.Clamp(frame.Envelope * options.MaxAmplitude, 0, 1),
            };
            result[axis] = Math.Clamp(value, 0, 1);
        }

        return result;
    }

    private void SelectStroke(string key, bool crossfade)
    {
        if (!_strokeLibrary.TryResolve(key, out var canonical, out var display, out var parameters))
            return;

        if (crossfade && _currentStrokeParams != null)
        {
            _previousStrokeParams = _currentStrokeParams;
            _strokeCrossfade = 0.0;
        }
        else
        {
            _previousStrokeParams = null;
            _strokeCrossfade = 1.0;
        }

        _currentStrokeKey = canonical;
        _currentStrokeDisplayName = display;
        _currentStrokeParams = parameters;
    }

    private static double EvaluateStrokeAxis(IReadOnlyDictionary<string, AiStrokeAxisParameter> strokeParams, DeviceAxis axis, double angle)
    {
        if (strokeParams != null && strokeParams.TryGetValue(axis.Name, out var p))
            return AiStrokeLibrary.EvaluateWaveform(p, angle);

        return axis.DefaultValue;
    }

    private static List<DeviceAxis> ResolveEnabledAxes(IEnumerable<string> axisNames)
    {
        var list = new List<DeviceAxis>();
        if (axisNames != null)
        {
            foreach (var name in axisNames)
            {
                if (DeviceAxis.TryParse(name, out var axis) && !list.Contains(axis))
                    list.Add(axis);
            }
        }

        if (list.Count == 0 && DeviceAxis.TryParse("L0", out var l0))
            list.Add(l0);

        return list;
    }

    private static double Lerp(double a, double b, double t)
        => a + ((b - a) * Math.Clamp(t, 0, 1));
}
