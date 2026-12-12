using MultiFunPlayer.Common;
using MultiFunPlayer.UI.Controls.ViewModels;

namespace MultiFunPlayer.AudioReactive;

/// <summary>
/// <see cref="IAudioReactiveHost"/> 生产桥接：将音频律动引擎连接到 <see cref="ScriptViewModel"/>、
/// <see cref="AiControlSettingsViewModel"/> 与 <see cref="ButtplugServerSettingsViewModel"/>，
/// 实现高优先级控制源自动让位（仅当视频**加载了脚本且正在播放**时才让位，看无脚本视频不误让位）。
/// </summary>
internal sealed class AudioReactiveHostBridge(
    ScriptViewModel script,
    AiControlSettingsViewModel aiControl,
    ButtplugServerSettingsViewModel buttplug,
    TCodeUdpServerSettingsViewModel tcodeUdp) : IAudioReactiveHost
{
    private readonly ScriptViewModel _script = script;
    private readonly AiControlSettingsViewModel _aiControl = aiControl;
    private readonly ButtplugServerSettingsViewModel _buttplug = buttplug;
    private readonly TCodeUdpServerSettingsViewModel _tcodeUdp = tcodeUdp;

    public bool IsVideoScriptPlaying => _script.IsPlaying && _script.HasAnyLoadedScript;
    public bool IsAiControlActive => _aiControl?.IsMotionActive ?? false;
    public bool IsButtplugActive => (_buttplug?.HasTakenOverAxes ?? false) || (_tcodeUdp?.IsActiveReceiving ?? false);

    public bool HasExternalOverride(IReadOnlyDictionary<DeviceAxis, double> ownedReference)
    {
        if (!_script.IsOverrideActive)
            return false;

        if (ownedReference != null && _script.IsLiveOverrideReference(ownedReference))
            return false;

        return true;
    }

    public IReadOnlyDictionary<DeviceAxis, double> GetCurrentAxisValues()
    {
        var result = new Dictionary<DeviceAxis, double>();
        foreach (var axis in DeviceAxis.All)
            result[axis] = _script.GetValue(axis);
        return result;
    }

    public void ApplyLiveValues(IReadOnlyDictionary<DeviceAxis, double> values)
    {
        if (values == null || values.Count == 0)
            return;

        _script.SetOverrideLiveValues(values);
    }

    public void ReleaseLiveValues(IReadOnlyDictionary<DeviceAxis, double> ownedReference)
    {
        if (ownedReference != null && _script.IsLiveOverrideReference(ownedReference))
            _script.SetOverrideLiveValues(null);
    }
}
