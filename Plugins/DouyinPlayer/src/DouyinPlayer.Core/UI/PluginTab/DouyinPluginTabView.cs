using MultiFunPlayer.Plugin;

namespace DouyinPlayer.Core.UI;

// Keep the fallback view available when the host doesn't expose its usual media tabs.
internal sealed class DouyinPluginTabView : IDisposable
{
    const string HostViews = "MultiFunPlayer.UI.Controls.Views.";
    internal PluginViewBase View { get; } = new();
    readonly PluginController controller;
    PlayerCard card;
    readonly StackPanel fallback = new();
    readonly DispatcherTimer retry = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
    MediaSourceTab? media;
    TabItem? originalTab;
    int attempts;
    bool disposed;

    internal DouyinPluginTabView(PluginController controller)
    {
        this.controller = controller;
        card = new(controller);
        fallback.Children.Add(card);
        View.Content = fallback;
        View.ToolBarContent = new TextBlock { Text = "抖音" };
        retry.Tick += (_, _) => Attach();
    }

    internal void Refresh(PluginController controller)
    {
        card.Refresh();
        media?.Update(controller.Player != null);
    }

    internal void Mount()
    {
        View.Loaded += LayoutChanged;
        Attach();
    }

    void LayoutChanged(object sender, RoutedEventArgs args)
    {
        attempts = 0;
        View.Dispatcher.InvokeAsync(Attach, DispatcherPriority.Loaded);
    }

    // Match the two host cards by their specific view types, never by column number
    // or translated labels. This also handles paged and stacked MFP layouts.
    static StackPanel? FindPanel(DependencyObject node, string viewName)
    {
        if (node is UserControl view && node.GetType().FullName == HostViews + viewName)
        {
            if (view.Content is ContentControl { Content: StackPanel panel } && panel.Children.OfType<TabControl>().Any())
                return panel;
            return null;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindPanel(VisualTreeHelper.GetChild(node, i), viewName) is { } match) return match;
        return null;
    }

    void Attach()
    {
        retry.Stop();
        if (disposed) return;
        var root = Application.Current.MainWindow;
        var target = root == null ? null : FindPanel(root, "MediaSourceView")?.Children.OfType<TabControl>().FirstOrDefault();
        if (media?.Tabs != target)
        {
            Detach();
            if (target is { IsLoaded: true } && MediaSourceTab.Supports(target))
            {
                fallback.Children.Remove(card);
                media = new MediaSourceTab(target, card);
                target.Unloaded += LayoutChanged;
            }
        }
        if (media == null)
        {
            RestoreTab();
            if (++attempts <= 30) retry.Start();
            return;
        }

        var tabs = FindPanel(root!, "PluginView")?.Children.OfType<TabControl>().FirstOrDefault();
        if (tabs != null)
        {
            foreach (var item in tabs.Items)
            {
                // TabItems contains built-ins too. Resolve only plugin containers,
                // so inspecting an unrelated tab won't instantiate its lazy view.
                var container = item.GetType().GetProperty("PluginContainer")?.GetValue(item);
                if (container == null || !ReferenceEquals(container.GetType().GetProperty("View")?.GetValue(container), View)) continue;
                if (tabs.ItemContainerGenerator.ContainerFromItem(item) is not TabItem header) break;
                if (originalTab != header) RestoreTab();
                if (header.IsSelected && tabs.Items.Count > 1)
                    tabs.SetCurrentValue(TabControl.SelectedIndexProperty, tabs.SelectedIndex == 0 ? 1 : 0);
                originalTab = header;
                header.Visibility = Visibility.Collapsed;
                return;
            }
        }
        if (++attempts <= 30) retry.Start();
    }

    void Detach()
    {
        if (media == null) return;
        media.Tabs.Unloaded -= LayoutChanged;
        media.Dispose();
        media = null;
        if (disposed) return;
        // The previous template may still own its visual until the next layout pass.
        card = new PlayerCard(controller);
        card.Refresh();
        fallback.Children.Add(card);
    }

    void RestoreTab()
    {
        originalTab?.ClearValue(UIElement.VisibilityProperty);
        originalTab = null;
    }

    public void Dispose()
    {
        disposed = true;
        retry.Stop();
        View.Loaded -= LayoutChanged;
        Detach();
        RestoreTab();
    }
}
