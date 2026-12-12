using MultiFunPlayer.Common;
using MultiFunPlayer.Settings;
using MultiFunPlayer.TCodeServer;
using Newtonsoft.Json.Linq;
using NLog;
using Stylet;
using StyletIoC;

namespace MultiFunPlayer.UI.Controls.ViewModels;

/// <summary>
/// 「TCode UDP 接收服务」设置与状态模型：
/// 监听本地 UDP（默认 127.0.0.1:7777），直接接收 CubiLink、OFS、VAM 等发来的多轴 TCode（L0/L1/L2/R0/R1/R2），
/// 经 MultiFunPlayer 轴管线统一限位/限速后输出到真实设备或内置 3D 模拟器。
/// </summary>
internal sealed class TCodeUdpServerSettingsViewModel : Screen, IHandle<SettingsMessage>, IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly IContainer _container;
    private TCodeUdpServer _server;
    private bool _loading;
    private bool _syncingAxes;
    private bool _dirty;
    private bool _disposed;

    public List<TCodeUdpAxisOption> AxisOptions { get; } = [];

    private TCodeUdpServer EnsureServer()
    {
        if (_server != null)
            return _server;

        _server = new TCodeUdpServer(new TCodeUdpDeviceBridge(_container.Get<ScriptViewModel>()));
        _server.StatusChanged += HandleServerStatusChanged;
        return _server;
    }

    public bool Enabled { get; set; } = false;
    public int Port { get; set; } = TCodeUdpServerOptions.DefaultPort;
    public bool AutoTakeover { get; set; } = true;
    public int IdleRestoreSeconds { get; set; } = 3;
    public int DefaultTransitionMs { get; set; } = 20;

    public bool IsRunning => _server?.IsRunning ?? false;
    public bool HasTakenOverAxes => _server?.HasTakenOverAxes ?? false;
    public bool HasRecentTraffic => _server?.HasRecentTraffic ?? false;
    public bool IsActiveReceiving => HasTakenOverAxes || HasRecentTraffic;
    public string ListenAddress => _server?.ListenAddress ?? $"udp://127.0.0.1:{Port}";
    public string LastCommand => string.IsNullOrWhiteSpace(_server?.LastCommand) ? "等待外部 UDP TCode 数据…" : _server.LastCommand;
    public string LastRemote => string.IsNullOrWhiteSpace(_server?.LastRemote) ? "—" : _server.LastRemote;
    public string LastError => _server?.LastError;
    public bool HasError => !string.IsNullOrWhiteSpace(LastError);
    public string RateText => $"{(_server?.PacketsPerSecond ?? 0):0} Hz";
    public long TotalPackets => _server?.TotalPackets ?? 0;

    public string ActiveAxesText
    {
        get
        {
            var active = _server?.ActiveAxisNames;
            if (active == null || active.Count == 0)
                return "无";
            return string.Join("、", active);
        }
    }

    public string StatusText
    {
        get
        {
            if (_server == null || !IsRunning)
                return string.IsNullOrWhiteSpace(LastError) ? "未启动" : $"启动失败：{LastError}";

            if (_dirty)
                return $"运行中 {ListenAddress} ⚠ 端口已改，点「重启」生效";

            if (HasTakenOverAxes || HasRecentTraffic)
                return $"接收中 {ListenAddress} · {RateText} · 轴：{ActiveAxesText}";

            return $"监听中 {ListenAddress}";
        }
    }

    public TCodeUdpServerSettingsViewModel(IContainer container, IEventAggregator eventAggregator)
    {
        _container = container;
        RebuildAxisOptions(DeviceAxis.All.Select(a => a.Name));
        eventAggregator.Subscribe(this);
    }

    public void OnEnabledChanged()
    {
        if (_loading)
            return;

        if (Enabled)
            StartServer();
        else
            StopServer();
    }

    // 修改端口需重启监听；其余参数（允许轴、自动接管、空闲恢复、默认过渡时长）均即时热更新
    public void OnPortChanged()
    {
        if (_loading || !IsRunning)
            return;

        _dirty = true;
        RefreshStatus();
    }

    public void OnAutoTakeoverChanged() => ApplyHotUpdate();
    public void OnIdleRestoreSecondsChanged() => ApplyHotUpdate();
    public void OnDefaultTransitionMsChanged() => ApplyHotUpdate();

    public void OnRestart()
    {
        _dirty = false;
        if (!Enabled)
        {
            Enabled = true;
            return;
        }

        StopServer();
        StartServer();
    }

    public void OnReleaseControl()
    {
        _server?.ReleaseControl();
        RefreshStatus();
    }

    public void OnSelectAllAxes()
    {
        _syncingAxes = true;
        foreach (var opt in AxisOptions)
            opt.IsSelected = true;
        _syncingAxes = false;
        ApplyHotUpdate();
    }

    private void StartServer()
    {
        _dirty = false;
        EnsureServer().Start(BuildOptions());
        RefreshStatus();
    }

    private void StopServer()
    {
        _dirty = false;
        _server?.Stop();
        RefreshStatus();
    }

    private void ApplyHotUpdate()
    {
        if (_loading || !IsRunning)
            return;

        _server?.UpdateOptions(BuildOptions());
        RefreshStatus();
    }

    private TCodeUdpServerOptions BuildOptions() => new()
    {
        Port = Math.Clamp(Port, 1, 65535),
        AllowedAxes = AxisOptions.Where(a => a.IsSelected).Select(a => a.AxisName).ToList(),
        AutoTakeover = AutoTakeover,
        IdleRestoreSeconds = Math.Clamp(IdleRestoreSeconds, 0, 60),
        DefaultTransitionMs = Math.Clamp(DefaultTransitionMs, 0, 200),
    };

    private void HandleServerStatusChanged()
    {
        if (_disposed)
            return;

        Execute.PostToUIThread(() =>
        {
            if (!_disposed)
                RefreshStatus();
        });
    }

    private void RefreshStatus()
    {
        NotifyOfPropertyChange(nameof(IsRunning));
        NotifyOfPropertyChange(nameof(HasTakenOverAxes));
        NotifyOfPropertyChange(nameof(HasRecentTraffic));
        NotifyOfPropertyChange(nameof(IsActiveReceiving));
        NotifyOfPropertyChange(nameof(ListenAddress));
        NotifyOfPropertyChange(nameof(LastCommand));
        NotifyOfPropertyChange(nameof(LastRemote));
        NotifyOfPropertyChange(nameof(LastError));
        NotifyOfPropertyChange(nameof(HasError));
        NotifyOfPropertyChange(nameof(RateText));
        NotifyOfPropertyChange(nameof(TotalPackets));
        NotifyOfPropertyChange(nameof(ActiveAxesText));
        NotifyOfPropertyChange(nameof(StatusText));
    }

    private void RebuildAxisOptions(IEnumerable<string> selectedNames)
    {
        var selected = new HashSet<string>(selectedNames ?? [], StringComparer.OrdinalIgnoreCase);

        foreach (var existing in AxisOptions)
            existing.SelectionChanged -= HandleAxisSelectionChanged;
        AxisOptions.Clear();

        foreach (var axis in DeviceAxis.All)
        {
            var opt = new TCodeUdpAxisOption(axis.Name, FormatAxisLabel(axis.Name), selected.Contains(axis.Name));
            opt.SelectionChanged += HandleAxisSelectionChanged;
            AxisOptions.Add(opt);
        }
    }

    private void HandleAxisSelectionChanged()
    {
        if (_syncingAxes)
            return;

        ApplyHotUpdate();
    }

    private static string FormatAxisLabel(string axisName) => axisName.ToUpperInvariant() switch
    {
        "L0" => "L0 上下",
        "L1" => "L1 前后",
        "L2" => "L2 左右",
        "R0" => "R0 扭转",
        "R1" => "R1 翻滚",
        "R2" => "R2 俯仰",
        "V0" => "V0 振动",
        "A0" => "A0 气阀",
        "A1" => "A1 吸力",
        _ => axisName,
    };

    public void Handle(SettingsMessage message)
    {
        const string key = "TCodeUdpServer";
        if (message.Action == SettingsAction.Saving)
        {
            message.Settings[key] = new JObject
            {
                [nameof(Enabled)] = Enabled,
                [nameof(Port)] = Port,
                [nameof(AutoTakeover)] = AutoTakeover,
                [nameof(IdleRestoreSeconds)] = IdleRestoreSeconds,
                [nameof(DefaultTransitionMs)] = DefaultTransitionMs,
                ["AllowedAxes"] = new JArray(AxisOptions.Where(a => a.IsSelected).Select(a => a.AxisName)),
            };
        }
        else if (message.Action == SettingsAction.Loading)
        {
            if (message.Settings[key] is not JObject obj)
                return;

            _loading = true;
            try
            {
                if (obj.TryGetValue(nameof(Port), out var portTok))
                    Port = Math.Clamp(portTok.Value<int>(), 1, 65535);
                if (obj.TryGetValue(nameof(AutoTakeover), out var takeoverTok))
                    AutoTakeover = takeoverTok.Value<bool>();
                if (obj.TryGetValue(nameof(IdleRestoreSeconds), out var idleTok))
                    IdleRestoreSeconds = Math.Clamp(idleTok.Value<int>(), 0, 60);
                if (obj.TryGetValue(nameof(DefaultTransitionMs), out var durTok))
                    DefaultTransitionMs = Math.Clamp(durTok.Value<int>(), 0, 200);
                if (obj["AllowedAxes"] is JArray axesArr && axesArr.Count > 0)
                    RebuildAxisOptions(axesArr.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)));
                if (obj.TryGetValue(nameof(Enabled), out var enabledTok))
                    Enabled = enabledTok.Value<bool>();
            }
            catch (Exception e)
            {
                Logger.Warn(e, "加载 TCode UDP 接收服务配置失败");
            }
            finally
            {
                _loading = false;
            }

            if (Enabled)
                StartServer();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_server != null)
        {
            _server.StatusChanged -= HandleServerStatusChanged;
            _server.Dispose();
            _server = null;
        }
    }
}

internal sealed class TCodeUdpAxisOption : PropertyChangedBase
{
    public string AxisName { get; }
    public string Label { get; }
    public bool IsSelected { get; set; }

    public event Action SelectionChanged;

    public TCodeUdpAxisOption(string axisName, string label, bool isSelected)
    {
        AxisName = axisName;
        Label = label;
        IsSelected = isSelected;
    }

    public void OnIsSelectedChanged() => SelectionChanged?.Invoke();
}
