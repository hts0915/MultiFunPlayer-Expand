using MaterialDesignThemes.Wpf;
using MultiFunPlayer.Common;
using MultiFunPlayer.OutputTarget;
using MultiFunPlayer.ScreenRecognition;
using MultiFunPlayer.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using Stylet;
using StyletIoC;
using System.IO;
using System.Windows;
using System.Windows.Media;
using MultiFunPlayer.UI.Controls.Views;

namespace MultiFunPlayer.UI.Controls.ViewModels;

/// <summary>
/// 左侧栏「3D 模拟器」内置面板视图模型：
/// 驱动 WebView2 + Three.js（osr-emu）实时渲染 SR6 / OSR2+ / SSR1 机械模型，
/// 并与「虚拟设备」输出目标（<see cref="OsrSimulatorBus"/>）及主轴管线无缝衔接。
/// </summary>
internal sealed class OsrSimulatorViewModel : Screen, IHandle<SettingsMessage>, IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private static readonly Brush ConnectedBrush = CreateFrozenBrush(0x2E, 0x7D, 0x32);
    private static readonly Brush PreviewBrush = CreateFrozenBrush(0x19, 0x76, 0xD2);
    private static readonly Brush IdleBrush = CreateFrozenBrush(0x75, 0x75, 0x75);

    private readonly IContainer _container;
    private readonly OsrSimulatorBus _bus;
    private Window _popupWindow;
    private readonly Dictionary<string, double> _screenAxes = new(StringComparer.OrdinalIgnoreCase);
    private long _screenUpdated;
    private string _screenLabel;
    private bool _screenArmed;
    private double? _recognitionX;
    internal bool IsScreenWindowOpen => _popupWindow != null;
    internal void SetRecognitionX(double? x) => _recognitionX = x;
    private bool _lastVirtualConnected;
    private bool _loading;
    private bool _disposed;

    public IReadOnlyList<SimulatorChoiceItem> ModelChoices { get; } =
    [
        new("SR6", "SR6（六轴完整机械）"),
        new("SLEEVE", "简约套筒（OFS_Simulator3D 同款）"),
        new("OSR2", "OSR2+（四轴机械）"),
        new("SSR1", "SSR1（单轴滑轨）"),
    ];

    public string SelectedModel { get; set; } = "SR6";
    public bool DarkStage { get; set; } = true;

    /// <summary>未连接虚拟设备时，是否依然直接跟随主轴实时预览（默认开启，开页即可看动效）。</summary>
    public bool PreviewWhenDisconnected { get; set; } = true;

    public bool IsVirtualDeviceConnected => _bus.IsVirtualDeviceConnected;
    public string VirtualToggleButtonText => IsVirtualDeviceConnected ? "断开虚拟设备" : "连接虚拟设备";
    public PackIconKind VirtualToggleIconKind => IsVirtualDeviceConnected ? PackIconKind.Stop : PackIconKind.Play;

    public string StatusBadgeText => IsVirtualDeviceConnected
        ? "虚拟设备已连接"
        : (PreviewWhenDisconnected ? "主轴实时预览" : "未连接");

    public Brush StatusBadgeBrush => IsVirtualDeviceConnected
        ? ConnectedBrush
        : (PreviewWhenDisconnected ? PreviewBrush : IdleBrush);

    public string TabStatusContent => IsVirtualDeviceConnected ? "已连接" : string.Empty;
    public Brush TabStatusForeground => IsVirtualDeviceConnected ? ConnectedBrush : IdleBrush;

    public string LastTCodePreview { get; private set; } = "等待输入…";
    public string RateText { get; private set; } = "0 Hz";
    public string InitError { get; private set; }
    public bool HasInitError => !string.IsNullOrWhiteSpace(InitError);
    public bool IsWebViewReady { get; private set; }

    public event Action<string> WebMessageRequested;

    public OsrSimulatorViewModel(IContainer container, OsrSimulatorBus bus, IEventAggregator eventAggregator)
    {
        _container = container;
        _bus = bus;
        _lastVirtualConnected = _bus.IsVirtualDeviceConnected;
        _bus.ConnectionStateChanged += HandleBusConnectionStateChanged;
        eventAggregator.Subscribe(this);
    }

    public static string ResolveSimulatorAssetsDirectory()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", "Simulator"),
            Path.Combine(Environment.CurrentDirectory, "Assets", "Simulator"),
        };

        return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
    }

    public void OnSelectedModelChanged()
    {
        if (!_loading && IsWebViewReady)
            SendModelToWeb();
    }

    public void OnDarkStageChanged()
    {
        if (!_loading && IsWebViewReady)
            SendThemeToWeb();
    }

    public void OnPreviewWhenDisconnectedChanged()
    {
        NotifyStatusProperties();
        if (IsWebViewReady)
            SendStatusToWeb();
    }

    public async void OnToggleVirtualDevice()
    {
        try
        {
            var outputTargets = _container.Get<OutputTargetViewModel>();
            // 注意：项目启用了 ConfigureAwait.Fody，必须显式 ConfigureAwait(true) 回到 WPF STA 主线程操作弹窗
            await outputTargets.EnsureAndToggleVirtualTargetAsync().ConfigureAwait(true);
            SyncPopupWithConnectionState();
        }
        catch (Exception e)
        {
            Logger.Warn(e, "一键切换虚拟设备失败");
        }
    }

    private void SyncPopupWithConnectionState()
    {
        var connected = IsVirtualDeviceConnected;
        if (connected == _lastVirtualConnected)
            return;

        _lastVirtualConnected = connected;
        if (connected)
            ShowPopupWindow();
        else
            ClosePopupWindow();
    }

    private void ShowPopupWindow()
    {
        if (_disposed)
            return;

        if (_popupWindow != null)
        {
            if (_popupWindow.WindowState == WindowState.Minimized)
                _popupWindow.WindowState = WindowState.Normal;
            _popupWindow.Activate();
            return;
        }

        try
        {
            IsWebViewReady = false;
            InitError = null;
            var simView = new OsrSimulatorView { DataContext = this };
            Stylet.Xaml.View.SetActionTarget(simView, this);

            var win = new Window
            {
                Title = "3D 虚拟设备模拟器",
                Width = 480,
                Height = 620,
                MinWidth = 380,
                MinHeight = 460,
                Topmost = true,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = simView,
            };
            if (_recognitionX.HasValue)
            {
                // Choose the farther edge once. Never fight manual window placement.
                var area = SystemParameters.WorkArea;
                var dpi = VisualTreeHelper.GetDpi(Application.Current.MainWindow);
                var preferLeft = _recognitionX.Value / dpi.DpiScaleX > area.Left + area.Width / 2;
                win.WindowStartupLocation = WindowStartupLocation.Manual;
                win.Left = preferLeft ? area.Left + 12 : Math.Max(area.Left, area.Right - win.Width - 12);
                win.Top = Math.Max(area.Top, area.Top + (area.Height - win.Height) / 2);
            }
            win.Closed += (_, _) =>
            {
                simView.DataContext = null;
                simView.DisposeWebView();
                var closedByUser = ReferenceEquals(_popupWindow, win);
                if (closedByUser)
                {
                    _popupWindow = null;
                    ClearScreenPreview();
                    if (!_disposed && IsVirtualDeviceConnected)
                        _ = DisconnectVirtualOnPopupClosedAsync();
                }
            };

            _popupWindow = win;
            win.Show();
        }
        catch (Exception e)
        {
            Logger.Warn(e, "弹出 3D 模拟器独立窗口失败");
        }
    }

    private async Task DisconnectVirtualOnPopupClosedAsync()
    {
        try
        {
            var outputTargets = _container.Get<OutputTargetViewModel>();
            await outputTargets.DisconnectVirtualTargetsAsync().ConfigureAwait(true);
        }
        catch (Exception e)
        {
            Logger.Warn(e, "关闭独立 3D 模拟器窗口后断开虚拟设备失败");
        }
    }

    private void ClosePopupWindow()
    {
        if (_popupWindow == null)
            return;

        var win = _popupWindow;
        _popupWindow = null;
        ClearScreenPreview();
        try { win.Close(); } catch { }
    }

    // Opening the 3D monitor does not connect, switch or arm any output.
    internal void ShowScreenPreview()
    {
        var previous = _recognitionX;
        _recognitionX ??= 0;
        try { ShowPopupWindow(); }
        finally { _recognitionX = previous; }
    }

    internal void ClearScreenPreview()
    {
        _screenUpdated = 0;
        _screenLabel = null;
        _screenAxes.Clear();
        _screenArmed = false;
    }

    internal void UpdateScreenPreview(ScriptViewModel script, FollowMapper mapper,
        FollowOptions options, AbstractOutputTarget route, long now)
    {
        if (_popupWindow == null || _disposed) return;
        // With an armed virtual-only connection, use the packets actually sent
        // by VirtualOutputTarget. A physical route takes precedence over it.
        if (mapper.Armed && route == null && _bus.IsVirtualDeviceConnected)
        {
            ClearScreenPreview();
            _screenArmed = true;
            return;
        }
        var dt = _screenUpdated == 0 ? .016 : (now - _screenUpdated) / 1000.0;
        if (_screenArmed != mapper.Armed) _screenAxes.Clear();
        _screenUpdated = now;
        _screenArmed = mapper.Armed;
        var state = !mapper.Visible ? "等待定位" : options.Six
            ? mapper.Ready ? "骨盆六轴" : "骨盆定位中"
            : options.Skeleton
            ? mapper.Ready ? "骨架跟踪" : "骨架定位中"
            : options.Duo
            ? mapper.Calibration.Calibrated ? "双人跟踪" : "双人校准中"
            : mapper.Anchored ? "参照估算" : mapper.Estimated ? "短时跟踪" : "跟踪中";
        _screenLabel = mapper.Armed ? $"输出指令 · {route?.Identifier ?? "主轴"} · {state}" : $"识别试演 · 未输出 · {state}";
        foreach (var name in FollowOptions.AxisNames)
        {
            var current = _screenAxes.GetValueOrDefault(name, .5);
            if (!DeviceAxis.TryParse(name, out var axis))
            {
                _screenAxes[name] = .5;
                continue;
            }
            if (mapper.Armed)
            {
                // Script values already include soft start, smart limits and
                // speed limiting. Map them through the selected output range.
                var raw = script.GetValue(axis);
                if (!double.IsFinite(raw)) raw = axis.DefaultValue;
                if (route != null && route.AxisSettings.TryGetValue(axis, out var range))
                    raw = range.Enabled ? MathUtils.Lerp(range.Minimum, range.Maximum, raw) : current;
                _screenAxes[name] = Math.Clamp(raw, 0, 1);
            }
            else
            {
                // Isolated rehearsal never writes to ScriptViewModel or the output bus.
                double? offset = options.Enabled(name) ? mapper.Offset(name) : null;
                var target = offset == null ? .5 : mapper.Visible ? .5 + offset.Value : current;
                var value = FollowFrame.Approach(current, target, dt);
                if (script.AxisSettings.TryGetValue(axis, out var settings) && settings.SpeedLimitEnabled)
                {
                    var max = Math.Max(0, settings.SpeedLimitUnitsPerSecond) * Math.Clamp(dt, 0, .025);
                    value = current + Math.Clamp(value - current, -max, max);
                }
                _screenAxes[name] = value;
            }
        }
    }

    public void OnCameraIso() => SendCameraPreset("iso");
    public void OnCameraFront() => SendCameraPreset("front");
    public void OnCameraBack() => SendCameraPreset("back");
    public void OnCameraLeft() => SendCameraPreset("left");
    public void OnCameraRight() => SendCameraPreset("right");
    public void OnCameraTop() => SendCameraPreset("top");
    public void OnCameraBottom() => SendCameraPreset("bottom");
    public void OnCameraReset() => SendCameraPreset("reset");
    public void OnToggleStageTheme() => DarkStage = !DarkStage;

    internal void NotifyWebViewReady()
    {
        IsWebViewReady = true;
        InitError = null;
        SendThemeToWeb();
        SendModelToWeb();
        SendStatusToWeb();
        PushCurrentFrameToWeb();
    }

    internal void NotifyWebViewError(string error)
    {
        InitError = error;
    }

    /// <summary>由视图在可见状态下按 ~60fps 定时拉取并推送给 WebView2，切走标签页后自动停推。</summary>
    internal void PushCurrentFrameToWeb()
    {
        if (!IsWebViewReady || _disposed)
            return;

        if (_screenLabel != null && Environment.TickCount64 - _screenUpdated <= 150)
        {
            LastTCodePreview = _screenLabel;
            RateText = "60 Hz";
            WebMessageRequested?.Invoke(JsonConvert.SerializeObject(new
            {
                type = "frame", source = _screenArmed ? "virtual" : "preview",
                statusText = _screenLabel, intervalMs = 16, values = _screenAxes
            }));
            return;
        }

        if (_bus.IsVirtualDeviceConnected)
        {
            var snap = _bus.GetLatestSnapshot();
            LastTCodePreview = string.IsNullOrWhiteSpace(snap.LastTCodeCommand) ? "虚拟设备已连接（待机）" : snap.LastTCodeCommand;
            RateText = $"{snap.PacketsPerSecond:0} Hz";

            var payload = JsonConvert.SerializeObject(new
            {
                type = "frame",
                source = "virtual",
                statusText = (_screenArmed ? "屏幕跟随 · 虚拟设备" : "虚拟设备") + $" · {snap.PacketsPerSecond:0}Hz",
                tcode = snap.LastTCodeCommand,
                intervalMs = snap.IntervalMs,
                values = snap.AxisValues,
            });
            WebMessageRequested?.Invoke(payload);
            return;
        }

        if (!PreviewWhenDisconnected)
        {
            LastTCodePreview = "未连接（点击上方「连接虚拟设备」或开启主轴预览）";
            RateText = "0 Hz";
            SendStatusToWeb();
            return;
        }

        var script = _container.Get<ScriptViewModel>();
        var values = new Dictionary<string, double>(6, StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>(6);
        foreach (var name in new[] { "L0", "L1", "L2", "R0", "R1", "R2" })
        {
            var val = 0.5;
            if (DeviceAxis.TryParse(name, out var axis))
            {
                var raw = script.GetValue(axis);
                if (double.IsFinite(raw))
                    val = Math.Clamp(raw, 0, 1);
            }
            values[name] = val;
            parts.Add($"{name}{(int)Math.Round(val * 9999):D4}");
        }

        LastTCodePreview = string.Join(' ', parts) + "（主轴预览）";
        RateText = "60 Hz";

        var previewPayload = JsonConvert.SerializeObject(new
        {
            type = "frame",
            source = "preview",
            statusText = "主轴实时预览",
            intervalMs = 16,
            values,
        });
        WebMessageRequested?.Invoke(previewPayload);
    }

    private void HandleBusConnectionStateChanged()
    {
        if (_disposed)
            return;

        Execute.PostToUIThread(() =>
        {
            if (_disposed)
                return;

            NotifyStatusProperties();
            SyncPopupWithConnectionState();
            if (IsWebViewReady)
                SendStatusToWeb();
        });
    }

    private void NotifyStatusProperties()
    {
        NotifyOfPropertyChange(nameof(IsVirtualDeviceConnected));
        NotifyOfPropertyChange(nameof(VirtualToggleButtonText));
        NotifyOfPropertyChange(nameof(VirtualToggleIconKind));
        NotifyOfPropertyChange(nameof(StatusBadgeText));
        NotifyOfPropertyChange(nameof(StatusBadgeBrush));
        NotifyOfPropertyChange(nameof(TabStatusContent));
        NotifyOfPropertyChange(nameof(TabStatusForeground));
    }

    private void SendModelToWeb()
        => WebMessageRequested?.Invoke(JsonConvert.SerializeObject(new { type = "model", model = SelectedModel }));

    private void SendThemeToWeb()
        => WebMessageRequested?.Invoke(JsonConvert.SerializeObject(new { type = "theme", dark = DarkStage }));

    private void SendCameraPreset(string preset)
    {
        if (IsWebViewReady)
            WebMessageRequested?.Invoke(JsonConvert.SerializeObject(new { type = "camera", preset }));
    }

    private void SendStatusToWeb()
    {
        var source = IsVirtualDeviceConnected ? "virtual" : (PreviewWhenDisconnected ? "preview" : "idle");
        WebMessageRequested?.Invoke(JsonConvert.SerializeObject(new
        {
            type = "status",
            source,
            statusText = StatusBadgeText,
        }));
    }

    public void Handle(SettingsMessage message)
    {
        const string key = "OsrSimulator";
        if (message.Action == SettingsAction.Saving)
        {
            message.Settings[key] = new JObject
            {
                [nameof(SelectedModel)] = SelectedModel ?? "SR6",
                [nameof(DarkStage)] = DarkStage,
                [nameof(PreviewWhenDisconnected)] = PreviewWhenDisconnected,
            };
        }
        else if (message.Action == SettingsAction.Loading)
        {
            if (message.Settings[key] is not JObject obj)
                return;

            _loading = true;
            try
            {
                var model = obj.Value<string>(nameof(SelectedModel));
                if (!string.IsNullOrWhiteSpace(model))
                    SelectedModel = model;
                if (obj.TryGetValue(nameof(DarkStage), out var darkTok))
                    DarkStage = darkTok.Value<bool>();
                if (obj.TryGetValue(nameof(PreviewWhenDisconnected), out var previewTok))
                    PreviewWhenDisconnected = previewTok.Value<bool>();
            }
            catch (Exception e)
            {
                Logger.Warn(e, "加载 3D 模拟器设置失败");
            }
            finally
            {
                _loading = false;
            }
        }
    }

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ClosePopupWindow();
        _bus.ConnectionStateChanged -= HandleBusConnectionStateChanged;
    }
}

internal sealed record SimulatorChoiceItem(string Key, string Label);
