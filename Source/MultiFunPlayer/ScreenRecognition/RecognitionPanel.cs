using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using MaterialDesignThemes.Wpf;
using MultiFunPlayer.Plugin;
using Newtonsoft.Json.Linq;

namespace MultiFunPlayer.ScreenRecognition;

internal sealed class RecognitionPanel
{
    public int Layers
    {
        get => _layers;
        set
        {
            _layers = value & 15;
            RestoreSwitches();
        }
    }

    private Task _worker;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private string _pending;
    private bool _closing;
    private readonly Dictionary<string, TextBlock> _coordinates = new();
    private StackPanel _bodyRows, _pairRows, _duoRows, _jointRows;
    private TextBlock _jointState;
    private TextBlock _separation, _pairState, _duoState;
    private readonly CheckBox[] _switches = new CheckBox[4];
    private readonly Dictionary<string, Brush> _colors = new();
    private volatile int _layers = 15;
    private CancellationTokenSource _session;
    private Button _toggle;
    private PluginViewBase _view;
    private TextBlock _status, _hint, _count, _backend;
    private Image _preview;
    private StackPanel _placeholder;
    private bool _restoring;

    internal FollowPanel Follow { get; }

    public RecognitionPanel(StyletIoC.IContainer container)
    {
        Follow = new FollowPanel(container);
        Follow.ModeChanged += () =>
        {
            _pending = null;
            if (_status == null) return;
            ResetPanel(_session == null ? "准备就绪" : "正在切换", _session == null ? "点击开始识别" : "正在切换识别模式…");
        };
        _refresh.Tick += (_, _) =>
        {
            var sample = Interlocked.Exchange(ref _pending, null);
            if (sample == null) return;
            try { Display(JObject.Parse(sample)); }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Warn(ex, "识别预览更新失败");
                Follow.Stop();
                _session?.Cancel();
            }
        };
        Application.Current.Exit += (_, _) =>
        {
            _closing = true;
            Follow.Stop();
            _session?.Cancel();
            _refresh.Stop();
            if (_worker != null)
                try { _worker.Wait(TimeSpan.FromSeconds(4)); } catch (AggregateException) { }
        };
    }

    private void RestoreSwitches()
    {
        if (_toggle == null) return;
        _restoring = true;
        for (int i = 0; i < 4; i++) _switches[i].IsChecked = (_layers & (1 << i)) != 0;
        _restoring = false;
    }

    private void UpdateSwitches(object sender, RoutedEventArgs args)
    {
        if (_restoring) return;
        var layers = 0;
        for (int i = 0; i < 4; i++)
            if (_switches[i]?.IsChecked == true) layers |= 1 << i;
        _layers = layers;
    }

    private async void Toggle(object sender, RoutedEventArgs args)
    {
        if (_session != null)
        {
            Follow.Stop();
            _toggle.IsEnabled = false;
            _status.Text = "正在停止";
            _session.Cancel();
            return;
        }
        using var session = new CancellationTokenSource();
        _session = session;
        _toggle.Content = "停止识别";
        ResetPanel("正在加载", "正在准备内置识别模型…");
        _refresh.Start();
        string error = null;
        try
        {
            Follow.Start();
            _worker = RecognitionEngine.RunAsync(session.Token, () => _layers | Follow.ModeBits,
                json =>
                {
                    if (json.StartsWith('@')) Follow.Receive(json[1..]);
                    else Interlocked.Exchange(ref _pending, json);
                });
            await _worker.ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (Exception e)
        {
            error = "识别启动失败，请查看播放器日志。";
            NLog.LogManager.GetCurrentClassLogger().Error(e, "内置屏幕识别异常");
        }
        finally
        {
            Follow.Stop();
            _refresh.Stop();
            _pending = null;
            _session = null;
            _worker = null;
            if (!_closing)
            {
                _toggle.Content = "开始识别";
                _toggle.IsEnabled = true;
                ResetPanel(error == null ? "已停止" : "识别异常", error ?? "点击开始，自动搜索屏幕中的人物");
            }
        }
    }

    private void ResetPanel(string status, string hint)
    {
        _status.Text = status;
        _view?.SetCurrentValue(PluginViewBase.StatusContentProperty, null);
        _hint.Text = hint;
        _placeholder.Visibility = Visibility.Visible;
        _preview.Source = null;
        _backend.Text = "";
        UpdateLayoutMode(0);
        _separation.Text = "—";
        _pairState.Text = "等待识别";
        _duoState.Text = "等待双人定位";
        _jointState.Text = "等待单人骨架";
        foreach (var cell in _coordinates.Values) cell.Text = "—";
    }

    private void UpdateLayoutMode(int count)
    {
        bool pair = Follow.PairMode;
        var duo = Follow.DuoMode;
        bool skeleton = Follow.SkeletonMode;
        _bodyRows.Visibility = pair || duo || skeleton ? Visibility.Collapsed : Visibility.Visible;
        _jointRows.Visibility = skeleton ? Visibility.Visible : Visibility.Collapsed;
        _duoRows.Visibility = duo ? Visibility.Visible : Visibility.Collapsed;
        _pairRows.Visibility = pair ? Visibility.Visible : Visibility.Collapsed;
        _count.Text = $"{count} / {(skeleton ? FollowPanel.Joints.Count : duo ? 4 : pair ? 2 : 19)}";
        for (int i = 0; i < _switches.Length; ++i)
            _switches[i].IsEnabled = duo || skeleton ? i == 2 : !pair || i == 1;
    }

    private void Display(JObject sample)
    {
        var state = (string)sample["state"];
        bool pair = state == "pair";
        bool duo = state == "duo";
        bool skeleton = state == "skeleton";
        if ((pair || duo || skeleton || state == "tracking") &&
            (pair != Follow.PairMode || duo != Follow.DuoMode || skeleton != Follow.SkeletonMode)) return;
        if (state != "tracking" && !pair && !duo && !skeleton)
        {
            if (Follow.SkeletonMode) ResetPanel("搜索中", Follow.Settings.Six
                ? "正在查找骨盆，请让双肩和双髋入镜" : "正在查找单人骨架，请让肩部或髋部入镜");
            else if (Follow.DuoMode) ResetPanel("搜索中", "正在搜索两人的肩部和髋部…");
            else if (state == "loading") ResetPanel("正在加载", "正在加载人体与手部模型…");
            else ResetPanel("搜索中", "请让人物出现在屏幕上");
            _backend.Text = (string)sample["backend"] ?? "";
            return;
        }
        _status.Text = Follow.Armed ? "设备跟随中    ·    F8 停止" : duo ? "双人识别" : pair ? "双点识别" : "正在跟踪";
        _view.StatusContent = Follow.Armed ? "跟随中" : null;
        _backend.Text = (string)sample["backend"];
        var positions = (JObject)sample["positions"];
        var proxies = sample["proxies"]?.Values<string>().ToHashSet() ?? new HashSet<string>();
        if (!duo && !pair && proxies.Count > 0) _backend.Text += " · 单侧参考";
        UpdateLayoutMode(positions.Count);
        foreach (var (name, cell) in _coordinates)
            cell.Text = (string)positions[name] ?? "—";
        if (skeleton)
        {
            var key = Follow.Settings.TargetKey;
            var reference = Follow.Settings.AnchorKey;
            bool held = (string)sample["match"] == "hold";
            string missing = positions[key] == null ? key :
                reference != "screen" && positions[reference] == null ? reference : null;
            bool incomplete = Follow.Settings.Six && (bool?)sample["pelvisValid"] != true;
            _jointState.Text = held ? "暂时丢失骨架，暂停输出"
                : incomplete ? "六轴定位不足，请让双肩和双髋入镜"
                : Follow.Settings.Six ? "橙色 · 骨盆中心    双肩和双髋已定位"
                : key == reference ? "目标与参照需要不同"
                : missing != null ? $"未找到{FollowPanel.Joints[missing]}，请检查画面或切换部位"
                : proxies.Contains(key) || proxies.Contains(reference) ? "≈ 使用可见单侧关节作为参考"
                : reference == "screen" ? $"橙色 · {FollowPanel.Joints[key]}    相对屏幕"
                : $"橙色 · {FollowPanel.Joints[key]}    蓝色 · {FollowPanel.Joints[reference]}";
            _status.Text = held || incomplete || missing != null ? "等待关节定位"
                : Follow.Armed ? "骨架跟随中    ·    F8 停止" : "单人骨架";
        }
        if (duo)
        {
            _duoState.Text = (string)sample["match"] switch
            {
                "duo" when proxies.Count > 0 => "≈ 单侧关节代替中心    ·    橙色 A    蓝色 B",
                "duo" => "已定位两人    ·    橙色 A    蓝色 B",
                "single" => "只定位到一人，正在复查另一人",
                "hold" => "遮挡或漏检，暂停输出",
                "changed" => "画面突变，重新定位",
                "overlap" => "骨架重叠，无法区分两人",
                "ambiguous" => "人物配对不明确，重新定位",
                _ => "正在从不同方向查找两人的肩部和髋部"
            };
            if ((string)sample["view"] is { Length: > 0 } route) _backend.Text += " · " + route;
            if ((string)sample["match"] == "single") _status.Text = "只找到一人，正在复查";
        }
        if (pair)
        {
            var match = (string)sample["match"];
            string estimated = (string)sample["estimated"];
            bool profile = (bool?)sample["profile"] == true;
            if ((bool?)sample["local"] == true) _backend.Text += " · 多角度复查";
            if (profile && estimated != "mouth") _coordinates["mouth"].Text = "≈ " + _coordinates["mouth"].Text;
            if (estimated != null && _coordinates.TryGetValue(estimated, out var estimateCell))
                estimateCell.Text = "≈ " + estimateCell.Text;
            _pairState.Text = match switch
            {
                "paired" when profile => "已配对 · 侧脸，橙色空心点为嘴角中点",
                "paired" => "两点已配对",
                "anchor" => "参照被遮挡 · 蓝色空心点由周围特征估算",
                "flow" => estimated == "mouth" ? "嘴部短时遮挡，按周围特征跟踪" : "参照点短时遮挡，按局部特征跟踪",
                "hold" => "遮挡过多，暂停输出并等待原目标",
                "lost" => "遮挡超时，重新搜索",
                "ambiguous" => "有多个可能的配对，暂停输出",
                "changed" => "画面变化，重新定位",
                _ when positions.Count == 2 => "两点过远，等待有效配对",
                _ when profile => "已定位侧脸嘴角，等待可见参照",
                _ when positions["mouth"] != null => "已定位嘴部，等待可见阴茎区域",
                _ when positions["penis"] != null => "已定位参照，等待嘴部",
                _ => "正在搜索嘴部和可见阴茎区域"
            };
            _separation.Text = "—";
            if ((match is "paired" or "flow" or "anchor") && sample["targets"]?["mouth"] is JArray a && sample["targets"]?["penis"] is JArray b)
            {
                double dx = (double)a[0]-(double)b[0], dy = (double)a[1]-(double)b[1];
                _separation.Text = (estimated != null || profile ? "≈ " : "") + $"{Math.Sqrt(dx*dx+dy*dy):F1} px";
            }
        }

        var drawing = new DrawingGroup();
        var shapes = new List<(Brush Color, Geometry Shape)>();
        var bounds = Rect.Empty;
        foreach (var line in (JObject)sample["paths"])
        {
            if (!_colors.TryGetValue(line.Key, out var color))
            {
                color = new SolidColorBrush((Color)ColorConverter.ConvertFromString(line.Key));
                color.Freeze();
                _colors[line.Key] = color;
            }
            var shape = Geometry.Parse((string)line.Value);
            bounds.Union(shape.Bounds);
            shapes.Add((color, shape));
        }
        _placeholder.Visibility = shapes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (shapes.Count == 0)
        {
            _preview.Source = null;
            _hint.Text = skeleton ? _jointState.Text : duo ? _duoState.Text : pair ? _pairState.Text : _layers == 0 ? "图层已隐藏，坐标仍在更新" : "正在定位可见部位…";
            return;
        }
        var thickness = Math.Max(0.7, Math.Max(bounds.Width, bounds.Height) / 155);
        using (var context = drawing.Open())
        {
            foreach (var (color, shape) in shapes)
                context.DrawGeometry(null, new Pen(color, skeleton ? thickness*1.9 : thickness)
                    { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, shape);
            if (skeleton && sample["nodes"] is JArray nodes)
            {
                var edge = new Pen(Brushes.MidnightBlue, thickness*.8);
                foreach (var node in nodes.OfType<JArray>())
                    context.DrawEllipse(Brushes.WhiteSmoke, edge, new Point((double)node[0], (double)node[1]),
                                        2.35*thickness, 2.35*thickness);
            }
            // Mark the actual point used for motion, including the midpoint of paired detections.
            void Mark(string key, Brush brush)
            {
                if (sample["targets"]?[key] is not JArray { Count: 2 } point) return;
                var center = new Point((double)point[0], (double)point[1]);
                if ((string)sample["estimated"] == key || proxies.Contains(key))
                    context.DrawEllipse(null, new Pen(brush, thickness*2), center, 4 * thickness, 4 * thickness);
                else context.DrawEllipse(brush, new Pen(Brushes.Black, 1.5 * thickness), center, 5 * thickness, 5 * thickness);
                context.DrawEllipse(null, new Pen(Brushes.White, thickness), center, 6 * thickness, 6 * thickness);
            }
            Mark(Follow.Settings.AnchorKey, Brushes.DeepSkyBlue);
            Mark(Follow.Settings.TargetKey, Brushes.Orange);
        }
        drawing.Freeze();
        _preview.Source = new DrawingImage(drawing);
    }

    private static TextBlock Label(string text, double size = 13, double opacity = 1)
    {
        var label = new TextBlock { Text = text, FontSize = size, Opacity = opacity,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        label.SetResourceReference(TextBlock.ForegroundProperty, "MaterialDesignBody");
        return label;
    }

    private static TextBlock Heading(string title)
    {
        var label = Label(title, 14);
        label.FontWeight = FontWeights.SemiBold;
        label.Margin = new Thickness(0, 12, 0, 6);
        return label;
    }

    private void AddCell(Panel table, string key, string name)
    {
        var row = new DockPanel { Height = 23, Margin = new Thickness(0, 0, 4, 0) };
        var title = Label(name, 12, .77);
        title.Width = table is UniformGrid ? (key.StartsWith("sk_") ? 57 : 45) : 76;
        row.Children.Add(title);
        var value = Label("—", 12);
        value.FontFamily = new FontFamily("Consolas");
        value.SetBinding(TextBlock.ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = value });
        row.Children.Add(value);
        _coordinates.Add(key, value);
        table.Children.Add(row);
    }

    public UIElement CreateView()
    {
        var root = new StackPanel { Margin = new Thickness(12, 8, 12, 12) };
        var controls = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _toggle = new Button { Content = "开始识别", Height = 32, Padding = new Thickness(15, 0, 15, 0) };
        _toggle.Click += Toggle;
        controls.Children.Add(_toggle);
        var shortcut = Label("本机识别    ·    F8 停止", 12, .7);
        shortcut.HorizontalAlignment = HorizontalAlignment.Right;
        controls.Children.Add(shortcut);
        root.Children.Add(controls);

        var stage = new Grid { Height = 158 };
        _preview = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(18, 12, 18, 12) };
        _preview.ToolTip = "橙色为跟随目标，蓝色为身体参照点。";
        stage.Children.Add(_preview);
        _placeholder = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var mint = new SolidColorBrush(Color.FromRgb(118, 227, 204));
        _placeholder.Children.Add(new PackIcon { Kind = PackIconKind.AccountSearchOutline,
            Width = 40, Height = 40, HorizontalAlignment = HorizontalAlignment.Center, Foreground = mint });
        _hint = new TextBlock { Foreground = Brushes.White, Opacity = .84, FontSize = 13, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, Margin = new Thickness(12, 10, 12, 4) };
        _placeholder.Children.Add(_hint);
        stage.Children.Add(_placeholder);
        _backend = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Foreground = mint, FontSize = 11, Margin = new Thickness(10) };
        stage.Children.Add(_backend);
        root.Children.Add(new Border { Child = stage, Background = new SolidColorBrush(Color.FromRgb(20, 36, 49)),
            CornerRadius = new CornerRadius(6) });

        root.Children.Add(Follow.CreateView());
        root.Children.Add(Heading("叠加图层"));
        var grid = new UniformGrid { Columns = 4 };
        foreach (var (text, index) in new[] { ("身体轮廓", 0), ("局部轮廓", 1), ("骨架", 2), ("指节", 3) })
        {
            var box = _switches[index] = new CheckBox { Content = text, Height = 29, FontSize = 13 };
            box.SetResourceReference(Control.ForegroundProperty, "MaterialDesignBody");
            box.Checked += UpdateSwitches;
            box.Unchecked += UpdateSwitches;
            grid.Children.Add(box);
        }
        root.Children.Add(grid);
        var header = new DockPanel();
        _count = Label("", 12, .7);
        _count.Margin = new Thickness(0, 12, 0, 6);
        DockPanel.SetDock(_count, Dock.Right);
        header.Children.Add(_count);
        header.Children.Add(Heading("中心坐标  (X, Y)"));
        root.Children.Add(header);
        root.Children.Add(_jointRows = new StackPanel());
        var jointGrid = new UniformGrid { Columns = 2 };
        foreach (var (key, label) in FollowPanel.Joints)
            AddCell(jointGrid, key, label);
        _jointRows.Children.Add(jointGrid);
        _jointRows.Children.Add(_jointState = Label("", 12));
        _jointState.Margin = new Thickness(0, 5, 0, 0);
        root.Children.Add(_pairRows = new StackPanel());
        AddCell(_pairRows, "mouth", "嘴部");
        AddCell(_pairRows, "penis", "阴茎区域");
        var distance = new DockPanel { Height = 24 };
        var distanceLabel = Label("两点间距", 12, .77);
        distanceLabel.Width = 76;
        distance.Children.Add(distanceLabel);
        distance.Children.Add(_separation = Label("—", 13));
        _pairRows.Children.Add(distance);
        _pairRows.Children.Add(_pairState = Label("", 12));
        _pairState.Margin = new Thickness(0, 5, 0, 0);
        root.Children.Add(_duoRows = new StackPanel());
        AddCell(_duoRows, "hip_a", "A 骨盆");
        AddCell(_duoRows, "hip_b", "B 骨盆");
        AddCell(_duoRows, "shoulder_a", "A 双肩");
        AddCell(_duoRows, "shoulder_b", "B 双肩");
        _duoRows.Children.Add(_duoState = Label("", 12));
        _duoState.Margin = new Thickness(0, 5, 0, 0);
        root.Children.Add(_bodyRows = new StackPanel());
        var table = new UniformGrid { Columns = 2 };
        AddCell(table, "head", "头部");
        AddCell(table, "torso", "躯干");
        foreach (var (key, name) in new[] { ("upper_arm", "上臂"), ("forearm", "前臂"), ("hand", "手"),
                                          ("thigh", "大腿"), ("calf", "小腿"), ("foot", "脚") })
        {
            AddCell(table, "left_" + key, "左" + name);
            AddCell(table, "right_" + key, "右" + name);
        }
        _bodyRows.Children.Add(table);
        _bodyRows.Children.Add(new Border { Height = 1, Background = Brushes.Gray, Opacity = .25, Margin = new Thickness(0, 7, 0, 7) });
        AddCell(_bodyRows, "chest", "胸部");
        AddCell(_bodyRows, "armpit", "腋下");
        AddCell(_bodyRows, "abdomen", "腹部");
        AddCell(_bodyRows, "hips", "臀部");
        AddCell(_bodyRows, "genitals", "外生殖器");
        var note = Label("以主屏左上角为原点，单位为像素。未检出时显示“—”。", 12, .65);
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(0, 9, 0, 0);
        root.Children.Add(note);
        _status = Label("", 13);
        _status.Margin = new Thickness(12, 0, 0, 0);
        RestoreSwitches();
        ResetPanel("准备就绪", "点击开始，自动搜索屏幕中的人物");
        return _view = new PluginViewBase { Content = root, ToolBarContent = _status };
    }
}
