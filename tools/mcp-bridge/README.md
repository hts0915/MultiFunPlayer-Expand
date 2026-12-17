# MultiFunPlayer AI 控制接入指南（MCP / HTTP / WebSocket）

在 MultiFunPlayer 主界面「输出目标」底部勾选 **AI 控制服务**（或在「设置 → AI 控制」里开启）后，本机将监听 `127.0.0.1:12346`，同时提供：

- **Streamable HTTP MCP**：`http://127.0.0.1:12346/mcp`
- **REST JSON API**：`http://127.0.0.1:12346/api/v1/*`
- **WebSocket（双向控制 + 状态推送）**：`ws://127.0.0.1:12346/ws`

---

## 方式一：DeepSeek Harness（`cordis.patch.yml`，已支持 `@deepseek-ai/dsh-mcp-client`）

在 `C:\Users\<用户名>\.dsh\profiles\desktop\cordis.patch.yml` 末尾追加：

```yaml
- id: mcp-multifunplayer
  name: "@deepseek-ai/dsh-mcp-client"
  config:
    serverName: multifunplayer
    transport: streamable-http
    url: http://127.0.0.1:12346/mcp
    failOnStartupError: false
    reconnect:
      enabled: true
      initialDelayMs: 1000
      maxDelayMs: 15000
      maxAttempts: 20
```

重启或重载 DeepSeek Harness 后，模型将直接获得 `mcp__multifunplayer__*` 共 11 个原生工具。

## 方式二：通用 Streamable HTTP MCP（Antigravity / Cursor / Claude Code）

直接点软件「设置 → AI 控制 → 复制 MCP 配置 JSON」，或手动填入：

```json
{
  "mcpServers": {
    "multifunplayer": {
      "url": "http://127.0.0.1:12346/mcp"
    }
  }
}
```

## 方式二：stdio MCP（支持 Claude Desktop / stdio-only 客户端）

使用本目录零依赖桥接脚本（需要 Node.js >= 18，无需 `npm install`）：

```json
{
  "mcpServers": {
    "multifunplayer": {
      "command": "node",
      "args": ["D:\\AI\\Antigravity\\Project\\multifunplayer\\tools\\mcp-bridge\\mfp-mcp.mjs"],
      "env": {
        "MFP_AI_URL": "http://127.0.0.1:12346/mcp"
      }
    }
  }
}
```

## 方式三：REST HTTP API（适合 Deepseek Harness Skill / SillyTavern / 自定义脚本）

```powershell
# 查看状态
Invoke-RestMethod http://127.0.0.1:12346/api/v1/status

# 列出 42 条内置行程与用户预设
Invoke-RestMethod http://127.0.0.1:12346/api/v1/motions

# 播放指定行程（支持英文键或中文名）
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:12346/api/v1/motion/stroke -ContentType "application/json; charset=utf-8" -Body '{"stroke":"orbit-tease","bpm":35,"intensity":0.5,"transition_seconds":2}'

# 运行中无缝提速加深
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:12346/api/v1/motion/adjust -ContentType "application/json; charset=utf-8" -Body '{"bpm_multiplier":1.3,"intensity_delta":0.2}'

# 下发多阶段编排（前戏 → 加速 → 冷却）
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:12346/api/v1/routine -ContentType "application/json; charset=utf-8" -Body '{"name":"三段渐进","stages":[{"name":"前戏","stroke":"orbit-tease","bpm":28,"intensity":0.4,"duration_seconds":30},{"name":"爬坡","stroke":"down-forward","bpm_start":35,"bpm_end":75,"intensity_start":0.5,"intensity_end":0.9,"duration_seconds":45},{"name":"冷却","stroke":"orbit-grind","bpm_start":45,"bpm_end":20,"intensity_start":0.5,"intensity_end":0.2,"duration_seconds":25}]}'

# 停止并交还控制权
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:12346/api/v1/stop
```

## 方式四：Agent Skill

如果你的 Harness（如 Deepseek Harness）使用 Skill + 命令行模式，直接把同目录下的 [SKILL.md](./SKILL.md) 放进它的 Skills 目录即可。
