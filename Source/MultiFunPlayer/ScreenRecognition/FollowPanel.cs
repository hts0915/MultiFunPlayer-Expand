using MultiFunPlayer.Common;
using MultiFunPlayer.OutputTarget;
using MultiFunPlayer.UI.Controls.ViewModels;
using Newtonsoft.Json.Linq;
using StyletIoC;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace MultiFunPlayer.ScreenRecognition;

internal sealed class FollowPanel
{
    private static readonly Dictionary<string, string> Modes = new()
    {
        ["pelvis6"] = "骨盆六轴跟随",
        ["skeleton"] = "单人骨架跟随",
        ["body"] = "身体部位", ["duo"] = "双人自适应 · 骨盆相对运动",
        ["distance"] = "嘴部与阴茎 · 两点间距", ["vector"] = "嘴部与阴茎 · 相对位移"
    };
    // IDs follow skeleton_tracking.KEYS. Only the bone overlay uses these
    // numeric indices. Motion packets always carry the named coordinates.
    internal static readonly Dictionary<string, string> Joints = new()
    {
        ["sk_pelvis"] = "骨盆中心", ["sk_shoulders"] = "双肩中点", ["sk_knees"] = "双膝中点",
        ["sk_nose"] = "鼻尖", ["sk_left_wrist"] = "左手腕", ["sk_right_wrist"] = "右手腕",
        ["sk_left_elbow"] = "左肘", ["sk_right_elbow"] = "右肘", ["sk_left_knee"] = "左膝",
        ["sk_right_knee"] = "右膝", ["sk_left_ankle"] = "左脚踝", ["sk_right_ankle"] = "右脚踝"
    };
    private static readonly Dictionary<string, string> JointReferences = new()
    {
        ["screen"] = "屏幕", ["sk_shoulders"] = "双肩中点", ["sk_knees"] = "双膝中点", ["sk_pelvis"] = "骨盆中心"
    };
    private static readonly Dictionary<string, string> Parts = new()
    {
        ["pelvis"] = "骨盆中心", ["chest"] = "胸部", ["hips"] = "臀部轮廓", ["abdomen"] = "腹部",
        ["genitals"] = "外生殖器", ["shoulders"] = "双肩中点", ["head"] = "头部", ["torso"] = "躯干",
        ["armpit"] = "腋下", ["left_hand"] = "左手", ["right_hand"] = "右手",
        ["left_wrist"] = "左手腕", ["right_wrist"] = "右手腕", ["left_index"] = "左食指尖", ["right_index"] = "右食指尖",
        ["left_upper_arm"] = "左上臂", ["right_upper_arm"] = "右上臂", ["left_forearm"] = "左前臂", ["right_forearm"] = "右前臂",
        ["left_thigh"] = "左大腿", ["right_thigh"] = "右大腿", ["left_knee"] = "左膝", ["right_knee"] = "右膝",
        ["left_calf"] = "左小腿", ["right_calf"] = "右小腿", ["left_foot"] = "左脚", ["right_foot"] = "右脚"
    };
    private static readonly Dictionary<string, string> References = new()
    {
        ["screen"] = "屏幕", ["pelvis"] = "骨盆中心", ["shoulders"] = "双肩中点", ["torso"] = "躯干"
    };
    private readonly IContainer _container;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(18) };
    private readonly FollowMapper _mapper = new();
    private ScriptViewModel _script;
    private OutputTargetViewModel _outputs;
    private OsrSimulatorBus _simulator;
    private OsrSimulatorViewModel _simView;
    private IOutputTarget[] _routes;
    private bool _virtual, _loading;
    private MotionPacket _pending;
    private StackPanel _options;
    private UniformGrid _picks, _jointPicks;
    private UniformGrid _basicAxes, _sixAxes;
    private readonly Dictionary<string, (CheckBox Active, CheckBox Reverse, TextBlock Value)> _channels = new();
    private ComboBox _joint, _jointRef;
    private CheckBox _autoScale;
    private TextBlock _sensitivity;
    private DockPanel _autoRow;
    private TextBlock _pairHelp;
    private ComboBox _mode;
    private volatile int _modeBits;
    public int ModeBits => _modeBits;
    public bool PairMode => _modeBits == 16;
    public bool DuoMode => _modeBits == 32;
    public bool SkeletonMode => (_modeBits & 64) != 0;
    private DockPanel _calibrationLine;
    private TextBlock _calibration;
    public event Action ModeChanged;
    private Button _button, _preview3D;
    private TextBlock _status, _meter, _pixelsLabel, _multiplierLabel;
    private ComboBox _part, _reference;
    private CheckBox _vertical, _horizontal, _reverseY, _reverseX;
    private Slider _multiplier, _pixels;
    private UniformGrid _presets;
    public FollowOptions Settings { get; private set; } = new();
    public bool Armed => _mapper.Armed;

    public FollowPanel(IContainer container)
    {
        _container = container;
        _timer.Tick += (_, _) =>
        {
            try { Tick(); }
            catch (Exception ex)
            {
                Stop();
                _status.Text = "跟随已停用，请检查输出设置";
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "屏幕跟随更新失败");
            }
        };
    }

    public void Load(JObject data)
    {
        try { Settings = data.ToObject<FollowOptions>() ?? new(); }
        catch (Newtonsoft.Json.JsonException) { Settings = new(); }
        if (!Modes.ContainsKey(Settings.Mode ?? "")) Settings.Mode = "body";
        if (!Parts.ContainsKey(Settings.Part ?? "")) Settings.Part = "pelvis";
        if (!References.ContainsKey(Settings.Reference ?? "")) Settings.Reference = "screen";
        if (!Joints.ContainsKey(Settings.Joint ?? "")) Settings.Joint = "sk_pelvis";
        if (!JointReferences.ContainsKey(Settings.JointReference ?? "")) Settings.JointReference = "screen";
        Settings.Pixels = Math.Clamp(Settings.Pixels, 30, 300);
        if (_options != null) Restore();
    }

    public void Start()
    {
        _script = _container.Get<ScriptViewModel>();
        _outputs = _container.Get<OutputTargetViewModel>();
        _simulator = _container.Get<OsrSimulatorBus>();
        _simView = _container.Get<OsrSimulatorViewModel>();
        _simView.SetRecognitionX(0);
        _pending = null;
        _mapper.Reset();
        _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
        _simView?.SetRecognitionX(null);
        Release();
        _pending = null;
        if (_button == null) return;
        _button.IsEnabled = false;
        _button.Content = "开启跟随";
        _options.IsEnabled = true;
        _status.Text = "先开始识别，确认部位后再开启跟随";
        _meter.Text = "";
        foreach (var row in _channels.Values) row.Value.Text = "—";
        _sensitivity.Text = "";
        _calibration.Text = "等待双人定位";
    }

    public void Receive(string json)
    {
        var sample = MotionPacket.Decode(json, Environment.TickCount64);
        if (sample.Track == 0) _script?.SetScreenFollow(null);
        Interlocked.Exchange(ref _pending, sample);
    }

    private void Release(string message = null)
    {
        _script?.SetScreenFollow(null);
        _simView?.ClearScreenPreview();
        _mapper.Reset(message);
        _routes = null;
    }

    private bool OtherSourceActive() => _script.IsOverrideActive || (_script.IsPlaying && _script.HasAnyLoadedScript) ||
        _outputs.AiControl?.IsMotionActive == true || _outputs.ButtplugServer?.HasTakenOverAxes == true ||
        _outputs.TCodeUdpServer?.IsActiveReceiving == true;

    private string CheckOutput(IOutputTarget[] routes, bool simulated)
    {
        if (_routes != null && (!routes.SequenceEqual(_routes) || simulated != _virtual))
            return "连接已变化，请重新开启";
        if (!FollowOptions.AxisNames.Any(Settings.Enabled)) return "请至少选择一个轴";
        if (Settings.TargetKey == Settings.AnchorKey) return "请选择不同的目标和参照";
        if (OtherSourceActive()) return "其他控制源正在使用设备";
        if (routes.Length == 0 && !simulated)
            return _simView.IsScreenWindowOpen ? "3D 试演中，未输出" : "未连接，可用 3D 预览";
        foreach (var key in FollowOptions.AxisNames)
        {
            if (!Settings.Enabled(key)) continue;
            if (!DeviceAxis.TryParse(key, out var axis) || !_script.AxisSettings.TryGetValue(axis, out var settings))
                return $"当前设备不支持 {key}";
            if (settings.BypassScript) return $"{key} 已跳过脚本";
            if (settings.SelectedMotionProvider != null && !settings.BypassMotionProvider)
                return $"{key} 有其他运动源";
            if (routes.Length > 0 && routes.All(r => r is AbstractOutputTarget output &&
                (!output.AxisSettings.TryGetValue(axis, out var item) || !item.Enabled)))
                return $"输出未启用 {key}";
        }
        return null;
    }

    private void Tick(bool request = false)
    {
        var now = Environment.TickCount64;
        var routes = _outputs.Items.Where(o => o.Status == ConnectionStatus.Connected).ToArray();
        var simulated = _simulator.IsVirtualDeviceConnected;
        var blocked = CheckOutput(routes, simulated);
        var packet = Interlocked.Exchange(ref _pending, null);
        if (packet != null && packet.TryPosition(Settings.TargetKey, "screen", out var screenX, out _))
        {
            if (DuoMode && packet.TryPosition(Settings.AnchorKey, "screen", out var other, out _))
                screenX = (screenX+other)/2;
            _simView.SetRecognitionX(screenX);
        }
        _mapper.Update(packet, Settings, now);
        if (_mapper.Armed && blocked != null) Release(blocked);
        if (request && blocked == null && _mapper.Ready)
        {
            double Current(string key) => DeviceAxis.TryParse(key, out var axis) ? _script.GetValue(axis) : .5;
            if (_mapper.Arm(now, Current("L0"), Current("L2"), Current))
                (_routes, _virtual) = (routes, simulated);
        }
        _script.SetScreenFollow(_mapper.Frame);
        if (_simView.IsScreenWindowOpen)
        {
            if (OtherSourceActive()) _simView.ClearScreenPreview();
            else
            {
                var route = routes.FirstOrDefault(r => ReferenceEquals(r, _outputs.ActiveItem))
                    as AbstractOutputTarget ?? routes.OfType<AbstractOutputTarget>().FirstOrDefault();
                _simView.UpdateScreenPreview(_script, _mapper, Settings, route, now);
            }
        }
        if (!Armed) _routes = null;
        _options.IsEnabled = !Armed;
        _button.IsEnabled = Armed || (blocked == null && _mapper.Ready);
        _button.Content = Armed ? "停止跟随" : routes.Length > 0 ? "开启设备跟随" : simulated ? "开启虚拟跟随" : "开启跟随";
        string destination = routes.Length == 0 ? "虚拟设备" : routes.Length == 1 ? routes[0].Name : $"{routes.Length} 个输出";
        var state = _mapper.Anchored ? "参照估算" : _mapper.Estimated ? "短时跟踪" : _script.IsSyncing ? "软启动中" : "跟随中";
        var waiting = Settings.Six ? "等待双肩和双髋" : SkeletonMode ? $"等待{Joints[Settings.Joint]}" :
            DuoMode ? "等待双人校准" : PairMode ? "等待两点稳定配对" : $"等待{Parts[Settings.Part]}";
        if (SkeletonMode)
        {
            _sensitivity.Text = !Settings.AutoScale ? "手动设定" :
                !_mapper.Ready ? "等待稳定定位" : $"基准 {_mapper.SkeletonPixels:F0} px";
        }
        if (DuoMode)
        {
            var fit = _mapper.Calibration;
            _calibration.Text = !_mapper.Visible ? "等待双人定位"
                : !fit.Calibrated ? "校准中，等待往返运动"
                : $"主方向 {fit.Direction} {Math.Round(fit.Degrees)%360:F0}°    半幅 {fit.HalfSpan:F0} px";
        }
        _status.Text = Armed ? (_mapper.Visible ? $"{destination} · {state}" : "目标暂时丢失，暂停输出")
            : blocked ?? (_mapper.Ready
                ? _mapper.StopReason == null ? $"{destination} · 就绪" : $"{destination} · 已停止，可重新开启"
                : (DuoMode || SkeletonMode) && _mapper.Visible && _mapper.StopReason != null
                    ? "已重新定位，跟随已停" : _mapper.StopReason ?? waiting);
        if (Settings.Six)
        {
            _meter.Text = !_mapper.Ready ? waiting : $"目标偏移    {FollowOptions.AxisNames.Count(Settings.Enabled)} 轴";
            foreach (var (key, row) in _channels)
                row.Value.Text = !Settings.Enabled(key) ? "关闭" : !_mapper.Ready ? "—"
                    : $"{_mapper.Offset(key):+0%;-0%;0%}";
            return;
        }
        _meter.Text = _mapper.Visible && (!(DuoMode || SkeletonMode) || _mapper.Ready)
            ? "目标偏移    " + string.Join("    ", new[] { Settings.Vertical ? $"L0  {_mapper.Offset0:+0%;-0%;0%}" : null,
                                          Settings.Horizontal ? $"L2  {_mapper.Offset2:+0%;-0%;0%}" : null }
                                 .Where(x => x != null)) : "—";
    }

    private void Toggle()
    {
        if (!_timer.IsEnabled) return;
        if (Armed)
        {
            Release("跟随已停止");
            Tick();
        }
        else Tick(true);
    }

    private void Restore()
    {
        _loading = true;
        _mode.SelectedValue = Settings.Mode;
        _part.SelectedValue = Settings.Part;
        _reference.SelectedValue = Settings.Reference;
        _joint.SelectedValue = Settings.Joint;
        _jointRef.SelectedValue = Settings.JointReference;
        _autoScale.IsChecked = Settings.AutoScale;
        _vertical.IsChecked = Settings.Vertical;
        _horizontal.IsChecked = Settings.Horizontal;
        _reverseY.IsChecked = Settings.ReverseY;
        _reverseX.IsChecked = Settings.ReverseX;
        for (int i = 0; i < FollowOptions.AxisNames.Length; i++)
        {
            var row = _channels[FollowOptions.AxisNames[i]];
            row.Active.IsChecked = (Settings.SixEnabled & (1 << i)) != 0;
            row.Reverse.IsChecked = (Settings.SixReverse & (1 << i)) != 0;
        }
        _multiplier.Value = Settings.StrokeMultiplier;
        RefreshMultiplier();
        _pixels.Value = Settings.Pixels;
        _loading = false;
        Changed();
    }

    private void Changed()
    {
        if (_loading || _multiplier == null || _pixels == null) return;
        Release();
        var oldMode = Settings.Mode;
        var oldBits = ModeBits;
        Settings.Mode = (string)_mode.SelectedValue ?? "body";
        Settings.Joint = (string)_joint.SelectedValue ?? "sk_pelvis";
        Settings.JointReference = (string)_jointRef.SelectedValue ?? "screen";
        Settings.AutoScale = _autoScale.IsChecked == true;
        int JointId(string name) => Joints.Keys.ToList().IndexOf(name)+1;
        _modeBits = Settings.Skeleton ? 64 | (JointId(Settings.TargetKey)<<8) | (JointId(Settings.AnchorKey)<<12)
            : Settings.Duo ? 32 : Settings.Pair ? 16 : 0;
        _picks.Visibility = Settings.Mode == "body" ? Visibility.Visible : Visibility.Collapsed;
        _autoRow.Visibility = SkeletonMode ? Visibility.Visible : Visibility.Collapsed;
        _jointPicks.Visibility = SkeletonMode && !Settings.Six ? Visibility.Visible : Visibility.Collapsed;
        _basicAxes.Visibility = Settings.Six ? Visibility.Collapsed : Visibility.Visible;
        _sixAxes.Visibility = Settings.Six ? Visibility.Visible : Visibility.Collapsed;
        _autoScale.Content = Settings.Six ? "按人物大小调节 L0 / L2" : "按人物大小自动调节";
        _pairHelp.Visibility = PairMode || DuoMode || SkeletonMode ? Visibility.Visible : Visibility.Collapsed;
        _calibrationLine.Visibility = DuoMode ? Visibility.Visible : Visibility.Collapsed;
        ((FrameworkElement)_pixels.Parent).Visibility = DuoMode || (SkeletonMode && Settings.AutoScale)
            ? Visibility.Collapsed : Visibility.Visible;
        _sensitivity.Text = "";
        _calibration.Text = "等待双人定位";
        _pairHelp.Text = Settings.Six
            ? "保持双肩和双髋入镜。上下、左右跟随橙点，前后和转角为估算值。开启时以当前姿势为零点。"
            : SkeletonMode
            ? Settings.JointReference == "screen"
                ? "橙点随目标移动。半身画面可选双肩或手腕，镜头移动时可选身体参照。"
                : "橙点相对蓝点的位移驱动设备。两点一起平移时，轴值保持不变。"
            : DuoMode
            ? "橙色 A 与蓝色 B 的骨盆相对运动用于自动校准。主方向控制 L0，垂直于主方向的分量控制 L2。"
            : Settings.Mode == "distance"
            ? "橙点为嘴部，蓝点为可见区域中心。两点靠近时 L0 增大。"
            : "以蓝点为参照，橙点相对上移控制 L0，相对右移控制 L2。";
        _vertical.Content = DuoMode ? "主向 L0" : Settings.Mode == "distance" ? "间距 L0" : "上下 L0";
        _horizontal.Content = DuoMode ? "侧向 L2" : "左右 L2";
        if (oldMode != Settings.Mode || oldBits != ModeBits)
        {
            Interlocked.Exchange(ref _pending, null);
            ModeChanged?.Invoke();
        }
        Settings.Part = (string)_part.SelectedValue ?? "pelvis";
        Settings.Reference = (string)_reference.SelectedValue ?? "screen";
        Settings.Vertical = _vertical.IsChecked == true;
        Settings.Horizontal = _horizontal.IsChecked == true;
        Settings.ReverseY = _reverseY.IsChecked == true;
        Settings.ReverseX = _reverseX.IsChecked == true;
        Settings.SixEnabled = Settings.SixReverse = 0;
        for (int i = 0; i < FollowOptions.AxisNames.Length; i++)
        {
            var row = _channels[FollowOptions.AxisNames[i]];
            row.Reverse.IsEnabled = row.Active.IsChecked == true;
            if (row.Active.IsChecked == true) Settings.SixEnabled |= 1 << i;
            if (row.Reverse.IsChecked == true) Settings.SixReverse |= 1 << i;
            row.Value.Text = row.Active.IsChecked == true ? "—" : "关闭";
        }
        _meter.Text = "";
        Settings.Pixels = (int)_pixels.Value;
        _pixelsLabel.Text = $"基准位移  {Settings.Pixels} px";
        _reverseY.IsEnabled = Settings.Vertical;
        _reverseX.IsEnabled = Settings.Horizontal;
        _button.IsEnabled = false;
    }

    private static TextBlock Text(string text, double size = 13) => new()
    {
        Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private void RefreshMultiplier()
    {
        _multiplierLabel.Text = $"{Settings.StrokeMultiplier:F2}x";
        foreach (Button button in _presets.Children)
        {
            if (Math.Abs((double)button.Tag - Settings.StrokeMultiplier) < .025)
            {
                button.Background = new SolidColorBrush(Color.FromArgb(0x2E, 255, 179, 0));
                button.BorderBrush = _multiplierLabel.Foreground;
                button.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                button.ClearValue(Control.BackgroundProperty);
                button.ClearValue(Control.BorderBrushProperty);
                button.ClearValue(Control.FontWeightProperty);
            }
        }
    }

    private UIElement MultiplierControl()
    {
        var control = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
        _multiplierLabel = Text("", 12);
        _multiplierLabel.FontWeight = FontWeights.SemiBold;
        _multiplierLabel.Foreground = new SolidColorBrush(Color.FromRgb(255, 179, 0));
        DockPanel.SetDock(_multiplierLabel, Dock.Right);
        header.Children.Add(_multiplierLabel);
        header.Children.Add(Text("行程扩大倍率", 12));
        control.Children.Add(header);
        _presets = new UniformGrid { Columns = 6, Margin = new Thickness(0, 0, 0, 3) };
        foreach (double gain in new[] { 1.0, 1.25, 1.5, 2.0, 2.5, 3.0 })
        {
            var button = new Button
            {
                Tag = gain, Content = $"{gain:0.0#}x", FontSize = 11, Height = 23, Padding = new Thickness(0),
                Margin = new Thickness(1.5, 0, 1.5, 0), ToolTip = $"将所有已勾选轴的行程调至 {gain:0.0#} 倍"
            };
            button.SetResourceReference(FrameworkElement.StyleProperty, "MaterialDesignOutlinedButton");
            button.Click += (_, _) => _multiplier.Value = gain;
            _presets.Children.Add(button);
        }
        control.Children.Add(_presets);
        _multiplier = new Slider
        {
            Minimum = FollowOptions.MinMultiplier, Maximum = FollowOptions.MaxMultiplier,
            TickFrequency = FollowOptions.MultiplierStep, SmallChange = FollowOptions.MultiplierStep,
            LargeChange = .25, IsSnapToTickEnabled = true, Value = 1,
            ToolTip = "0.5x 至 3.0x，可在跟随时调节。1.0x 时移动一个基准距离对应半个行程，达到轴端后不再增加。"
        };
        // A live gain change must not release the output or reset the tracked pose.
        _multiplier.ValueChanged += (_, _) =>
        {
            if (_loading) return;
            Settings.StrokeMultiplier = _multiplier.Value;
            RefreshMultiplier();
        };
        control.Children.Add(_multiplier);
        return control;
    }

    public UIElement CreateView()
    {
        var root = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };
        var header = new DockPanel();
        _meter = Text("");
        DockPanel.SetDock(_meter, Dock.Right);
        header.Children.Add(_meter);
        var title = Text("设备跟随", 14);
        title.FontWeight = FontWeights.SemiBold;
        header.Children.Add(title);
        root.Children.Add(header);
        root.Children.Add(_options = new StackPanel());
        var modeRow = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        modeRow.Children.Add(Text("模式  "));
        _mode = new ComboBox { ItemsSource = Modes, DisplayMemberPath = "Value", SelectedValuePath = "Key", FontSize = 13 };
        _mode.SelectionChanged += (_, _) => Changed();
        modeRow.Children.Add(_mode);
        _options.Children.Add(modeRow);
        _pairHelp = Text("", 12);
        _pairHelp.TextWrapping = TextWrapping.Wrap;
        _pairHelp.Margin = new Thickness(0, 5, 0, 5);
        _options.Children.Add(_pairHelp);
        var picks = _picks = new UniformGrid { Columns = 2, Margin = new Thickness(0, 3, 0, 3) };
        ComboBox Picker(Panel parent, string label, Dictionary<string, string> items)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 8, 0) };
            row.Children.Add(Text(label + "  "));
            var box = new ComboBox { ItemsSource = items, SelectedValuePath = "Key", DisplayMemberPath = "Value",
                                     FontSize = 13, MaxDropDownHeight = 325 };
            box.SelectionChanged += (_, _) => Changed();
            row.Children.Add(box);
            parent.Children.Add(row);
            return box;
        }
        _part = Picker(picks, "目标", Parts);
        _reference = Picker(picks, "参照", References);
        _part.ToolTip = "预览中的橙色点为跟随目标。双侧都有轮廓时取两侧中心的中点。";
        _reference.ToolTip = "选择身体参照点后，跟随目标相对该点的位移，可减小镜头平移的影响。";
        _options.Children.Add(picks);
        _jointPicks = new UniformGrid { Columns = 2, Margin = picks.Margin };
        _joint = Picker(_jointPicks, "目标", Joints);
        _jointRef = Picker(_jointPicks, "参照", JointReferences);
        _options.Children.Add(_jointPicks);
        var axes = _basicAxes = new UniformGrid { Columns = 4 };
        CheckBox Box(string text, Panel parent = null)
        {
            var box = new CheckBox { Content = text, FontSize = 13, Height = 27 };
            box.Click += (_, _) => Changed();
            (parent ?? axes).Children.Add(box);
            return box;
        }
        _vertical = Box("上下 L0");
        _reverseY = Box("反向");
        _horizontal = Box("左右 L2");
        _reverseX = Box("反向");
        _options.Children.Add(axes);
        _sixAxes = new UniformGrid { Columns = 2 };
        void Channel(string key, string label, string hint)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 8, 0), ToolTip = hint };
            var active = Box($"{key} {label}", row);
            active.Width = 89;
            var reverse = Box("反向", row);
            reverse.Width = 62;
            var value = Text("—", 12);
            value.TextAlignment = TextAlignment.Right;
            row.Children.Add(value);
            _channels.Add(key, (active, reverse, value));
            _sixAxes.Children.Add(row);
        }
        Channel("L0", "上下", "双髋中点向上移动时增大");
        Channel("R0", "扭转", "根据双髋在三维空间中的朝向估算转身角度");
        Channel("L1", "前后", "根据身体在画面中的大小估算靠近和远离，镜头变焦也会影响结果");
        Channel("R1", "翻滚", "根据双髋的高低差估算左右倾斜");
        Channel("L2", "左右", "双髋中点向右移动时增大");
        Channel("R2", "俯仰", "根据肩部相对双髋的前后倾斜估算，弯腰也会影响结果");
        _options.Children.Add(_sixAxes);
        Slider Adjust(TextBlock label, int min, int max, int step, string hint)
        {
            var line = new DockPanel { Height = 28, ToolTip = hint };
            label.Width = 130;
            line.Children.Add(label);
            var slider = new Slider { Minimum = min, Maximum = max, TickFrequency = step,
                IsSnapToTickEnabled = true, SmallChange = step, LargeChange = step, VerticalAlignment = VerticalAlignment.Center };
            slider.ValueChanged += (_, _) => Changed();
            line.Children.Add(slider);
            _options.Children.Add(line);
            return slider;
        }
        _autoRow = new DockPanel { Height = 28, ToolTip = "以人物在画面中的大小设定基准位移，关闭可手动调整。" };
        _autoScale = new CheckBox { Content = "按人物大小自动调节", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        _autoScale.Click += (_, _) => Changed();
        _autoRow.Children.Add(_autoScale);
        _sensitivity = Text("", 12);
        _sensitivity.HorizontalAlignment = HorizontalAlignment.Right;
        _autoRow.Children.Add(_sensitivity);
        _options.Children.Add(_autoRow);
        _pixels = Adjust(_pixelsLabel = Text(""), 30, 300, 10, "在 1.0x 时移动半个行程所需的像素距离。数值越小，跟随越灵敏。");
        _calibrationLine = new DockPanel { Margin = new Thickness(0, 2, 0, 3) };
        var recalibrate = new Button { Content = "重新校准", FontSize = 12, Height = 27,
            Padding = new Thickness(9, 0, 9, 0), ToolTip = "清空方向与幅度历史，重新测量两人的相对运动。" };
        DockPanel.SetDock(recalibrate, Dock.Right);
        recalibrate.Click += (_, _) =>
        {
            if (Armed) return;
            Release();
            Interlocked.Exchange(ref _pending, null);
            _calibration.Text = "等待双人定位";
            _button.IsEnabled = false;
        };
        _calibrationLine.Children.Add(recalibrate);
        _calibrationLine.Children.Add(_calibration = Text("", 12));
        _calibration.ToolTip = "A 相对 B 的主轴正方向，以画面向右为 0°，顺时针增加。半幅是当前单侧基准位移。";
        _options.Children.Add(_calibrationLine);
        root.Children.Add(MultiplierControl());
        var actions = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
        _button = new Button { Height = 32, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(0, 0, 10, 0) };
        _button.Click += (_, _) => Toggle();
        actions.Children.Add(_button);
        _preview3D = new Button { Content = "3D 预览", Height = 32, Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 10, 0), ToolTip = "打开 3D 模拟器。未开启跟随时仅试演，开启后显示轴输出。不会自动连接或启动设备。" };
        _preview3D.Click += (_, _) => _container.Get<OsrSimulatorViewModel>().ShowScreenPreview();
        actions.Children.Add(_preview3D);
        _status = Text("", 12);
        _status.TextWrapping = TextWrapping.Wrap;
        actions.Children.Add(_status);
        root.Children.Add(actions);
        Restore();
        Stop();
        return root;
    }
}
