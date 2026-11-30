using NLog;
using System.Diagnostics;

namespace MultiFunPlayer.AiControl;

/// <summary>
/// 50Hz 进程内 AI 高层动作与节奏编排引擎。
/// <br/>
/// 把外部 AI 的高层语义命令（Ayva 行程、自定义多轴连续波形、多阶段渐变编排、平滑微调、定点姿态、预设/Ayva 切换）
/// 实时计算为 0..1 的多轴目标值并送入 MultiFunPlayer 现有轴管线（轴限位 / 限速 / 软启动 / 自动归位全自动生效）。
/// </summary>
internal sealed class AiMotionOrchestrator : IDisposable
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private readonly IAiControlHost _host;
    private readonly AiStrokeLibrary _strokeLibrary;
    private readonly object _lock = new();

    private CancellationTokenSource _cts;
    private Thread _workerThread;
    private bool _autoPauseVideo = true;

    // 当前运行态
    private bool _active;
    private bool _paused;
    private string _mode = "idle"; // idle | stroke | wave | routine | pose | preset | ayva_random
    private string _routineName;
    private bool _loop;
    private List<CompiledStage> _stages = [];
    private int _stageIndex;
    private double _stageElapsed;
    private bool _drivingLiveValues;
    private bool _presetTriggeredForStage;

    // 实时相位与平滑参数
    private double _angle;
    private double _twistAngle;
    private double _currentBpm = AiControlDefaults.DefaultBpm;
    private double _targetBpm = AiControlDefaults.DefaultBpm;
    private double _currentIntensity = AiControlDefaults.DefaultIntensity;
    private double _targetIntensity = AiControlDefaults.DefaultIntensity;
    private double _currentDepth;
    private double _targetDepth;
    private double? _currentVibrate;
    private double? _targetVibrate;
    private AiTwistOptions _twist;

    // 手动微调覆盖（运行中调 adjust_motion 时覆盖阶段内的基础值）
    private bool _bpmAdjustedManually;
    private bool _intensityAdjustedManually;

    // 过渡插值
    private Dictionary<string, double> _transitionFrom;
    private double _transitionElapsed;
    private double _transitionDuration;

    // 界面实时刷新节流（运行期间每 250ms 推送一次 BPM / 强度 / 倒计时更新）
    private double _uiNotifyAccumulator;

    // 最近一帧输出值（用于下次切换时无跳变衔接）
    private Dictionary<string, double> _lastValues = new(StringComparer.OrdinalIgnoreCase);

    public event Action<AiOrchestratorStateSnapshot> StateChanged;

    /// <summary>运行期间的高频 UI 刷新事件（不广播到 WebSocket，仅刷新本地界面数值/进度条）。</summary>
    public event Action<AiOrchestratorStateSnapshot> TelemetryTicked;

    public AiStrokeLibrary StrokeLibrary => _strokeLibrary;

    public AiMotionOrchestrator(IAiControlHost host, AiStrokeLibrary strokeLibrary = null, bool startBackgroundLoop = true)
    {
        _host = host;
        _strokeLibrary = strokeLibrary ?? new AiStrokeLibrary();
        _host.UserPlaybackStarted += OnUserPlaybackStarted;

        if (startBackgroundLoop)
        {
            _cts = new CancellationTokenSource();
            _workerThread = new Thread(() => WorkerLoop(_cts.Token))
            {
                IsBackground = true,
                Name = "AiMotionOrchestrator"
            };
            _workerThread.Start();
        }
    }

    public void Configure(AiControlServerOptions options)
    {
        lock (_lock)
            _autoPauseVideo = options?.AutoPauseVideoOnTakeover ?? true;
    }

    public AiStatusSnapshot GetFullStatus()
    {
        var snapshot = _host.BuildHostStatusSnapshot();
        snapshot.Ai = GetStateSnapshot();
        return snapshot;
    }

    public AiMotionCatalog GetMotionCatalog() => new()
    {
        Strokes = [.. _strokeLibrary.Descriptors],
        Presets = [.. _host.GetPresets()],
        SupportedAxes = [.. _host.GetEnabledAxes()],
    };

    public AiOrchestratorStateSnapshot GetStateSnapshot()
    {
        lock (_lock)
            return BuildStateSnapshotLocked();
    }

    public AiCommandResult PlayStroke(AiPlayStrokeRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Stroke))
            return new AiCommandResult(false, "缺少参数 stroke（行程名称）。请先调用 list_motions 查看 42 条内置行程。");

        if (!_strokeLibrary.TryResolve(request.Stroke, out var key, out var displayName, out var axisParams))
            return new AiCommandResult(false, $"找不到名为「{request.Stroke}」的行程。请调用 list_motions 查看可用行程列表。");

        var bpm = ClampBpm(request.Bpm ?? AiControlDefaults.DefaultBpm);
        var intensity = ClampIntensity(request.Intensity ?? AiControlDefaults.DefaultIntensity);
        var depth = ClampDepth(request.Depth ?? 0);
        var transition = ClampTransition(request.TransitionSeconds ?? AiControlDefaults.DefaultTransitionSeconds);

        var stage = new CompiledStage
        {
            Name = displayName,
            Mode = StageMode.Wave,
            MotionKey = key,
            MotionDisplayName = displayName,
            Axes = new Dictionary<string, AiStrokeAxisParameter>(axisParams, StringComparer.OrdinalIgnoreCase),
            BpmStart = bpm,
            BpmEnd = bpm,
            IntensityStart = intensity,
            IntensityEnd = intensity,
            Depth = depth,
            Vibrate = request.Vibrate.HasValue ? Math.Clamp(request.Vibrate.Value, 0, 1) : null,
            Twist = request.Twist,
            TransitionSeconds = transition,
            DurationSeconds = request.DurationSeconds is > 0 ? request.DurationSeconds : null,
        };

        StartStages("stroke", displayName, [stage], loop: false);
        return new AiCommandResult(true, $"已开始播放行程「{displayName}」({key})，{bpm:0.#} BPM，强度 {intensity * 100:0}%。", GetStateSnapshot());
    }

    public AiCommandResult PlayWave(AiPlayWaveRequest request)
    {
        if (request?.Axes == null || request.Axes.Count == 0)
            return new AiCommandResult(false, "缺少参数 axes（至少指定一个轴的波形定义）。");

        var axes = new Dictionary<string, AiStrokeAxisParameter>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in request.Axes)
        {
            if (string.IsNullOrWhiteSpace(spec?.Axis))
                continue;

            axes[spec.Axis.Trim().ToUpperInvariant()] = spec.ToParameter();
        }

        if (axes.Count == 0)
            return new AiCommandResult(false, "axes 里没有有效的轴名（例如 L0、L1、L2、R0、R1、R2、V0）。");

        var bpm = ClampBpm(request.Bpm ?? AiControlDefaults.DefaultBpm);
        var intensity = ClampIntensity(request.Intensity ?? 1.0);
        var depth = ClampDepth(request.Depth ?? 0);
        var transition = ClampTransition(request.TransitionSeconds ?? AiControlDefaults.DefaultTransitionSeconds);
        var label = string.IsNullOrWhiteSpace(request.Name) ? $"自定义波形({string.Join("/", axes.Keys)})" : request.Name.Trim();

        var stage = new CompiledStage
        {
            Name = label,
            Mode = StageMode.Wave,
            MotionKey = "custom-wave",
            MotionDisplayName = label,
            Axes = axes,
            BpmStart = bpm,
            BpmEnd = bpm,
            IntensityStart = intensity,
            IntensityEnd = intensity,
            Depth = depth,
            Vibrate = request.Vibrate.HasValue ? Math.Clamp(request.Vibrate.Value, 0, 1) : null,
            TransitionSeconds = transition,
            DurationSeconds = request.DurationSeconds is > 0 ? request.DurationSeconds : null,
        };

        StartStages("wave", label, [stage], loop: false);
        return new AiCommandResult(true, $"已开始执行多轴波形「{label}」，{bpm:0.#} BPM，强度 {intensity * 100:0}%。", GetStateSnapshot());
    }

    public AiCommandResult RunRoutine(AiRunRoutineRequest request)
    {
        if (request?.Stages == null || request.Stages.Count == 0)
            return new AiCommandResult(false, "缺少参数 stages（至少需要 1 个阶段）。");

        var compiled = new List<CompiledStage>();
        for (var i = 0; i < request.Stages.Count; i++)
        {
            if (!TryCompileStage(request.Stages[i], i, out var stage, out var error))
                return new AiCommandResult(false, $"第 {i + 1} 阶段配置无效：{error}");

            compiled.Add(stage);
        }

        var routineName = string.IsNullOrWhiteSpace(request.Name) ? $"多阶段编排({compiled.Count}段)" : request.Name.Trim();
        StartStages("routine", routineName, compiled, request.Loop);
        return new AiCommandResult(true, $"已启动编排「{routineName}」，共 {compiled.Count} 个阶段{(request.Loop ? "（循环）" : string.Empty)}。", GetStateSnapshot());
    }

    public AiCommandResult AdjustMotion(AiAdjustMotionRequest request)
    {
        if (request == null)
            return new AiCommandResult(false, "参数不能为空。");

        AiOrchestratorStateSnapshot snapshot;
        lock (_lock)
        {
            if (!_active || _stages.Count == 0)
                return new AiCommandResult(false, "当前没有正在运行的 AI 动作。请先调用 play_stroke、play_wave 或 run_routine。");

            if (request.SkipToNextStage)
            {
                if (_stageIndex + 1 < _stages.Count)
                {
                    EnterStageLocked(_stageIndex + 1, isInitial: false);
                }
                else if (_loop && _stages.Count > 0)
                {
                    EnterStageLocked(0, isInitial: false);
                }
                else
                {
                    StopInternalLocked(releaseHost: true);
                    snapshot = BuildStateSnapshotLocked();
                    goto NotifyAndReturn;
                }
            }

            if (request.Bpm.HasValue)
            {
                _targetBpm = ClampBpm(request.Bpm.Value);
                _bpmAdjustedManually = true;
            }
            else if (request.BpmDelta.HasValue)
            {
                _targetBpm = ClampBpm(_targetBpm + request.BpmDelta.Value);
                _bpmAdjustedManually = true;
            }
            else if (request.BpmMultiplier.HasValue && request.BpmMultiplier.Value > 0)
            {
                _targetBpm = ClampBpm(_targetBpm * request.BpmMultiplier.Value);
                _bpmAdjustedManually = true;
            }

            if (request.Intensity.HasValue)
            {
                _targetIntensity = ClampIntensity(request.Intensity.Value);
                _intensityAdjustedManually = true;
            }
            else if (request.IntensityDelta.HasValue)
            {
                _targetIntensity = ClampIntensity(_targetIntensity + request.IntensityDelta.Value);
                _intensityAdjustedManually = true;
            }

            if (request.Depth.HasValue)
                _targetDepth = ClampDepth(request.Depth.Value);
            else if (request.DepthDelta.HasValue)
                _targetDepth = ClampDepth(_targetDepth + request.DepthDelta.Value);

            if (request.Vibrate.HasValue)
                _targetVibrate = request.Vibrate.Value <= 0 ? 0 : Math.Clamp(request.Vibrate.Value, 0, 1);

            if (request.Twist != null)
                _twist = request.Twist;

            snapshot = BuildStateSnapshotLocked();
        }

    NotifyAndReturn:
        RaiseStateChanged(snapshot);
        return new AiCommandResult(true, $"已微调动作参数：目标 {snapshot.Bpm:0.#} BPM，强度 {snapshot.Intensity * 100:0}%。", snapshot);
    }

    public AiCommandResult SetAxisPose(AiAxisPoseRequest request)
    {
        if (request?.Axes == null || request.Axes.Count == 0)
            return new AiCommandResult(false, "缺少参数 axes（例如 {\"L0\": 0.8, \"R2\": 0.5}）。");

        var targets = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (axis, value) in request.Axes)
        {
            if (string.IsNullOrWhiteSpace(axis) || !double.IsFinite(value))
                continue;

            targets[axis.Trim().ToUpperInvariant()] = Math.Clamp(value, 0, 1);
        }

        if (targets.Count == 0)
            return new AiCommandResult(false, "没有提供有效的轴与目标位置。");

        var duration = Math.Clamp(request.DurationSeconds, 0.05, 30.0);
        double? totalDuration = request.HoldSeconds is > 0 ? duration + request.HoldSeconds.Value : null;

        var stage = new CompiledStage
        {
            Name = $"姿态({string.Join(",", targets.Select(kv => $"{kv.Key}={kv.Value:0.##}"))})",
            Mode = StageMode.Pose,
            MotionKey = "pose",
            MotionDisplayName = "定点姿态",
            PoseTargets = targets,
            TransitionSeconds = duration,
            DurationSeconds = totalDuration,
        };

        StartStages("pose", stage.Name, [stage], loop: false);
        return new AiCommandResult(true, $"已开始平滑移动到目标姿态（过渡 {duration:0.##} 秒）。", GetStateSnapshot());
    }

    public AiCommandResult PlayPreset(string name, int? index)
    {
        StopLiveOnly();

        if (_autoPauseVideo)
            _host.PauseVideoIfPlaying();

        var ok = !string.IsNullOrWhiteSpace(name)
            ? _host.TryPlayPresetByName(name.Trim(), out var error)
            : index.HasValue
                ? _host.TryPlayPresetByIndex(index.Value, out error)
                : Fail("请提供 preset_name 或 preset_index。", out error);

        if (!ok)
            return new AiCommandResult(false, error);

        AiOrchestratorStateSnapshot snapshot;
        lock (_lock)
        {
            _active = true;
            _paused = false;
            _mode = "preset";
            _routineName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : $"预设 #{index}";
            _stages = [];
            _stageIndex = 0;
            _stageElapsed = 0;
            _drivingLiveValues = false;
            snapshot = BuildStateSnapshotLocked();
        }

        RaiseStateChanged(snapshot);
        return new AiCommandResult(true, $"已触发预设脚本「{snapshot.MotionDisplayName}」。", snapshot);
    }

    public AiCommandResult ControlAyvaRandom(string action)
    {
        var normalized = (action ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is not ("start" or "next" or "stop"))
            return new AiCommandResult(false, "参数 action 必须为 start、next 或 stop。");

        if (normalized == "start")
        {
            StopLiveOnly();
            if (_autoPauseVideo)
                _host.PauseVideoIfPlaying();
        }

        if (!_host.TryControlAyvaRandom(normalized, out var error))
            return new AiCommandResult(false, error);

        AiOrchestratorStateSnapshot snapshot;
        lock (_lock)
        {
            if (normalized == "stop")
            {
                if (_mode == "ayva_random")
                {
                    _active = false;
                    _paused = false;
                    _mode = "idle";
                    _routineName = null;
                }
            }
            else
            {
                _active = true;
                _paused = false;
                _mode = "ayva_random";
                _routineName = "Ayva 随机";
                _stages = [];
                _drivingLiveValues = false;
            }

            snapshot = BuildStateSnapshotLocked();
        }

        RaiseStateChanged(snapshot);
        return new AiCommandResult(true, $"已执行 Ayva 随机指令：{normalized}。", snapshot);
    }

    public AiCommandResult SetPaused(bool paused)
    {
        AiOrchestratorStateSnapshot snapshot;
        lock (_lock)
        {
            if (!_active)
                return new AiCommandResult(false, "当前没有正在运行的 AI 动作。");

            _paused = paused;
            snapshot = BuildStateSnapshotLocked();
        }

        RaiseStateChanged(snapshot);
        return new AiCommandResult(true, paused ? "已暂停 AI 动作编排（保持当前姿态）。" : "已恢复 AI 动作编排。", snapshot);
    }

    public AiCommandResult Stop(string reason = null)
    {
        var shouldStopPlugins = false;
        AiOrchestratorStateSnapshot snapshot;
        lock (_lock)
        {
            shouldStopPlugins = _mode is "preset" or "ayva_random" or "routine";
            StopInternalLocked(releaseHost: true);
            snapshot = BuildStateSnapshotLocked();
        }

        if (shouldStopPlugins)
            _host.StopConflictingPlugins();

        if (!string.IsNullOrWhiteSpace(reason))
            Logger.Info("AI 动作编排已停止（{0}）", reason);

        RaiseStateChanged(snapshot);
        return new AiCommandResult(true, "已停止 AI 控制并交还控制权给 MultiFunPlayer。", snapshot);
    }

    /// <summary>
    /// 推进单步编排时钟（50Hz 线程调用；单元测试也可在关闭后台线程后手动步进验证）。
    /// </summary>
    internal void Step(double deltaSeconds)
    {
        if (deltaSeconds <= 0)
            return;

        Dictionary<string, double> frameToPush = null;
        string presetToTrigger = null;
        var shouldReleaseLive = false;
        var shouldNotify = false;
        var shouldTelemetry = false;
        AiOrchestratorStateSnapshot notifySnapshot = null;

        lock (_lock)
        {
            if (!_active || _stages.Count == 0)
                return;

            // 检测是否被外部（用户手动点预设/Ayva/停止）接管走了实时覆盖
            if (_drivingLiveValues && !_host.IsLiveOverrideStillOwned())
            {
                Logger.Info("检测到控制权已被其他功能接管，AI 动作编排自动退出");
                StopInternalLocked(releaseHost: false);
                shouldNotify = true;
                notifySnapshot = BuildStateSnapshotLocked();
                goto AfterLock;
            }

            if (_paused)
            {
                // 暂停期间保持最后一帧姿态，不推进相位与阶段时间
                if (_drivingLiveValues && _lastValues.Count > 0)
                    frameToPush = new Dictionary<string, double>(_lastValues, StringComparer.OrdinalIgnoreCase);
                goto AfterLock;
            }

            var stage = _stages[_stageIndex];
            _stageElapsed += deltaSeconds;

            // 检查阶段到期
            if (stage.DurationSeconds is { } limit && _stageElapsed >= limit)
            {
                if (_stageIndex + 1 < _stages.Count)
                {
                    EnterStageLocked(_stageIndex + 1, isInitial: false);
                    stage = _stages[_stageIndex];
                    shouldNotify = true;
                    notifySnapshot = BuildStateSnapshotLocked();
                }
                else if (_loop)
                {
                    EnterStageLocked(0, isInitial: false);
                    stage = _stages[_stageIndex];
                    shouldNotify = true;
                    notifySnapshot = BuildStateSnapshotLocked();
                }
                else
                {
                    StopInternalLocked(releaseHost: false);
                    shouldReleaseLive = true;
                    shouldNotify = true;
                    notifySnapshot = BuildStateSnapshotLocked();
                    goto AfterLock;
                }
            }

            switch (stage.Mode)
            {
                case StageMode.Rest:
                    if (_drivingLiveValues)
                    {
                        _drivingLiveValues = false;
                        shouldReleaseLive = true;
                    }
                    break;

                case StageMode.Preset:
                    if (!_presetTriggeredForStage)
                    {
                        _presetTriggeredForStage = true;
                        if (_drivingLiveValues)
                        {
                            _drivingLiveValues = false;
                            shouldReleaseLive = true;
                        }
                        presetToTrigger = stage.PresetName;
                    }
                    break;

                case StageMode.Pose:
                {
                    _drivingLiveValues = true;
                    _transitionElapsed += deltaSeconds;
                    var alpha = _transitionDuration <= 1e-4
                        ? 1.0
                        : SmoothStep(Math.Clamp(_transitionElapsed / _transitionDuration, 0, 1));

                    var output = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (axis, target) in stage.PoseTargets)
                    {
                        var start = _transitionFrom != null && _transitionFrom.TryGetValue(axis, out var s)
                            ? s
                            : (_lastValues.TryGetValue(axis, out var prev) ? prev : 0.5);
                        output[axis] = Math.Clamp(Lerp(start, target, alpha), 0, 1);
                    }

                    _lastValues = output;
                    frameToPush = output;
                    break;
                }

                case StageMode.Wave:
                {
                    _drivingLiveValues = true;

                    // 阶段内 BPM / 强度渐变（若用户未在运行中手动微调覆盖）
                    var progress = stage.DurationSeconds is > 0
                        ? Math.Clamp(_stageElapsed / stage.DurationSeconds.Value, 0, 1)
                        : 0;

                    if (!_bpmAdjustedManually)
                        _targetBpm = Lerp(stage.BpmStart, stage.BpmEnd, progress);
                    if (!_intensityAdjustedManually)
                        _targetIntensity = Lerp(stage.IntensityStart, stage.IntensityEnd, progress);

                    // 平滑逼近目标参数，避免微调或渐变时速度突变（0.15s 快速收敛）
                    var paramLerp = Math.Clamp(deltaSeconds / 0.15, 0, 1);
                    _currentBpm = Lerp(_currentBpm, _targetBpm, paramLerp);
                    _currentIntensity = Lerp(_currentIntensity, _targetIntensity, paramLerp);
                    _currentDepth = Lerp(_currentDepth, _targetDepth, paramLerp);
                    if (_targetVibrate.HasValue)
                        _currentVibrate = Lerp(_currentVibrate ?? _targetVibrate.Value, _targetVibrate.Value, paramLerp);

                    var angularVelocity = _currentBpm * 2.0 * Math.PI / 60.0;
                    _angle = (_angle + (angularVelocity * deltaSeconds)) % (2.0 * Math.PI * 1000.0);
                    _twistAngle = (_twistAngle + (angularVelocity * deltaSeconds)) % (2.0 * Math.PI * 1000.0);

                    var rawValues = EvaluateStageWaveLocked(stage);

                    _transitionElapsed += deltaSeconds;
                    var alpha = _transitionDuration <= 1e-4 || _transitionFrom == null
                        ? 1.0
                        : SmoothStep(Math.Clamp(_transitionElapsed / _transitionDuration, 0, 1));

                    Dictionary<string, double> output;
                    if (alpha < 1.0 && _transitionFrom != null)
                    {
                        output = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        foreach (var (axis, targetVal) in rawValues)
                        {
                            var fromVal = _transitionFrom.TryGetValue(axis, out var f) ? f : targetVal;
                            output[axis] = Math.Clamp(Lerp(fromVal, targetVal, alpha), 0, 1);
                        }
                    }
                    else
                    {
                        output = rawValues;
                        _transitionFrom = null;
                    }

                    _lastValues = output;
                    frameToPush = output;
                    break;
                }
            }

            if (!shouldNotify)
            {
                _uiNotifyAccumulator += deltaSeconds;
                if (_uiNotifyAccumulator >= 0.25)
                {
                    _uiNotifyAccumulator = 0;
                    shouldTelemetry = true;
                    notifySnapshot = BuildStateSnapshotLocked();
                }
            }
        }

    AfterLock:
        if (shouldReleaseLive)
            _host.ReleaseLiveValues();

        if (!string.IsNullOrWhiteSpace(presetToTrigger))
            _host.TryPlayPresetByName(presetToTrigger, out _);

        if (frameToPush != null)
            _host.ApplyLiveValues(frameToPush);

        if (shouldNotify && notifySnapshot != null)
            RaiseStateChanged(notifySnapshot);
        else if (shouldTelemetry && notifySnapshot != null)
            RaiseTelemetryTicked(notifySnapshot);
    }

    private Dictionary<string, double> EvaluateStageWaveLocked(CompiledStage stage)
    {
        var output = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        foreach (var (axis, param) in stage.Axes)
        {
            var raw = AiStrokeLibrary.EvaluateWaveform(param, _angle);

            // 非标量轴（L*/R*）应用强度振幅缩放；L0 额外应用 depth 中心偏移
            if (axis.StartsWith('L') || axis.StartsWith('R'))
            {
                var midpoint = 0.5 * (param.From + param.To);
                var scaled = midpoint + ((raw - midpoint) * _currentIntensity);
                if (axis.Equals("L0", StringComparison.OrdinalIgnoreCase))
                    scaled += _currentDepth;

                output[axis] = Math.Clamp(scaled, 0, 1);
            }
            else
            {
                output[axis] = Math.Clamp(raw * _currentIntensity, 0, 1);
            }
        }

        // 可选 R0 扭转叠加（仅当行程本身 R0 静止或未定义，或用户显式要求叠加时）
        if (_twist is { Enabled: true })
        {
            var r0Static = !stage.Axes.TryGetValue("R0", out var existingR0) || Math.Abs(existingR0.To - existingR0.From) < 1e-4;
            if (r0Static)
            {
                var twistParam = new AiStrokeAxisParameter(
                    Math.Clamp(_twist.From, 0, 1),
                    Math.Clamp(_twist.To, 0, 1),
                    _twist.Phase,
                    Math.Clamp(_twist.Eccentricity, -1, 1),
                    "tempest",
                    1.0);
                var rawTwist = AiStrokeLibrary.EvaluateWaveform(twistParam, _twistAngle);
                var midpoint = 0.5 * (twistParam.From + twistParam.To);
                output["R0"] = Math.Clamp(midpoint + ((rawTwist - midpoint) * _currentIntensity), 0, 1);
            }
        }

        if (_currentVibrate.HasValue)
            output["V0"] = Math.Clamp(_currentVibrate.Value, 0, 1);

        return output;
    }

    private void StartStages(string mode, string name, List<CompiledStage> stages, bool loop)
    {
        // 先停掉可能正在跑的预设 / Ayva 插件，避免两边争抢 IScriptOverrideController
        _host.StopConflictingPlugins();
        if (_autoPauseVideo)
            _host.PauseVideoIfPlaying();

        var initialAxisValues = _host.GetCurrentAxisValues();
        Dictionary<string, double> firstFrame = null;
        AiOrchestratorStateSnapshot snapshot;

        lock (_lock)
        {
            if (!_drivingLiveValues)
            {
                _lastValues = new Dictionary<string, double>(initialAxisValues, StringComparer.OrdinalIgnoreCase);
            }

            _active = true;
            _paused = false;
            _mode = mode;
            _routineName = name;
            _loop = loop;
            _stages = stages;
            EnterStageLocked(0, isInitial: true);

            // 立刻推出第一帧，让 IsLiveOverrideStillOwned() 与轴管线同步进入接管状态
            if (_stages[0].Mode is StageMode.Wave or StageMode.Pose)
            {
                _drivingLiveValues = true;
                firstFrame = new Dictionary<string, double>(_lastValues, StringComparer.OrdinalIgnoreCase);
                if (firstFrame.Count == 0 && _stages[0].Mode == StageMode.Wave)
                    firstFrame = EvaluateStageWaveLocked(_stages[0]);
            }

            snapshot = BuildStateSnapshotLocked();
        }

        if (firstFrame is { Count: > 0 })
            _host.ApplyLiveValues(firstFrame);

        RaiseStateChanged(snapshot);
    }

    private void EnterStageLocked(int index, bool isInitial)
    {
        _stageIndex = index;
        _stageElapsed = 0;
        _presetTriggeredForStage = false;
        _bpmAdjustedManually = false;
        _intensityAdjustedManually = false;

        var stage = _stages[index];
        _transitionFrom = _lastValues.Count > 0
            ? new Dictionary<string, double>(_lastValues, StringComparer.OrdinalIgnoreCase)
            : null;
        _transitionElapsed = 0;
        _transitionDuration = stage.TransitionSeconds;

        if (stage.Mode == StageMode.Wave)
        {
            _targetBpm = stage.BpmStart;
            _targetIntensity = stage.IntensityStart;
            _targetDepth = stage.Depth;
            _targetVibrate = stage.Vibrate;
            _twist = stage.Twist;

            if (isInitial)
            {
                _currentBpm = _targetBpm;
                _currentIntensity = _targetIntensity;
                _currentDepth = _targetDepth;
                _currentVibrate = _targetVibrate;
            }
        }
    }

    private void StopLiveOnly()
    {
        var shouldRelease = false;
        lock (_lock)
        {
            if (_drivingLiveValues)
                shouldRelease = true;

            _drivingLiveValues = false;
            _stages = [];
            _stageIndex = 0;
            _stageElapsed = 0;
            _transitionFrom = null;
        }

        if (shouldRelease)
            _host.ReleaseLiveValues();
    }

    private void StopInternalLocked(bool releaseHost)
    {
        var wasDriving = _drivingLiveValues;
        _active = false;
        _paused = false;
        _mode = "idle";
        _routineName = null;
        _loop = false;
        _stages = [];
        _stageIndex = 0;
        _stageElapsed = 0;
        _drivingLiveValues = false;
        _transitionFrom = null;
        _currentVibrate = null;
        _targetVibrate = null;
        _twist = null;

        if (releaseHost && wasDriving)
            _host.ReleaseLiveValues();
    }

    private bool TryCompileStage(AiRoutineStage raw, int index, out CompiledStage compiled, out string error)
    {
        compiled = null;
        error = null;

        if (raw == null)
        {
            error = "阶段对象为空";
            return false;
        }

        var modeText = raw.Mode?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(modeText))
        {
            if (!string.IsNullOrWhiteSpace(raw.Stroke)) modeText = "stroke";
            else if (raw.Axes is { Count: > 0 }) modeText = "wave";
            else if (!string.IsNullOrWhiteSpace(raw.PresetName)) modeText = "preset";
            else if (raw.Pose is { Count: > 0 }) modeText = "pose";
            else modeText = "rest";
        }

        var transition = ClampTransition(raw.TransitionSeconds ?? AiControlDefaults.DefaultTransitionSeconds);
        var duration = raw.DurationSeconds is > 0 ? raw.DurationSeconds : null;

        switch (modeText)
        {
            case "stroke":
            {
                if (string.IsNullOrWhiteSpace(raw.Stroke))
                {
                    error = "stroke 模式必须指定 stroke 名称";
                    return false;
                }

                if (!_strokeLibrary.TryResolve(raw.Stroke, out var key, out var displayName, out var axisParams))
                {
                    error = $"找不到行程「{raw.Stroke}」";
                    return false;
                }

                var bpmStart = ClampBpm(raw.BpmStart ?? raw.Bpm ?? AiControlDefaults.DefaultBpm);
                var bpmEnd = ClampBpm(raw.BpmEnd ?? raw.Bpm ?? bpmStart);
                var intStart = ClampIntensity(raw.IntensityStart ?? raw.Intensity ?? AiControlDefaults.DefaultIntensity);
                var intEnd = ClampIntensity(raw.IntensityEnd ?? raw.Intensity ?? intStart);

                compiled = new CompiledStage
                {
                    Name = string.IsNullOrWhiteSpace(raw.Name) ? displayName : raw.Name.Trim(),
                    Mode = StageMode.Wave,
                    MotionKey = key,
                    MotionDisplayName = displayName,
                    Axes = new Dictionary<string, AiStrokeAxisParameter>(axisParams, StringComparer.OrdinalIgnoreCase),
                    BpmStart = bpmStart,
                    BpmEnd = bpmEnd,
                    IntensityStart = intStart,
                    IntensityEnd = intEnd,
                    Depth = ClampDepth(raw.Depth ?? 0),
                    Vibrate = raw.Vibrate.HasValue ? Math.Clamp(raw.Vibrate.Value, 0, 1) : null,
                    Twist = raw.Twist,
                    TransitionSeconds = transition,
                    DurationSeconds = duration,
                };
                return true;
            }

            case "wave":
            {
                if (raw.Axes == null || raw.Axes.Count == 0)
                {
                    error = "wave 模式必须提供 axes 列表";
                    return false;
                }

                var axes = new Dictionary<string, AiStrokeAxisParameter>(StringComparer.OrdinalIgnoreCase);
                foreach (var spec in raw.Axes)
                {
                    if (!string.IsNullOrWhiteSpace(spec?.Axis))
                        axes[spec.Axis.Trim().ToUpperInvariant()] = spec.ToParameter();
                }

                if (axes.Count == 0)
                {
                    error = "wave 模式的 axes 中没有有效轴名";
                    return false;
                }

                var bpmStart = ClampBpm(raw.BpmStart ?? raw.Bpm ?? AiControlDefaults.DefaultBpm);
                var bpmEnd = ClampBpm(raw.BpmEnd ?? raw.Bpm ?? bpmStart);
                var intStart = ClampIntensity(raw.IntensityStart ?? raw.Intensity ?? 1.0);
                var intEnd = ClampIntensity(raw.IntensityEnd ?? raw.Intensity ?? intStart);
                var label = string.IsNullOrWhiteSpace(raw.Name) ? $"阶段 {index + 1} 波形" : raw.Name.Trim();

                compiled = new CompiledStage
                {
                    Name = label,
                    Mode = StageMode.Wave,
                    MotionKey = "custom-wave",
                    MotionDisplayName = label,
                    Axes = axes,
                    BpmStart = bpmStart,
                    BpmEnd = bpmEnd,
                    IntensityStart = intStart,
                    IntensityEnd = intEnd,
                    Depth = ClampDepth(raw.Depth ?? 0),
                    Vibrate = raw.Vibrate.HasValue ? Math.Clamp(raw.Vibrate.Value, 0, 1) : null,
                    Twist = raw.Twist,
                    TransitionSeconds = transition,
                    DurationSeconds = duration,
                };
                return true;
            }

            case "preset":
            {
                if (string.IsNullOrWhiteSpace(raw.PresetName))
                {
                    error = "preset 模式必须提供 preset_name";
                    return false;
                }

                compiled = new CompiledStage
                {
                    Name = string.IsNullOrWhiteSpace(raw.Name) ? $"预设：{raw.PresetName.Trim()}" : raw.Name.Trim(),
                    Mode = StageMode.Preset,
                    MotionKey = "preset",
                    MotionDisplayName = raw.PresetName.Trim(),
                    PresetName = raw.PresetName.Trim(),
                    DurationSeconds = duration,
                };
                return true;
            }

            case "pose":
            case "hold":
            {
                var targets = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var (axis, val) in raw.Pose ?? [])
                {
                    if (!string.IsNullOrWhiteSpace(axis) && double.IsFinite(val))
                        targets[axis.Trim().ToUpperInvariant()] = Math.Clamp(val, 0, 1);
                }

                if (targets.Count == 0)
                    targets["L0"] = 0.5;

                compiled = new CompiledStage
                {
                    Name = string.IsNullOrWhiteSpace(raw.Name) ? "保持姿态" : raw.Name.Trim(),
                    Mode = StageMode.Pose,
                    MotionKey = "pose",
                    MotionDisplayName = "定点姿态",
                    PoseTargets = targets,
                    TransitionSeconds = transition,
                    DurationSeconds = duration,
                };
                return true;
            }

            case "rest":
            case "idle":
            {
                compiled = new CompiledStage
                {
                    Name = string.IsNullOrWhiteSpace(raw.Name) ? "休息归位" : raw.Name.Trim(),
                    Mode = StageMode.Rest,
                    MotionKey = "rest",
                    MotionDisplayName = "休息",
                    DurationSeconds = duration ?? 5.0,
                };
                return true;
            }

            default:
                error = $"不支持的阶段模式「{modeText}」（支持 stroke / wave / preset / pose / hold / rest）";
                return false;
        }
    }

    private AiOrchestratorStateSnapshot BuildStateSnapshotLocked()
    {
        if (!_active)
        {
            return new AiOrchestratorStateSnapshot
            {
                Active = false,
                Mode = "idle",
                Summary = "待机",
            };
        }

        var currentStage = _stages.Count > 0 && _stageIndex < _stages.Count ? _stages[_stageIndex] : null;
        double? remaining = currentStage?.DurationSeconds is { } d ? Math.Max(0, d - _stageElapsed) : null;
        var displayName = currentStage?.MotionDisplayName ?? _routineName ?? _mode;

        var summaryParts = new List<string>();
        if (_paused)
            summaryParts.Add("已暂停");

        summaryParts.Add(displayName);
        if (currentStage?.Mode == StageMode.Wave)
            summaryParts.Add($"{_currentBpm:0} BPM · 强度 {_currentIntensity * 100:0}%");

        if (_stages.Count > 1)
            summaryParts.Add($"阶段 {_stageIndex + 1}/{_stages.Count}");

        if (remaining.HasValue)
            summaryParts.Add($"剩 {remaining.Value:0}s");

        return new AiOrchestratorStateSnapshot
        {
            Active = true,
            Paused = _paused,
            Mode = _mode,
            MotionName = currentStage?.MotionKey ?? _mode,
            MotionDisplayName = displayName,
            Bpm = Math.Round(_currentBpm, 1),
            Intensity = Math.Round(_currentIntensity, 3),
            Depth = Math.Round(_currentDepth, 3),
            Vibrate = _currentVibrate.HasValue ? Math.Round(_currentVibrate.Value, 3) : null,
            TwistEnabled = _twist is { Enabled: true },
            StageIndex = _stages.Count > 0 ? _stageIndex + 1 : 0,
            StageCount = _stages.Count,
            StageName = currentStage?.Name,
            StageElapsedSeconds = Math.Round(_stageElapsed, 2),
            StageRemainingSeconds = remaining.HasValue ? Math.Round(remaining.Value, 2) : null,
            Loop = _loop,
            Summary = string.Join(" · ", summaryParts),
        };
    }

    private void OnUserPlaybackStarted()
    {
        var shouldStop = false;
        lock (_lock)
            shouldStop = _active && _drivingLiveValues;

        if (shouldStop)
            Stop("检测到视频开始播放，自动交还控制权");
    }

    private void WorkerLoop(CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        var lastTicks = sw.ElapsedTicks;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var nowTicks = sw.ElapsedTicks;
                var delta = (nowTicks - lastTicks) / (double)Stopwatch.Frequency;
                lastTicks = nowTicks;

                if (delta > 0.25)
                    delta = AiControlDefaults.EnginePeriodSeconds;

                Step(delta);
            }
            catch (Exception e)
            {
                Logger.Warn(e, "AI 动作编排引擎步进出错");
            }

            token.WaitHandle.WaitOne(20);
        }
    }

    private void RaiseStateChanged(AiOrchestratorStateSnapshot snapshot)
    {
        try { StateChanged?.Invoke(snapshot); }
        catch (Exception e) { Logger.Warn(e, "AI 状态变化回调出错"); }
    }

    private void RaiseTelemetryTicked(AiOrchestratorStateSnapshot snapshot)
    {
        try { TelemetryTicked?.Invoke(snapshot); }
        catch (Exception e) { Logger.Warn(e, "AI 实时遥测回调出错"); }
    }

    private static bool Fail(string message, out string error)
    {
        error = message;
        return false;
    }

    private static double ClampBpm(double bpm) => Math.Clamp(double.IsFinite(bpm) ? bpm : AiControlDefaults.DefaultBpm, AiControlDefaults.MinBpm, AiControlDefaults.MaxBpm);
    private static double ClampIntensity(double intensity) => Math.Clamp(double.IsFinite(intensity) ? intensity : AiControlDefaults.DefaultIntensity, 0.0, 1.0);
    private static double ClampDepth(double depth) => Math.Clamp(double.IsFinite(depth) ? depth : 0.0, -0.5, 0.5);
    private static double ClampTransition(double seconds) => Math.Clamp(double.IsFinite(seconds) ? seconds : AiControlDefaults.DefaultTransitionSeconds, 0.0, 30.0);
    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);
    private static double SmoothStep(double t) => t * t * (3.0 - (2.0 * t));

    public void Dispose()
    {
        _host.UserPlaybackStarted -= OnUserPlaybackStarted;
        try { _cts?.Cancel(); } catch { }
        try { _workerThread?.Join(500); } catch { }
        Stop("引擎释放");
        _cts?.Dispose();
    }

    private enum StageMode { Wave, Pose, Preset, Rest }

    private sealed class CompiledStage
    {
        public string Name { get; init; }
        public StageMode Mode { get; init; }
        public string MotionKey { get; init; }
        public string MotionDisplayName { get; init; }
        public Dictionary<string, AiStrokeAxisParameter> Axes { get; init; }
        public Dictionary<string, double> PoseTargets { get; init; }
        public string PresetName { get; init; }
        public double BpmStart { get; init; }
        public double BpmEnd { get; init; }
        public double IntensityStart { get; init; }
        public double IntensityEnd { get; init; }
        public double Depth { get; init; }
        public double? Vibrate { get; init; }
        public AiTwistOptions Twist { get; init; }
        public double TransitionSeconds { get; init; }
        public double? DurationSeconds { get; init; }
    }
}
