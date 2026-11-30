using MultiFunPlayer.AiControl;

namespace MultiFunPlayer.Tests;

internal sealed class FakeAiControlHost : IAiControlHost
{
    public event Action UserPlaybackStarted;

    public bool OwnsLiveOverride { get; set; }
    public int ReleaseCount { get; private set; }
    public int StopConflictingCount { get; private set; }
    public int PauseVideoCount { get; private set; }
    public List<string> PlayedPresets { get; } = [];
    public List<string> AyvaActions { get; } = [];
    public List<Dictionary<string, double>> Frames { get; } = [];
    public Dictionary<string, double> CurrentAxes { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["L0"] = 0.5,
        ["L1"] = 0.5,
        ["L2"] = 0.5,
        ["R0"] = 0.5,
        ["R1"] = 0.5,
        ["R2"] = 0.5,
        ["V0"] = 0.0,
    };

    public List<AiPresetInfo> Presets { get; } =
    [
        new() { Index = 0, Name = "测试预设A", Loop = true, Axes = ["L0", "R0"] },
        new() { Index = 1, Name = "测试预设B", Loop = false, Axes = ["L0"] },
    ];

    public void TriggerUserPlaybackStarted() => UserPlaybackStarted?.Invoke();

    public void ApplyLiveValues(IReadOnlyDictionary<string, double> values)
    {
        OwnsLiveOverride = true;
        var copy = new Dictionary<string, double>(values, StringComparer.OrdinalIgnoreCase);
        Frames.Add(copy);
        foreach (var (k, v) in copy)
            CurrentAxes[k] = v;
    }

    public bool IsLiveOverrideStillOwned() => OwnsLiveOverride;

    public void ReleaseLiveValues()
    {
        ReleaseCount++;
        OwnsLiveOverride = false;
    }

    public IReadOnlyDictionary<string, double> GetCurrentAxisValues()
        => new Dictionary<string, double>(CurrentAxes, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> GetEnabledAxes() => [.. CurrentAxes.Keys];

    public IReadOnlyList<AiPresetInfo> GetPresets() => Presets;

    public void PauseVideoIfPlaying() => PauseVideoCount++;

    public void StopConflictingPlugins() => StopConflictingCount++;

    public bool TryPlayPresetByName(string name, out string error)
    {
        error = null;
        if (Presets.All(p => !p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"找不到预设 {name}";
            return false;
        }
        PlayedPresets.Add(name);
        OwnsLiveOverride = false;
        return true;
    }

    public bool TryPlayPresetByIndex(int index, out string error)
    {
        error = null;
        if (index < 0 || index >= Presets.Count)
        {
            error = "序号越界";
            return false;
        }
        PlayedPresets.Add(Presets[index].Name);
        OwnsLiveOverride = false;
        return true;
    }

    public void StopPreset() => StopConflictingCount++;

    public bool TryControlAyvaRandom(string action, out string error)
    {
        error = null;
        AyvaActions.Add(action);
        if (action == "start")
            OwnsLiveOverride = false;
        return true;
    }

    public AiStatusSnapshot BuildHostStatusSnapshot() => new()
    {
        ConnectedOutputCount = 1,
        Outputs = [new() { Identifier = "Serial/0", Name = "Serial", Status = "Connected" }],
        Axes = CurrentAxes.Select(kv => new AiAxisStatusInfo
        {
            Axis = kv.Key,
            FriendlyName = kv.Key,
            Value = kv.Value,
            AutoHomeEnabled = true,
        }).ToList(),
        Media = new AiMediaStatusInfo
        {
            IsPlaying = false,
            IsOverrideActive = OwnsLiveOverride,
        },
    };
}

public sealed class AiMotionOrchestratorTests
{
    [Fact]
    public void StrokeLibrary_LoadsAll42Strokes_AndResolvesChineseAndEnglishNames()
    {
        var library = new AiStrokeLibrary();
        Assert.Equal(42, library.Descriptors.Count);

        Assert.True(library.TryResolve("orbit-grind", out var key1, out var zh1, out var p1));
        Assert.Equal("orbit-grind", key1);
        Assert.Equal("环绕研磨", zh1);
        Assert.NotEmpty(p1);

        Assert.True(library.TryResolve("环绕挑逗", out var key2, out var zh2, out _));
        Assert.Equal("orbit-tease", key2);
        Assert.Equal("环绕挑逗", zh2);

        // 自然语言风格词直接映射，避免大模型多轮试错
        Assert.True(library.TryResolve("温柔", out var key3, out _, out _));
        Assert.Equal("orbit-tease", key3);
        Assert.True(library.TryResolve("抽动", out var key4, out _, out _));
        Assert.Equal("down-forward", key4);
    }

    [Theory]
    [InlineData("tempest")]
    [InlineData("sine")]
    [InlineData("triangle")]
    [InlineData("saw")]
    [InlineData("pulse")]
    [InlineData("constant")]
    public void EvaluateWaveform_AlwaysStaysWithinUnitRange(string waveform)
    {
        var p = new AiStrokeAxisParameter(0.1, 0.9, 0.5, 0.7, waveform, 1.5);
        for (var i = 0; i < 200; i++)
        {
            var angle = i * 0.13;
            var v = AiStrokeLibrary.EvaluateWaveform(p, angle);
            Assert.InRange(v, 0.0, 1.0);
        }
    }

    [Fact]
    public void PlayStroke_TransitionsSmoothly_AndScalesIntensityAndDepth()
    {
        var host = new FakeAiControlHost();
        using var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);

        var res = orch.PlayStroke(new AiPlayStrokeRequest
        {
            Stroke = "down-forward",
            Bpm = 60,
            Intensity = 0.4,
            Depth = 0.1,
            TransitionSeconds = 1.0,
            Vibrate = 0.3,
            Twist = new AiTwistOptions { Enabled = true, From = 0.2, To = 0.8 },
        });

        Assert.True(res.Ok);
        Assert.Equal(1, host.StopConflictingCount);

        // 推进 3 秒（150 帧 @ 50Hz），验证过渡后所有值都在有效范围且受 intensity=0.4 + depth=0.1 约束
        var minL0 = 1.0;
        var maxL0 = 0.0;
        for (var i = 0; i < 150; i++)
        {
            orch.Step(0.02);
            var frame = host.Frames[^1];
            Assert.InRange(frame["L0"], 0.0, 1.0);
            Assert.InRange(frame["R0"], 0.0, 1.0);
            Assert.InRange(frame["V0"], 0.0, 0.31);

            if (i >= 60) // 过渡结束后
            {
                Assert.InRange(frame["V0"], 0.29, 0.31);
                minL0 = Math.Min(minL0, frame["L0"]);
                maxL0 = Math.Max(maxL0, frame["L0"]);
            }
        }

        // down-forward L0 为 [0,1]，midpoint=0.5，intensity=0.4 → 振幅 ±0.2，depth=+0.1 → [0.4, 0.8]
        Assert.InRange(minL0, 0.38, 0.43);
        Assert.InRange(maxL0, 0.77, 0.82);
    }

    [Fact]
    public void PlayWave_SupportsCustomMultiAxisWaveforms()
    {
        var host = new FakeAiControlHost();
        using var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);

        var res = orch.PlayWave(new AiPlayWaveRequest
        {
            Name = "自定义双轴",
            Bpm = 60,
            Intensity = 1.0,
            TransitionSeconds = 0,
            Axes =
            [
                new AiWaveAxisSpec { Axis = "L0", Waveform = "sine", Min = 0.2, Max = 0.8 },
                new AiWaveAxisSpec { Axis = "R0", Waveform = "triangle", Min = 0.1, Max = 0.9, Phase = 1 },
            ],
        });

        Assert.True(res.Ok);
        for (var i = 0; i < 60; i++)
            orch.Step(0.02);

        var l0Values = host.Frames.Select(f => f["L0"]).ToList();
        var r0Values = host.Frames.Select(f => f["R0"]).ToList();
        Assert.True(l0Values.Max() - l0Values.Min() > 0.5);
        Assert.True(r0Values.Max() - r0Values.Min() > 0.7);
    }

    [Fact]
    public void RunRoutine_RampsBpmAndIntensity_AdvancesStages_AndReleasesOnFinish()
    {
        var host = new FakeAiControlHost();
        using var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);

        var res = orch.RunRoutine(new AiRunRoutineRequest
        {
            Name = "两段测试",
            Loop = false,
            Stages =
            [
                new AiRoutineStage
                {
                    Name = "爬坡",
                    Stroke = "down-forward",
                    BpmStart = 30,
                    BpmEnd = 90,
                    IntensityStart = 0.3,
                    IntensityEnd = 0.9,
                    DurationSeconds = 2.0,
                    TransitionSeconds = 0,
                },
                new AiRoutineStage
                {
                    Name = "休息",
                    Mode = "rest",
                    DurationSeconds = 1.0,
                },
            ],
        });

        Assert.True(res.Ok);

        // 推进 1.5 秒：应仍在第 1 阶段，且 BPM 与强度已显著上升
        for (var i = 0; i < 75; i++)
            orch.Step(0.02);

        var mid = orch.GetStateSnapshot();
        Assert.True(mid.Active);
        Assert.Equal(1, mid.StageIndex);
        Assert.True(mid.Bpm > 60);
        Assert.True(mid.Intensity > 0.6);

        // 再推进 0.8 秒：进入第 2 阶段（rest），应释放实时覆盖
        for (var i = 0; i < 40; i++)
            orch.Step(0.02);

        var restState = orch.GetStateSnapshot();
        Assert.True(restState.Active);
        Assert.Equal(2, restState.StageIndex);
        Assert.False(host.OwnsLiveOverride);

        // 再推进 1.2 秒：编排自然结束回到待机
        for (var i = 0; i < 60; i++)
            orch.Step(0.02);

        var done = orch.GetStateSnapshot();
        Assert.False(done.Active);
        Assert.Equal("idle", done.Mode);
    }

    [Fact]
    public void RunRoutine_LoopWrapsBackToFirstStage()
    {
        var host = new FakeAiControlHost();
        using var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);

        orch.RunRoutine(new AiRunRoutineRequest
        {
            Loop = true,
            Stages =
            [
                new AiRoutineStage { Name = "S1", Stroke = "orbit-tease", Bpm = 40, DurationSeconds = 1.0, TransitionSeconds = 0 },
                new AiRoutineStage { Name = "S2", Stroke = "orbit-grind", Bpm = 50, DurationSeconds = 1.0, TransitionSeconds = 0 },
            ],
        });

        for (var i = 0; i < 120; i++) // 2.4 秒 > 两段总长 2.0 秒
            orch.Step(0.02);

        var state = orch.GetStateSnapshot();
        Assert.True(state.Active);
        Assert.Equal(1, state.StageIndex);
        Assert.Equal("S1", state.StageName);
    }

    [Fact]
    public void AdjustMotion_ModifiesParametersAndSkipsStage()
    {
        var host = new FakeAiControlHost();
        using var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);

        orch.RunRoutine(new AiRunRoutineRequest
        {
            Stages =
            [
                new AiRoutineStage { Name = "一", Stroke = "orbit-tease", Bpm = 40, Intensity = 0.5, DurationSeconds = 10 },
                new AiRoutineStage { Name = "二", Stroke = "down-forward", Bpm = 60, Intensity = 0.8, DurationSeconds = 10 },
            ],
        });

        var adj = orch.AdjustMotion(new AiAdjustMotionRequest { BpmMultiplier = 1.5, IntensityDelta = 0.2 });
        Assert.True(adj.Ok);

        for (var i = 0; i < 60; i++)
            orch.Step(0.02);

        var afterAdj = orch.GetStateSnapshot();
        Assert.InRange(afterAdj.Bpm, 58, 62);
        Assert.InRange(afterAdj.Intensity, 0.68, 0.72);

        var skip = orch.AdjustMotion(new AiAdjustMotionRequest { SkipToNextStage = true });
        Assert.True(skip.Ok);
        Assert.Equal(2, orch.GetStateSnapshot().StageIndex);
    }

    [Fact]
    public void SetAxisPose_InterpolatesAndCompletesAfterHold()
    {
        var host = new FakeAiControlHost();
        using var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);

        var res = orch.SetAxisPose(new AiAxisPoseRequest
        {
            Axes = new Dictionary<string, double> { ["L0"] = 0.9 },
            DurationSeconds = 0.5,
            HoldSeconds = 0.5,
        });
        Assert.True(res.Ok);

        for (var i = 0; i < 30; i++) // 0.6s：已到位并处于保持中
            orch.Step(0.02);

        Assert.InRange(host.CurrentAxes["L0"], 0.89, 0.91);
        Assert.True(orch.GetStateSnapshot().Active);

        for (var i = 0; i < 30; i++) // 总计 1.2s > 0.5+0.5，自动结束
            orch.Step(0.02);

        Assert.False(orch.GetStateSnapshot().Active);
        Assert.False(host.OwnsLiveOverride);
    }

    [Fact]
    public void PauseResume_FreezesClockAndAxisOutput()
    {
        var host = new FakeAiControlHost();
        using var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);

        orch.PlayStroke(new AiPlayStrokeRequest { Stroke = "down-forward", Bpm = 60, DurationSeconds = 5, TransitionSeconds = 0 });
        for (var i = 0; i < 20; i++)
            orch.Step(0.02);

        var beforePause = orch.GetStateSnapshot();
        var l0AtPause = host.CurrentAxes["L0"];

        Assert.True(orch.SetPaused(true).Ok);
        for (var i = 0; i < 50; i++)
            orch.Step(0.02);

        var whilePaused = orch.GetStateSnapshot();
        Assert.True(whilePaused.Paused);
        Assert.Equal(beforePause.StageElapsedSeconds, whilePaused.StageElapsedSeconds);
        Assert.Equal(l0AtPause, host.CurrentAxes["L0"], 4);

        Assert.True(orch.SetPaused(false).Ok);
        for (var i = 0; i < 20; i++)
            orch.Step(0.02);

        Assert.True(orch.GetStateSnapshot().StageElapsedSeconds > beforePause.StageElapsedSeconds);
    }

    [Fact]
    public void UserPlaybackStarted_AndExternalTakeover_YieldControlCleanly()
    {
        var host = new FakeAiControlHost();
        using var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);

        orch.PlayStroke(new AiPlayStrokeRequest { Stroke = "orbit-tease", Bpm = 40 });
        Assert.True(orch.GetStateSnapshot().Active);

        // 1. 用户手动播视频 → 自动停止并释放
        host.TriggerUserPlaybackStarted();
        Assert.False(orch.GetStateSnapshot().Active);
        Assert.False(host.OwnsLiveOverride);

        // 2. 其他覆盖源（例如手动点 ScriptPreset）接管 → 下一次 Step 立刻体面退出，且不再调用 ReleaseLiveValues 破坏对方
        orch.PlayStroke(new AiPlayStrokeRequest { Stroke = "orbit-grind", Bpm = 40 });
        var releaseBefore = host.ReleaseCount;
        host.OwnsLiveOverride = false;
        orch.Step(0.02);

        Assert.False(orch.GetStateSnapshot().Active);
        Assert.Equal(releaseBefore, host.ReleaseCount);
    }

    [Fact]
    public void PlayPreset_AndControlAyvaRandom_DelegateCorrectly()
    {
        var host = new FakeAiControlHost();
        using var orch = new AiMotionOrchestrator(host, startBackgroundLoop: false);

        orch.PlayStroke(new AiPlayStrokeRequest { Stroke = "orbit-tease" });
        var presetRes = orch.PlayPreset("测试预设A", null);
        Assert.True(presetRes.Ok);
        Assert.Equal("preset", orch.GetStateSnapshot().Mode);
        Assert.Contains("测试预设A", host.PlayedPresets);
        Assert.False(host.OwnsLiveOverride);

        var ayvaRes = orch.ControlAyvaRandom("start");
        Assert.True(ayvaRes.Ok);
        Assert.Equal("ayva_random", orch.GetStateSnapshot().Mode);
        Assert.Contains("start", host.AyvaActions);

        var stopRes = orch.Stop();
        Assert.True(stopRes.Ok);
        Assert.False(orch.GetStateSnapshot().Active);
    }
}
