using MultiFunPlayer.Buttplug;
using MultiFunPlayer.Common;
using Newtonsoft.Json.Linq;
using System.Net.WebSockets;
using System.Text;

namespace MultiFunPlayer.Tests;

public sealed class ButtplugHotReloadTests
{
    private sealed class FakeButtplugSink : IButtplugAxisSink
    {
        public string DeviceName { get; private set; } = "OSR6";
        public IReadOnlyList<ButtplugActuator> Actuators { get; private set; } = [];
        public bool HasTakenOverAxes { get; private set; }
        public IReadOnlyList<string> SkippedAxes => [];

        public ButtplugServerOptions LastOptions { get; private set; }
        public List<(int Index, double Position, double Duration)> LinearCalls { get; } = [];

        public void Configure(ButtplugServerOptions options)
        {
            LastOptions = options;
            DeviceName = options.DeviceName;
            // 用伪执行器计数模拟已暴露轴数（避免触发 DeviceAxis 全局静态初始化）
            Actuators = options.ExposedAxes
                .Select((_, idx) => new ButtplugActuator(null, ButtplugActuatorKind.Linear, idx))
                .ToList();
        }

        public bool ApplyLinear(int index, double position, double durationSeconds)
        {
            if (index < 0 || index >= Actuators.Count)
                return false;

            HasTakenOverAxes = LastOptions?.AutoTakeover ?? false;
            LinearCalls.Add((index, position, durationSeconds));
            return true;
        }

        public bool ApplyRotate(int index, double speed, bool clockwise) => false;
        public bool ApplyScalar(int index, double value) => false;
        public void ReleaseAll() => HasTakenOverAxes = false;
        public bool TryTakeBackForOwnPlayback() => false;
        public string DescribeStatus() => string.Empty;
    }

    [Fact]
    public async Task UpdateOptions_PushesDeviceRefreshAndAppliesImmediatelyWithoutDisconnect()
    {
        var sink = new FakeButtplugSink();
        using var server = new ButtplugServer(sink);
        server.Start(new ButtplugServerOptions(
            Port: 0,
            ServerName: "MultiFunPlayer",
            DeviceName: "OSR6",
            ExposedAxes: ["L0"],
            AutoTakeover: true,
            IdleRestoreSeconds: 0,
            ForceCompat: false,
            RotateAsLinear: true));

        Assert.True(server.IsRunning);
        Assert.True(server.Port > 0);

        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        await ws.ConnectAsync(new Uri(server.ListenAddress), CancellationToken.None);

        async Task SendAsync(string json)
            => await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

        async Task<JArray> ReceiveAsync()
        {
            var buf = new byte[16 * 1024];
            var sb = new StringBuilder();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var r = await ws.ReceiveAsync(buf, cts.Token);
                sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                if (r.EndOfMessage)
                    return JArray.Parse(sb.ToString());
            }
        }

        // 1. 握手（v2 格式不访问 actuator.Axis.Name，完整测试热更新广播流程）
        await SendAsync("""[{"RequestServerInfo":{"Id":1,"ClientName":"HotReloadTest","MessageVersion":2}}]""");
        var info = await ReceiveAsync();
        Assert.NotNull(info[0]["ServerInfo"]);

        // 2. 初始只有 1 个轴（索引 1 的 LinearCmd 应被忽略）
        await SendAsync("""[{"LinearCmd":{"Id":2,"DeviceIndex":0,"Vectors":[{"Index":1,"Position":0.8,"Duration":200}]}}]""");
        var ok1 = await ReceiveAsync();
        Assert.NotNull(ok1[0]["Ok"]);
        Assert.Empty(sink.LinearCalls);

        // 3. 热更新：新增第二个轴 + 改设备名 + 关闭自动接管（不断开连接）
        server.UpdateOptions(new ButtplugServerOptions(
            Port: server.Port,
            ServerName: "MultiFunPlayer",
            DeviceName: "OSR6-Live",
            ExposedAxes: ["L0", "R0"],
            AutoTakeover: false,
            IdleRestoreSeconds: 5,
            ForceCompat: false,
            RotateAsLinear: true));

        // 已连客户端立即收到 DeviceRemoved → DeviceAdded
        var removed = await ReceiveAsync();
        Assert.NotNull(removed[0]["DeviceRemoved"]);
        Assert.Equal(0, removed[0]["DeviceRemoved"]!.Value<int>("DeviceIndex"));

        var added = await ReceiveAsync();
        var addedBody = (JObject)added[0]["DeviceAdded"]!;
        Assert.Equal("OSR6-Live", addedBody.Value<string>("DeviceName"));
        Assert.Equal(2, addedBody["DeviceMessages"]!["LinearCmd"]!.Value<int>("FeatureCount"));

        // 4. 下一条指令立刻生效，索引 1 命中新暴露的第二个轴，且连接始终保持 Open
        await SendAsync("""[{"LinearCmd":{"Id":3,"DeviceIndex":0,"Vectors":[{"Index":1,"Position":0.65,"Duration":150}]}}]""");
        var ok2 = await ReceiveAsync();
        Assert.NotNull(ok2[0]["Ok"]);
        Assert.Single(sink.LinearCalls);
        Assert.Equal(1, sink.LinearCalls[0].Index);
        Assert.Equal(0.65, sink.LinearCalls[0].Position, 3);
        Assert.False(sink.HasTakenOverAxes);
        Assert.Equal(WebSocketState.Open, ws.State);
    }
}
