using Newtonsoft.Json;
using System.Security.Cryptography;
using System.Text;

namespace DouyinPlayer.Core.Library;

public sealed record MediaItem(string FilePath)
{
    // WPF indexes selected items by hash while playback updates their metadata.
    public bool Equals(MediaItem? other) =>
        other is not null && StringComparer.OrdinalIgnoreCase.Equals(FilePath, other.FilePath);
    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(FilePath);

    public string FileName => Path.GetFileName(FilePath);
    public string FileStem => Path.GetFileNameWithoutExtension(FilePath);
    public string FolderPath => Path.GetDirectoryName(FilePath)!;
    public long FileSize { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public double DurationSec { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string[] MatchedAxes { get; set; } = [];
    public bool HasScript => MatchedAxes.Length != 0;
    public bool Missing { get; set; }
    public string? ScriptStamp { get; set; }
    public string ThumbFileName => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Key}|{FileSize}|{ModifiedUtc.Ticks}"))) + ".jpg";
    [JsonIgnore] public string Key => FilePath.ToLowerInvariant();
    [JsonIgnore] public string Detail => $"{(HasScript ? $"{MatchedAxes.Length} 轴脚本" : "无脚本")}   ·   {(DurationSec > 0 ? TimeSpan.FromSeconds(DurationSec).ToString(@"hh\:mm\:ss") : Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant())}";
    public static MediaItem From(FileInfo file) => new(file.FullName) { FileSize = file.Length, ModifiedUtc = file.LastWriteTimeUtc };
}

internal interface IMediaSourceProvider
{
    List<MediaItem> Scan(Folder[] folders, Folder[] libraries, Dictionary<string, MediaItem> old, CancellationToken token);
}
