using MultiFunPlayer.Common;
using NLog;
using System.Diagnostics;

namespace MultiFunPlayer.GameSkeleton;

/// <summary>
/// 游戏骨架实时追踪与驱动核心引擎：
/// - 接收游戏内桥接插件推送的骨架树与高频骨骼坐标
/// - 为 6 个 T-Code 轴独立维护骨骼绑定、参考锚点与运动处理管线
/// - 自动匹配并恢复场景骨架指纹存档
/// - 在高优先级控制源（视频脚本 / AI / Buttplug / TCode UDP）工作时自动让位
/// </summary>
internal sealed class GameSkeletonEngine : IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    public static readonly IReadOnlyList<string> SupportedAxes = ["L0", "L1", "L2", "R0", "R1", "R2"];

    private sealed class AxisChannel
    {
        public AxisBindingConfig Config { get; }
        public BoneMotionProcessor Processor { get; } = new();
        public double LatestValue { get; set; } = 0.5;
        public bool HasSample { get; set; }

        public AxisChannel(string axisName)
        {
            Config = new AxisBindingConfig { AxisName = axisName };
        }
    }

    private readonly record struct NodeMotionSample(
        DateTime TimeUtc,
        double X,
        double Y,
        double Z,
        double Sx,
        double Sy,
        bool IsVisible);

    private sealed class NodeTrajectoryState
    {
        public double LastSx;
        public double LastSy;
        public bool HasLast;
        public DateTime LastAcceptedUtc = DateTime.MinValue;
        public int SampleCount;
        public readonly Queue<NodeMotionSample> Samples = new();
    }

    private static readonly string[] IgnoredAutoSelectKeywords =
    [
        "Camera", "CineCamera", "Light", "Audio", "Listener",
        "EventSystem", "Cursor", "Mouse", "Pointer", "HUD",
        "Button", "Slider", "Scrollbar", "TextMesh", "Particle", "VFX"
    ];

    private const double TrajectoryWindowSeconds = 2.5;
    private const double AutoStrokeRecentWindowSeconds = 1.35;
    private const double AutoSampleMinIntervalMs = 35.0;
    private const double AutoEvalMinIntervalMs = 120.0;
    private const double AutoSwitchLeadRatio = 1.35;

    private readonly IGameSkeletonTransport _transport;
    private readonly IGameSkeletonHost _host;
    private readonly GameSkeletonProfileStore _profileStore;
    private readonly object _sync = new();
    private readonly Dictionary<string, AxisChannel> _channels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, NodeTrajectoryState> _trajectories = [];
    private HashSet<int> _prevSnapshotOrders = [];

    private GameSkeletonOptions _options = new();
    private SkeletonSnapshot _latestSnapshot;
    private IReadOnlyDictionary<DeviceAxis, double> _ownedLiveValues;
    private bool _drivingEnabled;
    private bool _autoSelectEnabled = true;
    private int _autoBoundOrder = -1;
    private int _challengerOrder = -1;
    private DateTime _challengerSinceUtc = DateTime.MinValue;
    private int _challengerStreak;
    private DateTime _lastAutoEvalUtc = DateTime.MinValue;
    private (double Left, double Top, double Right, double Bottom)? _selectionRegion;
    private string _lastSceneName = string.Empty;
    private bool _listening;
    private bool _disposed;

    private string _currentGameKey = string.Empty;
    private string _activeProfileId = string.Empty;
    private string _activeProfileName = string.Empty;
    private string _lastAutoRestoredSceneKey = string.Empty;
    private string _lastError = string.Empty;
    private bool _isYielded;
    private string _yieldReason = string.Empty;

    private DateTime _lastPacketUtc = DateTime.MinValue;
    private long _sampleCountWindow;
    private double _measuredSampleHz;
    private long _lastBoundScreenPushMs;
    private readonly Stopwatch _rateWatch = Stopwatch.StartNew();
    private readonly Stopwatch _telemetryWatch = Stopwatch.StartNew();
    private Timer _heartbeatTimer;

    public event Action<SkeletonSnapshot> SnapshotUpdated;
    public event Action<IReadOnlyDictionary<int, (double Sx, double Sy)>> BoundScreenPositionsUpdated;
    public event Action<GameSkeletonTelemetry> TelemetryUpdated;
    public event Action BindingsChanged;

    public GameSkeletonProfileStore ProfileStore => _profileStore;
    public bool IsListening => _listening;
    public bool IsDrivingEnabled => _drivingEnabled;
    public bool IsAutoSelectActive
    {
        get
        {
            lock (_sync) return _autoSelectEnabled;
        }
    }

    public GameSkeletonEngine(
        IGameSkeletonTransport transport,
        IGameSkeletonHost host,
        GameSkeletonProfileStore profileStore)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));

        foreach (var axis in SupportedAxes)
            _channels[axis] = new AxisChannel(axis);

        _transport.SnapshotReceived += HandleSnapshotReceived;
        _transport.SampleReceived += HandleSampleReceived;
        _transport.BridgeDisconnected += HandleBridgeDisconnected;
        _transport.ErrorOccurred += HandleTransportError;
    }

    public void StartListening(GameSkeletonOptions options)
    {
        lock (_sync)
        {
            _options = options ?? new GameSkeletonOptions();
            _autoSelectEnabled = _options.AutoSelectLongestTrajectory;
            _lastError = string.Empty;
            _transport.Start(_options.DataPort, _options.CommandPort);
            _listening = _transport.IsRunning;

            _heartbeatTimer?.Dispose();
            _heartbeatTimer = new Timer(_ => CheckHeartbeatAndPublish(), null, 500, 500);
        }

        if (_listening)
            PushBridgeSettings();

        PublishTelemetry(force: true);
    }

    public void StopListening()
    {
        lock (_sync)
        {
            _listening = false;
            _drivingEnabled = false;
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            ReleaseHostControlLocked();
            _transport.Stop();
        }

        PublishTelemetry(force: true);
    }

    public void SetAutoSelectEnabled(bool enabled)
    {
        bool changed;
        int immediatePickOrder = -1;
        lock (_sync)
        {
            changed = _autoSelectEnabled != enabled;
            _autoSelectEnabled = enabled;
            _challengerOrder = -1;
            _challengerStreak = 0;

            if (enabled)
            {
                if (_channels.TryGetValue("L0", out var l0) && l0.Config.IsBound)
                    _autoBoundOrder = l0.Config.BoundNodeOrder;
                else
                    _autoBoundOrder = -1;

                if (_latestSnapshot != null)
                    immediatePickOrder = EvaluateAutoSelectLocked(_latestSnapshot, DateTime.UtcNow, immediateSwitch: true);
            }
            else
            {
                _autoBoundOrder = -1;
            }
        }

        if (immediatePickOrder >= 0)
            BindAxisToNode("L0", immediatePickOrder, isManualSelection: false);

        if (changed)
        {
            BindingsChanged?.Invoke();
            PublishTelemetry(force: true);
        }
    }

    /// <summary>设置或清除归一化屏幕框选区域 [0..1]；开启自动选节点时会立即优先在框选区内锁定设备行程最大的节点。</summary>
    public void SetSelectionRegion(double? left, double? top, double? right, double? bottom)
    {
        int immediatePickOrder = -1;
        lock (_sync)
        {
            if (left.HasValue && top.HasValue && right.HasValue && bottom.HasValue
                && right.Value - left.Value >= 0.01 && bottom.Value - top.Value >= 0.01)
            {
                _selectionRegion = (
                    Math.Clamp(left.Value, 0.0, 1.0),
                    Math.Clamp(top.Value, 0.0, 1.0),
                    Math.Clamp(right.Value, 0.0, 1.0),
                    Math.Clamp(bottom.Value, 0.0, 1.0));
            }
            else
            {
                _selectionRegion = null;
            }

            _challengerOrder = -1;
            _challengerStreak = 0;

            if (_autoSelectEnabled && _latestSnapshot != null)
                immediatePickOrder = EvaluateAutoSelectLocked(_latestSnapshot, DateTime.UtcNow, immediateSwitch: true);
        }

        if (immediatePickOrder >= 0)
            BindAxisToNode("L0", immediatePickOrder, isManualSelection: false);
    }

    public void SetDrivingEnabled(bool enabled)
    {
        lock (_sync)
        {
            _drivingEnabled = enabled;
            if (!enabled)
            {
                _isYielded = false;
                _yieldReason = string.Empty;
                ReleaseHostControlLocked();
            }
        }

        PublishTelemetry(force: true);
    }

    public void UpdateOptions(GameSkeletonOptions options)
    {
        if (options == null)
            return;

        bool needRestart;
        lock (_sync)
        {
            needRestart = _listening && (options.DataPort != _options.DataPort || options.CommandPort != _options.CommandPort);
            _options = options;
        }

        if (needRestart)
            StartListening(options);
        else if (_listening)
            PushBridgeSettings();
    }

    public void SetSnapshotRate(double hz)
    {
        lock (_sync)
        {
            _options = new GameSkeletonOptions
            {
                DataPort = _options.DataPort,
                CommandPort = _options.CommandPort,
                RigSourceMode = _options.RigSourceMode,
                SnapshotHz = Math.Clamp(hz, 0.5, 60.0),
                SampleHz = _options.SampleHz,
                AutoYield = _options.AutoYield,
                AutoRestoreProfiles = _options.AutoRestoreProfiles,
                AutoSelectLongestTrajectory = _options.AutoSelectLongestTrajectory,
            };
        }

        if (_listening)
            _transport.SendReportHz(Math.Clamp(hz, 0.5, 60.0));
    }

    public void SetExplicitGameKey(string gameKey)
    {
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(gameKey))
                _currentGameKey = gameKey.Trim();
        }
    }

    public SkeletonSnapshot GetLatestSnapshot()
    {
        lock (_sync) return _latestSnapshot;
    }

    /// <summary>
    /// 返回当前场景各有效骨骼近 2.5 秒的运动轨迹长度评分（已自动过滤瞬移尖峰、原地高频微抖与镜头/HUD 杂点），
    /// 供预览画布、独立放大窗口与透明悬浮层按“运动轨迹较长的前 N 个点”做精准筛选。
    /// </summary>
    public IReadOnlyDictionary<int, double> GetNodeTrajectoryMetrics()
    {
        lock (_sync)
        {
            var snap = _latestSnapshot;
            if (snap == null || snap.Nodes.Count == 0)
                return new Dictionary<int, double>();

            var result = new Dictionary<int, double>(snap.Nodes.Count);
            foreach (var node in snap.Nodes)
            {
                if (IsIgnoredAutoSelectNode(node))
                    continue;
                if (!_trajectories.TryGetValue(node.Order, out var st) || st.Samples.Count < 2)
                    continue;

                double minSx = double.MaxValue, maxSx = double.MinValue;
                double minSy = double.MaxValue, maxSy = double.MinValue;
                double minX = double.MaxValue, maxX = double.MinValue;
                double minY = double.MaxValue, maxY = double.MinValue;
                double minZ = double.MaxValue, maxZ = double.MinValue;
                double screenPath = 0.0;
                bool hasPrev = false;
                double prevSx = 0, prevSy = 0;

                foreach (var s in st.Samples)
                {
                    if (s.X < minX) minX = s.X;
                    if (s.X > maxX) maxX = s.X;
                    if (s.Y < minY) minY = s.Y;
                    if (s.Y > maxY) maxY = s.Y;
                    if (s.Z < minZ) minZ = s.Z;
                    if (s.Z > maxZ) maxZ = s.Z;

                    if (s.IsVisible && node.Kind != SkeletonNodeKind.Live2D)
                    {
                        if (s.Sx < minSx) minSx = s.Sx;
                        if (s.Sx > maxSx) maxSx = s.Sx;
                        if (s.Sy < minSy) minSy = s.Sy;
                        if (s.Sy > maxSy) maxSy = s.Sy;
                        if (hasPrev)
                        {
                            var dx = s.Sx - prevSx;
                            var dy = s.Sy - prevSy;
                            screenPath += Math.Sqrt(dx * dx + dy * dy);
                        }
                        prevSx = s.Sx;
                        prevSy = s.Sy;
                        hasPrev = true;
                    }
                }

                double score = 0.0;
                if (hasPrev && minSx <= maxSx)
                {
                    var spanX = maxSx - minSx;
                    var spanY = maxSy - minSy;
                    var screenSpan = Math.Sqrt(spanX * spanX + spanY * spanY);
                    if (screenSpan >= 0.004)
                    {
                        // 主权重为真实轨迹展幅（峰峰值），辅以封顶累计路程（防止原地高频微抖排到长轨迹前面）
                        var cappedPath = Math.Min(screenPath, screenSpan * 6.0);
                        score = screenSpan * 2.0 + cappedPath * 0.25;
                    }
                }

                if (score <= 0.0)
                {
                    var dx3 = maxX - minX;
                    var dy3 = maxY - minY;
                    var dz3 = maxZ - minZ;
                    var span3D = Math.Sqrt(dx3 * dx3 + dy3 * dy3 + dz3 * dz3);
                    if (double.IsFinite(span3D) && span3D >= 0.03)
                        score = span3D * 0.01;
                }

                if (score > 0.0)
                    result[node.Order] = score;
            }

            return result;
        }
    }

    public IReadOnlyList<AxisBindingConfig> GetAllBindings()
    {
        lock (_sync)
            return SupportedAxes.Select(a => _channels[a].Config.Clone()).ToList();
    }

    public AxisBindingConfig GetBinding(string axisName)
    {
        lock (_sync)
        {
            if (_channels.TryGetValue(axisName, out var ch))
                return ch.Config.Clone();
            return new AxisBindingConfig { AxisName = axisName };
        }
    }

    public bool BindAxisToNode(string axisName, int nodeOrder, bool isManualSelection = true)
    {
        SkeletonNode target;
        int refOrder;
        lock (_sync)
        {
            if (!_channels.TryGetValue(axisName, out var ch))
                return false;

            target = _latestSnapshot?.Nodes.FirstOrDefault(n => n.Order == nodeOrder);
            if (target == null)
                return false;

            var currentVal = DeviceAxis.TryParse(axisName, out var axis) ? _host.GetAxisValue(axis) : 0.5;
            ch.Config.BoundNodeOrder = target.Order;
            ch.Config.BoundNodeName = target.Name;
            ch.Config.BoundSkeleton = target.Skeleton;
            ch.Config.BoundAncestorChain = GameSkeletonProfileStore.BuildAncestorChain(_latestSnapshot.Nodes, target.Order);
            ch.Processor.Configure(ch.Config);
            ch.Processor.BeginHandOff(currentVal);
            ch.HasSample = false;

            refOrder = ch.Config.ReferenceNodeOrder;
            _activeProfileId = string.Empty;
            _activeProfileName = string.Empty;

            if (isManualSelection)
            {
                _autoSelectEnabled = false;
                _autoBoundOrder = -1;
                _challengerOrder = -1;
                _challengerStreak = 0;
            }
            else if (axisName.Equals("L0", StringComparison.OrdinalIgnoreCase))
            {
                _autoBoundOrder = target.Order;
            }
        }

        _transport.SendSelect(axisName, nodeOrder, refOrder);
        BindingsChanged?.Invoke();
        PublishTelemetry(force: true);
        return true;
    }

    public bool SetAxisReferenceNode(string axisName, int refNodeOrder)
    {
        int boundOrder;
        lock (_sync)
        {
            if (!_channels.TryGetValue(axisName, out var ch))
                return false;

            if (refNodeOrder < 0)
            {
                ch.Config.ReferenceNodeOrder = -1;
                ch.Config.ReferenceNodeName = string.Empty;
                ch.Config.ReferenceAncestorChain = [];
            }
            else
            {
                var refNode = _latestSnapshot?.Nodes.FirstOrDefault(n => n.Order == refNodeOrder);
                if (refNode == null)
                    return false;

                ch.Config.ReferenceNodeOrder = refNode.Order;
                ch.Config.ReferenceNodeName = refNode.Name;
                ch.Config.ReferenceAncestorChain = GameSkeletonProfileStore.BuildAncestorChain(_latestSnapshot.Nodes, refNode.Order);
            }

            ch.Processor.ResetRange();
            boundOrder = ch.Config.BoundNodeOrder;
        }

        if (boundOrder >= 0)
            _transport.SendSelect(axisName, boundOrder, refNodeOrder);

        BindingsChanged?.Invoke();
        PublishTelemetry(force: true);
        return true;
    }

    public void UnbindAxis(string axisName)
    {
        lock (_sync)
        {
            if (!_channels.TryGetValue(axisName, out var ch))
                return;

            ch.Config.BoundNodeOrder = -1;
            ch.Config.BoundNodeName = string.Empty;
            ch.Config.BoundSkeleton = string.Empty;
            ch.Config.BoundAncestorChain = [];
            ch.Config.ReferenceNodeOrder = -1;
            ch.Config.ReferenceNodeName = string.Empty;
            ch.Config.ReferenceAncestorChain = [];
            ch.HasSample = false;
            ch.Processor.Reset();

            if (!_channels.Values.Any(c => c.Config.IsBound))
                ReleaseHostControlLocked();
        }

        _transport.SendUnbind(axisName);
        BindingsChanged?.Invoke();
        PublishTelemetry(force: true);
    }

    public void ClearAllBindings()
    {
        lock (_sync)
        {
            foreach (var ch in _channels.Values)
            {
                ch.Config.BoundNodeOrder = -1;
                ch.Config.BoundNodeName = string.Empty;
                ch.Config.BoundSkeleton = string.Empty;
                ch.Config.BoundAncestorChain = [];
                ch.Config.ReferenceNodeOrder = -1;
                ch.Config.ReferenceNodeName = string.Empty;
                ch.Config.ReferenceAncestorChain = [];
                ch.HasSample = false;
                ch.Processor.Reset();
            }
            _activeProfileId = string.Empty;
            _activeProfileName = string.Empty;
            ReleaseHostControlLocked();
        }

        _transport.SendClear();
        BindingsChanged?.Invoke();
        PublishTelemetry(force: true);
    }

    public void UpdateAxisSettings(
        string axisName,
        MotionProjectionMode projectionMode,
        bool invert,
        double smoothness,
        double gain,
        double minOutput,
        double maxOutput)
    {
        int immediateAutoPick = -1;
        lock (_sync)
        {
            if (!_channels.TryGetValue(axisName, out var ch))
                return;

            var modeChanged = ch.Config.ProjectionMode != projectionMode;
            ch.Config.ProjectionMode = projectionMode;
            ch.Config.Invert = invert;
            ch.Config.Smoothness = Math.Clamp(smoothness, 0.0, 1.0);
            ch.Config.Gain = Math.Clamp(gain, 0.2, 3.0);
            ch.Config.MinOutput = Math.Clamp(minOutput, 0.0, 0.95);
            ch.Config.MaxOutput = Math.Clamp(maxOutput, ch.Config.MinOutput + 0.05, 1.0);
            ch.Processor.Configure(ch.Config);

            if (modeChanged && _autoSelectEnabled && _latestSnapshot != null
                && axisName.Equals("L0", StringComparison.OrdinalIgnoreCase))
            {
                immediateAutoPick = EvaluateAutoSelectLocked(_latestSnapshot, DateTime.UtcNow, immediateSwitch: true);
            }
        }

        if (immediateAutoPick >= 0)
            BindAxisToNode("L0", immediateAutoPick, isManualSelection: false);
        else
            BindingsChanged?.Invoke();
    }

    public void ResetAxisRange(string axisName)
    {
        lock (_sync)
        {
            if (_channels.TryGetValue(axisName, out var ch))
                ch.Processor.ResetRange();
        }
    }

    public void ProbeAxis(string axisName, double seconds = 3.0)
    {
        if (_listening)
            _transport.SendProbe(axisName, seconds);
    }

    public GameSkeletonSceneProfile SaveCurrentProfile(string customName = null)
    {
        SkeletonSnapshot snap;
        string gameKey;
        List<AxisBindingConfig> bindings;
        lock (_sync)
        {
            snap = _latestSnapshot;
            gameKey = GameSkeletonProfileStore.NormalizeGameKey(_currentGameKey, snap?.GameName);
            bindings = SupportedAxes.Select(a => _channels[a].Config.Clone()).ToList();
        }

        if (snap == null)
            return null;

        var saved = _profileStore.SaveProfile(gameKey, customName, snap, bindings);
        if (saved != null)
        {
            lock (_sync)
            {
                _activeProfileId = saved.Id;
                _activeProfileName = saved.Name;
            }
            PublishTelemetry(force: true);
        }
        return saved;
    }

    public bool ApplyProfile(GameSkeletonSceneProfile profile)
    {
        if (profile == null)
            return false;

        var commands = new List<(string Axis, int NodeOrder, int RefOrder)>();
        lock (_sync)
        {
            var snap = _latestSnapshot;
            if (snap == null || snap.Nodes.Count == 0)
                return false;

            foreach (var rec in profile.Bindings)
            {
                if (!_channels.TryGetValue(rec.AxisName, out var ch))
                    continue;

                var resolved = GameSkeletonProfileStore.ResolveNode(snap.Nodes, rec.Skeleton, rec.BoneName, rec.AncestorChain);
                if (resolved == null)
                    continue;

                var refResolved = !string.IsNullOrWhiteSpace(rec.ReferenceBoneName)
                    ? GameSkeletonProfileStore.ResolveNode(snap.Nodes, rec.Skeleton, rec.ReferenceBoneName, rec.ReferenceAncestorChain)
                    : null;

                var currentVal = DeviceAxis.TryParse(rec.AxisName, out var axis) ? _host.GetAxisValue(axis) : 0.5;
                ch.Config.BoundNodeOrder = resolved.Order;
                ch.Config.BoundNodeName = resolved.Name;
                ch.Config.BoundSkeleton = resolved.Skeleton;
                ch.Config.BoundAncestorChain = GameSkeletonProfileStore.BuildAncestorChain(snap.Nodes, resolved.Order);
                ch.Config.ReferenceNodeOrder = refResolved?.Order ?? -1;
                ch.Config.ReferenceNodeName = refResolved?.Name ?? string.Empty;
                ch.Config.ReferenceAncestorChain = refResolved != null ? GameSkeletonProfileStore.BuildAncestorChain(snap.Nodes, refResolved.Order) : [];
                ch.Config.ProjectionMode = rec.ProjectionMode;
                ch.Config.Invert = rec.Invert;
                ch.Config.Smoothness = rec.Smoothness;
                ch.Config.Gain = rec.Gain;
                ch.Config.MinOutput = rec.MinOutput;
                ch.Config.MaxOutput = rec.MaxOutput;
                ch.Processor.Configure(ch.Config);
                ch.Processor.BeginHandOff(currentVal);
                ch.HasSample = false;

                commands.Add((rec.AxisName, resolved.Order, ch.Config.ReferenceNodeOrder));
            }

            if (commands.Count == 0)
                return false;

            _activeProfileId = profile.Id;
            _activeProfileName = profile.Name;
        }

        foreach (var (axis, nodeOrder, refOrder) in commands)
            _transport.SendSelect(axis, nodeOrder, refOrder);

        BindingsChanged?.Invoke();
        PublishTelemetry(force: true);
        return true;
    }

    private void PushBridgeSettings()
    {
        GameSkeletonOptions opts;
        lock (_sync) opts = _options;
        _transport.SendRigSource(opts.RigSourceMode);
        _transport.SendReportHz(opts.SnapshotHz);
        _transport.SendSampleHz(opts.SampleHz);
    }

    private void HandleSnapshotReceived(SkeletonSnapshot snapshot)
    {
        if (_disposed || snapshot == null)
            return;

        GameSkeletonSceneProfile autoMatch = null;
        bool firstBridgePacket = false;
        int autoPickOrder = -1;
        bool unbindOldAutoL0 = false;

        lock (_sync)
        {
            var nowUtc = snapshot.ReceivedAtUtc == default ? DateTime.UtcNow : snapshot.ReceivedAtUtc;
            firstBridgePacket = _latestSnapshot == null || _latestSnapshot.ProcessId != snapshot.ProcessId;
            var activeOrders = new HashSet<int>(snapshot.Nodes.Select(n => n.Order));

            // 识别场景切换或 CG 角色整体切换（例如 Unreal 同地图内切换不同过场角色）
            var sceneNameChanged = !firstBridgePacket && !string.Equals(_lastSceneName, snapshot.SceneName ?? string.Empty, StringComparison.Ordinal);
            var rosterReplaced = false;
            if (!firstBridgePacket && _prevSnapshotOrders.Count >= 4 && activeOrders.Count > 0)
            {
                int survived = 0;
                foreach (var oldOrder in _prevSnapshotOrders)
                {
                    if (activeOrders.Contains(oldOrder))
                        survived++;
                }
                rosterReplaced = survived < _prevSnapshotOrders.Count * 0.45;
            }

            var sceneChanged = firstBridgePacket || sceneNameChanged || rosterReplaced;
            _lastSceneName = snapshot.SceneName ?? string.Empty;
            _prevSnapshotOrders = activeOrders;

            _latestSnapshot = snapshot;
            _lastPacketUtc = DateTime.UtcNow;
            _lastError = string.Empty;

            if (!string.IsNullOrWhiteSpace(snapshot.GameName) && string.IsNullOrWhiteSpace(_currentGameKey))
                _currentGameKey = snapshot.GameName;

            if (sceneChanged)
            {
                ResetTrajectoryTrackingLocked();
                _activeProfileId = string.Empty;
                _activeProfileName = string.Empty;
                if (_autoSelectEnabled && _channels.TryGetValue("L0", out var l0) && l0.Config.IsBound)
                {
                    // 自动选节点模式下切换场景/CG：立刻释放旧场景节点，等待新场景中运动轨迹最长的节点
                    l0.Config.BoundNodeOrder = -1;
                    l0.Config.BoundNodeName = string.Empty;
                    l0.Config.BoundSkeleton = string.Empty;
                    l0.Config.BoundAncestorChain = [];
                    l0.HasSample = false;
                    l0.Processor.Reset();
                    _autoBoundOrder = -1;
                    unbindOldAutoL0 = true;
                    if (!_channels.Values.Any(c => c.Config.IsBound))
                        ReleaseHostControlLocked();
                }
            }

            // 如果之前绑定的节点在当前快照里已经消失，手动模式尝试按名称/祖先链重连，自动模式立刻释放待重选
            foreach (var ch in _channels.Values)
            {
                if (!ch.Config.IsBound)
                    continue;

                if (!activeOrders.Contains(ch.Config.BoundNodeOrder))
                {
                    if (_autoSelectEnabled && ch.Config.AxisName.Equals("L0", StringComparison.OrdinalIgnoreCase))
                    {
                        ch.Config.BoundNodeOrder = -1;
                        ch.Config.BoundNodeName = string.Empty;
                        ch.Config.BoundSkeleton = string.Empty;
                        ch.Config.BoundAncestorChain = [];
                        ch.HasSample = false;
                        _autoBoundOrder = -1;
                        unbindOldAutoL0 = true;
                        continue;
                    }

                    var recovered = GameSkeletonProfileStore.ResolveNode(snapshot.Nodes, ch.Config.BoundSkeleton, ch.Config.BoundNodeName, ch.Config.BoundAncestorChain);
                    if (recovered != null)
                    {
                        ch.Config.BoundNodeOrder = recovered.Order;
                        _transport.SendSelect(ch.Config.AxisName, recovered.Order, ch.Config.ReferenceNodeOrder);
                    }
                    else
                    {
                        ch.Config.BoundNodeOrder = -1;
                        ch.HasSample = false;
                    }
                }
            }

            // 更新每个节点近 2.5 秒的滑动窗口运动轨迹长度
            UpdateTrajectoriesLocked(snapshot, activeOrders, nowUtc);

            // 场景切换或尚未绑定任何轴时尝试自动匹配已保存的场景存档
            var sceneKey = $"{_currentGameKey}|{snapshot.SceneName}|{snapshot.Nodes.Count}";
            if (_options.AutoRestoreProfiles
                && !_channels.Values.Any(c => c.Config.IsBound)
                && !string.Equals(sceneKey, _lastAutoRestoredSceneKey, StringComparison.Ordinal))
            {
                var candidate = _profileStore.FindBestMatch(_currentGameKey, snapshot);
                if (candidate != null)
                {
                    _lastAutoRestoredSceneKey = sceneKey;
                    autoMatch = candidate;
                }
            }

            // 若处于自动选节点模式且未命中显式存档，评估当前运动轨迹最长的节点
            if (_autoSelectEnabled && autoMatch == null && string.IsNullOrEmpty(_activeProfileId))
                autoPickOrder = EvaluateAutoSelectLocked(snapshot, nowUtc);
        }

        if (firstBridgePacket)
            PushBridgeSettings();

        if (unbindOldAutoL0 && autoPickOrder < 0)
        {
            _transport.SendUnbind("L0");
            BindingsChanged?.Invoke();
        }

        if (autoMatch != null)
        {
            Logger.Info("已根据场景骨架指纹自动恢复配置: {0}", autoMatch.Name);
            ApplyProfile(autoMatch);
        }
        else if (autoPickOrder >= 0)
        {
            BindAxisToNode("L0", autoPickOrder, isManualSelection: false);
        }

        SnapshotUpdated?.Invoke(snapshot);
        PublishTelemetry(force: false);
    }

    private void ResetTrajectoryTrackingLocked()
    {
        _trajectories.Clear();
        _challengerOrder = -1;
        _challengerStreak = 0;
        _challengerSinceUtc = DateTime.MinValue;
        _lastAutoEvalUtc = DateTime.MinValue;
    }

    private void UpdateTrajectoriesLocked(SkeletonSnapshot snapshot, HashSet<int> activeOrders, DateTime nowUtc)
    {
        var cutoff = nowUtc.AddSeconds(-TrajectoryWindowSeconds);

        foreach (var node in snapshot.Nodes)
        {
            if (!_trajectories.TryGetValue(node.Order, out var st))
            {
                st = new NodeTrajectoryState();
                _trajectories[node.Order] = st;
            }

            // 过滤单帧切镜/重生造成的瞬移尖峰：重置该节点的历史窗口，避免把瞬移误算为超大行程
            if (st.HasLast && node.IsVisible)
            {
                var dsx = node.ScreenX - st.LastSx;
                var dsy = node.ScreenY - st.LastSy;
                var stepScreen = Math.Sqrt(dsx * dsx + dsy * dsy);
                if (!double.IsFinite(stepScreen) || stepScreen > 0.45)
                {
                    st.Samples.Clear();
                    st.SampleCount = 0;
                    st.LastAcceptedUtc = DateTime.MinValue;
                }
            }

            st.LastSx = node.ScreenX;
            st.LastSy = node.ScreenY;
            st.HasLast = true;

            if (st.LastAcceptedUtc == DateTime.MinValue || (nowUtc - st.LastAcceptedUtc).TotalMilliseconds >= AutoSampleMinIntervalMs)
            {
                if (double.IsFinite(node.X) && double.IsFinite(node.Y) && double.IsFinite(node.Z))
                {
                    st.Samples.Enqueue(new NodeMotionSample(
                        nowUtc,
                        node.X,
                        node.Y,
                        node.Z,
                        double.IsFinite(node.ScreenX) ? node.ScreenX : 0.5,
                        double.IsFinite(node.ScreenY) ? node.ScreenY : 0.5,
                        node.IsVisible));
                    st.LastAcceptedUtc = nowUtc;
                    st.SampleCount++;
                }
            }

            while (st.Samples.Count > 1 && st.Samples.Peek().TimeUtc < cutoff)
                st.Samples.Dequeue();
        }

        if (_trajectories.Count > activeOrders.Count + 64)
        {
            foreach (var key in _trajectories.Keys.Where(k => !activeOrders.Contains(k)).ToList())
                _trajectories.Remove(key);
        }
    }

    private static bool IsIgnoredAutoSelectNode(SkeletonNode node)
    {
        foreach (var kw in IgnoredAutoSelectKeywords)
        {
            if (node.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || node.Skeleton.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private bool IsInsideSelectionRegionLocked(SkeletonNode node)
    {
        if (!_selectionRegion.HasValue)
            return true;
        if (!node.IsVisible || node.Kind == SkeletonNodeKind.Live2D)
            return false;

        var reg = _selectionRegion.Value;
        return node.ScreenX >= reg.Left && node.ScreenX <= reg.Right
            && node.ScreenY >= reg.Top && node.ScreenY <= reg.Bottom;
    }

    private int EvaluateAutoSelectLocked(SkeletonSnapshot snapshot, DateTime nowUtc, bool immediateSwitch = false)
    {
        if (snapshot.Nodes.Count == 0)
            return -1;

        var l0 = _channels["L0"];
        if (!immediateSwitch && l0.Config.IsBound && _lastAutoEvalUtc != DateTime.MinValue
            && (nowUtc - _lastAutoEvalUtc).TotalMilliseconds < AutoEvalMinIntervalMs)
        {
            return -1;
        }
        _lastAutoEvalUtc = nowUtc;

        var cfg = l0.Config;
        var currentOrder = cfg.IsBound ? cfg.BoundNodeOrder : -1;
        var currentLiveSpan = cfg.IsBound ? l0.Processor.CurrentSpan : 0.0;
        NodeTrajectoryState refState = null;
        if (cfg.ReferenceNodeOrder >= 0 && _trajectories.TryGetValue(cfg.ReferenceNodeOrder, out var rs) && rs.Samples.Count > 0)
            refState = rs;

        var hasRegion = _selectionRegion.HasValue;
        var hasVisibleNonLive2D = snapshot.Nodes.Any(n => n.IsVisible && n.Kind != SkeletonNodeKind.Live2D && !IsIgnoredAutoSelectNode(n) && IsInsideSelectionRegionLocked(n));

        int bestOrder = -1;
        double bestScore = 0.0;
        double currentScore = 0.0;

        // 第一轮：优先评估画面内可见的角色/骨骼节点（若已框选区域，严格限定在框选区内），选择设备运动行程最大的节点
        if (hasVisibleNonLive2D)
        {
            foreach (var n in snapshot.Nodes)
            {
                if (!n.IsVisible || n.Kind == SkeletonNodeKind.Live2D || IsIgnoredAutoSelectNode(n))
                    continue;
                if (!IsInsideSelectionRegionLocked(n))
                    continue;
                if (n.Order == cfg.ReferenceNodeOrder)
                    continue;

                var liveSpan = n.Order == currentOrder ? currentLiveSpan : 0.0;
                var score = ComputeNodeDeviceStrokeScore(n, cfg, refState, liveSpan);
                if (n.Order == currentOrder)
                    currentScore = score;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestOrder = n.Order;
                }
            }
        }

        // 第二轮回退：未设置框选区时的纯 Live2D 参数场景或无可见节点时的 3D 节点
        if (bestOrder < 0 && !hasRegion)
        {
            foreach (var n in snapshot.Nodes)
            {
                if (hasVisibleNonLive2D && !n.IsVisible)
                    continue;
                if (IsIgnoredAutoSelectNode(n) || n.Order == cfg.ReferenceNodeOrder)
                    continue;

                var liveSpan = n.Order == currentOrder ? currentLiveSpan : 0.0;
                var score = ComputeNodeDeviceStrokeScore(n, cfg, refState, liveSpan);
                if (n.Order == currentOrder)
                    currentScore = score;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestOrder = n.Order;
                }
            }
        }

        if (bestOrder < 0 || bestScore <= 0.0)
            return -1;

        if (!cfg.IsBound)
        {
            _challengerOrder = -1;
            _challengerStreak = 0;
            return bestOrder;
        }

        if (bestOrder == currentOrder)
        {
            _challengerOrder = -1;
            _challengerStreak = 0;
            return -1;
        }

        if (immediateSwitch)
        {
            _challengerOrder = -1;
            _challengerStreak = 0;
            return bestOrder;
        }

        // 抗抖动滞回：新节点能让设备产生的行程评分必须明显更大（>= 1.35 倍）或当前节点已基本停动，并持续领先才切换
        var currentStalled = currentScore < bestScore * 0.20;
        var clearWinner = bestScore >= currentScore * AutoSwitchLeadRatio;
        if (!currentStalled && !clearWinner)
        {
            _challengerOrder = -1;
            _challengerStreak = 0;
            return -1;
        }

        if (_challengerOrder != bestOrder)
        {
            _challengerOrder = bestOrder;
            _challengerSinceUtc = nowUtc;
            _challengerStreak = 1;
            return -1;
        }

        _challengerStreak++;
        var heldSeconds = (nowUtc - _challengerSinceUtc).TotalSeconds;
        var requiredSeconds = currentStalled ? 0.35 : 0.90;
        var requiredStreak = currentStalled ? 2 : 4;
        if (heldSeconds >= requiredSeconds && _challengerStreak >= requiredStreak)
        {
            _challengerOrder = -1;
            _challengerStreak = 0;
            return bestOrder;
        }

        return -1;
    }

    /// <summary>
    /// 模拟 BoneMotionProcessor 的真实处理链（0.22Hz 高通去漂移 -> 按 L0 投影方向投影 -> 行程归一化 -> One Euro Filter 滤波），
    /// 评估候选节点实际能驱动设备跑出的有效运动行程：
    /// - 高频微抖/毛发布料颤动会被 One Euro Filter 显著衰减，设备行程利用率低，自动淘汰；
    /// - 单次瞬移/挥手尖峰后衰减的节点，归一化半幅被撑大导致后续行程利用率低，自动淘汰；
    /// - 与当前 L0 投影方向正交的运动投影幅度为 0，自动淘汰；
    /// - 真正大幅度、持续稳定往复的骨骼节点同时拥有高设备行程利用率与大物理往复幅值，获得最高评分。
    /// </summary>
    private double ComputeNodeDeviceStrokeScore(
        SkeletonNode node,
        AxisBindingConfig l0Config,
        NodeTrajectoryState refState,
        double existingExpandedSpan)
    {
        if (!_trajectories.TryGetValue(node.Order, out var st) || st.Samples.Count < 5)
            return 0.0;

        var n = st.Samples.Count;
        Span<NodeMotionSample> samples = n <= 96 ? stackalloc NodeMotionSample[n] : new NodeMotionSample[n];
        int idx = 0;
        foreach (var s in st.Samples)
            samples[idx++] = s;

        var rn = refState?.Samples.Count ?? 0;
        Span<NodeMotionSample> refSamples = rn > 0
            ? (rn <= 96 ? stackalloc NodeMotionSample[rn] : new NodeMotionSample[rn])
            : [];
        if (rn > 0)
        {
            int ri = 0;
            foreach (var rs in refState.Samples)
                refSamples[ri++] = rs;
        }

        Span<double> tSec = n <= 96 ? stackalloc double[n] : new double[n];
        Span<double> hx = n <= 96 ? stackalloc double[n] : new double[n];
        Span<double> hy = n <= 96 ? stackalloc double[n] : new double[n];
        Span<double> hz = n <= 96 ? stackalloc double[n] : new double[n];
        Span<double> proj = n <= 96 ? stackalloc double[n] : new double[n];

        var t0 = samples[0].TimeUtc;
        var mode = l0Config.ProjectionMode;
        var hasRef = refSamples.Length > 0;
        int refCursor = 0;

        double lowX = 0, lowY = 0, lowZ = 0;
        const double highPassTau = 1.0 / (2.0 * Math.PI * 0.22);

        for (int i = 0; i < n; i++)
        {
            var s = samples[i];
            tSec[i] = (s.TimeUtc - t0).TotalSeconds;
            var dt = i == 0 ? (1.0 / 30.0) : Math.Clamp(tSec[i] - tSec[i - 1], 1e-4, 0.5);

            double sx = s.X, sy = s.Y, sz = s.Z;
            if (hasRef)
            {
                while (refCursor + 1 < refSamples.Length && refSamples[refCursor + 1].TimeUtc <= s.TimeUtc)
                    refCursor++;
                var r = refSamples[refCursor];
                if (mode == MotionProjectionMode.DistanceToRef)
                {
                    var dx = s.X - r.X;
                    var dy = s.Y - r.Y;
                    var dz = s.Z - r.Z;
                    sx = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    sy = 0;
                    sz = 0;
                }
                else
                {
                    sx -= r.X;
                    sy -= r.Y;
                    sz -= r.Z;
                }
            }

            if (i == 0)
            {
                lowX = sx;
                lowY = sy;
                lowZ = sz;
            }
            else
            {
                var alpha = dt / (highPassTau + dt);
                lowX += alpha * (sx - lowX);
                lowY += alpha * (sy - lowY);
                lowZ += alpha * (sz - lowZ);
            }

            hx[i] = sx - lowX;
            hy[i] = sy - lowY;
            hz[i] = sz - lowZ;
        }

        double linearity = 1.0;
        if (mode == MotionProjectionMode.DistanceToRef && hasRef)
        {
            for (int i = 0; i < n; i++) proj[i] = hx[i];
        }
        else if (mode == MotionProjectionMode.VerticalY)
        {
            for (int i = 0; i < n; i++) proj[i] = hy[i];
        }
        else if (mode == MotionProjectionMode.HorizontalX)
        {
            for (int i = 0; i < n; i++) proj[i] = hx[i];
        }
        else if (mode == MotionProjectionMode.DepthZ)
        {
            for (int i = 0; i < n; i++) proj[i] = hz[i];
        }
        else
        {
            // AutoPrincipal: 3D PCA 主方向投影（与 BoneMotionProcessor 完全一致）
            double mx = 0, my = 0, mz = 0;
            for (int i = 0; i < n; i++)
            {
                mx += hx[i];
                my += hy[i];
                mz += hz[i];
            }
            mx /= n;
            my /= n;
            mz /= n;

            double cxx = 0, cxy = 0, cxz = 0, cyy = 0, cyz = 0, czz = 0;
            for (int i = 0; i < n; i++)
            {
                var dx = hx[i] - mx;
                var dy = hy[i] - my;
                var dz = hz[i] - mz;
                cxx += dx * dx;
                cxy += dx * dy;
                cxz += dx * dz;
                cyy += dy * dy;
                cyz += dy * dz;
                czz += dz * dz;
            }

            var trace = cxx + cyy + czz;
            if (!double.IsFinite(trace) || trace < 1e-10)
                return 0.0;

            double vx, vy, vz;
            if (cxx >= cyy && cxx >= czz) { vx = 1; vy = 0.01; vz = 0.01; }
            else if (cyy >= cxx && cyy >= czz) { vx = 0.01; vy = 1; vz = 0.01; }
            else { vx = 0.01; vy = 0.01; vz = 1; }

            for (int iter = 0; iter < 8; iter++)
            {
                var nx = cxx * vx + cxy * vy + cxz * vz;
                var ny = cxy * vx + cyy * vy + cyz * vz;
                var nz = cxz * vx + cyz * vy + czz * vz;
                var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len < 1e-12)
                    return 0.0;
                vx = nx / len;
                vy = ny / len;
                vz = nz / len;
            }

            var lambda = vx * (cxx * vx + cxy * vy + cxz * vz)
                       + vy * (cxy * vx + cyy * vy + cyz * vz)
                       + vz * (cxz * vx + cyz * vy + czz * vz);
            linearity = Math.Clamp(lambda / trace, 0.33, 1.0);

            for (int i = 0; i < n; i++)
                proj[i] = hx[i] * vx + hy[i] * vy + hz[i] * vz;
        }

        double windowMin = double.MaxValue;
        double windowMax = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            if (proj[i] < windowMin) windowMin = proj[i];
            if (proj[i] > windowMax) windowMax = proj[i];
        }

        var fullSpan = windowMax - windowMin;
        if (!double.IsFinite(fullSpan) || fullSpan < 1e-4)
            return 0.0;

        // 若该节点是当前已绑定节点，且处理器历史半幅已被更早尖峰拉大，则按真实设备归一化半幅评估其实际行程
        var effectiveSpan = existingExpandedSpan > fullSpan ? existingExpandedSpan : fullSpan;
        var center = 0.5 * (windowMin + windowMax);
        var halfSpan = 0.5 * effectiveSpan;
        var gain = Math.Clamp(l0Config.Gain, 0.2, 3.0);

        var filter = new OneEuroFilter();
        filter.ConfigureFromSmoothness(l0Config.Smoothness);

        var recentCutoff = tSec[n - 1] - AutoStrokeRecentWindowSeconds;
        var warmupIdx = Math.Min(2, n - 2);
        double recentFiltMin = double.MaxValue, recentFiltMax = double.MinValue;
        double recentRawMin = double.MaxValue, recentRawMax = double.MinValue;
        double minSx = double.MaxValue, maxSx = double.MinValue;
        double minSy = double.MaxValue, maxSy = double.MinValue;
        int recentCount = 0;

        for (int i = 0; i < n; i++)
        {
            var dt = i == 0 ? (1.0 / 30.0) : Math.Clamp(tSec[i] - tSec[i - 1], 1e-4, 0.5);
            var centered = ((proj[i] - center) / halfSpan) * gain;
            var normalized = Math.Clamp(0.5 + 0.5 * centered, 0.0, 1.0);
            var filtered = Math.Clamp(filter.Filter(normalized, dt), 0.0, 1.0);

            if (i >= warmupIdx && tSec[i] >= recentCutoff)
            {
                if (filtered < recentFiltMin) recentFiltMin = filtered;
                if (filtered > recentFiltMax) recentFiltMax = filtered;
                if (proj[i] < recentRawMin) recentRawMin = proj[i];
                if (proj[i] > recentRawMax) recentRawMax = proj[i];
                if (samples[i].IsVisible)
                {
                    if (samples[i].Sx < minSx) minSx = samples[i].Sx;
                    if (samples[i].Sx > maxSx) maxSx = samples[i].Sx;
                    if (samples[i].Sy < minSy) minSy = samples[i].Sy;
                    if (samples[i].Sy > maxSy) maxSy = samples[i].Sy;
                }
                recentCount++;
            }
        }

        if (recentCount < 2)
            return 0.0;

        // strokeUtil ∈ [0, 1]：经真实滤波后，设备实际能跑出的满行程占比（如 0.92 表示接近跑满设定上下限）
        var strokeUtil = Math.Clamp(recentFiltMax - recentFiltMin, 0.0, 1.0);
        if (strokeUtil < 0.08)
            return 0.0;

        var recentProjectedSpan = recentRawMax - recentRawMin;
        var recentScreenSpan = minSx <= maxSx
            ? Math.Sqrt((maxSx - minSx) * (maxSx - minSx) + (maxSy - minSy) * (maxSy - minSy))
            : 0.0;

        // 最低有效运动门槛，避免把几乎静止的微噪点放大
        if (node.IsVisible && node.Kind != SkeletonNodeKind.Live2D)
        {
            if (recentScreenSpan < 0.008 && recentProjectedSpan < 0.02)
                return 0.0;
        }
        else if (recentProjectedSpan < 0.02)
        {
            return 0.0;
        }

        // 综合评分 = 近期投影物理峰峰值 × (设备实际行程利用率)^2 × 主轴线性度权重
        return recentProjectedSpan * strokeUtil * strokeUtil * (0.45 + 0.55 * linearity);
    }

    private void HandleSampleReceived(BoneSamplePacket packet)
    {
        if (_disposed || packet == null || packet.Samples.Count == 0)
            return;

        Dictionary<DeviceAxis, double> nextLiveValues = null;
        bool shouldRelease = false;

        lock (_sync)
        {
            _lastPacketUtc = DateTime.UtcNow;
            _sampleCountWindow++;
            if (_rateWatch.ElapsedMilliseconds >= 1000)
            {
                _measuredSampleHz = _sampleCountWindow / Math.Max(0.1, _rateWatch.Elapsed.TotalSeconds);
                _sampleCountWindow = 0;
                _rateWatch.Restart();
            }

            var tSec = packet.TimestampMs / 1000.0;
            foreach (var sample in packet.Samples)
            {
                if (!_channels.TryGetValue(sample.Axis, out var ch) || !ch.Config.IsBound)
                    continue;

                var val = ch.Processor.Process(sample, tSec);
                ch.LatestValue = val;
                ch.HasSample = true;
            }

            if (!_drivingEnabled)
            {
                _isYielded = false;
                _yieldReason = string.Empty;
                shouldRelease = _ownedLiveValues != null;
            }
            else if (TryGetYieldReasonLocked(out var reason))
            {
                _isYielded = true;
                _yieldReason = reason;
                shouldRelease = _ownedLiveValues != null;
            }
            else
            {
                _isYielded = false;
                _yieldReason = string.Empty;

                var map = new Dictionary<DeviceAxis, double>();
                foreach (var ch in _channels.Values)
                {
                    if (!ch.Config.IsBound || !ch.HasSample)
                        continue;

                    if (DeviceAxis.TryParse(ch.Config.AxisName, out var axis))
                        map[axis] = ch.LatestValue;
                }

                if (map.Count > 0)
                {
                    _ownedLiveValues = map;
                    nextLiveValues = map;
                }
                else if (_ownedLiveValues != null)
                {
                    shouldRelease = true;
                }
            }

            if (shouldRelease)
                ReleaseHostControlLocked();
        }

        if (nextLiveValues != null)
            _host.ApplyLiveValues(nextLiveValues);

        var posHandler = BoundScreenPositionsUpdated;
        if (posHandler != null)
        {
            var nowMs = Environment.TickCount64;
            if (nowMs - _lastBoundScreenPushMs >= 14)
            {
                _lastBoundScreenPushMs = nowMs;
                Dictionary<int, (double Sx, double Sy)> screenMap = null;
                foreach (var s in packet.Samples)
                {
                    if (double.IsFinite(s.ScreenX) && double.IsFinite(s.ScreenY)
                        && s.ScreenX >= -0.05 && s.ScreenX <= 1.05
                        && s.ScreenY >= -0.05 && s.ScreenY <= 1.05)
                    {
                        screenMap ??= new Dictionary<int, (double Sx, double Sy)>(packet.Samples.Count);
                        screenMap[s.Order] = (s.ScreenX, s.ScreenY);
                    }
                }
                if (screenMap != null)
                    posHandler.Invoke(screenMap);
            }
        }

        PublishTelemetry(force: false);
    }

    private bool TryGetYieldReasonLocked(out string reason)
    {
        if (!_options.AutoYield)
        {
            reason = string.Empty;
            return false;
        }

        if (_host.IsVideoScriptPlaying)
        {
            reason = "视频脚本播放中";
            return true;
        }

        if (_host.IsAiControlActive)
        {
            reason = "AI 控制接管中";
            return true;
        }

        if (_host.IsExternalBridgeActive)
        {
            reason = "Buttplug / TCode UDP 接管中";
            return true;
        }

        if (_host.HasExternalOverride(_ownedLiveValues))
        {
            reason = "其他插件接管中";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private void ReleaseHostControlLocked()
    {
        if (_ownedLiveValues == null)
            return;

        var owned = _ownedLiveValues;
        _ownedLiveValues = null;
        _host.ReleaseLiveValues(owned);
    }

    private void HandleBridgeDisconnected(int pid)
    {
        if (_disposed)
            return;

        bool changed;
        lock (_sync)
        {
            if (pid > 0 && _latestSnapshot != null && _latestSnapshot.ProcessId > 0 && _latestSnapshot.ProcessId != pid)
                return;

            changed = ClearConnectionStateLocked();
        }

        if (changed)
        {
            Logger.Info("游戏已退出（收到桥接断开通知），已清理骨架状态并释放设备控制权");
            SnapshotUpdated?.Invoke(null);
            BindingsChanged?.Invoke();
            PublishTelemetry(force: true);
        }
    }

    private void HandleTransportError(string error)
    {
        lock (_sync)
            _lastError = error ?? string.Empty;

        PublishTelemetry(force: true);
    }

    private void CheckHeartbeatAndPublish()
    {
        if (_disposed)
            return;

        bool disconnected = false;
        lock (_sync)
        {
            if (_lastPacketUtc != DateTime.MinValue)
            {
                var elapsed = (DateTime.UtcNow - _lastPacketUtc).TotalSeconds;
                var pid = _latestSnapshot?.ProcessId ?? 0;
                var processDead = pid > 0 && !IsProcessAlive(pid);
                if (elapsed > 3.5 || processDead)
                    disconnected = ClearConnectionStateLocked();
            }
        }

        if (disconnected)
        {
            Logger.Info("游戏骨架桥接已断开，已清理骨架预览并释放设备控制权");
            SnapshotUpdated?.Invoke(null);
            BindingsChanged?.Invoke();
        }

        PublishTelemetry(force: true);
    }

    private bool ClearConnectionStateLocked()
    {
        var hadState = _latestSnapshot != null || _ownedLiveValues != null || _lastPacketUtc != DateTime.MinValue;
        _lastPacketUtc = DateTime.MinValue;
        _latestSnapshot = null;
        _measuredSampleHz = 0;
        _sampleCountWindow = 0;
        _lastAutoRestoredSceneKey = string.Empty;
        _isYielded = false;
        _yieldReason = string.Empty;
        _lastSceneName = string.Empty;
        _prevSnapshotOrders.Clear();
        _autoBoundOrder = -1;
        _selectionRegion = null;
        _autoSelectEnabled = _options.AutoSelectLongestTrajectory;
        ResetTrajectoryTrackingLocked();

        foreach (var ch in _channels.Values)
        {
            ch.Config.BoundNodeOrder = -1;
            ch.Config.BoundNodeName = string.Empty;
            ch.Config.BoundSkeleton = string.Empty;
            ch.Config.BoundAncestorChain = [];
            ch.Config.ReferenceNodeOrder = -1;
            ch.Config.ReferenceNodeName = string.Empty;
            ch.Config.ReferenceAncestorChain = [];
            ch.HasSample = false;
            ch.LatestValue = 0.5;
            ch.Processor.Reset();
        }

        ReleaseHostControlLocked();
        return hadState;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void PublishTelemetry(bool force)
    {
        if (!force && _telemetryWatch.ElapsedMilliseconds < 65)
            return;
        _telemetryWatch.Restart();

        GameSkeletonTelemetry telemetry;
        lock (_sync)
        {
            var connected = _listening && _lastPacketUtc != DateTime.MinValue && (DateTime.UtcNow - _lastPacketUtc).TotalSeconds <= 3.5;
            var outputs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var angles = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var ch in _channels.Values)
            {
                outputs[ch.Config.AxisName] = ch.LatestValue;
                angles[ch.Config.AxisName] = ch.Processor.PrincipalAngleDegrees;
            }

            var nodes = _latestSnapshot?.Nodes;
            var movingCount = nodes?.Count(n => n.Rate > 0.02) ?? 0;

            telemetry = new GameSkeletonTelemetry
            {
                IsEnabled = _drivingEnabled,
                IsBridgeConnected = connected,
                IsDriving = connected && _drivingEnabled && !_isYielded && _ownedLiveValues != null,
                IsAutoSelectActive = _autoSelectEnabled,
                IsYielded = _isYielded,
                YieldReason = _yieldReason,
                GameProcessId = _latestSnapshot?.ProcessId ?? 0,
                GameName = !string.IsNullOrWhiteSpace(_currentGameKey) ? _currentGameKey : (_latestSnapshot?.GameName ?? string.Empty),
                SceneName = _latestSnapshot?.SceneName ?? string.Empty,
                ActiveSource = _latestSnapshot?.ActiveSource ?? "none",
                NodeCount = nodes?.Count ?? 0,
                MovingNodeCount = movingCount,
                ScreenWidth = _latestSnapshot?.ScreenWidth ?? 0,
                ScreenHeight = _latestSnapshot?.ScreenHeight ?? 0,
                SampleRateHz = _measuredSampleHz,
                AxisOutputs = outputs,
                AxisPrincipalAngles = angles,
                ActiveProfileName = _activeProfileName,
                LastError = _lastError,
            };
        }

        TelemetryUpdated?.Invoke(telemetry);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _transport.SnapshotReceived -= HandleSnapshotReceived;
        _transport.SampleReceived -= HandleSampleReceived;
        _transport.BridgeDisconnected -= HandleBridgeDisconnected;
        _transport.ErrorOccurred -= HandleTransportError;
        StopListening();
        _transport.Dispose();
    }
}
