using MultiFunPlayer.Common;
using MultiFunPlayer.UI.Controls.ViewModels;
using NLog;

namespace MultiFunPlayer.TCodeServer;

internal sealed class TCodeUdpServerOptions
{
    public const int DefaultPort = 7777;

    public int Port { get; init; } = DefaultPort;
    public IReadOnlyList<string> AllowedAxes { get; init; } = ["L0", "L1", "L2", "R0", "R1", "R2", "V0", "A0"];
    public bool AutoTakeover { get; init; } = true;
    public int IdleRestoreSeconds { get; init; } = 3;
    public double DefaultTransitionMs { get; init; } = 20;
}

internal interface ITCodeAxisSink
{
    bool HasTakenOverAxes { get; }
    IReadOnlyList<string> ActiveAxisNames { get; }

    void Configure(TCodeUdpServerOptions options);
    bool ApplyAxis(string axisName, double position, double? durationSeconds, double? speedPerSecond);
    void ReleaseAll();
    bool TryTakeBackForOwnPlayback();
}

/// <summary>
/// 把外部 UDP TCode 多轴指令落到 MultiFunPlayer 的轴管线上（与 <see cref="Buttplug.ButtplugDeviceBridge"/> 同构）：
/// 保留所有轴的限位、限速、软启动、输出目标路由（串口 / 蓝牙 / WiFi / 虚拟 3D 模拟器），
/// 并支持热更新允许轴、自动接管、空闲自动交还与本程序脚本播放优先权。
/// </summary>
internal sealed class TCodeUdpDeviceBridge(ScriptViewModel script) : ITCodeAxisSink
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly ScriptViewModel _script = script;
    private readonly object _lock = new();
    private readonly Dictionary<DeviceAxis, AxisBypassState> _takenOver = [];
    private HashSet<DeviceAxis> _allowedAxes = [];

    private bool _autoTakeover = true;
    private double _defaultTransitionSeconds = 0.02;
    private bool _warnedPlaybackPriority;

    public bool HasTakenOverAxes { get { lock (_lock) return _takenOver.Count > 0; } }

    public IReadOnlyList<string> ActiveAxisNames
    {
        get
        {
            lock (_lock)
                return _takenOver.Keys.Select(a => a.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public void Configure(TCodeUdpServerOptions options)
    {
        lock (_lock)
        {
            _autoTakeover = options.AutoTakeover;
            _defaultTransitionSeconds = Math.Clamp(options.DefaultTransitionMs / 1000.0, 0.0, 0.5);

            var allowed = new HashSet<DeviceAxis>();
            if (options.AllowedAxes != null)
            {
                foreach (var name in options.AllowedAxes)
                {
                    if (DeviceAxis.TryParse(name, out var axis))
                        allowed.Add(axis);
                }
            }
            _allowedAxes = allowed;

            if (!_autoTakeover)
            {
                ReleaseAllLocked();
            }
            else
            {
                var toRelease = _takenOver.Keys.Where(a => !allowed.Contains(a)).ToList();
                foreach (var axis in toRelease)
                {
                    RestoreAxis(axis, _takenOver[axis]);
                    _takenOver.Remove(axis);
                }
            }
        }
    }

    public bool ApplyAxis(string axisName, double position, double? durationSeconds, double? speedPerSecond)
    {
        if (!DeviceAxis.TryParse(axisName, out var axis))
            return false;

        double defaultDur;
        lock (_lock)
        {
            if (!_allowedAxes.Contains(axis))
                return false;

            if (!TakeOverLocked(axis))
                return false;

            defaultDur = _defaultTransitionSeconds;
        }

        var clamped = MathUtils.Clamp01(position);
        double duration;
        if (durationSeconds.HasValue)
        {
            duration = Math.Max(0.0, durationSeconds.Value);
        }
        else if (speedPerSecond.HasValue && speedPerSecond.Value > 1e-4)
        {
            var current = _script.GetValue(axis);
            if (!double.IsFinite(current))
                current = axis.DefaultValue;
            duration = Math.Clamp(Math.Abs(clamped - current) / speedPerSecond.Value, 0.0, 5.0);
        }
        else
        {
            duration = defaultDur;
        }

        _script.SetAxisTransition(axis, clamped, duration);
        return true;
    }

    public void ReleaseAll()
    {
        lock (_lock)
            ReleaseAllLocked();
    }

    public bool TryTakeBackForOwnPlayback()
    {
        if (!OwnPlaybackActive)
            return false;

        lock (_lock)
        {
            if (_takenOver.Count == 0)
                return false;

            ReleaseAllLocked();
            Logger.Info("本程序脚本/插件已开始播放，TCode UDP 接收服务已自动交还控制权");
            return true;
        }
    }

    // 只有真正加载了视频脚本在播放，或有其他覆盖（脚本预设/Ayva/AI）时才视为本程序自有播放
    private bool OwnPlaybackActive => (_script.IsPlaying && _script.HasAnyLoadedScript) || _script.IsOverrideActive;

    private bool TakeOverLocked(DeviceAxis axis)
    {
        if (!_autoTakeover)
            return true;

        if (_takenOver.ContainsKey(axis))
            return true;

        if (OwnPlaybackActive)
        {
            if (!_warnedPlaybackPriority)
            {
                _warnedPlaybackPriority = true;
                Logger.Info("本程序脚本/插件正在运行，TCode UDP 暂不抢占控制权（停止后自动接管）");
            }
            return false;
        }

        _warnedPlaybackPriority = false;
        var settings = _script.AxisSettings[axis];
        _takenOver[axis] = new AxisBypassState(settings.BypassScript, settings.BypassMotionProvider, settings.AutoHomeEnabled);

        settings.BypassScript = true;
        settings.BypassMotionProvider = true;
        settings.AutoHomeEnabled = false;

        Logger.Info("TCode UDP 接管轴 {0}", axis);
        return true;
    }

    private void ReleaseAllLocked()
    {
        if (_takenOver.Count == 0)
            return;

        foreach (var (axis, original) in _takenOver)
            RestoreAxis(axis, original);

        _takenOver.Clear();
    }

    private void RestoreAxis(DeviceAxis axis, AxisBypassState original)
    {
        var settings = _script.AxisSettings[axis];
        settings.BypassScript = original.BypassScript;
        settings.BypassMotionProvider = original.BypassMotionProvider;
        settings.AutoHomeEnabled = original.AutoHomeEnabled;
    }

    private readonly record struct AxisBypassState(bool BypassScript, bool BypassMotionProvider, bool AutoHomeEnabled);
}
