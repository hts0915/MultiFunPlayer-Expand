namespace DouyinPlayer.Core.Library;

internal sealed class MediaLibraryScanner : IMediaSourceProvider, IDisposable
{
    static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".mov", ".webm", ".avi", ".ts", ".m4v", ".wmv", ".flv" };
    static bool IsScript(string extension) => extension.ToLowerInvariant() is ".zip" or ".funscript";
    public static bool IsVideo(string path) => Video.Contains(Path.GetExtension(path));
    readonly List<FileSystemWatcher> watchers = [];
    public event Action? Changed;

    public void Watch(IEnumerable<Folder> folders)
    {
        Dispose();
        foreach (var folder in folders.Where(f => f.Enabled).DistinctBy(f => (f.Path, f.Recursive)))
        {
            if (!Directory.Exists(folder.Path)) continue;
            try
            {
                var watcher = new FileSystemWatcher(folder.Path) { IncludeSubdirectories = folder.Recursive };
                watcher.Created += Change; watcher.Deleted += Change; watcher.Changed += Change;
                watcher.Renamed += (_, _) => Changed?.Invoke();
                watcher.Error += (_, _) => Changed?.Invoke();
                watchers.Add(watcher);
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception e) { NLog.LogManager.GetCurrentClassLogger().Warn(e, "目录监听失败"); }
        }
        void Change(object sender, FileSystemEventArgs e)
        {
            var ext = Path.GetExtension(e.FullPath);
            if (IsScript(ext) || Video.Contains(ext) || (e.ChangeType != WatcherChangeTypes.Changed && ext == "")) Changed?.Invoke();
        }
    }

    public List<MediaItem> Scan(Folder[] folders, Folder[] libraries, Dictionary<string, MediaItem> old, CancellationToken token)
    {
        var matcher = new ScriptMatcher();
        var videos = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders.Where(f => f.Enabled)) Enumerate(folder, false);
        foreach (var lib in libraries) Enumerate(lib, true);
        foreach (var v in videos.Values)
        {
            token.ThrowIfCancellationRequested();
            try { matcher.Match(v, v.ScriptStamp == null); }
            catch (IOException) { v.ScriptStamp = null; }
        }
        foreach (var v in old.Values)
            if (!videos.ContainsKey(v.FilePath)) videos[v.FilePath] = v with { Missing = true };
        return videos.Values.OrderBy(v => v.FileName, StringComparer.OrdinalIgnoreCase).ToList();

        void Enumerate(Folder folder, bool library)
        {
            if (!Directory.Exists(folder.Path)) return;
            var options = new EnumerationOptions { RecurseSubdirectories = folder.Recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            try
            {
                foreach (var file in new DirectoryInfo(folder.Path).EnumerateFiles("*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (IsScript(file.Extension)) matcher.Add(file, library);
                    else if (!library && Video.Contains(file.Extension))
                    {
                        videos[file.FullName] = old.TryGetValue(file.FullName, out var cached) && cached.FileSize == file.Length && cached.ModifiedUtc == file.LastWriteTimeUtc
                            ? cached with { Missing = false } : MediaItem.From(file);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { NLog.LogManager.GetCurrentClassLogger().Warn(e, "目录读取失败 {0}", folder.Path); }
        }
    }
    public void Dispose() { foreach (var watcher in watchers) watcher.Dispose(); watchers.Clear(); }
}
