using MultiFunPlayer.TCodeServer;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace MultiFunPlayer.Tests;

public class TCodeUdpServerTests
{
    [Fact]
    public void Parser_ParsesMultiAxisIntervalsSpeedsAndStop()
    {
        var result = TCodeCommandParser.Parse("L09999I20 L15000I25 R10000I20 R0500S200 V0999\n");
        Assert.False(result.IsStopRequested);
        Assert.Equal(5, result.Commands.Count);

        Assert.Equal("L0", result.Commands[0].AxisName);
        Assert.Equal(1.0, result.Commands[0].Position, precision: 4);
        Assert.Equal(0.020, result.Commands[0].DurationSeconds!.Value, precision: 4);

        Assert.Equal("L1", result.Commands[1].AxisName);
        Assert.Equal(0.5, result.Commands[1].Position, precision: 3);
        Assert.Equal(0.025, result.Commands[1].DurationSeconds!.Value, precision: 4);

        Assert.Equal("R1", result.Commands[2].AxisName);
        Assert.Equal(0.0, result.Commands[2].Position, precision: 4);

        Assert.Equal("R0", result.Commands[3].AxisName);
        Assert.Equal(0.5, result.Commands[3].Position, precision: 2);
        Assert.Null(result.Commands[3].DurationSeconds);
        Assert.Equal(2.0, result.Commands[3].SpeedPerSecond!.Value, precision: 4);

        Assert.Equal("V0", result.Commands[4].AxisName);
        Assert.Equal(1.0, result.Commands[4].Position, precision: 4);

        var stopResult = TCodeCommandParser.Parse("DSTOP\n");
        Assert.True(stopResult.IsStopRequested);
    }

    [Fact]
    public async Task UdpServer_ReceivesMultiAxisPacketsAndHandlesDStopAndHotReload()
    {
        var sink = new FakeTCodeSink();
        using var server = new TCodeUdpServer(sink);

        // 端口 0 由系统分配空闲端口，避免与本机其他服务冲突
        server.Start(new TCodeUdpServerOptions
        {
            Port = 0,
            AllowedAxes = ["L0", "L1", "R1"],
            AutoTakeover = true,
            IdleRestoreSeconds = 0,
        });

        Assert.True(server.IsRunning);
        Assert.True(server.Port > 0);

        using var sender = new UdpClient();
        var endpoint = new IPEndPoint(IPAddress.Loopback, server.Port);
        var payload = Encoding.UTF8.GetBytes("L07500I20 L12500I20 R18000I20\n");
        await sender.SendAsync(payload, payload.Length, endpoint);

        // 等待异步接收处理完成
        var deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline && sink.Applied.Count < 3)
            await Task.Delay(15);

        Assert.Equal(3, sink.Applied.Count);
        Assert.True(sink.HasTakenOverAxes);
        Assert.Contains("L0", sink.ActiveAxisNames);
        Assert.Contains("L1", sink.ActiveAxisNames);
        Assert.Contains("R1", sink.ActiveAxisNames);

        // 热更新允许轴：取消勾选 R1，不需要重启 UDP 服务
        server.UpdateOptions(new TCodeUdpServerOptions
        {
            Port = server.Port,
            AllowedAxes = ["L0", "L1"],
            AutoTakeover = true,
            IdleRestoreSeconds = 0,
        });
        Assert.DoesNotContain("R1", sink.ActiveAxisNames);

        // 发送 DSTOP 立即释放控制权
        var stopPayload = Encoding.UTF8.GetBytes("DSTOP\n");
        await sender.SendAsync(stopPayload, stopPayload.Length, endpoint);

        deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline && sink.HasTakenOverAxes)
            await Task.Delay(15);

        Assert.False(sink.HasTakenOverAxes);
        server.Stop();
        Assert.False(server.IsRunning);
    }

    private sealed class FakeTCodeSink : ITCodeAxisSink
    {
        private readonly object _lock = new();
        private HashSet<string> _allowed = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);

        public List<(string Axis, double Pos, double? Dur)> Applied { get; } = [];
        public bool HasTakenOverAxes { get { lock (_lock) return _taken.Count > 0; } }
        public IReadOnlyList<string> ActiveAxisNames { get { lock (_lock) return _taken.ToList(); } }

        public void Configure(TCodeUdpServerOptions options)
        {
            lock (_lock)
            {
                _allowed = new HashSet<string>(options.AllowedAxes ?? [], StringComparer.OrdinalIgnoreCase);
                _taken.RemoveWhere(a => !_allowed.Contains(a));
            }
        }

        public bool ApplyAxis(string axisName, double position, double? durationSeconds, double? speedPerSecond)
        {
            lock (_lock)
            {
                if (!_allowed.Contains(axisName))
                    return false;
                _taken.Add(axisName);
                Applied.Add((axisName, position, durationSeconds));
                return true;
            }
        }

        public void ReleaseAll()
        {
            lock (_lock)
                _taken.Clear();
        }

        public bool TryTakeBackForOwnPlayback() => false;
    }
}
