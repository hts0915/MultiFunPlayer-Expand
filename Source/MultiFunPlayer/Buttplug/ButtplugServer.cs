using MultiFunPlayer.UI.Controls.ViewModels;
using NLog;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace MultiFunPlayer.Buttplug;

/// <summary>
/// 一个「Intiface 兼容」的 Buttplug WebSocket 服务器：把设备当成一台 Buttplug 设备暴露出去，
/// 让只支持 Buttplug 的软件（游戏、Virt-A-Mate 等）通过本程序驱动设备。
/// <br/>
/// 实现方式：<see cref="TcpListener"/>（只监听环回）+ 自己完成 WebSocket 握手 +
/// <see cref="WebSocket.CreateFromStream"/> 处理帧。不依赖 HttpListener，
/// 因此不需要管理员权限、也不受 URL ACL 限制。
/// <br/>
/// 与真正 Intiface Central 对齐的几个细节（客户端兼容性很依赖它们）：
/// 同时监听 127.0.0.1 与 ::1（客户端连 localhost 时可能解析到 IPv6）、
/// 每条消息单独一帧、扫描后补发 ScanningFinished、按客户端请求的协议版本回话（v1/v2/v3）。
/// </summary>
internal sealed class ButtplugServer : IDisposable
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private readonly IButtplugAxisSink _bridge;
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _acceptTasks = [];
    private readonly ConcurrentDictionary<Guid, ClientConnection> _clients = new();

    private CancellationTokenSource _cancellationSource;
    private Timer _idleTimer;
    private ButtplugServerOptions _options;
    private int _boundPort = ButtplugProtocol.DefaultPort;
    private long _lastCommandTick;
    private int _clientCount;
    private bool _loggedSilence;
    private long _lastSummaryTicks;

    public ButtplugServer(IButtplugAxisSink bridge) => _bridge = bridge;

    public event Action StatusChanged;

    /// <summary>外部软件断开连接、控制权因此交还给脚本时触发（界面用来提示用户）。</summary>
    public event Action ClientReleasedControl;

    public bool IsRunning { get; private set; }
    public bool HasTakenOverAxes => IsRunning && _bridge.HasTakenOverAxes;
    public int Port => IsRunning ? _boundPort : (_options?.Port ?? ButtplugProtocol.DefaultPort);
    public string ListenAddress => $"ws://127.0.0.1:{Port}";
    public int ClientCount => Volatile.Read(ref _clientCount);
    public string LastCommand { get; private set; }
    public string LastError { get; private set; }
    public string DeviceName => _bridge.DeviceName;
    public IReadOnlyList<ButtplugActuator> Actuators => _bridge.Actuators;
    public IReadOnlyList<string> SkippedAxes => _bridge.SkippedAxes;

    public void Start(ButtplugServerOptions options)
    {
        if (IsRunning)
            return;

        _options = options;
        _bridge.Configure(options);

        try
        {
            _cancellationSource = new CancellationTokenSource();

            // 同时监听 IPv4 与 IPv6 环回：老游戏连 "localhost" 时可能解析到 ::1，
            // 只监听 127.0.0.1 的话会直接连不上
            var started = 0;
            var actualPort = options.Port;
            var lastError = default(Exception);
            foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
            {
                try
                {
                    var listener = new TcpListener(address, actualPort);
                    listener.Start();
                    if (started == 0 && listener.LocalEndpoint is IPEndPoint ep)
                        actualPort = ep.Port;

                    _listeners.Add(listener);
                    started++;
                }
                catch (Exception e)
                {
                    lastError = e;
                    Logger.Warn(e, "Buttplug 服务器无法监听 {0}:{1}", address, actualPort);
                }
            }

            if (started == 0)
                throw lastError ?? new IOException("无法监听环回地址");

            _boundPort = actualPort;
            _lastCommandTick = Environment.TickCount64;
            // 250 毫秒一拍：既要判断"自己的脚本刚开始播放"，也要做（可选的）空闲交还
            _idleTimer = new Timer(OnIdleTimer, null, 250, 250);

            IsRunning = true;
            LastError = null;

            foreach (var listener in _listeners)
                _acceptTasks.Add(Task.Run(() => AcceptLoopAsync(listener, _cancellationSource.Token)));

            Logger.Info("Buttplug 服务器已启动 [{0}]（监听 127.0.0.1 与 ::1）[设备名: {1}, 暴露轴: {2}]",
                ListenAddress, _bridge.DeviceName, string.Join("、", _bridge.Actuators.Select(a => a.Axis?.Name ?? $"#{a.Index}")));
        }
        catch (Exception e)
        {
            // 最常见的失败原因：端口被 Intiface Central 占用
            LastError = e.Message;
            Logger.Error(e, "Buttplug 服务器启动失败 [端口: {0}]", options.Port);
            Stop();
        }

        RaiseStatus();
    }

    public void Stop()
    {
        if (!IsRunning && _listeners.Count == 0)
            return;

        IsRunning = false;

        try { _cancellationSource?.Cancel(); } catch { }

        foreach (var listener in _listeners)
        {
            try { listener.Stop(); } catch { }
        }

        _listeners.Clear();

        _idleTimer?.Dispose();
        _idleTimer = null;

        _bridge.ReleaseAll();

        _cancellationSource?.Dispose();
        _cancellationSource = null;

        Logger.Info("Buttplug 服务器已停止");
        RaiseStatus();
    }

    /// <summary>
    /// 热更新非端口配置（不断开已连接的客户端）：
    /// <list type="bullet">
    ///   <item>自动接管 / 空闲交还秒数：立即对下一条指令与定时器生效；</item>
    ///   <item>暴露轴 / R 轴暴露方式 / 设备名 / 强制兼容形态：立即更新执行器映射，并向已连客户端推送 DeviceRemoved → DeviceAdded 热插拔刷新。</item>
    /// </list>
    /// </summary>
    public void UpdateOptions(ButtplugServerOptions options)
    {
        if (options == null)
            return;

        var previous = _options;
        _options = options;
        _bridge.Configure(options);

        var deviceTopologyChanged = previous == null
            || !string.Equals(previous.DeviceName, options.DeviceName, StringComparison.Ordinal)
            || previous.RotateAsLinear != options.RotateAsLinear
            || previous.ForceCompat != options.ForceCompat
            || !previous.ExposedAxes.SequenceEqual(options.ExposedAxes, StringComparer.OrdinalIgnoreCase);

        if (IsRunning)
        {
            Logger.Info("Buttplug 配置已热更新（无需重启）[暴露轴: {0}, 自动接管: {1}, 空闲交还: {2}s]",
                _bridge.Actuators.Count == 0 ? "（无）" : string.Join("、", _bridge.Actuators.Select(a => a.Axis?.Name ?? $"#{a.Index}")),
                options.AutoTakeover, options.IdleRestoreSeconds);

            if (deviceTopologyChanged && !_clients.IsEmpty)
                BroadcastDeviceRefresh(options);
        }

        RaiseStatus();
    }

    private void BroadcastDeviceRefresh(ButtplugServerOptions options)
    {
        var token = _cancellationSource?.Token ?? CancellationToken.None;
        foreach (var (_, connection) in _clients)
        {
            connection.Compat = options.ForceCompat || ButtplugProtocol.IsCompatClient(connection.Name);

            // IntifaceExact 老客户端对非请求触发的 DeviceAdded 零容忍，跳过主动推送以免它断连
            if (connection.IntifaceExact || connection.Socket is not { State: WebSocketState.Open })
                continue;

            var frames = Serialize(
            [
                ButtplugProtocol.DeviceRemoved(0),
                ButtplugProtocol.DeviceAdded(DeviceNameFor(connection), _bridge.Actuators, connection.MessageVersion, connection.Compat, connection.IntifaceExact),
            ]);

            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var frame in frames)
                        await SendFrameAsync(connection, frame, token);
                }
                catch (Exception e)
                {
                    Logger.Debug(e, "Buttplug 热更新推送设备刷新失败 [{0}]", DescribeClient(connection));
                }
            });
        }
    }

    private static async Task SendFrameAsync(ClientConnection connection, string message, CancellationToken token)
    {
        var socket = connection.Socket;
        if (socket is not { State: WebSocketState.Open })
            return;

        await connection.SendLock.WaitAsync(token);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, token);
        }
        finally
        {
            connection.SendLock.Release();
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e)
            {
                if (token.IsCancellationRequested)
                    break;

                Logger.Warn(e, "Buttplug 服务器接受连接失败");
                break;
            }

            _ = HandleClientAsync(client, token);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var clientId = Guid.NewGuid();
        var connection = new ClientConnection { Remote = remote };
        WebSocket socket = null;

        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();

            var subProtocol = await TryHandshakeAsync(stream, token);
            if (subProtocol == HandshakeResult.Invalid)
            {
                Logger.Warn("Buttplug 服务器：来自 {0} 的连接不是合法的 WebSocket 握手", remote);
                return;
            }

            // keepAliveInterval 用无限：.NET 会按这个间隔发 WebSocket ping，
            // 而自写客户端（例如 Godot 的 WebSocketPeer）不一定回 pong，回不够就会被判超时断开。
            // 我们不需要它来做保活：客户端有指令就说明活着，没指令有（可选的）空闲交还兜底。
            socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
            connection.Socket = socket;
            _clients[clientId] = connection;

            Interlocked.Increment(ref _clientCount);
            Logger.Info("Buttplug 客户端已连接 [{0}]，当前 {1} 个", remote, ClientCount);
            RaiseStatus();

            var buffer = new byte[16 * 1024];
            var pending = new StringBuilder();

            while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Logger.Info("Buttplug 客户端主动关闭连接 [{0}] [状态: {1}]", DescribeClient(connection), socket.CloseStatus);
                    break;
                }

                pending.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (!result.EndOfMessage)
                    continue;

                var payload = pending.ToString();
                pending.Clear();

                foreach (var message in Dispatch(payload, connection))
                    await SendFrameAsync(connection, message, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException e)
        {
            // 客户端（游戏）自己崩了的话通常走到这里：连接被异常断开
            Logger.Warn("Buttplug 连接异常中断 [{0}]：{1}", DescribeClient(connection), e.Message);
        }
        catch (Exception e)
        {
            Logger.Warn(e, "Buttplug 客户端处理出错 [{0}]", DescribeClient(connection));
        }
        finally
        {
            _clients.TryRemove(clientId, out _);
            try { if (socket != null) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); }
            catch { }

            socket?.Dispose();
            connection.SendLock.Dispose();
            client.Dispose();

            Interlocked.Decrement(ref _clientCount);
            Logger.Info("Buttplug 客户端已断开 [{0}]，当前 {1} 个", DescribeClient(connection), ClientCount);

            // 最后一个客户端走了就把控制权交还给脚本
            if (ClientCount <= 0)
            {
                var wasControlling = _bridge.HasTakenOverAxes;
                _bridge.ReleaseAll();

                // 通知界面：外部软件断开导致设备控制权回到脚本（不然用户只会看到"设备突然不动了"）
                if (wasControlling)
                    ClientReleasedControl?.Invoke();
            }

            RaiseStatus();
        }
    }

    private static string DescribeClient(ClientConnection connection)
        => connection.Name != null ? $"{connection.Name} @ {connection.Remote} v{connection.MessageVersion}" : connection.Remote;

    private enum HandshakeResult { Invalid, Done }

    /// <summary>完成 WebSocket 握手（只做这一次 HTTP 交互，之后全是 WebSocket 帧）。</summary>
    private static async Task<HandshakeResult> TryHandshakeAsync(NetworkStream stream, CancellationToken token)
    {
        var request = new StringBuilder();
        var buffer = new byte[1024];
        while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, token);
            if (read <= 0)
                return HandshakeResult.Invalid;

            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
            if (request.Length > 16 * 1024)
                return HandshakeResult.Invalid;
        }

        var key = default(string);
        var protocol = default(string);
        foreach (var line in request.ToString().Split("\r\n"))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0)
                continue;

            var name = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();

            if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                key = value;
            else if (name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
                protocol = value.Split(',')[0].Trim();
        }

        if (string.IsNullOrEmpty(key))
            return HandshakeResult.Invalid;

        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + ButtplugProtocol.WebSocketGuid)));
        var response = new StringBuilder()
            .Append("HTTP/1.1 101 Switching Protocols\r\n")
            .Append("Connection: Upgrade\r\n")
            .Append("Upgrade: websocket\r\n")
            .Append($"Sec-WebSocket-Accept: {accept}\r\n");

        // 客户端如果协商了子协议，必须回一个它提供的，否则有些库会直接判定连接失败
        if (!string.IsNullOrEmpty(protocol))
            response.Append($"Sec-WebSocket-Protocol: {protocol}\r\n");

        response.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(response.ToString()), token);
        await stream.FlushAsync(token);
        return HandshakeResult.Done;
    }

    private IReadOnlyList<string> Dispatch(string payload, ClientConnection client)
    {
        var responses = new List<JObject>();

        // ⚠️ 实测有些客户端（例如 Lustbound / Companion Demo 的 Buttplug.Client）会把**多个 JSON 数组
        //    连着塞进同一帧**： [{"StopDeviceCmd":{...}}][{"LinearCmd":{...}}]
        //    原来直接 JArray.Parse 会整帧解析失败 ⇒ 指令全丢、客户端等不到 Ok ⇒ 越玩越卡。
        //    这里改用 SupportMultipleContent 的读取器：既能吃下一个数组，也能吃下"多段拼接"。
        var messages = new List<JObject>();
        try
        {
            using var reader = new JsonTextReader(new StringReader(payload)) { SupportMultipleContent = true };
            while (reader.Read())
            {
                if (reader.TokenType == JsonToken.StartArray)
                {
                    foreach (var item in JArray.Load(reader).OfType<JObject>())
                        messages.Add(item);
                }
                else if (reader.TokenType == JsonToken.StartObject)
                {
                    messages.Add(JObject.Load(reader));
                }
            }
        }
        catch (Exception e)
        {
            Logger.Warn(e, "Buttplug 服务器：无法解析消息 \"{0}\"", payload);
            responses.Add(ButtplugProtocol.Error(0, ButtplugProtocol.ErrorMessage, "消息不是合法的 JSON 数组"));
            return Serialize(responses);
        }

        if (messages.Count == 0)
        {
            Logger.Warn("Buttplug 服务器：消息里没有任何内容 \"{0}\"", payload);
            responses.Add(ButtplugProtocol.Error(0, ButtplugProtocol.ErrorMessage, "消息不是合法的 JSON 数组"));
            return Serialize(responses);
        }

        foreach (var item in messages.OfType<JObject>())
        {
            var property = item.Properties().FirstOrDefault();
            if (property == null)
                continue;

            var type = property.Name;
            var body = property.Value as JObject ?? [];
            var id = body.Value<uint?>("Id") ?? 0;

            if (IsHighFrequency(type))
            {
                // 又收到控制指令 ⇒ 取消上一次 StopDeviceCmd 排下的"延迟交还"
                client.ReleaseDeadline = null;

                // 控制指令可能每秒几十条：Debug 级别记录每一条（排查时可把日志级别调到 Trace/Debug），
                // Info 级别只记第一条，避免刷爆日志
                Logger.Debug("Buttplug 指令 {0} [{1}]：{2}", type, DescribeClient(client), body.ToString(Newtonsoft.Json.Formatting.None));

                if (!client.LoggedFirstCommand)
                {
                    client.LoggedFirstCommand = true;
                    Logger.Info("Buttplug 收到第一条控制指令 {0} [{1}]：{2}", type, DescribeClient(client), body.ToString(Newtonsoft.Json.Formatting.None));
                }
            }
            else
            {
                Logger.Info("Buttplug 收到 {0} [{1}]：{2}", type, DescribeClient(client), body.ToString(Newtonsoft.Json.Formatting.None));
            }

            try
            {
                DispatchMessage(type, body, id, responses, client);
            }
            catch (Exception e)
            {
                Logger.Warn(e, "Buttplug 服务器：处理 {0} 时出错", type);
                responses.Add(ButtplugProtocol.Error(id, ButtplugProtocol.ErrorUnknown, e.Message));
            }
        }

        if (responses.Count == 0)
            return [];

        RaiseStatus();
        return Serialize(responses);
    }

    private static bool IsHighFrequency(string type) => type switch
    {
        "LinearCmd" or "ScalarCmd" or "VibrateCmd" or "SingleMotorVibrateCmd" or "FleshlightLaunchFW12Cmd" or "RotateCmd" or "Ping" => true,
        _ => false,
    };

    /// <summary>一条消息一帧（和真正的 Intiface 行为一致，兼容只读第一帧的客户端）。</summary>
    private static IReadOnlyList<string> Serialize(List<JObject> messages)
        => [.. messages.Select(m => new JArray(m).ToString(Newtonsoft.Json.Formatting.None))];

    private void DispatchMessage(string type, JObject body, uint id, List<JObject> responses, ClientConnection client)
    {
        switch (type)
        {
            case "RequestServerInfo":
                {
                    client.Name = body.Value<string>("ClientName");
                    var requested = body.Value<uint?>("MessageVersion") ?? ButtplugProtocol.MessageVersion;
                    client.MessageVersion = (int)Math.Clamp(requested, 1, ButtplugProtocol.MessageVersion);

                    // 自写客户端（例如 Beat Banger 的 bbfh-client）只认"兼容形态"的能力描述，
                    // 用标准形态它会崩（它会无脑遍历 LinearCmd / RotateCmd / ScalarCmd）
                    client.Compat = _options.ForceCompat || ButtplugProtocol.IsCompatClient(client.Name);
                    client.IntifaceExact = ButtplugProtocol.IsIntifaceExactClient(client.Name);

                    Logger.Info("Buttplug 客户端握手 [名称: {0}, 地址: {1}, 请求协议版本: v{2} → 使用 v{3}, 能力描述: {4}]",
                        client.Name ?? "(未提供)", client.Remote, requested, client.MessageVersion,
                        client.IntifaceExact ? "Intiface 完全一致形态" : client.Compat ? "兼容形态" : "标准形态");

                    responses.Add(ButtplugProtocol.ServerInfo(id, _options.ServerName, client.MessageVersion, client.Compat));
                    break;
                }

            case "Ping":
                responses.Add(ButtplugProtocol.Ok(id));
                break;

            case "StartScanning":
                responses.Add(ButtplugProtocol.Ok(id));
                // ⚠️ "要求与 Intiface 完全一致"的老客户端（Lustbound / Companion Demo）：
                //    实测 Intiface 对 StartScanning **只回一条 Ok**，多发 DeviceAdded / ScanningFinished
                //    会让它反序列化失败并随后断开 ⇒ 对它逐字照抄。
                if (!client.IntifaceExact)
                {
                    responses.Add(ButtplugProtocol.DeviceAdded(DeviceNameFor(client), _bridge.Actuators, client.MessageVersion, client.Compat, client.IntifaceExact));
                    responses.Add(ButtplugProtocol.ScanningFinished());
                }
                break;

            case "StopScanning":
                responses.Add(ButtplugProtocol.Ok(id));
                break;

            case "RequestDeviceList":
                responses.Add(ButtplugProtocol.DeviceList(id, DeviceNameFor(client), _bridge.Actuators, client.MessageVersion, client.Compat, client.IntifaceExact));
                break;

            case "StopAllDevices":
                LastCommand = "StopAllDevices";
                // 与 StopDeviceCmd 相同：延迟交还，避免"交还→再接管"反复横跳
                ScheduleSoftRelease(client);
                responses.Add(ButtplugProtocol.Ok(id));
                break;

            case "StopDeviceCmd":
                if (!CheckDeviceIndex(body, id, responses))
                    return;

                LastCommand = "StopDeviceCmd";
                // ⚠️ 不再"立刻"交还控制权：实测这类客户端按 LinearCmd → StopDeviceCmd → LinearCmd
                //    的节奏发指令（约 20 次/秒），立刻交还就会"交还→再接管"反复横跳，
                //    每轮都要绕过脚本、重建关键帧、动运动提供器并和脚本互相抢 ⇒ 越玩越卡。
                ScheduleSoftRelease(client);
                responses.Add(ButtplugProtocol.Ok(id));
                break;

            case "LinearCmd":
                if (!CheckDeviceIndex(body, id, responses))
                    return;

                HandleLinear(body, id, responses);
                break;

            case "ScalarCmd":
                if (!CheckDeviceIndex(body, id, responses))
                    return;

                HandleScalar(body, id, responses);
                break;

            // ---- v1 / v2 客户端的旧消息名 ----
            case "VibrateCmd":
                if (!CheckDeviceIndex(body, id, responses))
                    return;

                HandleVibrate(body, id, responses);
                break;

            case "SingleMotorVibrateCmd":
                if (!CheckDeviceIndex(body, id, responses))
                    return;

                HandleSingleMotorVibrate(body, id, responses);
                break;

            case "FleshlightLaunchFW12Cmd":
                if (!CheckDeviceIndex(body, id, responses))
                    return;

                HandleLaunch(body, id, responses);
                break;

            case "RotateCmd":
                if (!CheckDeviceIndex(body, id, responses))
                    return;

                HandleRotate(body, id, responses);
                break;

            case "RequestLog":
                // v3 的日志订阅：正确回复就是 Ok（之后服务端可以发 Log 消息）
                responses.Add(ButtplugProtocol.Ok(id));
                break;

            default:
                // 关键：**不能回 Error**。很多客户端库（游戏用的那种）收到 Error 会直接抛异常，
                // 表现就是"一连上就闪退"。回 Ok 表示收到了但没做处理，兼容性最好。
                Logger.Warn("Buttplug 服务器：收到未处理的消息 {0}（已按 Ok 回复以免客户端报错）", type);
                responses.Add(ButtplugProtocol.Ok(id));
                break;
        }
    }

    private static bool CheckDeviceIndex(JObject body, uint id, List<JObject> responses)
    {
        var deviceIndex = body.Value<int?>("DeviceIndex") ?? 0;
        if (deviceIndex == 0)
            return true;

        responses.Add(ButtplugProtocol.Error(id, ButtplugProtocol.ErrorDevice, $"未知的设备索引 {deviceIndex}"));
        return false;
    }

    private void HandleLinear(JObject body, uint id, List<JObject> responses)
    {
        var vectors = body["Vectors"] as JArray ?? [];
        foreach (var vector in vectors.OfType<JObject>())
        {
            var index = (int)(vector.Value<uint?>("Index") ?? 0);
            var position = vector.Value<double?>("Position") ?? double.NaN;
            var durationMilliseconds = vector.Value<uint?>("Duration") ?? 0;

            if (!double.IsFinite(position))
                continue;

            if (_bridge.ApplyLinear(index, position, durationMilliseconds / 1000d))
            {
                LastCommand = $"LinearCmd #{index} → {position:0.###}（{durationMilliseconds}ms）";
                Interlocked.Exchange(ref _lastCommandTick, Environment.TickCount64);
            }
        }

        responses.Add(ButtplugProtocol.Ok(id));
    }

    private void HandleScalar(JObject body, uint id, List<JObject> responses)
    {
        var scalars = body["Scalars"] as JArray ?? [];
        foreach (var scalar in scalars.OfType<JObject>())
        {
            var index = (int)(scalar.Value<uint?>("Index") ?? 0);
            var value = scalar.Value<double?>("Scalar") ?? double.NaN;

            if (!double.IsFinite(value))
                continue;

            if (_bridge.ApplyScalar(index, value))
            {
                LastCommand = $"ScalarCmd #{index} → {value:0.###}";
                Interlocked.Exchange(ref _lastCommandTick, Environment.TickCount64);
            }
        }

        responses.Add(ButtplugProtocol.Ok(id));
    }

    private void HandleRotate(JObject body, uint id, List<JObject> responses)
    {
        var rotations = body["Rotations"] as JArray ?? [];
        foreach (var rotation in rotations.OfType<JObject>())
        {
            var index = (int)(rotation.Value<uint?>("Index") ?? 0);
            var speed = rotation.Value<double?>("Speed") ?? double.NaN;
            var clockwise = rotation.Value<bool?>("Clockwise") ?? true;

            if (!double.IsFinite(speed))
                continue;

            if (_bridge.ApplyRotate(index, speed, clockwise))
            {
                LastCommand = $"RotateCmd #{index} → {speed:0.###}（{(clockwise ? "顺时针" : "逆时针")}）";
                Interlocked.Exchange(ref _lastCommandTick, Environment.TickCount64);
            }
        }

        responses.Add(ButtplugProtocol.Ok(id));
    }

    private void HandleVibrate(JObject body, uint id, List<JObject> responses)    {
        var speeds = body["Speeds"] as JArray ?? [];
        foreach (var speed in speeds.OfType<JObject>())
        {
            var index = (int)(speed.Value<uint?>("Index") ?? 0);
            var value = speed.Value<double?>("Speed") ?? double.NaN;

            if (!double.IsFinite(value))
                continue;

            if (_bridge.ApplyScalar(index, value))
            {
                LastCommand = $"VibrateCmd #{index} → {value:0.###}";
                Interlocked.Exchange(ref _lastCommandTick, Environment.TickCount64);
            }
        }

        responses.Add(ButtplugProtocol.Ok(id));
    }

    private void HandleSingleMotorVibrate(JObject body, uint id, List<JObject> responses)
    {
        var value = body.Value<double?>("Speed") ?? double.NaN;
        if (double.IsFinite(value))
        {
            foreach (var actuator in _bridge.Actuators.Where(a => a.Kind == ButtplugActuatorKind.Scalar))
                _bridge.ApplyScalar(actuator.Index, value);

            LastCommand = $"SingleMotorVibrateCmd → {value:0.###}";
            Interlocked.Exchange(ref _lastCommandTick, Environment.TickCount64);
        }

        responses.Add(ButtplugProtocol.Ok(id));
    }

    /// <summary>v1/v2 的 Fleshlight Launch 指令：Position 是 0~99，Speed 是 0~99（越大越快）。</summary>
    private void HandleLaunch(JObject body, uint id, List<JObject> responses)
    {
        var position = body.Value<double?>("Position") ?? double.NaN;
        var speed = body.Value<double?>("Speed") ?? 50;

        if (double.IsFinite(position))
        {
            var duration = Math.Clamp(1200 - 12 * speed, 100, 1500) / 1000d;
            if (_bridge.ApplyLinear(0, Math.Clamp(position / 99d, 0, 1), duration))
            {
                LastCommand = $"FleshlightLaunchFW12Cmd → {position:0}/{speed:0}";
                Interlocked.Exchange(ref _lastCommandTick, Environment.TickCount64);
            }
        }

        responses.Add(ButtplugProtocol.Ok(id));
    }

    private void OnIdleTimer(object state)
    {
        if (!IsRunning)
            return;

        // 每一拍都要问一次（内部记录上一拍的状态，用来判断"刚开始播放"这一刻）
        var ownPlaybackStarted = _bridge.TryTakeBackForOwnPlayback();

        // 排查用：有客户端连着就每 5 秒记一条「外部要求的值 / 轴实际值」，
        // 两者长期不一致说明外部指令没落到设备上（被脚本 / 运动提供器 / 归位盖住）
        if (ClientCount > 0 && Environment.TickCount64 - _lastSummaryTicks >= 5000)
        {
            _lastSummaryTicks = Environment.TickCount64;
            Logger.Info("Buttplug 状态：{0}", _bridge.DescribeStatus());
        }

        // 「后到的覆盖先到的」：外部软件控制期间，本程序自己的脚本（视频脚本 / 预设脚本）
        // 只要开始运动，就把控制权收回来交给脚本
        if (ownPlaybackStarted && _bridge.HasTakenOverAxes)
        {
            Logger.Info("检测到本程序自己的脚本开始播放，收回控制权（后到的覆盖先到的）");
            _bridge.ReleaseAll();
            RaiseStatus();
            return;
        }

        if (!_bridge.HasTakenOverAxes)
        {
            _loggedSilence = false;
            return;
        }

        // 排查用：接管期间外部软件几秒不发指令很常见（菜单、暂停、没有节拍的段落），
        // 记一条日志，事后能看出"设备不动"是发生在什么时刻
        var silence = Environment.TickCount64 - Interlocked.Read(ref _lastCommandTick);
        if (silence >= 5000 && !_loggedSilence)
        {
            _loggedSilence = true;
            Logger.Info("Buttplug 客户端已 {0:0.0} 秒没有发指令（菜单/暂停时正常，设备保持最后一个值）", silence / 1000d);
        }
        else if (silence < 5000 && _loggedSilence)
        {
            _loggedSilence = false;
            Logger.Info("Buttplug 客户端恢复发送指令");
        }

        // 0 = 关闭按空闲时间交还（默认）。只在对方明确停止（StopDeviceCmd / StopAllDevices）、
        // 断开连接、或本程序自己的脚本开始播放时才交还。
        var idleRestoreSeconds = _options.IdleRestoreSeconds;
        if (idleRestoreSeconds <= 0)
            return;

        var idle = Environment.TickCount64 - Interlocked.Read(ref _lastCommandTick);
        if (idle < idleRestoreSeconds * 1000L)
            return;

        Logger.Info("Buttplug 服务器：{0} 秒没有收到指令，把控制权交还给脚本", idleRestoreSeconds);
        _bridge.ReleaseAll();
        RaiseStatus();
    }

    private void RaiseStatus() => StatusChanged?.Invoke();

    public void Dispose() => Stop();

    /// <summary>
    /// 对"要求与 Intiface 完全一致"的客户端，设备名也照抄 Intiface 的写法
    /// （Intiface 对只暴露 L0 的 TCode 设备报的就是这个名字）；其它客户端仍用配置里的 DeviceName。
    /// </summary>
    private string DeviceNameFor(ClientConnection client)
        => client.IntifaceExact ? "TCode v0.3 (Single Linear Axis)" : _bridge.DeviceName;

    /// <summary>
    /// StopDeviceCmd / StopAllDevices 之后**延迟**交还控制权（默认 1.5 秒）。
    /// 实测这类客户端的指令节奏是 LinearCmd → StopDeviceCmd → LinearCmd → …（约 20 次/秒），
    /// 若在 StopDeviceCmd 上立刻 ReleaseAll，就会"交还 → 再接管"反复横跳：
    /// 每次都要绕过脚本、重建关键帧、动运动提供器，还和脚本互相抢 ⇒ 越玩越卡。
    /// 这里改成延后交还；期间只要又收到控制指令就把截止时间清掉（等价于"只是短暂停顿"）。
    /// </summary>
    private void ScheduleSoftRelease(ClientConnection client)
    {
        client.ReleaseDeadline = DateTime.UtcNow.AddSeconds(1.5);
        if (client.ReleaseScheduled)
            return;

        client.ReleaseScheduled = true;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(300).ConfigureAwait(false);

                    if (client.ReleaseDeadline is not { } deadline)
                        return;             // 期间又来了控制指令 ⇒ 取消交还

                    if (DateTime.UtcNow < deadline)
                        continue;

                    client.ReleaseDeadline = null;
                    client.ReleaseScheduled = false;

                    if (ClientCount > 0 && _bridge.HasTakenOverAxes)
                    {
                        _bridge.ReleaseAll();
                        RaiseStatus();
                        Logger.Info("Buttplug 客户端停顿超过 1.5 秒，交还控制权 [{0}]", DescribeClient(client));
                    }
                    return;
                }
            }
            catch (Exception e)
            {
                Logger.Warn(e, "Buttplug 延迟交还控制权时出错 [{0}]", DescribeClient(client));
            }
        });
    }

    private sealed class ClientConnection    {
        public string Remote { get; init; }
        public WebSocket Socket { get; set; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public int MessageVersion { get; set; } = ButtplugProtocol.MessageVersion;
        public string Name { get; set; }
        public bool Compat { get; set; }
        /// <summary>要求与 Intiface Central 逐字一致的老客户端（多余字段/多余消息都会让它崩）。</summary>
        public bool IntifaceExact { get; set; }
        /// <summary>StopDeviceCmd 之后计划交还控制权的时刻；期间又收到控制指令就清掉。</summary>
        public DateTime? ReleaseDeadline { get; set; }
        /// <summary>是否已经有一个等待交还的循环在跑。</summary>
        public bool ReleaseScheduled { get; set; }
        public bool LoggedFirstCommand { get; set; }
    }
}
