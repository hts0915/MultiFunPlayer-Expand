using System.Globalization;

namespace MultiFunPlayer.TCodeServer;

internal readonly record struct TCodeAxisCommand(string AxisName, double Position, double? DurationSeconds, double? SpeedPerSecond);

internal sealed record TCodeParseResult(IReadOnlyList<TCodeAxisCommand> Commands, bool IsStopRequested);

/// <summary>
/// TCode v0.2 / v0.3 报文解析器（兼容 CubiLink、TEMU+、OFS、VAM 等标准 UDP/串口 TCode 发送端）。
/// 支持单帧多轴指令（如 <c>L05000I20 L13200I20 R16700I20\n</c>）、无时长直达指令（<c>L0500</c>）、
/// 速度指令（<c>L09999S200</c>）以及急停指令（<c>DSTOP</c>）。
/// </summary>
internal static class TCodeCommandParser
{
    public static TCodeParseResult Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new TCodeParseResult([], false);

        var commands = new List<TCodeAxisCommand>();
        var stopRequested = false;

        var span = text.AsSpan();
        var i = 0;
        while (i < span.Length)
        {
            // 跳过空白与换行
            while (i < span.Length && char.IsWhiteSpace(span[i]))
                i++;

            if (i >= span.Length)
                break;

            var start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i]))
                i++;

            var token = span[start..i];
            if (token.Equals("DSTOP", StringComparison.OrdinalIgnoreCase))
            {
                stopRequested = true;
                continue;
            }

            if (TryParseToken(token, out var cmd))
                commands.Add(cmd);
        }

        return new TCodeParseResult(commands, stopRequested);
    }

    public static bool TryParseToken(ReadOnlySpan<char> token, out TCodeAxisCommand command)
    {
        command = default;
        if (token.Length < 3)
            return false;

        // 轴名：首字母 L/R/V/A + 1 位数字（如 L0、L1、L2、R0、R1、R2、V0、A0）
        var kind = char.ToUpperInvariant(token[0]);
        if (kind is not ('L' or 'R' or 'V' or 'A'))
            return false;

        if (!char.IsAsciiDigit(token[1]))
            return false;

        var axisName = $"{kind}{token[1]}";
        var pos = 2;

        // 读取位置数字串（TCode 支持 1~5 位，如 0~999 或 0~9999，全 9 表示 1.0）
        var valStart = pos;
        while (pos < token.Length && char.IsAsciiDigit(token[pos]))
            pos++;

        var digitCount = pos - valStart;
        if (digitCount == 0)
            return false;

        // 最多取前 5 位避免溢出，其余低位小数忽略
        var parseLen = Math.Min(digitCount, 5);
        if (!int.TryParse(token.Slice(valStart, parseLen), NumberStyles.None, CultureInfo.InvariantCulture, out var rawVal))
            return false;

        var maxInt = Math.Pow(10, parseLen) - 1.0;
        var position = maxInt > 0 ? Math.Clamp(rawVal / maxInt, 0.0, 1.0) : 0.5;

        double? durationSeconds = null;
        double? speedPerSecond = null;

        if (pos < token.Length)
        {
            var mod = char.ToUpperInvariant(token[pos]);
            var modArg = token[(pos + 1)..];
            if (modArg.Length > 0 && double.TryParse(modArg, NumberStyles.Float, CultureInfo.InvariantCulture, out var modVal) && double.IsFinite(modVal) && modVal >= 0)
            {
                if (mod == 'I')
                    durationSeconds = Math.Clamp(modVal / 1000.0, 0.0, 10.0);
                else if (mod == 'S' && modVal > 0)
                    speedPerSecond = modVal / 100.0; // TCode S 单位：每秒 0.01 行程（S100 = 1.0 行程/秒）
            }
        }

        command = new TCodeAxisCommand(axisName, position, durationSeconds, speedPerSecond);
        return true;
    }
}
