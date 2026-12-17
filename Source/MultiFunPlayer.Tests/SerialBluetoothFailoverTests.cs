using MultiFunPlayer.Common;
using MultiFunPlayer.OutputTarget;
using MultiFunPlayer.UI.Controls.ViewModels;
using Newtonsoft.Json.Linq;
using Stylet;
using Xunit;

namespace MultiFunPlayer.Tests;

public class SerialBluetoothFailoverTests
{
    [Fact]
    public void TryExtractBluetoothMac_ParsesSppComPortAndDeviceIds()
    {
        var sppComId = @"BTHENUM\{00001101-0000-1000-8000-00805F9B34FB}_LOCALMFG&0002\7&2D5BA91B&2&5CF15014D593_C00000000";
        Assert.True(SerialPortUtils.TryExtractBluetoothMac(sppComId, out var mac1));
        Assert.Equal(0x00005CF15014D593UL, mac1);
        Assert.Equal("5C:F1:50:14:D5:93", SerialPortUtils.FormatBluetoothMac(mac1));

        var devId = @"BTHENUM\DEV_5CF15014D593\7&85DA40A&2&BLUETOOTHDEVICE_5CF15014D593";
        Assert.True(SerialPortUtils.TryExtractBluetoothMac(devId, out var mac2));
        Assert.Equal(0x00005CF15014D593UL, mac2);

        // 传入 USB 串口或全零占位蓝牙虚拟串口时不应误判
        Assert.False(SerialPortUtils.TryExtractBluetoothMac(@"USB\VID_1A86&PID_7523\5&1234567&0&2", out _));
        Assert.False(SerialPortUtils.TryExtractBluetoothMac(@"BTHENUM\{00001101-0000-1000-8000-00805F9B34FB}_LOCALMFG&0000\7&2D5BA91B&2&000000000000_0000001B", out _));
        Assert.False(SerialPortUtils.TryExtractBluetoothMac(null, out _));
    }

    [Fact]
    public void SockAddrBth_HasExactWin32PackedSize30Bytes()
    {
        // <ws2bth.h> 中 SOCKADDR_BTH 使用 1 字节对齐：2 + 8 + 16 + 4 = 30 字节
        Assert.Equal(30, BluetoothRfcommTransport.SockAddrBthSize);
        // <bluetoothapis.h> 中 BLUETOOTH_DEVICE_INFO 在 x64 下精确 560 字节
        Assert.Equal(560, SerialPortUtils.BluetoothDeviceInfoSize);
    }

    [Fact]
    public void StartupConnectionSettings_PersistsUsbDisconnectBluetoothFallback()
    {
        var events = new EventAggregator();
        var vm = new StartupConnectionSettingsViewModel(events);
        Assert.True(vm.AutoFallbackToBluetoothOnUsbDisconnect);
        Assert.True(vm.BluetoothHotStandbyEnabled);

        vm.AutoFallbackToBluetoothOnUsbDisconnect = false;
        vm.BluetoothHotStandbyEnabled = false;
        var json = new JObject();
        vm.Handle(new SettingsMessage(json, SettingsAction.Saving));
        Assert.False(json.Value<bool>(nameof(StartupConnectionSettingsViewModel.AutoFallbackToBluetoothOnUsbDisconnect)));
        Assert.False(json.Value<bool>(nameof(StartupConnectionSettingsViewModel.BluetoothHotStandbyEnabled)));

        var loaded = new StartupConnectionSettingsViewModel(events);
        loaded.Handle(new SettingsMessage(json, SettingsAction.Loading));
        Assert.False(loaded.AutoFallbackToBluetoothOnUsbDisconnect);
        Assert.False(loaded.BluetoothHotStandbyEnabled);
    }

    [Fact]
    public void BluetoothRfcommTransport_NonBlockingConnectHandlesWsaWouldBlockWithoutZeroError()
    {
        var opts = new SerialPortOptions(
            "BT-TEST", 115200, System.IO.Ports.Parity.None, System.IO.Ports.StopBits.One,
            8, System.IO.Ports.Handshake.None, false, false, 250, 250, 4096, 2048,
            @"BTHENUM\DEV_000000000001");

        using var transport = new BluetoothRfcommTransport(0x000000000001UL, opts, allowAclResetOnRetry: false, connectTimeoutMs: 400);
        var ex = Record.Exception(() => transport.Open());
        Assert.NotNull(ex);
        // 关键回归断言：绝不能再因 P/Invoke WSAGetLastError() 丢失 WSAEWOULDBLOCK(10035) 而报“未知错误”
        Assert.DoesNotContain("未知错误", ex.Message);
    }

    [Fact]
    public void BluetoothRfcommTransport_RespectsCancellationPromptly()
    {
        var opts = new SerialPortOptions(
            "BT-CANCEL", 115200, System.IO.Ports.Parity.None, System.IO.Ports.StopBits.One,
            8, System.IO.Ports.Handshake.None, false, false, 250, 250, 4096, 2048,
            @"BTHENUM\DEV_000000000002");

        using var cts = new CancellationTokenSource(150);
        using var transport = new BluetoothRfcommTransport(0x000000000002UL, opts, allowAclResetOnRetry: false, connectTimeoutMs: 5000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = Record.Exception(() => transport.Open(cts.Token));
        sw.Stop();

        Assert.NotNull(ex);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected prompt cancellation, took {sw.ElapsedMilliseconds}ms");
    }
}
