namespace DouyinPlayer.Core.UI;

public partial class PlayerCard : UserControl
{
    readonly PluginController controller;
    internal bool IsPlayerOpen => controller.Player != null;
    MediaItem[] favorites = [];

    internal PlayerCard(PluginController controller)
    {
        this.controller = controller;
        InitializeComponent();
        DataContext = controller;
        Open.Click += (_, _) => controller.OpenOrActivatePlayerWindow();
        Options.Click += (_, _) => Toggle(Settings);
        Expand.Click += (_, _) => { Toggle(Favorites); RenderRows(); };
        ViewAll.Click += (_, _) => controller.OpenFavorites(null);
        FavoriteWeight.ValueChanged += (_, e) =>
        {
            int weight = (int)Math.Round(e.NewValue);
            WeightLabel.Text = $"{weight}×";
            if (controller.Store.Settings.FavoriteWeight == weight) return;
            controller.Store.Settings.FavoriteWeight = weight;
            controller.Store.Save(settings: true);
            controller.Player?.RefreshLibrary();
        };
        Tools.Children.Add(Ui.Button("管理视频目录", () => controller.Manage(Window.GetWindow(this))));
        Tools.Children.Add(Ui.Button("立即重新扫描", () => controller.Scan(true)));
        Tools.Children.Add(Ui.Button("清理缩略图缓存", controller.ClearCache));
        Tools.Children.Add(Ui.Button("恢复默认窗口位置", controller.ResetBounds));
        Minimize.Click += (_, _) => { controller.Store.Settings.MinimizeHost = Minimize.IsChecked == true; controller.Store.Save(settings: true); };
        Conflict.Click += (_, _) => { controller.Store.Settings.WarnExternal = Conflict.IsChecked == true; controller.Store.Save(settings: true); };
    }

    static void Toggle(UIElement panel) => panel.Visibility = panel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    internal void Refresh()
    {
        var store = controller.Store;
        var videos = store.Index.Videos.Where(v => !v.Missing).ToArray();
        Counts.Text = $"{videos.Length} 个视频  ·  {videos.Count(controller.HasScript)} 个有脚本";
        Open.Content = IsPlayerOpen ? "前置窗口" : "打开播放器";
        FavoriteWeight.Value = store.Settings.FavoriteWeight;
        WeightLabel.Text = $"{store.Settings.FavoriteWeight}×";
        Now.Text = controller.Status;
        Now.ToolTip = Now.Text;
        Warning.Text = store.Error ?? (controller.Upgraded ? "检测到宿主已更新，如遇异常请重新运行 scripts/deploy.ps1" : "");
        Warning.Visibility = Warning.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Minimize.IsChecked = store.Settings.MinimizeHost;
        Conflict.IsChecked = store.Settings.WarnExternal;
        var next = videos.Where(v => store.Data.Find(v)?.IsFavorite == true)
            .OrderByDescending(v => store.Data.Find(v)!.FavoritedAtUtc).ToArray();
        var changed = !IsEnabled || !next.SequenceEqual(favorites, ReferenceEqualityComparer.Instance);
        favorites = next;
        if (changed) RenderRows();
        IsEnabled = true;
    }

    void RenderRows()
    {
        bool expanded = Favorites.Visibility == Visibility.Visible;
        FavoritesLabel.Text = $"我的收藏  {favorites.Length}   {(expanded ? "▴" : "▾")}";
        ViewAll.IsEnabled = favorites.Length > 0;
        Rows.Children.Clear();
        if (!expanded) return;
        Hint.Text = favorites.Length == 0 ? "双击画面或按 L 收藏视频" : "点击视频播放，点击红心取消收藏";
        foreach (var item in favorites.Take(5))
        {
            var row = new DockPanel { LastChildFill = true };
            var remove = Ui.Button("♥", () => controller.SetFavorite(item, false));
            remove.FontFamily = new("Segoe UI Symbol");
            remove.Foreground = Ui.Brush("#FE2C55");
            remove.ToolTip = "取消收藏";
            remove.SetResourceReference(StyleProperty, "Flat");
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var play = Ui.Button("", () => controller.OpenFavorites(item));
            play.Content = new TextBlock { Text = "▶   " + item.FileStem, TextTrimming = TextTrimming.CharacterEllipsis };
            play.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            play.ToolTip = item.FilePath;
            row.Children.Add(play);
            Rows.Children.Add(row);
        }
    }
}
