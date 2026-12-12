using MultiFunPlayer.GameSkeleton;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MultiFunPlayer.UI.Controls.Views;

/// <summary>
/// 始终置顶于游戏上方的紧凑可拖动选点悬浮窗：
/// - 启动并连上游戏后自动显示，游戏退出后自动关闭；
/// - 使用 WS_EX_NOACTIVATE 样式，点击按钮不抢占/最小化无边框全屏游戏；
/// - 拖动松手后自动按当前显示器工作区平滑吸附到最近的左/右/上屏幕边缘，并支持一键收起为极小边缘标签。
/// </summary>
internal partial class GameSkeletonDockWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const double EdgeMarginDip = 4.0;

    private static readonly SolidColorBrush DrivingBrush = CreateFrozenBrush(0x43, 0xA0, 0x47);
    private static readonly SolidColorBrush ConnectedBrush = CreateFrozenBrush(0x29, 0xB6, 0xF6);
    private static readonly SolidColorBrush FrozenBrush = CreateFrozenBrush(0xFF, 0xB3, 0x00);
    private static readonly SolidColorBrush PausedBrush = CreateFrozenBrush(0xEF, 0x6C, 0x00);
    private static readonly SolidColorBrush PickActiveBg = CreateFrozenBrush(0x15, 0x65, 0xC0);
    private static readonly SolidColorBrush PickPassBg = CreateFrozenBrush(0x26, 0x32, 0x38);
    private static readonly SolidColorBrush DriveOnBg = CreateFrozenBrush(0x1B, 0x5E, 0x20);
    private static readonly SolidColorBrush DriveOffBg = CreateFrozenBrush(0x4E, 0x34, 0x2E);
    private static readonly SolidColorBrush AutoOnBg = CreateFrozenBrush(0x00, 0x69, 0x5C);
    private static readonly SolidColorBrush AutoOnBorder = CreateFrozenBrush(0x4D, 0xB6, 0xAC);
    private static readonly SolidColorBrush AutoOffBg = CreateFrozenBrush(0x37, 0x47, 0x4F);
    private static readonly SolidColorBrush AutoOffBorder = CreateFrozenBrush(0x78, 0x90, 0x9C);

    private enum DockEdge { Right, Left, Top }

    private readonly DispatcherTimer _keepAliveTimer;
    private int _targetProcessId;
    private bool _positionedOnce;
    private bool _isCollapsed;
    private DockEdge _snappedEdge = DockEdge.Right;

    private bool _dragging;
    private Point _dragStartScreenDip;
    private double _dragStartLeft;
    private double _dragStartTop;

    public event Action ToggleAutoSelectRequested;
    public event Action PickRequested;
    public event Action FreezePickRequested;
    public event Action ToggleDriveRequested;
    public event Action CloseOverlayRequested;
    public event Action GameProcessExited;

    public GameSkeletonDockWindow()
    {
        InitializeComponent();

        _keepAliveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _keepAliveTimer.Tick += (_, _) => CheckTargetGameAlive();

        Loaded += OnDockLoaded;
        Closed += (_, _) => _keepAliveTimer.Stop();
    }

    private void OnDockLoaded(object sender, RoutedEventArgs e)
    {
        ApplyNoActivateStyle();
        PositionInitialNearGame();
        _keepAliveTimer.Start();
    }

    public void UpdateState(
        int processId,
        bool isOverlayOpen,
        bool isOverlayClickThrough,
        bool isFrozen,
        bool isDrivingEnabled,
        bool isDrivingNow,
        bool isAutoSelectActive,
        string boundLabel,
        int nodeCount)
    {
        _targetProcessId = processId;

        if (!_positionedOnce && IsLoaded && processId > 0)
            PositionInitialNearGame();

        // 状态指示灯颜色
        if (isFrozen)
            StatusDot.Fill = FrozenBrush;
        else if (!isDrivingEnabled)
            StatusDot.Fill = PausedBrush;
        else if (isDrivingNow)
            StatusDot.Fill = DrivingBrush;
        else
            StatusDot.Fill = ConnectedBrush;

        // 简要文字（当前绑定节点或可用骨骼数）
        if (!string.IsNullOrWhiteSpace(boundLabel))
            NodeSummaryText.Text = boundLabel;
        else if (nodeCount > 0)
            NodeSummaryText.Text = isAutoSelectActive ? $"自动寻点({nodeCount})" : $"骨骼 {nodeCount}";
        else
            NodeSummaryText.Text = "等待场景";

        // 自动/手动选点状态按钮
        AutoSelectButton.Content = isAutoSelectActive ? "自动选" : "手动";
        AutoSelectButton.Background = isAutoSelectActive ? AutoOnBg : AutoOffBg;
        AutoSelectButton.BorderBrush = isAutoSelectActive ? AutoOnBorder : AutoOffBorder;

        // 选点 / 穿透按钮状态
        if (!isOverlayOpen)
        {
            PickButton.Content = "选节点";
            PickButton.Background = PickActiveBg;
            HideOverlayButton.Visibility = Visibility.Collapsed;
        }
        else if (isOverlayClickThrough)
        {
            PickButton.Content = "选节点";
            PickButton.Background = PickActiveBg;
            HideOverlayButton.Visibility = Visibility.Visible;
        }
        else
        {
            PickButton.Content = "回游戏";
            PickButton.Background = PickPassBg;
            HideOverlayButton.Visibility = Visibility.Visible;
        }

        FreezeButton.Content = isFrozen ? "解冻" : "定格选";
        DriveButton.Content = isDrivingEnabled ? "驱动开" : "已暂停";
        DriveButton.Background = isDrivingEnabled ? DriveOnBg : DriveOffBg;
    }

    public void BringAboveOverlay()
    {
        if (!IsLoaded)
            return;

        Topmost = false;
        Topmost = true;
    }

    private void CheckTargetGameAlive()
    {
        if (_targetProcessId <= 0)
            return;

        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(_targetProcessId);
            if (!proc.HasExited)
                return;
        }
        catch { }

        GameProcessExited?.Invoke();
    }

    private void PositionInitialNearGame()
    {
        var work = GetCurrentMonitorWorkAreaDip();
        double targetTop = work.Top + work.Height * 0.22;
        double targetLeft = work.Right - Math.Max(ActualWidth, 260) - EdgeMarginDip;
        _snappedEdge = DockEdge.Right;

        if (_targetProcessId > 0 && GameWindowTracker.TryGetClientBounds(_targetProcessId, out var bounds)
            && !bounds.IsMinimized && bounds.WidthDip >= 200 && bounds.HeightDip >= 150)
        {
            var gameWork = GetMonitorWorkAreaForRectDip(bounds);
            work = gameWork;
            targetTop = Math.Clamp(bounds.TopDip + 56, work.Top + EdgeMarginDip, work.Bottom - Math.Max(ActualHeight, 44) - EdgeMarginDip);
            targetLeft = work.Right - Math.Max(ActualWidth, 260) - EdgeMarginDip;
        }

        Left = Math.Clamp(targetLeft, work.Left + EdgeMarginDip, Math.Max(work.Left + EdgeMarginDip, work.Right - Math.Max(ActualWidth, 60) - EdgeMarginDip));
        Top = Math.Clamp(targetTop, work.Top + EdgeMarginDip, Math.Max(work.Top + EdgeMarginDip, work.Bottom - Math.Max(ActualHeight, 40) - EdgeMarginDip));
        _positionedOnce = true;

        // 初次布局完成后精确贴边
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => SnapToNearestEdge(animate: false));
    }

    private void OnDragHandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        // 停止正在执行的贴边动画，避免跟手拖动被动画拉回
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);

        _dragging = true;
        _dragStartScreenDip = GetCursorPosDip();
        _dragStartLeft = Left;
        _dragStartTop = Top;
        DragHandle.CaptureMouse();
        e.Handled = true;
    }

    private void OnDragHandleMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
            return;

        var cur = GetCursorPosDip();
        Left = _dragStartLeft + (cur.X - _dragStartScreenDip.X);
        Top = _dragStartTop + (cur.Y - _dragStartScreenDip.Y);
    }

    private void OnDragHandleMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
            return;

        _dragging = false;
        DragHandle.ReleaseMouseCapture();
        SnapToNearestEdge(animate: true);
        e.Handled = true;
    }

    private void OnCollapseToggleClick(object sender, RoutedEventArgs e)
    {
        _isCollapsed = !_isCollapsed;
        ExpandedPanel.Visibility = _isCollapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapseButton.Content = _isCollapsed ? "›" : "‹";

        // 尺寸变化后重新贴合当前吸附边，保证不会飘离或超出屏幕
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => SnapToEdge(_snappedEdge, animate: true));
    }

    private void SnapToNearestEdge(bool animate)
    {
        var work = GetCurrentMonitorWorkAreaDip();
        var w = Math.Max(ActualWidth, 40);
        var h = Math.Max(ActualHeight, 32);

        var distLeft = Math.Abs(Left - work.Left);
        var distRight = Math.Abs((work.Right - w) - Left);
        var distTop = Math.Abs(Top - work.Top);

        DockEdge best;
        if (distTop < 48 && distTop <= distLeft && distTop <= distRight)
            best = DockEdge.Top;
        else
            best = distLeft <= distRight ? DockEdge.Left : DockEdge.Right;

        _snappedEdge = best;
        SnapToEdge(best, animate);
    }

    private void SnapToEdge(DockEdge edge, bool animate)
    {
        var work = GetCurrentMonitorWorkAreaDip();
        var w = Math.Max(ActualWidth, 40);
        var h = Math.Max(ActualHeight, 32);

        double targetLeft;
        double targetTop;

        switch (edge)
        {
            case DockEdge.Left:
                targetLeft = work.Left + EdgeMarginDip;
                targetTop = Math.Clamp(Top, work.Top + EdgeMarginDip, Math.Max(work.Top + EdgeMarginDip, work.Bottom - h - EdgeMarginDip));
                break;
            case DockEdge.Top:
                targetLeft = Math.Clamp(Left, work.Left + EdgeMarginDip, Math.Max(work.Left + EdgeMarginDip, work.Right - w - EdgeMarginDip));
                targetTop = work.Top + EdgeMarginDip;
                break;
            default: // Right
                targetLeft = Math.Max(work.Left + EdgeMarginDip, work.Right - w - EdgeMarginDip);
                targetTop = Math.Clamp(Top, work.Top + EdgeMarginDip, Math.Max(work.Top + EdgeMarginDip, work.Bottom - h - EdgeMarginDip));
                break;
        }

        if (!animate)
        {
            BeginAnimation(LeftProperty, null);
            BeginAnimation(TopProperty, null);
            Left = targetLeft;
            Top = targetTop;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(160));
        BeginAnimation(LeftProperty, new DoubleAnimation(Left, targetLeft, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        BeginAnimation(TopProperty, new DoubleAnimation(Top, targetTop, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        Left = targetLeft;
        Top = targetTop;
    }

    private Rect GetCurrentMonitorWorkAreaDip()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var hMon = hwnd != IntPtr.Zero
            ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)
            : MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTONEAREST);

        return GetMonitorRectDip(hMon);
    }

    private Rect GetMonitorWorkAreaForRectDip(GameClientBounds bounds)
    {
        var dpi = GetDpiScale();
        var centerPx = new POINT
        {
            X = (int)Math.Round((bounds.LeftDip + bounds.WidthDip * 0.5) * dpi.X),
            Y = (int)Math.Round((bounds.TopDip + bounds.HeightDip * 0.5) * dpi.Y),
        };
        var hMon = MonitorFromPoint(centerPx, MONITOR_DEFAULTTONEAREST);
        return GetMonitorRectDip(hMon);
    }

    private Rect GetMonitorRectDip(IntPtr hMon)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (hMon != IntPtr.Zero && GetMonitorInfoW(hMon, ref info))
        {
            var dpi = GetDpiScale();
            return new Rect(
                info.rcWork.Left / dpi.X,
                info.rcWork.Top / dpi.Y,
                (info.rcWork.Right - info.rcWork.Left) / dpi.X,
                (info.rcWork.Bottom - info.rcWork.Top) / dpi.Y);
        }

        return SystemParameters.WorkArea;
    }

    private Point GetCursorPosDip()
    {
        if (!GetCursorPos(out var pt))
            return new Point(Left, Top);
        var dpi = GetDpiScale();
        return new Point(pt.X / dpi.X, pt.Y / dpi.Y);
    }

    private (double X, double Y) GetDpiScale()
    {
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget != null)
        {
            var m = src.CompositionTarget.TransformToDevice;
            return (m.M11 > 0 ? m.M11 : 1.0, m.M22 > 0 ? m.M22 : 1.0);
        }
        return (1.0, 1.0);
    }

    private void ApplyNoActivateStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        style |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLong(hwnd, GWL_EXSTYLE, style);
    }

    private void OnAutoSelectToggleClick(object sender, RoutedEventArgs e) => ToggleAutoSelectRequested?.Invoke();
    private void OnPickClick(object sender, RoutedEventArgs e) => PickRequested?.Invoke();
    private void OnFreezeClick(object sender, RoutedEventArgs e) => FreezePickRequested?.Invoke();
    private void OnDriveToggleClick(object sender, RoutedEventArgs e) => ToggleDriveRequested?.Invoke();
    private void OnHideOverlayClick(object sender, RoutedEventArgs e) => CloseOverlayRequested?.Invoke();

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
}
