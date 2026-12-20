namespace DouyinPlayer.Core.Bootstrap;

public sealed class PluginController(IMfpHostBridge host) : IDisposable
{
    readonly Dispatcher dispatcher = Application.Current.Dispatcher;
    readonly MediaLibraryScanner scanner = new();
    readonly string root = AppContext.BaseDirectory;
    CancellationTokenSource? scan;
    CancellationTokenSource? openingMarks;
    internal bool OpeningMarks => openingMarks != null;
    DouyinPluginTabView? tab;
    DispatcherTimer? watcherDelay;
    volatile bool disposed;
    bool ready;
    internal LibraryStore Store { get; private set; } = null!;
    internal ThumbnailGenerator Thumbs { get; private set; } = null!;
    internal DouyinPlayerWindow? Player { get; private set; }
    internal string Status { get; private set; } = "选择目录或拖入本地视频";
    internal event Action? StatusChanged;
    internal bool Upgraded { get; private set; }
    public UIElement CreatePluginTabView() => (tab ??= new(this)).View;
    internal bool HasScript(MediaItem v) => v.HasScript || Store.Data.Find(v)?.ScriptOverrides.Count > 0;

    void Post(Action work)
    {
        if (disposed || dispatcher.HasShutdownStarted) return;
        dispatcher.InvokeAsync(() => { if (!disposed) work(); });
    }
    public void Initialize()
    {
        Store = new(Path.Combine(root, "Data", "DouyinPlayer"));
        Thumbs = new(Store.ThumbDir, Store.Settings.CacheMB);
        try { Upgraded = CoreBootstrap.HostChanged(); } catch (IOException) { Upgraded = true; }
        Post(() =>
        {
            ready = true;
            tab?.Mount();
            watcherDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            watcherDelay.Tick += (_, _) => { watcherDelay.Stop(); Scan(); };
            scanner.Changed += () => Post(() => { watcherDelay.Stop(); watcherDelay.Start(); });
            Refresh();
            if (Store.Data.Folders.Count > 0) Scan();
        });
    }

    internal void Refresh(string? status = null)
    {
        if (status != null) { Status = status; StatusChanged?.Invoke(); }
        tab?.Refresh();
    }
    internal async void Scan(bool force = false)
    {
        scan?.Cancel();
        scan?.Dispose();
        scan = new();
        var token = scan.Token;
        var folders = Store.Data.Folders.ToArray();
        Refresh("正在扫描本地视频…");
        try
        {
            var old = Store.Index.Videos.DistinctBy(v => v.Key).ToDictionary(v => v.FilePath, v => v with { ScriptStamp = force ? null : v.ScriptStamp }, StringComparer.OrdinalIgnoreCase);
            var libs = MfpConfigReader.Libraries(root);
            scanner.Watch(folders.Concat(libs));
            var videos = await Task.Run(() => scanner.Scan(folders, libs, old, token), token);
            if (token.IsCancellationRequested || disposed) return;
            if (Player?.Current is { } current)
            {
                int i = videos.FindIndex(v => v.Key == current.Key && !v.Missing);
                if (i >= 0) { current.ScriptStamp = videos[i].ScriptStamp; videos[i] = current; }
            }
            Store.Index.Videos = videos;
            Store.Save(index: true);
            Refresh(Player?.Summary ?? "扫描完成");
            Player?.RefreshLibrary();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Refresh("扫描失败 · " + ex.Message); }
    }
    internal void AddFolder(string path)
    {
        var folders = Store.Data.Folders;
        if (!folders.Any(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) folders.Add(new(path));
        Store.Save();
        Scan();
    }
    internal void Manage(Window owner)
    {
        var body = new StackPanel();
        var dialog = Ui.Dialog(owner, "管理视频目录", body);
        var folders = Store.Data.Folders;
        void Render()
        {
            body.Children.Clear();
            body.Children.Add(Ui.Button("＋  添加文件夹", () => { if (Ui.FolderPicker(dialog) is { } path) { AddFolder(path); Render(); } }));
            foreach (var f in folders)
            {
                var row = new DockPanel { Margin = new(0, 8, 0, 0) };
                var remove = Ui.Button("移除", () => { folders.Remove(f); Store.Save(); Scan(); Render(); });
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                var recursive = new CheckBox { Content = "含子目录", IsChecked = f.Recursive };
                var enabled = new CheckBox { Content = f.Path, ToolTip = f.Path, IsChecked = f.Enabled };
                void Edit(object s, RoutedEventArgs e)
                {
                    folders[folders.IndexOf(f)] = f with { Recursive = recursive.IsChecked == true, Enabled = enabled.IsChecked == true };
                    Store.Save(); Scan(); Render();
                }
                enabled.Click += Edit;
                recursive.Click += Edit;
                DockPanel.SetDock(recursive, Dock.Right);
                row.Children.Add(recursive);
                row.Children.Add(enabled);
                body.Children.Add(row);
            }
        }
        Render();
        dialog.ShowDialog();
    }
    internal void ClearCache()
    {
        try { Thumbs.Trim(0); Refresh("缩略图缓存已清理"); }
        catch (Exception e) { Refresh(e.Message); }
    }
    internal void ResetBounds()
    {
        var s = Store.Settings;
        s.Left = s.Top = null;
        s.Width = 1180; s.Height = 760;
        Player?.RestoreBoundsFromSettings();
        Store.Save(settings: true);
    }
    internal void SetFavorite(MediaItem video, bool favorite)
    {
        var meta = Store.Data.For(video);
        meta.IsFavorite = favorite;
        meta.FavoritedAtUtc = favorite ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : 0;
        Store.Save();
        Player?.FavoriteChanged(video, favorite);
        Refresh();
    }
    internal void ClearMarks(Window owner)
    {
        var marks = Store.Data.MarkedVideos;
        if (marks.Count == 0 || OpeningMarks) return;
        if (MessageBox.Show(owner, $"清空全部 {marks.Count} 条标记？视频文件和收藏会保留。", "清空标记",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        marks.Clear();
        Store.Save();
        Player?.RefreshMark();
        Refresh("已清空标记");
    }
    internal async void OpenMarkedFolders(Window owner)
    {
        if (OpeningMarks || disposed) return;
        var files = Store.Data.MarkedVideos.ToArray();
        if (files.Length == 0) return;
        if (files.Length > 15 && MessageBox.Show(owner, $"将在资源管理器打开 {files.Length} 个标签页，继续吗？",
            "打开标记视频位置", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        using var operation = openingMarks = new();
        Refresh("正在打开标记视频位置…");
        try
        {
            string result = await ExplorerTabs.OpenAsync(files, operation.Token);
            if (!disposed) { Refresh(result); Player?.NotifyMarks(result); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            NLog.LogManager.GetCurrentClassLogger().Warn(ex, "打开标记视频位置失败");
            if (!disposed) { Refresh("无法打开资源管理器"); Player?.NotifyMarks(Status); }
        }
        finally
        {
            openingMarks = null;
            if (!disposed) Refresh();
        }
    }
    public void OpenOrActivatePlayerWindow() => Post(() =>
    {
        if (!ready) return;
        if (Player == null)
        {
            try
            {
                Player = new(this, host);
                Player.Closed += (_, _) => { Player = null; Refresh("播放窗口已关闭"); };
                Player.Show();
                if (Store.Settings.MinimizeHost) Application.Current.MainWindow.WindowState = WindowState.Minimized;
                Refresh();
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "打开播放器失败");
                Player?.Close();
                Player = null;
                Refresh(ex.GetBaseException().Message);
            }
        }
        else
        {
            if (Player.WindowState == WindowState.Minimized) Player.WindowState = WindowState.Normal;
            Player.Activate();
        }
    });
    public void Receive(object msg) => Post(() => Player?.Receive(msg));
    public void Navigate(int direction) => Post(() => Player?.Move(direction));
    public void ToggleFavoriteCurrent() => Post(() => Player?.Favorite());
    public void Dispose()
    {
        disposed = true;
        void Close()
        {
            watcherDelay?.Stop();
            openingMarks?.Cancel();
            tab?.Dispose();
            scan?.Cancel();
            scanner.Dispose();
            Player?.Close();
            Thumbs?.Dispose();
            Store?.Finish();
        }
        if (dispatcher.CheckAccess()) Close();
        else if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvoke(DispatcherPriority.Send, Close);
        else { scanner.Dispose(); Thumbs?.Dispose(); Store?.Finish(); }
    }
}
