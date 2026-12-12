using MultiFunPlayer.GameSkeleton;
using MultiFunPlayer.UI.Controls.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace MultiFunPlayer.UI.Controls.Views;

internal partial class GameSkeletonView : UserControl
{
    public static readonly DependencyProperty StatusContentProperty =
        DependencyProperty.Register(nameof(StatusContent), typeof(object),
            typeof(GameSkeletonView), new FrameworkPropertyMetadata(null));

    public object StatusContent
    {
        get => GetValue(StatusContentProperty);
        set => SetValue(StatusContentProperty, value);
    }

    public static readonly DependencyProperty StatusForegroundProperty =
        DependencyProperty.Register(nameof(StatusForeground), typeof(Brush),
            typeof(GameSkeletonView), new FrameworkPropertyMetadata(SystemColors.ControlTextBrush));

    public Brush StatusForeground
    {
        get => (Brush)GetValue(StatusForegroundProperty);
        set => SetValue(StatusForegroundProperty, value);
    }

    public GameSkeletonView()
    {
        InitializeComponent();

        // 复用 PluginView 统一标签页状态副标题绑定
        SetBinding(StatusContentProperty, new Binding("TabStatusContent") { Mode = BindingMode.OneWay });
        SetBinding(StatusForegroundProperty, new Binding("TabStatusForeground") { Mode = BindingMode.OneWay });

        PreviewCanvas.NodePicked += node => (DataContext as GameSkeletonViewModel)?.HandleCanvasNodePicked(node);
        PreviewCanvas.ReferenceNodePicked += node => (DataContext as GameSkeletonViewModel)?.HandleCanvasReferencePicked(node);
        PreviewCanvas.SelectionRegionChanged += region => (DataContext as GameSkeletonViewModel)?.HandleSelectionRegionChanged(region);
        PreviewCanvas.ZoomChanged += zoom =>
        {
            PreviewZoomResetButton.Content = $"{zoom * 100:0}%";
            (DataContext as GameSkeletonViewModel)?.NotifyPreviewZoomChanged(zoom);
        };
    }

    private void OnPreviewZoomInClick(object sender, RoutedEventArgs e) => PreviewCanvas.ZoomIn();
    private void OnPreviewZoomOutClick(object sender, RoutedEventArgs e) => PreviewCanvas.ZoomOut();
    private void OnPreviewZoomResetClick(object sender, RoutedEventArgs e) => PreviewCanvas.ResetZoom();

    private void OnPreviewResizeDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (DataContext is GameSkeletonViewModel vm)
            vm.PreviewCanvasHeight = Math.Clamp(vm.PreviewCanvasHeight + e.VerticalChange, 180.0, 620.0);
    }

    private void OnPreviewResizeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is GameSkeletonViewModel vm)
            vm.PreviewCanvasHeight = vm.PreviewCanvasHeight >= 380.0 ? 240.0 : 440.0;
    }

    private void OnAxisCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string axis } && DataContext is GameSkeletonViewModel vm)
            vm.OnSelectAxisTab(axis);
    }

    private void OnQuickListContainerMouseEnter(object sender, MouseEventArgs e)
        => (DataContext as GameSkeletonViewModel)?.SetPanelQuickListHovered(true);

    private void OnQuickListContainerMouseLeave(object sender, MouseEventArgs e)
        => (DataContext as GameSkeletonViewModel)?.SetPanelQuickListHovered(false);

    private void OnQuickChipMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkeletonNodeListItem item } && DataContext is GameSkeletonViewModel vm)
            vm.OnHighlightNodeOrder(item.Order);
    }

    private void OnQuickChipMouseLeave(object sender, MouseEventArgs e)
        => (DataContext as GameSkeletonViewModel)?.OnHighlightNodeOrder(-1);

    private void OnQuickChipLeftClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkeletonNodeListItem item } && DataContext is GameSkeletonViewModel vm)
        {
            vm.OnBindNodeByOrder(item.Order);
            e.Handled = true;
        }
    }

    private void OnQuickChipRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkeletonNodeListItem item } && DataContext is GameSkeletonViewModel vm)
        {
            vm.OnSetRefNodeByOrder(item.Order);
            e.Handled = true;
        }
    }

    private void OnBindNodeItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkeletonNodeListItem item } && DataContext is GameSkeletonViewModel vm)
            vm.OnBindListNode(item);
    }

    private void OnSetRefNodeItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkeletonNodeListItem item } && DataContext is GameSkeletonViewModel vm)
            vm.OnSetRefListNode(item);
    }

    private void OnApplyProfileClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GameSkeletonSceneProfile profile } && DataContext is GameSkeletonViewModel vm)
            vm.OnApplyProfile(profile);
    }

    private void OnDeleteProfileClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GameSkeletonSceneProfile profile } && DataContext is GameSkeletonViewModel vm)
            vm.OnDeleteProfile(profile);
    }
}
