using MultiFunPlayer.Common;
using MultiFunPlayer.GameSkeleton;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MultiFunPlayer.Tests;

public sealed class GameSkeletonTests
{
    private sealed class FakeTransport : IGameSkeletonTransport
    {
        public event Action<SkeletonSnapshot> SnapshotReceived;
        public event Action<BoneSamplePacket> SampleReceived;
        public event Action<int> BridgeDisconnected;
        public event Action<string> ErrorOccurred;

        public bool IsRunning { get; private set; }
        public int DataPort { get; private set; }
        public int CommandPort { get; private set; }
        public List<(string Axis, int Node, int Ref)> SentSelections { get; } = [];
        public List<string> SentUnbinds { get; } = [];
        public int ClearCount { get; private set; }

        public void Start(int dataPort, int commandPort)
        {
            DataPort = dataPort;
            CommandPort = commandPort;
            IsRunning = true;
        }

        public void Stop() => IsRunning = false;
        public void SendSelect(string axis, int nodeOrder, int referenceOrder = -1) => SentSelections.Add((axis, nodeOrder, referenceOrder));
        public void SendUnbind(string axis) => SentUnbinds.Add(axis);
        public void SendClear() => ClearCount++;
        public void SendRigSource(RigSourceMode mode) { }
        public void SendReportHz(double hz) { }
        public void SendSampleHz(double hz) { }
        public void SendProbe(string axis, double seconds = 3.0) { }
        public void Dispose() => Stop();

        public void EmitSnapshot(SkeletonSnapshot snap) => SnapshotReceived?.Invoke(snap);
        public void EmitSample(BoneSamplePacket pkt) => SampleReceived?.Invoke(pkt);
        public void EmitDisconnect(int pid) => BridgeDisconnected?.Invoke(pid);
        public void EmitError(string err) => ErrorOccurred?.Invoke(err);
    }

    private sealed class FakeHost : IGameSkeletonHost
    {
        public bool IsVideoScriptPlaying { get; set; }
        public bool IsAiControlActive { get; set; }
        public bool IsExternalBridgeActive { get; set; }
        public bool ExternalOverride { get; set; }
        public IReadOnlyDictionary<DeviceAxis, double> CurrentLiveValues { get; private set; }
        public int ApplyCount { get; private set; }
        public int ReleaseCount { get; private set; }

        public bool HasExternalOverride(IReadOnlyDictionary<DeviceAxis, double> ownedReference)
            => ExternalOverride && !ReferenceEquals(CurrentLiveValues, ownedReference);

        public double GetAxisValue(DeviceAxis axis) => 0.5;

        public void ApplyLiveValues(IReadOnlyDictionary<DeviceAxis, double> values)
        {
            CurrentLiveValues = values;
            ApplyCount++;
        }

        public void ReleaseLiveValues(IReadOnlyDictionary<DeviceAxis, double> ownedReference)
        {
            if (ReferenceEquals(CurrentLiveValues, ownedReference))
            {
                CurrentLiveValues = null;
                ReleaseCount++;
            }
        }
    }

    [Fact]
    public void OneEuroFilter_SmoothsNoiseAndTracksFastMotion()
    {
        var filter = new OneEuroFilter();
        filter.ConfigureFromSmoothness(0.5);

        // 围绕 0.5 的微小抖动应被强平滑
        double maxDev = 0;
        for (int i = 0; i < 60; i++)
        {
            var noisy = 0.5 + (i % 2 == 0 ? 0.02 : -0.02);
            var y = filter.Filter(noisy, 1.0 / 60.0);
            if (i > 10)
                maxDev = Math.Max(maxDev, Math.Abs(y - 0.5));
        }
        Assert.True(maxDev < 0.015, $"预期抖动幅值 < 0.015，实际 {maxDev:F4}");

        // 快速阶跃到 0.9 应在短时间内跟上
        double last = 0.5;
        for (int i = 0; i < 15; i++)
            last = filter.Filter(0.9, 1.0 / 60.0);
        Assert.True(last > 0.80, $"预期快速跟进 > 0.80，实际 {last:F4}");
    }

    [Fact]
    public void BoneMotionProcessor_AutoPrincipalTracksDiagonalStroke()
    {
        var proc = new BoneMotionProcessor();
        proc.Configure(new AxisBindingConfig
        {
            AxisName = "L0",
            ProjectionMode = MotionProjectionMode.AutoPrincipal,
            Smoothness = 0.2,
            MinOutput = 0.0,
            MaxOutput = 1.0,
        });

        double minOut = 1.0, maxOut = 0.0;
        for (int i = 0; i < 240; i++)
        {
            var t = i / 60.0;
            var s = Math.Sin(2.0 * Math.PI * 1.5 * t); // 1.5 Hz 沿 45° 对角线往复
            var sample = new BoneAxisSample("L0", 1, X: s * 10.0, Y: s * 10.0, Z: 0, 0.5, 0.5, false, 0, 0, 0);
            var v = proc.Process(sample, t);
            if (i > 60)
            {
                minOut = Math.Min(minOut, v);
                maxOut = Math.Max(maxOut, v);
            }
        }

        Assert.True(maxOut - minOut > 0.70, $"预期对角往复行程 > 0.70，实际 {maxOut - minOut:F3}");
        Assert.InRange(Math.Abs(proc.PrincipalAngleDegrees - 45.0), 0, 15.0);
    }

    [Fact]
    public void BoneMotionProcessor_AutoPrincipalTracksPureXAndPureZ()
    {
        // 纯 X 轴往复（如 Live2D 参数）与纯 Z 轴往复（如 UGUI 缩放律动编码进 Z）都不应因初始 (0,1,0) 正交而卡死
        foreach (var isZ in new[] { false, true })
        {
            var proc = new BoneMotionProcessor();
            proc.Configure(new AxisBindingConfig
            {
                AxisName = "L0",
                ProjectionMode = MotionProjectionMode.AutoPrincipal,
                Smoothness = 0.2,
                MinOutput = 0.0,
                MaxOutput = 1.0,
            });

            double minOut = 1.0, maxOut = 0.0;
            for (int i = 0; i < 240; i++)
            {
                var t = i / 60.0;
                var s = Math.Sin(2.0 * Math.PI * 1.5 * t);
                var sample = isZ
                    ? new BoneAxisSample("L0", 1, X: 960.0, Y: 540.0, Z: 100.0 + 5.0 * s, 0.5, 0.5, false, 0, 0, 0)
                    : new BoneAxisSample("L0", 1, X: 3.0 * s, Y: 0.0, Z: 0.0, 0.5, 0.5, false, 0, 0, 0);
                var v = proc.Process(sample, t);
                if (i > 60)
                {
                    minOut = Math.Min(minOut, v);
                    maxOut = Math.Max(maxOut, v);
                }
            }

            Assert.True(maxOut - minOut > 0.70, $"预期纯 {(isZ ? "Z" : "X")} 轴往复行程 > 0.70，实际 {maxOut - minOut:F3}");
        }
    }

    [Fact]
    public void BoneMotionProcessor_DistanceToRefCancelsCameraShake()
    {
        var proc = new BoneMotionProcessor();
        proc.Configure(new AxisBindingConfig
        {
            AxisName = "L0",
            ProjectionMode = MotionProjectionMode.DistanceToRef,
            Smoothness = 0.2,
            MinOutput = 0.0,
            MaxOutput = 1.0,
        });

        double minOut = 1.0, maxOut = 0.0;
        for (int i = 0; i < 240; i++)
        {
            var t = i / 60.0;
            // 剧烈镜头平移（两个点一起飘移 ±50），同时两点相对距离按 1.5Hz 往复变化
            var camX = 50.0 * Math.Sin(0.7 * t);
            var camY = -30.0 * Math.Cos(0.5 * t);
            var dist = 5.0 + 2.0 * Math.Sin(2.0 * Math.PI * 1.5 * t);
            var sample = new BoneAxisSample("L0", 1, camX + dist, camY, 0, 0.5, 0.5, true, camX, camY, 0);
            var v = proc.Process(sample, t);
            if (i > 60)
            {
                minOut = Math.Min(minOut, v);
                maxOut = Math.Max(maxOut, v);
            }
        }

        Assert.True(maxOut - minOut > 0.65, $"预期相对锚点距离行程 > 0.65，实际 {maxOut - minOut:F3}");
    }

    [Fact]
    public void RigSnapshotAssembler_ReassemblesMultiPartSnapshot()
    {
        var asm = new RigSnapshotAssembler();

        var part0 = JObject.Parse("""
        {
            "type": "rig", "seq": 5, "part": 0, "of": 2,
            "b": [{"i":1,"sk":"Hero","n":"Root","p":-1,"d":0,"k":0,"r":0.1,"x":0,"y":0,"z":0,"sx":0.5,"sy":0.5,"v":1}]
        }
        """);
        var part1 = JObject.Parse("""
        {
            "type": "rig", "seq": 5, "part": 1, "of": 2,
            "b": [{"i":2,"sk":"Hero","n":"Hip","p":1,"d":1,"k":0,"r":1.5,"x":1,"y":2,"z":0,"sx":0.55,"sy":0.6,"v":1}],
            "pid": 1234, "game": "DemoGame", "scene": "Stage1", "sw": 1920, "sh": 1080, "src": "spine", "picks": {"L0": 2}
        }
        """);

        Assert.Null(asm.Feed(part0));
        var snap = asm.Feed(part1);
        Assert.NotNull(snap);
        Assert.Equal(2, snap.Nodes.Count);
        Assert.Equal(1234, snap.ProcessId);
        Assert.Equal("DemoGame", snap.GameName);
        Assert.Equal("Stage1", snap.SceneName);
        Assert.Equal(2, snap.BoundPicks["L0"]);
    }

    [Fact]
    public async Task UdpBridge_ReceivesLiveLoopbackRigAndSample()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)probe.Client.LocalEndPoint).Port;
        probe.Close();

        using var bridge = new GameSkeletonUdpBridge();
        var snapTcs = new TaskCompletionSource<SkeletonSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sampleTcs = new TaskCompletionSource<BoneSamplePacket>(TaskCreationOptions.RunContinuationsAsynchronously);

        bridge.SnapshotReceived += s => snapTcs.TrySetResult(s);
        bridge.SampleReceived += p => sampleTcs.TrySetResult(p);
        bridge.Start(port, port + 1);

        using var sender = new UdpClient();
        var rigBytes = Encoding.UTF8.GetBytes("""{"type":"rig","seq":1,"part":0,"of":1,"b":[{"i":7,"sk":"Girl","n":"Pelvis","p":-1,"d":0,"k":1,"r":0.8,"x":1,"y":2,"z":3,"sx":0.4,"sy":0.6,"v":1}],"pid":42,"game":"TestUnity","scene":"Main","sw":1280,"sh":720,"src":"transform","picks":{}}""");
        var sampleBytes = Encoding.UTF8.GetBytes("""{"type":"sample","t":125.5,"n":[{"a":"L0","i":7,"x":1.1,"y":2.2,"z":3.3,"sx":0.4,"sy":0.6,"rx":0.1,"ry":0.2,"rz":0.3}]}""");

        await sender.SendAsync(rigBytes, rigBytes.Length, new IPEndPoint(IPAddress.Loopback, port));
        await sender.SendAsync(sampleBytes, sampleBytes.Length, new IPEndPoint(IPAddress.Loopback, port));

        var snap = await snapTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var pkt = await sampleTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Single(snap.Nodes);
        Assert.Equal("Pelvis", snap.Nodes[0].Name);
        Assert.Single(pkt.Samples);
        Assert.True(pkt.Samples[0].HasReference);
        Assert.Equal(2.2, pkt.Samples[0].Y, 3);
    }

    [Fact]
    public void ProfileStore_DisambiguatesSameBoneNameByAncestorChain()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"mfp_skel_test_{Guid.NewGuid():N}.json");
        try
        {
            var store = new GameSkeletonProfileStore(tmpFile);
            var nodesA = new List<SkeletonNode>
            {
                new(1, "Char", "Root", "", -1, 0, SkeletonNodeKind.Transform, 0, 0, 0, 0, 0.5, 0.5, true),
                new(2, "Char", "LeftArm", "", 1, 1, SkeletonNodeKind.Transform, 0, 0, 0, 0, 0.4, 0.5, true),
                new(3, "Char", "Hand", "", 2, 2, SkeletonNodeKind.Transform, 1.0, 0, 0, 0, 0.3, 0.5, true),
                new(4, "Char", "RightArm", "", 1, 1, SkeletonNodeKind.Transform, 0, 0, 0, 0, 0.6, 0.5, true),
                new(5, "Char", "Hand", "", 4, 2, SkeletonNodeKind.Transform, 0.1, 0, 0, 0, 0.7, 0.5, true),
            };
            var snapA = new SkeletonSnapshot { GameName = "MyGame", SceneName = "Act1", Nodes = nodesA };

            var binding = new AxisBindingConfig
            {
                AxisName = "L0",
                BoundNodeOrder = 3,
                BoundNodeName = "Hand",
                BoundSkeleton = "Char",
            };

            var saved = store.SaveProfile("MyGame", "左手追踪", snapA, [binding]);
            Assert.NotNull(saved);

            // 重启后节点顺序全部变化：原来的 LeftArm/Hand 变成了 order=99
            var nodesB = new List<SkeletonNode>
            {
                new(10, "Char", "Root", "", -1, 0, SkeletonNodeKind.Transform, 0, 0, 0, 0, 0.5, 0.5, true),
                new(20, "Char", "RightArm", "", 10, 1, SkeletonNodeKind.Transform, 0, 0, 0, 0, 0.6, 0.5, true),
                new(21, "Char", "Hand", "", 20, 2, SkeletonNodeKind.Transform, 0.1, 0, 0, 0, 0.7, 0.5, true),
                new(98, "Char", "LeftArm", "", 10, 1, SkeletonNodeKind.Transform, 0, 0, 0, 0, 0.4, 0.5, true),
                new(99, "Char", "Hand", "", 98, 2, SkeletonNodeKind.Transform, 1.0, 0, 0, 0, 0.3, 0.5, true),
            };
            var snapB = new SkeletonSnapshot { GameName = "MyGame", SceneName = "Act1", Nodes = nodesB };

            var matched = store.FindBestMatch("MyGame", snapB);
            Assert.NotNull(matched);
            var rec = matched.Bindings[0];
            var resolved = GameSkeletonProfileStore.ResolveNode(nodesB, rec.Skeleton, rec.BoneName, rec.AncestorChain);
            Assert.NotNull(resolved);
            Assert.Equal(99, resolved.Order);
        }
        finally
        {
            if (File.Exists(tmpFile))
                File.Delete(tmpFile);
        }
    }

    [Fact]
    public void Engine_DrivesDeviceAndYieldsToHigherPrioritySources()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"mfp_skel_eng_{Guid.NewGuid():N}.json");
        try
        {
            var transport = new FakeTransport();
            var host = new FakeHost();
            var store = new GameSkeletonProfileStore(tmpFile);

            using var engine = new GameSkeletonEngine(transport, host, store);
            engine.StartListening(new GameSkeletonOptions { AutoYield = true, AutoRestoreProfiles = false });
            engine.SetDrivingEnabled(true);

            var snap = new SkeletonSnapshot
            {
                ProcessId = 100,
                GameName = "Demo",
                SceneName = "Room",
                Nodes =
                [
                    new(1, "Body", "Hips", "", -1, 0, SkeletonNodeKind.Spine, 1.2, 0, 0, 0, 0.5, 0.5, true),
                ],
            };
            transport.EmitSnapshot(snap);

            Assert.True(engine.BindAxisToNode("L0", 1));
            Assert.Single(transport.SentSelections);

            for (int i = 0; i < 30; i++)
            {
                var tMs = i * 16.6;
                var y = Math.Sin(i * 0.25) * 5.0;
                transport.EmitSample(new BoneSamplePacket
                {
                    TimestampMs = tMs,
                    Samples = [new BoneAxisSample("L0", 1, 0, y, 0, 0.5, 0.5, false, 0, 0, 0)],
                });
            }

            Assert.NotNull(host.CurrentLiveValues);
            Assert.True(host.ApplyCount >= 20);

            // 模拟视频脚本开始播放 -> 骨架引擎应立刻让位并释放实时覆盖
            host.IsVideoScriptPlaying = true;
            transport.EmitSample(new BoneSamplePacket
            {
                TimestampMs = 600,
                Samples = [new BoneAxisSample("L0", 1, 0, 2.0, 0, 0.5, 0.5, false, 0, 0, 0)],
            });
            Assert.Null(host.CurrentLiveValues);
            Assert.Equal(1, host.ReleaseCount);

            // 视频停止 -> 自动恢复驱动
            host.IsVideoScriptPlaying = false;
            transport.EmitSample(new BoneSamplePacket
            {
                TimestampMs = 620,
                Samples = [new BoneAxisSample("L0", 1, 0, -2.0, 0, 0.5, 0.5, false, 0, 0, 0)],
            });
            Assert.NotNull(host.CurrentLiveValues);

            // 游戏退出发送 bye -> 立刻清空快照、解绑并释放控制权
            SkeletonSnapshot latestSnap = snap;
            engine.SnapshotUpdated += s => latestSnap = s;
            transport.EmitDisconnect(100);
            Assert.Null(latestSnap);
            Assert.Null(host.CurrentLiveValues);
            Assert.False(engine.GetBinding("L0").IsBound);
        }
        finally
        {
            if (File.Exists(tmpFile))
                File.Delete(tmpFile);
        }
    }

    [Fact]
    public void Engine_AutoSelectsLongestTrajectoryNodeAndSwitchesOnSceneChangeAndYieldsToManual()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"mfp_skel_auto_{Guid.NewGuid():N}.json");
        try
        {
            var transport = new FakeTransport();
            var host = new FakeHost();
            var store = new GameSkeletonProfileStore(tmpFile);

            using var engine = new GameSkeletonEngine(transport, host, store);
            engine.StartListening(new GameSkeletonOptions
            {
                AutoYield = false,
                AutoRestoreProfiles = false,
                AutoSelectLongestTrajectory = true,
            });
            engine.SetDrivingEnabled(true);
            Assert.True(engine.IsAutoSelectActive);

            var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            // 1. 场景 A：#1 静止，#2 慢动，#3 轨迹最长，#4 虽动得更快但是 CineCamera 应被忽略
            for (int i = 0; i < 8; i++)
            {
                var phase = i * 0.6;
                var snapA = new SkeletonSnapshot
                {
                    ProcessId = 200,
                    GameName = "AutoDemo",
                    SceneName = "SceneA",
                    ReceivedAtUtc = t0.AddMilliseconds(i * 80),
                    Nodes =
                    [
                        new(1, "Girl", "Root", "", -1, 0, SkeletonNodeKind.Transform, 0.0, 0, 0, 0, 0.50, 0.50, true),
                        new(2, "Girl", "Chest", "", 1, 1, SkeletonNodeKind.Transform, 0.2, 0, Math.Sin(phase) * 0.5, 0, 0.50, 0.50 + Math.Sin(phase) * 0.02, true),
                        new(3, "Girl", "Pelvis", "", 1, 1, SkeletonNodeKind.Transform, 1.5, 0, Math.Sin(phase) * 3.0, 0, 0.50, 0.50 + Math.Sin(phase) * 0.12, true),
                        new(4, "UTW_CineCamera", "CineCamera", "", -1, 0, SkeletonNodeKind.Transform, 4.0, 0, Math.Sin(phase) * 9.0, 0, 0.50, 0.50 + Math.Sin(phase) * 0.30, true),
                    ],
                };
                transport.EmitSnapshot(snapA);
            }

            Assert.True(engine.IsAutoSelectActive);
            Assert.Equal(3, engine.GetBinding("L0").BoundNodeOrder);

            // 2. 切换到场景 B：自动清空旧场景节点并选中新场景轨迹最长的 #20
            var t1 = t0.AddSeconds(2);
            for (int i = 0; i < 8; i++)
            {
                var phase = i * 0.6;
                var snapB = new SkeletonSnapshot
                {
                    ProcessId = 200,
                    GameName = "AutoDemo",
                    SceneName = "SceneB",
                    ReceivedAtUtc = t1.AddMilliseconds(i * 80),
                    Nodes =
                    [
                        new(10, "GirlB", "Root", "", -1, 0, SkeletonNodeKind.Transform, 0.0, 0, 0, 0, 0.50, 0.50, true),
                        new(11, "GirlB", "Head", "", 10, 1, SkeletonNodeKind.Transform, 0.2, 0, Math.Sin(phase) * 0.4, 0, 0.50, 0.30 + Math.Sin(phase) * 0.02, true),
                        new(20, "GirlB", "Hip", "", 10, 1, SkeletonNodeKind.Transform, 1.8, 0, Math.Sin(phase) * 4.0, 0, 0.50, 0.55 + Math.Sin(phase) * 0.14, true),
                        new(21, "GirlB", "Hand", "", 10, 1, SkeletonNodeKind.Transform, 0.5, 0, Math.Sin(phase) * 1.0, 0, 0.40, 0.50 + Math.Sin(phase) * 0.04, true),
                    ],
                };
                transport.EmitSnapshot(snapB);
            }

            Assert.True(engine.IsAutoSelectActive);
            Assert.Equal(20, engine.GetBinding("L0").BoundNodeOrder);

            // 3. 同地图切换 CG 角色（SceneName 不变，但骨骼集合大面积替换）-> 自动切换到新角色轨迹最长的 #50
            var t2 = t1.AddSeconds(2);
            for (int i = 0; i < 8; i++)
            {
                var phase = i * 0.6;
                var snapCg = new SkeletonSnapshot
                {
                    ProcessId = 200,
                    GameName = "AutoDemo",
                    SceneName = "SceneB",
                    ReceivedAtUtc = t2.AddMilliseconds(i * 80),
                    Nodes =
                    [
                        new(48, "GirlCG", "Root", "", -1, 0, SkeletonNodeKind.Transform, 0.0, 0, 0, 0, 0.50, 0.50, true),
                        new(49, "GirlCG", "Spine", "", 48, 1, SkeletonNodeKind.Transform, 0.1, 0, Math.Sin(phase) * 0.2, 0, 0.50, 0.48 + Math.Sin(phase) * 0.01, true),
                        new(50, "GirlCG", "Pelvis_CG", "", 48, 1, SkeletonNodeKind.Transform, 2.0, 0, Math.Sin(phase) * 5.0, 0, 0.50, 0.52 + Math.Sin(phase) * 0.16, true),
                        new(51, "GirlCG", "Thigh_L", "", 48, 1, SkeletonNodeKind.Transform, 0.4, 0, Math.Sin(phase) * 0.8, 0, 0.45, 0.60 + Math.Sin(phase) * 0.03, true),
                    ],
                };
                transport.EmitSnapshot(snapCg);
            }

            Assert.True(engine.IsAutoSelectActive);
            Assert.Equal(50, engine.GetBinding("L0").BoundNodeOrder);

            // 4. 用户手动点选 #51 -> 自动切为手动模式，后续即使 #50 轨迹远长于 #51 也不再覆盖
            Assert.True(engine.BindAxisToNode("L0", 51, isManualSelection: true));
            Assert.False(engine.IsAutoSelectActive);
            Assert.Equal(51, engine.GetBinding("L0").BoundNodeOrder);

            var t3 = t2.AddSeconds(2);
            for (int i = 0; i < 15; i++)
            {
                var phase = i * 0.6;
                var snapManual = new SkeletonSnapshot
                {
                    ProcessId = 200,
                    GameName = "AutoDemo",
                    SceneName = "SceneB",
                    ReceivedAtUtc = t3.AddMilliseconds(i * 120),
                    Nodes =
                    [
                        new(48, "GirlCG", "Root", "", -1, 0, SkeletonNodeKind.Transform, 0.0, 0, 0, 0, 0.50, 0.50, true),
                        new(49, "GirlCG", "Spine", "", 48, 1, SkeletonNodeKind.Transform, 0.1, 0, Math.Sin(phase) * 0.2, 0, 0.50, 0.48 + Math.Sin(phase) * 0.01, true),
                        new(50, "GirlCG", "Pelvis_CG", "", 48, 1, SkeletonNodeKind.Transform, 2.5, 0, Math.Sin(phase) * 6.0, 0, 0.50, 0.52 + Math.Sin(phase) * 0.18, true),
                        new(51, "GirlCG", "Thigh_L", "", 48, 1, SkeletonNodeKind.Transform, 0.3, 0, Math.Sin(phase) * 0.5, 0, 0.45, 0.60 + Math.Sin(phase) * 0.02, true),
                    ],
                };
                transport.EmitSnapshot(snapManual);
            }

            Assert.False(engine.IsAutoSelectActive);
            Assert.Equal(51, engine.GetBinding("L0").BoundNodeOrder);

            // 5. 手动切回自动模式 -> 立即重新绑定到当前轨迹最长的 #50
            engine.SetAutoSelectEnabled(true);
            Assert.True(engine.IsAutoSelectActive);
            Assert.Equal(50, engine.GetBinding("L0").BoundNodeOrder);
        }
        finally
        {
            if (File.Exists(tmpFile))
                File.Delete(tmpFile);
        }
    }

    [Fact]
    public void Engine_AutoSelectPrefersLargestDeviceStrokeOverJitterSpikeAndRespectsProjectionMode()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"mfp_skel_stroke_{Guid.NewGuid():N}.json");
        try
        {
            var transport = new FakeTransport();
            var host = new FakeHost();
            var store = new GameSkeletonProfileStore(tmpFile);

            using var engine = new GameSkeletonEngine(transport, host, store);
            engine.StartListening(new GameSkeletonOptions
            {
                AutoYield = false,
                AutoRestoreProfiles = false,
                AutoSelectLongestTrajectory = true,
            });
            engine.SetDrivingEnabled(true);

            var t0 = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

            // 场景 1（默认 AutoPrincipal）：
            // #1 HairJitter：高频小幅颤动（总路程很长，但经 One Euro Filter 后设备行程很小）
            // #2 HandSpike：前 0.2s 挥动一次大尖峰，之后仅微幅抖动（半幅被撑大导致设备行程利用率极低）
            // #3 Pelvis：稳定大幅往复（设备可跑出接近满行程）
            for (int i = 0; i < 40; i++)
            {
                var dtSec = i * 0.05; // 20 Hz，覆盖 2.0s
                var jitter = (i % 2 == 0 ? 1.0 : -1.0) * 0.8; // 10 Hz 高频颤动，累计路程高达 64
                var spike = i == 2 ? 18.0 : Math.Sin(2 * Math.PI * 1.2 * dtSec) * 0.6;
                var pelvis = Math.Sin(2 * Math.PI * 1.2 * dtSec) * 4.5; // 稳定往复 9.0 峰峰值

                transport.EmitSnapshot(new SkeletonSnapshot
                {
                    ProcessId = 300,
                    GameName = "StrokeDemo",
                    SceneName = "Room1",
                    ReceivedAtUtc = t0.AddSeconds(dtSec),
                    Nodes =
                    [
                        new(1, "Girl", "HairJitter", "", -1, 0, SkeletonNodeKind.Transform, 3.0, 0, jitter, 0, 0.50, 0.50 + jitter * 0.03, true),
                        new(2, "Girl", "HandSpike", "", -1, 0, SkeletonNodeKind.Transform, 2.0, 0, spike, 0, 0.50, 0.50 + Math.Clamp(spike * 0.01, -0.2, 0.2), true),
                        new(3, "Girl", "Pelvis", "", -1, 0, SkeletonNodeKind.Transform, 1.8, 0, pelvis, 0, 0.50, 0.50 + pelvis * 0.03, true),
                    ],
                });
            }

            Assert.Equal(3, engine.GetBinding("L0").BoundNodeOrder);

            // 场景 2：当用户将 L0 投影模式设为 VerticalY 时，即使 #10 水平摆动更大，也应选择垂直行程最大的 #11
            engine.UpdateAxisSettings("L0", MotionProjectionMode.VerticalY, false, 0.45, 1.0, 0.05, 0.95);
            var t1 = t0.AddSeconds(3.0);
            for (int i = 0; i < 30; i++)
            {
                var dtSec = i * 0.05;
                var phase = 2 * Math.PI * 1.2 * dtSec;
                var horizBig = Math.Sin(phase) * 8.0; // 纯水平 X 摆动，Y=0
                var vertBig = Math.Sin(phase) * 3.5;  // 垂直 Y 往复

                transport.EmitSnapshot(new SkeletonSnapshot
                {
                    ProcessId = 300,
                    GameName = "StrokeDemo",
                    SceneName = "Room2",
                    ReceivedAtUtc = t1.AddSeconds(dtSec),
                    Nodes =
                    [
                        new(10, "Girl", "SwingX", "", -1, 0, SkeletonNodeKind.Transform, 3.0, horizBig, 0, 0, 0.50 + horizBig * 0.02, 0.50, true),
                        new(11, "Girl", "ThrustY", "", -1, 0, SkeletonNodeKind.Transform, 1.5, 0, vertBig, 0, 0.50, 0.50 + vertBig * 0.03, true),
                    ],
                });
            }

            Assert.Equal(11, engine.GetBinding("L0").BoundNodeOrder);
        }
        finally
        {
            if (File.Exists(tmpFile))
                File.Delete(tmpFile);
        }
    }

    [Fact]
    public void Engine_NodeTrajectoryMetricsRanksLongestTrajectoriesAndExcludesHelpers()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"mfp_skel_traj_{Guid.NewGuid():N}.json");
        try
        {
            var transport = new FakeTransport();
            var host = new FakeHost();
            var store = new GameSkeletonProfileStore(tmpFile);

            using var engine = new GameSkeletonEngine(transport, host, store);
            engine.StartListening(new GameSkeletonOptions { AutoYield = false, AutoRestoreProfiles = false });

            var t0 = new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < 20; i++)
            {
                var dtSec = i * 0.06;
                var phase = 2 * Math.PI * 1.0 * dtSec;
                var jitter = (i % 2 == 0 ? 1.0 : -1.0) * 0.008;
                transport.EmitSnapshot(new SkeletonSnapshot
                {
                    ProcessId = 400,
                    GameName = "TrajDemo",
                    SceneName = "Stage",
                    ReceivedAtUtc = t0.AddSeconds(dtSec),
                    Nodes =
                    [
                        new(1, "Girl", "StaticFoot", "", -1, 0, SkeletonNodeKind.Transform, 0.0, 0, 0, 0, 0.50, 0.80, true),
                        new(2, "Girl", "JitterHair", "", -1, 0, SkeletonNodeKind.Transform, 2.0, 0, 0, 0, 0.50, 0.30 + jitter, true),
                        new(3, "Girl", "MidChest", "", -1, 0, SkeletonNodeKind.Transform, 0.8, 0, 0, 0, 0.50, 0.45 + Math.Sin(phase) * 0.05, true),
                        new(4, "Girl", "LongPelvis", "", -1, 0, SkeletonNodeKind.Transform, 1.5, 0, 0, 0, 0.50, 0.55 + Math.Sin(phase) * 0.16, true),
                        new(5, "CineCamera", "MainCamera", "", -1, 0, SkeletonNodeKind.Transform, 4.0, 0, 0, 0, 0.50, 0.50 + Math.Sin(phase) * 0.30, true),
                    ],
                });
            }

            var metrics = engine.GetNodeTrajectoryMetrics();
            Assert.False(metrics.ContainsKey(5)); // 摄像机杂点应被过滤
            Assert.False(metrics.ContainsKey(1)); // 静止节点无评分
            Assert.True(metrics[4] > metrics[3], $"长轨迹 Pelvis ({metrics[4]:F4}) 应高于中轨迹 Chest ({metrics[3]:F4})");
            Assert.True(metrics[3] > metrics[2], $"真实摆动 Chest ({metrics[3]:F4}) 应高于原地微抖 Hair ({metrics[2]:F4})");
        }
        finally
        {
            if (File.Exists(tmpFile))
                File.Delete(tmpFile);
        }
    }

    [Fact]
    public void Engine_SelectionRegionRestrictsAutoSelectToNodesInsideBox()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"mfp_skel_box_{Guid.NewGuid():N}.json");
        try
        {
            var transport = new FakeTransport();
            var host = new FakeHost();
            var store = new GameSkeletonProfileStore(tmpFile);

            using var engine = new GameSkeletonEngine(transport, host, store);
            engine.StartListening(new GameSkeletonOptions
            {
                AutoYield = false,
                AutoRestoreProfiles = false,
                AutoSelectLongestTrajectory = true,
            });
            engine.SetDrivingEnabled(true);

            var t0 = new DateTime(2026, 1, 4, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < 24; i++)
            {
                var dtSec = i * 0.05;
                var phase = 2 * Math.PI * 1.2 * dtSec;
                // #1 在画面左侧 (sx=0.20) 幅度很大；#2 在画面右侧框选区内 (sx=0.75) 幅度中等
                var bigLeft = Math.Sin(phase) * 6.0;
                var midRight = Math.Sin(phase) * 3.0;

                transport.EmitSnapshot(new SkeletonSnapshot
                {
                    ProcessId = 500,
                    GameName = "BoxDemo",
                    SceneName = "Arena",
                    ReceivedAtUtc = t0.AddSeconds(dtSec),
                    Nodes =
                    [
                        new(1, "Girl", "LeftHand", "", -1, 0, SkeletonNodeKind.Transform, 2.5, 0, bigLeft, 0, 0.20, 0.50 + bigLeft * 0.02, true),
                        new(2, "Girl", "RightPelvis", "", -1, 0, SkeletonNodeKind.Transform, 1.5, 0, midRight, 0, 0.75, 0.50 + midRight * 0.02, true),
                    ],
                });
            }

            // 未框选时应自动选中幅度更大的 #1
            Assert.Equal(1, engine.GetBinding("L0").BoundNodeOrder);

            // 框选画面右侧 [0.60, 0.20] ~ [0.90, 0.80] -> 自动选点立即切换到框内的 #2
            engine.SetSelectionRegion(0.60, 0.20, 0.90, 0.80);
            Assert.Equal(2, engine.GetBinding("L0").BoundNodeOrder);

            // 清除框选 -> 立即恢复为全局行程最大的 #1
            engine.SetSelectionRegion(null, null, null, null);
            Assert.Equal(1, engine.GetBinding("L0").BoundNodeOrder);
        }
        finally
        {
            if (File.Exists(tmpFile))
                File.Delete(tmpFile);
        }
    }

    [Fact]
    public void UnityGameInjector_InspectsMonoAndIl2CppAndPeBitness()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mfp_unity_scan_{Guid.NewGuid():N}");
        try
        {
            var monoDir = Path.Combine(root, "MonoGame");
            Directory.CreateDirectory(Path.Combine(monoDir, "MonoGame_Data", "Managed"));
            File.WriteAllBytes(Path.Combine(monoDir, "MonoGame_Data", "Managed", "Assembly-CSharp.dll"), [0]);
            File.WriteAllBytes(Path.Combine(monoDir, "MonoGame_Data", "Managed", "spine-unity.dll"), [0]);
            var monoExe = Path.Combine(monoDir, "MonoGame.exe");
            WriteMinimalPeHeader(monoExe, machine: 0x8664);

            var il2cppDir = Path.Combine(root, "Il2CppGame");
            Directory.CreateDirectory(Path.Combine(il2cppDir, "Il2CppGame_Data", "il2cpp_data"));
            File.WriteAllBytes(Path.Combine(il2cppDir, "GameAssembly.dll"), [0]);
            var il2cppExe = Path.Combine(il2cppDir, "Il2CppGame.exe");
            WriteMinimalPeHeader(il2cppExe, machine: 0x014C);

            var scanned = UnityGameInjector.ScanDirectory(root);
            Assert.Equal(2, scanned.Count);

            var mono = scanned.Single(g => g.Name == "MonoGame");
            Assert.True(mono.IsSupported);
            Assert.Equal("x64", mono.Architecture);
            Assert.Equal("Unity Mono", mono.EngineKind);
            Assert.Contains("Spine", mono.AnimationHints);

            var il2cpp = scanned.Single(g => g.Name == "Il2CppGame");
            Assert.True(il2cpp.IsSupported);
            Assert.Equal("x86", il2cpp.Architecture);
            Assert.Equal("Unity IL2CPP", il2cpp.EngineKind);
            Assert.Contains("IL2CPP", il2cpp.AnimationHints);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UnityGameInjector_Il2CppBridgeDllsHaveValidBitnessAndInjectCleanly()
    {
        var payloadRoot = UnityGameInjector.ResolveDefaultPayloadRoot();
        var dll64 = Path.Combine(payloadRoot, "payload-x64", "MultiFunPlayer.GameBridge.IL2CPP.dll");
        var dll32 = Path.Combine(payloadRoot, "payload-x86", "MultiFunPlayer.GameBridge.IL2CPP.dll");

        Assert.True(File.Exists(dll64), $"缺少 x64 IL2CPP 桥接载荷: {dll64}");
        Assert.True(File.Exists(dll32), $"缺少 x86 IL2CPP 桥接载荷: {dll32}");
        Assert.Equal(64, UnityGameInjector.ReadPeBitness(dll64));
        Assert.Equal(32, UnityGameInjector.ReadPeBitness(dll32));

        // 实测向挂起态 64 位与 32 位进程注入真实编译的 IL2CPP 原生桥接 DLL（静态 CRT，零外部依赖）
        var cmd64 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var cmd32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
        Assert.Null(UnityGameInjector.ProbeInjectIntoSuspendedProcessForTest(cmd64, dll64, 64));
        Assert.Null(UnityGameInjector.ProbeInjectIntoSuspendedProcessForTest(cmd32, dll32, 32));
    }

    [Fact]
    public void UnityGameInjector_DetectsUnrealShippingAndDeduplicatesBootstrapper()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mfp_ue_scan_{Guid.NewGuid():N}");
        try
        {
            // 模拟带根目录引导 EXE 的 Unreal 5 游戏（如 UTW_Gothic）
            var gameDir = Path.Combine(root, "WitchRoom");
            var win64 = Path.Combine(gameDir, "UTW_Gothic", "Binaries", "Win64");
            Directory.CreateDirectory(win64);
            Directory.CreateDirectory(Path.Combine(gameDir, "Engine"));

            var bootstrapper = Path.Combine(gameDir, "UTW_Gothic.exe");
            var shipping = Path.Combine(win64, "UTW_Gothic-Win64-Shipping.exe");
            WriteMinimalPeHeader(bootstrapper, machine: 0x8664);
            WriteMinimalPeHeader(shipping, machine: 0x8664);

            var scanned = UnityGameInjector.ScanDirectory(root);
            Assert.Single(scanned);
            var entry = scanned[0];
            Assert.Equal("Unreal Engine", entry.EngineKind);
            Assert.Equal("x64", entry.Architecture);
            Assert.True(entry.IsSupported);
            Assert.Equal("WitchRoom", entry.Name);
            Assert.Equal(shipping, entry.ExecutablePath);

            // 验证 payload-ue 载荷完整且为 64 位 PE
            var payloadRoot = UnityGameInjector.ResolveDefaultPayloadRoot();
            var ueDir = Path.Combine(payloadRoot, "payload-ue");
            var bridgeDll = Path.Combine(ueDir, "MultiFunPlayer.GameBridge.UE.dll");
            var ue4ssDll = Path.Combine(ueDir, "UE4SS.dll");
            var luaMod = Path.Combine(ueDir, "Mods", "MFP_SkeletonBridge", "Scripts", "main.lua");
            Assert.True(File.Exists(bridgeDll), $"缺少 UE 桥接 DLL: {bridgeDll}");
            Assert.True(File.Exists(ue4ssDll), $"缺少 UE4SS.dll: {ue4ssDll}");
            Assert.True(File.Exists(luaMod), $"缺少 UE Lua Mod: {luaMod}");
            Assert.Equal(64, UnityGameInjector.ReadPeBitness(bridgeDll));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UnityGameInjector_ResolvesBoth64BitAnd32BitLoadLibraryW()
    {
        var addr64 = UnityGameInjector.ResolveRemoteLoadLibraryW(IntPtr.Zero, 64);
        Assert.NotEqual(IntPtr.Zero, addr64);

        var addr32 = UnityGameInjector.ResolveRemoteLoadLibraryW(IntPtr.Zero, 32);
        Assert.NotEqual(IntPtr.Zero, addr32);
        // 32 位地址必然落在 4GB 地址空间内
        Assert.True(addr32.ToInt64() > 0 && addr32.ToInt64() < 0x1_0000_0000L, $"预期 32 位地址，实际 0x{addr32.ToInt64():X}");

        // 实测向挂起态 32 位 WOW64 进程注入一个无害系统 32 位 DLL（version.dll）
        var sysWow64 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        var cmd32 = Path.Combine(sysWow64, "cmd.exe");
        var versionDll32 = Path.Combine(sysWow64, "version.dll");
        var err = UnityGameInjector.ProbeInjectIntoSuspendedProcessForTest(cmd32, versionDll32, 32);
        Assert.Null(err);
    }

    [Fact]
    public void WindowCaptureDll_IsValid64BitAndExportsWgcEntrypoints()
    {
        var payloadRoot = UnityGameInjector.ResolveDefaultPayloadRoot();
        var captureDll = Path.Combine(payloadRoot, "MultiFunPlayer.WindowCapture.dll");
        Assert.True(File.Exists(captureDll), $"缺少实时画面采集 DLL: {captureDll}");
        Assert.Equal(64, UnityGameInjector.ReadPeBitness(captureDll));

        Assert.True(System.Runtime.InteropServices.NativeLibrary.TryLoad(captureDll, out var handle));
        try
        {
            Assert.True(System.Runtime.InteropServices.NativeLibrary.TryGetExport(handle, "WgcStartCapture", out _));
            Assert.True(System.Runtime.InteropServices.NativeLibrary.TryGetExport(handle, "WgcTryCopyLatestFrame", out _));
            Assert.True(System.Runtime.InteropServices.NativeLibrary.TryGetExport(handle, "WgcStopCapture", out _));
        }
        finally
        {
            System.Runtime.InteropServices.NativeLibrary.Free(handle);
        }
    }

    private static void WriteMinimalPeHeader(string path, ushort machine)
    {
        var buf = new byte[128];
        buf[0] = (byte)'M';
        buf[1] = (byte)'Z';
        BitConverter.GetBytes(0x40).CopyTo(buf, 0x3C);
        buf[0x40] = (byte)'P';
        buf[0x41] = (byte)'E';
        buf[0x42] = 0;
        buf[0x43] = 0;
        BitConverter.GetBytes(machine).CopyTo(buf, 0x44);
        File.WriteAllBytes(path, buf);
    }
}
