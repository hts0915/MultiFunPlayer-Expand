using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MultiFunPlayer.GameSkeleton;

internal interface IGameSkeletonTransport : IDisposable
{
    event Action<SkeletonSnapshot> SnapshotReceived;
    event Action<BoneSamplePacket> SampleReceived;
    event Action<int> BridgeDisconnected;
    event Action<string> ErrorOccurred;

    bool IsRunning { get; }
    int DataPort { get; }
    int CommandPort { get; }

    void Start(int dataPort, int commandPort);
    void Stop();
    void SendSelect(string axis, int nodeOrder, int referenceOrder = -1);
    void SendUnbind(string axis);
    void SendClear();
    void SendRigSource(RigSourceMode mode);
    void SendReportHz(double hz);
    void SendSampleHz(double hz);
    void SendProbe(string axis, double seconds = 3.0);
}

/// <summary>
/// 本地 UDP 骨架桥接客户端：
/// 监听游戏内桥接插件发来的分片骨架树（type="rig"）与高频采样流（type="sample"），
/// 并向游戏内插件发送绑定/解绑/切换源/采样率/参数探针等控制命令。
/// </summary>
internal sealed class GameSkeletonUdpBridge : IGameSkeletonTransport
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly object _sync = new();
    private readonly RigSnapshotAssembler _assembler = new();

    private UdpClient _rxClient;
    private UdpClient _txClient;
    private CancellationTokenSource _cts;
    private Task _rxTask;

    public event Action<SkeletonSnapshot> SnapshotReceived;
    public event Action<BoneSamplePacket> SampleReceived;
    public event Action<int> BridgeDisconnected;
    public event Action<string> ErrorOccurred;

    public bool IsRunning { get; private set; }
    public int DataPort { get; private set; } = GameSkeletonOptions.DefaultDataPort;
    public int CommandPort { get; private set; } = GameSkeletonOptions.DefaultCommandPort;

    public void Start(int dataPort, int commandPort)
    {
        Stop();

        lock (_sync)
        {
            DataPort = Math.Clamp(dataPort, 1, 65535);
            CommandPort = Math.Clamp(commandPort, 1, 65535);
            _assembler.Reset();

            try
            {
                _rxClient = new UdpClient(new IPEndPoint(IPAddress.Loopback, DataPort));
                _rxClient.Client.ReceiveBufferSize = 1024 * 1024;
                _txClient = new UdpClient();
                _cts = new CancellationTokenSource();
                IsRunning = true;
                var token = _cts.Token;
                var client = _rxClient;
                _rxTask = Task.Run(() => ReceiveLoopAsync(client, token), token);
                Logger.Info("游戏骨架 UDP 桥接已启动: 接收 127.0.0.1:{0}, 指令 127.0.0.1:{1}", DataPort, CommandPort);
            }
            catch (Exception ex)
            {
                IsRunning = false;
                CleanupClientsLocked();
                var msg = $"无法监听 UDP 端口 {DataPort}: {ex.Message}";
                Logger.Error(ex, msg);
                ErrorOccurred?.Invoke(msg);
            }
        }
    }

    public void Stop()
    {
        Task rxTask;
        lock (_sync)
        {
            IsRunning = false;
            try { _cts?.Cancel(); } catch { }
            CleanupClientsLocked();
            rxTask = _rxTask;
            _rxTask = null;
        }

        if (rxTask != null)
        {
            try { rxTask.Wait(300); } catch { }
        }
    }

    private void CleanupClientsLocked()
    {
        try { _rxClient?.Close(); _rxClient?.Dispose(); } catch { }
        try { _txClient?.Close(); _txClient?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _rxClient = null;
        _txClient = null;
        _cts = null;
    }

    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await client.ReceiveAsync(token).ConfigureAwait(false);
                if (result.Buffer.Length == 0)
                    continue;

                var json = Encoding.UTF8.GetString(result.Buffer);
                ProcessDatagram(json);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (token.IsCancellationRequested || ex.SocketErrorCode == SocketError.Interrupted)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "解析游戏骨架 UDP 数据包失败");
            }
        }
    }

    internal void ProcessDatagram(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;

        JObject obj;
        try
        {
            obj = JObject.Parse(json);
        }
        catch
        {
            return;
        }

        var type = obj.Value<string>("type");
        if (string.Equals(type, "bye", StringComparison.OrdinalIgnoreCase))
        {
            BridgeDisconnected?.Invoke(obj.Value<int?>("pid") ?? 0);
            return;
        }

        if (string.Equals(type, "sample", StringComparison.OrdinalIgnoreCase))
        {
            var packet = ParseSamplePacket(obj);
            if (packet != null)
                SampleReceived?.Invoke(packet);
            return;
        }

        if (string.Equals(type, "rig", StringComparison.OrdinalIgnoreCase) || obj.ContainsKey("b"))
        {
            var snapshot = _assembler.Feed(obj);
            if (snapshot != null)
                SnapshotReceived?.Invoke(snapshot);
        }
    }

    internal static BoneSamplePacket ParseSamplePacket(JObject obj)
    {
        if (obj["n"] is not JArray arr || arr.Count == 0)
            return null;

        var tMs = obj.Value<double?>("t") ?? 0;
        var list = new List<BoneAxisSample>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JObject jo)
                continue;

            var axis = jo.Value<string>("a");
            if (string.IsNullOrWhiteSpace(axis))
                continue;

            var hasRef = jo.ContainsKey("rx");
            list.Add(new BoneAxisSample(
                Axis: axis.ToUpperInvariant(),
                Order: jo.Value<int?>("i") ?? -1,
                X: jo.Value<double?>("x") ?? 0,
                Y: jo.Value<double?>("y") ?? 0,
                Z: jo.Value<double?>("z") ?? 0,
                ScreenX: jo.Value<double?>("sx") ?? 0,
                ScreenY: jo.Value<double?>("sy") ?? 0,
                HasReference: hasRef,
                RefX: hasRef ? (jo.Value<double?>("rx") ?? 0) : 0,
                RefY: hasRef ? (jo.Value<double?>("ry") ?? 0) : 0,
                RefZ: hasRef ? (jo.Value<double?>("rz") ?? 0) : 0));
        }

        return list.Count == 0 ? null : new BoneSamplePacket { TimestampMs = tMs, Samples = list };
    }

    public void SendSelect(string axis, int nodeOrder, int referenceOrder = -1)
    {
        var payload = new JObject
        {
            ["cmd"] = "select",
            ["axis"] = axis.ToUpperInvariant(),
            ["node"] = nodeOrder,
            ["ref"] = referenceOrder,
        };
        SendCommand(payload);
    }

    public void SendUnbind(string axis)
    {
        SendCommand(new JObject
        {
            ["cmd"] = "unbind",
            ["axis"] = axis.ToUpperInvariant(),
        });
    }

    public void SendClear() => SendCommand(new JObject { ["cmd"] = "clear" });

    public void SendRigSource(RigSourceMode mode)
    {
        var name = mode switch
        {
            RigSourceMode.Auto => "auto",
            RigSourceMode.Spine => "spine",
            RigSourceMode.Transform => "transform",
            RigSourceMode.Live2D => "live2d",
            _ => "all",
        };
        SendCommand(new JObject { ["cmd"] = "rig_source", ["mode"] = name });
    }

    public void SendReportHz(double hz) => SendCommand(new JObject
    {
        ["cmd"] = "report_hz",
        ["hz"] = Math.Clamp(hz, 0.5, 30.0),
    });

    public void SendSampleHz(double hz) => SendCommand(new JObject
    {
        ["cmd"] = "sample_hz",
        ["hz"] = Math.Clamp(hz, 10.0, 240.0),
    });

    public void SendProbe(string axis, double seconds = 3.0) => SendCommand(new JObject
    {
        ["cmd"] = "probe",
        ["axis"] = axis.ToUpperInvariant(),
        ["sec"] = Math.Clamp(seconds, 0.5, 15.0),
    });

    private void SendCommand(JObject payload)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
            lock (_sync)
            {
                if (_txClient == null)
                    return;

                _txClient.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, CommandPort));
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "发送游戏骨架 UDP 指令失败");
        }
    }

    public void Dispose() => Stop();
}

/// <summary>
/// 多分片骨架快照重组器（支持单包与多包 seq/part/of 协议）。
/// </summary>
internal sealed class RigSnapshotAssembler
{
    private int _currentSeq = -1;
    private int _expectedParts;
    private readonly Dictionary<int, JObject> _parts = [];

    public void Reset()
    {
        _currentSeq = -1;
        _expectedParts = 0;
        _parts.Clear();
    }

    public SkeletonSnapshot Feed(JObject obj)
    {
        var seq = obj.Value<int?>("seq") ?? obj.Value<int?>("s") ?? 0;
        var part = obj.Value<int?>("part") ?? obj.Value<int?>("p") ?? 0;
        var of = Math.Max(1, obj.Value<int?>("of") ?? 1);

        if (of == 1)
            return BuildSnapshot(seq, [obj]);

        if (seq < _currentSeq)
            return null;

        if (seq > _currentSeq)
        {
            _currentSeq = seq;
            _expectedParts = of;
            _parts.Clear();
        }

        _parts[part] = obj;
        if (_parts.Count < _expectedParts)
            return null;

        var ordered = new List<JObject>(_expectedParts);
        for (int i = 0; i < _expectedParts; i++)
        {
            if (!_parts.TryGetValue(i, out var p))
                return null;
            ordered.Add(p);
        }

        _parts.Clear();
        return BuildSnapshot(seq, ordered);
    }

    private static SkeletonSnapshot BuildSnapshot(int seq, IReadOnlyList<JObject> parts)
    {
        var nodes = new List<SkeletonNode>();
        var last = parts[^1];

        foreach (var part in parts)
        {
            if (part["b"] is not JArray arr)
                continue;

            foreach (var item in arr)
            {
                if (item is not JObject jo)
                    continue;

                var kindRaw = jo.Value<int?>("k") ?? 1;
                var kind = Enum.IsDefined(typeof(SkeletonNodeKind), kindRaw)
                    ? (SkeletonNodeKind)kindRaw
                    : SkeletonNodeKind.Transform;

                nodes.Add(new SkeletonNode(
                    Order: jo.Value<int?>("i") ?? -1,
                    Skeleton: jo.Value<string>("sk") ?? string.Empty,
                    Name: jo.Value<string>("n") ?? string.Empty,
                    Slot: jo.Value<string>("s") ?? string.Empty,
                    ParentOrder: jo.Value<int?>("p") ?? -1,
                    Depth: jo.Value<int?>("d") ?? 0,
                    Kind: kind,
                    Rate: jo.Value<double?>("r") ?? jo.Value<double?>("t") ?? 0,
                    X: jo.Value<double?>("x") ?? 0,
                    Y: jo.Value<double?>("y") ?? 0,
                    Z: jo.Value<double?>("z") ?? 0,
                    ScreenX: jo.Value<double?>("sx") ?? 0,
                    ScreenY: jo.Value<double?>("sy") ?? 0,
                    IsVisible: (jo.Value<int?>("v") ?? 0) != 0));
            }
        }

        var picks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (last["picks"] is JObject picksObj)
        {
            foreach (var prop in picksObj.Properties())
            {
                if (prop.Value.Type == JTokenType.Integer)
                    picks[prop.Name.ToUpperInvariant()] = prop.Value.Value<int>();
            }
        }

        return new SkeletonSnapshot
        {
            Sequence = seq,
            ProcessId = last.Value<int?>("pid") ?? 0,
            GameName = last.Value<string>("game") ?? string.Empty,
            SceneName = last.Value<string>("scene") ?? string.Empty,
            ScreenWidth = last.Value<int?>("sw") ?? 0,
            ScreenHeight = last.Value<int?>("sh") ?? 0,
            ActiveSource = last.Value<string>("src") ?? "none",
            Nodes = nodes,
            BoundPicks = picks,
            ReceivedAtUtc = DateTime.UtcNow,
        };
    }
}
