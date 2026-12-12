using MultiFunPlayer.Common;
using MultiFunPlayer.OutputTarget;
using MultiFunPlayer.OutputTarget.ViewModels;
using MultiFunPlayer.UI.Controls.ViewModels;
using Stylet;
using System.IO;
using Xunit;

namespace MultiFunPlayer.Tests;

public class OsrSimulatorAndVirtualOutputTests
{
    [Fact]
    public void SimulatorBus_TracksConnectionsAndLatestFrames()
    {
        var bus = new OsrSimulatorBus();
        var stateChangedCount = 0;
        bus.ConnectionStateChanged += () => stateChangedCount++;

        Assert.False(bus.IsVirtualDeviceConnected);
        Assert.Equal(0, bus.ConnectedVirtualTargetCount);

        bus.RegisterConnectedTarget();
        Assert.True(bus.IsVirtualDeviceConnected);
        Assert.Equal(1, bus.ConnectedVirtualTargetCount);
        Assert.Equal(1, stateChangedCount);

        var values = new Dictionary<DeviceAxis, double>
        {
            [DeviceAxis.Parse("L0")] = 0.75,
            [DeviceAxis.Parse("R0")] = 0.25,
            [DeviceAxis.Parse("R2")] = 1.5, // 超界值应自动钳制到 1.0
        };
        bus.PublishVirtualFrame(values, "L07500I16 R02500I16 R29999I16\n", 16);

        var snap = bus.GetLatestSnapshot();
        Assert.Equal(0.75, snap.AxisValues["L0"], precision: 4);
        Assert.Equal(0.25, snap.AxisValues["R0"], precision: 4);
        Assert.Equal(1.0, snap.AxisValues["R2"], precision: 4);
        Assert.Equal("L07500I16 R02500I16 R29999I16", snap.LastTCodeCommand);
        Assert.Equal(16, snap.IntervalMs);
        Assert.Equal(1, snap.Sequence);

        bus.UnregisterConnectedTarget();
        Assert.False(bus.IsVirtualDeviceConnected);
        Assert.Equal(0, bus.ConnectedVirtualTargetCount);
        Assert.Equal(2, stateChangedCount);
    }

    [Fact]
    public async Task VirtualOutputTarget_ConnectsStreamsTCodeAndDisconnectsCleanly()
    {
        var bus = new OsrSimulatorBus();
        var events = new EventAggregator();
        var valueProvider = new StubAxisValueProvider(new Dictionary<string, double>
        {
            ["L0"] = 0.80,
            ["L1"] = 0.35,
            ["R0"] = 0.65,
        });

        var target = new VirtualOutputTarget(0, events, valueProvider, bus);
        Assert.Equal("虚拟设备", target.Name);
        Assert.Equal(ConnectionStatus.Disconnected, target.Status);

        await target.ConnectAsync(ConnectionType.Manual);
        await target.WaitForStatus([ConnectionStatus.Connected], new CancellationTokenSource(3000).Token);

        Assert.True(target.IsConnected);
        Assert.True(bus.IsVirtualDeviceConnected);

        // 等待至少收到若干帧虚拟设备 TCode 输出
        var deadline = Environment.TickCount64 + 2000;
        OsrSimulatorFrame snap = null;
        while (Environment.TickCount64 < deadline)
        {
            snap = bus.GetLatestSnapshot();
            if (snap.Sequence >= 2 && !string.IsNullOrWhiteSpace(snap.LastTCodeCommand))
                break;
            await Task.Delay(20);
        }

        Assert.NotNull(snap);
        Assert.True(snap.Sequence >= 2, $"Expected at least 2 frames published, got {snap.Sequence}");
        Assert.Contains("L0", snap.LastTCodeCommand);
        Assert.Equal(0.80, snap.AxisValues["L0"], precision: 2);
        Assert.Equal(0.35, snap.AxisValues["L1"], precision: 2);
        Assert.Equal(0.65, snap.AxisValues["R0"], precision: 2);

        await target.DisconnectAsync();
        await target.WaitForStatus([ConnectionStatus.Disconnected], new CancellationTokenSource(3000).Token);

        Assert.True(target.IsDisconnected);
        Assert.False(bus.IsVirtualDeviceConnected);
    }

    [Fact]
    public void SimulatorAssets_OfflineIndexAndOsrEmuBundleExistInOutput()
    {
        var dir = OsrSimulatorViewModel.ResolveSimulatorAssetsDirectory();
        Assert.True(Directory.Exists(dir), $"Simulator assets dir missing: {dir}");
        Assert.True(File.Exists(Path.Combine(dir, "index.html")), "index.html missing from Assets/Simulator");
        Assert.True(File.Exists(Path.Combine(dir, "osr-emu.dist.module.min.js")), "osr-emu bundle missing from Assets/Simulator");
        Assert.True(File.Exists(Path.Combine(dir, "ofs-sleeve.min.js")), "ofs-sleeve bundle missing from Assets/Simulator");
    }

    private sealed class StubAxisValueProvider(Dictionary<string, double> values) : IDeviceAxisValueProvider
    {
        public double GetValue(DeviceAxis axis)
            => values.TryGetValue(axis.Name, out var v) ? v : axis.DefaultValue;

        public void BeginEventPolling(object context) { }
        public void EndEventPolling(object context) { }
        public (DeviceAxis, DeviceAxisValueEvent) WaitForEventAny(IReadOnlyList<DeviceAxis> axes, object context, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public ValueTask<(DeviceAxis, DeviceAxisValueEvent)> WaitForEventAnyAsync(IReadOnlyList<DeviceAxis> axes, object context, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public (bool, DeviceAxisValueEvent) WaitForEvent(DeviceAxis axis, object context, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public ValueTask<(bool, DeviceAxisValueEvent)> WaitForEventAsync(DeviceAxis axis, object context, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
