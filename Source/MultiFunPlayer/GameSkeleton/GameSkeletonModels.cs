namespace MultiFunPlayer.GameSkeleton;

internal enum RigSourceMode
{
    All,
    Auto,
    Spine,
    Transform,
    Live2D,
}

internal enum SkeletonNodeKind
{
    Spine = 0,
    Transform = 1,
    Live2D = 2,
}

internal enum MotionProjectionMode
{
    AutoPrincipal,
    VerticalY,
    HorizontalX,
    DepthZ,
    DistanceToRef,
}

internal sealed record SkeletonNode(
    int Order,
    string Skeleton,
    string Name,
    string Slot,
    int ParentOrder,
    int Depth,
    SkeletonNodeKind Kind,
    double Rate,
    double X,
    double Y,
    double Z,
    double ScreenX,
    double ScreenY,
    bool IsVisible);

internal sealed class SkeletonSnapshot
{
    public int Sequence { get; init; }
    public int ProcessId { get; init; }
    public string GameName { get; init; } = string.Empty;
    public string SceneName { get; init; } = string.Empty;
    public int ScreenWidth { get; init; }
    public int ScreenHeight { get; init; }
    public string ActiveSource { get; init; } = "none";
    public IReadOnlyList<SkeletonNode> Nodes { get; init; } = [];
    public IReadOnlyDictionary<string, int> BoundPicks { get; init; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    public DateTime ReceivedAtUtc { get; init; } = DateTime.UtcNow;
}

internal readonly record struct BoneAxisSample(
    string Axis,
    int Order,
    double X,
    double Y,
    double Z,
    double ScreenX,
    double ScreenY,
    bool HasReference,
    double RefX,
    double RefY,
    double RefZ);

internal sealed class BoneSamplePacket
{
    public double TimestampMs { get; init; }
    public IReadOnlyList<BoneAxisSample> Samples { get; init; } = [];
}

internal sealed class AxisBindingConfig
{
    public string AxisName { get; init; } = "L0";
    public int BoundNodeOrder { get; set; } = -1;
    public string BoundNodeName { get; set; } = string.Empty;
    public string BoundSkeleton { get; set; } = string.Empty;
    public IReadOnlyList<string> BoundAncestorChain { get; set; } = [];

    public int ReferenceNodeOrder { get; set; } = -1;
    public string ReferenceNodeName { get; set; } = string.Empty;
    public IReadOnlyList<string> ReferenceAncestorChain { get; set; } = [];

    public MotionProjectionMode ProjectionMode { get; set; } = MotionProjectionMode.AutoPrincipal;
    public bool Invert { get; set; }
    public double Smoothness { get; set; } = 0.45;
    public double Gain { get; set; } = 1.0;
    public double MinOutput { get; set; } = 0.05;
    public double MaxOutput { get; set; } = 0.95;

    public bool IsBound => BoundNodeOrder >= 0;

    public AxisBindingConfig Clone() => new()
    {
        AxisName = AxisName,
        BoundNodeOrder = BoundNodeOrder,
        BoundNodeName = BoundNodeName,
        BoundSkeleton = BoundSkeleton,
        BoundAncestorChain = [.. BoundAncestorChain],
        ReferenceNodeOrder = ReferenceNodeOrder,
        ReferenceNodeName = ReferenceNodeName,
        ReferenceAncestorChain = [.. ReferenceAncestorChain],
        ProjectionMode = ProjectionMode,
        Invert = Invert,
        Smoothness = Smoothness,
        Gain = Gain,
        MinOutput = MinOutput,
        MaxOutput = MaxOutput,
    };
}

internal sealed class GameSkeletonOptions
{
    public const int DefaultDataPort = 8910;
    public const int DefaultCommandPort = 8911;

    public int DataPort { get; init; } = DefaultDataPort;
    public int CommandPort { get; init; } = DefaultCommandPort;
    public RigSourceMode RigSourceMode { get; init; } = RigSourceMode.All;
    public double SnapshotHz { get; init; } = 12.0;
    public double SampleHz { get; init; } = 120.0;
    public bool AutoYield { get; init; } = true;
    public bool AutoRestoreProfiles { get; init; } = true;
    public bool AutoSelectLongestTrajectory { get; init; } = true;
}

internal sealed class GameSkeletonTelemetry
{
    public bool IsEnabled { get; init; }
    public bool IsBridgeConnected { get; init; }
    public bool IsDriving { get; init; }
    public bool IsAutoSelectActive { get; init; }
    public bool IsYielded { get; init; }
    public string YieldReason { get; init; } = string.Empty;
    public int GameProcessId { get; init; }
    public string GameName { get; init; } = string.Empty;
    public string SceneName { get; init; } = string.Empty;
    public string ActiveSource { get; init; } = "none";
    public int NodeCount { get; init; }
    public int MovingNodeCount { get; init; }
    public int ScreenWidth { get; init; }
    public int ScreenHeight { get; init; }
    public double SampleRateHz { get; init; }
    public IReadOnlyDictionary<string, double> AxisOutputs { get; init; } = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, double> AxisPrincipalAngles { get; init; } = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    public string ActiveProfileName { get; init; } = string.Empty;
    public string LastError { get; init; } = string.Empty;
}

internal sealed record UnityGameEntry(
    string Name,
    string ExecutablePath,
    string Architecture,
    string EngineKind,
    bool IsSupported,
    string AnimationHints);
