namespace DouyinPlayer.Core.Storage;

internal enum PlayMode { Sequential, Shuffle, Loop }
internal sealed class AppSettings
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Width { get; set; } = 1180;
    public double Height { get; set; } = 760;
    public bool Collapsed { get; set; }
    public bool MinimizeHost { get; set; }
    public bool WarnExternal { get; set; } = true;
    public double Volume { get; set; } = 65;
    public bool Mute { get; set; }
    public int CacheMB { get; set; } = 500;
    int favoriteWeight = 2;
    public int FavoriteWeight
    {
        get => favoriteWeight;
        set => favoriteWeight = Math.Clamp(value, 1, 5);
    }
    public PlayMode Mode { get; set; }
}

internal sealed record Folder(string Path, bool Recursive = true, bool Enabled = true)
{
    public DateTime AddedAtUtc { get; init; } = DateTime.UtcNow;
}

internal sealed record Tag(string Id, string Name, string ColorHex);
internal sealed class VideoMeta
{
    public bool IsFavorite { get; set; }
    public long FavoritedAtUtc { get; set; }
    public List<string> TagIds { get; set; } = [];
    public int PlayCount { get; set; }
    public double LastPositionSec { get; set; }
    public long LastPlayedUtc { get; set; }
    public Dictionary<string, string> ScriptOverrides { get; set; } = [];
}
internal sealed class UserData
{
    public int SchemaVersion { get; set; } = 1;
    public List<Folder> Folders { get; set; } = [];
    public List<Tag> Tags { get; set; } = [];
    public List<string> MarkedVideos { get; set; } = [];
    public bool IsMarked(string path) => MarkedVideos.Contains(path, StringComparer.OrdinalIgnoreCase);
    public bool ToggleMark(string path)
    {
        if (MarkedVideos.RemoveAll(p => StringComparer.OrdinalIgnoreCase.Equals(p, path)) > 0) return false;
        MarkedVideos.Add(path);
        return true;
    }
    public Dictionary<string, VideoMeta> VideoMeta { get; set; } = [];
    public VideoMeta For(MediaItem video)
    {
        if (!VideoMeta.TryGetValue(video.Key, out var value)) VideoMeta[video.Key] = value = new();
        return value;
    }
    public VideoMeta? Find(MediaItem video) => VideoMeta.GetValueOrDefault(video.Key);
}
internal sealed class IndexData
{
    public List<MediaItem> Videos { get; set; } = [];
}
