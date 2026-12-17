using MultiFunPlayer.GameSkeleton;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MultiFunPlayer.UI.Controls;

/// <summary>
/// 高性能 WPF 骨架可视化与交互选点画布：
/// 同时复用于「MultiFunPlayer 面板预览（叠加游戏截帧）」与「贴合游戏窗口的透明悬浮层」。
/// 使用 DrawingContext 直接绘制数百根骨骼连线与关节点，左键绑定当前轴、右键设参考锚点。
/// </summary>
internal sealed class SkeletonCanvasControl : FrameworkElement
{
    private static readonly Dictionary<string, Brush> AxisBrushes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["L0"] = CreateFrozenBrush(0x21, 0x96, 0xF3),
        ["L1"] = CreateFrozenBrush(0x43, 0xA0, 0x47),
        ["L2"] = CreateFrozenBrush(0xFB, 0x8C, 0x00),
        ["R0"] = CreateFrozenBrush(0x8E, 0x24, 0xAA),
        ["R1"] = CreateFrozenBrush(0xE5, 0x39, 0x35),
        ["R2"] = CreateFrozenBrush(0x00, 0x89, 0x7B),
    };

    private static readonly Brush PreviewBgBrush = CreateFrozenBrush(0x16, 0x1A, 0x22);
    private static readonly Brush EmptyTextBrush = CreateFrozenBrush(0xB0, 0xBE, 0xC5);
    private static readonly Brush StaticNodeBrush = CreateFrozenBrush(0x78, 0x90, 0x9C, 0xB8);
    private static readonly Brush MovingLowBrush = CreateFrozenBrush(0xFF, 0xCA, 0x28, 0xE6);
    private static readonly Brush MovingHighBrush = CreateFrozenBrush(0xFF, 0x52, 0x52, 0xFF);
    private static readonly Brush MovingGlowBrush = CreateFrozenBrush(0xFF, 0xC1, 0x07, 0x45);
    private static readonly Brush TopRankFillBrush = CreateFrozenBrush(0xFF, 0x6F, 0x00, 0xEB);
    private static readonly Pen TopRankBorderPen = CreateFrozenPen(CreateFrozenBrush(0xFF, 0xF5, 0x9D, 0xF0), 1.6);
    private static readonly Brush BoxMaskPreviewBrush = CreateFrozenBrush(0x00, 0x00, 0x00, 0x78);
    private static readonly Brush BoxMaskOverlayBrush = CreateFrozenBrush(0x00, 0x00, 0x00, 0x42);
    private static readonly Brush BoxDraftFillBrush = CreateFrozenBrush(0x00, 0xE5, 0xFF, 0x26);
    private static readonly Pen BoxRegionPen = CreateFrozenPen(CreateFrozenBrush(0x00, 0xE5, 0xFF, 0xEE), 1.8, dash: true);
    private static readonly Pen BoxDraftPen = CreateFrozenPen(CreateFrozenBrush(0x00, 0xE5, 0xFF, 0xFF), 2.0);
    private static readonly Brush BoxBadgeBgBrush = CreateFrozenBrush(0x00, 0x60, 0x64, 0xDC);
    private static readonly Brush HoverRingBrush = CreateFrozenBrush(0xFF, 0xFF, 0xFF);
    private static readonly Brush RefBrush = CreateFrozenBrush(0x00, 0xE5, 0xFF);
    private static readonly Brush TooltipBgBrush = CreateFrozenBrush(0x0E, 0x12, 0x1A, 0xDC);
    private static readonly Brush OverlayDimBrush = CreateFrozenBrush(0x00, 0x00, 0x00, 0x12);
    private static readonly Pen BoneEdgePen = CreateFrozenPen(CreateFrozenBrush(0x80, 0xDE, 0xEA, 0x78), 1.2);
    private static readonly Pen ActiveEdgePen = CreateFrozenPen(CreateFrozenBrush(0xFF, 0xD5, 0x4F, 0xCC), 1.8);
    private static readonly Pen HoverPen = CreateFrozenPen(HoverRingBrush, 2.2);
    private static readonly Pen RefPen = CreateFrozenPen(RefBrush, 1.8, dash: true);
    private static readonly Pen OverlayBorderPen = CreateFrozenPen(CreateFrozenBrush(0x29, 0xB6, 0xF6, 0xAA), 1.5, dash: true);
    private static readonly Pen FrozenBorderPen = CreateFrozenPen(CreateFrozenBrush(0xFF, 0xB3, 0x00, 0xDD), 2.2);
    private static readonly Pen MotionTrailPen = CreateFrozenPen(CreateFrozenBrush(0xFF, 0xCA, 0x28, 0xAA), 2.0);
    private static readonly Brush HighlightAccentBrush = CreateFrozenBrush(0x00, 0xE5, 0xFF);
    private static readonly Pen HighlightOuterPen = CreateFrozenPen(CreateFrozenBrush(0x00, 0xE5, 0xFF, 0xEE), 3.0);
    private static readonly Brush HighlightGlowBrush = CreateFrozenBrush(0x00, 0xE5, 0xFF, 0x40);
    private static readonly Brush FrozenBadgeBgBrush = CreateFrozenBrush(0xE6, 0x51, 0x00, 0xD8);
    private static readonly Typeface LabelTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public static readonly DependencyProperty SnapshotProperty =
        DependencyProperty.Register(nameof(Snapshot), typeof(SkeletonSnapshot), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSnapshotPropertyChanged));

    public static readonly DependencyProperty IsFrozenProperty =
        DependencyProperty.Register(nameof(IsFrozen), typeof(bool), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HighlightedNodeOrderProperty =
        DependencyProperty.Register(nameof(HighlightedNodeOrder), typeof(int), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BackgroundFrameProperty =
        DependencyProperty.Register(nameof(BackgroundFrame), typeof(BitmapSource), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BindingsProperty =
        DependencyProperty.Register(nameof(Bindings), typeof(IReadOnlyList<AxisBindingConfig>), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ActiveAxisProperty =
        DependencyProperty.Register(nameof(ActiveAxis), typeof(string), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata("L0", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowBonesProperty =
        DependencyProperty.Register(nameof(ShowBones), typeof(bool), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowMovingOnlyProperty =
        DependencyProperty.Register(nameof(ShowMovingOnly), typeof(bool), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SkeletonFilterProperty =
        DependencyProperty.Register(nameof(SkeletonFilter), typeof(string), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SearchFilterProperty =
        DependencyProperty.Register(nameof(SearchFilter), typeof(string), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsOverlayModeProperty =
        DependencyProperty.Register(nameof(IsOverlayMode), typeof(bool), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OnlyShowBoundMarkersProperty =
        DependencyProperty.Register(nameof(OnlyShowBoundMarkers), typeof(bool), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ZoomLevelProperty =
        DependencyProperty.Register(nameof(ZoomLevel), typeof(double), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender, OnZoomLevelPropertyChanged));

    public static readonly DependencyProperty TopLongestNodeCountProperty =
        DependencyProperty.Register(nameof(TopLongestNodeCount), typeof(int), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty NodeTrajectoryScoresProperty =
        DependencyProperty.Register(nameof(NodeTrajectoryScores), typeof(IReadOnlyDictionary<int, double>), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectionRegionProperty =
        DependencyProperty.Register(nameof(SelectionRegion), typeof(Rect?), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsBoxSelectModeProperty =
        DependencyProperty.Register(nameof(IsBoxSelectMode), typeof(bool), typeof(SkeletonCanvasControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public SkeletonSnapshot Snapshot
    {
        get => (SkeletonSnapshot)GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    public bool IsFrozen
    {
        get => (bool)GetValue(IsFrozenProperty);
        set => SetValue(IsFrozenProperty, value);
    }

    public int HighlightedNodeOrder
    {
        get => (int)GetValue(HighlightedNodeOrderProperty);
        set => SetValue(HighlightedNodeOrderProperty, value);
    }

    public BitmapSource BackgroundFrame
    {
        get => (BitmapSource)GetValue(BackgroundFrameProperty);
        set => SetValue(BackgroundFrameProperty, value);
    }

    public IReadOnlyList<AxisBindingConfig> Bindings
    {
        get => (IReadOnlyList<AxisBindingConfig>)GetValue(BindingsProperty);
        set => SetValue(BindingsProperty, value);
    }

    public string ActiveAxis
    {
        get => (string)GetValue(ActiveAxisProperty);
        set => SetValue(ActiveAxisProperty, value);
    }

    public bool ShowBones
    {
        get => (bool)GetValue(ShowBonesProperty);
        set => SetValue(ShowBonesProperty, value);
    }

    public bool ShowMovingOnly
    {
        get => (bool)GetValue(ShowMovingOnlyProperty);
        set => SetValue(ShowMovingOnlyProperty, value);
    }

    public string SkeletonFilter
    {
        get => (string)GetValue(SkeletonFilterProperty);
        set => SetValue(SkeletonFilterProperty, value);
    }

    public string SearchFilter
    {
        get => (string)GetValue(SearchFilterProperty);
        set => SetValue(SearchFilterProperty, value);
    }

    public bool IsOverlayMode
    {
        get => (bool)GetValue(IsOverlayModeProperty);
        set => SetValue(IsOverlayModeProperty, value);
    }

    public bool OnlyShowBoundMarkers
    {
        get => (bool)GetValue(OnlyShowBoundMarkersProperty);
        set => SetValue(OnlyShowBoundMarkersProperty, value);
    }

    public double ZoomLevel
    {
        get => (double)GetValue(ZoomLevelProperty);
        set => SetValue(ZoomLevelProperty, Math.Clamp(value, 1.0, MaxZoomLevel));
    }

    public int TopLongestNodeCount
    {
        get => (int)GetValue(TopLongestNodeCountProperty);
        set => SetValue(TopLongestNodeCountProperty, Math.Max(0, value));
    }

    public IReadOnlyDictionary<int, double> NodeTrajectoryScores
    {
        get => (IReadOnlyDictionary<int, double>)GetValue(NodeTrajectoryScoresProperty);
        set => SetValue(NodeTrajectoryScoresProperty, value);
    }

    public Rect? SelectionRegion
    {
        get => (Rect?)GetValue(SelectionRegionProperty);
        set => SetValue(SelectionRegionProperty, value);
    }

    public bool IsBoxSelectMode
    {
        get => (bool)GetValue(IsBoxSelectModeProperty);
        set => SetValue(IsBoxSelectModeProperty, value);
    }

    public event Action<SkeletonNode> NodePicked;
    public event Action<SkeletonNode> ReferenceNodePicked;
    public event Action<double> ZoomChanged;
    public event Action<Rect?> SelectionRegionChanged;

    private const int MaxTrailPoints = 24;
    private const double MinZoomLevel = 1.0;
    private const double MaxZoomLevel = 8.0;
    private readonly List<(SkeletonNode Node, Point ScreenPt)> _renderedNodes = [];
    private readonly Dictionary<int, Queue<(double Sx, double Sy)>> _trails = [];
    private readonly Dictionary<int, (double Sx, double Sy)> _liveBoundScreenPositions = [];
    private SkeletonNode _hoveredNode;
    private Point _hoveredPt;
    private Rect _viewportRect;
    private double _panX;
    private double _panY;
    private bool _isPanning;
    private bool _isLeftTracking;
    private bool _leftPanDragged;
    private bool _isDrawingBox;
    private Point _boxStartPt;
    private Point _boxCurrentPt;
    private Point _dragStartPos;
    private double _dragStartPanX;
    private double _dragStartPanY;

    private static void OnSnapshotPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkeletonCanvasControl ctrl)
            ctrl.RecordTrails(e.NewValue as SkeletonSnapshot);
    }

    private static void OnZoomLevelPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkeletonCanvasControl ctrl)
        {
            var z = Math.Clamp((double)e.NewValue, MinZoomLevel, MaxZoomLevel);
            if (z <= 1.001)
            {
                ctrl._panX = 0;
                ctrl._panY = 0;
            }
            ctrl.ZoomChanged?.Invoke(z);
        }
    }

    public void ZoomIn() => ZoomAtCenter(1.3);
    public void ZoomOut() => ZoomAtCenter(1.0 / 1.3);

    public void ResetZoom()
    {
        _panX = 0;
        _panY = 0;
        ZoomLevel = 1.0;
        InvalidateVisual();
    }

    private void ZoomAtCenter(double factor)
    {
        if (IsOverlayMode)
            return;

        var center = new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        ApplyZoomAtPoint(center, ZoomLevel * factor);
    }

    private void ApplyZoomAtPoint(Point anchor, double targetZoom)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        var nextZoom = Math.Clamp(targetZoom, MinZoomLevel, MaxZoomLevel);
        if (nextZoom <= 1.01)
        {
            _panX = 0;
            _panY = 0;
            ZoomLevel = 1.0;
            InvalidateVisual();
            return;
        }

        if (w > 2 && h > 2)
        {
            var baseRect = ComputeBaseViewportRect(w, h, Snapshot, BackgroundFrame);
            var curRect = ComputeZoomedViewportRect(w, h, baseRect, ZoomLevel);
            if (curRect.Width > 1 && curRect.Height > 1)
            {
                var u = (anchor.X - curRect.X) / curRect.Width;
                var v = (anchor.Y - curRect.Y) / curRect.Height;
                var nextW = baseRect.Width * nextZoom;
                var nextH = baseRect.Height * nextZoom;
                var nextX = anchor.X - u * nextW;
                var nextY = anchor.Y - v * nextH;
                _panX = nextX - (w - nextW) * 0.5;
                _panY = nextY - (h - nextH) * 0.5;
                ClampPan(w, h, baseRect, nextZoom);
            }
        }

        ZoomLevel = nextZoom;
        InvalidateVisual();
    }

    private void ClampPan(double w, double h, Rect baseRect, double zoom)
    {
        if (zoom <= 1.001)
        {
            _panX = 0;
            _panY = 0;
            return;
        }

        var rw = baseRect.Width * zoom;
        var rh = baseRect.Height * zoom;
        var maxPanX = Math.Max(0, (rw - Math.Min(w, baseRect.Width)) * 0.5);
        var maxPanY = Math.Max(0, (rh - Math.Min(h, baseRect.Height)) * 0.5);
        _panX = Math.Clamp(_panX, -maxPanX, maxPanX);
        _panY = Math.Clamp(_panY, -maxPanY, maxPanY);
    }

    public void UpdateLiveBoundScreenPositions(IReadOnlyDictionary<int, (double Sx, double Sy)> positions)
    {
        if (positions == null || positions.Count == 0)
            return;

        foreach (var (order, pos) in positions)
            _liveBoundScreenPositions[order] = pos;

        if (!IsFrozen)
            InvalidateVisual();
    }

    private void RecordTrails(SkeletonSnapshot snap)
    {
        if (snap == null || snap.Nodes.Count == 0)
        {
            _trails.Clear();
            _liveBoundScreenPositions.Clear();
            return;
        }

        if (IsFrozen)
            return;

        var active = new HashSet<int>(snap.Nodes.Count);
        foreach (var node in snap.Nodes)
        {
            if (!node.IsVisible || node.Kind == SkeletonNodeKind.Live2D)
                continue;

            active.Add(node.Order);
            if (!_trails.TryGetValue(node.Order, out var queue))
            {
                queue = new Queue<(double Sx, double Sy)>(MaxTrailPoints + 1);
                _trails[node.Order] = queue;
            }

            queue.Enqueue((node.ScreenX, node.ScreenY));
            while (queue.Count > MaxTrailPoints)
                queue.Dequeue();
        }

        if (_trails.Count > active.Count + 64)
        {
            foreach (var key in _trails.Keys.Where(k => !active.Contains(k)).ToList())
                _trails.Remove(key);
        }
    }

    public SkeletonCanvasControl()
    {
        ClipToBounds = true;
        Cursor = Cursors.Cross;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (IsOverlayMode || OnlyShowBoundMarkers)
            return;

        // 未放大时向下滚动放行给外层 ScrollViewer，避免锁死侧栏滚动
        if (e.Delta < 0 && ZoomLevel <= 1.001)
            return;

        var factor = e.Delta > 0 ? 1.22 : (1.0 / 1.22);
        ApplyZoomAtPoint(e.GetPosition(this), ZoomLevel * factor);
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (IsOverlayMode || OnlyShowBoundMarkers)
            return;

        if (e.ChangedButton == MouseButton.Middle)
        {
            if (e.ClickCount >= 2)
            {
                ResetZoom();
                e.Handled = true;
                return;
            }

            if (ZoomLevel > 1.001)
            {
                _isPanning = true;
                _dragStartPos = e.GetPosition(this);
                _dragStartPanX = _panX;
                _dragStartPanY = _panY;
                CaptureMouse();
                Cursor = Cursors.SizeAll;
                e.Handled = true;
            }
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton == MouseButton.Middle && _isPanning)
        {
            _isPanning = false;
            ReleaseMouseCapture();
            Cursor = Cursors.Cross;
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (OnlyShowBoundMarkers)
            return;

        var pos = e.GetPosition(this);
        if (_isDrawingBox)
        {
            _boxCurrentPt = pos;
            InvalidateVisual();
            return;
        }

        if (!IsOverlayMode && (_isPanning || _isLeftTracking))
        {
            var dx = pos.X - _dragStartPos.X;
            var dy = pos.Y - _dragStartPos.Y;
            if (_isLeftTracking && !_leftPanDragged && (dx * dx + dy * dy) >= 36.0)
            {
                _leftPanDragged = true;
                Cursor = Cursors.SizeAll;
            }

            if (_isPanning || _leftPanDragged)
            {
                _panX = _dragStartPanX + dx;
                _panY = _dragStartPanY + dy;
                if (ActualWidth > 2 && ActualHeight > 2)
                    ClampPan(ActualWidth, ActualHeight, ComputeBaseViewportRect(ActualWidth, ActualHeight, Snapshot, BackgroundFrame), ZoomLevel);
                InvalidateVisual();
                return;
            }
        }

        var nearest = FindNearestNode(pos, maxDistDip: IsOverlayMode ? 36.0 : 24.0, out var pt);
        if (nearest?.Order != _hoveredNode?.Order || (nearest != null && (Math.Abs(pt.X - _hoveredPt.X) > 0.5 || Math.Abs(pt.Y - _hoveredPt.Y) > 0.5)))
        {
            _hoveredNode = nearest;
            _hoveredPt = pt;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredNode != null)
        {
            _hoveredNode = null;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (OnlyShowBoundMarkers)
            return;

        var pos = e.GetPosition(this);
        // 框选模式 或 按住 Shift + 左键拖动：直接框选关注区域
        if (IsBoxSelectMode || (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            _isDrawingBox = true;
            _boxStartPt = pos;
            _boxCurrentPt = pos;
            CaptureMouse();
            Cursor = Cursors.Cross;
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (!IsOverlayMode && ZoomLevel > 1.001)
        {
            _isLeftTracking = true;
            _leftPanDragged = false;
            _dragStartPos = pos;
            _dragStartPanX = _panX;
            _dragStartPanY = _panY;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        TryPickAt(pos, e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isDrawingBox)
        {
            _isDrawingBox = false;
            ReleaseMouseCapture();
            Cursor = Cursors.Cross;
            CommitBoxSelection(_boxStartPt, e.GetPosition(this));
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (!_isLeftTracking)
            return;

        var wasDragged = _leftPanDragged;
        _isLeftTracking = false;
        _leftPanDragged = false;
        ReleaseMouseCapture();
        Cursor = Cursors.Cross;

        if (!wasDragged)
            TryPickAt(e.GetPosition(this), e);
        else
            e.Handled = true;
    }

    private void CommitBoxSelection(Point p1, Point p2)
    {
        if (_viewportRect.Width <= 4 || _viewportRect.Height <= 4)
            return;

        var x1 = Math.Clamp((p1.X - _viewportRect.X) / _viewportRect.Width, 0.0, 1.0);
        var y1 = Math.Clamp((p1.Y - _viewportRect.Y) / _viewportRect.Height, 0.0, 1.0);
        var x2 = Math.Clamp((p2.X - _viewportRect.X) / _viewportRect.Width, 0.0, 1.0);
        var y2 = Math.Clamp((p2.Y - _viewportRect.Y) / _viewportRect.Height, 0.0, 1.0);

        var left = Math.Min(x1, x2);
        var top = Math.Min(y1, y2);
        var w = Math.Abs(x2 - x1);
        var h = Math.Abs(y2 - y1);
        if (w < 0.015 || h < 0.015)
            return;

        var norm = new Rect(left, top, w, h);
        SelectionRegion = norm;
        SelectionRegionChanged?.Invoke(norm);
    }

    private void TryPickAt(Point pos, MouseButtonEventArgs e)
    {
        var hit = FindNearestNode(pos, maxDistDip: IsOverlayMode ? 40.0 : 26.0, out var pt);
        if (hit != null)
        {
            _hoveredNode = hit;
            _hoveredPt = pt;
            NodePicked?.Invoke(hit);
            e.Handled = true;
            InvalidateVisual();
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (OnlyShowBoundMarkers)
            return;

        var pos = e.GetPosition(this);
        var hit = FindNearestNode(pos, maxDistDip: IsOverlayMode ? 40.0 : 26.0, out _);
        if (hit != null)
        {
            ReferenceNodePicked?.Invoke(hit);
            e.Handled = true;
            InvalidateVisual();
        }
    }

    private bool TryGetTrailCentroid(int order, out Point centroidPt)
    {
        centroidPt = default;
        if (!_trails.TryGetValue(order, out var trail) || trail.Count < 2)
            return false;

        double sumX = 0, sumY = 0;
        int n = 0;
        foreach (var (sx, sy) in trail)
        {
            sumX += sx;
            sumY += sy;
            n++;
        }

        if (n == 0)
            return false;

        centroidPt = new Point(
            _viewportRect.X + (sumX / n) * _viewportRect.Width,
            _viewportRect.Y + (sumY / n) * _viewportRect.Height);
        return true;
    }

    private double EffectiveDistanceToNode(Point cursor, SkeletonNode node, Point livePt)
    {
        var dx = livePt.X - cursor.X;
        var dy = livePt.Y - cursor.Y;
        var distLive = Math.Sqrt(dx * dx + dy * dy);

        // 方案 B：同时计算鼠标到运动轨迹中心点的距离，取较小值，放轨迹中间即可稳稳点中
        if (node.Rate >= 0.02 && TryGetTrailCentroid(node.Order, out var centroid))
        {
            var cdx = centroid.X - cursor.X;
            var cdy = centroid.Y - cursor.Y;
            var distCentroid = Math.Sqrt(cdx * cdx + cdy * cdy);
            return Math.Min(distLive, distCentroid);
        }

        return distLive;
    }

    private SkeletonNode FindNearestNode(Point cursor, double maxDistDip, out Point bestPt)
    {
        bestPt = default;
        SkeletonNode best = null;
        var bestScore = double.MaxValue;

        // 方案 B：滞回磁吸锁定 — 若当前已吸附的节点仍在扩大容差圈内，赋予显著粘性避免按下瞬间脱靶
        SkeletonNode lockedCandidate = null;
        Point lockedPt = default;
        double lockedDist = double.MaxValue;
        var stickyRadius = maxDistDip * 1.65;

        for (int i = 0; i < _renderedNodes.Count; i++)
        {
            var (node, pt) = _renderedNodes[i];
            var dist = EffectiveDistanceToNode(cursor, node, pt);

            if (_hoveredNode != null && node.Order == _hoveredNode.Order && dist <= stickyRadius)
            {
                lockedCandidate = node;
                lockedPt = pt;
                lockedDist = dist;
            }

            if (dist > maxDistDip)
                continue;

            // 运动中的骨骼获得优先吸附权，更容易点中身体部位而非静止背景节点
            var score = dist - (node.Rate > 0.025 ? 5.0 : 0.0);
            if (score < bestScore)
            {
                bestScore = score;
                best = node;
                bestPt = pt;
            }
        }

        if (lockedCandidate != null)
        {
            // 仅当有其他节点明显更近（超过 10px 优势）时才释放当前磁吸锁定
            if (best == null || best.Order == lockedCandidate.Order || bestScore + 10.0 >= lockedDist)
            {
                bestPt = lockedPt;
                return lockedCandidate;
            }
        }

        return best;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _renderedNodes.Clear();

        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 2 || h <= 2)
            return;

        var snap = Snapshot;
        var frame = BackgroundFrame;
        _viewportRect = ComputeViewportRect(w, h, snap, frame);

        if (IsOverlayMode)
        {
            if (!OnlyShowBoundMarkers)
            {
                // 极淡底色保证悬浮选点层可接收鼠标命中，同时不遮挡游戏画面
                dc.DrawRectangle(OverlayDimBrush, null, new Rect(0, 0, w, h));
                dc.DrawRectangle(null, IsFrozen ? FrozenBorderPen : OverlayBorderPen, new Rect(1, 1, Math.Max(0, w - 2), Math.Max(0, h - 2)));
            }
        }
        else
        {
            dc.DrawRectangle(PreviewBgBrush, null, new Rect(0, 0, w, h));
            if (frame != null)
                dc.DrawImage(frame, _viewportRect);
            if (IsFrozen)
                dc.DrawRectangle(null, FrozenBorderPen, new Rect(1, 1, Math.Max(0, w - 2), Math.Max(0, h - 2)));
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (snap == null)
        {
            if (!IsOverlayMode)
                DrawCenteredHint(dc, w, h, "等待游戏骨架桥接连接…\n通过上方「注入启动」启动 Unity Mono 游戏后，骨架将实时显示在此处", dpi);
            return;
        }

        if (snap.Nodes.Count == 0)
        {
            if (!IsOverlayMode)
            {
                var label = string.IsNullOrWhiteSpace(snap.GameName) ? "Unity 游戏" : snap.GameName;
                var scene = string.IsNullOrWhiteSpace(snap.SceneName) ? "" : $" · 场景 {snap.SceneName}";
                DrawCenteredHint(dc, w, h, $"已连接 {label}{scene}\n当前画面暂无可识别骨架（如在标题/加载页，进入游玩场景后自动显示）", dpi);
            }
            return;
        }

        // 建立轴绑定与参考锚点索引
        var boundByOrder = new Dictionary<int, List<string>>();
        var refByOrder = new Dictionary<int, List<string>>();
        if (Bindings != null)
        {
            foreach (var b in Bindings)
            {
                if (b.BoundNodeOrder >= 0)
                {
                    if (!boundByOrder.TryGetValue(b.BoundNodeOrder, out var list))
                        boundByOrder[b.BoundNodeOrder] = list = [];
                    list.Add(b.AxisName);
                }

                if (b.ReferenceNodeOrder >= 0)
                {
                    if (!refByOrder.TryGetValue(b.ReferenceNodeOrder, out var rlist))
                        refByOrder[b.ReferenceNodeOrder] = rlist = [];
                    rlist.Add(b.AxisName);
                }
            }
        }

        // 计算位置并过滤可见节点
        var posByOrder = new Dictionary<int, (SkeletonNode Node, Point Pt)>(snap.Nodes.Count);
        var boundOrRefList = new List<(SkeletonNode Node, Point Pt)>();
        var candidateList = new List<(SkeletonNode Node, Point Pt)>(snap.Nodes.Count);
        var skFilter = SkeletonFilter?.Trim() ?? string.Empty;
        var textFilter = SearchFilter?.Trim() ?? string.Empty;

        foreach (var node in snap.Nodes)
        {
            if (!node.IsVisible || node.Kind == SkeletonNodeKind.Live2D)
                continue;

            var sx = node.ScreenX;
            var sy = node.ScreenY;
            if (!IsFrozen && _liveBoundScreenPositions.TryGetValue(node.Order, out var livePos))
            {
                sx = livePos.Sx;
                sy = livePos.Sy;
            }

            var pt = new Point(
                _viewportRect.X + sx * _viewportRect.Width,
                _viewportRect.Y + sy * _viewportRect.Height);

            posByOrder[node.Order] = (node, pt);

            var isBound = boundByOrder.ContainsKey(node.Order);
            var isRef = refByOrder.ContainsKey(node.Order);

            if (OnlyShowBoundMarkers && !isBound && !isRef)
                continue;

            if (isBound || isRef)
            {
                boundOrRefList.Add((node, pt));
                continue;
            }

            if (!string.IsNullOrEmpty(skFilter) && !string.Equals(node.Skeleton, skFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrEmpty(textFilter)
                && !node.Name.Contains(textFilter, StringComparison.OrdinalIgnoreCase)
                && !node.Skeleton.Contains(textFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (ShowMovingOnly && node.Rate < 0.025)
                continue;

            if (SelectionRegion is Rect selRect)
            {
                if (sx < selRect.Left || sx > selRect.Right || sy < selRect.Top || sy > selRect.Bottom)
                    continue;
            }

            candidateList.Add((node, pt));
        }

        // 0. 绘制框选遮罩与框选区域虚线框（突出框内骨架）
        if (!OnlyShowBoundMarkers && SelectionRegion is Rect activeReg)
        {
            var boxPx = new Rect(
                _viewportRect.X + activeReg.X * _viewportRect.Width,
                _viewportRect.Y + activeReg.Y * _viewportRect.Height,
                activeReg.Width * _viewportRect.Width,
                activeReg.Height * _viewportRect.Height);
            var maskBrush = IsOverlayMode ? BoxMaskOverlayBrush : BoxMaskPreviewBrush;
            // 四边遮罩暗化框外区域
            if (boxPx.Top > 0)
                dc.DrawRectangle(maskBrush, null, new Rect(0, 0, w, Math.Min(h, boxPx.Top)));
            if (boxPx.Bottom < h)
                dc.DrawRectangle(maskBrush, null, new Rect(0, Math.Max(0, boxPx.Bottom), w, Math.Max(0, h - boxPx.Bottom)));
            var midTop = Math.Max(0, boxPx.Top);
            var midBot = Math.Min(h, boxPx.Bottom);
            var midH = Math.Max(0, midBot - midTop);
            if (midH > 0)
            {
                if (boxPx.Left > 0)
                    dc.DrawRectangle(maskBrush, null, new Rect(0, midTop, Math.Min(w, boxPx.Left), midH));
                if (boxPx.Right < w)
                    dc.DrawRectangle(maskBrush, null, new Rect(Math.Max(0, boxPx.Right), midTop, Math.Max(0, w - boxPx.Right), midH));
            }
            dc.DrawRectangle(null, BoxRegionPen, boxPx);
            var tag = new FormattedText("框选区域", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 10, Brushes.White, dpi);
            var tagRect = new Rect(Math.Clamp(boxPx.Left, 4, Math.Max(4, w - tag.Width - 12)), Math.Max(4, boxPx.Top - tag.Height - 6), tag.Width + 10, tag.Height + 4);
            dc.DrawRoundedRectangle(BoxBadgeBgBrush, null, tagRect, 4, 4);
            dc.DrawText(tag, new Point(tagRect.X + 5, tagRect.Y + 2));
        }

        // 若启用了「长轨迹前 N 个点」筛选，则只保留轨迹最长的 N 个候选点（已绑定/锚点始终保留）
        var topLimit = !OnlyShowBoundMarkers ? TopLongestNodeCount : 0;
        var topRankByOrder = new Dictionary<int, int>();
        List<(SkeletonNode Node, Point Pt)> keptCandidates;
        if (topLimit > 0 && candidateList.Count > 0)
        {
            var scored = new List<(SkeletonNode Node, Point Pt, double Score)>(candidateList.Count);
            var anyMoving = false;
            foreach (var item in candidateList)
            {
                var sc = GetEffectiveTrajectoryScore(item.Node);
                if (sc > 0.004)
                    anyMoving = true;
                scored.Add((item.Node, item.Pt, sc));
            }

            if (anyMoving)
            {
                scored = scored
                    .Where(x => x.Score > 0.004)
                    .OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.Node.Rate)
                    .Take(topLimit)
                    .ToList();
            }
            else
            {
                scored = scored
                    .OrderByDescending(x => x.Node.Rate)
                    .ThenBy(x => x.Node.Order)
                    .Take(topLimit)
                    .ToList();
            }

            keptCandidates = new List<(SkeletonNode Node, Point Pt)>(scored.Count);
            for (int r = 0; r < scored.Count; r++)
            {
                keptCandidates.Add((scored[r].Node, scored[r].Pt));
                topRankByOrder[scored[r].Node.Order] = r + 1;
            }
        }
        else
        {
            keptCandidates = candidateList;
        }

        var visibleList = new List<(SkeletonNode Node, Point Pt)>(boundOrRefList.Count + keptCandidates.Count);
        var visibleOrders = new HashSet<int>(boundOrRefList.Count + keptCandidates.Count);
        foreach (var item in boundOrRefList)
        {
            visibleList.Add(item);
            visibleOrders.Add(item.Node.Order);
            _renderedNodes.Add(item);
        }
        foreach (var item in keptCandidates)
        {
            visibleList.Add(item);
            visibleOrders.Add(item.Node.Order);
            _renderedNodes.Add(item);
        }

        // 1. 绘制父子骨骼连线（启用 Top-N 筛选时仅连已保留节点，避免满屏杂线遮挡选点）
        if (ShowBones && !OnlyShowBoundMarkers)
        {
            foreach (var (node, pt) in visibleList)
            {
                if (node.ParentOrder >= 0 && posByOrder.TryGetValue(node.ParentOrder, out var parent))
                {
                    if (topLimit > 0 && !visibleOrders.Contains(node.ParentOrder))
                        continue;
                    var active = node.Rate > 0.05 || parent.Node.Rate > 0.05;
                    dc.DrawLine(active ? ActiveEdgePen : BoneEdgePen, parent.Pt, pt);
                }
            }
        }

        // 2. 绘制跟踪点到参考锚点的连线
        if (Bindings != null)
        {
            foreach (var b in Bindings)
            {
                if (b.BoundNodeOrder >= 0 && b.ReferenceNodeOrder >= 0
                    && posByOrder.TryGetValue(b.BoundNodeOrder, out var tracked)
                    && posByOrder.TryGetValue(b.ReferenceNodeOrder, out var anchor))
                {
                    dc.DrawLine(RefPen, anchor.Pt, tracked.Pt);
                }
            }
        }

        // 2.5 绘制运动节点的近期轨迹线（定格选点或启用长轨迹筛选时清晰展示每条运动轨迹）
        if (!OnlyShowBoundMarkers)
        {
            foreach (var (node, _) in visibleList)
            {
                if (topLimit == 0 && node.Rate < 0.025 && !boundByOrder.ContainsKey(node.Order))
                    continue;

                if (!_trails.TryGetValue(node.Order, out var trail) || trail.Count < 2)
                    continue;

                Point? prev = null;
                foreach (var (tsx, tsy) in trail)
                {
                    var cur = new Point(
                        _viewportRect.X + tsx * _viewportRect.Width,
                        _viewportRect.Y + tsy * _viewportRect.Height);

                    if (prev.HasValue)
                    {
                        var dx = cur.X - prev.Value.X;
                        var dy = cur.Y - prev.Value.Y;
                        if (dx * dx + dy * dy > 1.5)
                            dc.DrawLine(MotionTrailPen, prev.Value, cur);
                    }
                    prev = cur;
                }
            }
        }

        // 3. 绘制普通骨骼点（Top-N 筛选时绘制带编号的大号发光点，方便一眼点选）
        if (!OnlyShowBoundMarkers)
        {
            foreach (var (node, pt) in visibleList)
            {
                if (boundByOrder.ContainsKey(node.Order) || refByOrder.ContainsKey(node.Order))
                    continue;

                if (topLimit > 0 && topRankByOrder.TryGetValue(node.Order, out var rank))
                {
                    dc.DrawEllipse(MovingGlowBrush, null, pt, 12.5, 12.5);
                    dc.DrawEllipse(TopRankFillBrush, TopRankBorderPen, pt, 8.2, 8.2);
                    var rankText = new FormattedText(rank.ToString(CultureInfo.InvariantCulture),
                        CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 9.5, Brushes.White, dpi);
                    dc.DrawText(rankText, new Point(pt.X - rankText.Width * 0.5, pt.Y - rankText.Height * 0.5));
                }
                else if (node.Rate > 0.025)
                {
                    var heat = Math.Clamp(node.Rate / 2.5, 0.0, 1.0);
                    var r = 3.0 + heat * 3.5;
                    dc.DrawEllipse(MovingGlowBrush, null, pt, r + 4.5, r + 4.5);
                    dc.DrawEllipse(heat > 0.45 ? MovingHighBrush : MovingLowBrush, null, pt, r, r);
                }
                else
                {
                    dc.DrawEllipse(StaticNodeBrush, null, pt, 2.4, 2.4);
                }
            }
        }

        // 4. 绘制参考锚点标记
        foreach (var (order, axes) in refByOrder)
        {
            if (!posByOrder.TryGetValue(order, out var item))
                continue;

            dc.DrawEllipse(null, RefPen, item.Pt, 9, 9);
            DrawTag(dc, item.Pt + new Vector(11, -9), $"锚点({string.Join("/", axes)}) {item.Node.Name}", RefBrush, dpi);
        }

        // 5. 绘制已绑定轴的彩色圆环与标签
        foreach (var (order, axes) in boundByOrder)
        {
            if (!posByOrder.TryGetValue(order, out var item))
                continue;

            var primaryAxis = axes[0];
            var brush = AxisBrushes.TryGetValue(primaryAxis, out var b) ? b : AxisBrushes["L0"];
            var ringPen = CreateFrozenPen(brush, 2.6);
            dc.DrawEllipse(null, ringPen, item.Pt, 11, 11);
            dc.DrawEllipse(brush, null, item.Pt, 3.6, 3.6);
            DrawTag(dc, item.Pt + new Vector(13, -10), $"{string.Join("/", axes)} · {item.Node.Name}", brush, dpi);
        }

        // 5.5 绘制来自活跃节点快捷列表的联动高亮环（方案 C）
        if (!OnlyShowBoundMarkers && HighlightedNodeOrder >= 0 && posByOrder.TryGetValue(HighlightedNodeOrder, out var extHi))
        {
            dc.DrawEllipse(HighlightGlowBrush, HighlightOuterPen, extHi.Pt, 18, 18);
            dc.DrawEllipse(HighlightAccentBrush, null, extHi.Pt, 4.5, 4.5);
            DrawTag(dc, extHi.Pt + new Vector(20, -10), $"定位: {extHi.Node.Name} ({extHi.Node.Rate:F2})", HighlightAccentBrush, dpi);
        }

        // 6. 绘制鼠标悬停高亮环与详情提示
        if (!OnlyShowBoundMarkers && _hoveredNode != null && posByOrder.TryGetValue(_hoveredNode.Order, out var hovered))
        {
            dc.DrawEllipse(null, HoverPen, hovered.Pt, 14, 14);
            var axisHint = string.IsNullOrEmpty(ActiveAxis) ? "L0" : ActiveAxis;
            var rankPrefix = topRankByOrder.TryGetValue(hovered.Node.Order, out var rIdx) ? $"#{rIdx} 长轨迹 · " : string.Empty;
            var tip = $"{rankPrefix}{hovered.Node.Name}  [{hovered.Node.Skeleton}]\n速率 {hovered.Node.Rate:F2} · 左键绑定 {axisHint} / 右键设锚点";
            DrawTooltip(dc, hovered.Pt, tip, w, h, dpi);
        }

        // 7. 定格选点提示徽章
        if (IsFrozen && !OnlyShowBoundMarkers)
        {
            var badge = new FormattedText("已定格选点 · 点击骨骼绑定后自动解冻（Space 切换）",
                CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 11, Brushes.White, dpi);
            var bw = badge.Width + 16;
            var bh = badge.Height + 6;
            var bx = (w - bw) * 0.5;
            var by = IsOverlayMode ? h - bh - 14 : 6;
            dc.DrawRoundedRectangle(FrozenBadgeBgBrush, null, new Rect(bx, by, bw, bh), 10, 10);
            dc.DrawText(badge, new Point(bx + 8, by + 3));
        }

        // 7.2 正在拖拽的新框选橡皮筋 + 框选模式提示徽章
        if (!OnlyShowBoundMarkers && _isDrawingBox)
        {
            var draftRect = new Rect(
                Math.Min(_boxStartPt.X, _boxCurrentPt.X),
                Math.Min(_boxStartPt.Y, _boxCurrentPt.Y),
                Math.Abs(_boxCurrentPt.X - _boxStartPt.X),
                Math.Abs(_boxCurrentPt.Y - _boxStartPt.Y));
            dc.DrawRectangle(BoxDraftFillBrush, BoxDraftPen, draftRect);
        }

        if (!OnlyShowBoundMarkers && IsBoxSelectMode)
        {
            var boxHint = new FormattedText("框选模式 · 按住左键在画面上拖出关注区域（松手生效，仅显示区内骨架）",
                CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 11, Brushes.White, dpi);
            var bw = boxHint.Width + 16;
            var bh = boxHint.Height + 6;
            var bx = (w - bw) * 0.5;
            var by = IsOverlayMode ? h - bh - (IsFrozen ? 44 : 14) : (IsFrozen ? 34 : 6);
            dc.DrawRoundedRectangle(BoxBadgeBgBrush, BoxDraftPen, new Rect(bx, by, bw, bh), 10, 10);
            dc.DrawText(boxHint, new Point(bx + 8, by + 3));
        }

        // 7.5 放大预览时的缩放倍率角标
        if (!IsOverlayMode && ZoomLevel > 1.01)
        {
            var zoomBadge = new FormattedText($"{ZoomLevel * 100:0}% · 滚轮缩放 / 拖动平移",
                CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 10.5, Brushes.White, dpi);
            var bw = zoomBadge.Width + 14;
            var bh = zoomBadge.Height + 6;
            var bx = Math.Max(6, w - bw - 8);
            var by = Math.Max(6, h - bh - 8);
            dc.DrawRoundedRectangle(TooltipBgBrush, OverlayBorderPen, new Rect(bx, by, bw, bh), 8, 8);
            dc.DrawText(zoomBadge, new Point(bx + 7, by + 3));
        }

        // 若当前仅有 Live2D 参数（无屏幕位置），在面板预览里给个友好提示
        if (!IsOverlayMode && visibleList.Count == 0)
        {
            var hasLive2D = snap.Nodes.Any(n => n.Kind == SkeletonNodeKind.Live2D);
            var msg = hasLive2D
                ? "当前检测到 Live2D 参数节点（无 2D 屏幕坐标），请在下方节点列表中直接点击绑定"
                : "当前过滤条件下没有可见骨骼点（可取消「仅看运动节点」或切换骨架源）";
            DrawCenteredHint(dc, w, h, msg, dpi);
        }
    }

    private double GetEffectiveTrajectoryScore(SkeletonNode node)
    {
        var scores = NodeTrajectoryScores;
        if (scores != null && scores.TryGetValue(node.Order, out var s))
            return s;

        if (_trails.TryGetValue(node.Order, out var trail) && trail.Count >= 2)
        {
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;
            double path = 0.0;
            bool hasPrev = false;
            double px = 0, py = 0;
            foreach (var (sx, sy) in trail)
            {
                if (sx < minX) minX = sx;
                if (sx > maxX) maxX = sx;
                if (sy < minY) minY = sy;
                if (sy > maxY) maxY = sy;
                if (hasPrev)
                    path += Math.Sqrt((sx - px) * (sx - px) + (sy - py) * (sy - py));
                px = sx;
                py = sy;
                hasPrev = true;
            }
            var span = Math.Sqrt((maxX - minX) * (maxX - minX) + (maxY - minY) * (maxY - minY));
            if (span >= 0.004)
                return span * 2.0 + Math.Min(path, span * 6.0) * 0.25;
        }

        return 0.0;
    }

    private Rect ComputeViewportRect(double w, double h, SkeletonSnapshot snap, BitmapSource frame)
    {
        if (IsOverlayMode)
            return new Rect(0, 0, w, h);

        var baseRect = ComputeBaseViewportRect(w, h, snap, frame);
        return ComputeZoomedViewportRect(w, h, baseRect, ZoomLevel);
    }

    private static Rect ComputeBaseViewportRect(double w, double h, SkeletonSnapshot snap, BitmapSource frame)
    {
        double aspect = 16.0 / 9.0;
        if (snap != null && snap.ScreenWidth > 0 && snap.ScreenHeight > 0)
            aspect = snap.ScreenWidth / (double)snap.ScreenHeight;
        else if (frame != null && frame.PixelWidth > 0 && frame.PixelHeight > 0)
            aspect = frame.PixelWidth / (double)frame.PixelHeight;

        var boxAspect = w / h;
        double rw, rh;
        if (boxAspect > aspect)
        {
            rh = h;
            rw = h * aspect;
        }
        else
        {
            rw = w;
            rh = w / aspect;
        }

        return new Rect((w - rw) * 0.5, (h - rh) * 0.5, rw, rh);
    }

    private Rect ComputeZoomedViewportRect(double w, double h, Rect baseRect, double zoom)
    {
        var z = Math.Clamp(zoom, MinZoomLevel, MaxZoomLevel);
        if (z <= 1.001)
            return baseRect;

        ClampPan(w, h, baseRect, z);
        var rw = baseRect.Width * z;
        var rh = baseRect.Height * z;
        return new Rect((w - rw) * 0.5 + _panX, (h - rh) * 0.5 + _panY, rw, rh);
    }

    private static void DrawCenteredHint(DrawingContext dc, double w, double h, string text, double dpi)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 12, EmptyTextBrush, dpi)
        {
            TextAlignment = TextAlignment.Center,
            MaxTextWidth = Math.Max(120, w - 32),
        };
        dc.DrawText(ft, new Point(16, (h - ft.Height) * 0.5));
    }

    private static void DrawTag(DrawingContext dc, Point origin, string text, Brush accent, double dpi)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 11, Brushes.White, dpi);
        var rect = new Rect(origin.X, origin.Y, ft.Width + 10, ft.Height + 4);
        dc.DrawRoundedRectangle(TooltipBgBrush, CreateFrozenPen(accent, 1.1), rect, 4, 4);
        dc.DrawText(ft, new Point(rect.X + 5, rect.Y + 2));
    }

    private static void DrawTooltip(DrawingContext dc, Point anchor, string text, double maxW, double maxH, double dpi)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 11, Brushes.White, dpi);
        var boxW = ft.Width + 14;
        var boxH = ft.Height + 10;
        var x = anchor.X + 18;
        var y = anchor.Y - boxH - 8;

        if (x + boxW > maxW - 6) x = anchor.X - boxW - 14;
        if (x < 6) x = 6;
        if (y < 6) y = anchor.Y + 18;
        if (y + boxH > maxH - 6) y = Math.Max(6, maxH - boxH - 6);

        var rect = new Rect(x, y, boxW, boxH);
        dc.DrawRoundedRectangle(TooltipBgBrush, HoverPen, rect, 5, 5);
        dc.DrawText(ft, new Point(x + 7, y + 5));
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(Brush brush, double thickness, bool dash = false)
    {
        var pen = new Pen(brush, thickness);
        if (dash)
            pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        return pen;
    }
}
