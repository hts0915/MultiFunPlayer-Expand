using MultiFunPlayer.UI.Controls.ViewModels;
using System.Windows;
using System.Windows.Input;

namespace MultiFunPlayer.UI.Controls.Views;

/// <summary>
/// 独立可拉伸/最大化的骨架点选放大预览窗口：
/// 支持滚轮以鼠标为中心缩放（最高 800%）、拖动平移、高清游戏截帧、Space 快捷键定格选点，
/// 并与左侧栏 GameSkeletonViewModel 实时双向同步。
/// </summary>
internal partial class GameSkeletonPreviewWindow : Window
{
    public GameSkeletonPreviewWindow(GameSkeletonViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        LargePreviewCanvas.NodePicked += node => (DataContext as GameSkeletonViewModel)?.HandleCanvasNodePicked(node);
        LargePreviewCanvas.ReferenceNodePicked += node => (DataContext as GameSkeletonViewModel)?.HandleCanvasReferencePicked(node);
        LargePreviewCanvas.SelectionRegionChanged += region => (DataContext as GameSkeletonViewModel)?.HandleSelectionRegionChanged(region);
        LargePreviewCanvas.ZoomChanged += zoom => ZoomPercentText.Text = $"{zoom * 100:0}%";
    }

    public void UpdateLiveBoundScreenPositions(IReadOnlyDictionary<int, (double Sx, double Sy)> positions)
        => LargePreviewCanvas.UpdateLiveBoundScreenPositions(positions);

    private void OnZoomInClick(object sender, RoutedEventArgs e) => LargePreviewCanvas.ZoomIn();
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => LargePreviewCanvas.ZoomOut();
    private void OnResetZoomClick(object sender, RoutedEventArgs e) => LargePreviewCanvas.ResetZoom();

    private void OnToggleFreezeClick(object sender, RoutedEventArgs e)
        => (DataContext as GameSkeletonViewModel)?.OnToggleFreezePicking();

    private void OnToggleBoxSelectClick(object sender, RoutedEventArgs e)
        => (DataContext as GameSkeletonViewModel)?.OnToggleBoxSelectMode();

    private void OnClearBoxSelectClick(object sender, RoutedEventArgs e)
        => (DataContext as GameSkeletonViewModel)?.OnClearSelectionRegion();

    private void OnRefreshFrameClick(object sender, RoutedEventArgs e)
        => (DataContext as GameSkeletonViewModel)?.OnRefreshPreviewFrame();

    private void OnTopmostChanged(object sender, RoutedEventArgs e)
        => Topmost = TopmostCheck.IsChecked == true;

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is GameSkeletonViewModel vm && vm.IsBoxSelectMode)
        {
            vm.IsBoxSelectMode = false;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            (DataContext as GameSkeletonViewModel)?.OnToggleFreezePicking();
            e.Handled = true;
        }
        else if (e.Key == Key.D0 && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            LargePreviewCanvas.ResetZoom();
            e.Handled = true;
        }
    }

    private void OnQuickListEnter(object sender, MouseEventArgs e)
        => (DataContext as GameSkeletonViewModel)?.SetPanelQuickListHovered(true);

    private void OnQuickListLeave(object sender, MouseEventArgs e)
        => (DataContext as GameSkeletonViewModel)?.SetPanelQuickListHovered(false);

    private void OnQuickChipEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SkeletonNodeListItem item } && DataContext is GameSkeletonViewModel vm)
            vm.OnHighlightNodeOrder(item.Order);
    }

    private void OnQuickChipLeave(object sender, MouseEventArgs e)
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
}
