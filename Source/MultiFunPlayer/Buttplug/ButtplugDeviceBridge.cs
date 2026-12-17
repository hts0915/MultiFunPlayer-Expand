using MultiFunPlayer.Common;
using MultiFunPlayer.UI.Controls.ViewModels;
using NLog;

namespace MultiFunPlayer.Buttplug;

/// <summary>
/// 服务器把指令落到哪里：生产环境是 <see cref="ButtplugDeviceBridge"/>（走 MFP 轴管线），
/// 抽成接口是为了能单独测协议层（用假实现记录收到的指令）。
/// </summary>
internal interface IButtplugAxisSink
{
    string DeviceName { get; }
    IReadOnlyList<ButtplugActuator> Actuators { get; }
    bool HasTakenOverAxes { get; }

    /// <summary>配置里写了、但没能暴露出去的轴名（通常是没在「设置 → 设备」里启用）。</summary>
    IReadOnlyList<string> SkippedAxes { get; }

    void Configure(ButtplugServerOptions options);
    bool ApplyLinear(int index, double position, double durationSeconds);
    bool ApplyRotate(int index, double speed, bool clockwise);
    bool ApplyScalar(int index, double value);
    void ReleaseAll();

    /// <summary>本程序自己的脚本（视频脚本或预设脚本）是否刚刚开始播放。</summary>
    bool TryTakeBackForOwnPlayback();

    /// <summary>排查用：外部目标值与轴当前实际值的对照。</summary>
    string DescribeStatus();
}

/// <summary>
/// 把 Buttplug 指令落到 MultiFunPlayer 的轴管线上。
/// <br/>
/// 为什么不直接往串口发 TCode：走轴管线的话，轴的**限位、限速、软启动、归位**全都生效，
/// 而且串口 / 蓝牙 / WiFi 任何输出目标都能用 —— 这正是 Intiface 直接驱动 OSR 的痛点
/// （社区反馈"用 Intiface 控制 OSR 会用满行程，基本没法用"）。
/// </summary>
internal sealed class ButtplugDeviceBridge(ScriptViewModel script) : IButtplugAxisSink
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private readonly ScriptViewModel _script = script;
    private readonly object _takeoverLock = new();
    private readonly Dictionary<DeviceAxis, AxisBypassState> _takenOver = [];
    private readonly Dictionary<DeviceAxis, double> _rotateDirection = [];

    private bool _autoTakeover;
    private bool _warnedPlaybackPriority = false;

    private readonly Dictionary<DeviceAxis, double> _lastTargets = [];
    private long _commandCount;

    public string DeviceName { get; private set; } = "OSR";
    public IReadOnlyList<ButtplugActuator> Actuators { get; private set; } = [];
    public bool HasTakenOverAxes { get { lock (_takeoverLock) return _takenOver.Count > 0; } }

    /// <summary>配置里写了、但没能暴露出去的轴名（通常是没在「设置 → 设备」里启用）。</summary>
    public IReadOnlyList<string> SkippedAxes { get; private set; } = [];

    public void Configure(ButtplugServerOptions options)
    {
        DeviceName = string.IsNullOrWhiteSpace(options.DeviceName) ? "OSR" : options.DeviceName.Trim();
        _autoTakeover = options.AutoTakeover;

        var actuators = new List<ButtplugActuator>();
        var skipped = new List<string>();
        var linearIndex = 0;
        var rotateIndex = 0;
        var scalarIndex = 0;

        foreach (var name in options.ExposedAxes)
        {
            // DeviceAxis.All 只包含「设置 → 设备」里启用过的轴，所以禁用的轴会走到这里
            if (!DeviceAxis.TryParse(name, out var axis))
            {
                skipped.Add(name);
                continue;
            }

            if (actuators.Any(a => a.Axis == axis))
                continue;

            // L* 位置（LinearCmd）、R* 旋转（RotateCmd）、V*/A* 强度（ScalarCmd 的 Vibrate）
            // 打开 RotateAsLinear 时 R 轴也按位置暴露：有些软件只会发位置指令（LinearCmd），
            // 旋转指令一概不发，这样至少能让它们能驱动到 R 轴
            var kind = axis.Name.ToUpperInvariant() switch
            {
                var n when n.StartsWith('L') => ButtplugActuatorKind.Linear,
                var n when n.StartsWith('R') => options.RotateAsLinear ? ButtplugActuatorKind.Linear : ButtplugActuatorKind.Rotate,
                _ => ButtplugActuatorKind.Scalar,
            };

            actuators.Add(kind switch
            {
                ButtplugActuatorKind.Linear => new ButtplugActuator(axis, kind, linearIndex++),
                ButtplugActuatorKind.Rotate => new ButtplugActuator(axis, kind, rotateIndex++),
                _ => new ButtplugActuator(axis, kind, scalarIndex++),
            });
        }

        Actuators = actuators;
        SkippedAxes = skipped;

        // 热更新保护：若关闭了自动接管，立即归还所有已接管轴；
        // 若取消勾选了某些轴，仅把被移除的那几个轴归还，保留其余仍在暴露中的轴不受打断。
        if (!_autoTakeover)
        {
            ReleaseAll();
        }
        else
        {
            var exposedSet = actuators.Select(a => a.Axis).ToHashSet();
            ReleaseAxesExcept(exposedSet);
        }

        Logger.Info("Buttplug 服务器暴露的轴：{0}",
            actuators.Count == 0 ? "（无）" : string.Join("、", actuators.Select(a => $"{a.Axis.Name}={a.Kind}#{a.Index}")));

        if (skipped.Count > 0)
        {
            Logger.Warn("Buttplug 服务器：这些轴没能暴露（没在「设置 → 设备」里启用）：{0}",
                string.Join("、", skipped));
        }
    }

    /// <summary>位置指令：LinearCmd 的 Vectors。</summary>
    public bool ApplyLinear(int index, double position, double durationSeconds)
    {
        if (!TryGetActuator(ButtplugActuatorKind.Linear, index, out var actuator))
            return false;

        TakeOver(actuator.Axis);
        _script.SetAxisTransition(actuator.Axis, MathUtils.Clamp01(position), Math.Max(durationSeconds, 0));
        _lastTargets[actuator.Axis] = MathUtils.Clamp01(position);
        Interlocked.Increment(ref _commandCount);
        return true;
    }

    /// <summary>
    /// 旋转指令：Buttplug 的 RotateCmd 是"转速 + 方向"，而 TCode 的 R 轴是位置型，
    /// 所以折中成来回摆动：幅度和时长按转速折算，方向决定先往哪边。
    /// </summary>
    public bool ApplyRotate(int index, double speed, bool clockwise)
    {
        if (!TryGetActuator(ButtplugActuatorKind.Rotate, index, out var actuator))
            return false;

        TakeOver(actuator.Axis);

        _rotateDirection.TryGetValue(actuator.Axis, out var direction);
        direction = direction >= 0 ? -1 : 1;
        _rotateDirection[actuator.Axis] = direction;

        var speed01 = MathUtils.Clamp01(speed);
        var side = direction * (clockwise ? 1 : -1);
        var target = MathUtils.Clamp01(0.5 + 0.5 * speed01 * side);
        var duration = Math.Max(0.08, 0.6 - 0.5 * speed01);

        _script.SetAxisTransition(actuator.Axis, target, duration);
        _lastTargets[actuator.Axis] = target;
        Interlocked.Increment(ref _commandCount);
        return true;
    }

    /// <summary>强度指令：ScalarCmd 的 Vibrate 等。</summary>
    public bool ApplyScalar(int index, double value)
    {
        if (!TryGetActuator(ButtplugActuatorKind.Scalar, index, out var actuator))
            return false;

        TakeOver(actuator.Axis);
        // 强度是瞬时值，给一个很短的过渡：既走同一条管线（受轴限位约束），又不会慢得看得见
        _script.SetAxisTransition(actuator.Axis, MathUtils.Clamp01(value), 0.1);
        _lastTargets[actuator.Axis] = MathUtils.Clamp01(value);
        Interlocked.Increment(ref _commandCount);
        return true;
    }

    /// <summary>
    /// 排查用：把「外部软件要求的值」和「轴当前实际值」放在一起。
    /// 两者长期不一致就说明外部指令没落到设备上（被别的东西盖住了）。
    /// </summary>
    public string DescribeStatus()
    {
        if (_lastTargets.Count == 0)
            return $"指令 {Interlocked.Read(ref _commandCount)} 条（还没有轴被接管）";

        var detail = string.Join("、", _lastTargets.Select(kv => $"{kv.Key}: 外部 {kv.Value:0.###} / 轴 {_script.GetValue(kv.Key):0.###}"));
        return $"指令 {Interlocked.Read(ref _commandCount)} 条；{detail}";
    }

    private bool TryGetActuator(ButtplugActuatorKind kind, int index, out ButtplugActuator actuator)
    {
        actuator = Actuators.FirstOrDefault(a => a.Kind == kind && a.Index == index);
        if (actuator == null)
            Logger.Warn("Buttplug 服务器：没有 {0} 类型、索引 {1} 的执行器", kind, index);

        return actuator != null;
    }

    private void TakeOver(DeviceAxis axis)
    {
        lock (_takeoverLock)
        {
            if (!_autoTakeover || _takenOver.ContainsKey(axis))
                return;

            // 本程序自己的脚本正在播时不让外部抢：否则两边每 200 毫秒互相盖一次，
            // 设备会来回跳。脚本停了之后，外部下一条指令自然就能接管。
            if (OwnPlaybackActive)
            {
                if (!_warnedPlaybackPriority)
                {
                    _warnedPlaybackPriority = true;
                    Logger.Info("本程序的脚本正在播放，外部软件的指令暂不接管设备（脚本停止后自动恢复）");
                }

                return;
            }

            _warnedPlaybackPriority = false;

            var settings = _script.AxisSettings[axis];
            _takenOver[axis] = new AxisBypassState(settings.BypassScript, settings.BypassMotionProvider, settings.AutoHomeEnabled);

            // 脚本和运动提供器都让开，保证外部指令是唯一来源（否则运动提供器会把值盖回去）；
            // 自动归位也必须一起压住：外部软件一旦有几秒不发指令，轴就"空闲"了，
            // 归位会把轴拉回默认值（例如 0.5），表现就是设备自己跑回去/不再响应外部控制。
            settings.BypassScript = true;
            settings.BypassMotionProvider = true;
            settings.AutoHomeEnabled = false;

            Logger.Info("Buttplug 接管轴 {0}（暂时绕过脚本、运动提供器与自动归位）", axis);
        }
    }

    /// <summary>热更新取消勾选某些轴时，仅把不再暴露的轴交还给脚本 / 运动提供器。</summary>
    private void ReleaseAxesExcept(HashSet<DeviceAxis> keepExposed)
    {
        lock (_takeoverLock)
        {
            var removed = _takenOver.Keys.Where(a => !keepExposed.Contains(a)).ToList();
            if (removed.Count == 0)
                return;

            foreach (var axis in removed)
            {
                var original = _takenOver[axis];
                RestoreAxis(axis, original);
                _takenOver.Remove(axis);
            }

            Logger.Info("Buttplug 热更新已交还移除的轴：{0}", string.Join("、", removed.Select(a => a.Name)));
        }
    }

    /// <summary>把控制权交还给脚本 / 运动提供器。</summary>
    public void ReleaseAll()
    {
        lock (_takeoverLock)
        {
            if (_takenOver.Count == 0)
                return;

            foreach (var (axis, original) in _takenOver)
                RestoreAxis(axis, original);

            Logger.Info("Buttplug 已交还控制权：{0}", string.Join("、", _takenOver.Keys.Select(a => a.Name)));
            _takenOver.Clear();
        }
    }

    private void RestoreAxis(DeviceAxis axis, AxisBypassState original)
    {
        var settings = _script.AxisSettings[axis];
        settings.BypassScript = original.BypassScript;
        settings.BypassMotionProvider = original.BypassMotionProvider;
        settings.AutoHomeEnabled = original.AutoHomeEnabled;

        // 清掉外部过渡，让脚本 / 运动提供器立刻接手
        var state = _script.AxisStates[axis];
        using (state.BeginUpdateScope())
            state.ExternalTransition.Reset();
    }

    private bool _playbackActive;
    private bool _playbackReported;
    private long _playbackStartedTicks;

    /// <summary>本程序自己的脚本（视频脚本或预设脚本）正在播放。</summary>
    public bool OwnPlaybackActive => _script.IsPlaying || _script.IsOverridePlaying;

    /// <summary>
    /// 「后到的覆盖先到的」：外部软件控制期间，只要本程序自己的脚本**开始运动**
    /// （视频脚本开始播放，或预设脚本开始播放），就应该把控制权收回来。
    /// 这里只认"从不播放变成持续播放"的那一次（并要求持续 1 秒，避免播放状态抖动误判），
    /// 所以脚本一直在播时外部软件照样能再抢过去（外部每条指令都会重新接管），也就是谁后动谁说话。
    /// </summary>
    public bool TryTakeBackForOwnPlayback()
    {
        if (!OwnPlaybackActive)
        {
            _playbackActive = false;
            _playbackReported = false;
            return false;
        }

        if (!_playbackActive)
        {
            _playbackActive = true;
            _playbackReported = false;
            _playbackStartedTicks = Environment.TickCount64;
            return false;
        }

        if (_playbackReported)
            return false;

        if (Environment.TickCount64 - _playbackStartedTicks < 1000)
            return false;

        _playbackReported = true;
        return true;
    }

    private readonly record struct AxisBypassState(bool BypassScript, bool BypassMotionProvider, bool AutoHomeEnabled);
}
