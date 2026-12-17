using MultiFunPlayer.Common;
using MultiFunPlayer.UI;
using Newtonsoft.Json.Linq;
using NLog;
using Stylet;
using System.ComponentModel;

namespace MultiFunPlayer.OutputTarget.ViewModels;

/// <summary>
/// 「虚拟设备」输出目标：不连接任何物理串口 / WiFi / 蓝牙，直接走完整的 MultiFunPlayer 轴管线与 TCode 编码，
/// 并将实时输出推送到内置 3D 模拟器（<see cref="OsrSimulatorBus"/>）。
/// 用于无硬件测试视频脚本、脚本预设、Ayva 随机、AI 控制、Buttplug 与音频律动全流程。
/// </summary>
[DisplayName("虚拟设备")]
internal sealed class VirtualOutputTarget(
    int instanceIndex,
    IEventAggregator eventAggregator,
    IDeviceAxisValueProvider valueProvider,
    OsrSimulatorBus simulatorBus)
    : ThreadAbstractOutputTarget(instanceIndex, eventAggregator, valueProvider)
{
    public override ConnectionStatus Status { get; protected set; }
    public bool IsConnected => Status == ConnectionStatus.Connected;
    public bool IsDisconnected => Status == ConnectionStatus.Disconnected;
    public bool IsConnectBusy => Status is ConnectionStatus.Connecting or ConnectionStatus.Disconnecting;
    public bool CanToggleConnect => !IsConnectBusy;

    public string LastTCodeCommand { get; private set; } = "（未连接）";
    public double OutputRateHz { get; private set; }

    protected override IUpdateContext RegisterUpdateContext(DeviceAxisUpdateType updateType) => updateType switch
    {
        DeviceAxisUpdateType.FixedUpdate => new TCodeThreadFixedUpdateContext() { UpdateInterval = 16, SendDirtyValuesOnly = false },
        _ => null,
    };

    protected override ValueTask<bool> OnConnectingAsync(ConnectionType connectionType)
    {
        if (connectionType != ConnectionType.AutoConnect)
            Logger.Info("Connecting to {0} [Type: {1}]", Identifier, connectionType);

        if (!AxisSettings.Values.Any(x => x.Enabled))
            throw new OutputTargetException("至少要启用一个轴");

        return ValueTask.FromResult(true);
    }

    protected override void Run(ConnectionType connectionType, CancellationToken token)
    {
        Status = ConnectionStatus.Connected;
        simulatorBus.RegisterConnectedTarget();

        try
        {
            EventAggregator.Publish(new SyncRequestMessage());

            var currentValues = DeviceAxis.All.ToDictionary(a => a, _ => double.NaN);
            var lastSentValues = DeviceAxis.All.ToDictionary(a => a, _ => double.NaN);
            var lastUiRefreshTicks = Environment.TickCount64;

            FixedUpdate<TCodeThreadFixedUpdateContext>(() => !token.IsCancellationRequested, (context, elapsed) =>
            {
                GetValues(currentValues);

                var enabledValues = currentValues
                    .Where(x => AxisSettings[x.Key].Enabled)
                    .ToDictionary(x => x.Key, x => x.Value);

                var toSend = context.SendDirtyValuesOnly
                    ? enabledValues.Where(x => DeviceAxis.IsValueDirty(x.Value, lastSentValues[x.Key]))
                    : enabledValues;

                var intervalMs = Math.Max(0, (int)Math.Round(elapsed * 1000.0));
                var commands = context.OffloadElapsedTime
                    ? DeviceAxis.ToString(toSend)
                    : DeviceAxis.ToString(toSend, elapsed * 1000.0);

                if (!string.IsNullOrWhiteSpace(commands))
                {
                    simulatorBus.PublishVirtualFrame(enabledValues, commands, context.OffloadElapsedTime ? 0 : intervalMs);
                    lastSentValues.Merge(toSend);
                }
                else
                {
                    simulatorBus.PublishVirtualFrame(enabledValues, null, intervalMs);
                }

                var now = Environment.TickCount64;
                if (now - lastUiRefreshTicks >= 120)
                {
                    lastUiRefreshTicks = now;
                    var snap = simulatorBus.GetLatestSnapshot();
                    var preview = string.IsNullOrWhiteSpace(snap.LastTCodeCommand) ? "待机（无变化）" : snap.LastTCodeCommand;
                    var rate = snap.PacketsPerSecond;
                    Execute.PostToUIThread(() =>
                    {
                        LastTCodeCommand = preview;
                        OutputRateHz = rate;
                    });
                }
            });
        }
        catch (Exception e)
        {
            Logger.Error(e, "{0} failed with exception", Identifier);
            _ = DialogHelper.ShowErrorAsync(e, $"{Identifier} 发生异常", "RootDialog");
        }
        finally
        {
            simulatorBus.UnregisterConnectedTarget();
            Execute.PostToUIThread(() =>
            {
                LastTCodeCommand = "（未连接）";
                OutputRateHz = 0;
            });
        }
    }

    public override void HandleSettings(JObject settings, SettingsAction action)
    {
        base.HandleSettings(settings, action);
    }
}
