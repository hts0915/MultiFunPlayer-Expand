using Microsoft.Win32;
using MultiFunPlayer.Common;
using MultiFunPlayer.GameSkeleton;
using MultiFunPlayer.OutputTarget;
using MultiFunPlayer.Settings;
using MultiFunPlayer.Shortcut;
using MultiFunPlayer.UI.Controls.Views;
using Newtonsoft.Json.Linq;
using NLog;
using Stylet;
using StyletIoC;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MultiFunPlayer.UI.Controls.ViewModels;

internal sealed record SkeletonChoiceItem<T>(T Value, string Label);

internal sealed class SkeletonAxisTabItem : PropertyChangedBase
{
    public string AxisName { get; }
    public string DisplayLabel { get; }
    public bool IsSelected { get; set; }
    public bool IsBound { get; set; }
    public string BoundSummary { get; set; } = "未绑定";
    public double OutputPercent { get; set; } = 50.0;

    public SkeletonAxisTabItem(string axisName, string displayLabel)
    {
        AxisName = axisName;
        DisplayLabel = displayLabel;
        IsSelected = axisName.Equals("L0", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class SkeletonNodeListItem
{
    public int Order { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Skeleton { get; init; } = string.Empty;
    public string KindTag { get; init; } = string.Empty;
    public double Rate { get; init; }
    public string RateText => Rate >= 0.01 ? $"{Rate:F2}" : "0";
    public string DisplayText => $"[{KindTag}] {Name}";
    public string DetailText => string.IsNullOrEmpty(Skeleton) ? $"#{Order}" : $"{Skeleton} · #{Order}";
}

/// <summary>
/// 左侧栏「游戏骨架」内置面板视图模型：
/// - 零侵入注入并启动 Unity Mono / IL2CPP 游戏（x64/x86）
/// - 面板内实时预览游戏画面 + 骨架连线/关节点，鼠标直接点击绑定任意轴或设为参考锚点
/// - 一键弹出贴合游戏客户区的透明悬浮层（支持点选模式 / WS_EX_TRANSPARENT 穿透模式）
/// - 支持 6 轴独立绑定、PCA 自动主轴 / 相对锚点距离投影、One Euro Filter 平滑与场景指纹存档
/// </summary>
internal sealed class GameSkeletonViewModel : Screen, IHandle<SettingsMessage>, IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private static readonly Brush DrivingBrush = CreateFrozenBrush(0x2E, 0x7D, 0x32);
    private static readonly Brush ConnectedBrush = CreateFrozenBrush(0x19, 0x76, 0xD2);
    private static readonly Brush YieldedBrush = CreateFrozenBrush(0xEF, 0x6C, 0x00);
    private static readonly Brush ErrorBrush = CreateFrozenBrush(0xC6, 0x28, 0x28);
    private static readonly Brush IdleBrush = CreateFrozenBrush(0x75, 0x75, 0x75);

    private readonly IContainer _container;
    private readonly OsrSimulatorBus _simulatorBus;
    private readonly DispatcherTimer _previewTimer;
    private GameSkeletonEngine _engine;
    private GameSkeletonOverlayWindow _overlayWindow;
    private GameSkeletonDockWindow _dockWindow;
    private GameSkeletonPreviewWindow _previewWindow;
    private Window _simulatorWindow;
    private double _panelPreviewZoom = 1.0;
    private SkeletonSnapshot _latestLiveSnapshot;
    private readonly Dictionary<int, double> _smoothedNodeRates = [];
    private DateTime _lastTopListResortUtc = DateTime.MinValue;
    private DateTime _lastFilteredListRebuildUtc = DateTime.MinValue;
    private DateTime _lastTrajectoryMetricsRefreshUtc = DateTime.MinValue;
    private int _topMovingListVersion;
    private int _overlayTopListVersion = -1;
    private int _boundPosDispatchPending;
    private IReadOnlyDictionary<int, (double Sx, double Sy)> _pendingBoundPositions;
    private bool _autoPassThroughAfterPick;
    private bool _panelQuickListHovered;
    private bool _overlayQuickListHovered;
    private bool _loading;
    private bool _syncingAxisFields;
    private bool _syncingAutoSelect;
    private bool _autoSelectDefault = true;
    private bool _captureBusy;
    private bool _disposed;
    private long _lastVirtualTelemetryMs;
    private string _lastGameProfileKey = string.Empty;

    public ObservableCollection<UnityGameEntry> Games { get; } = [];
    public ObservableCollection<string> SkeletonFilterOptions { get; } = ["全部骨架"];
    public ObservableCollection<SkeletonNodeListItem> TopMovingNodes { get; } = [];
    public ObservableCollection<SkeletonNodeListItem> FilteredNodes { get; } = [];
    public ObservableCollection<GameSkeletonSceneProfile> SceneProfiles { get; } = [];
    public bool HasTopMovingNodes => TopMovingNodes.Count > 0;
    public List<SkeletonAxisTabItem> AxisItems { get; } =
    [
        new("L0", "L0 上下"),
        new("L1", "L1 前后"),
        new("L2", "L2 左右"),
        new("R0", "R0 扭转"),
        new("R1", "R1 翻滚"),
        new("R2", "R2 俯仰"),
    ];

    public IReadOnlyList<SkeletonChoiceItem<RigSourceMode>> RigSourceChoices { get; } =
    [
        new(RigSourceMode.All, "全部 (Spine + 3D/Transform + Live2D)"),
        new(RigSourceMode.Auto, "自动优先 (Spine/Live2D 优先)"),
        new(RigSourceMode.Spine, "仅 Spine 2D 骨骼"),
        new(RigSourceMode.Transform, "仅 3D 骨骼 / Transform"),
        new(RigSourceMode.Live2D, "仅 Live2D 参数"),
    ];

    public const int MaxTopLongestSliderValue = 51;

    public IReadOnlyList<SkeletonChoiceItem<MotionProjectionMode>> ProjectionChoices { get; } =
    [
        new(MotionProjectionMode.AutoPrincipal, "自动主轴 (PCA 自适应方向)"),
        new(MotionProjectionMode.VerticalY, "垂直方向 (Y 上下)"),
        new(MotionProjectionMode.HorizontalX, "水平方向 (X 左右)"),
        new(MotionProjectionMode.DepthZ, "纵深方向 (Z 前后)"),
        new(MotionProjectionMode.DistanceToRef, "相对参考锚点距离 (防镜头晃动)"),
    ];

    // 主控与网络配置
    public bool IsListening { get; set; } = true;
    public bool IsDrivingEnabled { get; set; } = true;
    public int DataPort { get; set; } = GameSkeletonOptions.DefaultDataPort;
    public int CommandPort { get; set; } = GameSkeletonOptions.DefaultCommandPort;
    public RigSourceMode RigSourceMode { get; set; } = RigSourceMode.All;
    public bool AutoYield { get; set; } = true;
    public bool AutoRestoreProfiles { get; set; } = true;

    // 游戏库与启动
    public string GamesRootFolder { get; set; } = string.Empty;
    public UnityGameEntry SelectedGame { get; set; }
    public string LaunchNotice { get; private set; } = string.Empty;
    public bool HasLaunchNotice => !string.IsNullOrWhiteSpace(LaunchNotice);

    // 预览与悬浮层状态
    public SkeletonSnapshot LatestSnapshot { get; private set; }
    public IReadOnlyDictionary<int, double> NodeTrajectoryScores { get; private set; }
    public BitmapSource PreviewFrame { get; private set; }
    public IReadOnlyList<AxisBindingConfig> CurrentBindings { get; private set; } = [];
    public bool CaptureGamePreview { get; set; } = true;
    public bool ShowBones { get; set; } = true;
    public bool ShowMovingOnly { get; set; } = false;
    public int TopLongestSliderValue { get; set; } = 8;
    public int TopLongestNodeCount => TopLongestSliderValue >= MaxTopLongestSliderValue ? 0 : Math.Clamp(TopLongestSliderValue, 1, 50);
    public string TopLongestFilterLabel => TopLongestNodeCount == 0 ? "全部" : $"前 {TopLongestNodeCount} 个";
    public string SelectedSkeletonFilter { get; set; } = "全部骨架";
    public string NodeSearchText { get; set; } = string.Empty;
    public bool IsOverlayOpen { get; private set; }
    public bool IsOverlayClickThrough { get; private set; }
    public bool IsPreviewWindowOpen => _previewWindow != null;
    public double PreviewCanvasHeight { get; set; } = 240.0;
    public bool IsPickingFrozen { get; set; }
    public bool IsBoxSelectMode { get; set; }
    public Rect? SelectionRegion { get; private set; }
    public bool HasSelectionRegion => SelectionRegion.HasValue;
    public string BoxSelectButtonText => IsBoxSelectMode ? "取消框选" : (HasSelectionRegion ? "重框区域" : "框选区域");
    public bool IsAutoSelectEnabled { get; set; } = true;
    public bool AutoShowGameDock { get; set; } = true;
    public int HighlightedNodeOrder { get; set; } = -1;
    public string FreezeButtonText => IsPickingFrozen ? "解除定格" : "定格选点";

    public string EffectiveSkeletonFilter =>
        string.IsNullOrWhiteSpace(SelectedSkeletonFilter) || SelectedSkeletonFilter == "全部骨架"
            ? string.Empty
            : SelectedSkeletonFilter;

    public string PreviewWindowButtonText => IsPreviewWindowOpen ? "关闭放大" : "放大窗口";
    public string OverlayButtonText => !IsOverlayOpen ? "游戏悬浮层" : "关闭悬浮层";
    public string OverlayModeButtonText => IsOverlayClickThrough ? "可点选" : "穿透";

    // 虚拟设备与 3D 模拟器联动
    public bool IsVirtualDeviceConnected => _simulatorBus.IsVirtualDeviceConnected;
    public string VirtualDeviceButtonText => IsVirtualDeviceConnected ? "断开虚拟设备" : "连接虚拟设备";
    public Brush VirtualStatusBrush => IsVirtualDeviceConnected ? DrivingBrush : IdleBrush;
    public bool IsSimulatorWindowOpen => _simulatorWindow != null;
    public string SimulatorWindowButtonText => IsSimulatorWindowOpen ? "关闭 3D 窗口" : "弹出 3D 模拟器";
    public string VirtualDeviceStatusText { get; private set; } = "未连接（点击右侧按钮一键连接虚拟设备）";

    // 当前编辑轴
    public string ActiveAxis { get; set; } = "L0";
    public MotionProjectionMode ActiveProjectionMode { get; set; } = MotionProjectionMode.AutoPrincipal;
    public bool ActiveInvert { get; set; }
    public double ActiveSmoothness { get; set; } = 0.45;
    public double ActiveGain { get; set; } = 1.0;
    public double ActiveMinOutput { get; set; } = 0.05;
    public double ActiveMaxOutput { get; set; } = 0.95;

    public string ActiveBoundNodeText { get; private set; } = "未绑定（在预览图、悬浮层或下方列表点击骨骼点）";
    public string ActiveRefNodeText { get; private set; } = "未设置（右键任意骨骼可设为参考锚点）";
    public bool ActiveHasRefNode { get; private set; }
    public double ActiveOutputPercent { get; private set; } = 50.0;
    public string ActiveAngleText { get; private set; } = "—";
    public string ActiveSmoothnessText => $"{ActiveSmoothness * 100:0}%";
    public string ActiveGainText => $"{ActiveGain:F2}x";
    public string ActiveOutputRangeText => $"{ActiveMinOutput * 100:0}% – {ActiveMaxOutput * 100:0}%";

    // 存档
    public string NewProfileName { get; set; } = string.Empty;
    public string ActiveProfileName { get; private set; } = string.Empty;

    // 实时遥测状态
    public bool IsBridgeConnected { get; private set; }
    public bool IsDrivingNow { get; private set; }
    public int ConnectedGamePid { get; private set; }
    public string ConnectedGameName { get; private set; } = string.Empty;
    public string ConnectedSceneName { get; private set; } = string.Empty;
    public string ActiveSourceText { get; private set; } = "none";
    public int NodeCount { get; private set; }
    public int MovingNodeCount { get; private set; }
    public double SampleRateHz { get; private set; }
    public string LastError { get; private set; } = string.Empty;
    public bool HasError => !string.IsNullOrWhiteSpace(LastError);

    public string StatusBadgeText { get; private set; } = "等待游戏";
    public Brush StatusBadgeBrush { get; private set; } = IdleBrush;
    public string TabStatusContent { get; private set; } = string.Empty;
    public Brush TabStatusForeground { get; private set; } = IdleBrush;

    public string SummaryLineText => IsBridgeConnected
        ? $"{(string.IsNullOrWhiteSpace(ConnectedGameName) ? "Unity 游戏" : ConnectedGameName)} · 骨骼 {NodeCount}（运动 {MovingNodeCount}）· {SampleRateHz:0} Hz"
        : $"监听 UDP {DataPort}/{CommandPort}，启动 Unity 游戏后自动连接";

    public GameSkeletonViewModel(IContainer container, OsrSimulatorBus simulatorBus, IEventAggregator eventAggregator, IShortcutManager shortcutManager)
    {
        _container = container;
        _simulatorBus = simulatorBus;
        _simulatorBus.ConnectionStateChanged += HandleSimulatorConnectionChanged;
        eventAggregator.Subscribe(this);
        RegisterShortcuts(shortcutManager);

        _previewTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _previewTimer.Tick += (_, _) =>
        {
            TriggerPreviewCapture();
            var nowMs = Environment.TickCount64;
            if (nowMs - _lastVirtualTelemetryMs >= 250)
            {
                _lastVirtualTelemetryMs = nowMs;
                RefreshVirtualDeviceTelemetry();
            }
        };

        Execute.PostToUIThread(() =>
        {
            if (!_disposed && IsListening)
                StartBridge();
            RefreshVirtualDeviceTelemetry();
        });
    }

    private GameSkeletonEngine EnsureEngine()
    {
        if (_engine != null)
            return _engine;

        var host = new GameSkeletonHostBridge(
            _container.Get<ScriptViewModel>(),
            _container.Get<AiControlSettingsViewModel>(),
            _container.Get<ButtplugServerSettingsViewModel>(),
            _container.Get<TCodeUdpServerSettingsViewModel>());

        _engine = new GameSkeletonEngine(new GameSkeletonUdpBridge(), host, new GameSkeletonProfileStore());
        _engine.SnapshotUpdated += HandleSnapshotUpdated;
        _engine.BoundScreenPositionsUpdated += HandleBoundScreenPositionsUpdated;
        _engine.TelemetryUpdated += HandleTelemetryUpdated;
        _engine.BindingsChanged += HandleBindingsChanged;
        return _engine;
    }

    private void StartBridge()
    {
        var engine = EnsureEngine();
        engine.StartListening(BuildOptions());
        engine.SetDrivingEnabled(IsDrivingEnabled);
        SyncBindingsFromEngine();
        if (CaptureGamePreview)
            _previewTimer.Start();
    }

    private GameSkeletonOptions BuildOptions() => new()
    {
        DataPort = Math.Clamp(DataPort, 1, 65535),
        CommandPort = Math.Clamp(CommandPort, 1, 65535),
        RigSourceMode = RigSourceMode,
        SnapshotHz = ResolveDesiredSnapshotHz(),
        SampleHz = 120.0,
        AutoYield = AutoYield,
        AutoRestoreProfiles = AutoRestoreProfiles,
        AutoSelectLongestTrajectory = _autoSelectDefault,
    };

    private double ResolveDesiredSnapshotHz()
    {
        if (IsOverlayOpen) return 60.0;
        if (IsPreviewWindowOpen) return 30.0;
        return 15.0;
    }

    public void NotifyPreviewZoomChanged(double zoom)
    {
        var wasZoomed = _panelPreviewZoom > 1.25;
        _panelPreviewZoom = zoom;
        if (!wasZoomed && zoom > 1.25)
            TriggerPreviewCapture();
    }

    private void UpdatePreviewTimerInterval()
    {
        _previewTimer.Interval = TimeSpan.FromMilliseconds(IsPreviewWindowOpen ? 33 : 50);
    }

    public void OnTogglePreviewWindow()
    {
        if (_previewWindow != null)
        {
            ClosePreviewWindow();
            return;
        }

        var win = new GameSkeletonPreviewWindow(this);
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_previewWindow, win))
            {
                _previewWindow = null;
                NotifyOfPropertyChange(nameof(IsPreviewWindowOpen));
                NotifyOfPropertyChange(nameof(PreviewWindowButtonText));
                UpdatePreviewTimerInterval();
                _engine?.SetSnapshotRate(ResolveDesiredSnapshotHz());
            }
        };

        _previewWindow = win;
        win.Show();
        NotifyOfPropertyChange(nameof(IsPreviewWindowOpen));
        NotifyOfPropertyChange(nameof(PreviewWindowButtonText));
        UpdatePreviewTimerInterval();
        _engine?.SetSnapshotRate(ResolveDesiredSnapshotHz());
        TriggerPreviewCapture(forceRefresh: true);
    }

    private void ClosePreviewWindow()
    {
        if (_previewWindow == null)
            return;

        var win = _previewWindow;
        _previewWindow = null;
        try { win.Close(); } catch { }
        NotifyOfPropertyChange(nameof(IsPreviewWindowOpen));
        NotifyOfPropertyChange(nameof(PreviewWindowButtonText));
        UpdatePreviewTimerInterval();
        _engine?.SetSnapshotRate(ResolveDesiredSnapshotHz());
    }

    public void OnIsAutoSelectEnabledChanged()
    {
        if (_loading || _syncingAutoSelect)
            return;

        if (!IsBridgeConnected)
        {
            _autoSelectDefault = IsAutoSelectEnabled;
            _engine?.UpdateOptions(BuildOptions());
        }

        _engine?.SetAutoSelectEnabled(IsAutoSelectEnabled);
        LaunchNotice = IsAutoSelectEnabled
            ? "已开启自动选节点：自动锁定能让设备运动行程最大的节点，切换场景时自动切换"
            : "已切换为手动选节点：点击「选节点」或预览图可手动指定骨骼";
        PushStateToDock();
    }

    public void OnToggleAutoSelect()
    {
        IsAutoSelectEnabled = !IsAutoSelectEnabled;
    }

    public void OnAutoShowGameDockChanged()
    {
        if (_loading) return;
        if (!AutoShowGameDock)
            CloseDockWindow();
        else if (IsBridgeConnected && ConnectedGamePid > 0)
            EnsureDockWindow(ConnectedGamePid);
    }

    public void OnQuickFreezePick()
    {
        if (ConnectedGamePid <= 0)
        {
            LaunchNotice = "当前未连接到游戏，无法定格选点";
            return;
        }

        if (IsPickingFrozen)
        {
            IsPickingFrozen = false;
            if (_autoPassThroughAfterPick && _overlayWindow != null && !_overlayWindow.IsClickThrough)
                _overlayWindow.SetClickThrough(true);
            _autoPassThroughAfterPick = false;
            PushStateToDock();
            return;
        }

        var wasClickThrough = _overlayWindow != null && _overlayWindow.IsClickThrough;
        if (_overlayWindow == null)
        {
            OnToggleOverlay();
            wasClickThrough = true;
        }
        else if (_overlayWindow.IsClickThrough)
        {
            _overlayWindow.SetClickThrough(false);
        }

        _autoPassThroughAfterPick = wasClickThrough;
        if (LatestSnapshot != null || _latestLiveSnapshot != null)
            IsPickingFrozen = true;
        _overlayWindow?.Activate();
        _dockWindow?.BringAboveOverlay();
        PushStateToDock();
    }

    private void EnsureDockWindow(int processId)
    {
        if (_disposed || !AutoShowGameDock || processId <= 0)
            return;

        if (_dockWindow == null)
        {
            _dockWindow = new GameSkeletonDockWindow();
            _dockWindow.ToggleAutoSelectRequested += OnToggleAutoSelect;
            _dockWindow.PickRequested += OnToggleOverlayClickThrough;
            _dockWindow.FreezePickRequested += OnQuickFreezePick;
            _dockWindow.ToggleDriveRequested += () => IsDrivingEnabled = !IsDrivingEnabled;
            _dockWindow.CloseOverlayRequested += CloseOverlay;
            _dockWindow.GameProcessExited += CloseDockWindow;
            _dockWindow.Show();
        }

        PushStateToDock(processId);
        _dockWindow.BringAboveOverlay();
    }

    private void CloseDockWindow()
    {
        if (_dockWindow == null)
            return;

        var win = _dockWindow;
        _dockWindow = null;
        try { win.Close(); } catch { }
    }

    private void PushStateToDock(int overridePid = 0)
    {
        if (_dockWindow == null)
            return;

        var pid = overridePid > 0 ? overridePid : ConnectedGamePid;
        var activeBinding = CurrentBindings?.FirstOrDefault(b => b.AxisName == ActiveAxis && b.IsBound)
                         ?? CurrentBindings?.FirstOrDefault(b => b.IsBound);
        var boundLabel = activeBinding != null
            ? $"{activeBinding.AxisName}·{activeBinding.BoundNodeName}"
            : string.Empty;

        _dockWindow.UpdateState(
            pid,
            IsOverlayOpen,
            IsOverlayClickThrough,
            IsPickingFrozen,
            IsDrivingEnabled,
            IsDrivingNow,
            IsAutoSelectEnabled,
            boundLabel,
            NodeCount);
    }

    public void OnIsListeningChanged()
    {
        if (_loading) return;
        if (IsListening)
            StartBridge();
        else
        {
            _previewTimer.Stop();
            _engine?.StopListening();
        }
    }

    public void OnIsDrivingEnabledChanged()
    {
        if (_loading) return;
        EnsureEngine().SetDrivingEnabled(IsDrivingEnabled);
        PushStateToDock();
    }

    public void OnRigSourceModeChanged()
    {
        if (_loading) return;
        _engine?.UpdateOptions(BuildOptions());
    }

    public void OnAutoYieldChanged()
    {
        if (_loading) return;
        _engine?.UpdateOptions(BuildOptions());
    }

    public void OnAutoRestoreProfilesChanged()
    {
        if (_loading) return;
        _engine?.UpdateOptions(BuildOptions());
    }

    public void OnCaptureGamePreviewChanged()
    {
        if (CaptureGamePreview && IsListening)
        {
            UpdatePreviewTimerInterval();
            _previewTimer.Start();
            TriggerPreviewCapture(forceRefresh: true);
        }
        else
        {
            _previewTimer.Stop();
            GameWindowTracker.StopCaptureSession();
            PreviewFrame = null;
        }
    }

    public void OnShowMovingOnlyChanged()
    {
        RebuildFilteredNodes();
        PushStateToOverlay();
    }

    public void OnTopLongestSliderValueChanged()
    {
        NotifyOfPropertyChange(nameof(TopLongestNodeCount));
        NotifyOfPropertyChange(nameof(TopLongestFilterLabel));
        RebuildTopMovingNodes(forceResort: true);
        RebuildFilteredNodes();
        PushStateToOverlay();
    }

    public void OnShowBonesChanged() => PushStateToOverlay();

    public void OnSelectedSkeletonFilterChanged()
    {
        RebuildFilteredNodes();
        RebuildTopMovingNodes(forceResort: true);
        PushStateToOverlay();
    }

    public void OnNodeSearchTextChanged() => RebuildFilteredNodes();

    public void OnActiveAxisChanged()
    {
        foreach (var item in AxisItems)
            item.IsSelected = item.AxisName.Equals(ActiveAxis, StringComparison.OrdinalIgnoreCase);
        LoadActiveAxisFields();
        PushStateToOverlay();
        PushStateToDock();
    }

    public void OnSelectAxisTab(string axisName)
    {
        if (!string.IsNullOrWhiteSpace(axisName))
            ActiveAxis = axisName;
    }

    public void OnActiveProjectionModeChanged() => PushActiveAxisSettings();
    public void OnActiveInvertChanged() => PushActiveAxisSettings();
    public void OnActiveSmoothnessChanged() => PushActiveAxisSettings();
    public void OnActiveGainChanged() => PushActiveAxisSettings();

    public void OnActiveMinOutputChanged()
    {
        if (ActiveMaxOutput < ActiveMinOutput + 0.05)
            ActiveMaxOutput = Math.Min(1.0, ActiveMinOutput + 0.05);
        PushActiveAxisSettings();
    }

    public void OnActiveMaxOutputChanged()
    {
        if (ActiveMinOutput > ActiveMaxOutput - 0.05)
            ActiveMinOutput = Math.Max(0.0, ActiveMaxOutput - 0.05);
        PushActiveAxisSettings();
    }

    public void OnBrowseGamesFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 Unity 游戏目录（可包含多个游戏子文件夹）",
            InitialDirectory = Directory.Exists(GamesRootFolder) ? GamesRootFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyComputer),
        };

        if (dialog.ShowDialog() == true)
        {
            GamesRootFolder = dialog.FolderName;
            ScanGamesFolder();
        }
    }

    public void OnRefreshGames() => ScanGamesFolder();

    public void OnPickAndLaunchExe()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要注入启动的 Unity 游戏主程序 (.exe)",
            Filter = "可执行文件 (*.exe)|*.exe",
            InitialDirectory = Directory.Exists(GamesRootFolder) ? GamesRootFolder : string.Empty,
        };

        if (dialog.ShowDialog() != true)
            return;

        LaunchGameExecutable(dialog.FileName);
    }

    public void OnLaunchSelectedGame()
    {
        if (SelectedGame == null)
        {
            LaunchNotice = "请先在列表中选择一个 Unity / Unreal 游戏，或点「单个 EXE…」「附加运行中」";
            return;
        }

        LaunchGameExecutable(SelectedGame.ExecutablePath);
    }

    public void OnAttachRunningGame()
    {
        if (!IsListening)
            IsListening = true;

        var engine = EnsureEngine();
        if (!engine.IsListening)
            StartBridge();

        LaunchNotice = "正在扫描运行中的 Unreal / Unity IL2CPP 游戏并附加桥接…";
        _ = Task.Run(() =>
        {
            var payloadRoot = UnityGameInjector.ResolveDefaultPayloadRoot();
            var result = UnityGameInjector.AttachToRunningGame(payloadRoot);
            Execute.PostToUIThread(() =>
            {
                if (_disposed) return;
                LaunchNotice = result.Message;
                if (result.Success && result.ProcessId > 0)
                    EnsureDockWindow(result.ProcessId);
                if (!result.Success)
                    Logger.Warn("附加运行中游戏失败: {0}", result.Message);
            });
        });
    }

    private void LaunchGameExecutable(string exePath)
    {
        if (!IsListening)
            IsListening = true;

        var engine = EnsureEngine();
        if (!engine.IsListening)
            StartBridge();

        var gameName = Path.GetFileNameWithoutExtension(exePath);
        engine.SetExplicitGameKey(gameName);
        LaunchNotice = $"正在注入并启动 {gameName}…";

        var dataPort = DataPort;
        var cmdPort = CommandPort;
        var launchedAtUtc = DateTime.UtcNow;
        var gameDir = Path.GetDirectoryName(exePath) ?? string.Empty;
        _ = Task.Run(async () =>
        {
            var payloadRoot = UnityGameInjector.ResolveDefaultPayloadRoot();
            var result = UnityGameInjector.LaunchAndInject(exePath, payloadRoot, dataPort, cmdPort);
            Execute.PostToUIThread(() =>
            {
                if (_disposed) return;
                LaunchNotice = result.Message;
                if (result.Success && result.ProcessId > 0)
                    EnsureDockWindow(result.ProcessId);
                if (!result.Success)
                    Logger.Warn("注入启动游戏失败: {0}", result.Message);
            });

            if (!result.Success)
                return;

            // 若 10 秒内桥接仍未连上，自动检查游戏目录是否生成了 BepInEx preloader 报错日志
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(500).ConfigureAwait(false);
                if (_disposed || IsBridgeConnected)
                    return;
            }

            var preloaderErr = FindRecentBridgeError(gameDir, payloadRoot, launchedAtUtc);
            if (!string.IsNullOrEmpty(preloaderErr))
            {
                Execute.PostToUIThread(() =>
                {
                    if (!_disposed && !IsBridgeConnected)
                        LaunchNotice = $"桥接加载异常：{preloaderErr}";
                });
            }
        });
    }

    private static string FindRecentBridgeError(string gameDir, string payloadRoot, DateTime sinceUtc)
    {
        try
        {
            var logCandidates = new[]
            {
                Path.Combine(payloadRoot, "payload-ue", "MFP_GameBridge_UE.log"),
                Path.Combine(payloadRoot, "payload-x64", "MFP_GameBridge_IL2CPP.log"),
                Path.Combine(payloadRoot, "payload-x86", "MFP_GameBridge_IL2CPP.log"),
                Path.Combine(payloadRoot, "payload-x64", "BepInEx", "plugins", "MFP_GameBridge.log"),
                Path.Combine(payloadRoot, "payload-x86", "BepInEx", "plugins", "MFP_GameBridge.log"),
            };
            foreach (var logPath in logCandidates)
            {
                if (!File.Exists(logPath))
                    continue;

                var fi = new FileInfo(logPath);
                if (fi.LastWriteTimeUtc < sinceUtc.AddSeconds(-2))
                    continue;

                var errLine = File.ReadLines(logPath).LastOrDefault(l => l.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(errLine))
                    return errLine.Length > 180 ? errLine[..180] + "…" : errLine;
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return string.Empty;

        try
        {
            var latest = Directory.EnumerateFiles(gameDir, "preloader_*.log")
                .Select(p => new FileInfo(p))
                .Where(f => f.LastWriteTimeUtc >= sinceUtc.AddSeconds(-2))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latest == null)
                return string.Empty;

            var firstLine = File.ReadLines(latest.FullName).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? string.Empty;
            return firstLine.Length > 180 ? firstLine[..180] + "…" : firstLine;
        }
        catch
        {
            return string.Empty;
        }
    }

    private void ScanGamesFolder()
    {
        Games.Clear();
        if (string.IsNullOrWhiteSpace(GamesRootFolder) || !Directory.Exists(GamesRootFolder))
            return;

        var scanned = UnityGameInjector.ScanDirectory(GamesRootFolder);
        foreach (var g in scanned)
            Games.Add(g);

        SelectedGame = Games.FirstOrDefault(g => g.IsSupported) ?? Games.FirstOrDefault();
        var ueCount = Games.Count(g => g.EngineKind == "Unreal Engine");
        var unityCount = Games.Count - ueCount;
        LaunchNotice = Games.Count > 0
            ? $"扫描到 {Games.Count} 个可支持游戏（Unity: {unityCount} · Unreal: {ueCount}）"
            : "该目录下未发现 Unity (*_Data) 或 Unreal (Binaries\\Win64) 游戏";
    }

    public void OnIsPickingFrozenChanged()
    {
        if (!IsPickingFrozen && _latestLiveSnapshot != null)
        {
            LatestSnapshot = _latestLiveSnapshot;
            UpdateSkeletonFilterOptions(_latestLiveSnapshot);
            RebuildFilteredNodes();
        }
        NotifyOfPropertyChange(nameof(FreezeButtonText));
        PushStateToOverlay();
        PushStateToDock();
    }

    public void OnToggleFreezePicking()
    {
        if (LatestSnapshot == null && !IsPickingFrozen)
            return;

        IsPickingFrozen = !IsPickingFrozen;
    }

    public void OnIsBoxSelectModeChanged()
    {
        NotifyOfPropertyChange(nameof(BoxSelectButtonText));
        PushStateToOverlay();
    }

    public void OnToggleBoxSelectMode()
    {
        IsBoxSelectMode = !IsBoxSelectMode;
        if (IsBoxSelectMode)
            LaunchNotice = "框选模式：按住左键在预览或悬浮层上拖出关注区域（也可随时按住 Shift + 左键直接框选）";
    }

    public void HandleSelectionRegionChanged(Rect? region)
    {
        SelectionRegion = region;
        IsBoxSelectMode = false;
        NotifyOfPropertyChange(nameof(HasSelectionRegion));
        NotifyOfPropertyChange(nameof(BoxSelectButtonText));

        if (region is Rect r)
        {
            _engine?.SetSelectionRegion(r.Left, r.Top, r.Right, r.Bottom);
            LaunchNotice = "已限定框选区域：仅显示框内骨架，可配合「长轨迹筛选」滑块进一步精简点位";
        }
        else
        {
            _engine?.SetSelectionRegion(null, null, null, null);
        }

        RebuildTopMovingNodes(forceResort: true);
        RebuildFilteredNodes();
        PushStateToOverlay();
    }

    public void OnClearSelectionRegion()
    {
        if (!SelectionRegion.HasValue && !IsBoxSelectMode)
            return;

        SelectionRegion = null;
        IsBoxSelectMode = false;
        NotifyOfPropertyChange(nameof(HasSelectionRegion));
        NotifyOfPropertyChange(nameof(BoxSelectButtonText));
        _engine?.SetSelectionRegion(null, null, null, null);
        RebuildTopMovingNodes(forceResort: true);
        RebuildFilteredNodes();
        PushStateToOverlay();
        LaunchNotice = "已清除框选区域，恢复显示全部范围的骨架";
    }

    public void HandleCanvasNodePicked(SkeletonNode node)
    {
        if (node == null)
            return;

        EnsureEngine().BindAxisToNode(ActiveAxis, node.Order, isManualSelection: true);
        if (IsAutoSelectEnabled)
        {
            _syncingAutoSelect = true;
            IsAutoSelectEnabled = false;
            _syncingAutoSelect = false;
        }
        if (IsPickingFrozen)
            IsPickingFrozen = false;
        if (_autoPassThroughAfterPick && _overlayWindow != null && !_overlayWindow.IsClickThrough)
        {
            _autoPassThroughAfterPick = false;
            _overlayWindow.SetClickThrough(true);
        }
        PushStateToDock();
        LaunchNotice = $"已手动将 {ActiveAxis} 绑定到骨骼 [{node.Name}]（已切为手动模式）";
    }

    public void HandleCanvasReferencePicked(SkeletonNode node)
    {
        if (node == null)
            return;

        var current = EnsureEngine().GetBinding(ActiveAxis);
        if (current.BoundNodeOrder == node.Order)
        {
            LaunchNotice = "参考锚点不能与当前追踪骨骼为同一个点，请右键点击静止/参照部位";
            return;
        }

        var nextRef = current.ReferenceNodeOrder == node.Order ? -1 : node.Order;
        EnsureEngine().SetAxisReferenceNode(ActiveAxis, nextRef);
        LaunchNotice = nextRef >= 0
            ? $"已将 [{node.Name}] 设为 {ActiveAxis} 参考锚点（建议投影选「相对参考锚点距离」）"
            : $"已清除 {ActiveAxis} 的参考锚点";
    }

    public void OnHighlightNodeOrder(int nodeOrder)
    {
        if (HighlightedNodeOrder == nodeOrder)
            return;

        HighlightedNodeOrder = nodeOrder;
        PushStateToOverlay();
    }

    public void SetPanelQuickListHovered(bool hovered)
    {
        _panelQuickListHovered = hovered;
        if (!hovered)
            OnHighlightNodeOrder(-1);
    }

    public void OnBindNodeByOrder(int nodeOrder)
    {
        var node = LatestSnapshot?.Nodes.FirstOrDefault(n => n.Order == nodeOrder)
                ?? _latestLiveSnapshot?.Nodes.FirstOrDefault(n => n.Order == nodeOrder);
        if (node != null)
            HandleCanvasNodePicked(node);
        else
            EnsureEngine().BindAxisToNode(ActiveAxis, nodeOrder);
    }

    public void OnSetRefNodeByOrder(int nodeOrder)
    {
        var node = LatestSnapshot?.Nodes.FirstOrDefault(n => n.Order == nodeOrder)
                ?? _latestLiveSnapshot?.Nodes.FirstOrDefault(n => n.Order == nodeOrder);
        if (node != null)
            HandleCanvasReferencePicked(node);
        else
            EnsureEngine().SetAxisReferenceNode(ActiveAxis, nodeOrder);
    }

    public void OnBindListNode(SkeletonNodeListItem item)
    {
        if (item != null)
            OnBindNodeByOrder(item.Order);
    }

    public void OnSetRefListNode(SkeletonNodeListItem item)
    {
        if (item != null)
            OnSetRefNodeByOrder(item.Order);
    }

    public void OnUnbindActiveAxis() => EnsureEngine().UnbindAxis(ActiveAxis);
    public void OnClearActiveReference() => EnsureEngine().SetAxisReferenceNode(ActiveAxis, -1);
    public void OnClearAllBindings() => EnsureEngine().ClearAllBindings();
    public void OnResetActiveRange() => EnsureEngine().ResetAxisRange(ActiveAxis);
    public void OnProbeActiveAxis() => EnsureEngine().ProbeAxis(ActiveAxis, 3.0);
    public void OnRefreshPreviewFrame() => TriggerPreviewCapture(forceRefresh: true);

    public async void OnToggleVirtualDevice()
    {
        try
        {
            var outputTargets = _container.Get<OutputTargetViewModel>();
            await outputTargets.EnsureAndToggleVirtualTargetAsync().ConfigureAwait(true);
            RefreshVirtualDeviceTelemetry();
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "一键切换虚拟设备失败");
            LaunchNotice = $"切换虚拟设备失败：{ex.Message}";
        }
    }

    public async void OnToggleSimulatorWindow()
    {
        if (_simulatorWindow != null)
        {
            CloseSimulatorWindow();
            return;
        }

        try
        {
            // 注意：项目启用了 ConfigureAwait.Fody，必须显式 ConfigureAwait(true) 回到 WPF STA 主线程创建 Window
            if (!IsVirtualDeviceConnected)
            {
                var outputTargets = _container.Get<OutputTargetViewModel>();
                await outputTargets.EnsureAndToggleVirtualTargetAsync().ConfigureAwait(true);
            }

            var simVm = _container.Get<OsrSimulatorViewModel>();
            var simView = new OsrSimulatorView { DataContext = simVm };
            Stylet.Xaml.View.SetActionTarget(simView, simVm);

            var win = new Window
            {
                Title = "3D 虚拟设备实时预览（跟随游戏骨架）",
                Width = 460,
                Height = 580,
                MinWidth = 360,
                MinHeight = 420,
                Topmost = true,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = simView,
            };
            win.Closed += (_, _) =>
            {
                simView.DataContext = null;
                if (ReferenceEquals(_simulatorWindow, win))
                {
                    _simulatorWindow = null;
                    NotifyOfPropertyChange(nameof(IsSimulatorWindowOpen));
                    NotifyOfPropertyChange(nameof(SimulatorWindowButtonText));
                }
            };

            _simulatorWindow = win;
            win.Show();
            NotifyOfPropertyChange(nameof(IsSimulatorWindowOpen));
            NotifyOfPropertyChange(nameof(SimulatorWindowButtonText));
            RefreshVirtualDeviceTelemetry();
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "打开 3D 模拟器独立窗口失败");
            LaunchNotice = $"打开 3D 模拟器窗口失败：{ex.Message}";
        }
    }

    private void CloseSimulatorWindow()
    {
        if (_simulatorWindow == null)
            return;

        var win = _simulatorWindow;
        _simulatorWindow = null;
        try { win.Close(); } catch { }
        NotifyOfPropertyChange(nameof(IsSimulatorWindowOpen));
        NotifyOfPropertyChange(nameof(SimulatorWindowButtonText));
    }

    private void HandleSimulatorConnectionChanged()
    {
        if (_disposed)
            return;

        Execute.PostToUIThread(() =>
        {
            if (!_disposed)
                RefreshVirtualDeviceTelemetry();
        });
    }

    private void RefreshVirtualDeviceTelemetry()
    {
        NotifyOfPropertyChange(nameof(IsVirtualDeviceConnected));
        NotifyOfPropertyChange(nameof(VirtualDeviceButtonText));
        NotifyOfPropertyChange(nameof(VirtualStatusBrush));

        if (!IsVirtualDeviceConnected)
        {
            VirtualDeviceStatusText = "未连接（点右侧一键连接虚拟设备）";
            return;
        }

        var snap = _simulatorBus.GetLatestSnapshot();
        var cmd = string.IsNullOrWhiteSpace(snap.LastTCodeCommand) ? "待机" : snap.LastTCodeCommand;
        VirtualDeviceStatusText = $"已连接 · {snap.PacketsPerSecond:0} Hz · {cmd}";
    }

    public void OnToggleOverlay()
    {
        if (_overlayWindow != null)
        {
            CloseOverlay();
            return;
        }

        if (ConnectedGamePid <= 0)
        {
            LaunchNotice = "当前未检测到已连接的 Unity 游戏窗口，请先注入启动游戏";
            return;
        }

        _overlayWindow = new GameSkeletonOverlayWindow();
        _overlayWindow.NodePicked += HandleCanvasNodePicked;
        _overlayWindow.ReferenceNodePicked += HandleCanvasReferencePicked;
        _overlayWindow.ActiveAxisChanged += axis => ActiveAxis = axis;
        _overlayWindow.ShowMovingOnlyChanged += val =>
        {
            if (ShowMovingOnly != val)
                ShowMovingOnly = val;
        };
        _overlayWindow.ShowBonesChanged += val =>
        {
            if (ShowBones != val)
                ShowBones = val;
        };
        _overlayWindow.TopLongestNodeCountChanged += count =>
        {
            var nextSlider = count <= 0 ? MaxTopLongestSliderValue : Math.Clamp(count, 1, 50);
            if (TopLongestSliderValue != nextSlider)
                TopLongestSliderValue = nextSlider;
        };
        _overlayWindow.FreezeChanged += val =>
        {
            if (IsPickingFrozen != val)
                IsPickingFrozen = val;
        };
        _overlayWindow.BoxSelectModeChanged += val =>
        {
            if (IsBoxSelectMode != val)
                IsBoxSelectMode = val;
        };
        _overlayWindow.SelectionRegionChanged += HandleSelectionRegionChanged;
        _overlayWindow.ClearSelectionRegionRequested += OnClearSelectionRegion;
        _overlayWindow.QuickListPointerOverChanged += hovered =>
        {
            _overlayQuickListHovered = hovered;
            if (!hovered)
                OnHighlightNodeOrder(-1);
        };
        _overlayWindow.QuickListHoverNodeChanged += OnHighlightNodeOrder;
        _overlayWindow.QuickListNodePicked += OnBindNodeByOrder;
        _overlayWindow.QuickListRefPicked += OnSetRefNodeByOrder;
        _overlayWindow.ClickThroughChanged += ct =>
        {
            IsOverlayClickThrough = ct;
            if (ct && IsPickingFrozen)
                IsPickingFrozen = false;
            NotifyOfPropertyChange(nameof(OverlayModeButtonText));
            PushStateToDock();
        };
        _overlayWindow.OverlayClosedByUser += () =>
        {
            _overlayWindow = null;
            IsOverlayOpen = false;
            IsOverlayClickThrough = false;
            _autoPassThroughAfterPick = false;
            _overlayTopListVersion = -1;
            if (IsPickingFrozen)
                IsPickingFrozen = false;
            _engine?.SetSnapshotRate(ResolveDesiredSnapshotHz());
            NotifyOfPropertyChange(nameof(OverlayButtonText));
            NotifyOfPropertyChange(nameof(OverlayModeButtonText));
            PushStateToDock();
        };

        // 重新打开悬浮层时强制解除可能残留的定格态并刷入最新实时快照
        if (IsPickingFrozen)
            IsPickingFrozen = false;
        if (_latestLiveSnapshot != null)
            LatestSnapshot = _latestLiveSnapshot;

        IsOverlayOpen = true;
        IsOverlayClickThrough = false;
        _overlayTopListVersion = -1;
        _overlayWindow.Show();
        _overlayWindow.Activate();
        _dockWindow?.BringAboveOverlay();
        PushStateToOverlay();
        PushStateToDock();
        _engine?.SetSnapshotRate(60.0);
        NotifyOfPropertyChange(nameof(OverlayButtonText));
        NotifyOfPropertyChange(nameof(OverlayModeButtonText));
    }

    public void OnToggleOverlayClickThrough()
    {
        if (_overlayWindow == null)
        {
            OnToggleOverlay();
            return;
        }

        _autoPassThroughAfterPick = false;
        // 无论切入还是切出穿透，一律解除定格并同步最新实时快照，避免骨架停住不动
        if (IsPickingFrozen)
            IsPickingFrozen = false;
        if (_latestLiveSnapshot != null)
            LatestSnapshot = _latestLiveSnapshot;
        _overlayWindow.SetClickThrough(!_overlayWindow.IsClickThrough);
        _dockWindow?.BringAboveOverlay();
        PushStateToOverlay();
        PushStateToDock();
    }

    private void CloseOverlay()
    {
        if (_overlayWindow == null)
            return;

        var win = _overlayWindow;
        _overlayWindow = null;
        try { win.Close(); } catch { }
        IsOverlayOpen = false;
        IsOverlayClickThrough = false;
        _autoPassThroughAfterPick = false;
        _overlayTopListVersion = -1;
        if (IsPickingFrozen)
            IsPickingFrozen = false;
        _engine?.SetSnapshotRate(ResolveDesiredSnapshotHz());
        NotifyOfPropertyChange(nameof(OverlayButtonText));
        NotifyOfPropertyChange(nameof(OverlayModeButtonText));
        PushStateToDock();
    }

    public void OnSaveProfile()
    {
        var saved = EnsureEngine().SaveCurrentProfile(NewProfileName);
        if (saved == null)
        {
            LaunchNotice = "请先绑定至少一个骨骼点后再保存场景存档";
            return;
        }

        NewProfileName = string.Empty;
        RefreshProfilesList(saved.GameKey);
        LaunchNotice = $"已保存场景配置：{saved.Name}";
    }

    public void OnApplyProfile(GameSkeletonSceneProfile profile)
    {
        if (profile == null) return;
        var ok = EnsureEngine().ApplyProfile(profile);
        LaunchNotice = ok ? $"已应用配置：{profile.Name}" : $"当前画面未找到配置 [{profile.Name}] 对应的骨骼";
    }

    public void OnDeleteProfile(GameSkeletonSceneProfile profile)
    {
        if (profile == null) return;
        if (EnsureEngine().ProfileStore.DeleteProfile(profile.Id))
            RefreshProfilesList(_lastGameProfileKey);
    }

    private void PushActiveAxisSettings()
    {
        if (_syncingAxisFields || _loading)
            return;

        EnsureEngine().UpdateAxisSettings(
            ActiveAxis,
            ActiveProjectionMode,
            ActiveInvert,
            ActiveSmoothness,
            ActiveGain,
            ActiveMinOutput,
            ActiveMaxOutput);
    }

    private void LoadActiveAxisFields()
    {
        var cfg = _engine?.GetBinding(ActiveAxis) ?? new AxisBindingConfig { AxisName = ActiveAxis };
        _syncingAxisFields = true;
        ActiveProjectionMode = cfg.ProjectionMode;
        ActiveInvert = cfg.Invert;
        ActiveSmoothness = cfg.Smoothness;
        ActiveGain = cfg.Gain;
        ActiveMinOutput = cfg.MinOutput;
        ActiveMaxOutput = cfg.MaxOutput;
        ActiveBoundNodeText = cfg.IsBound
            ? $"{cfg.BoundNodeName}  ({cfg.BoundSkeleton} · #{cfg.BoundNodeOrder})"
            : "未绑定（在预览图、悬浮层或下方列表点击骨骼点）";
        ActiveHasRefNode = cfg.ReferenceNodeOrder >= 0;
        ActiveRefNodeText = ActiveHasRefNode
            ? $"{cfg.ReferenceNodeName} (#{cfg.ReferenceNodeOrder})"
            : "未设置（右键任意骨骼可设为参考锚点）";
        _syncingAxisFields = false;
    }

    private void SyncBindingsFromEngine()
    {
        if (_engine == null)
            return;

        var all = _engine.GetAllBindings();
        CurrentBindings = all;
        foreach (var item in AxisItems)
        {
            var cfg = all.FirstOrDefault(b => b.AxisName.Equals(item.AxisName, StringComparison.OrdinalIgnoreCase));
            item.IsSelected = item.AxisName.Equals(ActiveAxis, StringComparison.OrdinalIgnoreCase);
            item.IsBound = cfg?.IsBound ?? false;
            item.BoundSummary = cfg != null && cfg.IsBound ? cfg.BoundNodeName : "未绑定";
        }
        LoadActiveAxisFields();
        PushStateToOverlay();
        PushStateToDock();
    }

    private void HandleBindingsChanged()
    {
        if (_disposed) return;
        Execute.PostToUIThread(() =>
        {
            if (!_disposed)
                SyncBindingsFromEngine();
        });
    }

    private void HandleBoundScreenPositionsUpdated(IReadOnlyDictionary<int, (double Sx, double Sy)> positions)
    {
        if (_disposed || positions == null || positions.Count == 0)
            return;

        Volatile.Write(ref _pendingBoundPositions, positions);
        if (Interlocked.Exchange(ref _boundPosDispatchPending, 1) != 0)
            return;

        Execute.PostToUIThread(() =>
        {
            Interlocked.Exchange(ref _boundPosDispatchPending, 0);
            if (_disposed || IsPickingFrozen)
                return;

            var latest = Volatile.Read(ref _pendingBoundPositions);
            if (latest != null)
            {
                _overlayWindow?.UpdateLiveBoundScreenPositions(latest);
                _previewWindow?.UpdateLiveBoundScreenPositions(latest);
            }
        });
    }

    private void HandleSnapshotUpdated(SkeletonSnapshot snapshot)
    {
        if (_disposed) return;
        Execute.PostToUIThread(() =>
        {
            if (_disposed) return;
            _latestLiveSnapshot = snapshot;
            if (snapshot == null)
            {
                IsPickingFrozen = false;
                IsBoxSelectMode = false;
                if (SelectionRegion.HasValue)
                {
                    SelectionRegion = null;
                    NotifyOfPropertyChange(nameof(HasSelectionRegion));
                    NotifyOfPropertyChange(nameof(BoxSelectButtonText));
                }
                HighlightedNodeOrder = -1;
                _smoothedNodeRates.Clear();
                TopMovingNodes.Clear();
                NotifyOfPropertyChange(nameof(HasTopMovingNodes));
                LatestSnapshot = null;
                NodeTrajectoryScores = null;
                PreviewFrame = null;
                GameWindowTracker.StopCaptureSession();
                FilteredNodes.Clear();
                CloseOverlay();
                CloseDockWindow();
                return;
            }

            UpdateSmoothedRates(snapshot);

            // 定格选点期间保持当前显示快照不动，方便从容点击快速运动的节点
            if (IsPickingFrozen)
                return;

            LatestSnapshot = snapshot;
            var nowUtc = DateTime.UtcNow;
            if (_engine != null && ((nowUtc - _lastTrajectoryMetricsRefreshUtc).TotalMilliseconds >= 180 || NodeTrajectoryScores == null))
            {
                _lastTrajectoryMetricsRefreshUtc = nowUtc;
                NodeTrajectoryScores = _engine.GetNodeTrajectoryMetrics();
            }
            UpdateSkeletonFilterOptions(snapshot);
            RebuildTopMovingNodes(forceResort: false);
            if ((nowUtc - _lastFilteredListRebuildUtc).TotalMilliseconds >= 400 || FilteredNodes.Count == 0)
            {
                _lastFilteredListRebuildUtc = nowUtc;
                RebuildFilteredNodes();
            }
            PushStateToOverlay();
        });
    }

    private void HandleTelemetryUpdated(GameSkeletonTelemetry t)
    {
        if (_disposed) return;
        Execute.PostToUIThread(() =>
        {
            if (_disposed) return;

            IsBridgeConnected = t.IsBridgeConnected;
            IsDrivingNow = t.IsDriving;
            ConnectedGamePid = t.GameProcessId;
            if (IsAutoSelectEnabled != t.IsAutoSelectActive)
            {
                _syncingAutoSelect = true;
                IsAutoSelectEnabled = t.IsAutoSelectActive;
                _syncingAutoSelect = false;
            }
            if (t.IsBridgeConnected)
            {
                if (t.GameProcessId > 0)
                    EnsureDockWindow(t.GameProcessId);
                if (LaunchNotice.Contains("等待游戏加载骨架") || LaunchNotice.Contains("等待骨架上报"))
                {
                    LaunchNotice = t.NodeCount > 0
                        ? $"已连接 {(string.IsNullOrWhiteSpace(t.GameName) ? "游戏" : t.GameName)}，识别到 {t.NodeCount} 个节点"
                        : $"已连接 {(string.IsNullOrWhiteSpace(t.GameName) ? "游戏" : t.GameName)}（当前界面暂无骨架，进入角色场景后自动加载）";
                }
            }
            else
            {
                IsPickingFrozen = false;
                IsBoxSelectMode = false;
                if (SelectionRegion.HasValue)
                {
                    SelectionRegion = null;
                    NotifyOfPropertyChange(nameof(HasSelectionRegion));
                    NotifyOfPropertyChange(nameof(BoxSelectButtonText));
                }
                HighlightedNodeOrder = -1;
                _latestLiveSnapshot = null;
                _smoothedNodeRates.Clear();
                TopMovingNodes.Clear();
                NotifyOfPropertyChange(nameof(HasTopMovingNodes));
                if (IsOverlayOpen)
                    CloseOverlay();
                CloseDockWindow();
                if (LatestSnapshot != null)
                    LatestSnapshot = null;
                if (NodeTrajectoryScores != null)
                    NodeTrajectoryScores = null;
                if (PreviewFrame != null)
                    PreviewFrame = null;
                GameWindowTracker.StopCaptureSession();
            }
            ConnectedGameName = t.GameName;
            ConnectedSceneName = t.SceneName;
            ActiveSourceText = t.ActiveSource;
            NodeCount = t.NodeCount;
            MovingNodeCount = t.MovingNodeCount;
            SampleRateHz = t.SampleRateHz;
            ActiveProfileName = t.ActiveProfileName;
            LastError = t.LastError;

            if (!string.IsNullOrWhiteSpace(t.GameName) && !string.Equals(_lastGameProfileKey, t.GameName, StringComparison.OrdinalIgnoreCase))
            {
                _lastGameProfileKey = t.GameName;
                RefreshProfilesList(t.GameName);
            }

            foreach (var item in AxisItems)
            {
                if (t.AxisOutputs.TryGetValue(item.AxisName, out var v))
                    item.OutputPercent = v * 100.0;
            }

            if (t.AxisOutputs.TryGetValue(ActiveAxis, out var activeVal))
                ActiveOutputPercent = activeVal * 100.0;

            if (t.AxisPrincipalAngles.TryGetValue(ActiveAxis, out var deg))
                ActiveAngleText = $"{deg:F0}°";

            UpdateStatusBadges(t);
            PushStateToDock();
            NotifyOfPropertyChange(nameof(SummaryLineText));
        });
    }

    private void UpdateStatusBadges(GameSkeletonTelemetry t)
    {
        if (!string.IsNullOrWhiteSpace(t.LastError))
        {
            StatusBadgeText = "异常";
            StatusBadgeBrush = ErrorBrush;
            TabStatusContent = "异常";
            TabStatusForeground = ErrorBrush;
            return;
        }

        if (!IsListening)
        {
            StatusBadgeText = "已停止";
            StatusBadgeBrush = IdleBrush;
            TabStatusContent = string.Empty;
            TabStatusForeground = IdleBrush;
            return;
        }

        if (!t.IsBridgeConnected)
        {
            StatusBadgeText = "等待游戏";
            StatusBadgeBrush = IdleBrush;
            TabStatusContent = string.Empty;
            TabStatusForeground = IdleBrush;
            return;
        }

        if (t.IsYielded)
        {
            StatusBadgeText = $"已让位({t.YieldReason})";
            StatusBadgeBrush = YieldedBrush;
            TabStatusContent = "已让位";
            TabStatusForeground = YieldedBrush;
            return;
        }

        if (t.IsDriving)
        {
            StatusBadgeText = t.IsAutoSelectActive ? $"自动追踪 {t.SampleRateHz:0}Hz" : $"追踪中 {t.SampleRateHz:0}Hz";
            StatusBadgeBrush = DrivingBrush;
            TabStatusContent = $"追踪 {t.SampleRateHz:0}Hz";
            TabStatusForeground = DrivingBrush;
            return;
        }

        if (t.NodeCount == 0)
        {
            StatusBadgeText = "已连接 · 等待进场景";
            StatusBadgeBrush = ConnectedBrush;
            TabStatusContent = "已连接";
            TabStatusForeground = ConnectedBrush;
            return;
        }

        StatusBadgeText = t.IsAutoSelectActive ? "已连接 · 自动寻点" : "已连接 · 待选点";
        StatusBadgeBrush = ConnectedBrush;
        TabStatusContent = "已连接";
        TabStatusForeground = ConnectedBrush;
    }

    private void UpdateSkeletonFilterOptions(SkeletonSnapshot snap)
    {
        if (snap == null) return;
        var names = snap.Nodes
            .Select(n => n.Skeleton)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var desired = new List<string>(names.Count + 1) { "全部骨架" };
        desired.AddRange(names);

        if (SkeletonFilterOptions.Count == desired.Count && SkeletonFilterOptions.SequenceEqual(desired))
            return;

        var prev = SelectedSkeletonFilter;
        SkeletonFilterOptions.Clear();
        foreach (var d in desired)
            SkeletonFilterOptions.Add(d);

        SelectedSkeletonFilter = desired.Contains(prev) ? prev : "全部骨架";
    }

    private void UpdateSmoothedRates(SkeletonSnapshot snap)
    {
        if (snap == null)
            return;

        foreach (var n in snap.Nodes)
        {
            if (_smoothedNodeRates.TryGetValue(n.Order, out var prev))
                _smoothedNodeRates[n.Order] = prev * 0.65 + n.Rate * 0.35;
            else
                _smoothedNodeRates[n.Order] = n.Rate;
        }
    }

    private void RebuildTopMovingNodes(bool forceResort)
    {
        var snap = LatestSnapshot;
        if (snap == null || snap.Nodes.Count == 0)
        {
            if (TopMovingNodes.Count > 0)
            {
                TopMovingNodes.Clear();
                NotifyOfPropertyChange(nameof(HasTopMovingNodes));
            }
            return;
        }

        // 鼠标正悬停在快捷列表上时不重排，防止行顺序跳动导致点错
        if (!forceResort && (_panelQuickListHovered || _overlayQuickListHovered))
            return;

        var now = DateTime.UtcNow;
        if (!forceResort && TopMovingNodes.Count > 0 && (now - _lastTopListResortUtc).TotalMilliseconds < 1000)
            return;

        _lastTopListResortUtc = now;
        var skFilter = EffectiveSkeletonFilter;
        var scores = NodeTrajectoryScores;
        var selRect = SelectionRegion;
        var takeCount = TopLongestNodeCount > 0 ? Math.Clamp(TopLongestNodeCount, 1, 12) : 8;

        var top = snap.Nodes
            .Where(n => string.IsNullOrEmpty(skFilter) || string.Equals(n.Skeleton, skFilter, StringComparison.OrdinalIgnoreCase))
            .Where(n => !selRect.HasValue || (n.IsVisible && n.Kind != SkeletonNodeKind.Live2D
                        && n.ScreenX >= selRect.Value.Left && n.ScreenX <= selRect.Value.Right
                        && n.ScreenY >= selRect.Value.Top && n.ScreenY <= selRect.Value.Bottom))
            .Select(n => (
                Node: n,
                TrajScore: scores != null && scores.TryGetValue(n.Order, out var ts) ? ts : 0.0,
                SmoothRate: _smoothedNodeRates.TryGetValue(n.Order, out var r) ? r : n.Rate))
            .Where(x => x.TrajScore > 0.004 || x.SmoothRate >= 0.015)
            .OrderByDescending(x => x.TrajScore)
            .ThenByDescending(x => x.SmoothRate)
            .ThenBy(x => x.Node.Name, StringComparer.OrdinalIgnoreCase)
            .Take(takeCount)
            .ToList();

        TopMovingNodes.Clear();
        foreach (var (n, _, sr) in top)
        {
            TopMovingNodes.Add(new SkeletonNodeListItem
            {
                Order = n.Order,
                Name = n.Name,
                Skeleton = n.Skeleton,
                KindTag = n.Kind switch
                {
                    SkeletonNodeKind.Spine => "Spine",
                    SkeletonNodeKind.Live2D => "L2D",
                    _ => "3D",
                },
                Rate = sr,
            });
        }

        _topMovingListVersion++;
        NotifyOfPropertyChange(nameof(HasTopMovingNodes));
    }

    private void RebuildFilteredNodes()
    {
        FilteredNodes.Clear();
        var snap = LatestSnapshot;
        if (snap == null || snap.Nodes.Count == 0)
            return;

        var skFilter = EffectiveSkeletonFilter;
        var q = NodeSearchText?.Trim() ?? string.Empty;
        var scores = NodeTrajectoryScores;
        var selRect = SelectionRegion;

        var query = snap.Nodes
            .Where(n => string.IsNullOrEmpty(skFilter) || string.Equals(n.Skeleton, skFilter, StringComparison.OrdinalIgnoreCase))
            .Where(n => !selRect.HasValue || (n.IsVisible && n.Kind != SkeletonNodeKind.Live2D
                        && n.ScreenX >= selRect.Value.Left && n.ScreenX <= selRect.Value.Right
                        && n.ScreenY >= selRect.Value.Top && n.ScreenY <= selRect.Value.Bottom))
            .Where(n => string.IsNullOrEmpty(q)
                        || n.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || n.Skeleton.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || n.Slot.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Where(n => !ShowMovingOnly || n.Rate >= 0.02 || (scores != null && scores.TryGetValue(n.Order, out var ts) && ts > 0.004))
            .OrderByDescending(n => scores != null && scores.TryGetValue(n.Order, out var ts) ? ts : 0.0)
            .ThenByDescending(n => n.Rate)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase);

        var matches = (TopLongestNodeCount > 0 ? query.Take(TopLongestNodeCount) : query.Take(80));

        foreach (var n in matches)
        {
            FilteredNodes.Add(new SkeletonNodeListItem
            {
                Order = n.Order,
                Name = n.Name,
                Skeleton = n.Skeleton,
                KindTag = n.Kind switch
                {
                    SkeletonNodeKind.Spine => "Spine",
                    SkeletonNodeKind.Live2D => "L2D",
                    _ => "3D",
                },
                Rate = n.Rate,
            });
        }
    }

    private void RefreshProfilesList(string gameKey)
    {
        SceneProfiles.Clear();
        if (_engine == null)
            return;

        foreach (var p in _engine.ProfileStore.GetProfilesForGame(gameKey))
            SceneProfiles.Add(p);
    }

    private void TriggerPreviewCapture(bool forceRefresh = false)
    {
        if (_captureBusy || IsPickingFrozen || !CaptureGamePreview || !IsBridgeConnected || ConnectedGamePid <= 0)
            return;

        _captureBusy = true;
        var pid = ConnectedGamePid;
        var maxWidth = (IsPreviewWindowOpen || _panelPreviewZoom > 1.25 || PreviewCanvasHeight >= 360.0) ? 1440 : 720;
        _ = Task.Run(() =>
        {
            try
            {
                var frame = GameWindowTracker.CaptureClientFrame(pid, maxWidth: maxWidth, forceRefresh: forceRefresh);
                if (frame != null)
                {
                    Execute.PostToUIThread(() =>
                    {
                        if (!_disposed && CaptureGamePreview && !IsPickingFrozen)
                            PreviewFrame = frame;
                    });
                }
            }
            finally
            {
                _captureBusy = false;
            }
        });
    }

    private void PushStateToOverlay()
    {
        if (_overlayWindow == null)
            return;

        IReadOnlyList<SkeletonNodeListItem> topList = null;
        if (_overlayTopListVersion != _topMovingListVersion)
        {
            _overlayTopListVersion = _topMovingListVersion;
            topList = TopMovingNodes.Take(6).ToList();
        }

        _overlayWindow.UpdateState(
            ConnectedGamePid,
            LatestSnapshot,
            CurrentBindings,
            ActiveAxis,
            ShowMovingOnly,
            ShowBones,
            EffectiveSkeletonFilter,
            IsPickingFrozen,
            HighlightedNodeOrder,
            TopLongestNodeCount,
            NodeTrajectoryScores,
            SelectionRegion,
            IsBoxSelectMode,
            topList);
    }

    private void RegisterShortcuts(IShortcutManager shortcutManager)
    {
        if (shortcutManager == null)
            return;

        shortcutManager.RegisterAction("GameSkeleton::Drive::Toggle", () =>
            Execute.PostToUIThread(() => IsDrivingEnabled = !IsDrivingEnabled));

        shortcutManager.RegisterAction("GameSkeleton::Pick::ToggleFreeze", () =>
            Execute.PostToUIThread(OnToggleFreezePicking));

        shortcutManager.RegisterAction("GameSkeleton::Overlay::Toggle", () =>
            Execute.PostToUIThread(OnToggleOverlay));

        shortcutManager.RegisterAction("GameSkeleton::Overlay::TogglePickMode", () =>
            Execute.PostToUIThread(OnToggleOverlayClickThrough));

        shortcutManager.RegisterAction("GameSkeleton::AutoSelect::Toggle", () =>
            Execute.PostToUIThread(OnToggleAutoSelect));

        shortcutManager.RegisterAction("GameSkeleton::Range::ResetActive", () =>
            Execute.PostToUIThread(OnResetActiveRange));
    }

    public void Handle(SettingsMessage message)
    {
        const string key = "GameSkeleton";
        if (message.Action == SettingsAction.Saving)
        {
            message.Settings[key] = new JObject
            {
                [nameof(IsListening)] = IsListening,
                [nameof(IsDrivingEnabled)] = IsDrivingEnabled,
                [nameof(DataPort)] = DataPort,
                [nameof(CommandPort)] = CommandPort,
                [nameof(RigSourceMode)] = RigSourceMode.ToString(),
                [nameof(AutoYield)] = AutoYield,
                [nameof(AutoRestoreProfiles)] = AutoRestoreProfiles,
                [nameof(GamesRootFolder)] = GamesRootFolder,
                [nameof(CaptureGamePreview)] = CaptureGamePreview,
                [nameof(ShowBones)] = ShowBones,
                [nameof(ShowMovingOnly)] = ShowMovingOnly,
                [nameof(TopLongestNodeCount)] = TopLongestNodeCount,
                [nameof(AutoShowGameDock)] = AutoShowGameDock,
                [nameof(PreviewCanvasHeight)] = PreviewCanvasHeight,
                [nameof(IsAutoSelectEnabled)] = _autoSelectDefault,
            };
        }
        else if (message.Action == SettingsAction.Loading)
        {
            if (message.Settings[key] is not JObject obj)
                return;

            _loading = true;
            try
            {
                if (obj.TryGetValue<bool>(nameof(IsListening), out var listening)) IsListening = listening;
                if (obj.TryGetValue<bool>(nameof(IsDrivingEnabled), out var driving)) IsDrivingEnabled = driving;
                if (obj.TryGetValue<int>(nameof(DataPort), out var dataPort)) DataPort = Math.Clamp(dataPort, 1, 65535);
                if (obj.TryGetValue<int>(nameof(CommandPort), out var cmdPort)) CommandPort = Math.Clamp(cmdPort, 1, 65535);
                if (obj.TryGetValue<string>(nameof(RigSourceMode), out var rigStr) && Enum.TryParse<RigSourceMode>(rigStr, true, out var rigMode))
                    RigSourceMode = rigMode;
                if (obj.TryGetValue<bool>(nameof(AutoYield), out var autoYield)) AutoYield = autoYield;
                if (obj.TryGetValue<bool>(nameof(AutoRestoreProfiles), out var autoRestore)) AutoRestoreProfiles = autoRestore;
                if (obj.TryGetValue<string>(nameof(GamesRootFolder), out var folder)) GamesRootFolder = folder ?? string.Empty;
                if (obj.TryGetValue<bool>(nameof(CaptureGamePreview), out var cap)) CaptureGamePreview = cap;
                if (obj.TryGetValue<bool>(nameof(ShowBones), out var showBones)) ShowBones = showBones;
                if (obj.TryGetValue<bool>(nameof(ShowMovingOnly), out var movingOnly)) ShowMovingOnly = movingOnly;
                if (obj.TryGetValue<int>(nameof(TopLongestNodeCount), out var topN))
                    TopLongestSliderValue = topN <= 0 ? MaxTopLongestSliderValue : Math.Clamp(topN, 1, 50);
                if (obj.TryGetValue<bool>(nameof(AutoShowGameDock), out var autoDock)) AutoShowGameDock = autoDock;
                if (obj.TryGetValue<double>(nameof(PreviewCanvasHeight), out var prevH)) PreviewCanvasHeight = Math.Clamp(prevH, 180.0, 620.0);
                if (obj.TryGetValue<bool>(nameof(IsAutoSelectEnabled), out var autoSel))
                {
                    _autoSelectDefault = autoSel;
                    IsAutoSelectEnabled = autoSel;
                }
            }
            finally
            {
                _loading = false;
            }

            if (!string.IsNullOrWhiteSpace(GamesRootFolder) && Directory.Exists(GamesRootFolder))
                ScanGamesFolder();

            if (IsListening)
                StartBridge();
        }
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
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

        _previewTimer.Stop();
        GameWindowTracker.StopCaptureSession();
        _simulatorBus.ConnectionStateChanged -= HandleSimulatorConnectionChanged;
        CloseDockWindow();
        CloseOverlay();
        ClosePreviewWindow();
        CloseSimulatorWindow();
        _engine?.Dispose();
        _engine = null;
    }
}
