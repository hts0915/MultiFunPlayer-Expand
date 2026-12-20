using System.ComponentModel;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace DouyinPlayer.Core.UI;

public partial class DouyinPlayerWindow : Window
{
    readonly PluginController controller;
    readonly IMfpHostBridge host;
    readonly FeedPlaylistEngine feed = new();
    readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(55) };
    readonly HashSet<string> failed = new();
    readonly HashSet<Image> images = [];
    readonly DispatcherTimer rightKey = new() { Interval = TimeSpan.FromMilliseconds(400) };
    LibraryStore Store => controller.Store;
    AppSettings Settings => Store.Settings;
    UserData Data => Store.Data;
    VideoOverlayWindow overlay = null!;
    OverlaySyncHelper? geometry;
    MpvEngine? mpv;
    MfpSyncStateMachine? sync;
    bool closed, closing, full, selecting, keyHeld, accelerated, localAudio, initialized, engineError;
    double normalSpeed = 1;
    Rect restore;
    WindowState priorState;
    int filter;
    string? folder, tag;
    long lastProgress, lastStatus;
    bool? wasPaused;
    internal MediaItem? Current => sync?.Current;
    internal string Summary => Current == null ? "等待播放" : $"{Current.FileName}  ·  {(sync!.Resolved ? sync.Scripts.Count > 0 ? $"{sync.Scripts.Count} 轴同步" : "无脚本" : "匹配中")}";

    internal DouyinPlayerWindow(PluginController controller, IMfpHostBridge host)
    {
        this.controller = controller;
        this.host = host;
        InitializeComponent();
        FavoritesBar.Click += (_, _) => { filter = 2; RefreshLibrary(); };
        Options.Click += (_, _) => ShowSettings();
        RestoreBoundsFromSettings();
        Sidebar.Width = Settings.Collapsed ? 0 : 248;
        Loaded += OnLoaded;
        Closing += OnClosing;
        PreviewKeyDown += KeyDownShared;
        PreviewKeyUp += KeyUpShared;
        Drop += OnDrop;
        Deactivated += (_, _) => CancelKey();
        rightKey.Tick += (_, _) => { rightKey.Stop(); Boost(true); };
        tick.Tick += (_, _) => Tick();
    }
    void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (initialized) return;
        initialized = true;
        overlay = new(this);
        overlay.Closing += (_, e) =>
        {
            if (closing || Dispatcher.HasShutdownStarted) return;
            e.Cancel = true;
            Dispatcher.InvokeAsync(Close);
        };
        overlay.PreviewKeyDown += KeyDownShared;
        overlay.PreviewKeyUp += KeyUpShared;
        overlay.Drop += OnDrop;
        overlay.Deactivated += (_, _) => CancelKey();
        geometry = new(this, Viewport, overlay);
        mpv = new(Viewport.Handle,
            f => Dispatcher.InvokeAsync(() => FrameReceived(f)),
            (id, error) => Dispatcher.InvokeAsync(() => Failure(id, error)));
        sync = new(host, mpv);
        mpv.Volume(Settings.Volume, Settings.Mute);
        sync.Started += Started;
        sync.ScriptUpdate += ScriptsChanged;
        sync.Notice += overlay.Toast;
        sync.Finished += End;
        controller.Thumbs.Ready += ThumbReady;
        overlay.SeekBar.Seek += sync.Seek;
        RefreshLibrary();
        tick.Start();
        UpdateHost();
    }
    internal void RestoreBoundsFromSettings()
    {
        if (full) Full();
        WindowState = WindowState.Normal;
        var area = SystemParameters.WorkArea;
        Width = Math.Clamp(Settings.Width, MinWidth, Math.Max(MinWidth, area.Width));
        Height = Math.Clamp(Settings.Height, MinHeight, Math.Max(MinHeight, area.Height));
        Left = Settings.Left ?? area.Left + (area.Width - Width) / 2;
        Top = Settings.Top ?? area.Top + (area.Height - Height) / 2;
        if (Left + Width < SystemParameters.VirtualScreenLeft + 80 || Left > SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80 ||
            Top < SystemParameters.VirtualScreenTop || Top > SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80)
        { Left = area.Left + 20; Top = area.Top + 20; }
    }
    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closed) return;
        if (closing) { e.Cancel = true; return; }
        closing = true;
        var bounds = full ? restore : RestoreBounds;
        if (!bounds.IsEmpty)
        {
            Settings.Left = bounds.Left; Settings.Top = bounds.Top; Settings.Width = bounds.Width; Settings.Height = bounds.Height;
        }
        SavePosition();
        Store.Save(index: true, settings: true);
        tick.Stop(); rightKey.Stop();
        controller.Thumbs.Ready -= ThumbReady;
        geometry?.Dispose();
        overlay?.Close();
        sync?.Dispose();
        if (localAudio) host.RunAction("AudioReactive::Stop");
        mpv?.Dispose();
        if (mpv != null && !mpv.Completion.IsCompleted && !Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            Hide();
            await Task.WhenAny(mpv.Completion, Task.Delay(2500));
            closed = true;
            _ = Dispatcher.InvokeAsync(Close);
        }
        else closed = true;
    }
    internal void Receive(object message) { if (!closing) sync?.Receive(message); }
    void FrameReceived(PlaybackFrame f)
    {
        if (closing || f.Session != sync!.Session || Current == null) return;
        if (f.Info != null) overlay.Video(f.Info);
        sync.Update(f);
        if (sync.Session == f.Session) UpdateBar();
    }
    void Tick()
    {
        sync!.Reconcile();
        long now = Environment.TickCount64;
        if (sync.Last is { } f)
        {
            overlay.Position(f);
            if (wasPaused != f.Paused)
            {
                wasPaused = f.Paused;
                controller.Refresh(Summary + (f.Paused ? " · 已暂停" : ""));
            }
            if (now - lastProgress >= 500 && !f.Paused) { SavePosition(); lastProgress = now; }
        }
        if (now - lastStatus >= 350) { lastStatus = now; UpdateHost(); }
    }
    void UpdateHost()
    {
        var props = host.Properties;
        var targets = props.Where(p => p.EndsWith("::Connection::Status", StringComparison.Ordinal) && host.Read<ConnectionStatus>(p) == ConnectionStatus.Connected)
            .Select(p => p[..^"::Connection::Status".Length]).ToArray();
        string[] sources = ["PotPlayer", "MPV", "MPC-HC", "VLC", "DeoVR", "HereSphere", "Whirligig", "OFS", "Plex", "Emby", "Jellyfin", "Internal", "MPC"];
        var external = targets.FirstOrDefault(t => sources.Contains(t, StringComparer.OrdinalIgnoreCase));
        var output = targets.FirstOrDefault(t => !sources.Contains(t, StringComparer.OrdinalIgnoreCase));
        overlay.ShowHost(output, Settings.WarnExternal ? external : null, sync!.Scripts, host);
    }
    void SavePosition()
    {
        if (sync?.Last is not { } f || Current == null) return;
        Data.For(Current).LastPositionSec = f.End || f.Duration > 0 && f.Position > f.Duration - 1 ? 0 : f.Position;
        Store.Save(progress: true);
    }
    void Started()
    {
        var m = Data.For(Current!);
        m.LastPlayedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        m.PlayCount++;
        failed.Clear();
        overlay.LoadedVideo();
        Store.Save(progress: true, index: true);
        controller.Refresh(Summary);
        if (m.PlayCount == 1 && filter != 3) RefreshLibrary();
    }
    void ScriptsChanged()
    {
        overlay.SetScript(sync!.Scripts.Count);
        UpdateBar();
        Store.Save(progress: true, index: true);
        controller.Refresh(Summary);
        Videos.Items.Refresh();
        if (filter == 1) RefreshLibrary();
    }
    void UpdateBar()
    {
        var resource = sync!.Scripts.FirstOrDefault(p => p.Key.Name == "L0").Value ?? sync.Scripts.Values.FirstOrDefault();
        overlay.SeekBar.Set(resource, sync.Last?.Duration ?? 0);
    }
    void Failure(long id, string error)
    {
        if (closing || sync == null || id >= 0 && id != sync.Session) return;
        NLog.LogManager.GetCurrentClassLogger().Warn("播放失败 {0}", error);
        if (id < 0) { engineError = true; sync.Stop(); overlay.Empty("播放器初始化失败"); overlay.Toast(error); return; }
        if (Current is { } v) failed.Add(v.Key);
        sync.Stop();
        overlay.Toast(error + "，已跳过");
        if (feed.Items.Any(v => !failed.Contains(v.Key))) Move(1);
        else { overlay.Empty("没有可播放的视频"); controller.Refresh("文件无法解码"); }
    }
    void End()
    {
        if (Current != null) Data.For(Current).LastPositionSec = 0;
        if (Settings.Mode == PlayMode.Loop || feed.Items.Count <= 1 && feed.Items.FirstOrDefault()?.Key == Current?.Key) sync!.Repeat();
        else if (feed.Items.Count == 0) { sync!.Stop(); overlay.Empty("播放列表已结束"); }
        else Move(1);
    }
    internal void Move(int direction)
    {
        if (sync == null || closing) return;
        for (int n = 0; n < feed.RoundSize * 2; n++)
        {
            var next = feed.Move(direction);
            if (next == null || failed.Contains(next.Key)) continue;
            Play(next, direction);
            return;
        }
        overlay.Toast("当前筛选没有可播放的视频");
    }
    void Play(MediaItem video, int direction = 1)
    {
        if (engineError || sync == null || closing) return;
        SavePosition();
        var meta = Data.For(video);
        var start = meta.LastPositionSec;
        if (!double.IsFinite(start) || start < 0 || video.DurationSec > 0 && start >= video.DurationSec - 1) start = 0;
        overlay.SwitchTo(video, direction, meta.IsFavorite, controller.Thumbs.Request(video));
        overlay.Mark(Data.IsMarked(video.FilePath));
        foreach (var item in feed.Nearby()) controller.Thumbs.Request(item);
        _ = sync.Switch(video, start, meta.ScriptOverrides.GetValueOrDefault("ALL"));
        Highlight();
    }
    void Highlight()
    {
        selecting = true;
        Videos.SelectedItem = feed.Current;
        if (Videos.SelectedIndex >= 0) Videos.ScrollIntoView(Videos.SelectedItem);
        selecting = false;
    }
    internal void OpenVideo(string path)
    {
        if (!MediaLibraryScanner.IsVideo(path) || !File.Exists(path)) { overlay.Toast("请选择支持的本地视频"); return; }
        try
        {
            var video = Store.Index.Videos.FirstOrDefault(v => v.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (video == null) { video = MediaItem.From(new FileInfo(path)); Store.Index.Videos.Add(video); }
            video.Missing = false;
            filter = 0; folder = tag = null; Search.Clear();
            RefreshLibrary();
            Play(feed.Select(video));
        }
        catch (IOException ex) { overlay.Toast(ex.Message); }
    }
    internal static OpenFileDialog CreateVideoDialog(MediaItem? current)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "所有文件 (*.*)|*.*|仅视频|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.ts;*.m4v;*.wmv;*.flv",
            FilterIndex = current == null ? 2 : 1
        };
        if (current?.FolderPath is { } directory && Directory.Exists(directory))
            dlg.InitialDirectory = directory;
        return dlg;
    }
    internal void Browse()
    {
        var dlg = CreateVideoDialog(Current);
        if (dlg.ShowDialog(this) == true) OpenVideo(dlg.FileName);
    }
    void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        foreach (var path in paths.Where(Directory.Exists)) controller.AddFolder(path);
        if (paths.FirstOrDefault(File.Exists) is { } file) OpenVideo(file);
    }
    internal void AddFolder(object? sender = null, RoutedEventArgs? args = null)
    {
        if (Ui.FolderPicker(this) is { } path) controller.AddFolder(path);
    }
    void FolderMenu(object sender, RoutedEventArgs args)
    {
        var menu = new ContextMenu { PlacementTarget = Sources };
        menu.AddMenu("所有文件夹", () => { folder = null; RefreshLibrary(); });
        foreach (var f in Data.Folders.Where(f => f.Enabled)) menu.AddMenu(f.Path, () => { folder = f.Path; RefreshLibrary(); });
        menu.AddMenu("管理视频目录…", () => controller.Manage(this));
        menu.IsOpen = true;
    }
    void Pick(object sender, SelectionChangedEventArgs e)
    {
        if (!selecting && Videos.SelectedItem is MediaItem item)
        {
            failed.Remove(item.Key);
            Play(feed.Select(item));
        }
    }
    void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (initialized) RefreshLibrary();
    }
    internal void RefreshLibrary()
    {
        if (!initialized || closing) return;
        selecting = true;
        var all = Store.Index.Videos.Where(v => !v.Missing).ToList();
        var query = Search.Text.Trim();
        Placeholder.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var matches = Data.Tags.Where(t => t.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).Select(t => t.Id).ToHashSet();
        IEnumerable<MediaItem> videos = all.Where(v =>
            (folder == null || v.FilePath.StartsWith(folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) &&
            (tag == null || Data.Find(v)?.TagIds.Contains(tag) == true) &&
            (query.Length == 0 || v.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) || Data.Find(v)?.TagIds.Any(matches.Contains) == true));
        bool Fav(MediaItem v) => Data.Find(v)?.IsFavorite == true;
        bool Watched(MediaItem v) => Data.Find(v)?.PlayCount > 0;
        videos = filter switch { 1 => videos.Where(controller.HasScript), 2 => videos.Where(Fav).OrderByDescending(v => Data.Find(v)!.FavoritedAtUtc), 3 => videos.Where(Watched).OrderByDescending(v => Data.Find(v)!.LastPlayedUtc), _ => videos };
        Filters.Children.Clear();
        FavoriteCount.Text = all.Count(Fav).ToString();
        FavoritesBar.Background = Ui.Brush(filter == 2 ? "#FE2C55" : "#41202E");
        string[] choices = ["全部", "有脚本", "我的收藏", "最近"];
        foreach (int i in new[] { 0, 1, 3 })
        {
            int selected = i;
            var b = Ui.Button(choices[i], () => { filter = selected; RefreshLibrary(); });
            b.Padding = new(3, 8, 3, 8);
            if (filter == i) b.Background = Ui.Brush("#FE2C55");
            Filters.Children.Add(b);
        }
        Tags.Children.Clear();
        foreach (var t in Data.Tags)
        {
            var b = Ui.Button("#" + t.Name, () => { tag = tag == t.Id ? null : t.Id; RefreshLibrary(); });
            b.Padding = new(7, 4, 7, 4);
            if (tag == t.Id) b.Background = Ui.Brush("#FE2C55"); else b.Foreground = Ui.Brush("#25F4EE");
            Tags.Children.Add(b);
        }
        Sources.Content = folder == null ? "文件夹源  ▾" : Path.GetFileName(folder) + "  ▾";
        feed.Rebuild(videos.ToList(), Settings.Mode, Fav, Settings.FavoriteWeight);
        CountLabel.Text = $"{choices[filter]}   /   {feed.Items.Count}";
        Videos.ItemsSource = feed.Items;
        ModeButton.Content = overlay.Loop.Content = Settings.Mode switch { PlayMode.Shuffle => "随机刷", PlayMode.Loop => "单曲循环", _ => "顺序连播" };
        Highlight();
    }
    void ThumbReady(MediaItem item) => Dispatcher.InvokeAsync(() =>
    {
        if (closing) return;
        foreach (var img in images)
            if (img.DataContext is MediaItem v && item.Key == v.Key) LoadImage(img);
    });
    void LoadImage(Image img)
    {
        img.Source = img.DataContext is MediaItem v ? Ui.Image(controller.Thumbs.Request(v)) : null;
    }
    void ThumbChanged(object sender, DependencyPropertyChangedEventArgs e) { if (sender is Image { IsLoaded: true } img) LoadImage(img); }
    void ThumbLoaded(object sender, RoutedEventArgs e) { var img = (Image)sender; images.Add(img); LoadImage(img); }
    void ThumbUnloaded(object sender, RoutedEventArgs e) { var img = (Image)sender; images.Remove(img); img.Source = null; }
}

