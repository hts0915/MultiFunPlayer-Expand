using MultiFunPlayer.Common;
using MultiFunPlayer.UI.Controls.ViewModels;

namespace MultiFunPlayer.GameSkeleton;

internal interface IGameSkeletonHost
{
    bool IsVideoScriptPlaying { get; }
    bool IsAiControlActive { get; }
    bool IsExternalBridgeActive { get; }
    bool HasExternalOverride(IReadOnlyDictionary<DeviceAxis, double> ownedReference);
    double GetAxisValue(DeviceAxis axis);
    void ApplyLiveValues(IReadOnlyDictionary<DeviceAxis, double> values);
    void ReleaseLiveValues(IReadOnlyDictionary<DeviceAxis, double> ownedReference);
}

/// <summary>
/// 将游戏骨架驱动引擎接到 MultiFunPlayer 宿主管线（与 <see cref="AudioReactive.AudioReactiveHostBridge"/> 同构）：
/// 直接写入 <see cref="ScriptViewModel.SetOverrideLiveValues"/>，保留全部限位、限速、软启动、
/// 串口/蓝牙/WiFi/Buttplug 路由与 3D 模拟器联动；并在视频脚本/AI/外部协议接管时自动让位。
/// </summary>
internal sealed class GameSkeletonHostBridge(
    ScriptViewModel script,
    AiControlSettingsViewModel aiControl,
    ButtplugServerSettingsViewModel buttplug,
    TCodeUdpServerSettingsViewModel tcodeUdp) : IGameSkeletonHost
{
    private readonly ScriptViewModel _script = script;
    private readonly AiControlSettingsViewModel _aiControl = aiControl;
    private readonly ButtplugServerSettingsViewModel _buttplug = buttplug;
    private readonly TCodeUdpServerSettingsViewModel _tcodeUdp = tcodeUdp;
    private readonly object _bypassLock = new();
    private readonly Dictionary<DeviceAxis, bool> _savedBypassScript = [];

    public bool IsVideoScriptPlaying => _script.IsPlaying && _script.HasAnyLoadedScript;
    public bool IsAiControlActive => _aiControl?.IsMotionActive ?? false;
    public bool IsExternalBridgeActive => (_buttplug?.HasTakenOverAxes ?? false) || (_tcodeUdp?.IsActiveReceiving ?? false);

    public bool HasExternalOverride(IReadOnlyDictionary<DeviceAxis, double> ownedReference)
    {
        if (!_script.IsOverrideActive)
            return false;

        if (ownedReference != null && _script.IsLiveOverrideReference(ownedReference))
            return false;

        return true;
    }

    public double GetAxisValue(DeviceAxis axis)
    {
        if (axis == null)
            return 0.5;

        var v = _script.GetValue(axis);
        return double.IsFinite(v) ? Math.Clamp(v, 0.0, 1.0) : axis.DefaultValue;
    }

    public void ApplyLiveValues(IReadOnlyDictionary<DeviceAxis, double> values)
    {
        if (values == null || values.Count == 0)
            return;

        // 若目标轴之前因 Buttplug / TCode UDP 残留了 BypassScript=true，
        // ScriptViewModel.UpdateScript() 会直接跳过实时值覆盖；接管期间临时关闭并在释放时还原。
        lock (_bypassLock)
        {
            foreach (var axis in values.Keys)
            {
                if (_script.AxisSettings.TryGetValue(axis, out var settings) && settings.BypassScript)
                {
                    if (!_savedBypassScript.ContainsKey(axis))
                        _savedBypassScript[axis] = true;
                    settings.BypassScript = false;
                }
            }
        }

        _script.SetOverrideLiveValues(values);
    }

    public void ReleaseLiveValues(IReadOnlyDictionary<DeviceAxis, double> ownedReference)
    {
        if (ownedReference != null && _script.IsLiveOverrideReference(ownedReference))
            _script.SetOverrideLiveValues(null);

        lock (_bypassLock)
        {
            foreach (var (axis, prevBypass) in _savedBypassScript)
            {
                if (_script.AxisSettings.TryGetValue(axis, out var settings))
                    settings.BypassScript = prevBypass;
            }
            _savedBypassScript.Clear();
        }
    }
}
