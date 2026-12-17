using MultiFunPlayer.AiControl;
using Newtonsoft.Json.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;

namespace MultiFunPlayer.Tests;

public sealed class AiControlServerAndMcpTests
{
    private static (FakeAiControlHost Host, AiMotionOrchestrator Orch, AiControlServer Server) CreateRunningServer()
    {
        var host = new FakeAiControlHost();
        var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);
        var server = new AiControlServer(orch);
        server.Start(new AiControlServerOptions(Port: 0, AutoPauseVideoOnTakeover: true));
        Assert.True(server.IsRunning);
        Assert.True(server.Port > 0);
        return (host, orch, server);
    }

    private static HttpClient CreateLoopbackClient(string baseUrl)
        => new(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(baseUrl) };

    [Fact]
    public async Task RestApi_StatusMotionsStrokeAdjustStop_WorkEndToEnd()
    {
        var (host, orch, server) = CreateRunningServer();
        using var _ = server;
        using var __ = orch;
        using var http = CreateLoopbackClient(server.BaseUrl);

        // 1. GET /api/v1/status
        var statusJson = JObject.Parse(await http.GetStringAsync("/api/v1/status"));
        Assert.True(statusJson.Value<bool>("ok"));
        Assert.Equal(1, statusJson["data"]!.Value<int>("connected_output_count"));

        // 2. GET /api/v1/motions
        var motionsJson = JObject.Parse(await http.GetStringAsync("/api/v1/motions"));
        Assert.True(motionsJson.Value<bool>("ok"));
        Assert.Equal(42, ((JArray)motionsJson["data"]!["strokes"]!).Count);
        Assert.Equal(2, ((JArray)motionsJson["data"]!["presets"]!).Count);

        // 3. POST /api/v1/motion/stroke
        var strokeResp = await http.PostAsync("/api/v1/motion/stroke",
            new StringContent("""{"stroke":"环绕研磨","bpm":50,"intensity":0.6}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, strokeResp.StatusCode);
        var strokeBody = JObject.Parse(await strokeResp.Content.ReadAsStringAsync());
        Assert.True(strokeBody.Value<bool>("ok"));
        Assert.Equal("orbit-grind", strokeBody["data"]!.Value<string>("motion_name"));
        Assert.True(host.OwnsLiveOverride);

        // 4. POST /api/v1/motion/adjust
        var adjResp = await http.PostAsync("/api/v1/motion/adjust",
            new StringContent("""{"bpm":80}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, adjResp.StatusCode);

        // 5. POST /api/v1/stop
        var stopResp = await http.PostAsync("/api/v1/stop", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, stopResp.StatusCode);
        Assert.False(orch.GetStateSnapshot().Active);
        Assert.False(host.OwnsLiveOverride);
    }

    [Fact]
    public async Task RestApi_CorsPreflight_Returns204()
    {
        var (_, orch, server) = CreateRunningServer();
        using var _ = server;
        using var __ = orch;
        using var http = CreateLoopbackClient(server.BaseUrl);

        using var req = new HttpRequestMessage(HttpMethod.Options, "/mcp");
        var resp = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);
        Assert.True(resp.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task McpEndpoint_FullHandshakeToolsAndResources_WorkEndToEnd()
    {
        var (_, orch, server) = CreateRunningServer();
        using var _ = server;
        using var __ = orch;
        using var http = CreateLoopbackClient(server.BaseUrl);

        async Task<HttpResponseMessage> PostMcp(string json) =>
            await http.PostAsync("/mcp", new StringContent(json, Encoding.UTF8, "application/json"));

        // 1. initialize
        var initResp = await PostMcp("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""");
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
        var initJson = JObject.Parse(await initResp.Content.ReadAsStringAsync());
        Assert.Equal("2025-03-26", initJson["result"]!.Value<string>("protocolVersion"));
        Assert.Equal(AiMcpProtocol.ServerName, initJson["result"]!["serverInfo"]!.Value<string>("name"));
        var instructions = initJson["result"]!.Value<string>("instructions")!;
        Assert.Contains("极速直控规则", instructions);
        Assert.Contains("orbit-tease", instructions);
        Assert.Contains("测试预设A", instructions);

        // 2. notifications/initialized → 202 Accepted
        var notifResp = await PostMcp("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Equal(HttpStatusCode.Accepted, notifResp.StatusCode);

        // 3. tools/list → 11 个工具
        var listResp = await PostMcp("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var listJson = JObject.Parse(await listResp.Content.ReadAsStringAsync());
        var tools = (JArray)listJson["result"]!["tools"]!;
        Assert.Equal(11, tools.Count);
        Assert.Contains(tools, t => t.Value<string>("name") == "run_routine");

        // 4. tools/call → play_stroke
        var callResp = await PostMcp("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"play_stroke","arguments":{"stroke":"down-forward","bpm":55,"intensity":0.75}}}""");
        var callJson = JObject.Parse(await callResp.Content.ReadAsStringAsync());
        Assert.False(callJson["result"]!.Value<bool>("isError"));
        Assert.True(orch.GetStateSnapshot().Active);

        // 5. resources/read → mfp://status
        var resResp = await PostMcp("""{"jsonrpc":"2.0","id":4,"method":"resources/read","params":{"uri":"mfp://status"}}""");
        var resJson = JObject.Parse(await resResp.Content.ReadAsStringAsync());
        var text = resJson["result"]!["contents"]![0]!.Value<string>("text")!;
        var statusObj = JObject.Parse(text);
        Assert.True(statusObj["ai"]!.Value<bool>("active"));
        Assert.Equal("down-forward", statusObj["ai"]!.Value<string>("motion_name"));

        // 6. tools/call → stop
        var stopResp = await PostMcp("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"stop","arguments":{}}}""");
        var stopJson = JObject.Parse(await stopResp.Content.ReadAsStringAsync());
        Assert.False(stopJson["result"]!.Value<bool>("isError"));
        Assert.False(orch.GetStateSnapshot().Active);
    }

    [Fact]
    public async Task WebSocketEndpoint_ExecutesToolAndReceivesEvents()
    {
        var (_, orch, server) = CreateRunningServer();
        using var _ = server;
        using var __ = orch;
        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;

        await ws.ConnectAsync(new Uri(server.WebSocketUrl), CancellationToken.None);

        async Task<JObject> ReceiveJsonAsync()
        {
            var buf = new byte[16 * 1024];
            var sb = new StringBuilder();
            while (true)
            {
                var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                if (r.EndOfMessage)
                    return JObject.Parse(sb.ToString());
            }
        }

        // 1. 收到 connected 欢迎事件
        var connected = await ReceiveJsonAsync();
        Assert.Equal("connected", connected.Value<string>("event"));

        // 2. 发送 play_stroke 指令
        var cmdBytes = Encoding.UTF8.GetBytes("""{"id":"req-1","tool":"play_stroke","arguments":{"stroke":"orbit-tease","bpm":32,"intensity":0.5}}""");
        await ws.SendAsync(cmdBytes, WebSocketMessageType.Text, true, CancellationToken.None);

        // 可能先收到 state_changed 再收到 result，两条都读出来校验
        var messages = new List<JObject> { await ReceiveJsonAsync(), await ReceiveJsonAsync() };
        var resultMsg = messages.FirstOrDefault(m => m.Value<string>("event") == "result");
        var stateMsg = messages.FirstOrDefault(m => m.Value<string>("event") == "state_changed");

        Assert.NotNull(resultMsg);
        Assert.True(resultMsg.Value<bool>("ok"));
        Assert.Equal("req-1", resultMsg.Value<string>("id"));
        Assert.NotNull(stateMsg);
        Assert.True(stateMsg["data"]!.Value<bool>("active"));
    }
}
