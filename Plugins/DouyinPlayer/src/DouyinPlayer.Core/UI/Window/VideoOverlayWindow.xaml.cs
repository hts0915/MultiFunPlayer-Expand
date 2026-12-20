using System.Windows.Media.Animation;
using System.Windows.Controls.Primitives;

namespace DouyinPlayer.Core.UI;

public partial class VideoOverlayWindow : Window
{
    readonly DouyinPlayerWindow main;
    readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(2.8) };
    readonly DispatcherTimer single = new() { Interval = TimeSpan.FromMilliseconds(230) };
    readonly DispatcherTimer hold = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly Dictionary<DeviceAxis, (TextBlock Label, Border Meter)> levels = new();
    readonly TextBlock like, mark, markIcon, audio, sound, speed;
    bool marked;
    bool held;
    string? ignored, conflict;
    string lastTime = "";
    bool? paused;
    double lastSpeed;
    const int HideDelayMs = 2500;
    bool fullscreen, controlsHidden;
    long lastInput;
    Point lastPointer;
    internal VideoOverlayWindow(DouyinPlayerWindow main)
    {
        this.main = main;
        InitializeComponent();
        PreviewMouseMove += (_, e) =>
        {
            // Changing visibility can trigger a WPF mouse move without any physical motion.
            var point = e.GetPosition(this);
            if (point == lastPointer) return;
            lastPointer = point;
            ShowControls();
        };
        PreviewMouseDown += (_, _) => ShowControls();
        PreviewMouseUp += (_, _) => ShowControls();
        Header.MouseLeftButtonDown += main.DragTitle;
        Minimize.Click += (_, _) => main.WindowState = WindowState.Minimized;
        Maximize.Click += (_, _) => main.Full();
        ExitFullscreen.Click += (_, _) => main.Full();
        Exit.Click += (_, _) => main.Close();
        MenuButton.Click += main.Fold;
        Browse.Click += (_, _) => main.Browse();
        Add.Click += main.AddFolder;
        Play.Click += (_, _) => main.Pause();
        Next.Click += (_, _) => main.Move(1);
        Prev.Click += (_, _) => main.Move(-1);
        Loop.Click += main.ModeClick;
        Badge.Click += (_, _) => main.Scripts();
        StopExternal.Click += (_, _) => { main.PauseExternal(); Dismiss(); };
        Ignore.Click += (_, _) => Dismiss();
        toastTimer.Tick += (_, _) => { toastTimer.Stop(); ToastBox.Visibility = Visibility.Collapsed; };
        single.Tick += (_, _) => { single.Stop(); main.Pause(); };
        hold.Tick += (_, _) => { hold.Stop(); held = true; main.Boost(true); };
        Surface.MouseLeftButtonDown += (_, e) =>
        {
            if (single.IsEnabled) { single.Stop(); main.Favorite(true); }
            else single.Start();
            e.Handled = true;
        };
        Surface.MouseRightButtonDown += (_, e) => { held = false; Surface.CaptureMouse(); hold.Start(); e.Handled = true; };
        Surface.MouseRightButtonUp += (_, e) =>
        {
            hold.Stop();
            bool shortClick = !held;
            Surface.ReleaseMouseCapture();
            if (shortClick) Menu();
            e.Handled = true;
        };
        Surface.LostMouseCapture += (_, _) => { hold.Stop(); if (held) main.Boost(false); held = false; };
        PreviewMouseWheel += (_, e) =>
        {
            ShowControls();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) main.Volume(Math.Sign(e.Delta) * 5);
            else main.Move(-Math.Sign(e.Delta));
            e.Handled = true;
        };
        Closed += (_, _) => { toastTimer.Stop(); single.Stop(); hold.Stop(); };
        like = ActionButton("\uEB51", "收藏", () => main.Favorite());
        markIcon = ActionButton("\uE7C1", "标记", main.ToggleMark, out mark);
        ActionButton("\uE8EC", "标签", main.TagDialog);
        ActionButton("\uE9D9", "脚本", main.Scripts);
        audio = ActionButton("\uE8D6", "随动", main.Audio);
        speed = ActionButton("\uEC4A", "1×", SpeedMenu, true);
        sound = ActionButton("\uE767", "音量", VolumeMenu);
        ActionButton("\uE712", "更多", Menu);
        SoundState(main.Sound.Level, main.Sound.Muted);
        foreach (var axis in DeviceAxis.All.Take(6))
        {
            var panel = new StackPanel { Margin = new(8, 0, 0, 0) };
            var label = new TextBlock { Text = axis.Name, FontFamily = new("Consolas"), FontSize = 11 };
            var meter = new Border { Height = 2, HorizontalAlignment = HorizontalAlignment.Left, Background = Ui.Brush("#25F4EE") };
            panel.Children.Add(label); panel.Children.Add(meter);
            levels[axis] = (label, meter); Levels.Children.Add(panel);
        }
        Empty("把本地视频拖到这里");
    }

    internal void SetFullscreen(bool value)
    {
        fullscreen = value;
        Header.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        lastPointer = Mouse.GetPosition(this);
        lastInput = Environment.TickCount64;
        SetControlsHidden(false);
    }

    internal void ShowControls()
    {
        if (!fullscreen) return;
        lastInput = Environment.TickCount64;
        if (controlsHidden) SetControlsHidden(false);
    }

    void SetControlsHidden(bool hidden)
    {
        controlsHidden = hidden;
        Cursor = hidden ? Cursors.None : null;
        Shading.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        ExitFullscreen.Visibility = fullscreen && !hidden ? Visibility.Visible : Visibility.Collapsed;
        Rail.Visibility = Footer.Visibility = !hidden && Welcome.Visibility != Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    TextBlock ActionButton(string glyph, string title, Action action, bool returnTitle = false)
    {
        var icon = ActionButton(glyph, title, action, out var text);
        return returnTitle ? text : icon;
    }
    TextBlock ActionButton(string glyph, string title, Action action, out TextBlock text)
    {
        var stack = new StackPanel();
        var icon = new TextBlock { Text = glyph, FontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 23, HorizontalAlignment = HorizontalAlignment.Center };
        text = new TextBlock { Text = title, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 5, 0, 0) };
        stack.Children.Add(icon); stack.Children.Add(text);
        var button = Ui.Button("", action);
        button.Content = stack;
        button.Background = Ui.Brush("#A8181A22");
        button.Padding = new(5, 8, 5, 8);
        button.Width = 54;
        button.Margin = new(2, 4, 2, 4);
        Actions.Children.Add(button);
        return icon;
    }
    internal void Mark(bool marked)
    {
        this.marked = marked;
        mark.Text = marked ? "已标记" : "标记";
        mark.Foreground = markIcon.Foreground = marked ? Ui.Brush("#FFCB58") : Brushes.White;
    }
    void Menu()
    {
        var menu = new ContextMenu { PlacementTarget = Surface, Placement = PlacementMode.MousePoint };
        menu.AddMenu("打开视频…", main.Browse);
        menu.AddMenu("添加文件夹…", () => main.AddFolder());
        menu.AddMenu("播放 / 暂停      Space", main.Pause);
        menu.AddMenu("收藏      L", () => main.Favorite());
        menu.AddMenu("我的收藏", main.ShowFavorites);
        if (main.Current != null) menu.AddMenu(marked ? "取消标记      B" : "标记      B", main.ToggleMark);
        var locations = new MenuItem
        {
            Header = main.OpeningMarks ? "正在打开标记视频位置…" : $"打开标记视频位置（{main.MarkCount}）",
            IsEnabled = main.MarkCount > 0 && !main.OpeningMarks
        };
        locations.Click += (_, _) => main.OpenMarkedFolders();
        menu.Items.Add(locations);
        if (main.MarkCount > 0 && !main.OpeningMarks) menu.AddMenu("清空标记…", main.ClearMarks);
        menu.AddMenu("切换播放模式      R", () => main.ModeClick());
        menu.AddMenu("静音      M", () => main.Volume(0));
        menu.AddMenu("播放器设置…", main.ShowSettings);
        menu.AddMenu("全屏 / 退出全屏      F", main.Full);
        menu.AddMenu("关闭播放器", main.Close);
        menu.IsOpen = true;
    }
    void SpeedMenu()
    {
        var menu = new ContextMenu { PlacementTarget = speed, Placement = PlacementMode.Left };
        foreach (var rate in new[] { .5, .75, 1, 1.25, 1.5, 1.75, 2 }) menu.AddMenu($"{rate}×", () => main.Speed(rate));
        menu.IsOpen = true;
    }
    void VolumeMenu()
    {
        var menu = new ContextMenu { PlacementTarget = sound, Placement = PlacementMode.Left };
        var slider = new Slider { Minimum = 0, Maximum = 100, Width = 150, Value = main.Sound.Level, IsMoveToPointEnabled = true };
        slider.ValueChanged += (_, _) => main.SetVolume(slider.Value);
        menu.Items.Add(new MenuItem { Header = slider, StaysOpenOnClick = true });
        menu.AddMenu(main.Sound.Muted ? "取消静音" : "静音", () => main.Volume(0));
        menu.IsOpen = true;
    }
    internal void SoundState(double level, bool muted) => sound.Text = muted || level == 0 ? "\uE74F" : "\uE767";
    internal void AudioState(bool on)
    {
        audio.Foreground = on ? Ui.Brush("#25F4EE") : Brushes.White;
        audio.ToolTip = on ? "本地提示 · 已请求开启" : "本地提示 · 已请求关闭";
    }
    internal void ShowHost(string? output, string? external, Dictionary<DeviceAxis, IScriptResource> scripts, IMfpHostBridge host)
    {
        Connection.Text = output == null ? "●  MFP" : "●  " + output;
        Connection.MaxWidth = 155;
        Connection.ToolTip = output == null ? "未检测到已连接的输出设备" : output + " 已连接";
        foreach (var (axis, (label, meter)) in levels)
        {
            var enabled = scripts.ContainsKey(axis);
            label.Opacity = enabled ? 1 : .45;
            var v = enabled ? host.Read<double>("Axis::Value", axis) : 0;
            meter.Width = double.IsFinite(v) ? Math.Clamp(v, 0, 1) * 14 : 0;
        }
        if (external == null) ignored = null;
        conflict = external;
        Conflict.Visibility = external != null && external != ignored ? Visibility.Visible : Visibility.Collapsed;
        ConflictText.Text = $"{external} 已连接，进度可能冲突。请先暂停或断开。";
    }
    void Dismiss() { ignored = conflict; Conflict.Visibility = Visibility.Collapsed; }
    internal void Empty(string title)
    {
        WelcomeTitle.Text = title;
        Welcome.Visibility = Visibility.Visible;
        Preview.Visibility = Paused.Visibility = Visibility.Collapsed;
        SetControlsHidden(false);
        FileLabel.Text = "";
    }
    internal void SwitchTo(MediaItem v, int direction, bool favorite, string? image)
    {
        single.Stop();
        paused = null;
        Welcome.Visibility = Paused.Visibility = Visibility.Collapsed;
        if (!controlsHidden) Rail.Visibility = Footer.Visibility = Visibility.Visible;
        FileLabel.Text = v.FileName;
        TitleText.Text = v.FileStem;
        Info.Text = Path.GetFileName(v.FolderPath);
        Badge.Content = "匹配中…";
        Clock.Text = lastTime = "00:00 / --:--";
        SeekBar.Set(null, 0); SeekBar.ShowPosition(0);
        Preview.Source = Ui.Image(image);
        Preview.Visibility = Visibility.Visible;
        Like(favorite, false);
        var transform = new TranslateTransform();
        Footer.RenderTransform = transform;
        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(36 * direction, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
    internal void LoadedVideo() { Preview.Visibility = Visibility.Collapsed; Preview.Source = null; }
    internal void Video(VideoInfo info)
    {
        string res = info.Width >= 3840 ? "4K" : $"{info.Width} × {info.Height}";
        Info.Text = $"{Path.GetFileName(main.Current?.FolderPath)}   ·   {res}  {info.Fps:0.#} fps   ·   {info.Video}   {info.Audio}   {info.Decoder}";
    }
    internal void Position(PlaybackFrame frame)
    {
        if (fullscreen)
        {
            // Keep controls available during seeks, button presses and popup menus.
            if (frame.Paused || Mouse.Captured != null) ShowControls();
            else if (!controlsHidden && Environment.TickCount64 - lastInput >= HideDelayMs)
                SetControlsHidden(true);
        }
        SeekBar.ShowPosition(frame.Position);
        var time = Ui.Time(frame.Position) + " / " + Ui.Time(frame.Duration);
        if (lastTime != time) Clock.Text = lastTime = time;
        if (paused != frame.Paused)
        {
            paused = frame.Paused;
            Paused.Visibility = frame.Paused ? Visibility.Visible : Visibility.Collapsed;
            Play.Content = frame.Paused ? "▶" : "Ⅱ";
        }
        if (lastSpeed != frame.Speed) { lastSpeed = frame.Speed; speed.Text = $"{frame.Speed:0.##}×"; }
    }
    internal void SetScript(int count)
    {
        Badge.Content = count == 0 ? "无脚本 · 点击绑定" : $"{count} 轴脚本";
        Badge.Foreground = count == 0 ? Brushes.Orange : Ui.Brush("#25F4EE");
    }
    internal void Toast(string message)
    {
        ToastText.Text = message;
        ToastBox.Visibility = Visibility.Visible;
        toastTimer.Stop(); toastTimer.Start();
    }
    internal void Like(bool favorite, bool animate)
    {
        like.Text = favorite ? "\uEB52" : "\uEB51";
        like.Foreground = favorite ? Ui.Brush("#FE2C55") : Brushes.White;
        if (!animate) return;
        var duration = TimeSpan.FromMilliseconds(580);
        Heart.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, duration) { AccelerationRatio = .8 });
        var pulse = new DoubleAnimation(.4, 1.3, duration) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut } };
        Heart.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        Heart.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
    }
}
