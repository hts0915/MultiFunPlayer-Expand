using MultiFunPlayer.Common;
using MultiFunPlayer.Shortcut;
using MultiFunPlayer.UI.Controls.ViewModels;
using Newtonsoft.Json.Linq;
using NLog;
using Stylet;
using System.IO;

namespace MultiFunPlayer.AiControl;

/// <summary>
/// <see cref="IAiControlHost"/> 的生产实现：把 AI 动作编排引擎接到 MultiFunPlayer 的
/// 轴管线（<see cref="ScriptViewModel"/>）、输出目标（<see cref="OutputTargetViewModel"/>）、
/// 快捷键动作（<see cref="IShortcutActionRunner"/>）以及媒体事件总线上。
/// </summary>
internal sealed class AiControlHostBridge : IAiControlHost, IHandle<MediaPlayingChangedMessage>, IDisposable
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private const int PlayerPauseSuppressMs = 2000;

    private readonly ScriptViewModel _script;
    private readonly OutputTargetViewModel _outputTargets;
    private readonly PluginViewModel _pluginViewModel;
    private readonly IShortcutManager _shortcutManager;
    private readonly IShortcutActionRunner _actionRunner;
    private readonly IEventAggregator _eventAggregator;

    private IReadOnlyDictionary<DeviceAxis, double> _lastLiveFrame;
    private long _suppressPlaybackNoticeUntilTicks;

    public event Action UserPlaybackStarted;

    public AiControlHostBridge(
        ScriptViewModel script,
        OutputTargetViewModel outputTargets,
        PluginViewModel pluginViewModel,
        IShortcutManager shortcutManager,
        IShortcutActionRunner actionRunner,
        IEventAggregator eventAggregator)
    {
        _script = script;
        _outputTargets = outputTargets;
        _pluginViewModel = pluginViewModel;
        _shortcutManager = shortcutManager;
        _actionRunner = actionRunner;
        _eventAggregator = eventAggregator;
        _eventAggregator.Subscribe(this);
    }

    public void ApplyLiveValues(IReadOnlyDictionary<string, double> values)
    {
        if (values == null || values.Count == 0)
            return;

        var mapped = new Dictionary<DeviceAxis, double>();
        foreach (var (name, val) in values)
        {
            if (DeviceAxis.TryParse(name, out var axis) && double.IsFinite(val))
                mapped[axis] = Math.Clamp(val, 0, 1);
        }

        if (mapped.Count == 0)
            return;

        _lastLiveFrame = mapped;
        _script.SetOverrideLiveValues(mapped);
    }

    public bool IsLiveOverrideStillOwned()
        => _script.IsLiveOverrideReference(_lastLiveFrame);

    public void ReleaseLiveValues()
    {
        var owned = IsLiveOverrideStillOwned();
        _lastLiveFrame = null;
        if (owned)
            _script.SetOverrideLiveValues(null);
    }

    public IReadOnlyDictionary<string, double> GetCurrentAxisValues()
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var axis in DeviceAxis.All)
        {
            var value = _script.GetValue(axis);
            result[axis.Name] = double.IsFinite(value) ? value : axis.DefaultValue;
        }
        return result;
    }

    public IReadOnlyList<string> GetEnabledAxes()
        => DeviceAxis.All.Select(a => a.Name).ToList();

    public IReadOnlyList<AiPresetInfo> GetPresets()
    {
        var result = new List<AiPresetInfo>();
        foreach (var candidate in EnumeratePresetConfigPaths())
        {
            if (!File.Exists(candidate))
                continue;

            try
            {
                var root = JObject.Parse(File.ReadAllText(candidate));
                var presets = root["Presets"] as JArray;
                if (presets == null)
                    return result;

                for (var i = 0; i < presets.Count; i++)
                {
                    if (presets[i] is not JObject item)
                        continue;

                    var name = item.Value<string>("Name");
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    var loop = item.Value<bool?>("Loop") ?? true;
                    var axes = (item["Entries"] as JArray ?? [])
                        .OfType<JObject>()
                        .Select(e => e.Value<string>("Axis"))
                        .Where(a => !string.IsNullOrWhiteSpace(a))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    result.Add(new AiPresetInfo
                    {
                        Index = i,
                        Name = name,
                        Loop = loop,
                        Axes = axes,
                    });
                }

                return result;
            }
            catch (Exception e)
            {
                Logger.Warn(e, "读取 ScriptPreset 预设配置失败：{0}", candidate);
            }
        }

        return result;
    }

    public void PauseVideoIfPlaying()
    {
        if (!_script.IsPlaying)
            return;

        Interlocked.Exchange(ref _suppressPlaybackNoticeUntilTicks, Environment.TickCount64 + PlayerPauseSuppressMs);
        _eventAggregator.Publish(new MediaPlayPauseMessage(false));
    }

    public void StopConflictingPlugins()
    {
        TryInvokeAction("ScriptPreset::Stop");
        TryInvokeAction("AyvaRandom::Stop");
    }

    public bool TryPlayPresetByName(string name, out string error)
    {
        error = null;
        if (!HasAction("ScriptPreset::Preset::Play::ByName"))
        {
            error = "未检测到「脚本预设」插件（ScriptPreset::Preset::Play::ByName 未注册）。";
            return false;
        }

        var presets = GetPresets();
        var matched = presets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                   ?? presets.FirstOrDefault(p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
        if (presets.Count > 0 && matched == null)
        {
            error = $"找不到名为「{name}」的预设。可用预设：{string.Join("、", presets.Select(p => p.Name))}";
            return false;
        }

        _pluginViewModel?.ActivatePluginByFileName("ScriptPreset");
        _actionRunner.Invoke("ScriptPreset::Preset::Play::ByName", matched?.Name ?? name, invokeDirectly: false);
        return true;
    }

    public bool TryPlayPresetByIndex(int index, out string error)
    {
        error = null;
        if (!HasAction("ScriptPreset::Preset::Play::ByIndex"))
        {
            error = "未检测到「脚本预设」插件（ScriptPreset::Preset::Play::ByIndex 未注册）。";
            return false;
        }

        if (index < 0)
        {
            error = "预设序号不能小于 0。";
            return false;
        }

        _pluginViewModel?.ActivatePluginByFileName("ScriptPreset");
        _actionRunner.Invoke("ScriptPreset::Preset::Play::ByIndex", index, invokeDirectly: false);
        return true;
    }

    public void StopPreset() => TryInvokeAction("ScriptPreset::Stop");

    public bool TryControlAyvaRandom(string action, out string error)
    {
        error = null;
        var actionName = action switch
        {
            "start" => HasAction("AyvaRandom::Start") ? "AyvaRandom::Start" : "AyvaRandom::Toggle",
            "next" => "AyvaRandom::Next",
            "stop" => "AyvaRandom::Stop",
            _ => null,
        };

        if (actionName == null || !HasAction(actionName))
        {
            error = $"未检测到「Ayva 随机」插件或动作不可用（{actionName ?? action}）。";
            return false;
        }

        if (action is "start" or "next")
            _pluginViewModel?.ActivatePluginByFileName("AyvaRandom");

        _actionRunner.Invoke(actionName, invokeDirectly: false);
        return true;
    }

    public AiStatusSnapshot BuildHostStatusSnapshot()
    {
        var outputs = _outputTargets.Items
            .Select(t => new AiOutputTargetInfo
            {
                Identifier = t.Identifier,
                Name = t.Name,
                Status = t.Status.ToString(),
            })
            .ToList();

        var axes = DeviceAxis.All
            .Select(axis =>
            {
                var settings = _script.AxisSettings[axis];
                var value = _script.GetValue(axis);
                return new AiAxisStatusInfo
                {
                    Axis = axis.Name,
                    FriendlyName = axis.FriendlyName,
                    Value = Math.Round(double.IsFinite(value) ? value : axis.DefaultValue, 4),
                    SpeedLimitEnabled = settings.SpeedLimitEnabled,
                    SpeedLimit = settings.SpeedLimitUnitsPerSecond,
                    AutoHomeEnabled = settings.AutoHomeEnabled,
                };
            })
            .ToList();

        return new AiStatusSnapshot
        {
            ConnectedOutputCount = outputs.Count(o => o.Status.Equals("Connected", StringComparison.OrdinalIgnoreCase)),
            Outputs = outputs,
            Axes = axes,
            Media = new AiMediaStatusInfo
            {
                IsPlaying = _script.IsPlaying,
                MediaName = _script.MediaResource?.Name,
                PositionSeconds = Math.Round(_script.MediaPosition, 2),
                DurationSeconds = Math.Round(_script.MediaDuration, 2),
                PlaybackSpeed = Math.Round(_script.PlaybackSpeed, 3),
                IsOverrideActive = _script.IsOverrideActive,
                IsOverridePaused = _script.IsOverridePaused,
            },
        };
    }

    public void Handle(MediaPlayingChangedMessage message)
    {
        if (!message.IsPlaying)
            return;

        if (Environment.TickCount64 < Interlocked.Read(ref _suppressPlaybackNoticeUntilTicks))
            return;

        UserPlaybackStarted?.Invoke();
    }

    private bool HasAction(string actionName)
        => _shortcutManager.AvailableActions.Contains(actionName);

    private void TryInvokeAction(string actionName)
    {
        if (HasAction(actionName))
            _actionRunner.Invoke(actionName, invokeDirectly: false);
    }

    private static IEnumerable<string> EnumeratePresetConfigPaths()
    {
        yield return Path.Combine(Directory.GetCurrentDirectory(), "Plugins", "ScriptPreset.config.json");
        yield return Path.Combine(AppContext.BaseDirectory, "Plugins", "ScriptPreset.config.json");
    }

    public void Dispose()
    {
        _eventAggregator.Unsubscribe(this);
        ReleaseLiveValues();
    }
}
