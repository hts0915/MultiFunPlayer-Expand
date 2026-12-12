using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MultiFunPlayer.UI.Controls.ViewModels;
using Newtonsoft.Json.Linq;
using NLog;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace MultiFunPlayer.UI.Controls.Views;

internal partial class OsrSimulatorView : UserControl
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    public static readonly DependencyProperty StatusContentProperty =
        DependencyProperty.Register(nameof(StatusContent), typeof(object),
            typeof(OsrSimulatorView), new FrameworkPropertyMetadata(null));

    public object StatusContent
    {
        get => GetValue(StatusContentProperty);
        set => SetValue(StatusContentProperty, value);
    }

    public static readonly DependencyProperty StatusForegroundProperty =
        DependencyProperty.Register(nameof(StatusForeground), typeof(Brush),
            typeof(OsrSimulatorView), new FrameworkPropertyMetadata(SystemColors.ControlTextBrush));

    public Brush StatusForeground
    {
        get => (Brush)GetValue(StatusForegroundProperty);
        set => SetValue(StatusForegroundProperty, value);
    }

    private static Task<CoreWebView2Environment> _sharedEnvTask;
    private readonly DispatcherTimer _frameTimer;
    private WebView2 _webView;
    private OsrSimulatorViewModel _boundVm;
    private bool _initStarted;
    private bool _coreReady;

    public OsrSimulatorView()
    {
        InitializeComponent();

        SetBinding(StatusContentProperty, new Binding("TabStatusContent") { Mode = BindingMode.OneWay });
        SetBinding(StatusForegroundProperty, new Binding("TabStatusForeground") { Mode = BindingMode.OneWay });

        _frameTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _frameTimer.Tick += HandleFrameTick;

        DataContextChanged += HandleDataContextChanged;
        IsVisibleChanged += HandleIsVisibleChanged;
        Unloaded += HandleUnloaded;
        DialogHelper.DialogOpenChanged += HandleDialogOpenChanged;
    }

    private void HandleDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm != null)
            _boundVm.WebMessageRequested -= HandleWebMessageRequested;

        _boundVm = DataContext as OsrSimulatorViewModel;
        if (_boundVm != null)
            _boundVm.WebMessageRequested += HandleWebMessageRequested;
    }

    private void HandleIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateWebViewVisibility();

        if (IsVisible)
        {
            if (!_initStarted)
                _ = InitializeWebViewAsync();
            else if (_coreReady && !_frameTimer.IsEnabled)
                _frameTimer.Start();
        }
        else
        {
            if (_frameTimer.IsEnabled)
                _frameTimer.Stop();
        }
    }

    private void HandleDialogOpenChanged(bool anyOpen)
        => Dispatcher.BeginInvoke(UpdateWebViewVisibility);

    private void UpdateWebViewVisibility()
    {
        if (_webView == null)
            return;

        // 仅主窗口内的内嵌视图受主窗口模态弹窗遮挡影响；独立弹出的 3D 模拟器窗口保持正常显示
        var isInMainWindow = Application.Current?.MainWindow is { } mainWin
            && ReferenceEquals(Window.GetWindow(this), mainWin);
        var hideForDialog = isInMainWindow && DialogHelper.IsAnyDialogOpen;

        _webView.Visibility = IsVisible && !hideForDialog
            ? Visibility.Visible
            : Visibility.Hidden;
    }

    private void HandleUnloaded(object sender, RoutedEventArgs e)
    {
        if (_frameTimer.IsEnabled)
            _frameTimer.Stop();
    }

    public void DisposeWebView()
    {
        if (_frameTimer.IsEnabled)
            _frameTimer.Stop();
        DialogHelper.DialogOpenChanged -= HandleDialogOpenChanged;
        if (_boundVm != null)
        {
            _boundVm.WebMessageRequested -= HandleWebMessageRequested;
            _boundVm = null;
        }
        if (_webView != null)
        {
            try
            {
                if (_webView.CoreWebView2 != null)
                    _webView.CoreWebView2.WebMessageReceived -= HandleCoreWebMessageReceived;
                WebViewHost.Children.Remove(_webView);
                _webView.Dispose();
            }
            catch { }
            _webView = null;
            _coreReady = false;
            _initStarted = false;
        }
    }

    private async Task InitializeWebViewAsync()
    {
        _initStarted = true;

        try
        {
            var assetsDir = OsrSimulatorViewModel.ResolveSimulatorAssetsDirectory();
            var indexPath = Path.Combine(assetsDir, "index.html");
            if (!File.Exists(indexPath))
            {
                _boundVm?.NotifyWebViewError($"未找到 3D 模拟器离线资源：{indexPath}");
                return;
            }

            if (_webView == null)
            {
                _webView = new WebView2
                {
                    DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 20, 24, 33),
                };
                WebViewHost.Children.Add(_webView);
                UpdateWebViewVisibility();
            }

            var userDataDir = Path.Combine(Path.GetTempPath(), "MultiFunPlayer", "WebView2");
            _sharedEnvTask ??= CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
            var env = await _sharedEnvTask.ConfigureAwait(true);

            // 注意：项目启用了 ConfigureAwait.Fody，必须显式 ConfigureAwait(true) 确保回到 WPF UI 线程访问 WebView2
            if (_webView.CoreWebView2 == null)
                await _webView.EnsureCoreWebView2Async(env).ConfigureAwait(true);

            var core = _webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreDevToolsEnabled = false;

            core.SetVirtualHostNameToFolderMapping(
                "simulator.local",
                assetsDir,
                CoreWebView2HostResourceAccessKind.Allow);

            core.WebMessageReceived += HandleCoreWebMessageReceived;
            core.Navigate("https://simulator.local/index.html");
            _coreReady = true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            _initStarted = false;
            _boundVm?.NotifyWebViewError("未检测到 Microsoft Edge WebView2 运行时，请先安装 WebView2 Runtime 后重试。");
        }
        catch (Exception ex)
        {
            _initStarted = false;
            Logger.Warn(ex, "初始化 3D 模拟器 WebView2 失败");
            _boundVm?.NotifyWebViewError($"3D 模拟器初始化失败：{ex.Message}");
        }
    }

    private void HandleCoreWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrWhiteSpace(raw))
                return;

            var obj = JObject.Parse(raw);
            if (string.Equals(obj.Value<string>("type"), "ready", StringComparison.OrdinalIgnoreCase))
            {
                _boundVm?.NotifyWebViewReady();
                if (IsVisible && !_frameTimer.IsEnabled)
                    _frameTimer.Start();
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "解析 3D 模拟器消息失败");
        }
    }

    private void HandleWebMessageRequested(string json)
    {
        if (!_coreReady || _webView?.CoreWebView2 == null || string.IsNullOrEmpty(json))
            return;

        try
        {
            _webView.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch (Exception ex)
        {
            Logger.Trace(ex, "向 3D 模拟器发送消息失败");
        }
    }

    private void HandleFrameTick(object sender, EventArgs e)
    {
        if (!IsVisible)
        {
            _frameTimer.Stop();
            return;
        }

        _boundVm?.PushCurrentFrameToWeb();
    }
}
