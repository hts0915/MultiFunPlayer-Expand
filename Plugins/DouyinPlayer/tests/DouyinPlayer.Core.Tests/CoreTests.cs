using System.IO;
using System.IO.Compression;
using System.Reflection;
using DouyinPlayer.Core.Library;
using DouyinPlayer.Core.MfpBridge;
using DouyinPlayer.Core.Playback;
using DouyinPlayer.Core.Storage;
using DouyinPlayer.Core.UI;
using MultiFunPlayer.Common;
using MultiFunPlayer.MediaSource.MediaResource;
using MultiFunPlayer.Script;
using Xunit;

namespace DouyinPlayer.Core.Tests;

public sealed class CoreTests : IDisposable
{
    const string Single = """{"actions":[{"at":0,"pos":0},{"at":1000,"pos":100}]}""";
    readonly string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-" + Guid.NewGuid().ToString("N"))).FullName;
    static CoreTests()
    {
        // Use the real host defaults in this test process only.
        var settings = typeof(DeviceAxis).Assembly.GetType("MultiFunPlayer.Common.DeviceSettings")!;
        var devices = (System.Collections.IEnumerable)settings.GetField("DefaultDevices")!.GetValue(null)!;
        typeof(DeviceAxis).GetMethod("InitializeFromDevice", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [devices.Cast<object>().First()]);
    }
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void OpenVideoDialogFollowsCurrentFolderAndFallsBackWhenUnavailable()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "视频 A")).FullName;
        var video = new MediaItem(Path.Combine(folder, "clip.mp4"));
        var dialog = DouyinPlayerWindow.CreateVideoDialog(video);
        Assert.Equal(folder, dialog.InitialDirectory);
        var filters = dialog.Filter.Split('|');
        Assert.Equal("*.*", filters[dialog.FilterIndex * 2 - 1]);
        var welcome = DouyinPlayerWindow.CreateVideoDialog(null);
        Assert.Contains("*.mp4", welcome.Filter.Split('|')[welcome.FilterIndex * 2 - 1]);
        Assert.Equal(root, DouyinPlayerWindow.CreateVideoDialog(new(Path.Combine(root, "next.mkv"))).InitialDirectory);

        Directory.Delete(folder);
        Assert.True(string.IsNullOrEmpty(DouyinPlayerWindow.CreateVideoDialog(video).InitialDirectory));
        Assert.True(string.IsNullOrEmpty(DouyinPlayerWindow.CreateVideoDialog(null).InitialDirectory));
    }

    [Fact]
    public async Task PreviousVideoKeepsOneSelectionAfterPlaybackMetadataChanges()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var videos = new[] { new MediaItem("first.mp4"), new MediaItem("second.mp4"), new MediaItem("third.mp4") };
                var feed = new FeedPlaylistEngine();
                feed.Rebuild(videos, PlayMode.Sequential);
                var list = new System.Windows.Controls.ListBox { ItemsSource = videos };
                list.SelectedItem = feed.Select(videos[0]);
                foreach (int direction in new[] { 1, 1, -1, -1, 1, -1 })
                {
                    var playing = feed.Current!;
                    playing.DurationSec = 60;
                    playing.Width = 1920;
                    playing.Height = 1080;
                    playing.MatchedAxes = ["L0", "R2"];
                    list.Items.Refresh();
                    list.SelectedItem = feed.Move(direction);
                    Assert.Same(feed.Current, list.SelectedItem);
                    Assert.Single(list.SelectedItems);
                }
                Assert.Same(videos[0], list.SelectedItem);
                result.SetResult();
            }
            catch (Exception ex) { result.SetException(ex); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task;
    }

    [Fact]
    public void MatchLocalLibraryMultiAxisAndZip()
    {
        var local = Directory.CreateDirectory(Path.Combine(root, "media", "clips")).FullName;
        var remote = Directory.CreateDirectory(Path.Combine(root, "scripts", "nested")).FullName;
        foreach (var name in new[] { "a", "a.b", "multi", "archive", "empty" }) File.WriteAllText(Path.Combine(local, name + ".mp4"), "video");
        File.WriteAllText(Path.Combine(local, "a.funscript"), Single);
        File.WriteAllText(Path.Combine(remote, "a.twist.funscript"), Single);
        File.WriteAllText(Path.Combine(remote, "a.b.surge.funscript"), Single);
        File.WriteAllText(Path.Combine(local, "multi.funscript"), """{"axes":[{"id":"L2","actions":[{"at":0,"pos":25}]},{"id":"R1","actions":[{"at":0,"pos":45}]}]}""");
        using (var zip = ZipFile.Open(Path.Combine(remote, "archive.zip"), ZipArchiveMode.Create))
        using (var entry = new StreamWriter(zip.CreateEntry("nested/archive.pitch.funscript").Open())) entry.Write(Single);
        File.WriteAllText(Path.Combine(root, "MultiFunPlayer.config.json"), """{"Script":{"Repositories":{"Local":{"ScriptLibraries":[{"Directory":"scripts","Recursive":true}]}}}}""");
        using var scanner = new MediaLibraryScanner();
        var videos = scanner.Scan([new(Path.Combine(root, "media"))], MfpConfigReader.Libraries(root), [], default).ToDictionary(v => v.FileStem);
        Assert.Equal(new[] { "L0", "R0" }, videos["a"].MatchedAxes);
        Assert.Equal(new[] { "L1" }, videos["a.b"].MatchedAxes);
        Assert.Equal(new[] { "L2", "R1" }, videos["multi"].MatchedAxes);
        Assert.Equal(new[] { "R2" }, videos["archive"].MatchedAxes);
        Assert.False(videos["empty"].HasScript);
        Assert.Equal(2, ScriptMatcher.Manual(Path.Combine(local, "multi.funscript")).Count);
    }

    [Fact]
    public void QueuePreservesBackAndForwardAndShuffleRound()
    {
        var items = Enumerable.Range(0, 100).Select(n => new MediaItem($"{n}.mp4")).ToArray();
        var queue = new FeedPlaylistEngine();
        queue.Rebuild(items, PlayMode.Shuffle);
        var order = Enumerable.Range(0, 100).Select(_ => queue.Move(1)).ToList();
        Assert.Equal(100, order.Distinct().Count());
        var second = Enumerable.Range(0, 100).Select(_ => queue.Move(1)).ToList();
        Assert.Equal(100, second.Distinct().Count());
        Assert.NotEqual(order[^1], second[0]);
        order = second;
        Assert.Equal(order[^2], queue.Move(-1));
        Assert.Equal(order[^3], queue.Move(-1));
        Assert.Equal(order[^2], queue.Move(1));
        queue.Rebuild([order[^2]!, order[0]!], PlayMode.Sequential);
        Assert.Equal(order[^2], queue.Current);
        Assert.Equal(order[0], queue.Move(1));
    }

    [Fact]
    public void MixedShuffleDoublesFavoritesWithoutAdjacentRepeats()
    {
        for (int count = 3; count <= 12; count++)
        {
            var videos = Enumerable.Range(0, count).Select(n => new MediaItem($"{n}.mp4")).ToArray();
            for (int n = 1; n < count; n++)
            {
                var preferred = videos.Take(n).ToHashSet();
                var queue = new FeedPlaylistEngine();
                queue.Rebuild(videos, PlayMode.Shuffle, preferred.Contains);
                MediaItem? last = null;
                for (int round = 0; round < 25; round++)
                {
                    var totals = new Dictionary<MediaItem, int>();
                    for (int i = 0; i < count + n; i++)
                    {
                        var video = Assert.IsType<MediaItem>(queue.Move(1));
                        Assert.NotEqual(last, video);
                        totals[video] = totals.GetValueOrDefault(video) + 1;
                        last = video;
                    }
                    Assert.All(videos, v => Assert.Equal(preferred.Contains(v) ? 2 : 1, totals[v]));
                }
            }
        }
    }

    [Fact]
    public void SliderWeightsRespectRoundCountsAndNeverRepeatAcrossBoundaries()
    {
        for (int count = 2; count <= 12; count++)
        for (int favorites = 1; favorites <= count; favorites++)
        for (int weight = 1; weight <= 5; weight++)
        {
            var videos = Enumerable.Range(0, count).Select(i => new MediaItem($"{i}.mp4")).ToArray();
            var preferred = videos.Take(favorites).ToHashSet();
            var queue = new FeedPlaylistEngine();
            queue.Rebuild(videos, PlayMode.Shuffle, preferred.Contains, weight);
            int effective = favorites == count ? 1 : favorites == 1 ? Math.Min(weight, count - 1) : weight;
            int size = count + favorites * (effective - 1);
            Assert.Equal(size, queue.RoundSize);
            foreach (var direct in new[] { videos[0], videos[^1] })
            {
                var last = queue.Select(direct);
                for (int round = 0; round < 8; round++)
                {
                    var totals = new Dictionary<MediaItem, int>();
                    if (round == 0) totals[direct] = 1;
                    for (int i = totals.Count; i < size; i++)
                    {
                        var next = queue.Move(1)!;
                        Assert.NotEqual(last, next);
                        totals[next] = totals.GetValueOrDefault(next) + 1;
                        last = next;
                    }
                    foreach (var video in videos)
                        Assert.Equal(preferred.Contains(video) ? effective : 1, totals[video]);
                }
            }
        }
    }

    [Fact]
    public void WeightPersistsAndRebuildDoesNotDiscardNavigation()
    {
        var store = new LibraryStore(root);
        Assert.Equal(2, store.Settings.FavoriteWeight);
        store.Settings.FavoriteWeight = 4;
        store.Save(settings: true);
        store.Finish();
        Assert.Equal(4, new LibraryStore(root).Settings.FavoriteWeight);
        var videos = Enumerable.Range(0, 8).Select(i => new MediaItem($"{i}.mp4")).ToArray();
        var queue = new FeedPlaylistEngine();
        queue.Rebuild(videos, PlayMode.Shuffle, v => v == videos[0], 2);
        var first = queue.Move(1);
        var second = queue.Move(1);
        queue.Rebuild(videos, PlayMode.Shuffle, v => v == videos[0], 4);
        Assert.Equal(11, queue.RoundSize);
        Assert.Equal(first, queue.Move(-1));
        Assert.Equal(second, queue.Move(1));
    }

    [Fact]
    public void FavoriteChangesReweightCurrentDeckAndPreserveNavigation()
    {
        var items = new[] { new MediaItem("a"), new MediaItem("b"), new MediaItem("c") };
        var queue = new FeedPlaylistEngine();
        queue.Rebuild(items, PlayMode.Shuffle);
        queue.Select(items[0]);
        var current = queue.Move(1);
        queue.Rebuild(items, PlayMode.Shuffle, v => v == items[0]);
        Assert.Equal(items[0], queue.Move(-1));
        Assert.Equal(current, queue.Move(1));
        var rest = Enumerable.Range(0, 3).Select(_ => queue.Move(1)).ToList();
        Assert.Equal(2, rest.Count(v => v == items[0]));
        queue.Rebuild(items, PlayMode.Shuffle, _ => false);
        Assert.Equal(3, new[] { queue.Current, queue.Move(1), queue.Move(1) }.Distinct().Count());
        queue.Rebuild(items[..2], PlayMode.Shuffle, v => v == items[0]);
        for (int i = 0; i < 10; i++) Assert.NotEqual(queue.Current, queue.Move(1));
    }

    [Fact]
    public void TravelAcrossBoundariesIncludesReversals()
    {
        var heat = Heatmap.Build([new(0, 0), new(1, 1), new(1.25, 0), new(1.5, .5)], 2, 4);
        Assert.Equal(new[] { 1d, 1, 3, 0 }, heat.Select(x => x.Speed));
        Assert.Equal(0, heat[2].Min);
        Assert.Equal(1, heat[2].Max);
        Assert.Empty(Heatmap.Build([], 0, 100));
    }

    [Fact]
    public void MarksPersistSeparatelyFromFavoritesAndKeepSameFolderVideosDistinct()
    {
        var first = Path.Combine(root, "视频 A.mp4");
        var second = Path.Combine(root, "视频 B.mp4");
        var store = new LibraryStore(root);
        store.Data.For(new(first)).IsFavorite = true;
        Assert.True(store.Data.ToggleMark(first));
        Assert.True(store.Data.ToggleMark(second));
        store.Save();
        store.Finish();

        var data = new LibraryStore(root).Data;
        Assert.Equal(new[] { first, second }, data.MarkedVideos);
        Assert.True(data.IsMarked(first.ToUpperInvariant()));
        Assert.False(data.ToggleMark(first.ToUpperInvariant()));
        Assert.Equal(second, Assert.Single(data.MarkedVideos));
        Assert.True(data.For(new(first)).IsFavorite);
        Assert.False(data.For(new(second)).IsFavorite);
    }

    [Fact]
    public void BackupProtectsFavoritesAndBindings()
    {
        var video = new MediaItem(Path.Combine(root, "Movie.MKV"));
        var store = new LibraryStore(root);
        store.Data.For(video).IsFavorite = true;
        store.Data.For(video).ScriptOverrides["ALL"] = "test.funscript";
        store.Save(); store.Data.For(video).PlayCount++; store.Save(); store.Finish();
        Assert.Null(store.Error);
        Assert.Contains("true", File.ReadAllText(Path.Combine(root, "user-data.json.bak")));
        File.WriteAllText(Path.Combine(root, "user-data.json"), "{");
        var after = new LibraryStore(root);
        Assert.Null(after.Error);
        var restored = after.Data.For(video);
        Assert.True(restored.IsFavorite);
        Assert.Equal("test.funscript", restored.ScriptOverrides["ALL"]);
        Assert.Equal(0, restored.PlayCount);
    }

    [Fact]
    public async Task DebounceRejectsOldFramesAndStaleSearchAndOwnPause()
    {
        var fake = new Fake();
        using var state = new MfpSyncStateMachine(fake, fake);
        state.Receive(new MediaPlayPauseMessage(false));
        Assert.Empty(fake.Pauses);
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => state.Switch(new($"{i}.mp4"), 0, null)));
        Assert.Equal("49.mp4", Assert.Single(fake.Loaded));
        state.Update(new(1, 1, 5, false, 1, false, null));
        Assert.Empty(fake.Events);
        state.Update(new(50, 1, 5, false, 1, false, null));
        var old = fake.Events.OfType<MediaPathChangedMessage>().Single();
        state.PauseExternal();
        var n = fake.Pauses.Count;
        state.Receive(fake.Events.OfType<MediaPlayPauseMessage>().Single());
        Assert.Equal(n, fake.Pauses.Count);
        state.Receive(new MediaPlayPauseMessage(false));
        Assert.Equal(n + 1, fake.Pauses.Count);
        await state.Switch(new("other.mp4"), 0, null);
        Assert.Single(fake.Events.OfType<MediaResetMessage>());
        state.Update(new(51, 1, 5, false, 1, false, null));
        state.Receive(Result(old, true));
        Assert.False(state.Resolved);
        state.Receive(Result(fake.Events.OfType<MediaPathChangedMessage>().Last(), false));
        Assert.True(state.Resolved);
        Assert.DoesNotContain(fake.Events.OfType<MediaPlayingChangedMessage>(), m => m.IsPlaying);
    }

    [Fact]
    public async Task ManualOverrideDisablesAutoMatchAndLoopForcesZero()
    {
        var fake = new Fake();
        var binding = Path.Combine(root, "other.funscript");
        File.WriteAllText(binding, Single);
        using var state = new MfpSyncStateMachine(fake, fake);
        await state.Switch(new("movie.mp4"), 3, binding);
        state.Update(new(1, 3, 10, false, 1, false, null));
        Assert.False(Assert.Single(fake.Events.OfType<MediaPathChangedMessage>()).ReloadScripts);
        var changes = Assert.Single(fake.Events.OfType<ChangeScriptMessage>());
        Assert.Equal("other.funscript", changes.Scripts[DeviceAxis.Parse("L0")].Name);
        state.Repeat();
        var seek = Assert.IsType<MediaPositionChangedMessage>(fake.Events.Last());
        Assert.True(seek.ForceSeek);
        Assert.Equal(TimeSpan.Zero, seek.Position);
        Assert.False(fake.Pauses.Last());
    }

    [Fact]
    public void IncrementalScanPreservesHostCorrectionAndFlagsMissingFiles()
    {
        var path = Path.Combine(root, "sample.mp4");
        File.WriteAllText(path, "file");
        using var scanner = new MediaLibraryScanner();
        var video = Assert.Single(scanner.Scan([new(root)], [], [], default));
        video.MatchedAxes = ["L1"];
        var old = new Dictionary<string, MediaItem> { [path] = video };
        var cached = Assert.Single(scanner.Scan([new(root)], [], old, default));
        Assert.Equal("L1", Assert.Single(cached.MatchedAxes));
        File.Delete(path);
        Assert.True(Assert.Single(scanner.Scan([new(root)], [], old, default)).Missing);
    }

    [Fact]
    public void ThumbnailCapRetainsMostRecentlyUsedFiles()
    {
        using var thumbs = new ThumbnailGenerator(root, 500);
        var old = Path.Combine(root, "a.jpg");
        var recent = Path.Combine(root, "b.jpg");
        File.WriteAllBytes(old, new byte[300]);
        File.WriteAllBytes(recent, new byte[300]);
        File.SetLastAccessTimeUtc(old, DateTime.UtcNow.AddDays(-1));
        thumbs.Trim(400);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        thumbs.Trim(0);
        Assert.False(File.Exists(recent));
    }

    [Fact]
    public async Task MatchingScriptsRequireForcedSeekBeforePlayAndResetAtStop()
    {
        var fake = new Fake();
        using var state = new MfpSyncStateMachine(fake, fake);
        await state.Switch(new("test.mp4"), 0, null);
        state.Update(new(1, 2, 6, false, 1, false, null));
        state.Receive(Result(fake.Events.OfType<MediaPathChangedMessage>().Single(), true));
        Assert.True(Assert.IsType<MediaPlayingChangedMessage>(fake.Events[^1]).IsPlaying);
        Assert.True(Assert.IsType<MediaPositionChangedMessage>(fake.Events[^2]).ForceSeek);
        state.Stop();
        Assert.IsType<MediaResetMessage>(fake.Events[^1]);
        Assert.False(Assert.IsType<MediaPlayingChangedMessage>(fake.Events[^2]).IsPlaying);
    }

    static PostScriptSearchMessage Result(MediaPathChangedMessage path, bool found)
    {
        var media = new MediaResourceInfo(MediaResourcePathType.File, null, path.Path, "", path.Path, path.Context);
        var script = FunscriptReader.Default.FromText("sample.funscript", "", Single).Resource;
        return new(media, found ? new() { [DeviceAxis.All[0]] = script } : []);
    }

    sealed class Fake : IMfpHostBridge, IPlayback
    {
        public List<object> Events = new();
        public List<string> Loaded = new();
        public List<bool> Pauses = new();
        public void Load(long id, string path, double start) => Loaded.Add(path);
        public void Seek(double seconds) { }
        public void Speed(double speed) { }
        public void Pause(bool value) => Pauses.Add(value);
        public void Send(MediaPathChangedMessage message) => Events.Add(message);
        public void Send(MediaDurationChangedMessage message) => Events.Add(message);
        public void Send(MediaPlayingChangedMessage message) => Events.Add(message);
        public void Send(MediaPositionChangedMessage message) => Events.Add(message);
        public void Send(MediaSpeedChangedMessage message) => Events.Add(message);
        public void Send(MediaResetMessage message) => Events.Add(message);
        public void Send(MediaPlayPauseMessage message) => Events.Add(message);
        public void Send(ChangeScriptMessage message) => Events.Add(message);
        public bool RunAction(string name, double? value) => false;
        public string[] Properties => [];
        public T? Read<T>(string name, DeviceAxis? axis = null) => default;
    }
}
