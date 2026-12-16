using MultiFunPlayer.Common;
using Stylet;
using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using System.Windows;
using PropertyChanged;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using System.ComponentModel;
using NLog;
using System.Runtime.CompilerServices;
using MultiFunPlayer.Input;
using MultiFunPlayer.MotionProvider;
using System.Reflection;
using MultiFunPlayer.MediaSource.MediaResource;
using MultiFunPlayer.MediaSource.MediaResource.Modifier;
using MultiFunPlayer.MediaSource.MediaResource.Modifier.ViewModels;
using MultiFunPlayer.MotionProvider.ViewModels;
using System.Windows.Controls.Primitives;
using MultiFunPlayer.Property;
using Microsoft.Win32;
using MultiFunPlayer.Script;
using MultiFunPlayer.Script.Repository;
using MultiFunPlayer.Shortcut;
using MultiFunPlayer.UI.Dialogs.ViewModels;
using System.Text.RegularExpressions;

namespace MultiFunPlayer.UI.Controls.ViewModels;

[JsonObject(MemberSerialization = MemberSerialization.OptIn)]
internal sealed class ScriptViewModel : Screen, IDeviceAxisValueProvider, IScriptOverrideController, IDisposable,
    IHandle<MediaPositionChangedMessage>, IHandle<MediaPlayingChangedMessage>, IHandle<MediaPathChangedMessage>, IHandle<MediaDurationChangedMessage>,
    IHandle<MediaSpeedChangedMessage>, IHandle<SettingsMessage>, IHandle<SyncRequestMessage>, IHandle<ReloadScriptsRequestMessage>, IHandle<ChangeScriptMessage>,
    IHandle<MediaResetMessage>
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private readonly IEventAggregator _eventAggregator;

    private Thread _updateThread;
    private CancellationTokenSource _cancellationSource;
    private double _internalMediaPosition;

    // 脚本覆盖（IScriptOverrideController）：一套完全独立于媒体源的时间轴
    private readonly Dictionary<DeviceAxis, IScriptResource> _overrideScripts = [];
    private double _overridePosition;
    private double _overrideDuration;
    private bool _overridePaused;
    private IReadOnlyDictionary<DeviceAxis, double> _overrideLiveValues;
    private volatile ScreenRecognition.FollowFrame _screenFollow;

    // A separate, expiring contribution. It never replaces another live override
    // or modifies axis settings, scripts, playback state or their time lines.
    internal void SetScreenFollow(ScreenRecognition.FollowFrame frame) => _screenFollow = frame;

    public bool IsPlaying { get; private set; }
    public bool HasAnyLoadedScript => AxisKeyframes.Values.Any(k => k?.Count >= 2);

    public bool IsOverrideActive { get; private set; }
    public bool IsOverridePaused => _overridePaused;
    public double OverridePosition => _overridePosition;
    public double OverrideDuration => _overrideDuration;
    public bool IsOverridePlaying => IsOverrideActive && !_overridePaused;

    /// <summary>覆盖模式自己切过去的媒体路径（见 <see cref="IScriptOverrideController.OverrideMediaPath"/>）。</summary>
    public string OverrideMediaPath { get; set; }
    public double PlaybackSpeed { get; private set; }
    public double MediaDuration { get; private set; }

    [DoNotNotify]
    public double MediaPosition { get; private set; }

    public ObservableConcurrentDictionary<DeviceAxis, AxisModel> AxisModels { get; set; }
    public ObservableConcurrentDictionaryView<DeviceAxis, AxisModel, AxisState> AxisStates { get; }
    public ObservableConcurrentDictionaryView<DeviceAxis, AxisModel, KeyframeCollection> AxisKeyframes { get; }
    public ObservableConcurrentDictionaryView<DeviceAxis, AxisModel, ChapterCollection> AxisChapters { get; }
    public ObservableConcurrentDictionaryView<DeviceAxis, AxisModel, BookmarkCollection> AxisBookmarks { get; }

    public MediaLoopSegment MediaLoopSegment { get; }

    public IScriptRepositoryManager ScriptRepositoryManager { get; }
    public IMotionProviderManager MotionProviderManager { get; }
    public MediaResourceInfo MediaResource { get; set; }

    [JsonProperty] public ObservableConcurrentDictionaryView<DeviceAxis, AxisModel, AxisSettings> AxisSettings { get; }
    [JsonProperty(ItemTypeNameHandling = TypeNameHandling.Objects)] public ObservableConcurrentCollection<IMediaPathModifier> MediaPathModifiers { get; }
    [JsonProperty] public SyncSettings SyncSettings { get; set; }

    [JsonProperty] public double GlobalOffset { get; set; } = 0;
    [JsonProperty] public bool ValuesContentVisible { get; set; } = false;
    [JsonProperty] public bool MediaContentVisible { get; set; } = false;
    [JsonProperty] public bool AxisContentVisible { get; set; } = false;
    [JsonProperty] public bool HeatmapShowRange { get; set; } = true;
    [JsonProperty] public bool HeatmapEnablePreview { get; set; } = true;
    [JsonProperty] public bool HeatmapCombineHeat { get; set; } = true;
    [JsonProperty] public int HeatmapBucketCount { get; set; } = 333;
    [JsonProperty] public bool HeatmapInvertY { get; set; } = false;
    [JsonProperty] public bool AutoSkipToScriptStartEnabled { get; set; } = true;
    [JsonProperty] public double AutoSkipToScriptStartOffset { get; set; } = -5;

    public bool IsSyncing => AxisStates.Values.Any(s => s.SyncTime > 0);
    public double SyncProgress => !IsSyncing ? 100 : GetSyncProgress(AxisStates.Values.Max(s => s.SyncTime), SyncSettings.Duration) * 100;

    public ScriptViewModel(IShortcutManager shortcutManager, IPropertyManager propertyManager, IMotionProviderManager motionProviderManager,
        IScriptRepositoryManager scriptManager, IEventAggregator eventAggregator)
    {
        _eventAggregator = eventAggregator;
        _eventAggregator.Subscribe(this);
        ScriptRepositoryManager = scriptManager;

        MotionProviderManager = motionProviderManager;

        AxisModels = new ObservableConcurrentDictionary<DeviceAxis, AxisModel>(DeviceAxis.All.ToDictionary(a => a, a => new AxisModel(a)));
        MediaPathModifiers = [];

        MediaLoopSegment = new MediaLoopSegment();
        SyncSettings = new SyncSettings();

        InvalidateMediaState();

        IsPlaying = false;

        AxisStates = AxisModels.CreateView(model => model.State);
        AxisSettings = AxisModels.CreateView(model => model.Settings);
        AxisKeyframes = AxisModels.CreateView(model => model.Script?.Keyframes, "Script");
        AxisChapters = AxisModels.CreateView(model => model.Script?.Chapters, "Script");
        AxisBookmarks = AxisModels.CreateView(model => model.Script?.Bookmarks, "Script");

        foreach (var (_, settings) in AxisSettings)
            settings.PropertyChanged += OnAxisSettingsPropertyChanged;

        _cancellationSource = new CancellationTokenSource();
        _updateThread = new Thread(() => UpdateThread(_cancellationSource.Token)) { IsBackground = true };
        _updateThread.Start();

        ResetSync(false);
        RegisterActions(shortcutManager);
        RegisterProperties(propertyManager);
    }

    private void UpdateThread(CancellationToken token)
    {
        const double uiUpdateInterval = 1d / 60d;
        const double mediaLoopUpdateInterval = 1d / 10d;

        var contexts = DeviceAxis.All.ToDictionary(a => a, a => new AxisStateUpdateContext(AxisModels[a]));

        var uiUpdateTime = 0d;
        var mediaLoopUpdateTime = 0d;
        var deltaTime = 0d;

        var stopwatch = Stopwatch.StartNew();
        while (!token.IsCancellationRequested)
        {
            var dirty = UpdateValues();
            UpdateUi();
            UpdateMediaLoop();

            stopwatch.SleepPrecise(IsPlaying || dirty ? 2 : 10);
            deltaTime = stopwatch.ElapsedTicks / (double)Stopwatch.Frequency;
            stopwatch.Restart();
        }

        bool UpdateValues()
        {
            var follow = _screenFollow;
            if (follow != null && (IsOverrideActive || (IsPlaying && HasAnyLoadedScript)))
                follow = null;
            var followNow = follow == null ? 0 : Environment.TickCount64;
            if (IsPlaying)
            {
                _internalMediaPosition += deltaTime * PlaybackSpeed;

                var error = _internalMediaPosition - MediaPosition;
                MediaPosition += Math.Clamp(error, deltaTime * PlaybackSpeed * 0.9, deltaTime * PlaybackSpeed * 1.1);
            }

            // 脚本覆盖模式：位置由覆盖时间轴自己推进，MediaPosition 一动不动
            if (IsOverridePlaying)
                _overridePosition = Math.Min(_overridePosition + deltaTime * PlaybackSpeed, _overrideDuration);

            foreach (var axis in DeviceAxis.All)
                contexts[axis].BeginUpdate(GetActiveKeyframes(axis));

            var dirty = false;
            foreach (var axis in DeviceAxis.All)
            {
                var state = AxisStates[axis];
                var settings = AxisSettings[axis];
                var context = contexts[axis];

                dirty |= UpdateValuesInternal(axis, state, settings, context);
                dirty |= CalculateFinalValue(axis, state, settings, context);
            }

            foreach (var axis in DeviceAxis.All)
                contexts[axis].EndUpdate(deltaTime);

            return dirty;

            bool UpdateValuesInternal(DeviceAxis axis, AxisState state, AxisSettings settings, AxisStateUpdateContext context)
            {
                var dirty = false;
                dirty |= UpdateScript();
                dirty |= UpdateMotionProvider();
                dirty |= UpdateTransition();

                return dirty;

                bool UpdateScript()
                {
                    bool NoUpdate()
                    {
                        context.InsideGap = false;
                        return false;
                    }

                    if (settings.BypassScript)
                        return NoUpdate();

                    var keyframes = GetActiveKeyframes(axis);
                    if (keyframes == null || keyframes.Count == 0)
                    {
                        // 该轴当前没有生效的脚本：例如覆盖播放（一键预设）只驱动了部分轴，
                        // 或者从多轴脚本切换成单轴脚本后其它轴没有关键帧。
                        // 这里必须把索引清成无效，否则会残留上一次播放时"在脚本内"的状态，
                        // 表现为：轴值条的状态/数值切不回来、该轴的运动提供器被错误地继续运行、
                        // 外部过渡不生效（ApplyValues 里只有 Invalid 时才会用过渡值）。
                        context.Index = AxisState.InvalidIndex;
                        return NoUpdate();
                    }

                    var axisPosition = GetAxisPosition(axis);
                    var shouldSearch = context.Invalid
                                   || (keyframes.ValidateIndex(context.Index) && keyframes[context.Index].Position > axisPosition)
                                   || (context.AfterScript && keyframes[^1].Position > axisPosition);

                    if (shouldSearch)
                    {
                        Logger.Debug("Searching for valid index [Axis: {0}]", axis);
                        context.Index = keyframes.SearchForIndexBefore(axisPosition);
                    }

                    if (context.AfterScript)
                        return NoUpdate();

                    var beforeIndex = context.Index;
                    context.Index = keyframes.AdvanceIndex(context.Index, axisPosition);

                    if (SyncSettings.SyncOnScriptStart && beforeIndex == AxisState.BeforeScriptIndex && context.Index >= 0)
                    {
                        Logger.Debug("Resetting sync on script start [Axis: {0}]", axis);
                        ResetSyncNoLock(state);
                    }

                    if (!keyframes.ValidateIndex(context.Index) || !keyframes.ValidateIndex(context.Index + 1))
                    {
                        if (SyncSettings.SyncOnScriptEnd && context.Index + 1 >= keyframes.Count)
                        {
                            Logger.Debug("Resetting sync on script end [Axis: {0}]", axis);
                            context.Index = AxisState.AfterScriptIndex;
                            ResetSyncNoLock(state);
                        }

                        return NoUpdate();
                    }

                    if (context.BeforeScript)
                        return NoUpdate();

                    context.InsideGap = keyframes.IsGap(context.Index);
                    var scriptValue = MathUtils.Clamp01(keyframes.Interpolate(context.Index, axisPosition, settings.InterpolationType));
                    context.ScriptValue = MathUtils.Clamp01(axis.DefaultValue + (scriptValue - axis.DefaultValue) * settings.ScriptScale);

                    if (settings.InvertScript)
                        context.ScriptValue = 1 - context.ScriptValue;

                    return context.IsScriptDirty;
                }

                bool UpdateMotionProvider()
                {
                    if (settings.SelectedMotionProvider == null)
                        return false;

                    if (settings.BypassMotionProvider)
                        return false;

                    bool ShouldUpdateMotionProvider(bool canFillGap)
                    {
                        if (!settings.UpdateMotionProviderWhenPaused && !IsPlaying && !IsOverridePlaying)
                            return false;
                        if (!canFillGap && !settings.UpdateMotionProviderWithoutScript && !context.InsideScript)
                            return false;

                        if (settings.UpdateMotionProviderWithAxis != null)
                        {
                            var targetState = AxisStates[settings.UpdateMotionProviderWithAxis];
                            if (!targetState.IsDirty || targetState.IsAutoHoming)
                                return false;
                        }

                        return true;
                    }

                    bool CanMotionProviderFillGap()
                    {
                        if (!settings.MotionProviderFillGaps)
                            return false;
                        if (!AxisKeyframes.TryGetValue(axis, out var keyframes) || keyframes == null || keyframes.Count == 0)
                            return false;

                        if (context.InsideGap && keyframes.GapDuration(context.Index) >= settings.MotionProviderMinimumGapDuration)
                        {
                            if (!context.LastInsideGap)
                                ResetSyncNoLock(state);

                            return true;
                        }

                        if (context.LastInsideGap && keyframes.GapDuration(context.LastIndex) >= settings.MotionProviderMinimumGapDuration)
                            ResetSyncNoLock(state);

                        return false;
                    }

                    var isGapFill = CanMotionProviderFillGap();
                    if (ShouldUpdateMotionProvider(isGapFill))
                        MotionProviderManager.Update(axis, settings.SelectedMotionProvider, deltaTime);

                    var providerValue = MotionProviderManager.GetValue(axis);
                    var blendT = context.InsideScript && !isGapFill ? MathUtils.Clamp01(settings.MotionProviderBlend) : 1;
                    var blendFrom = double.IsFinite(context.ScriptValue) ? context.ScriptValue : axis.DefaultValue;
                    providerValue = MathUtils.Clamp01(MathUtils.Lerp(blendFrom, providerValue, blendT));

                    if (!double.IsFinite(providerValue))
                        return false;

                    context.MotionProviderValue = providerValue;
                    return context.IsMotionProviderDirty;
                }

                bool UpdateTransition()
                {
                    if (settings.BypassTransition)
                        return false;

                    context.TransitionValue = state.ExternalTransition.Update(deltaTime);
                    return context.IsTransitionDirty;
                }
            }

            bool CalculateFinalValue(DeviceAxis axis, AxisState state, AxisSettings settings, AxisStateUpdateContext context)
            {
                context.Value = context.LastValue;

                var target = settings.BypassScript ? null : follow?.Target(axis.Name, followNow);
                var autoHomeAllowed = !target.HasValue && CheckIfAutoHomeAllowed();
                if (!autoHomeAllowed)
                    ResetAutoHome();

                if (target.HasValue)
                {
                    var from = double.IsFinite(context.LastValue) ? context.LastValue : axis.DefaultValue;
                    context.Value = ScreenRecognition.FollowFrame.Approach(from, target.Value, deltaTime);
                }
                else ApplyValues();
                if (autoHomeAllowed)
                    UpdateAutoHome();

                if (SyncSettings.SyncOnAutoHomeStartEnd)
                    if (context.LastIsAutoHoming && !context.IsAutoHoming)
                        ResetSyncNoLock(state);

                UpdateSync();
                UpdateSmartLimit();
                SpeedLimit();

                return context.IsDirty;

                void ApplyValues()
                {
                    if (double.IsFinite(context.ScriptValue))
                        context.Value = context.ScriptValue;

                    if (double.IsFinite(context.MotionProviderValue))
                    {
                        bool SpeedLimitMotionProviderWithAxis(out double value)
                        {
                            value = double.NaN;
                            if (!settings.MotionProviderSpeedLimitWithAxis)
                                return false;
                            if (settings.UpdateMotionProviderWithAxis == null)
                                return false;

                            var targetState = AxisStates[settings.UpdateMotionProviderWithAxis];
                            var maxSpeed = Math.Abs(targetState.Speed);
                            if (!double.IsFinite(maxSpeed))
                                return false;

                            var step = context.MotionProviderValue - context.LastValue;
                            if (!double.IsFinite(step))
                                return false;

                            var direction = Math.Sign(step);
                            var speed = Math.Abs(step / deltaTime);
                            if (speed <= maxSpeed)
                                return false;

                            value = MathUtils.Clamp01(context.LastValue + maxSpeed * deltaTime * direction);
                            return true;
                        }

                        context.Value = SpeedLimitMotionProviderWithAxis(out var value) ? value : context.MotionProviderValue;
                    }

                    if (double.IsFinite(context.TransitionValue))
                        if (settings.BypassScript || context.Invalid)
                            if (settings.BypassMotionProvider || settings.SelectedMotionProvider == null)
                                context.Value = context.TransitionValue;
                }

                void UpdateSync()
                {
                    if (state.SyncTime <= 0)
                        return;

                    var t = GetSyncProgress(state.SyncTime, SyncSettings.Duration);

                    state.SyncTime -= deltaTime;
                    if (context.IsAutoHoming || !double.IsFinite(context.Value))
                        return;

                    var from = double.IsFinite(context.LastValue) ? context.LastValue : axis.DefaultValue;
                    context.Value = MathUtils.Clamp01(MathUtils.Lerp(from, context.Value, t));
                }

                bool CheckIfAutoHomeAllowed()
                {
                    if (!double.IsFinite(context.Value) || !settings.AutoHomeEnabled)
                        return false;
                    if (!settings.AutoHomeInsideScript && context.InsideScript && IsPlaying)
                        return false;
                    if (context.IsScriptDirty || context.IsMotionProviderDirty)
                        return false;
                    if (context.IsTransitionDirty && context.Invalid && settings.SelectedMotionProvider == null)
                        return false;

                    return true;
                }

                void ResetAutoHome()
                {
                    state.AutoHomeTime = 0;
                    state.AutoHomeStartValue = double.NaN;
                    context.IsAutoHoming = false;
                }

                void UpdateAutoHome()
                {
                    bool UpdateAutoHomeInternal()
                    {
                        state.AutoHomeTime += deltaTime;
                        var t = (settings.AutoHomeDelay, settings.AutoHomeDuration) switch
                        {
                            (< 0.001, < 0.001) => 1,
                            (< 0.001, _) => state.AutoHomeTime / settings.AutoHomeDuration,
                            (_, < 0.001) => state.AutoHomeTime <= settings.AutoHomeDelay ? 0 : 1,
                            (_, _) => (state.AutoHomeTime - settings.AutoHomeDelay) / settings.AutoHomeDuration
                        };

                        if (t < 0) return false;
                        if (t == 0) return true;
                        if (t >= 1 && Math.Abs(context.Value - settings.AutoHomeTargetValue) < 0.00001)
                        {
                            context.Value = settings.AutoHomeTargetValue;
                            return true;
                        }

                        if (!double.IsFinite(state.AutoHomeStartValue))
                            state.AutoHomeStartValue = double.IsFinite(context.LastValue) ? context.LastValue : axis.DefaultValue;

                        t = MathUtils.Clamp01(t);
                        context.Value = MathUtils.Clamp01(MathUtils.Lerp(state.AutoHomeStartValue, settings.AutoHomeTargetValue, t * t * (3 - 2 * t)));
                        return true;
                    }

                    context.IsAutoHoming = UpdateAutoHomeInternal();
                }

                void UpdateSmartLimit()
                {
                    bool UpdateSmartLimitInternal()
                    {
                        if (settings.SmartLimitInputAxis == null)
                            return false;
                        if (!double.IsFinite(context.Value))
                            return false;
                        if (settings.SmartLimitPoints == null || settings.SmartLimitPoints.Count == 0)
                            return false;

                        var x = AxisStates[settings.SmartLimitInputAxis].Value * 100;
                        if (!double.IsFinite(x))
                            return false;

                        var factor = Interpolation.Linear(settings.SmartLimitPoints, x) / 100;

                        context.Value = settings.SmartLimitMode switch
                        {
                            SmartLimitMode.Value => MathUtils.Clamp01(MathUtils.Lerp(settings.SmartLimitTargetValue, context.Value, factor)),
                            SmartLimitMode.Speed when double.IsFinite(context.LastValue) => MathUtils.Clamp01(MathUtils.Lerp(context.LastValue, context.Value, Math.Pow(factor, 4))),
                            _ => context.Value
                        };

                        return factor < 1;
                    }

                    context.IsSmartLimited = UpdateSmartLimitInternal();
                }

                void SpeedLimit()
                {
                    bool SpeedLimitInternal()
                    {
                        if (!settings.SpeedLimitEnabled)
                            return false;

                        var step = context.Value - context.LastValue;
                        if (!double.IsFinite(step))
                            return false;

                        var speed = step / deltaTime;
                        var maxSpeed = settings.SpeedLimitUnitsPerSecond;
                        if (Math.Abs(speed) < maxSpeed)
                            return false;

                        context.Value = MathUtils.Clamp01(context.LastValue + maxSpeed * deltaTime * Math.Sign(speed));
                        return true;
                    }

                    context.IsSpeedLimited = SpeedLimitInternal();
                }
            }
        }

        void UpdateUi()
        {
            uiUpdateTime += deltaTime;
            if (uiUpdateTime < uiUpdateInterval)
                return;

            uiUpdateTime = 0;
            Execute.OnUIThread(() =>
            {
                if (ValuesContentVisible)
                    foreach (var axis in DeviceAxis.All)
                        AxisStates[axis].NotifyValueChanged();

                NotifyOfPropertyChange(nameof(IsSyncing));
                NotifyOfPropertyChange(nameof(SyncProgress));
                NotifyOfPropertyChange(nameof(MediaPosition));
            });
        }

        void UpdateMediaLoop()
        {
            mediaLoopUpdateTime += deltaTime;
            if (mediaLoopUpdateTime < mediaLoopUpdateInterval)
                return;

            mediaLoopUpdateTime = 0;
            if (MediaLoopSegment.TryGetPositions(out var startPosition, out var endPosition))
                if (MediaPosition >= endPosition)
                    SeekMediaToTime(startPosition);
        }
    }

    #region Events
    public void Handle(MediaPathChangedMessage message)
    {
        var builder = new MediaResourceInfoBuilder(message.Path);
        builder.WithModifiers(MediaPathModifiers);
        builder.WithContext(message.Context);

        var resource = builder.Build();
        if (resource == null)
        {
            Logger.Info("Received {0} [Path: \"{1}\"]", nameof(MediaPathChangedMessage), message?.Path);
        }
        else if (!resource.IsModified)
        {
            Logger.Info("Received {0} [Source: \"{1}\", Name: \"{2}\", Path: \"{3}\", Type: \"{4}\"]",
                nameof(MediaPathChangedMessage), resource?.Source, resource?.Name, resource?.OriginalPath, resource?.PathType);
        }
        else
        {
            Logger.Info("Received {0} [Source: \"{1}\", Name: \"{2}\", OriginalPath: \"{3}\", ModifiedPath: \"{4}\", Type: \"{5}\"]",
                nameof(MediaPathChangedMessage), resource?.Source, resource?.Name, resource?.OriginalPath, resource?.ModifiedPath, resource?.PathType);
        }

        if (MediaResource == resource)
            return;

        // PotPlayer 轮询偶尔会返回带乱码尾巴的路径（例如 "xxx.mp4\ufffdZ\ufffd\ufffd"），
        // 其实还是同一个视频。不识别的话这里会被当成"换了视频"，
        // 视频脚本区跟着反复重载/闪烁（预设也可能被误判），所以要挡掉。
        if (resource != null && MediaResource != null && IsSameMediaPath(resource.Path, MediaResource.Path))
        {
            Logger.Debug("忽略几乎相同的媒体路径变化 [\"{0}\" ≈ \"{1}\"]", resource.Path, MediaResource.Path);
            return;
        }

        MediaResource = resource;
        if (SyncSettings.SyncOnMediaResourceChanged)
            ResetSync(true);

        SetSyncBypass(true);
        ResetAxes(null);

        // 换视频时要不要把该视频的脚本加载进视频脚本区：
        //   * 预设自己切过去的同名视频 -> 跳过（预设正在驱动设备，避免两个区互相干扰）
        //   * 用户自己打开的视频       -> 照常加载（要能找到自己的脚本）
        var isOverrideMedia = IsOverrideActive
                           && !string.IsNullOrEmpty(OverrideMediaPath)
                           && string.Equals(message.Path, OverrideMediaPath, StringComparison.OrdinalIgnoreCase);
        if (message.ReloadScripts && !isOverrideMedia)
            ReloadAxes(null);
        else if (message.ReloadScripts)
            Logger.Info("预设正在播放且这是预设切过去的视频，跳过视频脚本区的脚本加载 [Path: \"{0}\"]", message.Path);

        if (MediaResource == null)
            InvalidateMediaState();

        InvalidateAxisState(null);
        SetSyncBypass(false);
    }

    /// <summary>清掉媒体路径里的乱码与非法字符，用于判断两次通知是不是同一个视频。</summary>
    private static string CleanMediaPath(string path)
        => path == null ? null : new string(path.Where(c => !char.IsControl(c) && c != '\uFFFD' && !Path.GetInvalidPathChars().Contains(c)).ToArray()).Trim();

    /// <summary>
    /// 两次媒体路径通知是否其实是同一个视频：整串相同，或者只差一截很短的乱码尾巴
    /// （PotPlayer 的轮询偶尔会在文件名后面粘上几个乱码字符）。
    /// </summary>
    private static bool IsSameMediaPath(string left, string right)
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

    public void Handle(MediaPlayingChangedMessage message)
    {
        if (IsPlaying == message.IsPlaying)
            return;

        Logger.Info("Received {0} [IsPlaying: {1}]", nameof(MediaPlayingChangedMessage), message.IsPlaying);

        if (SyncSettings.SyncOnMediaPlayPause)
            ResetSync();

        IsPlaying = message.IsPlaying;
    }

    public void Handle(MediaDurationChangedMessage message)
    {
        var newDuration = message.Duration.TotalSeconds;
        if (MediaDuration != newDuration)
        {
            Logger.Info("Received {0} [Duration: {1}]", nameof(MediaDurationChangedMessage), message.Duration.ToString());
            MediaDuration = newDuration;
        }

        ScheduleAutoSkipToScriptStart();
    }

    public void Handle(MediaSpeedChangedMessage message)
    {
        if (PlaybackSpeed == message.Speed)
            return;

        Logger.Info("Received {0} [Speed: {1}]", nameof(MediaSpeedChangedMessage), message.Speed);
        PlaybackSpeed = message.Speed;
    }

    public void Handle(MediaPositionChangedMessage message)
    {
        void UpdateCurrentPosition(double newPosition)
        {
            foreach (var (_, state) in AxisStates)
                state.BeginUpdate();

            SetMediaPositionInternal(newPosition);

            foreach (var (_, state) in AxisStates)
                state.EndUpdate();
        }

        var newPosition = message.Position.TotalSeconds;
        Logger.Trace("Received {0} [Position: {1}]", nameof(MediaPositionChangedMessage), message.Position.ToString());

        if (!double.IsFinite(MediaPosition))
        {
            ResetSync();
            UpdateCurrentPosition(newPosition);
            return;
        }

        var error = double.IsFinite(_internalMediaPosition) ? newPosition - _internalMediaPosition : 0;
        var wasSeek = Math.Abs(error) > 1.0 || message.ForceSeek;
        if (wasSeek)
        {
            Logger.Debug("Detected seek: {0}", error);
            if (SyncSettings.SyncOnSeek)
                ResetSync();

            if (newPosition <= MediaLoopSegment.StartPosition - 1 || newPosition >= MediaLoopSegment.EndPosition + 1)
                ClearMediaLoop();
            UpdateCurrentPosition(newPosition);
        }
        else
        {
            _internalMediaPosition += 0.33 * (newPosition - _internalMediaPosition);
        }
    }

    public void Handle(MediaResetMessage message)
    {
        Logger.Debug("Received {0}", nameof(MediaResetMessage));
        if (MediaResource == null)
            return;

        if (SyncSettings.SyncOnMediaResourceChanged)
            ResetSync(true);

        SetSyncBypass(true);
        ResetAxes(null);
        InvalidateMediaState();
        InvalidateAxisState(null);
        SetSyncBypass(false);
    }

    public void Handle(SettingsMessage message)
    {
        if (message.Action == SettingsAction.Saving)
        {
            if (!message.Settings.EnsureContainsObjects("Script")
             || !message.Settings.TryGetObject(out var settings, "Script"))
                return;

            settings.MergeAll(JObject.FromObject(this));
        }
        else if (message.Action == SettingsAction.Loading)
        {
            if (!message.Settings.TryGetObject(out var settings, "Script"))
                return;

            if (settings.TryGetValue(nameof(AxisSettings), out var axisSettingsToken))
            {
                foreach (var property in axisSettingsToken.Children<JProperty>())
                {
                    if (!DeviceAxis.TryParse(property.Name, out var axis))
                        continue;

                    property.Value.Populate(AxisSettings[axis]);
                }
            }

            if (settings.TryGetValue<List<IMediaPathModifier>>(nameof(MediaPathModifiers), new JsonSerializerSettings() { TypeNameHandling = TypeNameHandling.Objects }, out var mediaPathModifiers))
                MediaPathModifiers.SetFrom(mediaPathModifiers);

            if (settings.TryGetValue<double>(nameof(GlobalOffset), out var globalOffset)) GlobalOffset = globalOffset;
            if (settings.TryGetValue<bool>(nameof(ValuesContentVisible), out var valuesContentVisible)) ValuesContentVisible = valuesContentVisible;
            if (settings.TryGetValue<bool>(nameof(MediaContentVisible), out var mediaContentVisible)) MediaContentVisible = mediaContentVisible;
            if (settings.TryGetValue<bool>(nameof(AxisContentVisible), out var axisContentVisible)) AxisContentVisible = axisContentVisible;
            if (settings.TryGetValue<int>(nameof(HeatmapBucketCount), out var heatmapBucketCount)) HeatmapBucketCount = heatmapBucketCount;
            if (settings.TryGetValue<bool>(nameof(HeatmapEnablePreview), out var heatmapEnablePreview)) HeatmapEnablePreview = heatmapEnablePreview;
            if (settings.TryGetValue<bool>(nameof(HeatmapCombineHeat), out var heatmapCombineHeat)) HeatmapCombineHeat = heatmapCombineHeat;
            if (settings.TryGetValue<bool>(nameof(HeatmapInvertY), out var heatmapInvertY)) HeatmapInvertY = heatmapInvertY;
            if (settings.TryGetValue<bool>(nameof(HeatmapShowRange), out var heatmapShowRange)) HeatmapShowRange = heatmapShowRange;
            if (settings.TryGetValue<bool>(nameof(AutoSkipToScriptStartEnabled), out var autoSkipToScriptStartEnabled)) AutoSkipToScriptStartEnabled = autoSkipToScriptStartEnabled;
            if (settings.TryGetValue<double>(nameof(AutoSkipToScriptStartOffset), out var autoSkipToScriptStartOffset)) AutoSkipToScriptStartOffset = autoSkipToScriptStartOffset;

            if (settings.TryGetValue(nameof(SyncSettings), out var syncSettingsToken)) syncSettingsToken.Populate(SyncSettings);
        }
    }

    public void Handle(SyncRequestMessage message)
    {
        Logger.Debug("Received {0}", nameof(SyncRequestMessage));
        ResetSync(true, message.Axes);
    }

    public void Handle(ReloadScriptsRequestMessage message)
    {
        Logger.Debug("Received {0}", nameof(ReloadScriptsRequestMessage));
        ReloadAxes(message.Axes);
    }

    public void Handle(ChangeScriptMessage message)
    {
        if (message.Scripts == null || message.Scripts.Count == 0)
            return;

        Logger.Info("Received {name:l} [Axes: {list}]", nameof(ChangeScriptMessage), message.Scripts.Keys);
        SetScripts(message.Scripts);
    }
    #endregion

    #region Common

    private void InvalidateAxisState(params DeviceAxis[] axes) => InvalidateAxisState(axes?.AsEnumerable());
    private void InvalidateAxisState(IEnumerable<DeviceAxis> axes = null)
    {
        axes ??= DeviceAxis.All;
        if (!axes.Any())
            return;

        Logger.Debug("Invalidating axes [Axes: {list}]", axes);
        foreach (var axis in axes)
        {
            var state = AxisStates[axis];
            using (state.BeginUpdateScope())
                state.Index = AxisState.InvalidIndex;
        }
    }

    private double GetAxisPosition(DeviceAxis axis)
    {
        if (IsOverrideActive)
        {
            // 「实时值」模式：插件直接给各轴的当前值（例如 Ayva 随机行程插件实时生成动作），
            // 此时不再按覆盖时间轴取关键帧。限位 / 限速 / 软启动 / 归位等轴设置照旧生效。
            if (_overrideLiveValues != null && _overrideLiveValues.TryGetValue(axis, out var liveValue))
                return Math.Clamp(liveValue, 0, 1);

            return _overridePosition - AxisSettings[axis].Offset;
        }

        return MediaPosition - GlobalOffset - AxisSettings[axis].Offset;
    }

    /// <summary>
    /// 实时值模式下给每个轴准备的"常量脚本"缓存。
    /// 轴管线是靠关键帧算值的，实时值模式下没有关键帧就会被当作"该轴没有脚本"而完全不更新，
    /// 所以这里为实时值造一个两点（起点/终点同值）的关键帧集合，值一变就重建。
    /// </summary>
    private readonly Dictionary<DeviceAxis, (double Value, KeyframeCollection Keyframes)> _overrideLiveKeyframes = [];

    /// <summary>当前该轴实际生效的关键帧：覆盖模式用覆盖脚本，否则用媒体源加载的脚本。</summary>
    private KeyframeCollection GetActiveKeyframes(DeviceAxis axis)
    {
        if (IsOverrideActive && _overrideLiveValues != null)
        {
            if (!_overrideLiveValues.TryGetValue(axis, out var liveValue))
                return null;

            var clamped = Math.Clamp(liveValue, 0, 1);
            if (_overrideLiveKeyframes.TryGetValue(axis, out var cached) && Math.Abs(cached.Value - clamped) < 1e-6)
                return cached.Keyframes;

            var keyframes = new KeyframeCollection(2);
            keyframes.Add(0, clamped);
            keyframes.Add(1e6, clamped);
            _overrideLiveKeyframes[axis] = (clamped, keyframes);
            return keyframes;
        }

        if (IsOverrideActive)
            return _overrideScripts.TryGetValue(axis, out var overrideScript) ? overrideScript?.Keyframes : null;

        return AxisKeyframes.TryGetValue(axis, out var axisKeyframes) ? axisKeyframes : null;
    }
    public double GetValue(DeviceAxis axis) => MathUtils.Clamp01(AxisStates[axis].Value);

    public void BeginEventPolling(object context)
    {
        foreach (var (_, state) in AxisStates)
            state.BroadcastEvent.RegisterContext(context);
    }

    public void EndEventPolling(object context)
    {
        foreach (var (_, state) in AxisStates)
            state.BroadcastEvent.UnregisterContext(context);
    }

    public (DeviceAxis, DeviceAxisValueEvent) WaitForEventAny(IReadOnlyList<DeviceAxis> axes, object context, CancellationToken cancellationToken)
    {
        axes ??= DeviceAxis.All;
        var (index, axisEvent) = BroadcastEvent<DeviceAxisValueEvent>.WaitAny(axes.Select(a => AxisStates[a].BroadcastEvent).ToArray(), context, cancellationToken);
        return (axes[index], axisEvent);
    }

    public async ValueTask<(DeviceAxis, DeviceAxisValueEvent)> WaitForEventAnyAsync(IReadOnlyList<DeviceAxis> axes, object context, CancellationToken cancellationToken)
    {
        axes ??= DeviceAxis.All;
        var (index, axisEvent) = await BroadcastEvent<DeviceAxisValueEvent>.WaitAnyAsync(axes.Select(a => AxisStates[a].BroadcastEvent).ToArray(), context, cancellationToken);
        return (axes[index], axisEvent);
    }

    public (bool, DeviceAxisValueEvent) WaitForEvent(DeviceAxis axis, object context, CancellationToken cancellationToken)
        => AxisStates[axis].BroadcastEvent.WaitOne(context, cancellationToken);

    public async ValueTask<(bool, DeviceAxisValueEvent)> WaitForEventAsync(DeviceAxis axis, object context, CancellationToken cancellationToken)
        => await AxisStates[axis].BroadcastEvent.WaitOneAsync(context, cancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double GetSyncProgress(double time, double duration) => MathUtils.Clamp01(Math.Pow(2, -10 * MathUtils.Clamp01(time / duration)));

    private void ResetSync(bool isSyncing = true, params DeviceAxis[] axes) => ResetSync(isSyncing, axes?.AsEnumerable());
    private void ResetSync(bool isSyncing = true, IEnumerable<DeviceAxis> axes = null)
    {
        axes ??= DeviceAxis.All;
        if (!axes.Any())
            return;

        Logger.Debug("Resetting sync [Axes: {list}]", axes);

        foreach (var axis in axes)
        {
            var state = AxisStates[axis];
            using (state.BeginUpdateScope())
                ResetSyncNoLock(state, isSyncing);
        }

        NotifyOfPropertyChange(nameof(IsSyncing));
        NotifyOfPropertyChange(nameof(SyncProgress));
    }

    private bool _syncBypass;
    private void SetSyncBypass(bool value) => _syncBypass = value;

    private void ResetSyncNoLock(AxisState state, bool isSyncing = true)
    {
        if (_syncBypass)
            return;

        state.SyncTime = isSyncing ? SyncSettings.Duration : 0;
    }
    #endregion

    #region UI Common
    [SuppressPropertyChangedWarnings]
    public void OnOffsetValueChanged(object sender, EventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;

        if (element.DataContext is KeyValuePair<DeviceAxis, AxisModel> pair)
        {
            var (axis, _) = pair;
            ResetSync(true, axis);
        }
        else
        {
            ResetSync();
        }
    }
    #endregion

    #region Script
    private void UpdateLinkedScriptsTo(DeviceAxis axis) => UpdateLinkScriptFor(DeviceAxis.All.Where(a => a != axis && AxisSettings[a].LinkAxis == axis));
    private void UpdateLinkScriptFor(IEnumerable<DeviceAxis> axes = null)
    {
        axes ??= DeviceAxis.All;
        if (!axes.Any())
            return;

        Logger.Debug("Trying to link axes [Axes: {list}]", axes);
        foreach (var axis in axes)
        {
            var model = AxisModels[axis];
            if (model.Settings.LinkAxisHasPriority || model.Script == null || model.Script is LinkedScriptResource)
            {
                if (model.Settings.LinkAxis == null)
                {
                    ResetAxes(axis);
                }
                else
                {
                    Logger.Debug("Linked {0} to {1}", axis, model.Settings.LinkAxis);
                    SetScript(axis, ScriptResource.LinkTo(AxisModels[model.Settings.LinkAxis].Script));
                }
            }
        }
    }

    private void ResetAxes(params DeviceAxis[] axes) => ResetAxes(axes?.AsEnumerable());
    private void ResetAxes(IEnumerable<DeviceAxis> axes = null)
    {
        axes ??= DeviceAxis.All;
        if (!axes.Any())
            return;

        Logger.Debug("Resetting axes [Axes: {list}]", axes);
        foreach (var axis in axes)
            SetScript(axis, null);
    }

    private void SetScripts(IEnumerable<KeyValuePair<DeviceAxis, IScriptResource>> resources)
    {
        foreach(var (axis, resource) in resources)
            SetScript(axis, resource);
    }

    private void SetScript(DeviceAxis axis, IScriptResource script)
    {
        var model = AxisModels[axis];
        var settings = AxisSettings[axis];
        if (settings.LockScript && model.Script != null)
        {
            Logger.Debug("Ignoring {0} script [Name: \"{1}\", Source: \"{2}\"] because it is locked to [Name: \"{3}\", Source: \"{4}\"]",
                axis, script?.Name, script?.Source, model.Script?.Name, model.Script?.Source);
            return;
        }

        if (model.Script == null && script == null)
            return;
        if (model.Script == script)
            return;

        var state = AxisStates[axis];
        using(state.BeginUpdateScope())
        {
            if (SyncSettings.SyncOnScriptResourceChanged)
                ResetSyncNoLock(state, true);
            state.Index = AxisState.InvalidIndex;
            model.Script = script;
        }

        if (script != null)
            Logger.Info("Set {0} script to [Name: \"{1}\", Source: \"{2}\"]", axis, script.Name, script.Source);
        else
            Logger.Debug("Reset {0} script", axis);

        _eventAggregator.Publish(new ScriptChangedMessage(axis, script));

        UpdateLinkedScriptsTo(axis);
    }

    private void SetScriptFromReader(ScriptReaderResult result, DeviceAxis desiredAxis)
    {
        if (!result.IsSuccess)
            return;

        if (result.IsMultiAxis)
            SetScripts(result.Resources);
        else
            SetScript(desiredAxis, result.Resource);
    }

    private void ReloadAxes(params DeviceAxis[] axes) => ReloadAxes(axes?.AsEnumerable());
    private void ReloadAxes(IEnumerable<DeviceAxis> axes = null)
    {
        axes ??= DeviceAxis.All;
        if (!axes.Any())
            return;

        ResetSync(true, axes);

        Logger.Debug("Reloading axes [Axes: {list}]", axes);
        var axesWithLinkPriority = axes.Where(a => AxisSettings[a].LinkAxisHasPriority);
        var axesWithoutLinkPriority = axes.Where(a => !AxisSettings[a].LinkAxisHasPriority);

        ScriptRepositoryManager.BeginSearchForScripts(MediaResource, axesWithoutLinkPriority, scripts =>
            {
                UpdateLinkScriptFor(axesWithoutLinkPriority.Except(scripts.Keys));
                foreach (var (axis, resource) in scripts)
                    SetScript(axis, resource);

                UpdateLinkScriptFor(axesWithLinkPriority);
            }, _cancellationSource.Token);
    }

    private void SkipGap(double minimumSkip = 0, params DeviceAxis[] axes) => SkipGap(axes?.AsEnumerable(), minimumSkip);
    private void SkipGap(IEnumerable<DeviceAxis> axes = null, double minimumSkip = 0)
    {
        double? GetSkipPosition(DeviceAxis axis)
        {
            var keyframes = AxisKeyframes[axis];
            if (keyframes == null)
                return null;

            var state = AxisStates[axis];
            var startIndex = state.InsideScript ? state.Index : 0;
            var skipIndex = keyframes.SkipGap(startIndex);
            if (skipIndex == startIndex && state.InsideScript)
                return null;

            if (!keyframes.ValidateIndex(skipIndex))
                return null;

            return keyframes[skipIndex].Position;
        }

        axes ??= DeviceAxis.All;
        if (!axes.Any())
            return;

        var maybeSkipPosition = AxisKeyframes.Keys.Select(GetSkipPosition).MinBy(x => x ?? double.PositiveInfinity);
        var currentPosition = MediaPosition;
        if (maybeSkipPosition is not double skipPosition || currentPosition >= skipPosition || (skipPosition - currentPosition) <= minimumSkip)
            return;

        SeekMediaToTime(skipPosition);
    }
    #endregion

    #region Script Override

    // IScriptOverrideController：用另一套脚本 + 另一根时间轴驱动设备。
    // 关键点：全程不碰 MediaPosition / MediaDuration / AxisModels[].Script，
    // 所以 Script 面板里的时间轴、进度、heatmap、脚本名始终是视频那一套；
    // 停止后设备自动回到原脚本，不需要任何保存/恢复动作。

    public void StartOverride(IReadOnlyDictionary<DeviceAxis, IScriptResource> scripts, double startPosition)
    {
        if (scripts == null || scripts.Count == 0)
            return;

        _overrideScripts.Clear();
        foreach (var (axis, script) in scripts)
        {
            if (axis != null && script?.Keyframes is { Count: > 0 })
                _overrideScripts[axis] = script;
        }

        if (_overrideScripts.Count == 0)
        {
            Logger.Warn("Script override ignored because no script contains keyframes");
            return;
        }

        _overrideDuration = _overrideScripts.Values.Max(s => s.Keyframes[^1].Position);
        _overridePosition = Math.Clamp(startPosition, 0, Math.Max(0, _overrideDuration));
        _overridePaused = false;
        IsOverrideActive = true;

        Logger.Info("Script override started [Axes: {list}, Duration: {0:F2}s, Position: {1:F2}s]",
            _overrideScripts.Keys, _overrideDuration, _overridePosition);

        SetSyncBypass(true);
        InvalidateAxisState(null);
        ResetSync(true, null);
        SetSyncBypass(false);
    }

    /// <summary>判断当前实时值覆盖是否仍指向指定帧字典（用于 AI 编排引擎检测是否被其他覆盖源接管）。</summary>
    internal bool IsLiveOverrideReference(IReadOnlyDictionary<DeviceAxis, double> reference)
        => IsOverrideActive && reference != null && ReferenceEquals(_overrideLiveValues, reference);

    /// <summary>
    /// 「实时值」模式：插件直接提供各轴的当前值（例如 Ayva 随机行程插件实时生成动作）。
    /// 传 null 关闭该模式。非 null 时即视为覆盖已激活，轴的限位 / 限速 / 软启动等设置照旧生效。
    /// </summary>
    public void SetOverrideLiveValues(IReadOnlyDictionary<DeviceAxis, double> values)
    {
        if (values == null)
        {
            var wasLive = _overrideLiveValues != null;
            _overrideLiveValues = null;
            _overrideLiveKeyframes.Clear();
            if (wasLive && _overrideScripts.Count == 0)
                StopOverride();

            return;
        }

        _overrideLiveValues = values;
        if (IsOverrideActive)
            return;

        _overrideScripts.Clear();
        _overrideDuration = 0;
        _overridePosition = 0;
        _overridePaused = false;
        IsOverrideActive = true;
        Logger.Info("Script override started in live-value mode");
    }

    public void StopOverride()
    {        if (!IsOverrideActive)
            return;

        Logger.Info("Script override stopped");

        IsOverrideActive = false;
        _overrideScripts.Clear();
        _overrideDuration = 0;
        _overridePosition = 0;
        _overridePaused = false;
        _overrideLiveValues = null;
        _overrideLiveKeyframes.Clear();

        SetSyncBypass(true);
        InvalidateAxisState(null);
        ResetSync(true, null);
        SetSyncBypass(false);
    }

    public void SeekOverride(double position)
    {
        if (!IsOverrideActive)
            return;

        _overridePosition = Math.Clamp(position, 0, Math.Max(0, _overrideDuration));

        SetSyncBypass(true);
        InvalidateAxisState(null);
        SetSyncBypass(false);
    }

    public void SetOverridePaused(bool paused)
    {
        if (!IsOverrideActive || _overridePaused == paused)
            return;

        _overridePaused = paused;
        Logger.Info("Script override {0}", paused ? "paused" : "resumed");
    }

    #endregion

    #region Media
    public void OnOpenMediaLocation()
    {
        if (MediaResource == null)
            return;

        if (MediaResource.IsUrl)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = MediaResource.Path,
                UseShellExecute = true
            });
        }
        else
        {
            var directory = Path.GetDirectoryName(MediaResource.Path);
            if (Directory.Exists(directory))
                Process.Start("explorer.exe", directory);
        }
    }

    public void OnPlayPauseClick()
    {
        _eventAggregator.Publish(new MediaPlayPauseMessage(!IsPlaying));
    }

    public void OnSeekRequest(object sender, SeekRequestEventArgs e) => SeekMediaToTime(e.Position.TotalSeconds);

    private void InvalidateMediaState()
    {
        Logger.Debug("Invalidating media state");

        IsPlaying = false;
        MediaResource = null;
        MediaDuration = double.NaN;
        PlaybackSpeed = 1;
        SetMediaPositionInternal(double.NaN);
        ClearMediaLoop();
    }

    private void SetMediaPositionInternal(double position)
    {
        MediaPosition = position;
        _internalMediaPosition = position;

        NotifyOfPropertyChange(nameof(MediaPosition));
    }

    private void SeekMediaToPercent(double percent)
    {
        if (!double.IsFinite(MediaDuration) || !double.IsFinite(percent))
            return;

        _eventAggregator.Publish(new MediaSeekMessage(TimeSpan.FromSeconds(MediaDuration * MathUtils.Clamp01(percent))));
    }

    private void SeekMediaToTime(double time)
    {
        if (!double.IsFinite(MediaDuration) || !double.IsFinite(time))
            return;

        _eventAggregator.Publish(new MediaSeekMessage(TimeSpan.FromSeconds(Math.Clamp(time, 0, MediaDuration))));
    }

    private Task _autoSkipToScriptStartTask = Task.CompletedTask;
    private void ScheduleAutoSkipToScriptStart()
    {
        if (!AutoSkipToScriptStartEnabled)
            return;

        if (!_autoSkipToScriptStartTask.IsCompleted)
            return;

        var token = _cancellationSource?.Token;
        if (token == null)
            return;

        _autoSkipToScriptStartTask = Task.Run(async () =>
        {
            await Task.Delay(1000, token.Value);
            SeekMediaToScriptStart(AutoSkipToScriptStartOffset, onlyWhenBefore: true);
        });
    }

    private void SeekMediaToScriptStart(double offset, bool onlyWhenBefore)
    {
        if (!double.IsFinite(MediaDuration) || !double.IsFinite(offset))
            return;

        var startPosition = AxisKeyframes.Select(x => x.Value)
                                         .NotNull()
                                         .Select(ks => ks.TryGet(ks.SkipGap(index: 0), out var k) ? k.Position : default(double?))
                                         .FirstOrDefault();
        if (startPosition == null)
            return;

        var targetMediaTime = Math.Max(Math.Min(startPosition.Value, MediaDuration) + offset, 0);
        if (onlyWhenBefore && targetMediaTime <= MediaPosition)
            return;

        Logger.Info("Skipping to script start at {0}s", targetMediaTime);
        SeekMediaToTime(targetMediaTime);
    }

    public void ClearMediaLoop() => MediaLoopSegment.Clear();
    public void SetMediaLoopStart(double position)
    {
        MediaLoopSegment.StartPosition = position;
        if (MediaLoopSegment.IsValid)
            SeekMediaToTime(MediaLoopSegment.StartPosition.Value);
    }

    public void SetMediaLoopEnd(double position)
    {
        MediaLoopSegment.EndPosition = position;
        if (MediaLoopSegment.IsValid)
            SeekMediaToTime(MediaLoopSegment.StartPosition.Value);
    }

    public void SetMediaLoop(double startPosition, double endPosition)
    {
        ClearMediaLoop();
        SetMediaLoopStart(startPosition);
        SetMediaLoopEnd(endPosition);
    }

    public void SetMediaLoopStartFromMediaPosition() => SetMediaLoopStart(MediaPosition);
    public void SetMediaLoopEndFromMediaPosition() => SetMediaLoopEnd(MediaPosition);
    public void SetMediaLoopFromCurrentChapter()
    {
        var (_, chapters) = AxisChapters.FirstOrDefault(x => x.Value != null);
        if (chapters == null)
            return;

        if (!chapters.TryFindIntersecting(MediaPosition, 1, out var chapter))
            return;

        SetMediaLoop(chapter.StartPosition, chapter.EndPosition);
    }
    #endregion

    #region AxisSettings
    [SuppressPropertyChangedWarnings]
    public void OnAxisSettingsPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (sender is not AxisSettings settings)
            return;

        switch (e.PropertyName)
        {
            case nameof(ViewModels.AxisSettings.UpdateMotionProviderWhenPaused):
            case nameof(ViewModels.AxisSettings.UpdateMotionProviderWithoutScript):
            case nameof(ViewModels.AxisSettings.MotionProviderFillGaps):
            case nameof(ViewModels.AxisSettings.BypassScript):
            case nameof(ViewModels.AxisSettings.BypassMotionProvider):
            case nameof(ViewModels.AxisSettings.BypassTransition):
            case nameof(ViewModels.AxisSettings.AutoHomeEnabled):
            case nameof(ViewModels.AxisSettings.AutoHomeTargetValue):
                var (axis, _) = AxisSettings.FirstOrDefault(x => x.Value == settings);
                if (axis != null)
                    ResetSync(true, axis);
                break;
        }
    }

    public void OnAxisDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, model) = pair;
        var drop = e.Data.GetData(DataFormats.FileDrop);
        if (drop is not IEnumerable<string> paths)
            return;

        var path = paths.FirstOrDefault(p => Path.GetExtension(p) == ".funscript");
        if (path == null)
            return;

        SetScriptFromReader(FunscriptReader.Default.FromPath(path), axis);
    }

    public void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.Link;
    }

    public void OnAxisOpenFolder(DeviceAxis axis)
    {
        var model = AxisModels[axis];
        if (model.Script == null)
            return;

        var source = model.Script.Source;
        var path = Path.GetDirectoryName(source);
        if (!Directory.Exists(path))
            return;

        Process.Start("explorer.exe", path);
    }

    public void OnAxisLoad(DeviceAxis axis)
    {
        var dialog = new OpenFileDialog()
        {
            CheckFileExists = true,
            CheckPathExists = true,
            Filter = "Funscript files (*.funscript)|*.funscript"
        };

        if (dialog.ShowDialog() != true)
            return;

        SetScriptFromReader(FunscriptReader.Default.FromPath(dialog.FileName), axis);
    }

    public void OnAxisClear(DeviceAxis axis) => ResetAxes(axis);
    public void OnAxisReload(DeviceAxis axis) => ReloadAxes(axis);

    public void OnAxisToggleLock(DeviceAxis axis)
    {
        var settings = AxisSettings[axis];
        settings.LockScript = !settings.LockScript;
    }

    public void SetAxisTransition(DeviceAxis axis, double value, double duration, bool offset = false)
    {
        if (axis == null)
            return;

        var state = AxisStates[axis];
        using (state.BeginUpdateScope())
        {
            var transition = state.ExternalTransition;
            if (offset && transition.IsInitialized && !transition.IsFinished)
            {
                transition.Append(value, duration);
            }
            else
            {
                var fromValue = double.IsFinite(state.Value) ? state.Value : axis.DefaultValue;
                var toValue = MathUtils.Clamp01(offset ? fromValue + value : value);
                transition.Set(fromValue, toValue, duration);
            }
        }
    }

    [SuppressPropertyChangedWarnings]
    public void OnLinkAxisPriorityChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, _) = pair;
        ReloadAxes(axis);
    }

    [SuppressPropertyChangedWarnings]
    public void OnSelectedLinkAxisChanged(object sender, SelectionChangedEventArgs e)
    {
        bool IsCircularLink(DeviceAxis from, DeviceAxis to)
        {
            var current = from;
            while (current != null)
            {
                if (current == to)
                {
                    Logger.Info("Found circular link [From: {0}, To: {1}]", from, to);
                    return true;
                }

                current = AxisSettings[current].LinkAxis;
            }

            return false;
        }

        if (sender is not FrameworkElement element || element.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, model) = pair;
        if (e.AddedItems.TryGet<DeviceAxis>(0, out var added) && IsCircularLink(added, axis))
            model.Settings.LinkAxis = e.RemovedItems.TryGet<DeviceAxis>(0, out var removed) ? removed : null;

        ReloadAxes(axis);
    }

    [SuppressPropertyChangedWarnings]
    public void OnSelectedSmartLimitInputAxisChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, model) = pair;
        if (e.AddedItems.TryGet<DeviceAxis>(0, out var added) && axis == added)
            model.Settings.SmartLimitInputAxis = e.RemovedItems.TryGet<DeviceAxis>(0, out var removed) ? removed : null;

        ResetSync(true, axis);
    }

    [SuppressPropertyChangedWarnings]
    public void OnUpdateMotionProviderWithAxisChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, model) = pair;
        if (e.AddedItems.TryGet<DeviceAxis>(0, out var added) && axis == added)
            model.Settings.UpdateMotionProviderWithAxis = e.RemovedItems.TryGet<DeviceAxis>(0, out var removed) ? removed : null;

        ResetSync(true, axis);
    }

    [SuppressPropertyChangedWarnings]
    public void OnPreviewSelectedMotionProviderChanged(SelectionChangedEventArgs e)
    {
        if (e.Source is not FrameworkElement element || element.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, _) = pair;
        ResetSync(true, axis);
    }

    [SuppressPropertyChangedWarnings]
    public void OnScriptScaleSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, _) = pair;
        ResetSync(true, axis);
    }

    public void OnBypassEnableAll(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, _) = pair;
        var settings = AxisSettings[axis];
        settings.BypassScript = true;
        settings.BypassMotionProvider = true;
        settings.BypassTransition = true;
    }

    public void OnBypassDisableAll(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, _) = pair;
        var settings = AxisSettings[axis];
        settings.BypassScript = false;
        settings.BypassMotionProvider = false;
        settings.BypassTransition = false;
    }

    [SuppressPropertyChangedWarnings]
    public void OnInvertScriptCheckedChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton button || button.DataContext is not KeyValuePair<DeviceAxis, AxisModel> pair)
            return;

        var (axis, _) = pair;
        var settings = AxisSettings[axis];

        ResetSync(true, axis);
        settings.InvertScript = button.IsChecked ?? false;
    }
    #endregion

    #region MediaResource
    public async void OnOpenScriptRepositoryManagerDialog(object sender, RoutedEventArgs e)
        => await DialogHelper.ShowAsync(new ScriptRepositoryManagerDialog(ScriptRepositoryManager), "RootDialog");

    public async void OnOpenMediaPathModifiersDialog(object sender, RoutedEventArgs e)
    {
        await DialogHelper.ShowAsync(new MediaPathModifiersDialog(MediaPathModifiers), "RootDialog");
        if (MediaResource != null)
            Handle(new MediaPathChangedMessage(MediaResource.OriginalPath));
    }

    public void OnMapCurrentMediaPathToFile(object sender, RoutedEventArgs e)
    {
        if (MediaResource?.IsUrl != true)
            return;

        var dialog = new OpenFileDialog()
        {
            CheckFileExists = true,
            CheckPathExists = true
        };

        if (dialog.ShowDialog() != true)
            return;

        MediaPathModifiers.Add(new FindReplaceMediaPathModifier()
        {
            Find = MediaResource.OriginalPath,
            Replace = dialog.FileName
        });

        Handle(new MediaPathChangedMessage(MediaResource.OriginalPath));
    }
    #endregion

    #region Shortcuts
    public void RegisterActions(IShortcutManager s)
    {
        void UpdateSettings(DeviceAxis axis, Action<AxisSettings> callback)
        {
            if (axis != null)
                callback(AxisSettings[axis]);
        }

        void UpdateAllSettings(Action<AxisSettings> callback)
        {
            foreach(var axis in DeviceAxis.All)
                UpdateSettings(axis, callback);
        }

        #region Media::PlayPause
        s.RegisterAction<bool>("Media::PlayPause::Set",
            s => s.WithLabel("播放"), play =>
            {
                if (play && !IsPlaying) OnPlayPauseClick();
                else if (!play && IsPlaying) OnPlayPauseClick();
            });

        s.RegisterAction("Media::PlayPause::Toggle", OnPlayPauseClick);
        #endregion

        #region Media::Path
        s.RegisterAction<string>("Media::Path::Set", s => s.WithLabel("媒体路径"), path => _eventAggregator.Publish(new MediaChangePathMessage(path)));
        #endregion

        #region Media::Speed
        s.RegisterAction<double>("Media::Speed::Offset",
            s => s.WithLabel("数值偏移").AsNumericUpDown(interval: 0.01, stringFormat: "{0:P0}"),
            offset => _eventAggregator.Publish(new MediaChangeSpeedMessage(CoerceMediaSpeed(PlaybackSpeed + offset))));
        s.RegisterAction<double>("Media::Speed::Set",
            s => s.WithLabel("数值").AsNumericUpDown(minimum: 0.01, interval: 0.01, stringFormat: "{0:P0}"),
            value => _eventAggregator.Publish(new MediaChangeSpeedMessage(CoerceMediaSpeed(value))));

        static double CoerceMediaSpeed(double speed)
        {
            if (Math.Abs(1 - speed) < 0.01)
                speed = 1;
            return Math.Max(0.01, speed);
        }
        #endregion

        #region Media::ScriptOffset
        s.RegisterAction<double>("Media::ScriptOffset::Offset",
            s => s.WithLabel("数值偏移").AsNumericUpDown(stringFormat: "{0:F2}s"), offset => GlobalOffset += offset);
        s.RegisterAction<double>("Media::ScriptOffset::Set",
            s => s.WithLabel("数值").AsNumericUpDown(stringFormat: "{0:F2}s"), value => GlobalOffset = value);
        #endregion

        #region Media::Position
        s.RegisterAction<double>("Media::Position::Time::Offset",
            s => s.WithLabel("数值偏移").AsNumericUpDown(stringFormat: "{0:F2}s"), offset => SeekMediaToTime(MediaPosition + offset));
        s.RegisterAction<double>("Media::Position::Time::Set",
            s => s.WithLabel("数值").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"), SeekMediaToTime);

        s.RegisterAction<double>("Media::Position::Percent::Offset",
            s => s.WithLabel("数值偏移").AsNumericUpDown(-1, 1, 0.01, stringFormat: "{0:P0}"),
            offset => SeekMediaToPercent(MediaPosition / MediaDuration + offset));
        s.RegisterAction<double>("Media::Position::Percent::Set",
            s => s.WithLabel("数值").AsNumericUpDown(0, 1, 0.01, "{0:P0}"), SeekMediaToPercent);

        s.RegisterAction<double>("Media::Position::SkipToScriptStart",
            s => s.WithLabel("偏移").AsNumericUpDown(stringFormat: "{0:F2}s"), offset => SeekMediaToScriptStart(offset, onlyWhenBefore: false));
        #endregion

        #region Media::Loop
        s.RegisterAction<double, double>("Media::Loop::Set::FromMediaPositionOffset",
            s => s.WithLabel("起始偏移").AsNumericUpDown(stringFormat: "{0:F2}s").WithDescription("当前媒体位置之前的秒数"),
            s => s.WithLabel("结束偏移").AsNumericUpDown(stringFormat: "{0:F2}s").WithDescription("当前媒体位置之后的秒数"),
            (startOffset, endOffset) => SetMediaLoop(MediaPosition - startOffset, MediaPosition + endOffset));

        s.RegisterAction<double, double>("Media::Loop::Set",
            s => s.WithLabel("起始位置").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"),
            s => s.WithLabel("结束位置").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"),
            SetMediaLoop);

        s.RegisterAction("Media::Loop::CycleSetStartEnd", () =>
            {
                if (MediaLoopSegment.IsValid)
                    ClearMediaLoop();
                else if (MediaLoopSegment.StartPosition == null)
                    SetMediaLoopStartFromMediaPosition();
                else if (MediaLoopSegment.EndPosition == null)
                    SetMediaLoopEndFromMediaPosition();
            });

        s.RegisterAction<double>("Media::Loop::Start::Set", s => s.WithLabel("位置").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"), SetMediaLoopStart);
        s.RegisterAction<double>("Media::Loop::End::Set", s => s.WithLabel("位置").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"), SetMediaLoopEnd);
        s.RegisterAction("Media::Loop::Clear", ClearMediaLoop);
        s.RegisterAction("Media::Loop::Set::FromCurrentChapter", SetMediaLoopFromCurrentChapter);
        s.RegisterAction("Media::Loop::Start::Set::FromMediaPosition", SetMediaLoopStartFromMediaPosition);
        s.RegisterAction("Media::Loop::End::Set::FromMediaPosition", SetMediaLoopEndFromMediaPosition);
        #endregion

        #region Media::AutoSkipToScriptStartEnabled
        s.RegisterAction<bool>("Media::AutoSkipToScriptStartEnabled::Set",
            s => s.WithLabel("启用自动跳到脚本起点"), enabled => AutoSkipToScriptStartEnabled = enabled);

        s.RegisterAction("Media::AutoSkipToScriptStartEnabled::Toggle",
            () => AutoSkipToScriptStartEnabled = !AutoSkipToScriptStartEnabled);
        #endregion

        #region Media::AutoSkipToScriptStartOffset
        s.RegisterAction<double>("Media::AutoSkipToScriptStartOffset::Set",
            s => s.WithLabel("数值").AsNumericUpDown(stringFormat: "{0:F2}s").WithDescription("相对脚本起点的偏移"),
            offset => AutoSkipToScriptStartOffset = offset);
        #endregion

        #region Media::Bookmark
        bool TryGetFirstBookmarks(out BookmarkCollection bookmarks)
        {
            (_, bookmarks) = AxisBookmarks.FirstOrDefault(x => x.Value != null);
            return bookmarks != null;
        }

        s.RegisterAction<string>("Media::Bookmark::SeekToByName",
            s => s.WithLabel("书签名"), name =>
            {
                if (TryGetFirstBookmarks(out var bookmarks) && bookmarks.TryFindByName(name, out var bookmark))
                    SeekMediaToTime(bookmark.Position);
            });

        s.RegisterAction<int>("Media::Bookmark::SeekToByIndex",
            s => s.WithLabel("书签索引").AsNumericUpDown(minimum: 0), index =>
            {
                if (TryGetFirstBookmarks(out var bookmarks) && bookmarks.ValidateIndex(index))
                    SeekMediaToTime(bookmarks[index].Position);
            });

        s.RegisterAction("Media::Bookmark::SeekToNext", () =>
            {
                if (!TryGetFirstBookmarks(out var bookmarks))
                    return;

                var index = bookmarks.SearchForIndexAfter(MediaPosition + 1.5);
                if (bookmarks.ValidateIndex(index))
                    SeekMediaToTime(bookmarks[index].Position);
            });

        s.RegisterAction("Media::Bookmark::SeekToPrev", () =>
        {
            if (!TryGetFirstBookmarks(out var bookmarks))
                return;

            var index = bookmarks.SearchForIndexBefore(MediaPosition - 1.5);
            if (bookmarks.ValidateIndex(index))
                SeekMediaToTime(bookmarks[index].Position);
        });
        #endregion

        #region Media::Chapter
        bool TryGetFirstChapters(out ChapterCollection chapters)
        {
            (_, chapters) = AxisChapters.FirstOrDefault(x => x.Value != null);
            return chapters != null;
        }

        s.RegisterAction<string>("Media::Chapter::SeekToByName",
            s => s.WithLabel("章节名"), name =>
            {
                if (TryGetFirstChapters(out var chapters) && chapters.TryFindByName(name, out var chapter))
                    SeekMediaToTime(chapter.StartPosition);
            });

        s.RegisterAction<int>("Media::Chapter::SeekToByIndex",
            s => s.WithLabel("章节索引").AsNumericUpDown(minimum: 0), index =>
            {
                if (TryGetFirstChapters(out var chapters) && chapters.ValidateIndex(index))
                    SeekMediaToTime(chapters[index].StartPosition);
            });

        s.RegisterAction("Media::Chapter::SeekToNext", () =>
        {
            if (!TryGetFirstChapters(out var chapters))
                return;

            var index = chapters.SearchForIndexAfter(MediaPosition + 1.5);
            if (chapters.ValidateIndex(index))
                SeekMediaToTime(chapters[index].StartPosition);
        });

        s.RegisterAction("Media::Chapter::SeekToPrev", () =>
        {
            if (!TryGetFirstChapters(out var chapters))
                return;

            var index = chapters.SearchForIndexBefore(MediaPosition - 1.5);
            if (chapters.ValidateIndex(index))
                SeekMediaToTime(chapters[index].StartPosition);
        });
        #endregion

        #region Script::SkipGap
        s.RegisterAction<DeviceAxis, double>("Script::SkipGap",
            s => s.WithLabel("目标").WithItemsSource(DeviceAxis.All).WithDescription("要检查空隙的目标轴脚本\n留空则检查全部脚本"),
            s => s.WithLabel("最小跳过间隔").WithDefaultValue(2).AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"),
            (axis, minimumSkip) => SkipGap(minimumSkip, axis));
        #endregion

        #region Axis::Value
        s.RegisterAction<DeviceAxis, double, double>("Axis::Value::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(-1, 1, 0.01, "{0:P0}"),
            s => s.WithLabel("时长").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"),
            (axis, offset, duration) => SetAxisTransition(axis, offset, duration, offset: true));

        s.RegisterAction<DeviceAxis, double, double>("Axis::Value::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(0, 1, 0.01, "{0:P0}"),
            s => s.WithLabel("时长").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"),
            (axis, value, duration) => SetAxisTransition(axis, value, duration));

        s.RegisterAction<IAxisInputGestureData, DeviceAxis>("Axis::Value::Drive",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            (data, axis) => SetAxisTransition(axis, data.ValueOrDelta, data.DeltaTime, offset: data.IsRelative));
        #endregion

        #region Axis::Sync
        s.RegisterAction<DeviceAxis>("Axis::Sync",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => { if (axis != null) ResetSync(true, axis); });

        s.RegisterAction<DeviceAxis>("Axis::Sync::Cancel",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => { if (axis != null) ResetSync(false, axis); });

        s.RegisterAction("Axis::SyncAll", () => ResetSync(true, null));
        s.RegisterAction("Axis::SyncAll::Cancel", () => ResetSync(false, null));
        #endregion

        #region Axis::Lock
        s.RegisterAction<DeviceAxis, bool>("Axis::Lock::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("锁定轴"),
            (axis, enabled) => UpdateSettings(axis, s => s.LockScript = enabled));

        s.RegisterAction<DeviceAxis>("Axis::Lock::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.LockScript = !s.LockScript));

        s.RegisterAction<bool>("Axis::LockAll::Set",
            s => s.WithLabel("锁定轴"),
            enabled => UpdateAllSettings(s => s.LockScript = enabled));

        s.RegisterAction("Axis::LockAll::Toggle", () => UpdateAllSettings(s => s.LockScript = !s.LockScript));
        #endregion

        #region Axis::Bypass::All
        s.RegisterAction<DeviceAxis, bool>("Axis::Bypass::All::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("全部绕过"),
            (axis, enabled) =>
            {
                if (axis == null)
                    return;

                var settings = AxisSettings[axis];
                settings.BypassScript = enabled;
                settings.BypassMotionProvider = enabled;
                settings.BypassTransition = enabled;
            });

        s.RegisterAction<DeviceAxis>("Axis::Bypass::All::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis =>
            {
                if (axis == null)
                    return;

                var settings = AxisSettings[axis];
                var state = settings.BypassScript || settings.BypassMotionProvider || settings.BypassTransition;
                settings.BypassScript = !state;
                settings.BypassMotionProvider = !state;
                settings.BypassTransition = !state;
            });
        #endregion

        #region Axis::Bypass::Script
        s.RegisterAction<DeviceAxis, bool>("Axis::Bypass::Script::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("绕过脚本"),
            (axis, enabled) => UpdateSettings(axis, s => s.BypassScript = enabled));

        s.RegisterAction<DeviceAxis>("Axis::Bypass::Script::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.BypassScript = !s.BypassScript));
        #endregion

        #region Axis::Bypass::MotionProvider
        s.RegisterAction<DeviceAxis, bool>("Axis::Bypass::MotionProvider::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("绕过运动提供器"),
            (axis, enabled) => UpdateSettings(axis, s => s.BypassMotionProvider = enabled));

        s.RegisterAction<DeviceAxis>("Axis::Bypass::MotionProvider::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.BypassMotionProvider = !s.BypassMotionProvider));
        #endregion

        #region Axis::Bypass::Transition
        s.RegisterAction<DeviceAxis, bool>("Axis::Bypass::Transition::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("绕过自定义过渡"),
            (axis, enabled) => UpdateSettings(axis, s => s.BypassTransition = enabled));

        s.RegisterAction<DeviceAxis>("Axis::Bypass::Transition::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.BypassTransition = !s.BypassTransition));
        #endregion

        #region Axis::ClearScript
        s.RegisterAction<DeviceAxis>("Axis::ClearScript",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => { if (axis != null) OnAxisClear(axis); });
        #endregion

        #region Axis::ReloadScript
        s.RegisterAction<DeviceAxis>("Axis::ReloadScript",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => { if (axis != null) OnAxisReload(axis); });
        #endregion

        #region Axis::InterpolationType
        s.RegisterAction<DeviceAxis, InterpolationType>("Axis::InterpolationType::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("插值").WithItemsSource(Enum.GetValues<InterpolationType>()),
            (axis, type) => UpdateSettings(axis, s => s.InterpolationType = type));
        #endregion

        #region Axis::InvertScript
        s.RegisterAction<DeviceAxis, bool>("Axis::InvertScript::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("反转脚本"),
            (axis, enabled) => UpdateSettings(axis, s => s.InvertScript = enabled));

        s.RegisterAction<DeviceAxis>("Axis::InvertScript::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.InvertScript = !s.InvertScript));
        #endregion

        #region Axis::LinkPriority
        s.RegisterAction<DeviceAxis, bool>("Axis::LinkPriority::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("链接优先").WithDescription("启用后链接优先于\n自动加载的脚本"),
            (axis, enabled) => UpdateSettings(axis, s => s.LinkAxisHasPriority = enabled));

        s.RegisterAction<DeviceAxis>("Axis::LinkPriority::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.LinkAxisHasPriority = !s.LinkAxisHasPriority));
        #endregion

        #region Axis::SmartLimitInputAxis
        s.RegisterAction<DeviceAxis, DeviceAxis>("Axis::SmartLimitInputAxis::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("输入轴").WithItemsSource(DeviceAxis.All),
            (source, input) =>
            {
                if (source == null || source == input)
                    return;

                ResetSync(true, source);
                AxisSettings[source].SmartLimitInputAxis = input;
            });
        #endregion

        #region Axis::SmartLimitMode
        s.RegisterAction<DeviceAxis, SmartLimitMode>("Axis::SmartLimitMode::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("智能限速模式").WithItemsSource(Enum.GetValues<SmartLimitMode>()),
            (axis, mode) => UpdateSettings(axis, s => s.SmartLimitMode = mode));
        #endregion

        #region Axis::SmartLimitTargetValue
        s.RegisterAction<DeviceAxis, double>("Axis::SmartLimitTargetValue::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(-1, 1, 0.01, "{0:P0}"),
            (axis, offset) => UpdateSettings(axis, s => s.SmartLimitTargetValue = MathUtils.Clamp01(s.SmartLimitTargetValue + offset)));

        s.RegisterAction<DeviceAxis, double>("Axis::SmartLimitTargetValue::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(0, 1, 0.01, "{0:P0}"),
            (axis, value) => UpdateSettings(axis, s => s.SmartLimitTargetValue = MathUtils.Clamp01(value)));
        #endregion

        #region Axis::SmartLimitPoints
        s.RegisterAction<DeviceAxis, ObservableConcurrentCollection<Point>>("Axis::SmartLimitPoints::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithDefaultValue([new(50, 50)])
                  .WithTemplateName("SmartLimitPointsTemplate")
                  .WithCustomToString(x => $"Points({x.Count})"),
            (axis, points) => UpdateSettings(axis, s => s.SmartLimitPoints.SetFrom(points)));
        #endregion

        #region Axis::LinkAxis
        s.RegisterAction<DeviceAxis, DeviceAxis>("Axis::LinkAxis::Set",
            s => s.WithLabel("源轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            (source, target) =>
            {
                if (source == null || source == target)
                    return;

                AxisSettings[source].LinkAxis = target;
                ReloadAxes(source);
            });
        #endregion

        #region Axis::SpeedLimitEnabled
        s.RegisterAction<DeviceAxis, bool>("Axis::SpeedLimitEnabled::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("启用速度限制"),
            (axis, enabled) => UpdateSettings(axis, s => s.SpeedLimitEnabled = enabled));

        s.RegisterAction<DeviceAxis>("Axis::SpeedLimitEnabled::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.SpeedLimitEnabled = !s.SpeedLimitEnabled));
        #endregion

        #region Axis::SpeedLimitSecondsPerUnit
        static double InvertSpeedUnits(double value) => value <= 0 ? double.PositiveInfinity : double.IsInfinity(value) ? 0 : 1 / value;
        static double NormalizeSpeedUnits(double value) => Math.Round(Math.Max(0, value), 2);

        s.RegisterAction<DeviceAxis, double>("Axis::SpeedLimitSecondsPerUnit::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(stringFormat: "{0:F3} s/unit"),
            (axis, offset) => UpdateSettings(axis, s => s.SpeedLimitUnitsPerSecond = NormalizeSpeedUnits(InvertSpeedUnits(InvertSpeedUnits(s.SpeedLimitUnitsPerSecond) + offset))));

        s.RegisterAction<DeviceAxis, double>("Axis::SpeedLimitSecondsPerUnit::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(minimum: 0, stringFormat: "{0:F3} s/unit"),
            (axis, value) => UpdateSettings(axis, s => s.SpeedLimitUnitsPerSecond = NormalizeSpeedUnits(InvertSpeedUnits(value))));
        #endregion

        #region Axis::SpeedLimitUnitsPerSecond
        s.RegisterAction<DeviceAxis, double>("Axis::SpeedLimitUnitsPerSecond::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(stringFormat: "{0:F2} units/s"),
            (axis, offset) => UpdateSettings(axis, s => s.SpeedLimitUnitsPerSecond = NormalizeSpeedUnits(s.SpeedLimitUnitsPerSecond + offset)));

        s.RegisterAction<DeviceAxis, double>("Axis::SpeedLimitUnitsPerSecond::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2} units/s"),
            (axis, value) => UpdateSettings(axis, s => s.SpeedLimitUnitsPerSecond = NormalizeSpeedUnits(value)));
        #endregion

        #region Axis::AutoHomeEnabled
        s.RegisterAction<DeviceAxis, bool>("Axis::AutoHomeEnabled::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("启用自动归位"),
            (axis, enabled) => UpdateSettings(axis, s => s.AutoHomeEnabled = enabled));

        s.RegisterAction<DeviceAxis>("Axis::AutoHomeEnabled::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.AutoHomeEnabled = !s.AutoHomeEnabled));
        #endregion

        #region Axis::AutoHomeDelay
        s.RegisterAction<DeviceAxis, double>("Axis::AutoHomeDelay::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(stringFormat: "{0:F2}s"),
            (axis, offset) => UpdateSettings(axis, s => s.AutoHomeDelay = Math.Max(0, s.AutoHomeDelay + offset)));

        s.RegisterAction<DeviceAxis, double>("Axis::AutoHomeDelay::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"),
            (axis, value) => UpdateSettings(axis, s => s.AutoHomeDelay = Math.Max(0, value)));
        #endregion

        #region Axis::AutoHomeInsideScript
        s.RegisterAction<DeviceAxis, bool>("Axis::AutoHomeInsideScript::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("脚本内自动归位"),
            (axis, enabled) => UpdateSettings(axis, s => s.AutoHomeInsideScript = enabled));

        s.RegisterAction<DeviceAxis>("Axis::AutoHomeInsideScript::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.AutoHomeInsideScript = !s.AutoHomeInsideScript));
        #endregion

        #region Axis::AutoHomeDuration
        s.RegisterAction<DeviceAxis, double>("Axis::AutoHomeDuration::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(stringFormat: "{0:F2}s"),
            (axis, offset) => UpdateSettings(axis, s => s.AutoHomeDuration = Math.Max(0, s.AutoHomeDuration + offset)));

        s.RegisterAction<DeviceAxis, double>("Axis::AutoHomeDuration::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"),
            (axis, value) => UpdateSettings(axis, s => s.AutoHomeDuration = Math.Max(0, value)));
        #endregion

        #region Axis::AutoHomeTargetValue
        s.RegisterAction<DeviceAxis, double>("Axis::AutoHomeTargetValue::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(-1, 1, 0.01, "{0:P0}"),
            (axis, offset) => UpdateSettings(axis, s => s.AutoHomeTargetValue = MathUtils.Clamp01(s.AutoHomeTargetValue + offset)));

        s.RegisterAction<DeviceAxis, double>("Axis::AutoHomeTargetValue::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(0, 1, 0.01, "{0:P0}"),
            (axis, value) => UpdateSettings(axis, s => s.AutoHomeTargetValue = MathUtils.Clamp01(value)));
        #endregion

        #region Axis::ScriptOffset
        s.RegisterAction<DeviceAxis, double>("Axis::ScriptOffset::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(stringFormat: "{0:F2}s"),
            (axis, offset) => UpdateSettings(axis, s => s.Offset += offset));

        s.RegisterAction<DeviceAxis, double>("Axis::ScriptOffset::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(stringFormat: "{0:F2}s"),
            (axis, value) => UpdateSettings(axis, s => s.Offset = value));
        #endregion

        #region Axis::ScriptScale
        s.RegisterAction<DeviceAxis, double>("Axis::ScriptScale::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(-4, 4, 0.01, "{0:P0}"),
            (axis, offset) => UpdateSettings(axis, s => s.ScriptScale = Math.Clamp(s.ScriptScale + offset, 0.01, 4)));

        s.RegisterAction<DeviceAxis, double>("Axis::ScriptScale::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(0.01, 4, 0.01, "{0:P0}"),
            (axis, value) => UpdateSettings(axis, s => s.ScriptScale = Math.Clamp(value, 0.01, 4)));
        #endregion

        #region Axis::MotionProvider
        var motionProviderNames = MotionProviderManager.MotionProviderNames;
        s.RegisterAction<DeviceAxis, string>("Axis::MotionProvider::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("运动提供器").WithItemsSource(motionProviderNames),
            (axis, motionProviderName) => UpdateSettings(axis, s => s.SelectedMotionProvider = motionProviderNames.Contains(motionProviderName) ? motionProviderName : null));

        // 一键开关：当前不是它 ⇒ 切到它；已经是它 ⇒ 关闭（设为「无」）。
        // 方便绑一个键来"触发/取消"某个轴的某个运动生成器（例如 R0 + Pattern）。
        s.RegisterAction<DeviceAxis, string>("Axis::MotionProvider::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("运动提供器").WithItemsSource(motionProviderNames),
            (axis, motionProviderName) => UpdateSettings(axis, s =>
            {
                var name = motionProviderNames.Contains(motionProviderName) ? motionProviderName : null;
                s.SelectedMotionProvider = s.SelectedMotionProvider == name ? null : name;
            }));

        MotionProviderManager.RegisterActions(s);
        #endregion

        #region Axis::MotionProviderBlend
        s.RegisterAction<DeviceAxis, double>("Axis::MotionProviderBlend::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(-1, 1, 0.01, "{0:P0}"),
            (axis, offset) => UpdateSettings(axis, s => s.MotionProviderBlend = MathUtils.Clamp01(s.MotionProviderBlend + offset)));

        s.RegisterAction<DeviceAxis, double>("Axis::MotionProviderBlend::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(0, 1, 0.01, "{0:P0}"),
            (axis, value) => UpdateSettings(axis, s => s.MotionProviderBlend = MathUtils.Clamp01(value)));

        s.RegisterAction<IAxisInputGestureData, DeviceAxis>("Axis::MotionProviderBlend::Drive",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            (data, axis) => UpdateSettings(axis, s => s.MotionProviderBlend = MathUtils.Clamp01(data.ApplyTo(s.MotionProviderBlend))));
        #endregion

        #region Axis::MotionProviderFillGaps
        s.RegisterAction<DeviceAxis, bool>("Axis::MotionProviderFillGaps::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("填充空隙"),
            (axis, enabled) => UpdateSettings(axis, s => s.MotionProviderFillGaps = enabled));

        s.RegisterAction<DeviceAxis>("Axis::MotionProviderFillGaps::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.MotionProviderFillGaps = !s.MotionProviderFillGaps));
        #endregion

        #region Axis::MotionProviderMinimumGapDuration
        s.RegisterAction<DeviceAxis, double>("Axis::MotionProviderMinimumGapDuration::Offset",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值偏移").AsNumericUpDown(stringFormat: "{0:F2}s"),
            (axis, offset) => UpdateSettings(axis, s => s.MotionProviderMinimumGapDuration = Math.Max(0, s.MotionProviderMinimumGapDuration + offset)));

        s.RegisterAction<DeviceAxis, double>("Axis::MotionProviderMinimumGapDuration::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("数值").AsNumericUpDown(minimum: 0, stringFormat: "{0:F2}s"),
            (axis, value) => UpdateSettings(axis, s => s.MotionProviderMinimumGapDuration = Math.Max(0, value)));
        #endregion

        #region Axis::UpdateMotionProviderWithAxis
        s.RegisterAction<DeviceAxis, DeviceAxis>("Axis::UpdateMotionProviderWithAxis::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("输入轴").WithItemsSource(DeviceAxis.All),
            (source, input) =>
            {
                if (source == null || source == input)
                    return;

                ResetSync(true, source);
                AxisSettings[source].UpdateMotionProviderWithAxis = input;
            });
        #endregion

        #region Axis::UpdateMotionProviderWhenPaused
        s.RegisterAction<DeviceAxis, bool>("Axis::UpdateMotionProviderWhenPaused::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("暂停时更新运动提供器"),
            (axis, enabled) => UpdateSettings(axis, s => s.UpdateMotionProviderWhenPaused = enabled));

        s.RegisterAction<DeviceAxis>("Axis::UpdateMotionProviderWhenPaused::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.UpdateMotionProviderWhenPaused = !s.UpdateMotionProviderWhenPaused));
        #endregion

        #region Axis::UpdateMotionProviderWithoutScript
        s.RegisterAction<DeviceAxis, bool>("Axis::UpdateMotionProviderWithoutScript::Set",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All),
            s => s.WithLabel("无脚本时更新运动提供器"),
            (axis, enabled) => UpdateSettings(axis, s => s.UpdateMotionProviderWithoutScript = enabled));

        s.RegisterAction<DeviceAxis>("Axis::UpdateMotionProviderWithoutScript::Toggle",
            s => s.WithLabel("目标轴").WithItemsSource(DeviceAxis.All), axis => UpdateSettings(axis, s => s.UpdateMotionProviderWithoutScript = !s.UpdateMotionProviderWithoutScript));
        #endregion

        #region Sync::Duration
        s.RegisterAction<double>("Sync::Duration::Set",
            s => s.WithLabel("数值").WithDefaultValue(4).AsNumericUpDown(0.5, 8, 0.5, "{0:F1}"),
            value => SyncSettings.Duration = Math.Clamp(value, 0.5, 8));
        #endregion

        #region Sync::SyncOnMediaResourceChanged
        s.RegisterAction<bool>("Sync::SyncOnMediaResourceChanged::Set",
            s => s.WithLabel("媒体资源变化时同步"), value => SyncSettings.SyncOnMediaResourceChanged = value);
        #endregion

        #region Sync::SyncOnScriptResourceChanged
        s.RegisterAction<bool>("Sync::SyncOnScriptResourceChanged::Set",
            s => s.WithLabel("脚本资源变化时同步"), value => SyncSettings.SyncOnScriptResourceChanged = value);
        #endregion

        #region Sync::SyncOnMediaPlayPause
        s.RegisterAction<bool>("Sync::SyncOnMediaPlayPause::Set",
            s => s.WithLabel("媒体播放/暂停时同步"), value => SyncSettings.SyncOnMediaPlayPause = value);
        #endregion

        #region Sync::SyncOnSeek
        s.RegisterAction<bool>("Sync::SyncOnSeek::Set",
            s => s.WithLabel("媒体跳转时同步"), value => SyncSettings.SyncOnSeek = value);
        #endregion

        #region Sync::SyncOnAutoHomeStartEnd
        s.RegisterAction<bool>("Sync::SyncOnAutoHomeStartEnd::Set",
            s => s.WithLabel("自动归位开始/结束时同步"), value => SyncSettings.SyncOnAutoHomeStartEnd = value);
        #endregion
    }
    #endregion

    #region Properties 
    private void RegisterProperties(IPropertyManager p)
    {
        p.RegisterProperty("Media::Resource", () => MediaResource);
        p.RegisterProperty("Media::PlayPause", () => IsPlaying);
        p.RegisterProperty("Media::Speed", () => PlaybackSpeed);
        p.RegisterProperty("Media::ScriptOffset", () => GlobalOffset);
        p.RegisterProperty("Media::Position", () => MediaPosition);
        p.RegisterProperty("Media::Duration", () => MediaDuration);

        p.RegisterProperty("Media::Loop::IsValid", () => MediaLoopSegment.IsValid);
        p.RegisterProperty("Media::Loop::Start", () => MediaLoopSegment.StartPosition);
        p.RegisterProperty("Media::Loop::End", () => MediaLoopSegment.EndPosition);

        p.RegisterProperty("Media::AutoSkipToScriptStartEnabled", () => AutoSkipToScriptStartEnabled);
        p.RegisterProperty("Media::AutoSkipToScriptStartOffset", () => AutoSkipToScriptStartOffset);

        p.RegisterProperty<DeviceAxis, bool>("Axis::Lock", axis => AxisSettings[axis].LockScript);
        p.RegisterProperty<DeviceAxis, bool>("Axis::Bypass::Script", axis => AxisSettings[axis].BypassScript);
        p.RegisterProperty<DeviceAxis, bool>("Axis::Bypass::MotionProvider", axis => AxisSettings[axis].BypassMotionProvider);
        p.RegisterProperty<DeviceAxis, bool>("Axis::Bypass::Transition", axis => AxisSettings[axis].BypassTransition);
        p.RegisterProperty<DeviceAxis, InterpolationType>("Axis::InterpolationType", axis => AxisSettings[axis].InterpolationType);
        p.RegisterProperty<DeviceAxis, bool>("Axis::InvertScript", axis => AxisSettings[axis].InvertScript);
        p.RegisterProperty<DeviceAxis, bool>("Axis::LinkPriority", axis => AxisSettings[axis].LinkAxisHasPriority);

        p.RegisterProperty<DeviceAxis, DeviceAxis>("Axis::SmartLimitInputAxis", axis => AxisSettings[axis].SmartLimitInputAxis);
        p.RegisterProperty<DeviceAxis, SmartLimitMode>("Axis::SmartLimitMode", axis => AxisSettings[axis].SmartLimitMode);
        p.RegisterProperty<DeviceAxis, double>("Axis::SmartLimitTargetValue", axis => AxisSettings[axis].SmartLimitTargetValue);
        p.RegisterProperty<DeviceAxis, IReadOnlyCollection<Point>>("Axis::SmartLimitPoints", axis => AxisSettings[axis].SmartLimitPoints);

        p.RegisterProperty<DeviceAxis, DeviceAxis>("Axis::LinkAxis", axis => AxisSettings[axis].LinkAxis);

        static double InvertSpeedUnits(double value) => value <= 0 ? double.PositiveInfinity : double.IsInfinity(value) ? 0 : 1 / value;
        static double NormalizeSpeedUnits(double value) => Math.Round(Math.Max(0, value), 2);

        p.RegisterProperty<DeviceAxis, bool>("Axis::SpeedLimitEnabled", axis => AxisSettings[axis].SpeedLimitEnabled);
        p.RegisterProperty<DeviceAxis, double>("Axis::SpeedLimitSecondsPerUnit", axis => NormalizeSpeedUnits(InvertSpeedUnits(AxisSettings[axis].SpeedLimitUnitsPerSecond)));
        p.RegisterProperty<DeviceAxis, double>("Axis::SpeedLimitUnitsPerSecond", axis => AxisSettings[axis].SpeedLimitUnitsPerSecond);
        p.RegisterProperty<DeviceAxis, bool>("Axis::AutoHomeEnabled", axis => AxisSettings[axis].AutoHomeEnabled);
        p.RegisterProperty<DeviceAxis, double>("Axis::AutoHomeDelay", axis => AxisSettings[axis].AutoHomeDelay);
        p.RegisterProperty<DeviceAxis, bool>("Axis::AutoHomeInsideScript", axis => AxisSettings[axis].AutoHomeInsideScript);
        p.RegisterProperty<DeviceAxis, double>("Axis::AutoHomeDuration", axis => AxisSettings[axis].AutoHomeDuration);
        p.RegisterProperty<DeviceAxis, double>("Axis::AutoHomeTargetValue", axis => AxisSettings[axis].AutoHomeTargetValue);
        p.RegisterProperty<DeviceAxis, double>("Axis::ScriptOffset", axis => AxisSettings[axis].Offset);
        p.RegisterProperty<DeviceAxis, double>("Axis::ScriptScale", axis => AxisSettings[axis].ScriptScale);

        MotionProviderManager.RegisterProperties(p);
        p.RegisterProperty<DeviceAxis, string>("Axis::MotionProvider", axis => AxisSettings[axis].SelectedMotionProvider);
        p.RegisterProperty<DeviceAxis, double>("Axis::MotionProviderBlend", axis => AxisSettings[axis].MotionProviderBlend);
        p.RegisterProperty<DeviceAxis, bool>("Axis::MotionProviderFillGaps", axis => AxisSettings[axis].MotionProviderFillGaps);
        p.RegisterProperty<DeviceAxis, double>("Axis::MotionProviderMinimumGapDuration", axis => AxisSettings[axis].MotionProviderMinimumGapDuration);
        p.RegisterProperty<DeviceAxis, DeviceAxis>("Axis::UpdateMotionProviderWithAxis", axis => AxisSettings[axis].UpdateMotionProviderWithAxis);
        p.RegisterProperty<DeviceAxis, bool>("Axis::UpdateMotionProviderWhenPaused", axis => AxisSettings[axis].UpdateMotionProviderWhenPaused);
        p.RegisterProperty<DeviceAxis, bool>("Axis::UpdateMotionProviderWithoutScript", axis => AxisSettings[axis].UpdateMotionProviderWithoutScript);

        p.RegisterProperty("Sync::Duration", () => SyncSettings.Duration);
        p.RegisterProperty("Sync::SyncOnMediaResourceChanged", () => SyncSettings.SyncOnMediaResourceChanged);
        p.RegisterProperty("Sync::SyncOnScriptResourceChanged", () => SyncSettings.SyncOnScriptResourceChanged);
        p.RegisterProperty("Sync::SyncOnMediaPlayPause", () => SyncSettings.SyncOnMediaPlayPause);
        p.RegisterProperty("Sync::SyncOnSeek", () => SyncSettings.SyncOnSeek);
        p.RegisterProperty("Sync::SyncOnAutoHomeStartEnd", () => SyncSettings.SyncOnAutoHomeStartEnd);

        p.RegisterProperty<DeviceAxis, bool>("Axis::AfterScript", axis => AxisStates[axis].AfterScript);
        p.RegisterProperty<DeviceAxis, double>("Axis::AutoHomeTime", axis => AxisStates[axis].AutoHomeTime);
        p.RegisterProperty<DeviceAxis, bool>("Axis::BeforeScript", axis => AxisStates[axis].BeforeScript);
        p.RegisterProperty<DeviceAxis, int>("Axis::Index", axis => AxisStates[axis].Index);
        p.RegisterProperty<DeviceAxis, bool>("Axis::InsideGap", axis => AxisStates[axis].InsideGap);
        p.RegisterProperty<DeviceAxis, bool>("Axis::InsideScript", axis => AxisStates[axis].InsideScript);
        p.RegisterProperty<DeviceAxis, bool>("Axis::Invalid", axis => AxisStates[axis].Invalid);
        p.RegisterProperty<DeviceAxis, bool>("Axis::IsAutoHoming", axis => AxisStates[axis].IsAutoHoming);
        p.RegisterProperty<DeviceAxis, bool>("Axis::IsDirty", axis => AxisStates[axis].IsDirty);
        p.RegisterProperty<DeviceAxis, bool>("Axis::IsSmartLimited", axis => AxisStates[axis].IsSmartLimited);
        p.RegisterProperty<DeviceAxis, bool>("Axis::IsSpeedLimited", axis => AxisStates[axis].IsSpeedLimited);
        p.RegisterProperty<DeviceAxis, double>("Axis::MotionProviderValue", axis => AxisStates[axis].MotionProviderValue);
        p.RegisterProperty<DeviceAxis, double>("Axis::ScriptValue", axis => AxisStates[axis].ScriptValue);
        p.RegisterProperty<DeviceAxis, double>("Axis::Speed", axis => AxisStates[axis].Speed);
        p.RegisterProperty<DeviceAxis, double>("Axis::SyncTime", axis => AxisStates[axis].SyncTime);
        p.RegisterProperty<DeviceAxis, double>("Axis::TransitionValue", axis => AxisStates[axis].TransitionValue);
        p.RegisterProperty<DeviceAxis, double>("Axis::Value", axis => MathUtils.Clamp01(AxisStates[axis].Value));

        p.RegisterProperty<DeviceAxis, IScriptResource>("Axis::Script", axis => AxisModels[axis].Script);
        p.RegisterProperty<DeviceAxis, double>("Axis::Position", GetAxisPosition);
    }
    #endregion

    private void Dispose(bool disposing)
    {
        _cancellationSource?.Cancel();
        _updateThread?.Join();
        _cancellationSource?.Dispose();

        _cancellationSource = null;
        _updateThread = null;
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}

internal sealed class AxisModel(DeviceAxis axis) : PropertyChangedBase
{
    public AxisState State { get; } = new AxisState();
    public AxisSettings Settings { get; } = new AxisSettings(axis);
    public IScriptResource Script { get; set; } = null;
}

[AddINotifyPropertyChangedInterface]
internal sealed partial class AxisState
{
    private readonly Lock _updateLock = new();

    public static int AfterScriptIndex { get; } = int.MaxValue;
    public static int BeforeScriptIndex { get; } = -1;
    public static int InvalidIndex { get; } = int.MinValue;

    [DoNotNotify] public double Value { get; set; } = double.NaN;
    [DoNotNotify] public double ScriptValue { get; set; } = double.NaN;
    [DoNotNotify] public double TransitionValue { get; set; } = double.NaN;
    [DoNotNotify] public double MotionProviderValue { get; set; } = double.NaN;
    [DoNotNotify] public double Speed { get; set; } = double.NaN;

    [DoNotNotify] public AxisValueTransition ExternalTransition { get; } = new AxisValueTransition();
    [DoNotNotify] public BroadcastEvent<DeviceAxisValueEvent> BroadcastEvent { get; } = new BroadcastEvent<DeviceAxisValueEvent>();

    [DoNotNotify] public int Index { get; set; } = InvalidIndex;
    [DoNotNotify] public bool Invalid => Index == InvalidIndex;
    [DoNotNotify] public bool BeforeScript => Index == BeforeScriptIndex;
    [DoNotNotify] public bool AfterScript => Index == AfterScriptIndex;
    [DoNotNotify] public bool InsideScript => Index >= 0 && Index != AfterScriptIndex;

    [DoNotNotify] public bool InsideGap { get; set; } = false;

    [DoNotNotify] public double SyncTime { get; set; } = 0;
    [DoNotNotify] public double AutoHomeTime { get; set; } = 0;
    [DoNotNotify] public double AutoHomeStartValue { get; set; } = double.NaN;

    [DoNotNotify] public bool IsDirty { get; set; } = false;
    [DoNotNotify] public bool IsAutoHoming { get; set; } = false;

    public bool IsSpeedLimited { get; set; } = false;
    public bool IsSmartLimited { get; set; } = false;

    public void NotifyValueChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InsideScript)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
    }

    public void BeginUpdate() => _updateLock.Enter();
    public void EndUpdate() => _updateLock.Exit();
    public Lock.Scope BeginUpdateScope() => _updateLock.EnterScope();
}

internal sealed class AxisValueTransition
{
    private double _currentValue;
    private double _fromValue;
    private double _toValue;
    private double _duration;
    private double _time;

    public bool IsInitialized { get; private set; }
    public bool IsFinished => IsInitialized && _time >= 0 && _time >= _duration;

    public AxisValueTransition() => IsInitialized = false;

    public double Update(double deltaTime)
    {
        if (!IsInitialized)
            return double.NaN;
        if (IsFinished)
            return double.NaN;

        var nextTime = _time < 0 ? deltaTime : _time + deltaTime;
        var isEnd = _time < _duration && nextTime >= _duration;
        _time = nextTime;

        if (isEnd)
        {
            IsInitialized = false;
            return _toValue;
        }

        _currentValue = MathUtils.Lerp(_fromValue, _toValue, MathUtils.Clamp01(_time / _duration));
        return _currentValue;
    }

    public void Set(double fromValue, double toValue, double duration)
    {
        IsInitialized = true;
        _currentValue = fromValue;
        _fromValue = fromValue;
        _toValue = toValue;
        _duration = duration;
        _time = -1;
    }

    /// <summary>取消当前过渡（例如 Buttplug 外部控制结束时，把控制权交还给脚本/运动提供器）。</summary>
    public void Reset()
    {
        IsInitialized = false;
        _currentValue = double.NaN;
        _fromValue = double.NaN;
        _toValue = double.NaN;
        _duration = 0;
        _time = 0;
    }

    public void Append(double offset, double duration)
    {
        if (!IsInitialized)
            return;

        _fromValue = _currentValue;
        _toValue += offset;
        _duration += duration - _time;
        _time = -1;
    }
}

internal sealed class AxisStateUpdateContext(AxisModel model)
{
    private readonly AxisState _state = model.State;
    private readonly AxisSettings _settings = model.Settings;

    /// <summary>本帧该轴实际使用的关键帧（媒体源脚本或覆盖脚本）。</summary>
    public KeyframeCollection ActiveKeyframes { get; private set; }

    public int Index { get; set; }
    public bool Invalid => Index == AxisState.InvalidIndex;
    public bool BeforeScript => Index == AxisState.BeforeScriptIndex;
    public bool AfterScript => Index == AxisState.AfterScriptIndex;
    public bool InsideScript => Index >= 0 && Index != AxisState.AfterScriptIndex;

    public int LastIndex => _state.Index;
    public bool LastInvalid => _state.Invalid;
    public bool LastBeforeScript => _state.BeforeScript;
    public bool LastAfterScript => _state.AfterScript;
    public bool LastInsideScript => _state.InsideScript;

    public double Value { get; set; }
    public double ScriptValue { get; set; }
    public double TransitionValue { get; set; }
    public double MotionProviderValue { get; set; }

    public double LastValue => _state.Value;
    public double LastScriptValue => _state.ScriptValue;
    public double LastMotionProviderValue => _state.MotionProviderValue;
    public double LastTransitionValue => _state.TransitionValue;

    public bool InsideGap { get; set; }
    public bool IsAutoHoming { get; set; }
    public bool IsSpeedLimited { get; set; }
    public bool IsSmartLimited { get; set; }

    public bool LastInsideGap => _state.InsideGap;
    public bool LastIsAutoHoming => _state.IsAutoHoming;
    public bool LastIsSpeedLimited => _state.IsSpeedLimited;
    public bool LastIsSmartLimited => _state.IsSmartLimited;

    public bool IsDirty => ValueChanged(LastValue, Value, 0.000001);
    public bool IsScriptDirty => ValueChanged(LastScriptValue, ScriptValue, 0.000001);
    public bool IsMotionProviderDirty => ValueChanged(LastMotionProviderValue, MotionProviderValue, 0.000001);
    public bool IsTransitionDirty => ValueChanged(LastTransitionValue, TransitionValue, 0.000001);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ValueChanged(double last, double current, double epsilon)
        => Math.Abs(last - current) > epsilon || (double.IsFinite(current) ^ double.IsFinite(last));

    public void BeginUpdate(KeyframeCollection keyframes)
    {
        ActiveKeyframes = keyframes;

        _state.BeginUpdate();

        Value = double.NaN;
        ScriptValue = double.NaN;
        TransitionValue = double.NaN;
        MotionProviderValue = double.NaN;

        Index = _state.Index;
    }

    public void EndUpdate(double deltaTime)
    {
        _state.IsDirty = IsDirty;

        if (double.IsFinite(Value) && double.IsFinite(LastValue))
            _state.Speed = (LastValue - Value) / deltaTime;

        BroadcastEvents();

        _state.Index = Index;
        _state.Value = Value;
        _state.ScriptValue = ScriptValue;
        _state.TransitionValue = TransitionValue;
        _state.MotionProviderValue = MotionProviderValue;

        _state.InsideGap = InsideGap;
        _state.IsAutoHoming = IsAutoHoming;
        _state.IsSpeedLimited = IsSpeedLimited;
        _state.IsSmartLimited = IsSmartLimited;

        _state.EndUpdate();
    }

    private void BroadcastEvents()
    {
        if (!LastIsAutoHoming && IsAutoHoming)
        {
            _state.BroadcastEvent.Set(new DeviceAxisAutoHomeEvent(_settings.AutoHomeTargetValue, _settings.AutoHomeDuration));
        }
        else if (LastIndex != Index)
        {
            var keyframes = ActiveKeyframes;
            var scriptEvent = new DeviceAxisScriptEvent(
                keyframes?.ValidateIndex(Index) == true ? keyframes[Index] : null,
                keyframes?.ValidateIndex(Index + 1) == true ? keyframes[Index + 1] : null);

            if (_settings.SpeedLimitEnabled)
                _state.BroadcastEvent.Set(new DeviceAxisSpeedLimitedScriptEvent(scriptEvent, _settings.SpeedLimitUnitsPerSecond));
            else
                _state.BroadcastEvent.Set(scriptEvent);
        }
    }
}

[JsonObject(MemberSerialization.OptIn)]
public sealed class AxisSettings : PropertyChangedBase
{
    [JsonProperty] public bool LinkAxisHasPriority { get; set; } = false;
    [JsonProperty] public DeviceAxis LinkAxis { get; set; } = null;

    [JsonProperty] public DeviceAxis SmartLimitInputAxis { get; set; } = null;
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public ObservableConcurrentCollection<Point> SmartLimitPoints { get; set; } = [new Point(25, 100), new Point(90, 0)];
    [JsonProperty] public SmartLimitMode SmartLimitMode { get; set; } = SmartLimitMode.Value;
    [JsonProperty] public double SmartLimitTargetValue { get; set; }

    [JsonProperty] public InterpolationType InterpolationType { get; set; } = InterpolationType.Pchip;
    [JsonProperty] public bool AutoHomeEnabled { get; set; } = true;
    [JsonProperty] public double AutoHomeDelay { get; set; } = 5;
    [JsonProperty] public double AutoHomeDuration { get; set; } = 3;
    [JsonProperty] public double AutoHomeTargetValue { get; set; }
    [JsonProperty] public bool AutoHomeInsideScript { get; set; } = false;
    [JsonProperty] public bool InvertScript { get; set; } = false;
    [JsonProperty] public double Offset { get; set; } = 0;
    [JsonProperty] public double ScriptScale { get; set; } = 1;
    [JsonProperty] public bool LockScript { get; set; } = false;
    [JsonProperty] public bool BypassScript { get; set; } = false;
    [JsonProperty] public bool BypassMotionProvider { get; set; } = false;
    [JsonProperty] public bool BypassTransition { get; set; } = false;
    [JsonProperty] public double MotionProviderBlend { get; set; } = 0;
    [JsonProperty] public bool MotionProviderFillGaps { get; set; } = false;
    [JsonProperty] public double MotionProviderMinimumGapDuration { get; set; } = 5;
    [JsonProperty] public bool MotionProviderSpeedLimitWithAxis { get; set; } = true;
    [JsonProperty] public bool UpdateMotionProviderWhenPaused { get; set; } = false;
    [JsonProperty] public bool UpdateMotionProviderWithoutScript { get; set; } = false;
    [JsonProperty] public DeviceAxis UpdateMotionProviderWithAxis { get; set; } = null;
    [JsonProperty] public string SelectedMotionProvider { get; set; } = null;
    [JsonProperty] public bool SpeedLimitEnabled { get; set; } = false;
    [JsonProperty] public double SpeedLimitUnitsPerSecond { get; set; } = 10;

    public AxisSettings(DeviceAxis axis)
    {
        SmartLimitTargetValue = axis.DefaultValue;
        AutoHomeTargetValue = axis.DefaultValue;

        if (axis.Name is "R0" or "R1" or "R2")
        {
            if (DeviceAxis.TryParse("L0", out var strokeAxis))
                UpdateMotionProviderWithAxis = strokeAxis;

            var providerName = typeof(RandomMotionProvider).GetCustomAttribute<DisplayNameAttribute>()?.DisplayName;
            if (providerName != null)
                SelectedMotionProvider = providerName;

            UpdateMotionProviderWithoutScript = true;
        }
        else if (Regex.IsMatch(axis.Name, @"^V\d$"))
        {
            AutoHomeDelay = 0;
            AutoHomeDuration = 1;
        }
    }
}

public enum SmartLimitMode
{
    [Description("数值")]
    Value,

    [Description("速度")]
    Speed
}

[JsonObject(MemberSerialization.OptIn)]
internal sealed class SyncSettings : PropertyChangedBase
{
    [JsonProperty] public double Duration { get; set; } = 4;
    [JsonProperty] public bool SyncOnMediaResourceChanged { get; set; } = true;
    [JsonProperty] public bool SyncOnScriptResourceChanged { get; set; } = true;
    [JsonProperty] public bool SyncOnScriptStart { get; set; } = true;
    [JsonProperty] public bool SyncOnScriptEnd { get; set; } = true;
    [JsonProperty] public bool SyncOnMediaPlayPause { get; set; } = true;
    [JsonProperty] public bool SyncOnSeek { get; set; } = true;
    [JsonProperty] public bool SyncOnAutoHomeStartEnd { get; set; } = true;
}

internal sealed class MediaLoopSegment : PropertyChangedBase
{
    private double? _startPosition;
    private double? _endPosition;

    public double? StartPosition
    {
        get => _startPosition;
        set
        {
            if (value >= _endPosition)
                EndPosition = null;

            _startPosition = value switch
            {
                double position when !double.IsFinite(position) => null,
                _ => value,
            };
        }
    }

    public double? EndPosition
    {
        get => _endPosition;
        set
        {
            if (value <= _startPosition)
                StartPosition = null;

            _endPosition = value switch
            {
                double position when !double.IsFinite(position) => null,
                _ => value,
            };
        }
    }

    public bool IsValid => StartPosition != null && EndPosition != null;

    public bool TryGetPositions(out double startPosition, out double endPosition)
    {
        startPosition = endPosition = double.NaN;
        if (!IsValid)
            return false;

        startPosition = _startPosition.Value;
        endPosition = _endPosition.Value;
        return true;
    }

    public void Clear()
    {
        StartPosition = null;
        EndPosition = null;
    }
}

public sealed class SeekRequestEventArgs(TimeSpan position) : EventArgs
{
    public TimeSpan Position { get; } = position;
}
