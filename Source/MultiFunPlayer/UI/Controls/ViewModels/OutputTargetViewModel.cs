using MaterialDesignThemes.Wpf;
using MultiFunPlayer.Common;
using MultiFunPlayer.OutputTarget;
using MultiFunPlayer.OutputTarget.ViewModels;
using MultiFunPlayer.Property;
using MultiFunPlayer.Shortcut;
using Newtonsoft.Json.Linq;
using NLog;
using Stylet;
using StyletIoC;
using System.Net;
using SerialPortInfo = MultiFunPlayer.OutputTarget.ViewModels.SerialOutputTarget.SerialPortInfo;

namespace MultiFunPlayer.UI.Controls.ViewModels;

internal sealed class OutputTargetViewModel : Conductor<IOutputTarget>.Collection.OneActive, IHandle<SettingsMessage>, IHandle<DetectWifiDeviceMessage>, IInjectionAware, IDisposable
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private const int StartupConnectDelayMilliseconds = 1200;

    private readonly IShortcutManager _shortcutManager;
    private readonly IPropertyManager _propertyManager;
    private readonly IOutputTargetFactory _outputTargetFactory;
    private readonly StartupConnectionSettingsViewModel _startupConnection;
    private readonly ISnackbarMessageQueue _snackbarMessageQueue;
    private readonly IEventAggregator _eventAggregator;
    private Task _task;
    private Task _startupConnectTask;
    private CancellationTokenSource _cancellationSource;
    private Dictionary<IOutputTarget, SemaphoreSlim> _semaphores;
    private SemaphoreSlim _scanIntervalSemaphore;

    public List<Type> AvailableOutputTargetTypes { get; }

    /// <summary>Buttplug 服务器：在「输出目标」面板里就能开关（详细设置内联展开）。</summary>
    [Inject] public ButtplugServerSettingsViewModel ButtplugServer { get; set; }

    /// <summary>TCode UDP 接收服务：直接接收 CubiLink / OFS / VAM 等多轴 UDP TCode。</summary>
    [Inject] public TCodeUdpServerSettingsViewModel TCodeUdpServer { get; set; }

    /// <summary>AI 控制服务：在「输出目标」面板里一键开关与停止 AI 动作（详细设置内联展开）。</summary>
    [Inject] public AiControlSettingsViewModel AiControl { get; set; }

    public bool ContentVisible { get; set; }
    public int ScanDelay { get; set; } = 2500;
    public int ScanInterval { get; set; } = 5000;

    public OutputTargetViewModel(IShortcutManager shortcutManager, IPropertyManager propertyManager, IEventAggregator eventAggregator, IOutputTargetFactory outputTargetFactory,
                                 StartupConnectionSettingsViewModel startupConnection, ISnackbarMessageQueue snackbarMessageQueue)
    {
        _shortcutManager = shortcutManager;
        _propertyManager = propertyManager;
        _outputTargetFactory = outputTargetFactory;
        _startupConnection = startupConnection;
        _snackbarMessageQueue = snackbarMessageQueue;
        _eventAggregator = eventAggregator;
        eventAggregator.Subscribe(this);

        _semaphores = [];
        _cancellationSource = new CancellationTokenSource();
        _scanIntervalSemaphore = new SemaphoreSlim(0);

        AvailableOutputTargetTypes = ReflectionUtils.FindImplementations<IOutputTarget>().ToList();
    }

    /// <summary>属性注入完成后再订阅：ButtplugServer 是 [Inject] 属性，构造函数里还是 null。</summary>
    public void ParametersInjected()
    {
        if (ButtplugServer == null)
            return;

        ButtplugServer.ClientReleasedControl -= OnButtplugClientReleasedControl;
        ButtplugServer.ClientReleasedControl += OnButtplugClientReleasedControl;
    }

    private void OnButtplugClientReleasedControl()
        => NotifyAlways("外部软件（游戏等）已断开连接，控制权已交还给脚本");

    public void AddItem(Type type)
    {
        var usedIndices = Items.Where(x => x.GetType() == type)
                               .Select(x => x.InstanceIndex)
                               .ToList();

        var index = 0;
        for (; ; index++)
            if (!usedIndices.Contains(index))
                break;

        Logger.Trace("Adding new output [Index: {0}, Type: {1}]", index, type);
        var instance = _outputTargetFactory.CreateOutputTarget(type, index);
        if (instance == null)
            return;

        AddItem(instance);
    }

    private void AddItem(IOutputTarget target)
    {
        Items.Add(target);
        ActivateItem(target);
        _semaphores.Add(target, new SemaphoreSlim(1, 1));

        Logger.Debug("Added new output \"{0}\"", target.Identifier);
        RegisterActions(_shortcutManager, target);
        RegisterProperties(_propertyManager, target);
    }

    public async void RemoveItem(IOutputTarget target)
    {
        Logger.Debug("Removing output \"{0}\"", target.Identifier);

        CloseItem(target);

        var semaphore = _semaphores[target];
        _semaphores.Remove(target);

        var token = _cancellationSource.Token;
        await semaphore.WaitAsync(token);

        await target.WaitForIdle(token);
        if (target.Status == ConnectionStatus.Connected)
        {
            await target.DisconnectAsync();
            await target.WaitForDisconnect(token);
        }

        UnregisterActions(_shortcutManager, target);
        UnregisterProperties(_propertyManager, target);

        semaphore.Release();
        semaphore.Dispose();
        target.Dispose();
    }

    protected override void OnViewLoaded()
    {
        base.OnViewLoaded();
        EnsureStarted();
    }

    /// <summary>确保输出目标自动扫描与启动自动连接立刻运行（分页布局下第 2 页初始隐藏时也不耽误自动连设备）。</summary>
    internal void EnsureStarted()
    {
        _task ??= Task.Run(() => ScanAsync(_cancellationSource.Token));
        _startupConnectTask ??= Task.Run(() => StartupConnectAsync(_cancellationSource.Token));
    }

    public void Handle(SettingsMessage message)
    {
        if (message.Action == SettingsAction.Saving)
        {
            if (!message.Settings.EnsureContainsObjects("OutputTarget")
             || !message.Settings.TryGetObject(out var settings, "OutputTarget"))
                return;

            settings[nameof(ContentVisible)] = ContentVisible;
            settings[nameof(ScanDelay)] = ScanDelay;
            settings[nameof(ScanInterval)] = ScanInterval;
            settings[nameof(ActiveItem)] = ActiveItem?.Identifier;
            settings[nameof(Items)] = JArray.FromObject(Items);
        }
        else if (message.Action == SettingsAction.Loading)
        {
            if (!message.Settings.TryGetObject(out var settings, "OutputTarget"))
                return;

            if (settings.TryGetValue<bool>(nameof(ContentVisible), out var contentVisible))
                ContentVisible = contentVisible;
            if (settings.TryGetValue<int>(nameof(ScanDelay), out var scanDelay))
                ScanDelay = scanDelay;
            if (settings.TryGetValue<int>(nameof(ScanInterval), out var scanInterval))
                ScanInterval = scanInterval;

            if (settings.TryGetValue<List<IOutputTarget>>(nameof(Items), out var items))
            {
                foreach (var item in items)
                {
                    var isDuplicate = Items.Any(x => x.GetType() == item.GetType() && x.InstanceIndex == item.InstanceIndex);
                    if (isDuplicate)
                    {
                        Logger.Warn("Index \"{0}\" is already used for type \"{1}\"", item.InstanceIndex, item.GetType());
                        continue;
                    }

                    AddItem(item);
                }
            }

            if (settings.TryGetValue<string>(nameof(ActiveItem), out var selectedItem))
                ChangeActiveItem(Items.FirstOrDefault(x => string.Equals(x.Identifier, selectedItem, StringComparison.Ordinal)) ?? Items.FirstOrDefault(), closePrevious: false);
        }
    }

    public async Task ToggleConnectAsync(IOutputTarget target)
    {
        var token = _cancellationSource.Token;
        if (target == null)
            return;

        await _semaphores[target].WaitAsync(token);
        if (target.Status == ConnectionStatus.Connected)
            await DisconnectAsync(target, token);
        else if (target.Status == ConnectionStatus.Disconnected)
            await ConnectAsync(target, ConnectionType.Manual, token);

        _semaphores[target].Release();
    }

    /// <summary>供 3D 模拟器面板一键切换虚拟设备：若尚未添加「虚拟设备」输出目标，则自动添加并连接。</summary>
    public async Task EnsureAndToggleVirtualTargetAsync()
    {
        var target = Items.OfType<VirtualOutputTarget>().FirstOrDefault();
        if (target == null)
        {
            await Execute.OnUIThreadAsync(() => AddItem(typeof(VirtualOutputTarget)));
            target = Items.OfType<VirtualOutputTarget>().FirstOrDefault();
        }
        else
        {
            await Execute.OnUIThreadAsync(() => ActivateItem(target));
        }

        if (target != null)
            await ToggleConnectAsync(target);
    }

    private async Task ConnectAsync(IOutputTarget target, ConnectionType connectionType, CancellationToken token)
    {
        _scanIntervalSemaphore.Release();
        await target.ConnectAsync(connectionType);
        await target.WaitForIdle(token);
    }

    private async Task DisconnectAsync(IOutputTarget target, CancellationToken token)
    {
        _scanIntervalSemaphore.Release();
        await target.DisconnectAsync();
        await target.WaitForDisconnect(token);
    }

    private async Task ScanAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(ScanDelay, token);
            while (!token.IsCancellationRequested)
            {
                foreach (var target in Items.ToList())
                {
                    if (!target.AutoConnectEnabled)
                        continue;

                    await _semaphores[target].WaitAsync(token);
                    if (target.Status != ConnectionStatus.Connected)
                        await ConnectAsync(target, ConnectionType.AutoConnect, token);

                    _semaphores[target].Release();
                }

                while (await _scanIntervalSemaphore.WaitAsync(ScanInterval, token));
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 启动时只自动连接数据线。连不上时不弹窗，而是把另外两条路准备好（只填参数、不自动连接）：
    /// 蓝牙单独一个串口目标并选中设备的蓝牙端口，WiFi 一个 UDP/TCP 目标并填好地址，
    /// 用户在「输出目标」面板点一下连接按钮就能用。
    /// </summary>
    private async Task StartupConnectAsync(CancellationToken token)
    {
        try
        {
            if (!_startupConnection.AutoConnectOnStartup)
                return;

            // 等主窗口和串口枚举就绪，避免和启动动画、首次端口扫描抢
            await Task.Delay(StartupConnectDelayMilliseconds, token);

            var usbTarget = Items.OfType<SerialOutputTarget>().FirstOrDefault();
            if (usbTarget == null)
                return;

            // 已经连上了（用户手动连的，或自动扫描抢先连的）就不打扰
            if (usbTarget.Status != ConnectionStatus.Disconnected)
                return;

            var reason = await TryConnectUsbAsync(usbTarget, token);
            if (reason == null)
                return;

            await PrepareManualTargetsAsync(usbTarget, reason, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Logger.Error(e, "Startup connection failed");
        }
    }

    /// <returns>连接成功返回 null，否则返回失败原因。</returns>
    private async Task<string> TryConnectUsbAsync(SerialOutputTarget target, CancellationToken token, bool forceRefresh = false)
    {
        await EnsurePortsRefreshedAsync(target, token, forceRefresh);

        var port = SerialPortUtils.FindUsbDevicePort(target.SerialPorts, _startupConnection.UsbSerialMatch);
        if (port == null)
        {
            Logger.Info("Startup connection: no data cable port found [Match: {0}]", _startupConnection.UsbSerialMatch);
            return "未检测到数据线的设备端口";
        }

        // 不管最后连没连上，都先把端口选好，这样面板里显示的始终是数据线端口
        SelectSerialPort(target, port);

        var availability = SerialPortUtils.Probe(port.PortName);
        if (availability is SerialPortAvailability.Busy or SerialPortAvailability.Missing)
        {
            Logger.Info("Startup connection: data cable port {0} is {1}", port.PortName, availability);
            return availability == SerialPortAvailability.Busy
                ? $"数据线端口 {port.PortName} 被其他程序占用"
                : $"数据线端口 {port.PortName} 当前不可用";
        }

        if (!await TryConnectAsync(target, token, ConnectionType.AutoConnect))
        {
            Logger.Info("Startup connection: failed to open data cable port {0}", port.PortName);
            return $"数据线端口 {port.PortName} 连接失败";
        }

        Logger.Info("Startup connection: connected to {0} via data cable", port.PortName);
        Notify($"已通过数据线连接 {port.PortName}");
        return null;
    }

    /// <summary>
    /// 数据线没连上时，把另外两条路提前准备好（只填参数，不自动连接），方便用户手动点连接。
    /// </summary>
    private async Task PrepareManualTargetsAsync(SerialOutputTarget usbTarget, string reason, CancellationToken token)
    {
        await EnsurePortsRefreshedAsync(usbTarget, token, forceRefresh: false);
        Logger.Info("Startup connection: preparing manual targets [Ports: {0}, Targets: {1}]", usbTarget.SerialPorts.Count, DescribeTargets());

        var prepared = new List<string>();

        var bluetoothPort = SerialPortUtils.FindBluetoothPort(usbTarget.SerialPorts, _startupConnection.BluetoothDeviceMatch);
        if (bluetoothPort != null)
        {
            var target = GetOrAddBluetoothTarget();
            if (target != null)
            {
                SelectSerialPort(target, bluetoothPort);
                SetAutoConnect(target, false);
                prepared.Add($"蓝牙 {target.Identifier}（{bluetoothPort.PortName}）");
                Logger.Info("Startup connection: bluetooth target {0} prepared with {1}", target.Identifier, bluetoothPort.PortName);
            }
            else
            {
                // 建不出第二个串口目标时退一步：直接把蓝牙端口选进现有串口目标，至少能手动连
                SelectSerialPort(usbTarget, bluetoothPort);
                prepared.Add($"蓝牙端口 {bluetoothPort.PortName}（已选进 {usbTarget.Identifier}）");
                Logger.Warn("Startup connection: falling back to selecting bluetooth port on {0}", usbTarget.Identifier);
            }
        }
        else
        {
            Logger.Warn("Startup connection: no bluetooth serial port found [Match: {0}]", _startupConnection.BluetoothDeviceMatch);
        }

        var wifiDescription = PrepareWifiTarget();
        if (wifiDescription != null)
            prepared.Add(wifiDescription);

        Logger.Info("Startup connection: prepared count = {0}, targets now: {1}", prepared.Count, DescribeTargets());

        if (prepared.Count == 0)
        {
            Logger.Warn("Startup connection: nothing prepared for manual connection [Reason: {0}]", reason);
            NotifyAlways($"{reason}；也没找到可用的蓝牙或 WiFi 目标，请在「输出目标」面板手动配置");
            return;
        }

        var message = $"{reason}；已准备好 {string.Join("、", prepared)}，在「输出目标」面板点连接即可";
        Logger.Info("Startup connection: {0}", message);
        NotifyAlways(message);
    }

    private string DescribeTargets()
        => string.Join(" | ", Items.Select(x => x == null ? "<null>" : $"{x.GetType().Name}/{x.InstanceIndex}/{x.Status}"));

    /// <summary>「启动连接」页的「自动探测设备地址」按钮：扫描局域网找设备并填回设置。</summary>
    public void Handle(DetectWifiDeviceMessage message) => _ = DetectWifiDeviceAsync();

    /// <summary>「输出目标」面板上的 Buttplug 服务器「重启」按钮。</summary>
    public void OnRestartButtplugServer() => ButtplugServer?.OnRestart();

    /// <summary>「输出目标」面板上的 TCode UDP 接收服务「重启」与「释放」按钮。</summary>
    public void OnRestartTCodeUdpServer() => TCodeUdpServer?.OnRestart();
    public void OnReleaseTCodeUdpControl() => TCodeUdpServer?.OnReleaseControl();

    /// <summary>「输出目标」面板上的 AI 控制服务「重启」按钮。</summary>
    public void OnRestartAiControlServer() => AiControl?.OnRestart();

    /// <summary>「输出目标」面板上的 AI「暂停 / 恢复」按钮。</summary>
    public void OnTogglePauseAiControlMotion() => AiControl?.OnTogglePauseMotion();

    /// <summary>「输出目标」面板上的 AI「下一阶段」按钮。</summary>
    public void OnSkipAiControlStage() => AiControl?.OnSkipNextStage();

    /// <summary>「输出目标」面板上的「停止 AI」按钮。</summary>
    public void OnStopAiControlMotion() => AiControl?.OnStopMotion();

    private async Task DetectWifiDeviceAsync()
    {
        var port = EndpointPort(NetUtils.ParseEndpoint(_startupConnection.DefaultWifiEndpoint)
                             ?? new DnsEndPoint("tcode.local", TcodeDeviceScanner.DefaultPort));

        var devices = await Task.Run(() => TcodeDeviceScanner.Scan(port));
        ApplyDetectedDevice(devices, port);
    }

    /// <summary>把扫描到的设备地址填进设置，并更新已有的 WiFi 目标。</summary>
    private void ApplyDetectedDevice(IReadOnlyList<IPEndPoint> devices, int port)
    {
        if (devices.Count == 0)
        {
            var notFound = "没在局域网里找到设备：请确认设备已连上无线、和电脑在同一网段，再试一次";
            Logger.Warn("TCode 扫描：没找到设备 [Port: {0}]", port);
            NotifyAlways(notFound);
            _eventAggregator.Publish(new WifiDeviceDetectedMessage("✗ " + notFound));
            return;
        }

        var detected = devices[0];
        var address = detected.ToString();
        _startupConnection.DefaultWifiEndpoint = address;

        var target = Items.OfType<UdpOutputTarget>().FirstOrDefault() as IOutputTarget
                  ?? Items.OfType<TcpOutputTarget>().FirstOrDefault();

        var wasConnected = target?.Status == ConnectionStatus.Connected;
        if (target != null)
        {
            Execute.OnUIThreadSync(() =>
            {
                switch (target)
                {
                    case UdpOutputTarget udp: udp.Endpoint = detected; break;
                    case TcpOutputTarget tcp: tcp.Endpoint = detected; break;
                }
            });
        }

        var detail = target == null
            ? "已填入 WiFi 默认地址"
            : wasConnected ? $"已更新 {target.Identifier}（重新连接后生效）" : $"已更新 {target.Identifier} 的地址";

        Logger.Info("TCode 扫描：找到 {0} 台设备，用 {1}，{2}", devices.Count, address, detail);

        var text = devices.Count > 1
            ? $"找到 {devices.Count} 台设备，已选用 {address}；{detail}"
            : $"找到设备 {address}；{detail}";

        NotifyAlways(text);
        _eventAggregator.Publish(new WifiDeviceDetectedMessage("✓ " + text));
    }

    /// <returns>准备好时返回给用户看的描述，否则 null。</returns>
    private string PrepareWifiTarget()
    {
        if (!NetUtils.TryParseEndpoint(_startupConnection.DefaultWifiEndpoint, out var endpoint))
        {
            Logger.Warn("Startup connection: invalid WiFi endpoint \"{0}\"", _startupConnection.DefaultWifiEndpoint);
            return null;
        }

        var protocol = _startupConnection.DefaultWifiProtocol;
        var endpointText = _startupConnection.DefaultWifiEndpoint;
        var state = string.Empty;

        if (_startupConnection.WifiProbeEnabled)
        {
            var online = TryProbeDevice(endpoint, protocol, out var probeError);
            if (online)
            {
                state = $"，设备在线（{DescribeResolved(endpoint)}）";
            }
            else if (!TryUseAlternativeEndpoint(ref endpoint, ref endpointText, ref state, protocol))
            {
                state = !NetUtils.IsOnLocalSubnet(endpoint)
                      ? $"，但设备和电脑不在同一网络（电脑：{NetUtils.DescribeLocalAddresses()}）"
                      : $"，设备暂时没响应（{probeError}）";
            }

            Logger.Info("Startup connection: WiFi endpoint {0} probe = {1}", endpointText, state);
        }

        var target = GetOrAddWifiTarget(endpoint, protocol, out var created);
        if (target == null)
            return null;

        SetAutoConnect(target, false);
        Logger.Info("Startup connection: WiFi target {0} prepared [Endpoint: {1}, New: {2}]", target.Identifier, endpointText, created);

        return $"WiFi {target.Identifier}（{endpointText}{state}）";
    }

    /// <summary>
    /// 配置的地址没响应时换地址：先试 mDNS 主机名（设备固件支持，最省事），
    /// 再扫局域网找（设备换 IP 后也能自动找到新地址并填回设置）。
    /// </summary>
    private bool TryUseAlternativeEndpoint(ref EndPoint endpoint, ref string endpointText, ref string state, WifiProtocol protocol)
    {
        var port = EndpointPort(endpoint);

        if (endpoint is not DnsEndPoint)
        {
            var hostname = new DnsEndPoint("tcode.local", port);
            if (TryProbeDevice(hostname, protocol, out _))
            {
                Logger.Info("Startup connection: 原地址 {0} 没响应，改用 tcode.local", endpointText);
                endpoint = hostname;
                endpointText = $"tcode.local:{port}";
                _startupConnection.DefaultWifiEndpoint = endpointText;
                state = $"，原地址没响应，已自动改用 {DescribeResolved(hostname)}，设备在线";
                return true;
            }
        }

        if (TcodeDeviceScanner.Scan(port).FirstOrDefault() is { } scanned)
        {
            Logger.Info("Startup connection: 原地址 {0} 没响应，扫描到设备 {1}", endpointText, scanned);
            endpoint = scanned;
            endpointText = scanned.ToString();
            _startupConnection.DefaultWifiEndpoint = endpointText;
            state = $"，原地址没响应，已扫描到新地址 {endpointText}，设备在线";
            return true;
        }

        return false;
    }

    private static bool TryProbeDevice(EndPoint endpoint, WifiProtocol protocol, out string error)
        => protocol == WifiProtocol.Tcp
            ? TcodeDeviceProbe.TryProbeTcp(endpoint, out _, out error)
            : TcodeDeviceProbe.TryProbeUdp(endpoint, out _, out error);

    private static int EndpointPort(EndPoint endpoint) => endpoint switch
    {
        IPEndPoint ip => ip.Port,
        DnsEndPoint dns => dns.Port,
        _ => 8000,
    };

    /// <summary>把端点显示成「地址 → 实际 IP」，方便在提示里看出设备当前在哪。</summary>
    private static string DescribeResolved(EndPoint endpoint)
    {
        var address = NetUtils.ResolveAddress(endpoint);
        return address == null ? endpoint.ToUriString() : $"{endpoint.ToUriString()} → {address}";
    }

    /// <summary>蓝牙用的串口目标：第一个串口目标归数据线，蓝牙用第二个，没有就新建一个（Serial/1）。</summary>
    private SerialOutputTarget GetOrAddBluetoothTarget()
    {
        SerialOutputTarget target = null;
        var error = default(Exception);

        // 必须用 OnUIThreadSync：OnUIThread 是 Post（异步投递），动作稍后才执行，
        // 这里读到的 target 会永远是 null —— 之前"目标创建失败"就是这么来的
        Execute.OnUIThreadSync(() =>
        {
            try
            {
                target = Items.OfType<SerialOutputTarget>().Skip(1).FirstOrDefault();
                if (target != null)
                    return;

                AddItem(typeof(SerialOutputTarget));
                target = Items.OfType<SerialOutputTarget>().LastOrDefault();
            }
            catch (Exception e)
            {
                error = e;
            }
        });

        if (error != null)
            Logger.Error(error, "Startup connection: creating bluetooth serial target threw");
        else if (target == null)
            Logger.Warn("Startup connection: bluetooth serial target not created [Targets: {0}]", DescribeTargets());

        return target;
    }

    private static void SetAutoConnect(IOutputTarget target, bool enabled)
        => Execute.OnUIThreadSync(() =>
        {
            if (target is AbstractOutputTarget abstractTarget)
                abstractTarget.AutoConnectEnabled = enabled;
        });

    private IOutputTarget GetOrAddWifiTarget(EndPoint endpoint, WifiProtocol protocol, out bool created)
    {
        var type = protocol == WifiProtocol.Tcp ? typeof(TcpOutputTarget) : typeof(UdpOutputTarget);

        IOutputTarget target = null;
        var wasCreated = false;
        var error = default(Exception);

        // 同上：这里必须同步执行，否则拿不到返回值
        Execute.OnUIThreadSync(() =>
        {
            try
            {
                target = Items.FirstOrDefault(x => x != null && x.GetType() == type);
                if (target == null)
                {
                    AddItem(type);
                    target = Items.FirstOrDefault(x => x != null && x.GetType() == type);
                    wasCreated = true;
                }

                switch (target)
                {
                    case TcpOutputTarget tcp: tcp.Endpoint = endpoint; break;
                    case UdpOutputTarget udp: udp.Endpoint = endpoint; break;
                }
            }
            catch (Exception e)
            {
                error = e;
            }
        });

        created = wasCreated;
        if (error != null)
            Logger.Error(error, "Startup connection: creating WiFi output target threw [Type: {0}, Targets: {1}]", type.Name, DescribeTargets());
        else if (target == null)
            Logger.Warn("Startup connection: WiFi output target not created [Type: {0}, Targets: {1}]", protocol, DescribeTargets());

        return target;
    }

    private static void SelectSerialPort(SerialOutputTarget target, SerialPortInfo port)
        => Execute.OnUIThreadSync(() => target.SelectSerialPort(port));

    private async Task<bool> TryConnectAsync(IOutputTarget target, CancellationToken token, ConnectionType connectionType)
    {
        var semaphore = _semaphores[target];
        await semaphore.WaitAsync(token);
        try
        {
            if (target.Status == ConnectionStatus.Connected)
                return true;

            if (target.Status != ConnectionStatus.Disconnected)
            {
                await target.DisconnectAsync();
                await target.WaitForDisconnect(token);
            }

            // 启动时静默自动连数据线用 AutoConnect（失败不打扰，由启动流程自己弹窗解释）；
            // 用户在弹窗里主动选的连接用 Manual：失败会写日志、会在右下角报错，方便排查
            await ConnectAsync(target, connectionType, token);
            return target.Status == ConnectionStatus.Connected;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            Logger.Warn(e, "Failed to connect \"{0}\"", target.Identifier);
            return false;
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>串口列表由界面初始化时异步刷新，这里等它刷完；为空（或强制）时再主动刷一次。</summary>
    private static async Task EnsurePortsRefreshedAsync(SerialOutputTarget target, CancellationToken token, bool forceRefresh)
    {
        for (var i = 0; i < 30 && target.IsRefreshBusy; i++)
            await Task.Delay(100, token);

        if (!forceRefresh && target.SerialPorts.Count > 0)
            return;

        // 在 UI 线程上发起刷新：RefreshPorts 内部会设置 SelectedSerialPort，
        // 那是绑定到下拉框的属性，跟着界面的线程走最稳妥。
        // 用同步版本，否则 refreshTask 还没被赋值我们就读过去了。
        var refreshTask = default(Task);
        Execute.OnUIThreadSync(() => refreshTask = target.RefreshPorts());
        if (refreshTask != null)
            await refreshTask;

        for (var i = 0; i < 30 && target.IsRefreshBusy; i++)
            await Task.Delay(100, token);
    }

    private void Notify(string message)
    {
        if (!_startupConnection.ShowConnectNotification)
            return;

        Execute.OnUIThread(() => _snackbarMessageQueue.Enqueue(message));
    }

    /// <summary>无视通知开关，一定要告诉用户（数据线失败后准备了哪些手动连接目标，不说用户就不知道）。</summary>
    private void NotifyAlways(string message) => Execute.OnUIThread(() => _snackbarMessageQueue.Enqueue(message));

    private void RegisterActions(IShortcutManager s, IOutputTarget target)
    {
        var token = _cancellationSource.Token;
        target.RegisterActions(s);

        #region Connection
        s.RegisterAction($"{target.Identifier}::Connection::Toggle", async () => await ToggleConnectAsync(target));
        s.RegisterAction($"{target.Identifier}::Connection::Connect", async () =>
        {
            await _semaphores[target].WaitAsync(token);
            if (target.Status == ConnectionStatus.Disconnected)
                await ConnectAsync(target, ConnectionType.Manual, token);
            _semaphores[target].Release();
        });
        s.RegisterAction($"{target.Identifier}::Connection::Disconnect", async () =>
        {
            await _semaphores[target].WaitAsync(token);
            if (target.Status == ConnectionStatus.Connected)
                await DisconnectAsync(target, token);
            _semaphores[target].Release();
        });
        #endregion
    }

    private void UnregisterActions(IShortcutManager s, IOutputTarget target)
    {
        target.UnregisterActions(s);
        s.UnregisterAction($"{target.Identifier}::Connection::Toggle");
        s.UnregisterAction($"{target.Identifier}::Connection::Connect");
        s.UnregisterAction($"{target.Identifier}::Connection::Disconnect");
    }

    private void RegisterProperties(IPropertyManager p, IOutputTarget target) => target.RegisterProperties(p);
    private void UnregisterProperties(IPropertyManager p, IOutputTarget target) => target.UnregisterProperties(p);

    private void Dispose(bool disposing)
    {
        _cancellationSource?.Cancel();

        _task?.GetAwaiter().GetResult();

        if (_semaphores != null)
            foreach (var (_, semaphore) in _semaphores)
                semaphore.Dispose();

        _cancellationSource?.Dispose();
        _scanIntervalSemaphore?.Dispose();

        _semaphores = null;
        _task = null;
        _cancellationSource = null;
        _scanIntervalSemaphore = null;
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
