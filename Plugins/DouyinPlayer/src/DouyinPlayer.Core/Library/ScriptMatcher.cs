using System.IO.Compression;

namespace DouyinPlayer.Core.Library;

internal sealed class ScriptMatcher
{
    readonly Dictionary<string, List<FileInfo>> index = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> global = new(StringComparer.OrdinalIgnoreCase);

    public void Add(FileInfo file, bool library)
    {
        if (library) global.Add(file.FullName);
        if (!paths.Add(file.FullName)) return;
        var stem = Path.GetFileNameWithoutExtension(file.Name);
        AddKey(stem);
        if (file.Extension.Equals(".funscript", StringComparison.OrdinalIgnoreCase))
        {
            var simple = Path.GetFileNameWithoutExtension(DeviceAxisUtils.GetBaseNameWithExtension(file.Name));
            if (simple != stem) AddKey(simple);
        }
        void AddKey(string key)
        {
            if (!index.TryGetValue(key, out var files)) index[key] = files = [];
            files.Add(file);
        }
    }

    public void Match(MediaItem video, bool force)
    {
        var candidates = index.GetValueOrDefault(video.FileStem)?
            .Where(f => global.Contains(f.FullName) || string.Equals(f.DirectoryName, video.FolderPath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => global.Contains(f.FullName)).ThenBy(f => f.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(f => f.FullName).ToArray() ?? [];
        var stamp = string.Join('|', candidates.Select(f => $"{f.FullName}:{f.LastWriteTimeUtc.Ticks}:{f.Length}"));
        if (!force && stamp == video.ScriptStamp) return;
        video.ScriptStamp = stamp;
        var names = new List<string>();
        foreach (var file in candidates)
        {
            try
            {
                if (file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using var zip = ZipFile.OpenRead(file.FullName);
                    foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".funscript", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (entry.Length > 128 * 1024 * 1024) continue;
                        using var input = entry.Open();
                        if (Accept(FunscriptReader.Default.FromStream(entry.Name, file.FullName, input))) return;
                    }
                }
                else if (file.Length < 8192 || HasAxes(file))
                {
                    if (Accept(FunscriptReader.Default.FromFileInfo(file))) return;
                }
                else names.Add(file.Name);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { NLog.LogManager.GetCurrentClassLogger().Warn(ex, "跳过脚本 {0}", file.Name); }
        }
        video.MatchedAxes = names.Count == 0 ? [] : DeviceAxis.All.Where(axis => DeviceAxisUtils.FindNamesMatchingAxis(axis, names, video.FileName).Any()).Select(a => a.Name).ToArray();

        bool Accept(ScriptReaderResult result)
        {
            if (!result.IsSuccess) return false;
            if (!result.IsMultiAxis) { if (result.Resource != null) names.Add(result.Name); return false; }
            video.MatchedAxes = result.Resources.Where(x => x.Value?.Keyframes?.Count > 0).Select(x => x.Key.Name).ToArray();
            return true;
        }
    }

    static bool HasAxes(FileInfo file)
    {
        using var input = file.OpenRead();
        Span<byte> bytes = stackalloc byte[8192];
        if (bytes[..input.Read(bytes)].IndexOf("\"axes\""u8) >= 0) return true;
        input.Seek(-bytes.Length, SeekOrigin.End);
        return bytes[..input.Read(bytes)].IndexOf("\"axes\""u8) >= 0;
    }

    public static Dictionary<DeviceAxis, IScriptResource> Manual(string path)
    {
        var result = FunscriptReader.Default.FromPath(path);
        if (result.IsMultiAxis) return result.Resources.Where(x => x.Value?.Keyframes?.Count > 0).ToDictionary();
        if (result.Resource?.Keyframes?.Count > 0 && DeviceAxis.TryParse("L0", out var axis))
            return new() { [axis] = result.Resource };
        throw new InvalidDataException("无法读取脚本或找不到对应轴");
    }
}
