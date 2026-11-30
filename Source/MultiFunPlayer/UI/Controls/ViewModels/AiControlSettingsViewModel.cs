using MaterialDesignThemes.Wpf;
using MultiFunPlayer.AiControl;
using MultiFunPlayer.Common;
using MultiFunPlayer.Settings;
using MultiFunPlayer.Shortcut;
using Newtonsoft.Json.Linq;
using NLog;
using Stylet;
using StyletIoC;
using System.Windows;

namespace MultiFunPlayer.UI.Controls.ViewModels;

/// <summary>
/// 「AI 控制」设置页与主界面实时状态同步模型：管理本地 HTTP / WebSocket API 与 Streamable HTTP MCP 服务器。
/// 参照 <see cref="ButtplugServerSettingsViewModel"/> 延迟创建服务器，避免构造期循环依赖。
/// </summary>
internal sealed class AiControlSettingsViewModel : Screen, IHandle<SettingsMessage>, IDisposable
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private readonly IContainer _container;
    private readonly IShortcutManager _shortcutManager;
    private readonly ISnackbarMessageQueue _snackbarMessageQueue;

    private AiControlHostBridge _hostBridge;
    private AiMotionOrchestrator _orchestrator;
    private AiControlServer _server;
    private AiOrchestratorStateSnapshot _state = new();
    private bool _loading;
    private bool _dirty;

    private AiControlServer EnsureServer()
    {
        if (_server != null)
            return _server;

        _hostBridge = new AiControlHostBridge(
            _container.Get<ScriptViewModel>(),
            _container.Get<OutputTargetViewModel>(),
            _container.Get<PluginViewModel>(),
            _shortcutManager,
            _container.Get<IShortcutActionRunner>(),
            _container.Get<IEventAggregator>());
        _orchestrator = new AiMotionOrchestrator(_hostBridge);
        _orchestrator.StateChanged += HandleOrchestratorSnapshot;
        _orchestrator.TelemetryTicked += HandleOrchestratorSnapshot;
        _server = new AiControlServer(_orchestrator);
        return _server;
    }

    public bool Enabled { get; set; } = false;
    public int Port { get; set; } = AiControlDefaults.DefaultPort;
    public bool AutoPauseVideoOnTakeover { get; set; } = true;

    public bool IsRunning => _server?.IsRunning ?? false;
    public bool IsMotionActive => _state.Active;
    public bool IsMotionPaused => _state.Active && _state.Paused;
    public bool HasMultipleStages => _state.Active && _state.StageCount > 1;
    public bool HasWaveMetrics => _state.Active && _state.Mode is "stroke" or "wave" or "routine";
    public bool HasStageDuration => _state.Active && _state.StageRemainingSeconds.HasValue;
    public int WebSocketClientCount => _server?.WebSocketClientCount ?? 0;
    public string BaseUrl => _server?.BaseUrl ?? $"http://127.0.0.1:{Port}";
    public string McpUrl => _server?.McpUrl ?? $"http://127.0.0.1:{Port}/mcp";
    public string WebSocketUrl => _server?.WebSocketUrl ?? $"ws://127.0.0.1:{Port}/ws";
    public string LastCommand => _server?.LastCommand;
    public string LastError => _server?.LastError;

    public string MotionSummary => _state.Summary ?? "待机";
    public string MotionDisplayName => string.IsNullOrWhiteSpace(_state.MotionDisplayName) ? "待机" : _state.MotionDisplayName;
    public string ModeDisplayName => _state.Mode switch
    {
        "stroke" => "行程",
        "wave" => "波形",
        "routine" => "编排",
        "pose" => "姿态",
        "preset" => "预设",
        "ayva_random" => "Ayva随机",
        _ => "待机",
    };

    public string BpmDisplay => $"{_state.Bpm:0} BPM";
    public double IntensityPercent => Math.Clamp(_state.Intensity * 100.0, 0, 100);
    public string IntensityDisplay => $"{IntensityPercent:0}%";

    public double StageProgressPercent
    {
        get
        {
            if (!_state.StageRemainingSeconds.HasValue)
                return 0;

            var total = _state.StageElapsedSeconds + _state.StageRemainingSeconds.Value;
            return total <= 1e-4 ? 0 : Math.Clamp(_state.StageElapsedSeconds / total * 100.0, 0, 100);
        }
    }

    public string StageProgressText
    {
        get
        {
            if (!_state.Active)
                return string.Empty;

            var parts = new List<string>();
            if (_state.StageCount > 1)
                parts.Add($"阶段 {_state.StageIndex}/{_state.StageCount}（{_state.StageName}）");
            if (_state.StageRemainingSeconds.HasValue)
                parts.Add($"剩 {_state.StageRemainingSeconds.Value:0}s");
            if (_state.TwistEnabled)
                parts.Add("含扭转");
            if (_state.Vibrate is > 0.01)
                parts.Add($"振动 {_state.Vibrate.Value * 100:0}%");
            return string.Join(" · ", parts);
        }
    }

    public string TitleBadgeText => !_state.Active
        ? string.Empty
        : _state.Paused
            ? $"AI 已暂停 · {MotionDisplayName}"
            : $"AI 控制中 · {MotionDisplayName}";

    public string StatusText
    {
        get
        {
            if (_server == null)
                return "未启动";
            if (_server.IsRunning)
            {
                var wsPart = WebSocketClientCount > 0 ? $"　WS：{WebSocketClientCount}" : string.Empty;
                var dirtyPart = _dirty ? "　⚠ 设置已改，点「重启」生效" : string.Empty;
                return $"运行中　{McpUrl}　{MotionSummary}{wsPart}{dirtyPart}";
            }
            return string.IsNullOrEmpty(_server.LastError) ? "未运行" : $"未运行（上次启动失败：{_server.LastError}）";
        }
    }

    public string CompactStatusText
    {
        get
        {
            if (_server == null || !_server.IsRunning)
                return string.IsNullOrEmpty(_server?.LastError) ? "未启动" : $"启动失败：{_server.LastError}";

            return _state.Active
                ? $"{MotionSummary}{(_dirty ? "　⚠ 需重启" : string.Empty)}"
                : $"{McpUrl}　待机{(_dirty ? "　⚠ 需重启" : string.Empty)}";
        }
    }

    public AiControlSettingsViewModel(
        IContainer container,
        IEventAggregator eventAggregator,
        IShortcutManager shortcutManager,
        ISnackbarMessageQueue snackbarMessageQueue)
    {
        DisplayName = "AI 控制";
        _container = container;
        _shortcutManager = shortcutManager;
        _snackbarMessageQueue = snackbarMessageQueue;

        eventAggregator.Subscribe(this);
        _shortcutManager.RegisterAction("AiControl::Stop", OnStopMotion);
        _shortcutManager.RegisterAction("AiControl::TogglePause", OnTogglePauseMotion);
    }

    public void OnEnabledChanged()
    {
        if (_loading)
            return;

        if (Enabled)
            Start();
        else
            Stop();
    }

    public void OnPortChanged() => MarkDirty();

    public void OnAutoPauseVideoOnTakeoverChanged()
    {
        if (_loading)
            return;

        _orchestrator?.Configure(BuildOptions());
    }

    public void OnStart() => Start();
    public void OnStop() => Stop();

    public void OnRestart()
    {
        Stop();
        Start();
    }

    public void OnTogglePauseMotion()
    {
        if (_orchestrator == null || !_state.Active)
            return;

        _orchestrator.SetPaused(!_state.Paused);
    }

    public void OnSkipNextStage()
    {
        if (_orchestrator == null || !HasMultipleStages)
            return;

        _orchestrator.AdjustMotion(new AiAdjustMotionRequest { SkipToNextStage = true });
    }

    public void OnStopMotion()
    {
        _server?.StopMotion();
        _state = _orchestrator?.GetStateSnapshot() ?? new AiOrchestratorStateSnapshot();
        RefreshStatus();
    }

    public void OnCopyMcpConfig()
    {
        var configJson = $$"""
            {
              "mcpServers": {
                "multifunplayer": {
                  "url": "{{McpUrl}}"
                }
              }
            }
            """;

        try
        {
            Clipboard.SetText(configJson);
            _snackbarMessageQueue.Enqueue("已复制 MCP 配置（Streamable HTTP）到剪贴板");
        }
        catch (Exception e)
        {
            Logger.Warn(e, "复制 MCP 配置到剪贴板失败");
        }
    }

    private void Start()
    {
        var server = EnsureServer();
        server.StatusChanged -= HandleServerStatusChanged;
        server.StatusChanged += HandleServerStatusChanged;
        server.Start(BuildOptions());
        _state = _orchestrator?.GetStateSnapshot() ?? new AiOrchestratorStateSnapshot();
        _dirty = false;
        RefreshStatus();
    }

    private void Stop()
    {
        _server?.Stop();
        _state = new AiOrchestratorStateSnapshot();
        _dirty = false;
        RefreshStatus();
    }

    private void MarkDirty()
    {
        if (_loading || !IsRunning || _dirty)
            return;

        _dirty = true;
        NotifyOfPropertyChange(nameof(StatusText));
        NotifyOfPropertyChange(nameof(CompactStatusText));
    }

    // 名字别叫 OnXxxChanged：Fody 会当成属性变更回调而报警告
    private void HandleServerStatusChanged() => Execute.OnUIThread(() =>
    {
        _state = _orchestrator?.GetStateSnapshot() ?? new AiOrchestratorStateSnapshot();
        RefreshStatus();
    });

    private void HandleOrchestratorSnapshot(AiOrchestratorStateSnapshot snapshot) => Execute.OnUIThread(() =>
    {
        _state = snapshot ?? new AiOrchestratorStateSnapshot();
        RefreshStatus();
    });

    private AiControlServerOptions BuildOptions() => new(
        Math.Clamp(Port, 1, 65535),
        AutoPauseVideoOnTakeover);

    private void RefreshStatus()
    {
        NotifyOfPropertyChange(nameof(IsRunning));
        NotifyOfPropertyChange(nameof(IsMotionActive));
        NotifyOfPropertyChange(nameof(IsMotionPaused));
        NotifyOfPropertyChange(nameof(HasMultipleStages));
        NotifyOfPropertyChange(nameof(HasWaveMetrics));
        NotifyOfPropertyChange(nameof(HasStageDuration));
        NotifyOfPropertyChange(nameof(WebSocketClientCount));
        NotifyOfPropertyChange(nameof(BaseUrl));
        NotifyOfPropertyChange(nameof(McpUrl));
        NotifyOfPropertyChange(nameof(WebSocketUrl));
        NotifyOfPropertyChange(nameof(LastCommand));
        NotifyOfPropertyChange(nameof(LastError));
        NotifyOfPropertyChange(nameof(MotionSummary));
        NotifyOfPropertyChange(nameof(MotionDisplayName));
        NotifyOfPropertyChange(nameof(ModeDisplayName));
        NotifyOfPropertyChange(nameof(BpmDisplay));
        NotifyOfPropertyChange(nameof(IntensityPercent));
        NotifyOfPropertyChange(nameof(IntensityDisplay));
        NotifyOfPropertyChange(nameof(StageProgressPercent));
        NotifyOfPropertyChange(nameof(StageProgressText));
        NotifyOfPropertyChange(nameof(TitleBadgeText));
        NotifyOfPropertyChange(nameof(StatusText));
        NotifyOfPropertyChange(nameof(CompactStatusText));
    }

    public void Handle(SettingsMessage message)
    {
        var settings = message.Settings;

        if (message.Action == SettingsAction.Saving)
        {
            settings["AiControlServer"] = new JObject
            {
                [nameof(Enabled)] = Enabled,
                [nameof(Port)] = Port,
                [nameof(AutoPauseVideoOnTakeover)] = AutoPauseVideoOnTakeover,
            };
        }
        else if (message.Action == SettingsAction.Loading)
        {
            _loading = true;
            try
            {
                if (settings.TryGetObject(out var server, "AiControlServer"))
                {
                    if (server.TryGetValue<bool>(nameof(Enabled), out var enabled))
                        Enabled = enabled;
                    if (server.TryGetValue<int>(nameof(Port), out var port))
                        Port = port;
                    if (server.TryGetValue<bool>(nameof(AutoPauseVideoOnTakeover), out var autoPause))
                        AutoPauseVideoOnTakeover = autoPause;
                }
            }
            finally
            {
                _loading = false;
            }

            if (Enabled)
                Start();
        }
    }

    protected override void OnDeactivate() => Logger.Debug("AI 控制设置页隐藏（服务器保持运行）");

    public void Dispose()
    {
        try { _shortcutManager.UnregisterAction("AiControl::Stop"); } catch { }
        try { _shortcutManager.UnregisterAction("AiControl::TogglePause"); } catch { }
        if (_orchestrator != null)
        {
            _orchestrator.StateChanged -= HandleOrchestratorSnapshot;
            _orchestrator.TelemetryTicked -= HandleOrchestratorSnapshot;
        }
        _server?.Dispose();
        _orchestrator?.Dispose();
        _hostBridge?.Dispose();
    }
}
