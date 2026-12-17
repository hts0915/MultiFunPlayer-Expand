using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static DouyinPlayer.Core.Playback.MpvNative;

namespace DouyinPlayer.Core.Playback;

internal sealed record VideoInfo(double Duration, int Width, int Height, double Fps, string Video, string Audio, string Decoder);
internal sealed record PlaybackFrame(long Session, double Position, double Duration, bool Paused, double Speed, bool End, VideoInfo? Info);

internal interface IPlayback
{
    void Load(long session, string path, double start);
    void Pause(bool pause);
    void Seek(double position);
    void Speed(double speed);
}

// Only the event thread owns the client handle. The lifetime lock protects wakeup against destruction.
internal sealed class MpvEngine : IPlayback, IDisposable
{
    readonly ConcurrentQueue<Action<nint>> commands = new();
    readonly object lifetime = new();
    volatile bool stopping;
    nint handle;
    long session, lastSample;
    string expected = "";
    long currentId, expectedId;
    bool loaded;
    double lastPosition;
    VideoInfo? lastInfo;
    readonly Action<PlaybackFrame> Updated;
    readonly Action<long, string> Failed;
    internal Task Completion { get; }
    internal MpvEngine(nint hwnd, Action<PlaybackFrame> updated, Action<long, string> failed)
    {
        Updated = updated;
        Failed = failed;
        Completion = Task.Factory.StartNew(() => Run(hwnd), TaskCreationOptions.LongRunning);
    }

    void Post(Action<nint> action)
    {
        lock (lifetime)
        {
            if (stopping) return;
            commands.Enqueue(action);
            if (handle != 0) mpv_wakeup(handle);
        }
    }
    public void Load(long id, string path, double start) => Post(h =>
    {
        session = id;
        loaded = false;
        lastInfo = null;
        expected = path;
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0) throw new IOException("文件为空或已移除");
        Command(h, "loadfile", path, "replace", "-1", "start=" + Number(start));
        long.TryParse(Get(h, "playlist/0/id"), out expectedId);
        Check(mpv_set_property_string(h, "pause", "no"), "播放");
    });
    public void Seek(double seconds) => Post(h => Command(h, "seek", Number(seconds), "absolute+exact"));
    public void Pause(bool pause) => Set("pause", pause ? "yes" : "no");
    public void Speed(double speed) => Set("speed", Number(speed));
    internal void Volume(double volume, bool mute)
    {
        Set("volume", Number(Math.Clamp(volume, 0, 100)));
        Set("mute", mute ? "yes" : "no");
    }
    void Set(string name, string value) => Post(h => Check(mpv_set_property_string(h, name, value), name));

    void Run(nint hwnd)
    {
        try
        {
            var h = Create(new()
            {
                ["wid"] = hwnd.ToString(),
                ["vo"] = "gpu",
                ["gpu-api"] = "d3d11",
                ["hwdec"] = "auto-safe",
                ["keep-open"] = "yes",
                ["osd-level"] = "0",
                ["input-default-bindings"] = "no",
                ["input-vo-keyboard"] = "no",
                ["hr-seek"] = "yes",
                ["demuxer-max-bytes"] = "128MiB",
                ["video-sync"] = "audio",
                ["audio-pitch-correction"] = "yes"
            });
            lock (lifetime) handle = h;
            ulong cookie = 0;
            foreach (var name in new[] { "time-pos", "duration", "pause", "speed", "eof-reached", "video-params/w", "video-params/h", "container-fps", "video-codec", "audio-codec-name", "hwdec-current" })
                Check(mpv_observe_property(h, ++cookie, name, Format.None), name);
            while (!stopping)
            {
                while (!stopping && commands.TryDequeue(out var work))
                {
                    try { work(h); }
                    catch (Exception ex) { loaded = false; Failed?.Invoke(session, ex.Message); }
                }
                if (stopping) break;
                var ev = Wait(h, 0.05);
                if (ev.Id == 1) break;
                if (ev.Id == 6) currentId = Marshal.ReadInt64(ev.Data);
                if (ev.Id == 7 && Marshal.ReadInt32(ev.Data) == 4 && Marshal.ReadInt64(ev.Data, 8) == expectedId)
                {
                    loaded = false;
                    Failed?.Invoke(session, "文件无法解码");
                }
                if (ev.Id == 8 && currentId == expectedId && Get(h, "path").Equals(expected, StringComparison.OrdinalIgnoreCase))
                {
                    loaded = true;
                    Sample(h, true, true);
                }
                else if (loaded && ev.Id is 22 or 21 or 17)
                    Sample(h, ev.Id == 17 || ev.Cookie != 1, ev.Id == 17 || ev.Cookie >= 6);
            }
        }
        catch (Exception e) { Failed?.Invoke(-1, e.Message); }
        finally
        {
            nint old;
            lock (lifetime) { stopping = true; old = handle; handle = 0; }
            if (old != 0) mpv_terminate_destroy(old);
        }
    }

    void Sample(nint h, bool immediate, bool metadata)
    {
        double pos = Math.Max(0, Read(h, "time-pos"));
        long now = Environment.TickCount64;
        if (!immediate && now - lastSample < 33 && Math.Abs(pos - lastPosition) < .25) return;
        lastPosition = pos;
        lastSample = now;
        double duration = Read(h, "duration");
        VideoInfo? change = null;
        if (metadata || lastInfo?.Duration != duration)
        {
            var info = new VideoInfo(duration, (int)Read(h, "video-params/w"), (int)Read(h, "video-params/h"),
                Read(h, "container-fps"), Get(h, "video-codec"), Get(h, "audio-codec-name"), Get(h, "hwdec-current"));
            if (info != lastInfo) change = lastInfo = info;
        }
        Updated?.Invoke(new(session, pos, duration, Get(h, "pause") == "yes", Read(h, "speed"), Get(h, "eof-reached") == "yes", change));
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            stopping = true;
            if (handle != 0) mpv_wakeup(handle);
        }
    }
}

