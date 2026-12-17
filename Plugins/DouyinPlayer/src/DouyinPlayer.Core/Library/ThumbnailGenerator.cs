using System.Collections.Concurrent;
using System.Threading.Channels;
using static DouyinPlayer.Core.Playback.MpvNative;

namespace DouyinPlayer.Core.Library;

internal sealed class ThumbnailGenerator : IDisposable
{
    readonly Channel<MediaItem> queue = Channel.CreateUnbounded<MediaItem>();
    readonly ConcurrentDictionary<string, byte> pending = new();
    readonly string root;
    readonly long limit;
    readonly CancellationTokenSource cancel = new();
    readonly Task worker;
    public event Action<MediaItem>? Ready;

    public ThumbnailGenerator(string root, int mb)
    {
        this.root = root;
        limit = Math.Max(0L, mb) * 1024 * 1024;
        worker = Task.Run(Work);
    }

    public string? Request(MediaItem item)
    {
        if (limit == 0 || cancel.IsCancellationRequested) return null;
        var path = Path.Combine(root, item.ThumbFileName);
        if (File.Exists(path))
        {
            try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return path;
        }
        if (pending.Count < 32 && pending.TryAdd(item.Key, 0)) queue.Writer.TryWrite(item);
        return null;
    }

    async Task Work()
    {
        try
        {
            Directory.CreateDirectory(root);
            Trim(limit);
            await foreach (var item in queue.Reader.ReadAllAsync(cancel.Token))
            {
                if (cancel.IsCancellationRequested) break;
                var tmp = Path.Combine(root, Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(tmp);
                    var h = Create(new()
                    {
                        ["ao"] = "null",
                        ["audio"] = "no",
                        ["vo"] = "image",
                        ["vo-image-format"] = "jpg",
                        ["vo-image-jpeg-quality"] = "80",
                        ["vo-image-outdir"] = tmp,
                        ["hwdec"] = "no",
                        ["keep-open"] = "no",
                        ["vf"] = "scale=360:-2",
                        ["start"] = "15%",
                        ["frames"] = "1"
                    });
                    try
                    {
                        Command(h, "loadfile", item.FilePath, "replace");
                        var deadline = Environment.TickCount64 + 12000;
                        while (!cancel.IsCancellationRequested && Environment.TickCount64 < deadline)
                            if (Wait(h, .1).Id is 1 or 7) break;
                    }
                    finally { mpv_terminate_destroy(h); }
                    var image = Directory.EnumerateFiles(tmp, "*.jpg").FirstOrDefault();
                    if (image == null) continue;
                    File.Move(image, Path.Combine(root, item.ThumbFileName), true);
                    Trim(limit);
                    Ready?.Invoke(item);
                }
                catch (Exception e) { NLog.LogManager.GetCurrentClassLogger().Warn(e, "缩略图生成失败"); }
                finally
                {
                    pending.TryRemove(item.Key, out _);
                    try { Directory.Delete(tmp, true); } catch (IOException) { }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { NLog.LogManager.GetCurrentClassLogger().Warn(ex, "缩略图队列中断"); }
    }

    public void Trim(long max)
    {
        lock (pending)
        {
            if (!Directory.Exists(root)) return;
            long size = 0;
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.jpg").OrderByDescending(f => f.LastAccessTimeUtc))
            {
                size += file.Length;
                if (size > max) file.Delete();
            }
        }
    }

    public void Dispose() { cancel.Cancel(); queue.Writer.TryComplete(); }
}
