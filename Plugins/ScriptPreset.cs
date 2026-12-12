// ============================================================================
//  ScriptPreset —— MultiFunPlayer 插件：一键播放预设 funscript（多轴）
// ----------------------------------------------------------------------------
//  依赖：需要带「脚本覆盖内核」的 MultiFunPlayer（IScriptOverrideController）。
//        该内核让一组脚本拥有自己独立的时间轴，完全不动视频的位置、时长和已加载脚本，
//        所以 Script 面板里显示的一直是视频那一套，两张时间轴互不干扰。
//
//  功能：
//    * 把「一组 funscript 文件（可对应不同轴）」保存为一个命名预设
//    * 一键播放预设：设备改由预设脚本驱动，视频的脚本/时间轴完全不受影响
//    * 预设面板里有独立的波形时间轴和播放/暂停按钮
//    * 记住每个预设播放到哪里，下次（包括重启后）从上次的位置接着播
//    * 与视频互斥：播放预设时暂停视频；视频开始播放时自动停下预设
//
//  安装：把本文件放到 MultiFunPlayer.exe 同目录的 Plugins\ 下
//  配置：ScriptPreset.config.json，与本文件同目录（自动读写）。
//
//  快捷键动作名：
//        ScriptPreset::Preset::Play::ByName     参数：预设名
//        ScriptPreset::Preset::Play::ByIndex    参数：预设序号（从 0 开始）
//        ScriptPreset::Preset::Toggle::ByName   参数：预设名（正在播这个就停，否则播）
//        ScriptPreset::Stop
//        ScriptPreset::Save                     立即保存配置
// ============================================================================

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using MahApps.Metro.Controls;
using MaterialDesignThemes.Wpf;
using MultiFunPlayer.MediaSource.MediaResource;
using MultiFunPlayer.UI.Controls;
using MultiFunPlayer.UI.Controls.ViewModels;
using StyletIoC;

[DisplayName("脚本预设")]
[JsonObject(MemberSerialization = MemberSerialization.OptIn)]
public class ScriptPreset : PluginBase
{
    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>标签页排序：脚本预设排在最前（Ayva 随机排后面）。</summary>
    public override int Order => 0;

    /// <summary>工作线程的空转间隔。</summary>
    private const int MonitorIntervalMilliseconds = 50;

    private const int PauseAttempts = 3;

    /// <summary>距离脚本末尾小于这个秒数时，续播位置视为「已播完」并从 0 开始。</summary>
    private const double ResumeEndThreshold = 1.0;

    /// <summary>
    /// 本插件注册的全部动作名。
    /// MultiFunPlayer 的 PluginBase.InternalDispose 会在 foreach 遍历 _registeredActions 的同时
    /// 调 UnregisterAction 从同一个 list 里删元素，导致每次退出都抛 InvalidOperationException。
    /// 我们在 CancellationToken 的取消回调里先把它们注销掉（Cancel() 早于那一行执行），从而绕开这个 bug。
    /// </summary>
    private static readonly string[] ActionNames =
    [
        "ScriptPreset::Preset::Play::ByName",
        "ScriptPreset::Preset::Play::ByIndex",
        "ScriptPreset::Preset::Toggle::ByName",
        "ScriptPreset::Stop",
        "ScriptPreset::Save",
    ];

    #region 可持久化配置

    /// <summary>播放预设时是否暂停视频（与视频互斥）。</summary>
    [JsonProperty] public bool PausePlayerOnPlay { get; set; } = true;

    /// <summary>播放预设时自动切换到脚本的同名视频（同一文件夹内），暂停/停止时切回原来的视频。</summary>
    [JsonProperty] public bool AutoSwitchVideo { get; set; } = true;

    /// <summary>
    /// 预设时间偏移（秒）：正值＝动作整体延后，负值＝提前。
    /// 全局一份、所有预设通用（和视频脚本区那行的偏移一样，设一次到处生效）。
    /// </summary>
    [JsonProperty] public double PresetTimeOffset { get; set; } = 0;

    /// <summary>
    /// 是否自动修复「首次连接播放器拿不到视频路径」的问题。
    /// 这是 MultiFunPlayer 的 PotPlayer 媒体源 bug（向播放器要文件名时没有超时，读循环会卡死），
    /// 断开重连一次即可恢复，插件在检测到连接后迟迟拿不到路径时自动做这件事。
    /// </summary>
    [JsonProperty] public bool AutoReconnectPlayer { get; set; } = true;

    /// <summary>所有预设。</summary>
    [JsonProperty] public List<PresetDefinition> Presets { get; set; } = [];

    #endregion

    #region 注入

    /// <summary>宿主提供的脚本覆盖内核。属性必须是 NonPublic，宿主才会注入。</summary>
    [Inject] internal IScriptOverrideController OverrideController { get; set; }

    #endregion

    #region 运行时状态

    private readonly BlockingCollection<Action> _commands = new();
    private readonly ObservableCollection<string> _presetNames = [];

    private PluginViewBase _view;
    private StackPanel _presetListPanel;
    private TextBlock _statusText;
    private TextBlock _hintText;

    /// <summary>当前行显示并操作的预设。在展开列表里选中后自动折叠；正在播放的预设也会同步到这里。</summary>
    private volatile PresetDefinition _selectedPreset;

    /// <summary>预设选择列表（Popup）。展开时只浮在界面上，面板本身始终只占一行。</summary>
    private Popup _presetListPopup;

    // 预设自己的传输区
    private KeyframesHeatmap _transportTimeline;
    private TextBlock _transportTimeText;
    private TextBox _presetFileBox;
    private NumericUpDown _presetOffsetBox;
    private PresetDefinition _offsetPreset;
    private long _lastTransportUpdateTicks;
    private double _timelineDuration;

    private volatile PresetDefinition _activePreset;
    private volatile int _activePresetIndex = -1;
    private double _displayPosition;

    // 视频侧状态（只用来决定停止预设后要不要恢复视频播放）
    private bool _savedIsPlaying;
    private bool _pausedPlayer;

    // 自己暂停/恢复播放器会造成状态变化通知，这段时间内忽略，避免误判成"用户开始播放视频"
    private const int PlayerChangeSuppressMilliseconds = 2500;
    private long _suppressPlayerStartTicks;

    // 跟随同名视频：记住"切换前正在播的视频"和"我们切过去的视频"，用于暂停/停止时切回
    private string _switchedFromMediaPath;
    private string _switchedToMediaPath;
    private bool _overrideWasPaused;
    private bool _lastPlayerPlaying;

    // 用户自己换过视频：这个预设会话里不再接管视频（否则会和用户来回抢，两个视频一直闪）
    private bool _mediaTakenOverByUser;

    // 预设开始前视频是不是暂停状态：切过去的视频会自动开始播，
    // 停止预设（含切回原视频）后要按这个状态恢复，否则"我明明暂停了"的视频会自己播起来
    private bool _playerWasPausedBeforePreset;

    private static readonly string[] VideoExtensions =
        [".mp4", ".mkv", ".wmv", ".avi", ".mov", ".webm", ".m4v", ".ts", ".m2ts", ".mpg", ".mpeg", ".flv"];

    private volatile bool _settingsDirty;
    private long _lastSaveTicks;
    private long _hintHideTicks;
    private string _lastPresetFolder;

    // 媒体源连接跟踪（用于自动修复首次连接拿不到路径的问题）
    private string _trackedSourceName;
    private long _trackedSourceConnectedTicks;
    private bool _trackedSourceReconnected;
    private long _lastConnectionCheckTicks;

    #endregion

    #region 生命周期

    protected override void OnInitialize()
    {
        Presets ??= [];

        RegisterAction<string>("ScriptPreset::Preset::Play::ByName",
            s => s.WithLabel("预设").WithItemsSource(_presetNames),
            name => Enqueue(() => PlayByName(name)));

        RegisterAction<int>("ScriptPreset::Preset::Play::ByIndex",
            s => s.WithLabel("序号").AsNumericUpDown(minimum: 0),
            index => Enqueue(() => PlayByIndex(index)));

        RegisterAction<string>("ScriptPreset::Preset::Toggle::ByName",
            s => s.WithLabel("预设").WithItemsSource(_presetNames),
            name => Enqueue(() => ToggleByName(name)));

        RegisterAction("ScriptPreset::Stop", () => Enqueue(() => StopCore(true)));
        RegisterAction("ScriptPreset::Save", SaveSettingsNow);

        // 见 ActionNames 的注释：这里是绕开宿主退出崩溃的关键
        CancellationToken.Register(UnregisterAllActions);

        StartThread(Worker);

        RefreshUi();

        if (OverrideController == null)
        {
            Log.Error("未注入 IScriptOverrideController —— 这个 MultiFunPlayer 版本没有脚本覆盖内核");
            SetHint("⚠ 当前 MultiFunPlayer 没有「脚本覆盖内核」，预设无法播放。请使用带该内核的版本。");
        }
        else
        {
            Log.Info("ScriptPreset 已加载");
        }
    }

    protected override void OnDispose()
    {
        try
        {
            if (_activePreset != null)
                StopCore(true);
        }
        catch (Exception e)
        {
            Log.Warn(e, "ScriptPreset 退出还原失败");
        }

        UnregisterAllActions();

        try { _commands.CompleteAdding(); } catch { }
    }

    /// <summary>把自己注册的动作全部注销。可重复调用。</summary>
    private void UnregisterAllActions()
    {
        foreach (var name in ActionNames)
        {
            try
            {
                UnregisterAction(name);
            }
            catch (Exception e)
            {
                Log.Trace(e, "注销动作失败 [{0}]", name);
            }
        }
    }

    public override UIElement CreateView() => BuildView();

    public override void HandleSettings(JObject settings, SettingsAction action)
    {
        base.HandleSettings(settings, action);

        // 配置文件在 OnInitialize 之后才加载，所以载入完必须刷新一次界面
        if (action == SettingsAction.Loading)
        {
            foreach (var preset in Presets ?? [])
                preset.Entries ??= [];

            RefreshUi();
        }
    }

    #endregion

    #region 与视频播放器的互斥

    // 预设和视频各自有独立的时间轴，两者互斥：
    //   * 播放预设时 → 暂停视频（见 PlayCore）
    //   * 视频开始播放时 → 停下预设，设备交还给视频脚本（这里）

    protected override void HandleMessage(MediaPlayingChangedMessage message)
    {
        // 播放器状态变化的真正通知（各媒体源在轮询到状态变化时发的就是这条）。
        // 注意：MediaPlayPauseMessage 是"请求播放/暂停"，不是通知 —— 之前只监听它，
        // 所以用户在 PotPlayer 里切视频自动播放时，预设根本收不到消息、不会停。
        if (!message.IsPlaying)
            return;

        // 正在跟随同名视频时，视频在播正是预期（预设就该跟着它走），不能因此停掉预设
        if (IsFollowingVideo)
        {
            Log.Debug("正在跟随同名视频，忽略这次播放状态变化");
            return;
        }

        if (Environment.TickCount64 < Interlocked.Read(ref _suppressPlayerStartTicks))
        {
            Log.Debug("忽略这次播放状态变化（{0} 毫秒内视作本插件自己暂停/恢复造成的）", PlayerChangeSuppressMilliseconds);
            return;
        }

        HandlePlayerStarted();
    }

    protected override void HandleMessage(MediaPathChangedMessage message)
    {
        // 跟随同名视频期间，若视频被换成了别的文件（不是我们切的那个），说明用户自己换片了。
        // 这时必须**停止接管视频**：否则下一拍又会把视频切回预设的同名视频，
        // 用户那边再切回来……两个视频就会来回抢。
        if (_switchedToMediaPath == null)
            return;

        // 注意：PotPlayer 的轮询偶尔会返回带乱码尾巴的同一个路径，必须按"同一个视频"放过
        if (IsSameVideoPath(message.Path, _switchedToMediaPath))
            return;

        Log.Info("用户换成了其它视频（{0}），预设不再接管视频，并停止预设", message.Path);
        _mediaTakenOverByUser = true;
        ForgetSwitchedMedia();
        SetHint("检测到你自己换了视频，预设已停止（不会再和你的视频抢）");
        Enqueue(() => StopCore(false, restoreMedia: false));
    }

    protected override void HandleMessage(MediaPlayPauseMessage message)
    {
        // 应用内按播放键时只会发这条（面板/快捷键），也当作"视频开始播放"
        if (message.ShouldBePlaying)
            HandlePlayerStarted();
    }

    /// <summary>视频开始播放 → 停下预设，把设备交还给视频脚本（预设进度会记住）。</summary>
    private void HandlePlayerStarted()
    {
        if (_activePreset == null)
            return;

        Log.Info("检测到视频开始播放，停下预设（预设进度已记住）");
        Enqueue(() =>
        {
            // 排队期间可能已经被别处停了
            if (_activePreset == null)
                return;

            _pausedPlayer = false;
            _savedIsPlaying = true;

            // 用户自己开始播视频：以他的视频为准，不要再切回我们记着的那个
            ForgetSwitchedMedia();
            StopCore(false, restoreMedia: false);
        });
    }

    #endregion

    #region 后台工作线程

    private void Worker(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_commands.TryTake(out var command, MonitorIntervalMilliseconds, token))
                    {
                        command();
                    }
                    else
                    {
                        MonitorPreset();
                        TrackMediaSourceConnection();
                        TrackPresetPauseState();
                        FlushSettingsIfDirty();
                        HideExpiredHint();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception e)
                {
                    Log.Error(e, "ScriptPreset 执行出错");
                    SetHint($"出错：{e.Message}");
                }
            }
        }
        catch (Exception e)
        {
            Log.Error(e, "ScriptPreset 工作线程退出");
        }
    }

    private void Enqueue(Action action)
    {
        try
        {
            if (!_commands.IsAddingCompleted)
                _commands.Add(action);
        }
        catch (Exception e)
        {
            Log.Warn(e, "ScriptPreset 命令入队失败");
        }
    }

    /// <summary>从内核读取预设时间轴进度、记录续播位置、处理循环/播完。</summary>
    private void MonitorPreset()
    {
        var preset = _activePreset;
        var controller = OverrideController;
        if (preset == null || controller == null)
            return;

        // 跟随同名视频时，预设进度完全由视频进度驱动（和视频脚本区一样"脚本按媒体进度对齐"），
        // 这样两边的时间永远对得上，也不会被预设自己的续播位置/循环影响。
        if (IsFollowingVideo && FollowVideoProgress(controller, preset))
            return;

        var offset = PresetTimeOffset;
        var scriptPosition = controller.OverridePosition;      // 底层脚本位置
        var position = scriptPosition + offset;                // 用户看到的位置（不含偏移）
        var duration = controller.OverrideDuration;

        _displayPosition = position;
        _timelineDuration = duration;

        // 记录续播位置（节流保存由 FlushSettingsIfDirty 负责）
        preset.ResumePosition = position;
        MarkSettingsDirty();

        UpdateTransportPosition();

        if (duration <= 0 || scriptPosition < duration - 0.001)
            return;

        if (preset.Loop)
        {
            Log.Debug("预设「{0}」循环回到开头", preset.Name);
            controller.SeekOverride(-offset);
            _displayPosition = 0;
        }
        else
        {
            Log.Info("预设「{0}」播放结束，自动停止", preset.Name);
            preset.ResumePosition = 0;
            StopCore(true);
        }
    }

    /// <summary>
    /// 跟踪媒体源连接。若连接后迟迟拿不到视频路径，说明踩到了宿主的「首次连接读循环卡死」bug，
    /// 自动断开重连一次即可恢复（这也是手动断开重连能修好的原因）。
    /// </summary>
    private void TrackMediaSourceConnection()
    {
        var now = Stopwatch.GetTimestamp();
        if (now - _lastConnectionCheckTicks < Stopwatch.Frequency / 2)
            return;

        _lastConnectionCheckTicks = now;

        var name = FindConnectedMediaSource();
        if (name == null)
        {
            _trackedSourceName = null;
            _trackedSourceConnectedTicks = 0;
            _trackedSourceReconnected = false;
            return;
        }

        if (name != _trackedSourceName)
        {
            _trackedSourceName = name;
            _trackedSourceConnectedTicks = now + (long)(Stopwatch.Frequency * 3);
            _trackedSourceReconnected = false;
            return;
        }

        if (_trackedSourceReconnected || _trackedSourceConnectedTicks == 0 || now < _trackedSourceConnectedTicks)
            return;

        _trackedSourceReconnected = true;

        if (!AutoReconnectPlayer || _activePreset != null)
            return;

        if (ReadProp<MediaResourceInfo>("Media::Resource") != null)
            return;

        Log.Info("「{0}」已连接 3 秒但还没拿到视频路径，自动重连一次（宿主首次连接会卡住读循环）", name);
        ReconnectMediaSource(name);
    }

    private string FindConnectedMediaSource()
    {
        try
        {
            foreach (var propertyName in AvailableProperties)
            {
                if (!propertyName.EndsWith("::Connection::Status", StringComparison.Ordinal))
                    continue;

                var sourceName = propertyName[..^"::Connection::Status".Length];

                // 输出目标统一使用 "{Name}/{InstanceIndex}"（如 Serial/0、UDP/0、虚拟设备/0），
                // 内置脚本播放列表为 Internal，它们都不是外部视频播放器媒体源，绝不能触发自动重连
                if (sourceName.Contains('/') || string.Equals(sourceName, "Internal", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    if (ReadProperty<ConnectionStatus>(propertyName) == ConnectionStatus.Connected)
                        return sourceName;
                }
                catch (Exception e)
                {
                    Log.Trace(e, "读取媒体源状态失败 [{0}]", propertyName);
                }
            }
        }
        catch (Exception e)
        {
            Log.Trace(e, "枚举可用属性失败");
        }

        return null;
    }

    private void ReconnectMediaSource(string name)
    {
        try
        {
            InvokeAction($"{name}::Connection::Disconnect");
            WaitUntil(() => ReadProp<ConnectionStatus>($"{name}::Connection::Status") != ConnectionStatus.Connected, 3000);
            Thread.Sleep(200);

            InvokeAction($"{name}::Connection::Connect");

            SetHint($"已自动重连「{name}」以恢复脚本自动匹配", autoHideSeconds: 6);
            Log.Info("已自动重连「{0}」", name);
        }
        catch (Exception e)
        {
            Log.Warn(e, "自动重连「{0}」失败", name);
        }
        finally
        {
            _trackedSourceConnectedTicks = 0;
        }
    }

    #endregion

    #region 核心：播放 / 停止 / 暂停

    private void PlayByName(string name)
    {
        var index = FindPresetIndex(name);
        if (index < 0)
        {
            SetHint($"找不到预设「{name}」。");
            return;
        }

        PlayByIndex(index);
    }

    private void PlayByIndex(int index)
    {
        var presets = Presets;
        if (presets == null || index < 0 || index >= presets.Count)
        {
            SetHint($"预设序号 {index} 不存在。");
            return;
        }

        PlayCore(presets[index], index);
    }

    private void ToggleByName(string name)
    {
        var index = FindPresetIndex(name);
        if (index < 0)
        {
            SetHint($"找不到预设「{name}」。");
            return;
        }

        if (_activePreset != null && _activePresetIndex == index)
            StopCore(true);
        else
            PlayCore(Presets[index], index);
    }

    private void PlayCore(PresetDefinition preset, int index)
    {
        if (preset == null)
            return;

        _selectedPreset = preset;   // 快捷键触发时也让这一行切到该预设

        var controller = OverrideController;
        if (controller == null)
        {
            SetHint("⚠ 当前 MultiFunPlayer 没有「脚本覆盖内核」，无法播放预设。");
            return;
        }

        // 切换预设时先停下上一个（视频不切回：新预设马上会切到它自己的同名视频）
        if (_activePreset != null)
            StopCore(true, restoreMedia: false);

        // ---- 1) 等播放器状态稳定后读取，用于停止预设时决定要不要恢复视频播放 ----
        Thread.Sleep(250);
        _savedIsPlaying = ReadProp<bool>("Media::PlayPause");
        _pausedPlayer = false;

        // ---- 2) 与视频互斥 / 跟随同名视频 ----
        // 先试切换同名视频：切到了就让视频播着、预设跟着它的进度走（与视频脚本区同一套思路：
        // 脚本按媒体进度对齐），所以这时**不**去暂停播放器；没切到才按老规矩暂停视频。
        _mediaTakenOverByUser = false;   // 新的一次播放，重新允许接管视频
        _playerWasPausedBeforePreset = !_savedIsPlaying;   // 记住用户离开时的暂停状态，停止预设后还原
        var switchedVideo = SwitchToPresetVideo(preset);
        if (switchedVideo)
        {
            // 确保视频在播（SetFilename 打开后可能是暂停状态）
            PublishMessage(new MediaPlayPauseMessage(true));
            Interlocked.Exchange(ref _suppressPlayerStartTicks, Environment.TickCount64 + PlayerChangeSuppressMilliseconds);
            Log.Info("已切到同名视频并跟随其进度播放");
        }
        else if (PausePlayerOnPlay)
        {
            for (var attempt = 1; attempt <= PauseAttempts; attempt++)
            {
                PublishMessage(new MediaPlayPauseMessage(false));
                if (WaitUntil(() => !ReadProp<bool>("Media::PlayPause"), 800))
                    break;

                Log.Warn("第 {0}/{1} 次暂停播放器未生效", attempt, PauseAttempts);
            }

            _pausedPlayer = _savedIsPlaying;
            Log.Info("视频状态 [暂停前: {0}, 停止时会恢复播放: {1}]", _savedIsPlaying, _pausedPlayer);

            // 这次暂停是我们自己做的，接下来几秒内的播放状态变化要忽略
            Interlocked.Exchange(ref _suppressPlayerStartTicks, Environment.TickCount64 + PlayerChangeSuppressMilliseconds);
        }

        // ---- 3) 读取预设里的脚本文件 ----
        var scripts = new Dictionary<DeviceAxis, IScriptResource>();
        var missing = new List<string>();

        foreach (var entry in preset.Entries ?? [])
        {
            var axis = DeviceAxis.Parse(entry.Axis);
            if (axis == null)
            {
                missing.Add($"{entry.Axis}(未知轴)");
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.ScriptPath) || !File.Exists(entry.ScriptPath))
            {
                missing.Add($"{entry.Axis}(文件不存在)");
                continue;
            }

            var result = FunscriptReader.Default.FromPath(entry.ScriptPath);
            if (result?.IsSuccess != true)
            {
                missing.Add($"{entry.Axis}(读取失败)");
                continue;
            }

            if (result.IsMultiAxis)
            {
                foreach (var (multiAxis, resource) in result.Resources)
                    scripts[multiAxis] = resource;
            }
            else
            {
                scripts[axis] = result.Resource;
            }
        }

        if (scripts.Count == 0)
        {
            SetHint($"预设「{preset.Name}」里没有可用的脚本文件{(missing.Count > 0 ? $"：{string.Join("、", missing)}" : "")}");
            StopCore(true);
            return;
        }

        // ---- 4) 决定从哪开始：接着上次的位置播 ----
        var duration = 0d;
        foreach (var resource in scripts.Values)
            duration = Math.Max(duration, GetScriptDuration(resource));

        var startPosition = preset.ResumePosition;
        if (!double.IsFinite(startPosition) || startPosition < 0 || startPosition >= duration - ResumeEndThreshold)
            startPosition = 0;

        // ---- 5) 交给内核：独立时间轴接管，MediaPosition / 各轴脚本都不受影响 ----
        // 带上预设自己的时间偏移（脚本位置 = 预设位置 − 偏移）
        controller.StartOverride(scripts, startPosition - PresetTimeOffset);

        _activePreset = preset;
        _activePresetIndex = index;
        _displayPosition = startPosition;
        _timelineDuration = controller.OverrideDuration;

        // 播放预设时自动切到它的同名视频（同一文件夹内），暂停/停止时切回原视频
        SwitchToPresetVideo(preset);

        // 把预设脚本的关键帧交给波形时间轴（原生 KeyframesHeatmap，和脚本区长得一样）
        var keyframes = scripts
            .Where(pair => pair.Value?.Keyframes is { Count: > 1 })
            .ToDictionary(pair => pair.Key, pair => pair.Value.Keyframes);

        Execute.OnUIThread(() =>
        {
            if (_transportTimeline == null)
                return;

            _transportTimeline.Keyframes = keyframes;
            _transportTimeline.Duration = controller.OverrideDuration;
            _transportTimeline.Position = startPosition;
        });

        Log.Info("开始播放预设「{0}」[脚本数: {1}, 时长: {2:F2}s, 循环: {3}, 起点: {4:F2}s]",
            preset.Name, scripts.Count, controller.OverrideDuration, preset.Loop, startPosition);

        if (missing.Count > 0)
            SetHint($"已跳过：{string.Join("、", missing)}");

        RefreshUi();
        UpdateTransportPosition(force: true);
    }

    /// <param name="resumePlayer">是否按之前记录的状态恢复视频播放。</param>
    /// <param name="restoreMedia">是否把我们切过去的同名视频切回原来那个（用户自己换了视频时要传 false）。</param>
    private void StopCore(bool resumePlayer, bool restoreMedia = true)
    {
        // 先切回视频：即使预设已经停了（preset == null）也要处理，避免视频留在预设那边
        if (restoreMedia)
            RestorePreviousMedia();

        var preset = _activePreset;
        if (preset == null)
            return;

        var controller = OverrideController;

        // 记下这次播到哪，下次接着播（用用户看到的位置，不含偏移）
        if (controller is { IsOverrideActive: true })
            preset.ResumePosition = controller.OverridePosition + PresetTimeOffset;

        controller?.StopOverride();   // 设备立刻回到视频脚本（各轴脚本从未被改动过）

        _activePreset = null;
        _activePresetIndex = -1;

        // 恢复视频播放状态
        if (resumePlayer && _pausedPlayer)
        {
            PublishMessage(new MediaPlayPauseMessage(true));
            _pausedPlayer = false;

            // 这次恢复也是我们自己做的，别被当成"视频开始播放"再触发一次停止
            Interlocked.Exchange(ref _suppressPlayerStartTicks, Environment.TickCount64 + PlayerChangeSuppressMilliseconds);
        }

        _savedIsPlaying = false;

        Log.Info("已停止预设「{0}」[续播位置: {1:F2}s]", preset.Name, preset.ResumePosition);
        SaveSettingsNow();

        RefreshUi();
        UpdateTransportPosition(force: true);
    }

    #region 跟随同名视频

    // 播放哪个脚本就放哪个脚本的视频：
    //   * 预设开播 -> 在同名位置找视频（同一文件夹内，例如 a.funscript -> a.mp4）并切过去
    //   * 预设暂停 / 停止 -> 切回切换前正在播的那个视频
    // 切换用的是宿主给媒体源发的「换文件」指令（PotPlayer 用 SetFilename 真的会打开文件）。
    // 注意：我们自己切视频会造成一次"开始播放"通知，必须落在抑制窗口里，
    // 否则会被 HandleMessage(MediaPlayingChangedMessage) 当成用户主动播放而把预设停掉。

    private string GetCurrentMediaPath()
    {
        try
        {
            return ReadProp<MediaResourceInfo>("Media::Resource")?.Path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>清掉路径里的乱码与非法字符（PotPlayer 轮询偶尔会返回脏路径）。</summary>
    private static string CleanMediaPath(string path)
        => path == null ? null : new string(path.Where(c => !char.IsControl(c) && c != '\uFFFD' && !Path.GetInvalidPathChars().Contains(c)).ToArray()).Trim();

    /// <summary>
    /// 两个路径是否其实是同一个视频：整串相同，或只差一截很短的乱码尾巴。
    /// 用于识别"还是我们切过去的那个视频"，避免被脏路径骗着以为是用户换片了。
    /// </summary>
    private static bool IsSameVideoPath(string left, string right)
    {
        left = CleanMediaPath(left);
        right = CleanMediaPath(right);
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            return false;

        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
            return true;

        var shorter = left.Length <= right.Length ? left : right;
        var longer = left.Length <= right.Length ? right : left;
        return longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase) && longer.Length - shorter.Length <= 8;
    }

    /// <summary>在预设脚本所在文件夹里找同名视频（先按完全同名，再按"以脚本名开头"）。</summary>
    private static string FindMatchingVideo(PresetDefinition preset)
    {
        foreach (var entry in preset?.Entries ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.ScriptPath) || !File.Exists(entry.ScriptPath))
                continue;

            var folder = Path.GetDirectoryName(entry.ScriptPath);
            var name = Path.GetFileNameWithoutExtension(entry.ScriptPath);
            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(name) || !Directory.Exists(folder))
                continue;

            // 1) 与脚本完全同名，只换扩展名
            foreach (var extension in VideoExtensions)
            {
                var candidate = Path.Combine(folder, name + extension);
                if (File.Exists(candidate))
                    return candidate;
            }

            // 2) 同目录下以脚本名开头的视频（例如 a.funscript -> a (1080p).mp4）
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (!VideoExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    continue;
                if (Path.GetFileNameWithoutExtension(file).StartsWith(name, StringComparison.OrdinalIgnoreCase))
                    return file;
            }
        }

        return null;
    }

    /// <summary>
    /// 切到预设的同名视频；记住原来在播的视频，暂停/停止时切回。
    /// </summary>
    /// <returns>true 表示当前视频就是预设的同名视频（已切过去或本来就在放），预设应当跟随它的进度。</returns>
    private bool SwitchToPresetVideo(PresetDefinition preset)
    {
        if (!AutoSwitchVideo || preset == null || _switchedToMediaPath != null)
            return _switchedToMediaPath != null;

        if (_mediaTakenOverByUser)
        {
            Log.Debug("用户已自己选过视频，本次预设不再接管视频");
            return false;
        }

        var video = FindMatchingVideo(preset);
        if (video == null)
        {
            Log.Info("预设「{0}」没有找到同名视频，跳过自动切换", preset.Name);
            return false;
        }

        var current = GetCurrentMediaPath();
        if (IsSameVideoPath(current, video))
        {
            // 已经在放这个视频了：不用切换，但预设照样跟随它的进度，停止时也不切走
            _switchedToMediaPath = video;
            _switchedFromMediaPath = null;
            if (OverrideController != null)
                OverrideController.OverrideMediaPath = video;

            Log.Info("预设「{0}」当前视频已是同名视频，直接跟随其进度", preset.Name);
            return true;
        }

        _switchedFromMediaPath = current;
        _switchedToMediaPath = video;

        // 告诉宿主"这次换视频是预设做的"：该视频的脚本不加载进视频脚本区（用户自己开的不受影响）
        if (OverrideController != null)
            OverrideController.OverrideMediaPath = video;

        Interlocked.Exchange(ref _suppressPlayerStartTicks, Environment.TickCount64 + PlayerChangeSuppressMilliseconds);
        PublishMessage(new MediaChangePathMessage(video));
        Log.Info("预设「{0}」已切换到同名视频：{1}", preset.Name, video);
        SetHint($"已切换到同名视频：{Path.GetFileName(video)}");
        return true;
    }

    /// <summary>正在跟随同名视频（预设进度由视频进度驱动）。</summary>
    private bool IsFollowingVideo => _switchedToMediaPath != null;

    /// <summary>
    /// 让预设跟着视频走：位置按视频进度对齐（偏差超过 0.1 秒才纠正，避免抖动），
    /// 播放/暂停也跟着视频。返回 true 表示这一拍已经处理完，不需要再走预设自己的推进逻辑。
    /// </summary>
    private bool FollowVideoProgress(IScriptOverrideController controller, PresetDefinition preset)
    {
        var playerPlaying = ReadProp<bool>("Media::PlayPause");
        var videoPosition = ReadProp<double>("Media::Position");
        if (!double.IsFinite(videoPosition))
            return false;

        if (playerPlaying)
        {
            var target = videoPosition - PresetTimeOffset;
            if (Math.Abs(controller.OverridePosition - target) > 0.1)
            {
                Log.Debug("跟随视频进度：脚本位置 {0:F2}s -> {1:F2}s", controller.OverridePosition, target);
                controller.SeekOverride(target);
            }
        }

        _displayPosition = videoPosition;
        _timelineDuration = controller.OverrideDuration;
        preset.ResumePosition = videoPosition;
        MarkSettingsDirty();
        UpdateTransportPosition();
        return true;
    }

    /// <summary>
    /// 切回预设开始前正在播的视频。原来没有在播的视频时，把预设切过去的那个视频<b>暂停</b>掉
    /// —— 否则停止/暂停预设后视频还自己放着，看起来就是"预设停了视频不停"。
    /// 另外：切视频（含切回）会让 PotPlayer 自动开始播放，所以预设开始前视频是暂停的话，
    /// 这里要再按一次暂停，把状态还原成用户离开时的样子。
    /// </summary>
    private void RestorePreviousMedia()
    {
        if (_switchedToMediaPath == null)
            return;

        var previous = _switchedFromMediaPath;
        var switchedTo = _switchedToMediaPath;
        var restorePaused = _playerWasPausedBeforePreset;
        _switchedToMediaPath = null;
        _switchedFromMediaPath = null;
        _playerWasPausedBeforePreset = false;

        if (OverrideController != null)
            OverrideController.OverrideMediaPath = null;

        if (string.IsNullOrWhiteSpace(previous) || !File.Exists(previous))
        {
            if (!string.IsNullOrEmpty(switchedTo))
                PausePlayerWithRetries("预设停止，暂停预设切过去的视频");
            else
                Log.Info("预设结束：没有可切回的视频（原来是未播放状态）");

            return;
        }

        Interlocked.Exchange(ref _suppressPlayerStartTicks, Environment.TickCount64 + PlayerChangeSuppressMilliseconds);
        PublishMessage(new MediaChangePathMessage(previous));
        Log.Info("预设结束：已切回原视频 {0}", previous);
        SetHint($"已切回原视频：{Path.GetFileName(previous)}");

        // 切视频会让播放器自动开始播：预设开始前是暂停的，就还给用户一个暂停状态
        if (restorePaused)
            PausePlayerWithRetries("预设开始前视频是暂停的，切回后恢复暂停");
    }

    /// <summary>
    /// 让播放器保持暂停。
    /// 注意时序：切视频时 PotPlayer 是**文件加载完成后**才开始播放的（实测比切换指令晚约 1 秒），
    /// 所以只按一次暂停会被它随后开始的播放顶掉 —— 必须在一小段时间内反复确认。
    /// </summary>
    private void PausePlayerWithRetries(string reason, int holdMilliseconds = 2500)
    {
        var deadline = Environment.TickCount64 + holdMilliseconds;
        var paused = false;

        while (true)
        {
            Interlocked.Exchange(ref _suppressPlayerStartTicks, Environment.TickCount64 + PlayerChangeSuppressMilliseconds);
            PublishMessage(new MediaPlayPauseMessage(false));

            // 等它变成"未播放"（最多 800ms），再看离截止时间还有多久
            WaitUntil(() => !ReadProp<bool>("Media::PlayPause"), 800);
            paused = !ReadProp<bool>("Media::PlayPause");

            if (Environment.TickCount64 >= deadline)
                break;

            Thread.Sleep(250);
        }

        if (paused)
            Log.Info("已恢复暂停播放器（{0}）", reason);
        else
            Log.Warn("恢复暂停播放器未生效（{0}）", reason);
    }

    /// <summary>用户自己换了视频：忘掉我们的切换记录，别再去动他的视频。</summary>
    private void ForgetSwitchedMedia()
    {
        _switchedToMediaPath = null;
        _switchedFromMediaPath = null;

        if (OverrideController != null)
            OverrideController.OverrideMediaPath = null;
    }

    /// <summary>
    /// 预设与视频的播放/暂停双向同步：不管哪一边被暂停或继续，另一边都跟过去，
    /// 并刷新预设区界面（视频那边暂停时，预设区的暂停图标/文字也要跟着显示为已暂停）。
    /// </summary>
    private void TrackPresetPauseState()
    {
        var controller = OverrideController;
        var playerPlaying = ReadProp<bool>("Media::PlayPause");
        var presetPaused = controller?.IsOverridePaused ?? false;
        var active = _activePreset != null;
        var pauseChanged = presetPaused != _overrideWasPaused;
        var playerChanged = playerPlaying != _lastPlayerPlaying;
        var refreshUi = false;

        if (active && pauseChanged && !_mediaTakenOverByUser)
        {
            // 预设这边刚被改（例如在预设区按了暂停）→ 同步给播放器
            Log.Info("预设{0}，同步到播放器", presetPaused ? "已暂停" : "已继续");
            Interlocked.Exchange(ref _suppressPlayerStartTicks, Environment.TickCount64 + PlayerChangeSuppressMilliseconds);
            PublishMessage(new MediaPlayPauseMessage(!presetPaused));
            refreshUi = true;
        }
        else if (active && playerChanged && controller is { IsOverrideActive: true })
        {
            // 播放器这边刚被改 → 同步给预设（预设区 UI 也要跟着变，不能只暂停了脚本却还显示"正在播放"）
            Log.Info("播放器{0}，同步到预设", playerPlaying ? "已开始播放" : "已暂停");
            controller.SetOverridePaused(!playerPlaying);
            refreshUi = true;
        }

        // 记下同步后的实际状态，避免下一拍把自己的动作又当成"对方刚变化"而回弹一次
        _overrideWasPaused = controller?.IsOverridePaused ?? false;
        _lastPlayerPlaying = playerPlaying;

        if (refreshUi)
            RefreshUi();

        // 注意：暂停 / 继续这里**不要**去切换视频。
        // 切视频（含切回）会让 PotPlayer 自动开始播放，用户"先在视频区暂停、再停预设"时
        // 就会看到视频自己播起来。视频的切换只在开始播放预设、以及停止预设时做。
    }

    #endregion

    /// <summary>把预设时间轴跳到指定位置。</summary>
    private void SeekPresetTo(double position)
    {
        var controller = OverrideController;
        if (_activePreset == null || controller == null)
            return;

        controller.SeekOverride(position - PresetTimeOffset);
        _displayPosition = position;

        // 跟随模式下拖预设时间轴，必须同时把视频拖到同一位置 ——
        // 否则下一拍"跟随视频进度"又会把脚本位置拽回视频那边，表现就是"拖不动"。
        if (IsFollowingVideo)
        {
            Interlocked.Exchange(ref _suppressPlayerStartTicks, Environment.TickCount64 + PlayerChangeSuppressMilliseconds);
            PublishMessage(new MediaSeekMessage(TimeSpan.FromSeconds(Math.Max(0, position))));
            Log.Info("预设时间轴跳到 {0:F2}s，同时把视频拖到同一位置", position);
        }
        UpdateTransportPosition(force: true);
    }

    #endregion

    #region 预设的创建 / 删除

    /// <summary>打开资源管理器挑选 funscript 文件（可多选），按文件名自动匹配轴。</summary>
    private void CreatePresetFromFiles()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择预设要使用的 funscript（可多选，文件名决定对应的轴）",
            Multiselect = true,
            CheckFileExists = true,
            Filter = "Funscript (*.funscript)|*.funscript|所有文件 (*.*)|*.*"
        };

        // 默认打开当前已加载脚本所在的目录（通常就是视频所在目录），省得每次手动找
        var folder = GetCurrentScriptsFolder() ?? _lastPresetFolder;
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            dialog.InitialDirectory = folder;

        if (dialog.ShowDialog() != true)
            return;

        _lastPresetFolder = Path.GetDirectoryName(dialog.FileNames[0]);

        var byAxis = new Dictionary<string, PresetEntry>();
        var unmatched = new List<string>();

        foreach (var file in dialog.FileNames)
        {
            var axes = DeviceAxisUtils.FindAxesMatchingName(Path.GetFileName(file)).ToList();
            if (axes.Count == 0)
            {
                unmatched.Add(Path.GetFileName(file));
                continue;
            }

            byAxis[axes[0].Name] = new PresetEntry(axes[0].Name, Path.GetFullPath(file));
        }

        if (byAxis.Count == 0)
        {
            SetHint($"没有文件能匹配到已启用的轴：{string.Join("、", unmatched)}");
            return;
        }

        var entries = byAxis.Values.OrderBy(e => e.Axis, StringComparer.Ordinal).ToList();
        var preset = new PresetDefinition
        {
            Name = MakeUniqueName(Path.GetFileNameWithoutExtension(entries[0].ScriptPath)),
            Loop = true,
            Entries = entries
        };

        Execute.OnUIThread(() =>
        {
            Presets.Add(preset);
            _selectedPreset = preset;   // 新预设排在最后，直接让这一行切到它
            RefreshUi();
        });

        SaveSettingsNow();

        if (unmatched.Count > 0)
            SetHint($"✔ 已保存新预设「{preset.Name}」；已跳过无法匹配的文件：{string.Join("、", unmatched)}", autoHideSeconds: 6);
        else
            SetHint($"✔ 已保存新预设「{preset.Name}」（{entries.Count} 个脚本）", autoHideSeconds: 4);

        Log.Info("已创建预设「{0}」[{1}]", preset.Name, string.Join(", ", entries.Select(e => e.ToString())));
    }

    private void DeletePreset(PresetDefinition preset)
    {
        if (preset == null)
            return;

        if (_activePreset == preset)
            Enqueue(() => StopCore(true));

        Execute.OnUIThread(() =>
        {
            Presets.Remove(preset);
            RefreshUi();
        });

        SaveSettingsNow();
        SetHint("✔ 已删除预设", autoHideSeconds: 3);
    }

    /// <summary>把某个预设的续播位置清零（下次从头播）。</summary>
    private void ResetPresetPosition(PresetDefinition preset)
    {
        if (preset == null)
            return;

        preset.ResumePosition = 0;

        if (ReferenceEquals(_activePreset, preset))
            Enqueue(() => SeekPresetTo(0));

        // 时间轴立刻回到开头（原来只有下次开始播放时才刷新）
        if (ReferenceEquals(_activePreset, preset) || ReferenceEquals(_selectedPreset, preset))
        {
            _displayPosition = 0;
            UpdateTransportPosition(force: true);
        }

        SaveSettingsNow();
        Execute.OnUIThread(RefreshUi);
        SetHint($"✔ 已将「{preset.Name}」重置到开头", autoHideSeconds: 3);
    }

    private string MakeUniqueName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            name = "预设";

        name = name.Trim();
        if (Presets.All(p => p.Name != name))
            return name;

        for (var i = 2; ; i++)
        {
            var candidate = $"{name} ({i})";
            if (Presets.All(p => p.Name != candidate))
                return candidate;
        }
    }

    private int FindPresetIndex(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Presets == null)
            return -1;

        for (var i = 0; i < Presets.Count; i++)
            if (string.Equals(Presets[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;

        return -1;
    }

    #endregion

    #region 与宿主交互的小工具

    private IScriptResource ReadScript(DeviceAxis axis)
    {
        try
        {
            return ReadProperty<DeviceAxis, IScriptResource>("Axis::Script", axis);
        }
        catch (Exception e)
        {
            Log.Trace(e, "读取轴脚本失败 [{0}]", axis);
            return null;
        }
    }

    /// <summary>当前第一个已加载脚本所在的目录，用作文件对话框的初始目录。</summary>
    private string GetCurrentScriptsFolder()
    {
        foreach (var axis in DeviceAxis.All)
        {
            var path = TryGetScriptPath(ReadScript(axis));
            if (path != null)
            {
                try { return Path.GetDirectoryName(path); }
                catch { }
            }
        }

        return null;
    }

    private static string TryGetScriptPath(IScriptResource script)
    {
        if (script == null)
            return null;
        if (string.IsNullOrWhiteSpace(script.Name) || string.IsNullOrWhiteSpace(script.Source))
            return null;

        try
        {
            // 文件型脚本：Name 是文件名，Source 是所在目录；网络仓库加载的脚本会在这里被过滤掉
            var path = Path.IsPathRooted(script.Name) ? script.Name : Path.Combine(script.Source, script.Name);
            return File.Exists(path) ? Path.GetFullPath(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private T ReadProp<T>(string propertyName)
    {
        try
        {
            return ReadProperty<T>(propertyName);
        }
        catch (Exception e)
        {
            Log.Trace(e, "读取属性失败 [{0}]", propertyName);
            return default;
        }
    }

    private static double GetScriptDuration(IScriptResource resource)
    {
        var keyframes = resource?.Keyframes;
        if (keyframes == null || keyframes.Count == 0)
            return 0;

        try
        {
            return keyframes[^1].Position;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>轮询等待条件成立，返回是否成立。用于等待播放器状态变化。</summary>
    private static bool WaitUntil(Func<bool> condition, int timeoutMilliseconds)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (condition())
                return true;

            if (stopwatch.ElapsedMilliseconds >= timeoutMilliseconds)
                return false;

            Thread.Sleep(25);
        }
    }

    private static string FormatPosition(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            return "0:00";

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");
    }

    #endregion

    #region 配置持久化

    // 宿主在插件卸载/退出时会保存一次配置，但它不保证一定被触发（取决于 IoC 容器是否被 Dispose），
    // 所以这里自己再存一份，避免改完预设名退出后丢失。写入内容与宿主的格式完全一致。

    private void MarkSettingsDirty() => _settingsDirty = true;

    private void FlushSettingsIfDirty()
    {
        if (!_settingsDirty)
            return;

        var now = Stopwatch.GetTimestamp();
        if (_lastSaveTicks != 0 && now - _lastSaveTicks < Stopwatch.Frequency * 5)
            return;

        _settingsDirty = false;
        SaveSettings();
    }

    private void SaveSettingsNow()
    {
        _settingsDirty = false;
        SaveSettings();
    }

    private void SaveSettings()
    {
        _lastSaveTicks = Stopwatch.GetTimestamp();

        try
        {
            File.WriteAllText(GetSettingsPath(), JsonConvert.SerializeObject(this, Formatting.Indented));
        }
        catch (Exception e)
        {
            Log.Warn(e, "保存 ScriptPreset 配置失败");
            SetHint($"保存失败：{e.Message}");
        }
    }

    private string GetSettingsPath()
    {
        try
        {
            // PluginCompiler 编译时把语法树 path 设成了插件 .cs 的真实绝对路径，
            // 所以 CallerFilePath 拿到的就是本文件位置——配置文件和它同目录同名。
            var sourcePath = GetSourceFilePath();
            if (!string.IsNullOrWhiteSpace(sourcePath))
                return Path.ChangeExtension(Path.ChangeExtension(sourcePath, null), ".config.json");
        }
        catch (Exception e)
        {
            Log.Trace(e, "无法从 CallerFilePath 推断配置路径");
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "Plugins", "ScriptPreset.config.json");
    }

    private static string GetSourceFilePath([System.Runtime.CompilerServices.CallerFilePath] string path = null) => path;

    #endregion

    #region 界面（纯代码构建，不依赖 XAML）

    private UIElement BuildView()
    {
        // 展开条上放状态（折叠时也能看到在播什么），左边距对齐标签页标题「脚本预设」
        _statusText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 14,
            Margin = new Thickness(20, 0, 0, 0),
            Text = "空闲"
        };
        ApplyBodyForeground(_statusText);

        _presetListPanel = new StackPanel();

        _hintText = new TextBlock
        {
            FontSize = 14,
            Opacity = 0.85,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        ApplyBodyForeground(_hintText);

        var root = new StackPanel();
        root.Children.Add(_presetListPanel);
        root.Children.Add(_hintText);
        root.Children.Add(BuildTransport());   // 选择脚本文件 + 时间 + 波形时间轴

        _view = new PluginViewBase
        {
            Content = root,
            ToolBarContent = _statusText
        };

        return _view;
    }

    /// <summary>预设自己的传输区：一行是「选择脚本文件」+ 时间，下面一行是占满整宽的原生波形时间轴。</summary>
    private UIElement BuildTransport()
    {
        var selectButton = MakeTextButton("选择脚本文件…", (_, _) => CreatePresetFromFiles());

        _transportTimeText = new TextBlock
        {
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Text = "-- : --"
        };
        ApplyBodyForeground(_transportTimeText);

        var topRow = new DockPanel
        {
            Margin = new Thickness(0, 10, 0, 4),
            LastChildFill = true
        };

        DockPanel.SetDock(selectButton, Dock.Left);
        topRow.Children.Add(selectButton);
        topRow.Children.Add(_transportTimeText);   // 填充剩余宽度，右对齐

        // 直接用 MultiFunPlayer 原生的 KeyframesHeatmap，外观和脚本区那条时间轴完全一致
        _transportTimeline = new KeyframesHeatmap
        {
            Height = 36,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Cursor = Cursors.Hand,
            BucketCount = 333,
            CombineHeat = true,
            ShowRange = true,
            EnablePreview = true,
            InvertY = false,
            Duration = double.NaN,
            Position = double.NaN,
            Settings = BuildHeatmapSettings(),
            ToolTip = "预设的时间轴：点或拖动可跳转"
        };

        _transportTimeline.SeekRequest += (_, e) => Enqueue(() => SeekPresetTo(e.Position.TotalSeconds));

        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        panel.Children.Add(topRow);
        panel.Children.Add(BuildTransportInfo());
        panel.Children.Add(_transportTimeline);

        return panel;
    }

    /// <summary>
    /// 预设区自己的「文件：／偏移：」一行（样式与视频脚本区完全一致）：
    /// 上面显示这个预设用到的脚本文件，下面的偏移只作用于这个预设的时间轴，
    /// 用来把预设的动作和视频对齐 —— 不影响视频脚本区，也不改任何全局设置。
    /// </summary>
    private UIElement BuildTransportInfo()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };

        // 文件：
        var fileRow = new DockPanel { LastChildFill = true };
        var fileLabel = new TextBlock
        {
            Text = "文件：",
            Width = 50,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyBodyForeground(fileLabel);
        DockPanel.SetDock(fileLabel, Dock.Left);
        fileRow.Children.Add(fileLabel);

        _presetFileBox = new TextBox
        {
            IsReadOnly = true,
            Margin = new Thickness(5, -10, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Left
        };
        ApplyStyle(_presetFileBox, "MaterialDesignFloatingHintTextBox");
        fileRow.Children.Add(_presetFileBox);

        // 偏移：
        var offsetRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 2, 0, 0) };
        var offsetLabel = new TextBlock
        {
            Text = "偏移：",
            Width = 50,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyBodyForeground(offsetLabel);
        DockPanel.SetDock(offsetLabel, Dock.Left);
        offsetRow.Children.Add(offsetLabel);

        _presetOffsetBox = new NumericUpDown
        {
            Width = 100,
            Interval = 0.1,
            StringFormat = "{}{0:F2}s",
            TrackMouseWheelWhenMouseOver = true,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "预设时间偏移：正值＝动作延后，负值＝提前。所有预设通用（与视频脚本区的偏移互不影响）。"
        };
        _presetOffsetBox.ValueChanged += (_, e) =>
        {
            if (_updatingTransportInfo)
                return;

            OnPresetOffsetChanged(e.NewValue ?? 0);
        };
        DockPanel.SetDock(_presetOffsetBox, Dock.Left);
        offsetRow.Children.Add(_presetOffsetBox);

        panel.Children.Add(fileRow);
        panel.Children.Add(offsetRow);
        return panel;
    }

    private bool _updatingTransportInfo;

    /// <summary>刷新「文件／偏移」这一行（跟随当前显示的预设）。</summary>
    private void UpdateTransportInfo(PresetDefinition preset)
    {
        if (_presetFileBox == null || _presetOffsetBox == null)
            return;

        _updatingTransportInfo = true;
        try
        {
            _offsetPreset = preset;

            var entries = preset?.Entries ?? [];
            var paths = entries.Select(e => e.ScriptPath).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            var folder = paths.Count > 0 ? Path.GetDirectoryName(paths[0]) : null;

            _presetFileBox.Text = paths.Count switch
            {
                0 => string.Empty,
                1 => Path.GetFileName(paths[0]),
                _ => $"{Path.GetFileName(paths[0])} 等 {paths.Count} 个文件",
            };
            HintAssist.SetHint(_presetFileBox, folder ?? string.Empty);
            _presetFileBox.ToolTip = paths.Count > 0 ? string.Join("\n", paths) : null;
            _presetOffsetBox.IsEnabled = preset != null;
            _presetOffsetBox.Value = PresetTimeOffset;
        }
        finally
        {
            _updatingTransportInfo = false;
        }
    }

    /// <summary>
    /// 改了偏移：立刻生效 —— 正在播这个预设时保持"用户看到的位置"不变，
    /// 只把底层脚本位置按新偏移挪一下（脚本位置 = 预设位置 − 偏移）。
    /// </summary>
    private void OnPresetOffsetChanged(double value)
    {
        PresetTimeOffset = value;
        MarkSettingsDirty();
        Log.Info("预设时间偏移改为 {0:F2}s（所有预设通用）", value);

        var controller = OverrideController;
        if (_activePreset != null && controller is { IsOverrideActive: true })
            controller.SeekOverride(_displayPosition - value);

        UpdateTransportPosition(force: true);
    }

    /// <summary>套用宿主资源里的样式；键不存在时静默回退到默认样式。</summary>
    private static void ApplyStyle(FrameworkElement element, string styleKey)
        => element.SetResourceReference(FrameworkElement.StyleProperty, styleKey);

    /// <summary>用主题的正文画刷，保证文字在任何主题下都有足够对比度。</summary>
    private static void ApplyBodyForeground(TextBlock text)
        => text.SetResourceReference(TextBlock.ForegroundProperty, "MaterialDesignBody");

    private static void ApplyBodyForeground(Control control)
        => control.SetResourceReference(Control.ForegroundProperty, "MaterialDesignBody");

    /// <summary>
    /// heatmap 的悬浮提示需要每轴的插值类型来画预览曲线，这里按宿主当前设置构造一份。
    /// </summary>
    private Dictionary<DeviceAxis, AxisSettings> BuildHeatmapSettings()
    {
        var result = new Dictionary<DeviceAxis, AxisSettings>();

        foreach (var axis in DeviceAxis.All)
        {
            var settings = new AxisSettings(axis);
            try
            {
                settings.InterpolationType = ReadProperty<DeviceAxis, InterpolationType>("Axis::InterpolationType", axis);
            }
            catch (Exception e)
            {
                Log.Trace(e, "读取插值类型失败 [{0}]", axis);
            }

            result[axis] = settings;
        }

        return result;
    }

    private static Button MakeTextButton(string content, RoutedEventHandler onClick)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = content, FontWeight = FontWeights.Normal },   // 与 Ayva 面板统一：不加粗
            FontSize = 14,
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 6, 4)
        };

        ApplyStyle(button, "MaterialDesignPaperButton");
        ApplyBodyForeground(button);

        button.Click += onClick;
        return button;
    }

    private static Button MakeIconButton(PackIconKind kind, string tooltip, Brush foreground, RoutedEventHandler onClick)
    {
        var icon = new PackIcon
        {
            Kind = kind,
            Width = 18,
            Height = 18,
            Foreground = foreground,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var button = new Button
        {
            Content = icon,
            Width = 36,
            Height = 26,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tooltip
        };

        ApplyStyle(button, "MaterialDesignPaperButton");

        button.Click += onClick;
        return button;
    }

    private void RefreshUi()
    {
        Execute.OnUIThread(() =>
        {
            if (_presetListPanel == null || _statusText == null)
                return;

            var presets = Presets ?? [];
            var active = _activePreset;
            var paused = OverrideController?.IsOverridePaused ?? false;

            _presetListPanel.Children.Clear();
            if (presets.Count == 0)
            {
                UpdateTransportInfo(null);

                var emptyText = new TextBlock
                {
                    Text = "还没有预设。点下面的「选择脚本文件…」挑一组 funscript（可多选，文件名决定对应的轴）。",
                    FontSize = 14,
                    Opacity = 0.85,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 4)
                };
                ApplyBodyForeground(emptyText);
                _presetListPanel.Children.Add(emptyText);
            }
            else
            {
                var ordered = presets.ToList();

                // 始终只有一行：优先当前选中的预设，其次正在播放的，最后第一个。
                var header = _selectedPreset != null && ordered.Any(p => ReferenceEquals(p, _selectedPreset))
                    ? _selectedPreset
                    : active != null && ordered.Any(p => ReferenceEquals(p, active))
                        ? active
                        : ordered[0];

                _presetListPanel.Children.Add(BuildPresetRow(header, withToggle: true));
                UpdateTransportInfo(header);
            }

            _statusText.Text = active == null
                ? $"空闲（共 {presets.Count} 个预设）"
                : $"{(paused ? "⏸ 已暂停" : "▶ 正在播放")}「{active.Name}」";

            if (_transportTimeline != null)
                _transportTimeline.Opacity = active == null ? 0.35 : 1.0;

            if (_view != null)
            {
                _view.StatusContent = active?.Name;
                _view.StatusForeground = active == null
                    ? SystemColors.ControlTextBrush
                    : Brushes.OrangeRed;
            }

            RefreshPresetNames();
        });
    }

    /// <summary>刷新传输条的时间显示与播放头（播放中 20Hz）。</summary>
    private void UpdateTransportPosition(bool force = false)
    {
        if (_transportTimeline == null)
            return;

        var now = Stopwatch.GetTimestamp();
        if (!force && now - _lastTransportUpdateTicks < Stopwatch.Frequency / 20)
            return;

        _lastTransportUpdateTicks = now;

        var position = _displayPosition;
        var duration = _timelineDuration;

        Execute.OnUIThread(() =>
        {
            if (_transportTimeline == null)
                return;

            _transportTimeline.Position = position;

            if (_transportTimeText != null)
                _transportTimeText.Text = duration > 0
                    ? $"{FormatPosition(position)} / {FormatPosition(duration)}"
                    : "-- : --";
        });
    }

    private UIElement BuildPresetRow(PresetDefinition preset, bool withToggle = false)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6), LastChildFill = true };

        // 右侧：删除
        var deleteButton = MakeTextButton("删除", (_, _) => DeletePreset(preset));
        deleteButton.Margin = new Thickness(0);
        DockPanel.SetDock(deleteButton, Dock.Right);
        row.Children.Add(deleteButton);

        // 右侧：循环
        var loop = new CheckBox
        {
            Content = "循环",
            FontSize = 14,
            IsChecked = preset.Loop,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0)
        };

        loop.Checked += (_, _) => { preset.Loop = true; MarkSettingsDirty(); };
        loop.Unchecked += (_, _) => { preset.Loop = false; MarkSettingsDirty(); };
        ApplyBodyForeground(loop);
        DockPanel.SetDock(loop, Dock.Right);
        row.Children.Add(loop);

        // 右侧：跟随同名视频（播放预设时自动切到脚本同名视频，暂停/停止切回）
        var followVideo = new CheckBox
        {
            Content = "跟随视频",
            FontSize = 14,
            IsChecked = AutoSwitchVideo,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
            ToolTip = "播放预设时自动切到脚本的同名视频（同一文件夹内），并让预设跟着视频进度走（时间永远对得上，视频暂停预设也暂停）；暂停或停止预设时切回原来播放的视频"
        };

        followVideo.Checked += (_, _) => { AutoSwitchVideo = true; MarkSettingsDirty(); };
        followVideo.Unchecked += (_, _) => { AutoSwitchVideo = false; MarkSettingsDirty(); };
        ApplyBodyForeground(followVideo);
        DockPanel.SetDock(followVideo, Dock.Right);
        row.Children.Add(followVideo);

        // 左侧：播放/停止合一按钮
        var isActive = ReferenceEquals(_activePreset, preset);
        var toggle = MakeIconButton(
            isActive ? PackIconKind.Stop : PackIconKind.Play,
            isActive ? "停止" : "播放",
            isActive ? Brushes.OrangeRed : Brushes.Green,
            (_, _) =>
            {
                if (ReferenceEquals(_activePreset, preset))
                    Enqueue(() => StopCore(true));
                else
                    Enqueue(() => PlayCore(preset, Presets.IndexOf(preset)));
            });
        DockPanel.SetDock(toggle, Dock.Left);
        row.Children.Add(toggle);

        // 左侧：重置到开头
        var rewind = MakeIconButton(PackIconKind.Restart, "从开头播放（清除续播位置）",
            Brushes.SteelBlue, (_, _) => ResetPresetPosition(preset));
        DockPanel.SetDock(rewind, Dock.Left);
        row.Children.Add(rewind);

        // 左侧：预设名
        var nameBox = new TextBox
        {
            Text = preset.Name,
            FontSize = 14,
            Width = 160,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };

        ApplyStyle(nameBox, "MaterialDesignFloatingHintTextBox");
        HintAssist.SetHint(nameBox, "预设名");
        ApplyBodyForeground(nameBox);

        nameBox.TextChanged += (_, _) =>
        {
            preset.Name = nameBox.Text;
            MarkSettingsDirty();
            RefreshPresetNames();
        };
        DockPanel.SetDock(nameBox, Dock.Left);
        row.Children.Add(nameBox);

        // 折叠/展开：与宿主其它面板完全一致的 ChevronDown 旋转按钮
        // （MaterialDesignToolBarRotatingToggleButton，勾选时旋转 180°）。
        // 展开内容放在 Popup 里，所以无论展开与否这个面板都只占一行；选中一项后自动关闭。
        if (withToggle && (Presets?.Count ?? 0) > 1)
        {
            var list = new StackPanel();

            foreach (var candidate in (Presets ?? []).ToList())
            {
                var isCurrent = ReferenceEquals(candidate, preset);
                var item = new Button
                {
                    Content = new TextBlock
                    {
                        Text = (isCurrent ? "● " : "　 ") + candidate.Name + $"　{(candidate.Entries?.Count ?? 0)} 个脚本",
                        FontSize = 14,
                        FontWeight = isCurrent ? FontWeights.Bold : FontWeights.Normal,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(12, 5, 12, 5),
                    Margin = new Thickness(0)
                };

                ApplyStyle(item, "MaterialDesignFlatButton");
                ApplyBodyForeground(item);

                var target = candidate;
                item.Click += (_, _) =>
                {
                    _selectedPreset = target;
                    if (_presetListPopup != null)
                        _presetListPopup.IsOpen = false;
                    RefreshUi();
                    SetHint($"已选择预设「{target.Name}」，点 ▶ 播放", autoHideSeconds: 3);
                };

                list.Children.Add(item);
            }

            var popupContent = new Border
            {
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(0, 4, 0, 4),
                Margin = new Thickness(4),
                MinWidth = 200,
                Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.35 },
                Child = list
            };
            popupContent.SetResourceReference(Border.BackgroundProperty, "MaterialDesignPaper");
            popupContent.SetResourceReference(Border.BorderBrushProperty, "MaterialDesignDivider");

            var popup = new Popup
            {
                Placement = PlacementMode.Bottom,
                StaysOpen = false,          // 点外面即关闭
                AllowsTransparency = true,
                Child = popupContent
            };

            var chevron = new PackIcon
            {
                Kind = PackIconKind.ChevronDown,
                Width = 24,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            ApplyBodyForeground(chevron);

            var fold = new ToggleButton
            {
                Content = chevron,
                Height = 26,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "展开"
            };
            ApplyStyle(fold, "MaterialDesignToolBarRotatingToggleButton");

            popup.PlacementTarget = fold;
            _presetListPopup = popup;

            // Popup 设了 StaysOpen=false，点箭头本身也会先被当成「点在外面」而关闭，
            // 紧接着 ToggleButton 又把 IsChecked 从 false 翻回 true 重新打开 —— 表现就是「展开后收不回去」。
            // 用 closingByToggle 区分这次关闭是箭头点的（交给 Unchecked 收尾）还是点外部触发的（复位箭头）。
            var closingByToggle = false;

            fold.PreviewMouseLeftButtonDown += (_, _) => closingByToggle = true;

            // 提示文字与宿主其它折叠控件（Expander）保持一致
            fold.Checked += (_, _) => { closingByToggle = false; _presetListPopup.IsOpen = true; fold.ToolTip = "折叠"; };
            fold.Unchecked += (_, _) => { closingByToggle = false; _presetListPopup.IsOpen = false; fold.ToolTip = "展开"; };
            popup.Closed += (_, _) =>
            {
                fold.ToolTip = "展开";

                if (!closingByToggle)
                {
                    fold.IsChecked = false;   // 点外部关闭 → 箭头转回向下
                    return;
                }

                // 箭头自己点的：延到本次点击处理完之后再复位，否则会被 ToggleButton 翻回 true 又打开
                fold.Dispatcher.BeginInvoke(new Action(() =>
                {
                    closingByToggle = false;
                    fold.IsChecked = false;
                }), DispatcherPriority.Background);
            };

            DockPanel.SetDock(fold, Dock.Left);
            row.Children.Add(fold);
        }

        // 中间（填充）：脚本摘要 + 续播位置
        var resume = preset.ResumePosition >= 0.5 ? FormatPosition(preset.ResumePosition) : null;
        var summary = string.Join("\n", (preset.Entries ?? []).Select(e => $"{e.Axis}  ←  {e.ScriptPath}"));

        var label = new TextBlock
        {
            Text = $"{(preset.Entries?.Count ?? 0)} 个脚本" + (resume != null ? $" · 续播 {resume}" : ""),
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = string.IsNullOrEmpty(summary) ? null : summary
        };
        ApplyBodyForeground(label);

        row.Children.Add(label);
        return row;
    }

    private void RefreshPresetNames()
    {
        var names = (Presets ?? []).Select(p => p.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();

        _presetNames.Clear();
        foreach (var name in names)
            _presetNames.Add(name);
    }

    private void SetHint(string message, double autoHideSeconds = 0)
    {
        Execute.OnUIThread(() =>
        {
            if (_hintText == null)
                return;

            _hintText.Text = message ?? string.Empty;
            _hintText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
            _hintHideTicks = autoHideSeconds > 0
                ? Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * autoHideSeconds)
                : 0;
        });
    }

    private void HideExpiredHint()
    {
        var hideAt = _hintHideTicks;
        if (hideAt == 0 || Stopwatch.GetTimestamp() < hideAt)
            return;

        _hintHideTicks = 0;
        SetHint(null);
    }

    #endregion
}

/// <summary>一个预设 = 名字 + 若干「轴 ← funscript 文件」+ 是否循环 + 续播位置。</summary>
public class PresetDefinition
{
    public string Name { get; set; }
    public bool Loop { get; set; } = true;
    public List<PresetEntry> Entries { get; set; } = [];

    /// <summary>上次播到的位置（秒）。下次播放这个预设时从这里接着播；播完或被重置则为 0。</summary>
    public double ResumePosition { get; set; }

    public override string ToString() => Name;
}

/// <summary>预设里的一条：某个轴用哪个 funscript 文件。</summary>
public class PresetEntry
{
    public PresetEntry() { }

    public PresetEntry(string axis, string scriptPath)
    {
        Axis = axis;
        ScriptPath = scriptPath;
    }

    public string Axis { get; set; }
    public string ScriptPath { get; set; }

    public override string ToString() => $"{Axis} ← {Path.GetFileName(ScriptPath)}";
}
