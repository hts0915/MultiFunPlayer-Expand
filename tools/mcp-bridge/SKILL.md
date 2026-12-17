---
name: multifunplayer-control
description: 通过本地 MCP 或 HTTP API 控制 MultiFunPlayer 中文增强版，编排 OSR6 等多轴设备的高层动作、节奏、波形、预设脚本与分阶段体验。
---

# MultiFunPlayer 设备控制技能

当用户希望由 AI 控制、编排、调速、切换预设或停止本地 OSR6 / TCode 多轴设备时使用本技能。

- **MCP 端点**：`http://127.0.0.1:12346/mcp`
- **REST 基地址**：`http://127.0.0.1:12346/api/v1`

> 若环境已配置 `multifunplayer` MCP 工具，优先直接调用 MCP 工具；否则通过 PowerShell `Invoke-RestMethod` 或 `curl` 调用对应的 REST 端点。

## 推荐工作流

1. **先了解现场**：调用 `get_status`（`GET /api/v1/status`）确认输出设备是否已连接、启用了哪些轴（如 `L0/L1/L2/R0/R1/R2/V0`），再按需调用 `list_motions`（`GET /api/v1/motions`）查 42 条内置行程与用户预设。
2. **温柔起手，平滑推进**：优先使用 `play_stroke`（低 BPM 如 25~40、强度 0.35~0.6）或 `run_routine`（用 `bpm_start`/`bpm_end` 与 `intensity_start`/`intensity_end` 渐进过渡），过渡时间 `transition_seconds` 默认 1.5~2.5 秒。
3. **运行中微调不打断**：用户说“快一点 / 慢一点 / 轻一点 / 深一点 / 加点扭转”时，调用 `adjust_motion`（`POST /api/v1/motion/adjust`），不要停止重启。
4. **随时响应停止**：用户要求停止或结束体验时，立刻调用 `stop`（`POST /api/v1/stop`）交还控制权。

## 工具与 REST 端点速查

| MCP 工具 | REST 端点 | 主要参数 |
|---|---|---|
| `get_status` | `GET /api/v1/status` | 无 |
| `list_motions` | `GET /api/v1/motions` | 无 |
| `play_stroke` | `POST /api/v1/motion/stroke` | `stroke`（英文键或中文名）, `bpm` (2~240), `intensity` (0~1), `depth` (-0.5~0.5), `transition_seconds`, `duration_seconds`, `vibrate`, `twist` |
| `play_wave` | `POST /api/v1/motion/wave` | `name`, `bpm`, `intensity`, `axes: [{axis, waveform, min, max, phase, eccentricity, frequency_multiplier}]` |
| `adjust_motion` | `POST /api/v1/motion/adjust` | `bpm` / `bpm_delta` / `bpm_multiplier`, `intensity` / `intensity_delta`, `depth`, `vibrate`, `twist`, `next_stage` |
| `run_routine` | `POST /api/v1/routine` | `name`, `loop`, `stages: [{name, mode, stroke, axes, preset_name, pose, duration_seconds, transition_seconds, bpm, bpm_start, bpm_end, intensity, intensity_start, intensity_end, depth, vibrate}]` |
| `play_preset` | `POST /api/v1/preset/play` | `preset_name` 或 `preset_index` |
| `control_ayva_random` | `POST /api/v1/ayva-random` | `action`: `"start"` \| `"next"` \| `"stop"` |
| `set_axis_pose` | `POST /api/v1/axes/pose` | `axes: {"L0": 0.8}`, `duration_seconds`, `hold_seconds` |
| `pause_resume` | `POST /api/v1/pause` | `paused`: `true` \| `false`（可省略切换） |
| `stop` | `POST /api/v1/stop` | 无 |

## 常用内置行程风格速查

- **轻柔挑逗（tease）**：`orbit-tease`（环绕挑逗）、`vortex-tease`（漩涡挑逗）、`left-right-tease`（左右挑逗）、`tease-up-down-circle-right`（上下绕圈·右）
- **研磨贴合（grind）**：`orbit-grind`（环绕研磨）、`grind-circular`（圆周研磨）、`grind-vortex`（漩涡研磨）、`forward-back-grind`（前后研磨）
- **节奏抽动（thrust）**：`down-forward`（下前插）、`down-backward`（下后拉）、`thrust-forward-swirl`（向前顶·旋）、`back-thrust-down-swirl`（后顶下压·旋）
- **大行程（long）**：`long-stroke-1` ~ `long-stroke-5`
- **短促翻滚（roll）**：`short-low-roll-forward` / `short-mid-roll-forward` / `short-high-roll-forward`
