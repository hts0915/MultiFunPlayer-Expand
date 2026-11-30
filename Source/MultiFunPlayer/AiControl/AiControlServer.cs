using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace MultiFunPlayer.AiControl;

/// <summary>
/// 本地 AI 控制服务器（仅监听环回 127.0.0.1 与 ::1，无需管理员权限或 HTTP.sys URL ACL）。
/// <br/>
/// 单端口同时提供三种接入方式：
/// <list type="bullet">
///   <item>Streamable HTTP MCP：<c>POST /mcp</c></item>
///   <item>REST JSON API：<c>GET/POST /api/v1/*</c></item>
///   <item>双向 WebSocket：<c>GET /ws</c>（发送工具指令 + 实时接收状态变化推送）</item>
/// </list>
/// </summary>
internal sealed class AiControlServer : IDisposable
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;

    private readonly AiMotionOrchestrator _orchestrator;
    private readonly AiMcpProtocol _mcp;
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _acceptTasks = [];
    private readonly ConcurrentDictionary<Guid, WebSocket> _webSockets = new();

    private CancellationTokenSource _cts;
    private AiControlServerOptions _options;
    private int _boundPort = AiControlDefaults.DefaultPort;

    public event Action StatusChanged;

    public bool IsRunning { get; private set; }
    public int Port => IsRunning ? _boundPort : (_options?.Port ?? AiControlDefaults.DefaultPort);
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string McpUrl => $"{BaseUrl}/mcp";
    public string WebSocketUrl => $"ws://127.0.0.1:{Port}/ws";
    public int WebSocketClientCount => _webSockets.Count;
    public string LastCommand { get; private set; }
    public string LastError { get; private set; }
    public AiMotionOrchestrator Orchestrator => _orchestrator;

    public AiControlServer(AiMotionOrchestrator orchestrator)
    {
        _orchestrator = orchestrator;
        _mcp = new AiMcpProtocol(orchestrator, RecordCommand);
        _orchestrator.StateChanged += OnOrchestratorStateChanged;
    }

    public void Start(AiControlServerOptions options)
    {
        if (IsRunning)
            return;

        _options = options ?? new AiControlServerOptions();
        _orchestrator.Configure(_options);

        try
        {
            _cts = new CancellationTokenSource();
            var requestedPort = _options.Port;
            var started = 0;
            Exception lastError = null;

            // 当端口为 0（测试随机端口）时，先用 IPv4 拿到实际端口，再尝试同端口绑定 IPv6
            var actualPort = requestedPort;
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
                    Logger.Warn(e, "AI 控制服务器无法监听 {0}:{1}", address, actualPort);
                }
            }

            if (started == 0)
                throw lastError ?? new IOException("无法监听本地环回地址");

            _boundPort = actualPort;
            IsRunning = true;
            LastError = null;

            foreach (var listener in _listeners)
                _acceptTasks.Add(Task.Run(() => AcceptLoopAsync(listener, _cts.Token)));

            Logger.Info("AI 控制服务器已启动 [HTTP: {0}, MCP: {1}, WS: {2}]", BaseUrl, McpUrl, WebSocketUrl);
        }
        catch (Exception e)
        {
            LastError = e.Message;
            Logger.Error(e, "AI 控制服务器启动失败 [端口: {0}]", _options.Port);
            Stop();
        }

        RaiseStatus();
    }

    public void Stop()
    {
        if (!IsRunning && _listeners.Count == 0)
            return;

        IsRunning = false;

        try { _cts?.Cancel(); } catch { }

        foreach (var listener in _listeners)
        {
            try { listener.Stop(); } catch { }
        }
        _listeners.Clear();
        _acceptTasks.Clear();

        foreach (var (_, socket) in _webSockets)
        {
            try { socket.Abort(); } catch { }
            try { socket.Dispose(); } catch { }
        }
        _webSockets.Clear();

        _orchestrator.Stop("AI 控制服务器已停止");

        _cts?.Dispose();
        _cts = null;

        Logger.Info("AI 控制服务器已停止");
        RaiseStatus();
    }

    public void StopMotion()
    {
        _orchestrator.Stop("界面/快捷键手动停止");
        RecordCommand("手动停止 AI 动作");
        RaiseStatus();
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

                Logger.Warn(e, "AI 控制服务器接受连接失败");
                break;
            }

            _ = HandleClientAsync(client, token);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        var ownsDispose = true;
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();

            var request = await ReadHttpRequestAsync(stream, token);
            if (request == null)
                return;

            // WebSocket 升级：GET /ws
            if (request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                request.Path.Equals("/ws", StringComparison.OrdinalIgnoreCase) &&
                request.Headers.TryGetValue("Upgrade", out var upgrade) &&
                upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase))
            {
                ownsDispose = false;
                await HandleWebSocketAsync(client, stream, request, token);
                return;
            }

            var response = RouteHttpRequest(request);
            await WriteHttpResponseAsync(stream, response, token);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception e)
        {
            Logger.Warn(e, "AI 控制服务器处理请求出错");
        }
        finally
        {
            if (ownsDispose)
                client.Dispose();
        }
    }

    private HttpResponseData RouteHttpRequest(HttpRequestData req)
    {
        var method = req.Method.ToUpperInvariant();
        var path = req.Path;

        if (method == "OPTIONS")
            return new HttpResponseData(204, "No Content", null, null);

        // 健康检查与接口自描述
        if (method == "GET" && (path == "/" || path.Equals("/health", StringComparison.OrdinalIgnoreCase)))
        {
            var info = new JObject
            {
                ["ok"] = true,
                ["server"] = AiMcpProtocol.ServerName,
                ["version"] = AiMcpProtocol.ServerVersion,
                ["endpoints"] = new JObject
                {
                    ["mcp"] = McpUrl,
                    ["rest_base"] = $"{BaseUrl}/api/v1",
                    ["websocket"] = WebSocketUrl,
                },
                ["ai"] = JToken.FromObject(_orchestrator.GetStateSnapshot()),
            };
            return JsonResponse(200, "OK", info);
        }

        // MCP Streamable HTTP 端点
        if (path.Equals("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            if (method == "GET")
            {
                return JsonResponse(405, "Method Not Allowed", new JObject
                {
                    ["error"] = "请使用 POST /mcp 发送 JSON-RPC 2.0 MCP 请求；如需实时推送请连接 ws://.../ws。",
                });
            }

            if (method == "DELETE")
                return new HttpResponseData(204, "No Content", null, null);

            if (method != "POST")
                return JsonResponse(405, "Method Not Allowed", new JObject { ["error"] = "仅支持 POST /mcp" });

            var rpcResponse = _mcp.HandleJsonRpc(req.Body);
            if (rpcResponse == null)
                return new HttpResponseData(202, "Accepted", null, null);

            return JsonResponse(200, "OK", rpcResponse);
        }

        // REST API v1
        try
        {
            return (method, path.ToLowerInvariant()) switch
            {
                ("GET", "/api/v1/status") => CommandToHttp(new AiCommandResult(true, "OK", _orchestrator.GetFullStatus())),
                ("GET", "/api/v1/motions") => CommandToHttp(new AiCommandResult(true, "OK", _orchestrator.GetMotionCatalog())),
                ("POST", "/api/v1/motion/stroke") => ExecuteRestTool("play_stroke", req.Body),
                ("POST", "/api/v1/motion/wave") => ExecuteRestTool("play_wave", req.Body),
                ("POST", "/api/v1/motion/adjust") => ExecuteRestTool("adjust_motion", req.Body),
                ("POST", "/api/v1/routine") => ExecuteRestTool("run_routine", req.Body),
                ("POST", "/api/v1/preset/play") => ExecuteRestTool("play_preset", req.Body),
                ("POST", "/api/v1/ayva-random") => ExecuteRestTool("control_ayva_random", req.Body),
                ("POST", "/api/v1/axes/pose") => ExecuteRestTool("set_axis_pose", req.Body),
                ("POST", "/api/v1/pause") => ExecuteRestTool("pause_resume", req.Body),
                ("POST", "/api/v1/stop") => ExecuteRestTool("stop", req.Body),
                _ => JsonResponse(404, "Not Found", new JObject
                {
                    ["ok"] = false,
                    ["message"] = $"未知路径：{method} {path}",
                }),
            };
        }
        catch (JsonException e)
        {
            return JsonResponse(400, "Bad Request", new JObject
            {
                ["ok"] = false,
                ["message"] = $"请求体 JSON 解析失败：{e.Message}",
            });
        }
    }

    private HttpResponseData ExecuteRestTool(string toolName, string body)
    {
        var args = string.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
        var result = _mcp.ExecuteTool(toolName, args);
        return CommandToHttp(result);
    }

    private static HttpResponseData CommandToHttp(AiCommandResult result)
    {
        var json = new JObject
        {
            ["ok"] = result.Ok,
            ["message"] = result.Message,
        };
        if (result.Data != null)
            json["data"] = JToken.FromObject(result.Data);

        return result.Ok
            ? JsonResponse(200, "OK", json)
            : JsonResponse(400, "Bad Request", json);
    }

    private async Task HandleWebSocketAsync(TcpClient client, NetworkStream stream, HttpRequestData request, CancellationToken token)
    {
        var id = Guid.NewGuid();
        WebSocket socket = null;
        try
        {
            if (!request.Headers.TryGetValue("Sec-WebSocket-Key", out var key) || string.IsNullOrWhiteSpace(key))
            {
                await WriteHttpResponseAsync(stream, JsonResponse(400, "Bad Request", new JObject { ["error"] = "缺少 Sec-WebSocket-Key" }), token);
                return;
            }

            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + WebSocketGuid)));
            var handshake = new StringBuilder()
                .Append("HTTP/1.1 101 Switching Protocols\r\n")
                .Append("Connection: Upgrade\r\n")
                .Append("Upgrade: websocket\r\n")
                .Append($"Sec-WebSocket-Accept: {accept}\r\n\r\n")
                .ToString();

            await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), token);
            await stream.FlushAsync(token);

            socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
            _webSockets[id] = socket;
            RaiseStatus();

            // 连上后先推一次完整当前状态
            var hello = new JObject
            {
                ["event"] = "connected",
                ["data"] = JToken.FromObject(_orchestrator.GetFullStatus()),
            };
            await SendWsJsonAsync(socket, hello, token);

            var buffer = new byte[16 * 1024];
            var pending = new StringBuilder();
            while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var recv = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (recv.MessageType == WebSocketMessageType.Close)
                    break;

                pending.Append(Encoding.UTF8.GetString(buffer, 0, recv.Count));
                if (!recv.EndOfMessage)
                    continue;

                var text = pending.ToString();
                pending.Clear();

                JObject reply;
                try
                {
                    var msg = JObject.Parse(text);
                    var reqId = msg["id"];
                    var tool = msg.Value<string>("tool") ?? msg.Value<string>("action") ?? msg.Value<string>("command");
                    var arguments = msg["arguments"] as JObject ?? msg["params"] as JObject ?? msg;
                    var result = _mcp.ExecuteTool(tool, arguments);

                    reply = new JObject
                    {
                        ["event"] = "result",
                        ["tool"] = tool,
                        ["ok"] = result.Ok,
                        ["message"] = result.Message,
                    };
                    if (reqId != null)
                        reply["id"] = reqId;
                    if (result.Data != null)
                        reply["data"] = JToken.FromObject(result.Data);
                }
                catch (Exception e)
                {
                    reply = new JObject
                    {
                        ["event"] = "result",
                        ["ok"] = false,
                        ["message"] = $"WebSocket 消息解析失败：{e.Message}",
                    };
                }

                await SendWsJsonAsync(socket, reply, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        catch (Exception e)
        {
            Logger.Warn(e, "AI 控制 WebSocket 客户端异常");
        }
        finally
        {
            _webSockets.TryRemove(id, out _);
            try { if (socket is { State: WebSocketState.Open }) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch { }
            socket?.Dispose();
            client.Dispose();
            RaiseStatus();
        }
    }

    private void OnOrchestratorStateChanged(AiOrchestratorStateSnapshot snapshot)
    {
        RaiseStatus();

        if (_webSockets.IsEmpty)
            return;

        var payload = new JObject
        {
            ["event"] = "state_changed",
            ["data"] = JToken.FromObject(snapshot),
        };
        var bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));

        foreach (var (id, socket) in _webSockets)
        {
            if (socket.State != WebSocketState.Open)
                continue;

            _ = Task.Run(async () =>
            {
                try
                {
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
                }
                catch
                {
                    _webSockets.TryRemove(id, out _);
                }
            });
        }
    }

    private static Task SendWsJsonAsync(WebSocket socket, JToken json, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(json.ToString(Formatting.None));
        return socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, token);
    }

    private static async Task<HttpRequestData> ReadHttpRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var raw = new MemoryStream();
        var buffer = new byte[4096];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(buffer, token);
            if (read <= 0)
                return null;

            raw.Write(buffer, 0, read);
            if (raw.Length > MaxHeaderBytes)
                return null;

            headerEnd = FindHeaderTerminator(raw.GetBuffer(), (int)raw.Length);
        }

        var rawBytes = raw.GetBuffer();
        var totalBuffered = (int)raw.Length;
        var headerText = Encoding.ASCII.GetString(rawBytes, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0)
            return null;

        var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
            return null;

        var method = requestLine[0];
        var rawTarget = requestLine[1];
        var queryIndex = rawTarget.IndexOf('?');
        var path = queryIndex >= 0 ? rawTarget[..queryIndex] : rawTarget;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var sep = lines[i].IndexOf(':');
            if (sep <= 0)
                continue;

            var k = lines[i][..sep].Trim();
            var v = lines[i][(sep + 1)..].Trim();
            headers[k] = v;
        }

        var bodyStart = headerEnd + 4;
        var alreadyReadBody = totalBuffered - bodyStart;
        var bodyBytes = new MemoryStream();
        if (alreadyReadBody > 0)
            bodyBytes.Write(rawBytes, bodyStart, alreadyReadBody);

        string bodyText;
        if (headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            bodyText = await ReadChunkedBodyAsync(stream, bodyBytes, token);
        }
        else if (headers.TryGetValue("Content-Length", out var lenStr) &&
                 int.TryParse(lenStr, out var contentLength) && contentLength > 0)
        {
            if (contentLength > MaxBodyBytes)
                return null;

            while (bodyBytes.Length < contentLength)
            {
                var remaining = contentLength - (int)bodyBytes.Length;
                var read = await stream.ReadAsync(buffer, 0, Math.Min(buffer.Length, remaining), token);
                if (read <= 0)
                    break;
                bodyBytes.Write(buffer, 0, read);
            }

            bodyText = Encoding.UTF8.GetString(bodyBytes.GetBuffer(), 0, Math.Min((int)bodyBytes.Length, contentLength));
        }
        else
        {
            bodyText = string.Empty;
        }

        return new HttpRequestData(method, path, headers, bodyText);
    }

    private static async Task<string> ReadChunkedBodyAsync(NetworkStream stream, MemoryStream initial, CancellationToken token)
    {
        var decoded = new MemoryStream();
        var pending = initial.ToArray().ToList();
        var buffer = new byte[4096];

        async Task EnsureBytesAsync(int minCount)
        {
            while (pending.Count < minCount)
            {
                var read = await stream.ReadAsync(buffer, token);
                if (read <= 0)
                    throw new EndOfStreamException("Chunked 请求体提前结束");
                for (var i = 0; i < read; i++)
                    pending.Add(buffer[i]);
            }
        }

        async Task<string> ReadLineAsync()
        {
            while (true)
            {
                for (var i = 0; i + 1 < pending.Count; i++)
                {
                    if (pending[i] == '\r' && pending[i + 1] == '\n')
                    {
                        var line = Encoding.ASCII.GetString(pending.GetRange(0, i).ToArray());
                        pending.RemoveRange(0, i + 2);
                        return line;
                    }
                }

                await EnsureBytesAsync(pending.Count + 1);
            }
        }

        while (true)
        {
            var sizeLine = await ReadLineAsync();
            var semi = sizeLine.IndexOf(';');
            if (semi >= 0)
                sizeLine = sizeLine[..semi];

            var chunkSize = Convert.ToInt32(sizeLine.Trim(), 16);
            if (chunkSize == 0)
                break;

            if (decoded.Length + chunkSize > MaxBodyBytes)
                throw new InvalidOperationException("请求体超过限制");

            await EnsureBytesAsync(chunkSize + 2);
            decoded.Write(pending.GetRange(0, chunkSize).ToArray(), 0, chunkSize);
            pending.RemoveRange(0, chunkSize + 2);
        }

        return Encoding.UTF8.GetString(decoded.GetBuffer(), 0, (int)decoded.Length);
    }

    private static int FindHeaderTerminator(byte[] buffer, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static HttpResponseData JsonResponse(int statusCode, string reason, JToken json)
        => new(statusCode, reason, "application/json; charset=utf-8", json.ToString(Formatting.None));

    private static async Task WriteHttpResponseAsync(NetworkStream stream, HttpResponseData response, CancellationToken token)
    {
        var bodyBytes = string.IsNullOrEmpty(response.Body) ? [] : Encoding.UTF8.GetBytes(response.Body);
        var header = new StringBuilder()
            .Append($"HTTP/1.1 {response.StatusCode} {response.ReasonPhrase}\r\n")
            .Append("Access-Control-Allow-Origin: *\r\n")
            .Append("Access-Control-Allow-Methods: GET, POST, DELETE, OPTIONS\r\n")
            .Append("Access-Control-Allow-Headers: Content-Type, Accept, Mcp-Session-Id, Mcp-Protocol-Version, Authorization\r\n")
            .Append($"Content-Length: {bodyBytes.Length}\r\n")
            .Append("Connection: close\r\n");

        if (!string.IsNullOrEmpty(response.ContentType))
            header.Append($"Content-Type: {response.ContentType}\r\n");

        header.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()), token);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, token);
        await stream.FlushAsync(token);
    }

    private void RecordCommand(string summary)
    {
        LastCommand = summary;
        RaiseStatus();
    }

    private void RaiseStatus() => StatusChanged?.Invoke();

    public void Dispose()
    {
        _orchestrator.StateChanged -= OnOrchestratorStateChanged;
        Stop();
    }

    private sealed record HttpRequestData(string Method, string Path, Dictionary<string, string> Headers, string Body);
    private sealed record HttpResponseData(int StatusCode, string ReasonPhrase, string ContentType, string Body);
}
