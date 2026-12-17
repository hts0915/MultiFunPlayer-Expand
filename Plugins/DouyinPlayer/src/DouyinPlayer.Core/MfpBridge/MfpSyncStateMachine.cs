using MultiFunPlayer.MediaSource.MediaResource;

namespace DouyinPlayer.Core.MfpBridge;

// Dispatcher owns all state. Both libmpv and host callbacks are posted to the same dispatcher by the window.
internal sealed class MfpSyncStateMachine(IMfpHostBridge host, IPlayback player) : IDisposable
{
    internal sealed record Ticket(long Id);
    Ticket ticket = new(0);
    CancellationTokenSource? wait;
    MediaPlayPauseMessage? ownPause;
    Dictionary<DeviceAxis, IScriptResource>? manual;
    bool active, resolved, closed, ended;
    bool? sentPlaying;
    double? sentSpeed, seekTarget;
    long suppressUntil, seekDeadline;
    double sentDuration;
    internal MediaItem? Current { get; private set; }
    internal Dictionary<DeviceAxis, IScriptResource> Scripts { get; private set; } = [];
    internal PlaybackFrame? Last { get; private set; }
    internal long Session => ticket.Id;
    internal bool Resolved => resolved;
    internal bool Active => active;
    internal event Action? ScriptUpdate, Finished, Started;
    internal event Action<string>? Notice;

    public async Task Switch(MediaItem video, double start, string? binding)
    {
        if (closed) return;
        var next = new Ticket(Session + 1);
        ticket = next;
        wait?.Cancel();
        wait?.Dispose();
        wait = new();
        var token = wait.Token;
        Reset();
        Current = video;
        player.Pause(true);
        try
        {
            await Task.Delay(180, token);
            if (binding != null)
            {
                var result = await Task.Run(() => ScriptMatcher.Manual(binding), token);
                token.ThrowIfCancellationRequested();
                if (result.Count == 0) throw new InvalidDataException("没有可用轴");
                manual = result;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { if (!token.IsCancellationRequested) Notice?.Invoke($"手动脚本不可用，改用自动匹配 · {e.Message}"); }
        if (!token.IsCancellationRequested && ReferenceEquals(ticket, next)) player.Load(next.Id, video.FilePath, start);
    }

    void Reset()
    {
        if (active)
        {
            active = false;
            host.Send(new MediaPlayingChangedMessage(false));
            host.Send(new MediaResetMessage());
        }
        manual = null;
        Scripts = [];
        resolved = ended = false;
        Last = null;
        sentPlaying = null;
        sentSpeed = seekTarget = null;
        suppressUntil = 0;
        sentDuration = 0;
    }

    internal void Update(PlaybackFrame frame)
    {
        if (closed || Current == null || frame.Session != Session) return;
        if (seekTarget is double target && Math.Abs(frame.Position - target) > .35 && Environment.TickCount64 < seekDeadline) return;
        bool seeked = seekTarget.HasValue;
        seekTarget = null;
        Last = frame;
        if (frame.Info is { } info)
        {
            Current.Width = info.Width;
            Current.Height = info.Height;
        }
        if (frame.Duration > 0) Current.DurationSec = frame.Duration;
        if (!active)
        {
            active = true;
            host.Send(new MediaPathChangedMessage(Current.FilePath, manual == null, ticket));
            Duration(frame);
            if (manual != null)
            {
                host.Send(new ChangeScriptMessage(manual));
                Resolve(manual);
            }
            Started?.Invoke();
        }
        else Duration(frame);

        if (frame.End)
        {
            if (!ended) { ended = true; Finished?.Invoke(); }
            return;
        }
        ended = false;
        if (Environment.TickCount64 < suppressUntil) return;
        Report(seeked);
    }

    void Duration(PlaybackFrame f)
    {
        if (f.Duration <= 0 || Math.Abs(sentDuration - f.Duration) < .001) return;
        sentDuration = f.Duration;
        host.Send(new MediaDurationChangedMessage(TimeSpan.FromSeconds(f.Duration)));
    }

    internal void Reconcile()
    {
        if (!active || suppressUntil == 0 || Environment.TickCount64 < suppressUntil || seekTarget != null) return;
        suppressUntil = 0;
        Report(true);
    }

    void Report(bool force)
    {
        if (Last is not { } f || !resolved) return;
        if (sentSpeed != f.Speed && f.Speed > 0)
        {
            sentSpeed = f.Speed;
            host.Send(new MediaSpeedChangedMessage(f.Speed));
        }
        host.Send(new MediaPositionChangedMessage(TimeSpan.FromSeconds(f.Position), force));
        bool playing = Scripts.Count > 0 && !f.Paused && !f.End;
        if (sentPlaying == playing) return;
        sentPlaying = playing;
        host.Send(new MediaPlayingChangedMessage(playing));
    }

    void Resolve(IReadOnlyDictionary<DeviceAxis, IScriptResource> scripts)
    {
        Scripts = scripts.Where(pair => pair.Value?.Keyframes?.Count > 0).ToDictionary();
        resolved = true;
        Current!.MatchedAxes = Scripts.Keys.Select(a => a.Name).ToArray();
        Report(true);
        ScriptUpdate?.Invoke();
    }

    public void Receive(object message)
    {
        if (closed) return;
        if (ReferenceEquals(message, ownPause)) { ownPause = null; return; }
        if (message is PostScriptSearchMessage result)
        {
            var resource = result.MediaResource;
            if (resource?.Context is not Ticket) return;
            if (!ReferenceEquals(resource.Context, ticket) || !string.Equals(resource.OriginalPath, Current?.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                // The host applies its search result BEFORE posting completion. Undo only our own stale writes.
                var live = host.Read<MediaResourceInfo>("Media::Resource");
                if (live == null || ReferenceEquals(live.Context, ticket))
                {
                    var restore = result.Scripts.Where(p => p.Value != null && ReferenceEquals(host.Read<IScriptResource>("Axis::Script", p.Key), p.Value))
                        .ToDictionary(p => p.Key, p => Scripts.GetValueOrDefault(p.Key)!);
                    if (restore.Count > 0) host.Send(new ChangeScriptMessage(restore));
                }
                return;
            }
            if (active && manual == null) Resolve(result.Scripts);
            return;
        }
        if (!active) return;
        if (message is ScriptChangedMessage change)
        {
            if (!resolved || !ReferenceEquals(host.Read<MediaResourceInfo>("Media::Resource")?.Context, ticket)) return;
            // Changes arrive before PostScriptSearch. Only accept a resource still owned by this video.
            var actual = host.Read<IScriptResource>("Axis::Script", change.Axis);
            if (!ReferenceEquals(actual, change.Script) || ReferenceEquals(Scripts.GetValueOrDefault(change.Axis), actual)) return;
            if (actual != null && manual != null && !ReferenceEquals(manual.GetValueOrDefault(change.Axis), actual)) return;
            if (actual != null && manual == null && !DeviceAxisUtils.FindNamesMatchingAxis(change.Axis, [actual.Name], Current!.FileName).Any()) return;
            var copy = new Dictionary<DeviceAxis, IScriptResource>(Scripts);
            if (actual == null) copy.Remove(change.Axis); else copy[change.Axis] = actual;
            Resolve(copy);
            return;
        }
        suppressUntil = Environment.TickCount64 + 120;
        switch (message)
        {
            case MediaPlayPauseMessage play: player.Pause(!play.ShouldBePlaying); break;
            case MediaSeekMessage seek: Seek(seek.Position.TotalSeconds); break;
            case MediaChangeSpeedMessage speed when double.IsFinite(speed.Speed): player.Speed(Math.Clamp(speed.Speed, .5, 2)); break;
        }
    }

    public void PauseExternal()
    {
        if (closed) return;
        ownPause = new(false);
        host.Send(ownPause);
    }
    public void Seek(double seconds)
    {
        if (Last == null || !double.IsFinite(seconds)) return;
        seekTarget = Math.Clamp(seconds, 0, Last.Duration > 0 ? Last.Duration : double.MaxValue);
        seekDeadline = Environment.TickCount64 + 1000;
        player.Seek(seekTarget.Value);
    }
    public void Repeat()
    {
        Seek(0);
        player.Pause(false);
        host.Send(new MediaPositionChangedMessage(TimeSpan.Zero, true));
    }
    public void Stop()
    {
        wait?.Cancel();
        ticket = new(Session + 1);
        Reset();
        Current = null;
        player.Pause(true);
    }
    public void Dispose()
    {
        if (closed) return;
        closed = true;
        Stop();
        wait?.Dispose();
    }
}

