using Newtonsoft.Json;
using NLog;
using System.IO;

namespace MultiFunPlayer.AiControl;

/// <summary>
/// 42 条内置 Ayva TempestStroke 行程库与通用波形求值器。
/// 优先读取 Plugins/AyvaRandom.strokes.json（与 AyvaRandom 插件共享数据源），找不到时退回内置常用子集。
/// </summary>
internal sealed class AiStrokeLibrary
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private readonly Dictionary<string, Dictionary<string, AiStrokeAxisParameter>> _strokes;
    private readonly List<AiStrokeDescriptor> _descriptors;

    public static readonly IReadOnlyDictionary<string, (string ChineseName, string Category)> KnownMetadata =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["down-forward"] = ("下前插", "thrust"),
            ["down-backward"] = ("下后拉", "thrust"),
            ["back-thrust-down"] = ("后顶下压", "thrust"),
            ["back-thrust-down-swirl"] = ("后顶下压·旋", "thrust"),
            ["thrust-forward"] = ("向前顶", "thrust"),
            ["thrust-forward-swirl"] = ("向前顶·旋", "thrust"),
            ["lean-forward-thrust-down"] = ("前倾下压", "thrust"),
            ["lean-forward-thrust-down-swirl"] = ("前倾下压·旋", "thrust"),
            ["diagonal-down-back"] = ("斜向下后", "thrust"),
            ["diagonal-down-forward"] = ("斜向下前", "thrust"),
            ["orbit-tease"] = ("环绕挑逗", "tease"),
            ["left-right-tease"] = ("左右挑逗", "tease"),
            ["forward-back-tease"] = ("前后挑逗", "tease"),
            ["vortex-tease"] = ("漩涡挑逗", "tease"),
            ["swirl-tease"] = ("旋涡挑逗", "tease"),
            ["forward-back-grind"] = ("前后研磨", "grind"),
            ["orbit-grind"] = ("环绕研磨", "grind"),
            ["short-low-roll-forward"] = ("短·低位翻滚·前", "roll"),
            ["short-low-roll-backward"] = ("短·低位翻滚·后", "roll"),
            ["short-mid-roll-forward"] = ("短·中位翻滚·前", "roll"),
            ["short-mid-roll-backward"] = ("短·中位翻滚·后", "roll"),
            ["short-high-roll-forward"] = ("短·高位翻滚·前", "roll"),
            ["short-high-roll-backward"] = ("短·高位翻滚·后", "roll"),
            ["long-stroke-1"] = ("长行程 1", "long"),
            ["long-stroke-2"] = ("长行程 2", "long"),
            ["long-stroke-3"] = ("长行程 3", "long"),
            ["long-stroke-4"] = ("长行程 4", "long"),
            ["long-stroke-5"] = ("长行程 5", "long"),
            ["grind-circular"] = ("圆周研磨", "grind"),
            ["grind-vortex"] = ("漩涡研磨", "grind"),
            ["grind-forward-back"] = ("前后研磨·同步", "grind"),
            ["grind-forward-back-phased"] = ("前后研磨·错相", "grind"),
            ["grind-forward-back-tilt"] = ("前后研磨·倾斜", "grind"),
            ["grind-forward-tilt"] = ("前向研磨·倾斜", "grind"),
            ["tease-orbit-right"] = ("环绕挑逗·右", "tease"),
            ["tease-orbit-left"] = ("环绕挑逗·左", "tease"),
            ["tease-left-right-rock"] = ("左右摇摆挑逗", "tease"),
            ["tease-down-back"] = ("下后挑逗", "tease"),
            ["tease-back-swirl-right"] = ("后旋挑逗·右", "tease"),
            ["tease-back-swirl-left"] = ("后旋挑逗·左", "tease"),
            ["tease-up-down-circle-right"] = ("上下绕圈·右", "tease"),
            ["tease-up-down-circle-left"] = ("上下绕圈·左", "tease"),
        };

    public IReadOnlyList<AiStrokeDescriptor> Descriptors => _descriptors;

    public AiStrokeLibrary(string strokesJsonPath = null)
    {
        _strokes = LoadStrokes(strokesJsonPath);
        _descriptors = _strokes
            .Select(kv =>
            {
                var (chinese, category) = KnownMetadata.TryGetValue(kv.Key, out var meta)
                    ? meta
                    : (kv.Key, "custom");
                var activeAxes = kv.Value
                    .Where(a => Math.Abs(a.Value.To - a.Value.From) > 1e-4 || Math.Abs(a.Value.From - 0.5) > 1e-4)
                    .Select(a => a.Key)
                    .ToList();
                if (activeAxes.Count == 0)
                    activeAxes = [.. kv.Value.Keys];

                return new AiStrokeDescriptor(kv.Key, chinese, category, activeAxes);
            })
            .ToList();
    }

    /// <summary>自然语言风格词快捷映射，避免大模型传口语词时报错重试。</summary>
    private static readonly IReadOnlyDictionary<string, string> StyleAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["tease"] = "orbit-tease",
            ["gentle"] = "orbit-tease",
            ["soft"] = "orbit-tease",
            ["slow"] = "orbit-tease",
            ["挑逗"] = "orbit-tease",
            ["温柔"] = "orbit-tease",
            ["轻柔"] = "orbit-tease",
            ["前戏"] = "orbit-tease",
            ["grind"] = "orbit-grind",
            ["研磨"] = "orbit-grind",
            ["贴合"] = "orbit-grind",
            ["circle"] = "grind-circular",
            ["circular"] = "grind-circular",
            ["画圈"] = "grind-circular",
            ["绕圈"] = "grind-circular",
            ["圆周"] = "grind-circular",
            ["swirl"] = "vortex-tease",
            ["vortex"] = "vortex-tease",
            ["旋涡"] = "vortex-tease",
            ["漩涡"] = "vortex-tease",
            ["thrust"] = "down-forward",
            ["updown"] = "down-forward",
            ["stroke"] = "down-forward",
            ["抽动"] = "down-forward",
            ["上下"] = "down-forward",
            ["抽插"] = "down-forward",
            ["long"] = "long-stroke-1",
            ["deep"] = "long-stroke-1",
            ["长行程"] = "long-stroke-1",
            ["深"] = "long-stroke-1",
            ["roll"] = "short-mid-roll-forward",
            ["翻滚"] = "short-mid-roll-forward",
            ["短行程"] = "short-mid-roll-forward",
        };

    public bool TryResolve(string query, out string canonicalKey, out string displayName, out IReadOnlyDictionary<string, AiStrokeAxisParameter> parameters)
    {
        canonicalKey = null;
        displayName = null;
        parameters = null;

        if (string.IsNullOrWhiteSpace(query))
            return false;

        var trimmed = query.Trim();

        // 1. 精确英文键匹配
        if (_strokes.TryGetValue(trimmed, out var exact))
        {
            canonicalKey = _strokes.Keys.First(k => k.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            displayName = DisplayNameOf(canonicalKey);
            parameters = exact;
            return true;
        }

        // 2. 精确中文名匹配
        var byChinese = _descriptors.FirstOrDefault(d => d.ChineseName.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (byChinese != null && _strokes.TryGetValue(byChinese.Key, out var zhMatch))
        {
            canonicalKey = byChinese.Key;
            displayName = byChinese.ChineseName;
            parameters = zhMatch;
            return true;
        }

        // 3. 容错模糊匹配（去除空格/横杠/点号后的子串匹配）
        var normalized = Normalize(trimmed);
        var fuzzy = _descriptors.FirstOrDefault(d =>
            Normalize(d.Key).Contains(normalized, StringComparison.OrdinalIgnoreCase) ||
            Normalize(d.ChineseName).Contains(normalized, StringComparison.OrdinalIgnoreCase));
        if (fuzzy != null && _strokes.TryGetValue(fuzzy.Key, out var fuzzyMatch))
        {
            canonicalKey = fuzzy.Key;
            displayName = fuzzy.ChineseName;
            parameters = fuzzyMatch;
            return true;
        }

        // 4. 风格/意图别名兜底（如 "挑逗" / "温柔" / "研磨" / "上下" / "深"）
        if (StyleAliases.TryGetValue(normalized, out var aliasKey) && _strokes.TryGetValue(aliasKey, out var aliasMatch))
        {
            canonicalKey = aliasKey;
            displayName = DisplayNameOf(aliasKey);
            parameters = aliasMatch;
            return true;
        }

        var aliasContains = StyleAliases.FirstOrDefault(kv => normalized.Contains(kv.Key, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(aliasContains.Value) && _strokes.TryGetValue(aliasContains.Value, out var aliasContainsMatch))
        {
            canonicalKey = aliasContains.Value;
            displayName = DisplayNameOf(aliasContains.Value);
            parameters = aliasContainsMatch;
            return true;
        }

        return false;
    }

    public static string DisplayNameOf(string key)
        => KnownMetadata.TryGetValue(key, out var meta) ? meta.ChineseName : key;

    /// <summary>
    /// 统一波形求值器，输出保证在 [0, 1]。
    /// </summary>
    public static double EvaluateWaveform(AiStrokeAxisParameter p, double angle)
    {
        var waveform = string.IsNullOrWhiteSpace(p.Waveform) ? "tempest" : p.Waveform.ToLowerInvariant();
        if (waveform == "constant" || Math.Abs(p.To - p.From) < 1e-9)
            return Math.Clamp(p.From, 0, 1);

        var scale = 0.5 * (p.To - p.From);
        var midpoint = 0.5 * (p.To + p.From);
        var a = (angle * p.FrequencyMultiplier) + (0.5 * Math.PI * p.Phase);

        double raw;
        switch (waveform)
        {
            case "sine":
                raw = midpoint - (scale * Math.Cos(a));
                break;

            case "triangle":
            {
                // [0, 1) 周期位置：0 → 0.5 从 From 线性到 To，0.5 → 1 回到 From
                var cycle = PositiveModulo(a / (2 * Math.PI), 1.0);
                var tri = cycle < 0.5 ? cycle * 2.0 : (1.0 - cycle) * 2.0;
                raw = p.From + ((p.To - p.From) * tri);
                break;
            }

            case "saw":
            {
                var cycle = PositiveModulo(a / (2 * Math.PI), 1.0);
                raw = p.From + ((p.To - p.From) * cycle);
                break;
            }

            case "pulse":
            {
                // 带平滑过渡沿的脉冲波，避免硬件瞬间跳变
                var s = -Math.Cos(a);
                var shaped = Math.Tanh(s * 3.0) / Math.Tanh(3.0);
                raw = midpoint + (scale * shaped);
                break;
            }

            default: // "tempest" — Ayva Eccentric Parametric Oscillatory Motion
                raw = midpoint - (scale * Math.Cos(a + (p.Eccentricity * Math.Sin(a))));
                break;
        }

        return Math.Clamp(raw, 0, 1);
    }

    private static double PositiveModulo(double value, double modulus)
    {
        var r = value % modulus;
        return r < 0 ? r + modulus : r;
    }

    private static string Normalize(string text)
        => text.Replace("-", string.Empty, StringComparison.Ordinal)
               .Replace("_", string.Empty, StringComparison.Ordinal)
               .Replace("·", string.Empty, StringComparison.Ordinal)
               .Replace(" ", string.Empty, StringComparison.Ordinal);

    private static Dictionary<string, Dictionary<string, AiStrokeAxisParameter>> LoadStrokes(string explicitPath)
    {
        foreach (var candidate in EnumerateCandidatePaths(explicitPath))
        {
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                continue;

            try
            {
                var json = File.ReadAllText(candidate);
                var raw = JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, double[]>>>(json);
                var parsed = new Dictionary<string, Dictionary<string, AiStrokeAxisParameter>>(StringComparer.OrdinalIgnoreCase);

                foreach (var (strokeName, axisMap) in raw ?? [])
                {
                    var axes = new Dictionary<string, AiStrokeAxisParameter>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (axisName, values) in axisMap ?? [])
                    {
                        if (values is not { Length: >= 4 })
                            continue;

                        axes[axisName.Trim().ToUpperInvariant()] = new AiStrokeAxisParameter(
                            Math.Clamp(values[0], 0, 1),
                            Math.Clamp(values[1], 0, 1),
                            values[2],
                            Math.Clamp(values[3], -1, 1),
                            "tempest",
                            1.0);
                    }

                    if (axes.Count > 0)
                        parsed[strokeName] = axes;
                }

                if (parsed.Count > 0)
                {
                    Logger.Info("AI 编排行程库已载入 {0} 条行程（{1}）", parsed.Count, candidate);
                    return parsed;
                }
            }
            catch (Exception e)
            {
                Logger.Warn(e, "载入 AI 行程库失败：{0}", candidate);
            }
        }

        Logger.Warn("未找到 AyvaRandom.strokes.json，AI 编排引擎改用内置简化行程库");
        return BuildFallbackLibrary();
    }

    private static IEnumerable<string> EnumerateCandidatePaths(string explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            yield return explicitPath;

        yield return Path.Combine(Directory.GetCurrentDirectory(), "Plugins", "AyvaRandom.strokes.json");
        yield return Path.Combine(AppContext.BaseDirectory, "Plugins", "AyvaRandom.strokes.json");

        // 单元测试或源码调试时向上找仓库根目录下的 Plugins/
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir != null; i++, dir = dir.Parent)
            yield return Path.Combine(dir.FullName, "Plugins", "AyvaRandom.strokes.json");
    }

    private static Dictionary<string, Dictionary<string, AiStrokeAxisParameter>> BuildFallbackLibrary() =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["down-forward"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["L0"] = new(0, 1, 0, 0.5),
                ["L1"] = new(0.8, 0.2, 1, 0.8),
                ["R2"] = new(0.2, 0.8, 1, 0.8),
            },
            ["orbit-grind"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["L0"] = new(0, 0.3, 0, 0.3),
                ["L1"] = new(0, 0.6, 0, -0.3),
                ["L2"] = new(0.2, 0.8, 1, -0.3),
                ["R1"] = new(0.1, 0.9, 1, -0.3),
                ["R2"] = new(0.9, 0.1, 0, -0.3),
            },
            ["orbit-tease"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["L0"] = new(0.8, 1, 0, 0.3),
                ["L1"] = new(0.9, 0.1, 0, -0.3),
                ["L2"] = new(0.1, 0.9, 1, -0.3),
                ["R1"] = new(0.1, 0.9, 1, -0.3),
                ["R2"] = new(0.1, 0.9, 0, -0.3),
            },
            ["long-stroke-1"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["L0"] = new(0.1, 0.9, 0, 0.25),
                ["L1"] = new(0.8, 0.2, 1, 0.5),
                ["R2"] = new(0.3, 0.7, 1, 0.2),
            },
        };
}
