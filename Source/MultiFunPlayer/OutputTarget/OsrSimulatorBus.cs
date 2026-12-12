using MultiFunPlayer.Common;

namespace MultiFunPlayer.OutputTarget;

internal sealed record OsrSimulatorFrame(
    IReadOnlyDictionary<string, double> AxisValues,
    string LastTCodeCommand,
    int IntervalMs,
    long Sequence,
    double PacketsPerSecond,
    long TimestampTicks);

/// <summary>
/// 虚拟设备输出目标（<see cref="ViewModels.VirtualOutputTarget"/>）与 3D 模拟器视图之间的无阻塞实时数据总线。
/// 输出线程只负责覆盖最新快照，不直接调度 WPF UI 线程，确保高频输出（如 50~500Hz）零卡顿。
/// </summary>
internal sealed class OsrSimulatorBus
{
    private readonly object _lock = new();
    private readonly Dictionary<string, double> _latestValues = new(StringComparer.OrdinalIgnoreCase)
    {
        ["L0"] = 0.5,
        ["L1"] = 0.5,
        ["L2"] = 0.5,
        ["R0"] = 0.5,
        ["R1"] = 0.5,
        ["R2"] = 0.5,
        ["V0"] = 0.0,
        ["A0"] = 0.0,
    };

    private int _connectedTargetCount;
    private long _sequence;
    private string _lastTCode = string.Empty;
    private int _lastIntervalMs = 16;
    private long _lastTimestampTicks;

    // 用于平滑计算每秒报文速率（Hz）
    private long _rateWindowStartTicks = Environment.TickCount64;
    private int _rateWindowCount;
    private double _packetsPerSecond;

    public bool IsVirtualDeviceConnected => Volatile.Read(ref _connectedTargetCount) > 0;
    public int ConnectedVirtualTargetCount => Volatile.Read(ref _connectedTargetCount);

    public event Action ConnectionStateChanged;

    public void RegisterConnectedTarget()
    {
        Interlocked.Increment(ref _connectedTargetCount);
        ConnectionStateChanged?.Invoke();
    }

    public void UnregisterConnectedTarget()
    {
        var remaining = Interlocked.Decrement(ref _connectedTargetCount);
        if (remaining < 0)
            Interlocked.Exchange(ref _connectedTargetCount, 0);

        if (Volatile.Read(ref _connectedTargetCount) == 0)
        {
            lock (_lock)
            {
                _packetsPerSecond = 0;
                _rateWindowCount = 0;
            }
        }

        ConnectionStateChanged?.Invoke();
    }

    public void PublishVirtualFrame(IReadOnlyDictionary<DeviceAxis, double> values, string tcodeCommand, int intervalMs)
    {
        var now = Environment.TickCount64;
        lock (_lock)
        {
            if (values != null)
            {
                foreach (var (axis, val) in values)
                {
                    if (double.IsFinite(val))
                        _latestValues[axis.Name] = Math.Clamp(val, 0, 1);
                }
            }

            if (!string.IsNullOrWhiteSpace(tcodeCommand))
                _lastTCode = tcodeCommand.Trim();

            _lastIntervalMs = Math.Clamp(intervalMs, 0, 5000);
            _lastTimestampTicks = now;
            _sequence++;

            _rateWindowCount++;
            var elapsedMs = now - _rateWindowStartTicks;
            if (elapsedMs >= 500)
            {
                _packetsPerSecond = (_rateWindowCount * 1000.0) / elapsedMs;
                _rateWindowCount = 0;
                _rateWindowStartTicks = now;
            }
        }
    }

    public OsrSimulatorFrame GetLatestSnapshot()
    {
        lock (_lock)
        {
            var now = Environment.TickCount64;
            var pps = (now - _lastTimestampTicks) > 1200 ? 0.0 : _packetsPerSecond;
            return new OsrSimulatorFrame(
                new Dictionary<string, double>(_latestValues, StringComparer.OrdinalIgnoreCase),
                _lastTCode,
                _lastIntervalMs,
                _sequence,
                pps,
                _lastTimestampTicks);
        }
    }
}
