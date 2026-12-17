using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MultiFunPlayer.AiControl;

/// <summary>
/// MCP（Model Context Protocol, Streamable HTTP / JSON-RPC 2.0）协议处理器，
/// 同时作为 WebSocket / MCP 共用的语义工具分发器。
/// </summary>
internal sealed class AiMcpProtocol
{
    public const string DefaultProtocolVersion = "2025-03-26";
    public const string ServerName = "multifunplayer-ai-control";
    public const string ServerVersion = "1.0.0";

    private static readonly string[] SupportedProtocolVersions =
    [
        "2025-06-18",
        "2025-03-26",
        "2024-11-05",
    ];

    private readonly AiMotionOrchestrator _orchestrator;
    private readonly Action<string> _recordCommand;

    public AiMcpProtocol(AiMotionOrchestrator orchestrator, Action<string> recordCommand = null)
    {
        _orchestrator = orchestrator;
        _recordCommand = recordCommand;
    }

    /// <summary>
    /// 处理单条或批量 JSON-RPC 2.0 请求。纯通知（无 id）返回 null（HTTP 应回 202 Accepted）。
    /// </summary>
    public JToken HandleJsonRpc(string body)
    {
        JToken parsed;
        try
        {
            parsed = JToken.Parse(body);
        }
        catch (Exception e)
        {
            return ErrorResponse(null, -32700, $"无效的 JSON：{e.Message}");
        }

        if (parsed is JArray batch)
        {
            var responses = new JArray();
            foreach (var item in batch)
            {
                if (item is JObject obj)
                {
                    var resp = HandleSingleRequest(obj);
                    if (resp != null)
                        responses.Add(resp);
                }
                else
                {
                    responses.Add(ErrorResponse(null, -32600, "无效的 JSON-RPC 请求项"));
                }
            }

            return responses.Count > 0 ? responses : null;
        }

        if (parsed is JObject single)
            return HandleSingleRequest(single);

        return ErrorResponse(null, -32600, "请求体必须是 JSON 对象或数组");
    }

    private JObject HandleSingleRequest(JObject request)
    {
        var hasId = request.TryGetValue("id", out var idToken) && idToken.Type != JTokenType.Null;
        var method = request.Value<string>("method");
        var @params = request["params"] as JObject ?? [];

        if (string.IsNullOrWhiteSpace(method))
            return hasId ? ErrorResponse(idToken, -32600, "缺少 method 字段") : null;

        // 通知类消息无需响应
        if (!hasId && method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            JToken result = method switch
            {
                "initialize" => HandleInitialize(@params),
                "ping" => new JObject(),
                "tools/list" => new JObject { ["tools"] = BuildToolDefinitions() },
                "tools/call" => HandleToolsCall(@params),
                "resources/list" => new JObject { ["resources"] = BuildResourceDefinitions() },
                "resources/read" => HandleResourcesRead(@params),
                _ => null,
            };

            if (result == null)
                return hasId ? ErrorResponse(idToken, -32601, $"不支持的 MCP 方法：{method}") : null;

            return hasId ? SuccessResponse(idToken, result) : null;
        }
        catch (Exception e)
        {
            return hasId ? ErrorResponse(idToken, -32603, e.Message) : null;
        }
    }

    private JObject HandleInitialize(JObject @params)
    {
        var clientVersion = @params.Value<string>("protocolVersion");
        var negotiated = SupportedProtocolVersions.Contains(clientVersion, StringComparer.Ordinal)
            ? clientVersion
            : DefaultProtocolVersion;

        return new JObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JObject
            {
                ["tools"] = new JObject { ["listChanged"] = false },
                ["resources"] = new JObject { ["subscribe"] = false, ["listChanged"] = false },
            },
            ["serverInfo"] = new JObject
            {
                ["name"] = ServerName,
                ["version"] = ServerVersion,
            },
            ["instructions"] = BuildFastInstructions(),
        };
    }

    /// <summary>
    /// 把完整动作速查表与用户预设名直接内嵌到 MCP 系统指令中，
    /// 让模型在一句话控制时首轮直接调用动作工具，彻底省掉 get_status / list_motions 探路回合。
    /// </summary>
    private string BuildFastInstructions()
    {
        var catalog = _orchestrator.GetMotionCatalog();
        var grouped = catalog.Strokes
            .GroupBy(s => s.Category)
            .Select(g =>
            {
                var catName = g.Key switch
                {
                    "tease" => "挑逗",
                    "grind" => "研磨",
                    "thrust" => "抽动",
                    "long" => "长行程",
                    "roll" => "短翻滚",
                    _ => g.Key,
                };
                return $"- {catName}：{string.Join("、", g.Select(s => $"{s.Key}({s.ChineseName})"))}";
            });

        var presetLine = catalog.Presets.Count > 0
            ? $"当前可用预设脚本（play_preset）：{string.Join("、", catalog.Presets.Select(p => p.Name))}。"
            : "当前未配置 ScriptPreset 预设脚本。";

        var axesLine = catalog.SupportedAxes.Count > 0
            ? $"当前启用轴：{string.Join(",", catalog.SupportedAxes)}。"
            : string.Empty;

        return
            "你是直连 MultiFunPlayer 的低延迟多轴设备控制器。\n" +
            "【极速直控规则】用户发出任何控制意图（开始、换动作、快/慢/轻/重/深/浅、加扭转/振动、编排多阶段、播预设、开Ayva随机、暂停、停止）时，" +
            "严禁先调用 get_status 或 list_motions 探路！必须第一轮直接调用对应动作工具一次执行完毕。\n" +
            "只有在用户明确询问设备连接状态/当前参数/可用列表，或某次调用报错提示找不到预设名时，才调用 get_status 或 list_motions。\n" +
            "常用映射：说温柔/轻柔/挑逗/慢→play_stroke(orbit-tease, bpm=25~35, intensity=0.35~0.5)；" +
            "说快一点/慢一点/轻一点/重一点/深一点/加扭转→直接调用 adjust_motion；说停/停下→直接调用 stop；" +
            "说编一套流程/前戏加速高潮冷却→直接调用 run_routine。\n" +
            $"{axesLine} {presetLine}\n" +
            "内置 42 条多轴行程速查（play_stroke / run_routine 直接可用，传英文键或中文名均可）：\n" +
            string.Join("\n", grouped);
    }

    private JObject HandleToolsCall(JObject @params)
    {
        var toolName = @params.Value<string>("name");
        var arguments = @params["arguments"] as JObject ?? [];
        var commandResult = ExecuteTool(toolName, arguments);

        var payload = new JObject
        {
            ["ok"] = commandResult.Ok,
            ["message"] = commandResult.Message,
        };
        if (commandResult.Data != null)
            payload["data"] = JToken.FromObject(commandResult.Data);

        return new JObject
        {
            ["content"] = new JArray
            {
                new JObject
                {
                    ["type"] = "text",
                    ["text"] = payload.ToString(Formatting.Indented),
                },
            },
            ["isError"] = !commandResult.Ok,
        };
    }

    private JObject HandleResourcesRead(JObject @params)
    {
        var uri = @params.Value<string>("uri") ?? string.Empty;
        string json;
        if (uri.Equals("mfp://status", StringComparison.OrdinalIgnoreCase))
        {
            json = JsonConvert.SerializeObject(_orchestrator.GetFullStatus(), Formatting.Indented);
        }
        else if (uri.Equals("mfp://motions", StringComparison.OrdinalIgnoreCase))
        {
            json = JsonConvert.SerializeObject(_orchestrator.GetMotionCatalog(), Formatting.Indented);
        }
        else
        {
            throw new InvalidOperationException($"未知资源 URI：{uri}");
        }

        return new JObject
        {
            ["contents"] = new JArray
            {
                new JObject
                {
                    ["uri"] = uri,
                    ["mimeType"] = "application/json",
                    ["text"] = json,
                },
            },
        };
    }

    /// <summary>统一工具执行入口（供 MCP tools/call、WebSocket 指令共享）。</summary>
    public AiCommandResult ExecuteTool(string toolName, JObject args)
    {
        args ??= [];
        var name = (toolName ?? string.Empty).Trim();

        AiCommandResult result = name switch
        {
            "get_status" => new AiCommandResult(true, "已获取当前设备与 AI 编排状态。", _orchestrator.GetFullStatus()),
            "list_motions" => new AiCommandResult(true, "已获取可用行程、预设脚本与波形列表。", _orchestrator.GetMotionCatalog()),
            "play_stroke" => _orchestrator.PlayStroke(args.ToObject<AiPlayStrokeRequest>()),
            "play_wave" => _orchestrator.PlayWave(args.ToObject<AiPlayWaveRequest>()),
            "adjust_motion" => _orchestrator.AdjustMotion(args.ToObject<AiAdjustMotionRequest>()),
            "run_routine" => _orchestrator.RunRoutine(args.ToObject<AiRunRoutineRequest>()),
            "play_preset" => _orchestrator.PlayPreset(args.Value<string>("preset_name") ?? args.Value<string>("name"), args.Value<int?>("preset_index") ?? args.Value<int?>("index")),
            "control_ayva_random" => _orchestrator.ControlAyvaRandom(args.Value<string>("action")),
            "set_axis_pose" => _orchestrator.SetAxisPose(args.ToObject<AiAxisPoseRequest>()),
            "pause_resume" => _orchestrator.SetPaused(args.Value<bool?>("paused") ?? !_orchestrator.GetStateSnapshot().Paused),
            "stop" => _orchestrator.Stop("AI 指令停止"),
            _ => new AiCommandResult(false, $"未知工具：{name}"),
        };

        if (name is not ("get_status" or "list_motions"))
            _recordCommand?.Invoke($"{name} → {(result.Ok ? "OK" : "ERR")}: {result.Message}");

        return result;
    }

    private static JArray BuildResourceDefinitions() =>
    [
        new JObject
        {
            ["uri"] = "mfp://status",
            ["name"] = "MultiFunPlayer 当前状态",
            ["description"] = "已连接设备、各轴当前值、视频播放状态与 AI 动作编排状态快照",
            ["mimeType"] = "application/json",
        },
        new JObject
        {
            ["uri"] = "mfp://motions",
            ["name"] = "可用动作与预设目录",
            ["description"] = "42 条内置 Ayva 多轴行程、用户配置的 ScriptPreset 预设列表与支持的自定义波形",
            ["mimeType"] = "application/json",
        },
    ];

    private static JArray BuildToolDefinitions() =>
    [
        Tool("get_status", "仅当用户主动询问设备连接状态或当前参数时调用，控制设备前不要先调它。返回已连接输出目标、启用轴实时值、视频与 AI 编排状态。", new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject(),
        }),

        Tool("list_motions", "仅当用户要求查看完整动作/预设清单或预设名变更时调用，内置 42 条行程已在系统指令中提供，无需先调此工具。", new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject(),
        }),

        Tool("play_stroke", "直接播放内置多轴行程（支持英文键、中文名或风格词如 挑逗/研磨/抽动/长行程），无需先查询列表，立即在本地 50Hz 平滑驱动设备。", new JObject
        {
            ["type"] = "object",
            ["required"] = new JArray("stroke"),
            ["properties"] = new JObject
            {
                ["stroke"] = Prop("string", "行程名（如 orbit-tease、orbit-grind、down-forward、long-stroke-1，或中文名 环绕挑逗/环绕研磨/下前插，也支持口语词 挑逗/研磨/抽动）。"),
                ["bpm"] = Prop("number", "节奏速度（次/分钟，2~240，默认 40；20~35 慢柔，40~70 中速，80~140 快速）。"),
                ["intensity"] = Prop("number", "动作幅度强度（0.0~1.0，默认 0.7；越小越轻柔）。"),
                ["depth"] = Prop("number", "L0 中心深度偏移（-0.5~0.5，默认 0；负值偏浅/低位，正值偏深/高位）。"),
                ["transition_seconds"] = Prop("number", "从当前姿态平滑过渡到该动作的时长（秒，默认 0.5）。"),
                ["duration_seconds"] = Prop("number", "持续时长（秒）；省略或 <=0 表示持续运行直到下一条指令。"),
                ["vibrate"] = Prop("number", "可选：同步输出到振动轴 V0 的强度（0.0~1.0）。"),
                ["twist"] = new JObject
                {
                    ["type"] = "object",
                    ["description"] = "可选：当行程本身不含扭转时，叠加 R0 扭转动作。",
                    ["properties"] = new JObject
                    {
                        ["enabled"] = Prop("boolean", "是否启用 R0 扭转叠加"),
                        ["from"] = Prop("number", "扭转下限（0~1，默认 0.15）"),
                        ["to"] = Prop("number", "扭转上限（0~1，默认 0.85）"),
                        ["phase"] = Prop("number", "相位偏移（默认 0）"),
                        ["eccentricity"] = Prop("number", "偏心度（-1~1，默认 0）"),
                    },
                },
            },
        }),

        Tool("play_wave", "自定义多轴连续波形编排：为任意轴（L0/L1/L2/R0/R1/R2/V0 等）分别指定波形、范围、相位、偏心度与倍频，统一由主 BPM 与强度平滑驱动。", new JObject
        {
            ["type"] = "object",
            ["required"] = new JArray("axes"),
            ["properties"] = new JObject
            {
                ["name"] = Prop("string", "动作名称（显示在界面状态栏，可选）。"),
                ["bpm"] = Prop("number", "主节奏速度（2~240，默认 40）。"),
                ["intensity"] = Prop("number", "整体幅度强度（0~1，默认 1.0）。"),
                ["depth"] = Prop("number", "L0 中心深度偏移（-0.5~0.5，默认 0）。"),
                ["transition_seconds"] = Prop("number", "平滑切入时长（秒，默认 1.5）。"),
                ["duration_seconds"] = Prop("number", "持续时长（秒），省略则持续运行。"),
                ["vibrate"] = Prop("number", "可选：V0 振动强度（0~1）。"),
                ["axes"] = new JObject
                {
                    ["type"] = "array",
                    ["description"] = "各轴波形列表",
                    ["items"] = BuildWaveAxisItemSchema(),
                },
            },
        }),

        Tool("adjust_motion", "在不中断当前动作与相位的前提下，实时平滑微调速度（BPM）、幅度强度、深度、振动或跳到编排的下一阶段。", new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["bpm"] = Prop("number", "设置新的绝对 BPM（2~240）。"),
                ["bpm_delta"] = Prop("number", "相对增减 BPM（如 +15 或 -10）。"),
                ["bpm_multiplier"] = Prop("number", "按倍率调速（如 1.25 表示加快 25%，0.8 表示放慢 20%）。"),
                ["intensity"] = Prop("number", "设置新的绝对强度（0~1）。"),
                ["intensity_delta"] = Prop("number", "相对增减强度（如 +0.15 或 -0.2）。"),
                ["depth"] = Prop("number", "设置新的 L0 中心深度偏移（-0.5~0.5）。"),
                ["depth_delta"] = Prop("number", "相对增减深度偏移。"),
                ["vibrate"] = Prop("number", "设置 V0 振动强度（0~1，0 关闭）。"),
                ["next_stage"] = Prop("boolean", "设为 true 时立即平滑切到多阶段编排的下一阶段。"),
            },
        }),

        Tool("run_routine", "执行分阶段节奏编排（Routine）：一次下发多个阶段（如前戏→爬坡加速→高潮→冷却），支持阶段内 BPM/强度线性渐变、阶段间平滑融合、混合行程/自定义波形/预设/停顿/休息，支持循环。", new JObject
        {
            ["type"] = "object",
            ["required"] = new JArray("stages"),
            ["properties"] = new JObject
            {
                ["name"] = Prop("string", "整套编排名称（如「三分钟渐进体验」）。"),
                ["loop"] = Prop("boolean", "全部阶段结束后是否循环重头播放（默认 false，结束后自动停止归位）。"),
                ["stages"] = new JObject
                {
                    ["type"] = "array",
                    ["description"] = "按顺序执行的阶段列表",
                    ["items"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["name"] = Prop("string", "阶段名（如 前戏、加速、高潮、冷却）"),
                            ["mode"] = Prop("string", "阶段类型：stroke / wave / preset / pose / hold / rest（也可省略，按字段自动推断）"),
                            ["stroke"] = Prop("string", "stroke 模式的行程名"),
                            ["axes"] = new JObject
                            {
                                ["type"] = "array",
                                ["description"] = "wave 模式的各轴波形定义",
                                ["items"] = BuildWaveAxisItemSchema(),
                            },
                            ["preset_name"] = Prop("string", "preset 模式的 ScriptPreset 预设名"),
                            ["pose"] = new JObject { ["type"] = "object", ["description"] = "pose/hold 模式的目标轴位置字典，如 {\"L0\":0.8}" },
                            ["duration_seconds"] = Prop("number", "本阶段持续时长（秒）"),
                            ["transition_seconds"] = Prop("number", "切入本阶段的平滑过渡时长（秒，默认 1.5）"),
                            ["bpm"] = Prop("number", "恒定 BPM"),
                            ["bpm_start"] = Prop("number", "阶段起始 BPM（配合 bpm_end 实现渐进加速/减速）"),
                            ["bpm_end"] = Prop("number", "阶段结束 BPM"),
                            ["intensity"] = Prop("number", "恒定强度 0~1"),
                            ["intensity_start"] = Prop("number", "阶段起始强度 0~1"),
                            ["intensity_end"] = Prop("number", "阶段结束强度 0~1"),
                            ["depth"] = Prop("number", "L0 中心深度偏移（-0.5~0.5）"),
                            ["vibrate"] = Prop("number", "V0 振动强度（0~1）"),
                        },
                    },
                },
            },
        }),

        Tool("play_preset", "直接播放用户在「脚本预设（ScriptPreset）」插件里配置好的预设脚本（按预设名或序号），并自动切换界面到脚本预设标签页。", new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["preset_name"] = Prop("string", "预设名称（系统指令中已列出）。"),
                ["preset_index"] = Prop("integer", "预设序号（从 0 开始，与 preset_name 二选一）。"),
            },
        }),

        Tool("control_ayva_random", "控制内置的「Ayva 随机（AyvaRandom）」自由随机行程插件。", new JObject
        {
            ["type"] = "object",
            ["required"] = new JArray("action"),
            ["properties"] = new JObject
            {
                ["action"] = Prop("string", "操作：start（启动随机）、next（立即切下一段）、stop（停止）"),
            },
        }),

        Tool("set_axis_pose", "让一个或多个轴在指定时间内平滑移动到目标位置并保持（适合慢抬、停顿、定位等动作）。", new JObject
        {
            ["type"] = "object",
            ["required"] = new JArray("axes"),
            ["properties"] = new JObject
            {
                ["axes"] = new JObject
                {
                    ["type"] = "object",
                    ["description"] = "轴名到目标值（0~1）的映射，例如 {\"L0\": 0.9, \"R2\": 0.5}",
                },
                ["duration_seconds"] = Prop("number", "平滑移动耗时（秒，默认 1.0）。"),
                ["hold_seconds"] = Prop("number", "到达后保持多少秒再自动结束；省略则一直保持直到下次指令。"),
            },
        }),

        Tool("pause_resume", "暂停或恢复当前正在运行的 AI 动作编排（暂停时保持当前姿态）。", new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["paused"] = Prop("boolean", "true 暂停，false 恢复；省略则切换当前暂停状态。"),
            },
        }),

        Tool("stop", "立即停止所有 AI 动作编排 / 预设 / Ayva 控制，并将控制权交还给 MultiFunPlayer（轴按现有自动归位设置归位）。", new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject(),
        }),
    ];

    private static JObject BuildWaveAxisItemSchema() => new()
    {
        ["type"] = "object",
        ["required"] = new JArray("axis"),
        ["properties"] = new JObject
        {
            ["axis"] = Prop("string", "轴名，如 L0、L1、L2、R0、R1、R2、V0"),
            ["waveform"] = Prop("string", "波形：sine / tempest / triangle / saw / pulse / constant（默认 sine）"),
            ["min"] = Prop("number", "下限 0~1（别名 from）"),
            ["max"] = Prop("number", "上限 0~1（别名 to）"),
            ["value"] = Prop("number", "固定值 0~1（constant 模式快捷写法）"),
            ["phase"] = Prop("number", "相位（单位 90 度，1 表示 90° 错相，2 表示反相）"),
            ["eccentricity"] = Prop("number", "偏心度（-1~1，用于 tempest 波形）"),
            ["frequency_multiplier"] = Prop("number", "频率倍率（0.1~8，如 0.5 为半速，2 为倍速）"),
        },
    };

    private static JObject Tool(string name, string description, JObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema,
    };

    private static JObject Prop(string type, string description) => new()
    {
        ["type"] = type,
        ["description"] = description,
    };

    private static JObject SuccessResponse(JToken id, JToken result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static JObject ErrorResponse(JToken id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id ?? JValue.CreateNull(),
        ["error"] = new JObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };
}
