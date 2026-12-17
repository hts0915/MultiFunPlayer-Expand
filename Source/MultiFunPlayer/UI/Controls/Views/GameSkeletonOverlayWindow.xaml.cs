using MultiFunPlayer.GameSkeleton;
using MultiFunPlayer.UI.Controls.ViewModels;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MultiFunPlayer.UI.Controls.Views;

/// <summary>
/// 贴合目标游戏窗口客户区的透明置顶悬浮层：
/// - 点选模式：半透明骨架连线与发光关节点，左键直接点选绑定当前轴、右键设参考锚点；
/// - 穿透模式（WS_EX_TRANSPARENT）：鼠标完全透传给游戏，仅保留已绑定骨骼的轻量标记环。
/// </summary>
internal partial class GameSkeletonOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly DispatcherTimer _followTimer;
    private int _targetProcessId;
    private bool _isClickThrough;
    private bool _isFrozen;
    private bool _isBoxSelectMode;
    private bool _syncingAxis;

    public event Action<SkeletonNode> NodePicked;
    public event Action<SkeletonNode> ReferenceNodePicked;
    public event Action<string> ActiveAxisChanged;
    public event Action<bool> ShowMovingOnlyChanged;
    public event Action<bool> ShowBonesChanged;
    public event Action<int> TopLongestNodeCountChanged;
    public event Action<bool> FreezeChanged;
    public event Action<bool> BoxSelectModeChanged;
    public event Action<Rect?> SelectionRegionChanged;
    public event Action ClearSelectionRegionRequested;
    public event Action<int> QuickListHoverNodeChanged;
    public event Action<bool> QuickListPointerOverChanged;
    public event Action<int> QuickListNodePicked;
    public event Action<int> QuickListRefPicked;
    public event Action<bool> ClickThroughChanged;
    public event Action OverlayClosedByUser;

    public bool IsClickThrough => _isClickThrough;

    public GameSkeletonOverlayWindow()
    {
        InitializeComponent();

        AxisSelector.ItemsSource = GameSkeletonEngine.SupportedAxes;
        AxisSelector.SelectedItem = "L0";

        TopCountSlider.Value = 8;
        TopCountValueText.Text = "前 8 个";

        OverlayCanvas.NodePicked += node => NodePicked?.Invoke(node);
        OverlayCanvas.ReferenceNodePicked += node => ReferenceNodePicked?.Invoke(node);
        OverlayCanvas.SelectionRegionChanged += region =>
        {
            _isBoxSelectMode = false;
            OverlayCanvas.IsBoxSelectMode = false;
            SelectionRegionChanged?.Invoke(region);
        };

        _followTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _followTimer.Tick += (_, _) => SyncToGameWindow();
        Loaded += OnOverlayLoaded;
        Closed += (_, _) => _followTimer.Stop();
    }

    private void OnOverlayLoaded(object sender, RoutedEventArgs e)
    {
        ApplyExtendedWindowStyle();
        SyncToGameWindow();
        _followTimer.Start();
    }

    public void UpdateLiveBoundScreenPositions(IReadOnlyDictionary<int, (double Sx, double Sy)> positions)
        => OverlayCanvas?.UpdateLiveBoundScreenPositions(positions);

    public void UpdateState(
        int processId,
        SkeletonSnapshot snapshot,
        IReadOnlyList<AxisBindingConfig> bindings,
        string activeAxis,
        bool showMovingOnly,
        bool showBones,
        string skeletonFilter,
        bool isFrozen,
        int highlightedNodeOrder,
        int topLongestNodeCount,
        IReadOnlyDictionary<int, double> nodeTrajectoryScores,
        Rect? selectionRegion,
        bool isBoxSelectMode,
        IReadOnlyList<SkeletonNodeListItem> topMovingNodes)
    {
        var pidChanged = _targetProcessId != processId;
        _targetProcessId = processId;
        _isFrozen = isFrozen;
        _isBoxSelectMode = isBoxSelectMode;
        OverlayCanvas.IsFrozen = isFrozen;
        OverlayCanvas.IsBoxSelectMode = isBoxSelectMode;
        OverlayCanvas.SelectionRegion = selectionRegion;
        OverlayCanvas.HighlightedNodeOrder = highlightedNodeOrder;
        OverlayCanvas.Bindings = bindings;
        OverlayCanvas.ActiveAxis = activeAxis;
        OverlayCanvas.ShowMovingOnly = showMovingOnly;
        OverlayCanvas.ShowBones = showBones;
        OverlayCanvas.TopLongestNodeCount = topLongestNodeCount;
        OverlayCanvas.NodeTrajectoryScores = nodeTrajectoryScores;
        OverlayCanvas.SkeletonFilter = skeletonFilter;
        OverlayCanvas.Snapshot = snapshot;

        if (topMovingNodes != null)
        {
            QuickNodesControl.ItemsSource = topMovingNodes;
            QuickListEmptyText.Visibility = topMovingNodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        _syncingAxis = true;
        if (!string.IsNullOrEmpty(activeAxis) && !Equals(AxisSelector.SelectedItem, activeAxis))
            AxisSelector.SelectedItem = activeAxis;
        var sliderVal = topLongestNodeCount <= 0 ? GameSkeletonViewModel.MaxTopLongestSliderValue : Math.Clamp(topLongestNodeCount, 1, 50);
        if (Math.Abs(TopCountSlider.Value - sliderVal) > 0.1)
            TopCountSlider.Value = sliderVal;
        TopCountValueText.Text = topLongestNodeCount <= 0 ? "全部" : $"前 {topLongestNodeCount} 个";
        MovingOnlyCheck.IsChecked = showMovingOnly;
        ShowBonesCheck.IsChecked = showBones;
        FreezeButton.Content = isFrozen ? "解除定格" : "定格选点";
        BoxSelectButton.Content = isBoxSelectMode ? "取消框选" : (selectionRegion.HasValue ? "重框区域" : "框选区域");
        ClearBoxButton.Visibility = selectionRegion.HasValue ? Visibility.Visible : Visibility.Collapsed;
        _syncingAxis = false;

        UpdateQuickListVisibility();
        if (pidChanged || Visibility != Visibility.Visible)
            SyncToGameWindow();
    }

    public void SetClickThrough(bool clickThrough)
    {
        if (_isClickThrough == clickThrough)
            return;

        _isClickThrough = clickThrough;
        OverlayCanvas.OnlyShowBoundMarkers = clickThrough;
        ToolbarBorder.Visibility = clickThrough ? Visibility.Collapsed : Visibility.Visible;
        UpdateQuickListVisibility();
        ApplyExtendedWindowStyle();
        if (!clickThrough)
            Activate();
        ClickThroughChanged?.Invoke(clickThrough);
    }

    private void UpdateQuickListVisibility()
    {
        if (QuickListBorder == null || QuickListCheck == null)
            return;

        QuickListBorder.Visibility = !_isClickThrough && QuickListCheck.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SyncToGameWindow()
    {
        if (_targetProcessId <= 0)
        {
            if (Visibility == Visibility.Visible)
                Visibility = Visibility.Hidden;
            return;
        }

        if (!IsProcessAlive(_targetProcessId))
        {
            OverlayCanvas.Snapshot = null;
            OverlayCanvas.Bindings = null;
            OverlayClosedByUser?.Invoke();
            Close();
            return;
        }

        if (!GameWindowTracker.TryGetClientBounds(_targetProcessId, out var bounds)
            || bounds.IsMinimized
            || bounds.WidthDip < 32
            || bounds.HeightDip < 32)
        {
            if (Visibility == Visibility.Visible)
                Visibility = Visibility.Hidden;
            return;
        }

        if (Visibility != Visibility.Visible)
            Visibility = Visibility.Visible;

        if (Math.Abs(Left - bounds.LeftDip) > 0.5) Left = bounds.LeftDip;
        if (Math.Abs(Top - bounds.TopDip) > 0.5) Top = bounds.TopDip;
        if (Math.Abs(Width - bounds.WidthDip) > 0.5) Width = bounds.WidthDip;
        if (Math.Abs(Height - bounds.HeightDip) > 0.5) Height = bounds.HeightDip;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyExtendedWindowStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        style |= WS_EX_TOOLWINDOW;
        if (_isClickThrough)
            style |= WS_EX_TRANSPARENT;
        else
            style &= ~WS_EX_TRANSPARENT;

        SetWindowLong(hwnd, GWL_EXSTYLE, style);
    }

    private void OnAxisSelectorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingAxis)
            return;

        if (AxisSelector.SelectedItem is string axis)
        {
            OverlayCanvas.ActiveAxis = axis;
            ActiveAxisChanged?.Invoke(axis);
        }
    }

    private void OnFilterCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingAxis || !IsInitialized || OverlayCanvas == null || MovingOnlyCheck == null || ShowBonesCheck == null)
            return;

        var movingOnly = MovingOnlyCheck.IsChecked == true;
        var showBones = ShowBonesCheck.IsChecked == true;
        OverlayCanvas.ShowMovingOnly = movingOnly;
        OverlayCanvas.ShowBones = showBones;
        ShowMovingOnlyChanged?.Invoke(movingOnly);
        ShowBonesChanged?.Invoke(showBones);
    }

    private void OnTopCountSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingAxis || !IsInitialized || OverlayCanvas == null || TopCountValueText == null)
            return;

        var raw = (int)Math.Round(e.NewValue);
        var count = raw >= GameSkeletonViewModel.MaxTopLongestSliderValue ? 0 : Math.Clamp(raw, 1, 50);
        TopCountValueText.Text = count == 0 ? "全部" : $"前 {count} 个";
        OverlayCanvas.TopLongestNodeCount = count;
        TopLongestNodeCountChanged?.Invoke(count);
    }

    private void OnQuickListToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingAxis || !IsInitialized)
            return;
        UpdateQuickListVisibility();
    }

    private void OnQuickListMouseEnter(object sender, MouseEventArgs e) => QuickListPointerOverChanged?.Invoke(true);

    private void OnQuickListMouseLeave(object sender, MouseEventArgs e)
    {
        QuickListPointerOverChanged?.Invoke(false);
        QuickListHoverNodeChanged?.Invoke(-1);
    }

    private void OnQuickNodeItemMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkeletonNodeListItem item })
            QuickListHoverNodeChanged?.Invoke(item.Order);
    }

    private void OnQuickNodeItemMouseLeave(object sender, MouseEventArgs e)
        => QuickListHoverNodeChanged?.Invoke(-1);

    private void OnQuickNodeItemLeftClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkeletonNodeListItem item })
        {
            QuickListNodePicked?.Invoke(item.Order);
            e.Handled = true;
        }
    }

    private void OnQuickNodeItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkeletonNodeListItem item })
        {
            QuickListRefPicked?.Invoke(item.Order);
            e.Handled = true;
        }
    }

    private void OnFreezeToggleClick(object sender, RoutedEventArgs e)
    {
        _isFrozen = !_isFrozen;
        OverlayCanvas.IsFrozen = _isFrozen;
        FreezeButton.Content = _isFrozen ? "解除定格" : "定格选点";
        FreezeChanged?.Invoke(_isFrozen);
    }

    private void OnBoxSelectToggleClick(object sender, RoutedEventArgs e)
    {
        _isBoxSelectMode = !_isBoxSelectMode;
        OverlayCanvas.IsBoxSelectMode = _isBoxSelectMode;
        BoxSelectButton.Content = _isBoxSelectMode ? "取消框选" : (OverlayCanvas.SelectionRegion.HasValue ? "重框区域" : "框选区域");
        BoxSelectModeChanged?.Invoke(_isBoxSelectMode);
    }

    private void OnClearBoxClick(object sender, RoutedEventArgs e)
    {
        _isBoxSelectMode = false;
        OverlayCanvas.IsBoxSelectMode = false;
        OverlayCanvas.SelectionRegion = null;
        ClearBoxButton.Visibility = Visibility.Collapsed;
        BoxSelectButton.Content = "框选区域";
        ClearSelectionRegionRequested?.Invoke();
    }

    private void OnPassThroughClick(object sender, RoutedEventArgs e) => SetClickThrough(true);

    private void OnCloseOverlayClick(object sender, RoutedEventArgs e)
    {
        OverlayClosedByUser?.Invoke();
        Close();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && !_isClickThrough)
        {
            OnFreezeToggleClick(this, e);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_isBoxSelectMode)
            {
                OnBoxSelectToggleClick(this, e);
                e.Handled = true;
                return;
            }
            if (_isFrozen)
            {
                OnFreezeToggleClick(this, e);
                e.Handled = true;
                return;
            }
            SetClickThrough(true);
            e.Handled = true;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
