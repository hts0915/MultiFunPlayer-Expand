using Microsoft.Win32;
using System.Windows.Media.Animation;

namespace DouyinPlayer.Core.UI;

public partial class DouyinPlayerWindow
{
    internal void Pause() { if (sync?.Last is { } f) mpv!.Pause(!f.Paused); else if (Current == null) Move(1); }
    internal void Favorite(bool ensure = false)
    {
        if (Current == null) return;
        controller.SetFavorite(Current, ensure || !Data.For(Current).IsFavorite);
    }
    internal void FavoriteChanged(MediaItem video, bool favorite)
    {
        if (Current?.Key == video.Key) overlay.Like(favorite, favorite);
        RefreshLibrary();
    }
    internal void ToggleMark()
    {
        if (Current is not { } video) return;
        bool marked = Data.ToggleMark(video.FilePath);
        Store.Save();
        RefreshMark();
        controller.Refresh();
        overlay.Toast(marked ? $"已标记 · 共 {Data.MarkedVideos.Count} 条" : "已取消标记");
    }
    internal void RefreshMark() => overlay?.Mark(Current != null && Data.IsMarked(Current.FilePath));
    internal void NotifyMarks(string message) => overlay?.Toast(message);
    internal int MarkCount => Data.MarkedVideos.Count;
    internal bool OpeningMarks => controller.OpeningMarks;
    internal void OpenMarkedFolders() => controller.OpenMarkedFolders(this);
    internal void ClearMarks() => controller.ClearMarks(this);
    internal void ShowFavorites()
    {
        if (full) Full();
        if (Settings.Collapsed) Fold();
        filter = 2;
        folder = tag = null;
        Search.Clear();
        RefreshLibrary();
    }
    internal void ShowSettings()
    {
        var body = new StackPanel();
        var dialog = Ui.Dialog(this, "播放器设置", body);
        var row = new DockPanel { Margin = new(4, 6, 4, 18) };
        row.Children.Add(new TextBlock { Text = "收藏权重", Margin = new(0, 0, 16, 0) });
        var label = new TextBlock { Text = $"{Settings.FavoriteWeight}×", Foreground = Ui.Brush("#25F4EE"), Margin = new(16, 0, 0, 0) };
        DockPanel.SetDock(label, Dock.Right);
        row.Children.Add(label);
        var slider = new Slider
        {
            Minimum = 1, Maximum = 5, Value = Settings.FavoriteWeight, IsSnapToTickEnabled = true,
            TickFrequency = 1, SmallChange = 1, LargeChange = 1, IsMoveToPointEnabled = true,
            ToolTip = "随机刷时每条收藏视频的相对权重，1× 表示与普通视频相同"
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, "随机刷收藏权重");
        slider.ValueChanged += (_, e) =>
        {
            Settings.FavoriteWeight = (int)Math.Round(e.NewValue);
            label.Text = $"{Settings.FavoriteWeight}×";
            Store.Save(settings: true);
            RefreshLibrary();
        };
        row.Children.Add(slider);
        body.Children.Add(row);
        void Option(string title, bool enabled, Action<bool> set)
        {
            var check = new CheckBox { Content = title, IsChecked = enabled };
            check.Click += (_, _) => { set(check.IsChecked == true); Store.Save(settings: true); };
            body.Children.Add(check);
        }
        Option("打开播放窗时最小化 MFP", Settings.MinimizeHost, value => Settings.MinimizeHost = value);
        Option("检测到外部播放器连接时提醒", Settings.WarnExternal, value => Settings.WarnExternal = value);
        var tools = new WrapPanel { Margin = new(0, 14, 0, 10) };
        tools.Children.Add(Ui.Button("管理视频目录", () => controller.Manage(dialog)));
        tools.Children.Add(Ui.Button("立即重新扫描", () => controller.Scan(true)));
        tools.Children.Add(Ui.Button("清理缩略图缓存", controller.ClearCache));
        tools.Children.Add(Ui.Button("恢复默认窗口位置", () => { dialog.Close(); controller.ResetBounds(); }));
        body.Children.Add(tools);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(4), Foreground = Ui.Brush("#B7B8C4") };
        void UpdateStatus() => status.Text = Store.Error ?? (controller.Upgraded ? "检测到宿主已更新，如遇异常请重新运行部署脚本" : controller.Status);
        body.Children.Add(status);
        UpdateStatus();
        controller.StatusChanged += UpdateStatus;
        try { dialog.ShowDialog(); }
        finally { controller.StatusChanged -= UpdateStatus; }
    }
    internal void TagDialog()
    {
        if (Current is not { } video) return;
        var m = Data.For(video);
        var body = new StackPanel();
        var dialog = Ui.Dialog(this, "标签  ·  " + video.FileStem, body);
        void Render()
        {
            body.Children.Clear();
            var input = new TextBox { MaxLength = 32, Margin = new(0, 0, 6, 0), ToolTip = "输入新标签，按 Enter 保存" };
            var row = new DockPanel();
            void Add()
            {
                string name = input.Text.Trim().TrimStart('#');
                if (name.Length == 0) return;
                var tagItem = Data.Tags.Find(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (tagItem == null) Data.Tags.Add(tagItem = new(Guid.NewGuid().ToString("N"), name, "#FE2C55"));
                if (!m.TagIds.Contains(tagItem.Id)) m.TagIds.Add(tagItem.Id);
                Store.Save(); Render();
            }
            input.KeyDown += (_, e) => { if (e.Key == Key.Enter) Add(); };
            var add = Ui.Button("添加并标记", Add);
            DockPanel.SetDock(add, Dock.Right);
            row.Children.Add(add); row.Children.Add(input); body.Children.Add(row);
            foreach (var t in Data.Tags)
            {
                var line = new DockPanel { Margin = new(0, 8, 0, 0) };
                var cb = new CheckBox { Content = "#" + t.Name, IsChecked = m.TagIds.Contains(t.Id) };
                cb.Click += (_, _) => { if (cb.IsChecked == true) m.TagIds.Add(t.Id); else m.TagIds.Remove(t.Id); Store.Save(); };
                var del = Ui.Button("删除", () =>
                {
                    if (MessageBox.Show(dialog, $"从所有视频中删除标签「{t.Name}」？", "删除标签", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                    foreach (var meta in Data.VideoMeta.Values) meta.TagIds.Remove(t.Id);
                    Data.Tags.Remove(t); if (tag == t.Id) tag = null; Store.Save(); Render();
                });
                DockPanel.SetDock(del, Dock.Right); line.Children.Add(del); line.Children.Add(cb); body.Children.Add(line);
            }
            input.Focus();
        }
        Render(); dialog.ShowDialog(); RefreshLibrary();
    }
    internal void Scripts()
    {
        if (Current is not { } video) return;
        var menu = new ContextMenu { PlacementTarget = overlay.Badge };
        var meta = Data.For(video);
        void Bind(string? path)
        {
            if (Current != video) return;
            if (path == null) meta.ScriptOverrides.Clear(); else meta.ScriptOverrides["ALL"] = path;
            Store.Save(); Play(video);
        }
        menu.AddMenu("选择 .funscript 文件…", () =>
        {
            var picker = new OpenFileDialog { Filter = "体感脚本|*.funscript" };
            if (picker.ShowDialog(this) == true) Bind(picker.FileName);
        });
        menu.AddMenu("恢复自动匹配", () => Bind(null));
        var local = new MenuItem { Header = "同目录脚本" };
        try
        {
            foreach (var file in Directory.EnumerateFiles(video.FolderPath, "*.funscript").OrderByDescending(p => Path.GetFileName(p).StartsWith(video.FileStem, StringComparison.OrdinalIgnoreCase)))
            {
                var item = new MenuItem { Header = Path.GetFileName(file), IsChecked = meta.ScriptOverrides.GetValueOrDefault("ALL") == file };
                item.Click += (_, _) => Bind(file); local.Items.Add(item);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { overlay.Toast(e.Message); }
        local.IsEnabled = local.Items.Count > 0;
        menu.Items.Add(local);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = $"全局脚本偏移   {host.Read<double>("Media::ScriptOffset") * 1000:0} ms", IsEnabled = false });
        foreach (double ms in new[] { -50d, 50d, 0d })
            menu.AddMenu(ms == 0 ? "重置偏移" : $"{ms:+0;-0} ms", async () =>
            {
                host.RunAction("Media::ScriptOffset::" + (ms == 0 ? "Set" : "Offset"), ms / 1000);
                await Task.Delay(120);
                if (!closing) overlay.Toast($"全局偏移   {host.Read<double>("Media::ScriptOffset") * 1000:0} ms");
            });
        menu.IsOpen = true;
    }
    internal void Audio()
    {
        if (!host.RunAction("AudioReactive::" + (localAudio ? "Stop" : "Start"))) { overlay.Toast("宿主未提供音频随动动作"); return; }
        localAudio = !localAudio;
        overlay.AudioState(localAudio);
        overlay.Toast(localAudio ? "已请求开启随动，请选默认系统输出或 MultiFunPlayer 进程" : "已请求关闭随动");
    }
    internal void PauseExternal() => sync?.PauseExternal();
    internal void ModeClick(object? sender = null, RoutedEventArgs? e = null)
    {
        Settings.Mode = (PlayMode)(((int)Settings.Mode + 1) % 3);
        Store.Save(settings: true);
        RefreshLibrary();
        overlay.Toast(ModeButton.Content.ToString()!);
    }
    internal void Speed(double value)
    {
        normalSpeed = value;
        mpv?.Speed(value);
    }
    internal void Boost(bool on)
    {
        if (accelerated == on || sync?.Last == null) return;
        if (on) normalSpeed = sync.Last.Speed;
        accelerated = on;
        mpv?.Speed(on ? 2 : normalSpeed);
        overlay.Toast(on ? "正在以 2× 播放" : $"恢复 {normalSpeed:0.##}×");
    }
    internal void Volume(int delta)
    {
        if (delta == 0) Settings.Mute = !Settings.Mute;
        else { Settings.Mute = false; Settings.Volume = Math.Clamp(Settings.Volume + delta, 0, 100); }
        SetVolume(Settings.Volume, Settings.Mute);
        overlay.Toast(Settings.Mute ? "已静音" : $"音量  {Settings.Volume:0}%");
    }
    internal void SetVolume(double level, bool mute = false)
    {
        Settings.Volume = level; Settings.Mute = mute;
        mpv?.Volume(level, mute);
        overlay.SoundState(level, mute);
    }
    internal (double Level, bool Muted) Sound => (Settings.Volume, Settings.Mute);
    internal void Fold(object? sender = null, RoutedEventArgs? e = null)
    {
        if (full) return;
        Settings.Collapsed = !Settings.Collapsed;
        Sidebar.BeginAnimation(WidthProperty, new DoubleAnimation(Settings.Collapsed ? 0 : 248, TimeSpan.FromMilliseconds(175)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
    internal void DragTitle(object sender, MouseButtonEventArgs e)
    {
        if (!full && e.LeftButton == MouseButtonState.Pressed && !e.Handled) DragMove();
    }
    void FullClick(object sender, RoutedEventArgs e) => Full();
    internal void Full()
    {
        Sidebar.BeginAnimation(WidthProperty, null);
        if (!full)
        {
            restore = RestoreBounds; priorState = WindowState; WindowState = WindowState.Normal;
            Sidebar.Width = 0;
            ResizeMode = ResizeMode.NoResize;
            OverlaySyncHelper.Fullscreen(this);
        }
        else
        {
            ResizeMode = ResizeMode.CanResize;
            Sidebar.Width = Settings.Collapsed ? 0 : 248;
            Left = restore.Left; Top = restore.Top; Width = restore.Width; Height = restore.Height;
            WindowState = priorState;
        }
        full = !full;
        overlay.SetFullscreen(full);
    }
    void KeyDownShared(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox || !initialized) return;
        overlay.ShowControls();
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 15 : 5;
        if (e.IsRepeat && e.Key is not (Key.Up or Key.Down or Key.Left or Key.J or Key.K)) { e.Handled = true; return; }
        switch (e.Key)
        {
            case Key.Up: case Key.K: Move(-1); break;
            case Key.Down: case Key.J: Move(1); break;
            case Key.Left: sync?.Seek((sync.Last?.Position ?? 0) - step); break;
            case Key.Right: if (step == 15) sync?.Seek((sync.Last?.Position ?? 0) + step); else { keyHeld = true; rightKey.Start(); } break;
            case Key.Space: Pause(); break;
            case Key.L: Favorite(); break;
            case Key.B when Keyboard.Modifiers == ModifierKeys.None: ToggleMark(); break;
            case Key.Tab: Fold(); break;
            case Key.M: Volume(0); break;
            case Key.A: Audio(); break;
            case Key.R: ModeClick(); break;
            case Key.F: case Key.Enter: Full(); break;
            case Key.Escape when full: Full(); break;
            default: return;
        }
        e.Handled = true;
    }
    void CancelKey() { rightKey.Stop(); keyHeld = false; Boost(false); }
    void KeyUpShared(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Right || !keyHeld) return;
        if (!accelerated) sync?.Seek((sync.Last?.Position ?? 0) + 5);
        CancelKey(); e.Handled = true;
    }
}
