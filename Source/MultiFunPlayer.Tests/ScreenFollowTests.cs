using MultiFunPlayer.ScreenRecognition;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MultiFunPlayer.Tests;

public sealed class ScreenFollowTests
{
    private static MotionPacket Pelvis(long t, string moved = null, double? yaw = null) =>
        Bones(t, moved == "L2" ? 16.8 : 0, moved == "L0" ? -16.8 : 0) with
        {
            Pelvis = [moved == "L1" ? 200 * Math.Exp(.06) : 200, yaw ?? (moved == "R0" ? 9.4 : 0),
                      moved == "R1" ? 5.2 : 0, moved == "R2" ? 7.4 : 0]
        };

    [Theory]
    [InlineData("L0")]
    [InlineData("L1")]
    [InlineData("L2")]
    [InlineData("R0")]
    [InlineData("R1")]
    [InlineData("R2")]
    public void PelvisIndependentAxesUseCurrentValuesAndIndividualSwitches(string key)
    {
        int bit = 1 << Array.IndexOf(FollowOptions.AxisNames, key);
        double Current(string name) => .31 + .05 * Array.IndexOf(FollowOptions.AxisNames, name);
        foreach (var direction in new[] { 1, -1, 0 })
        {
            var options = new FollowOptions { Mode = "pelvis6", Joint = "sk_left_wrist",
                JointReference = "sk_shoulders", Vertical = false, SixReverse = direction == -1 ? bit : 0,
                SixEnabled = direction == 0 ? 63 ^ bit : 63 };
            var m = new FollowMapper();
            for (long t=1000; t<=1100; t+=50) m.Update(Pelvis(t), options, t);
            Assert.True(m.Arm(1100, Current("L0"), Current("L2"), Current));
            for (long t=1150; t<=2000; t+=50) m.Update(Pelvis(t, key), options, t);
            foreach (var name in FollowOptions.AxisNames)
            {
                var target = m.Frame.Target(name, 2000);
                if (name == key && direction == 0) Assert.Null(target);
                else Assert.Equal(Current(name) + (name == key ? direction*.1 : 0), target.Value, 3);
                Assert.Null(m.Frame.Target(name, 2121));
            }
        }
    }

    [Fact]
    public void MultiplierIgnoresLegacyRangeAndPersistsIndependently()
    {
        var cfg = JsonConvert.DeserializeObject<FollowOptions>("""{"Mode":"pelvis6","Range":2}""");
        Assert.Equal(1, cfg.StrokeMultiplier);
        Assert.Equal(.5, cfg.StrokeOffset("L0", 100, 3, 100, .5));
        cfg.StrokeMultiplier = 1.75;
        var saved = JObject.FromObject(cfg);
        Assert.Null(saved["Range"]);
        Assert.Equal(1.75, saved.ToObject<FollowOptions>().StrokeMultiplier);
        cfg.StrokeMultiplier = 10;
        Assert.Equal(3, cfg.StrokeMultiplier);
        cfg.StrokeMultiplier = -1;
        Assert.Equal(.5, cfg.StrokeMultiplier);
        cfg.StrokeMultiplier = double.NaN;
        Assert.Equal(1, cfg.StrokeMultiplier);
    }

    [Fact]
    public void GainChangesAllSixAxesWhileArmedAndRespectsTravelAndNeutral()
    {
        var cfg = new FollowOptions { Mode = "pelvis6" };
        var m = new FollowMapper();
        for (long t=1000; t<=1100; t+=50) m.Update(Pelvis(t), cfg, t);
        Assert.True(m.Arm(1100, .48, .52, _ => .5));
        long now = 1100;
        void Feed(double sign)
        {
            now += 50;
            m.Update(Bones(now, sign*16.8, -sign*16.8) with
                { Pelvis = [200*Math.Exp(sign*.06), sign*9.4, sign*5.2, sign*7.4] }, cfg, now);
        }
        foreach (double sign in new[] { 1.0, -1.0 })
        {
            for (int i=0;i<45;i++) Feed(sign);
            foreach (double gain in new[] { .5, 1, 1.25, 1.5, 2, 2.5, 3, .85 })
            {
                cfg.StrokeMultiplier = gain;
                Feed(sign);
                Assert.True(m.Armed);
                foreach (string key in FollowOptions.AxisNames)
                {
                    double neutral = key == "L0" ? .48 : key == "L2" ? .52 : .5;
                    Assert.Equal(neutral + sign*.1*gain, m.Frame.Target(key, now).Value, 6);
                    Assert.Equal(sign*.1*gain, m.Offset(key), 6);
                }
            }
        }
    }

    [Theory]
    [InlineData("body")]
    [InlineData("skeleton")]
    [InlineData("duo")]
    [InlineData("vector")]
    [InlineData("distance")]
    [InlineData("pelvis6")]
    public void GainIsClippedOnlyAtAxisEndpoints(string mode)
    {
        var cfg = new FollowOptions { Mode = mode, StrokeMultiplier = 1 };
        Assert.Equal(.5, cfg.StrokeOffset("L0", 100, 3, 100, .2), 6);
        Assert.Equal(.75, cfg.StrokeOffset("L0", 148.5, 3, 100, .2), 6);
        cfg.StrokeMultiplier = 3;
        Assert.Equal(.8, cfg.StrokeOffset("L0", 100, 3, 100, .2), 6);
        Assert.Equal(-.2, cfg.StrokeOffset("L0", -100, 3, 100, .2), 6);
        Assert.Equal(0, cfg.StrokeOffset("L0", 2.8, 3, 100, .2));
    }

    [Fact]
    public void PelvisSixRequiresFreshCompletePoseAndStopsOnLossOrSwap()
    {
        var m = new FollowMapper();
        var opt = new FollowOptions { Mode = "pelvis6" };
        var raw = MotionPacket.Decode("""{"id":23,"age":12,"quality":"skeleton","points":{"sk_pelvis":[0,0]},"size":160,"pelvis":[200,0,0,0]}""", 1012);
        Assert.Equal(200, raw.Pelvis[0]);
        foreach (var pose in new double[][] { null, [200, 1], [0, 1, 0, 0], [200, double.NaN, 0, 0] })
        {
            m.Update(raw with { Pelvis = pose }, opt, 1012);
            Assert.False(m.Visible || m.Ready);
        }
        for (long t=1000; t<=1100; t+=50) m.Update(Pelvis(t), opt, t);
        Assert.True(m.Arm(1100, .5, .5));
        m.Update(Pelvis(1140, "R1"), opt, 1140);
        Assert.NotNull(m.Frame);
        m.Update(Bones(1180, 4, 7), opt, 1180);
        Assert.Null(m.Frame);
        Assert.False(m.Visible);
        m.Update(null, opt, 1370);
        Assert.False(m.Armed);
        for (long t=1400; t<=1500; t+=50) m.Update(Pelvis(t), opt, t);
        Assert.False(m.Armed);
        Assert.True(m.Arm(1500, .5, .5));
        m.Update(Pelvis(1530, yaw: 160), opt, 1530);
        Assert.False(m.Armed);
        Assert.Null(m.Frame);
    }

    [Fact]
    public void PelvisTurnThroughAngleBoundaryAndSwitchToSimpleSkeleton()
    {
        var m = new FollowMapper();
        var opt = new FollowOptions { Mode = "pelvis6" };
        for (long t=1000; t<=1100; t+=50) m.Update(Pelvis(t, yaw: 175), opt, t);
        Assert.True(m.Arm(1100, .5, .5));
        for (long t=1150; t<=1500; t+=50) m.Update(Pelvis(t, yaw: -175), opt, t);
        Assert.InRange(m.Frame.R0.Value, .608, .61);
        opt.Mode = "skeleton";
        m.Update(Pelvis(1540), opt, 1540);
        Assert.False(m.Armed || m.Ready);
        Assert.Null(m.Frame);
        Assert.Equal(0, m.Offset("R0"));
    }

    private static MotionPacket Bones(long t, double x, double y, double size = 160, double pan = 0) =>
        new(23, t, new() { ["sk_pelvis"] = [x+pan, y+pan], ["sk_shoulders"] = [pan, pan-160],
                           ["sk_left_wrist"] = [pan+x-90, pan+y-35], ["sk_knees"] = [pan, pan+125] },
                           "skeleton", size);

    [Fact]
    public void SkeletonLocksScaleSuppressesJitterAndArmsAtCurrentPosition()
    {
        var cfg = new FollowOptions { Mode = "skeleton" };
        var m = new FollowMapper();
        m.Update(Bones(1000, 0, 0), cfg, 1000);
        m.Update(Bones(1030, 0, 1, 200), cfg, 1030);
        Assert.False(m.Arm(1030, .5, .5));
        m.Update(Bones(1060, 0, 0), cfg, 1060);
        Assert.True(m.Ready && m.Frame == null);
        Assert.Equal(72, m.SkeletonPixels);
        Assert.True(m.Arm(1060, .43, .5));
        for (long t=1090; t<1600; t+=30)
        {
            m.Update(Bones(t, 2, t%60 == 10 ? -2 : 2, 220), cfg, t);
            Assert.Equal(.43, m.Frame.L0.Value, 6);
            Assert.Null(m.Frame.L2);
        }
        m.Update(Bones(1610, 0, -70), cfg, 1610);
        Assert.InRange(m.Frame.L0.Value, .83, .91);
        Assert.Equal(72, m.SkeletonPixels);
    }

    [Theory]
    [InlineData("sk_knees")]
    [InlineData("sk_shoulders")]
    public void BoneReferenceCancelsPanAndTracksBothAxes(string anchor)
    {
        var cfg = new FollowOptions { Mode = "skeleton", JointReference = anchor, Horizontal = true };
        var m = new FollowMapper();
        for (long t=1000; t<=1060; t+=30) m.Update(Bones(t, 150, 305), cfg, t);
        Assert.True(m.Arm(1060, .5, .5));
        m.Update(Bones(1090, 150, 305, pan:75), cfg, 1090);
        Assert.Equal(.5, m.Frame.L0.Value, 6);
        Assert.Equal(.5, m.Frame.L2.Value, 6);
        m.Update(Bones(1140, 210, 250, pan:80), cfg, 1140);
        Assert.True(m.Frame.L0 > .55 && m.Frame.L2 > .55);
    }

    [Fact]
    public void SkeletonLosesSelectedJointWithoutSwitchingToAnother()
    {
        var cfg = new FollowOptions { Mode = "skeleton", Joint = "sk_left_wrist", AutoScale = false, Pixels = 100 };
        var m = new FollowMapper();
        for (long t=1000; t<=1060; t+=30) m.Update(Bones(t, 0, 0), cfg, t);
        Assert.True(m.Arm(1060, .5, .5));
        m.Update(Bones(1100, 0, -50), cfg, 1100);
        Assert.InRange(m.Frame.L0.Value, .69, .72);
        var missing = Bones(1140, 0, -40);
        missing.Points.Remove(cfg.Joint);
        m.Update(missing, cfg, 1140);
        Assert.Null(m.Frame);
        Assert.True(m.Armed);
        m.Update(Bones(1200, 0, -35), cfg, 1200);
        Assert.True(m.Armed && m.Visible);
        m.Update(null, cfg, 1440);
        Assert.False(m.Armed || m.Ready);
        for(long t = 1500; t <= 1600; t+=25) m.Update(Bones(t, 0, 0), cfg, t);
        Assert.True(m.Ready && !m.Armed);
        Assert.Null(m.Frame);
    }

    [Fact]
    public void SkeletonPacketDecodeAndStaleOrWrongModeRejection()
    {
        var cfg = new FollowOptions { Mode = "skeleton" };
        var m = new FollowMapper();
        var p = MotionPacket.Decode("""{"id":23,"age":15,"quality":"skeleton","size":162.5,"points":{"sk_pelvis":[300,280]}}""", 1000);
        Assert.Equal(162.5, p.Size);
        m.Update(p, cfg, 1000);
        m.Update(Bones(1020, 300, 280), cfg, 1020);
        m.Update(Bones(1050, 300, 280), cfg, 1050);
        Assert.True(m.Arm(1050, .5, .5));
        m.Update(Bones(1080, 300, 280) with { Quality = "direct" }, cfg, 1080);
        Assert.Null(m.Frame);
        m.Update(Bones(1090, 300, 280), cfg, 1220);
        Assert.Null(m.Frame);
        m.Update(Bones(1230, 300, 280) with { Track = 45 }, cfg, 1230);
        Assert.False(m.Armed);
    }

    private static MotionPacket Duo(long t, double x, double y, double pan = 0) =>
        new(17, t, new() { ["hip_a"] = [100+x+pan, 300+y-pan], ["hip_b"] = [360+pan, 320-pan],
                          ["shoulder_a"] = [100+x+pan, 180+y-pan], ["shoulder_b"] = [360+pan, 200-pan] }, "duo");

    private static void Wave(FollowMapper m, FollowOptions cfg, long start, long duration,
                             double degrees = 0, double amplitude = 40)
    {
        var angle = degrees*Math.PI/180;
        for (long t = start; t < start+duration; t += 25)
        {
            var d = amplitude*Math.Sin((t-start)*Math.PI/400);
            m.Update(Duo(t, d*Math.Cos(angle), d*Math.Sin(angle), t*.05), cfg, t);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(135)]
    public void DuoFollowsTheMotionAxisInsteadOfScreenY(double angle)
    {
        var cfg = new FollowOptions { Mode = "duo", Horizontal = true, StrokeMultiplier = .5 };
        var m = new FollowMapper();
        Wave(m, cfg, 1000, 3200, angle);
        Assert.True(m.Ready);
        Assert.Null(m.Frame);
        Assert.InRange(Math.Abs(Math.IEEERemainder(m.Calibration.Degrees-angle, 180)), 0, .01);
        Assert.InRange(m.Calibration.HalfSpan, 34, 41);
        Assert.True(m.Arm(4200, .4, .52));
        var values = new List<double>();
        for (long t = 4200; t <= 5800; t += 25)
        {
            var d = 40*Math.Sin((t-4200)*Math.PI/400);
            m.Update(Duo(t, d*Math.Cos(angle*Math.PI/180), d*Math.Sin(angle*Math.PI/180), t*.05), cfg, t);
            var value = m.Frame.L0.Value;
            if (t == 4200) Assert.Equal(.4, value, 6);
            Assert.InRange(value, .10, .70);
            Assert.Equal(.52, m.Frame.L2.Value, 5);
            values.Add(value);
        }
        Assert.InRange(values.Max()-values.Min(), .46, .58);
    }

    [Fact]
    public void SingleRelocalizationDoesNotCalibrateAnIdlePair()
    {
        var cfg = new FollowOptions { Mode = "duo" };
        var m = new FollowMapper();
        for (long t = 1000; t < 3400; t+=25)
        {
            m.Update(Duo(t, (t < 1600 ? 40 : 0)+Math.Cos(t), 0), cfg, t);
            Assert.False(m.Ready || m.Calibration.Calibrated);
            Assert.Equal(0, m.Offset0);
            Assert.Null(m.Frame);
        }
        Wave(m, cfg, 3400, 1600, 90, 27);
        Assert.True(m.Ready);
    }

    [Fact]
    public void DuoDoesNotLearnPanOrJitterAndInvalidatesLostIdentity()
    {
        var cfg = new FollowOptions { Mode = "duo" };
        var m = new FollowMapper();
        for (long t = 1000; t < 3500; t += 25)
            m.Update(Duo(t, Math.Sin(t)*2, Math.Cos(t)*2, t*.25), cfg, t);
        Assert.False(m.Calibration.Calibrated);
        Assert.False(m.Arm(3500, .5, .5));
        Wave(m, cfg, 3500, 1600);
        Assert.True(m.Arm(5100, .5, .5));
        m.Update(new MotionPacket(17, 5100, new(), "hold"), cfg, 5100);
        Assert.Null(m.Frame);
        Assert.True(m.Armed);
        m.Update(Duo(5150, 5, 0), cfg, 5150);
        Assert.True(m.Armed);
        Assert.NotNull(m.Frame);
        m.Update(Duo(5200, 5, 0) with { Track = 19 }, cfg, 5200);
        Assert.False(m.Armed || m.Ready || m.Calibration.Calibrated);
        Assert.Null(m.Frame);
    }

    [Fact]
    public void DuoLearnsNewAxisAndAmplitudeAndIgnoresManualPixelSlider()
    {
        var cfg = new FollowOptions { Mode = "duo", Pixels = 300 };
        var m = new FollowMapper();
        Wave(m, cfg, 1000, 3200, 0, 20);
        Assert.InRange(m.Calibration.HalfSpan, 17, 21);
        Wave(m, cfg, 4200, 4000, 0, 65);
        Assert.InRange(m.Calibration.HalfSpan, 56, 67);
        cfg.Pixels = 30;
        Wave(m, cfg, 8200, 5600, 90, 20);
        Assert.InRange(m.Calibration.HalfSpan, 17, 22);
        Assert.InRange(Math.Abs(Math.IEEERemainder(m.Calibration.Degrees-90, 180)), 0, 1);
        for (long t = 13800; t < 14600; t+=25) m.Update(Duo(t, 0, 20), cfg, t);
        double frozen = m.Offset0;
        for (long t = 14600; t < 18000; t+=25) m.Update(Duo(t, 0, 20), cfg, t);
        Assert.Equal(frozen, m.Offset0, 5);
    }

    [Fact]
    public void DuoPerpendicularComponentInversionStalenessAndRecalibration()
    {
        var cfg = new FollowOptions { Mode = "duo", Horizontal = true, ReverseX = true, ReverseY = true };
        var m = new FollowMapper();
        Wave(m, cfg, 1000, 2400);
        Assert.True(m.Arm(3400, .5, .5));
        Wave(m, cfg, 3400, 800);
        for (long t = 4200; t <= 4300; t += 25) m.Update(Duo(t, 25, 15), cfg, t);
        Assert.True(m.Frame.L2 < .49 && m.Frame.L0 < .47);
        m.Update(null, cfg, 4425);
        Assert.Null(m.Frame);
        m.Update(null, cfg, 4550);
        Assert.False(m.Armed || m.Calibration.Calibrated);
        Wave(m, cfg, 4600, 1800);
        Assert.True(m.Ready && !m.Armed);
        m.Reset();
        Assert.False(m.Ready || m.Calibration.Calibrated);
    }

    [Fact]
    public void OcclusionUsesFreshEvidenceButNeverArmsOrExtendsIndefinitely()
    {
        var cfg = new FollowOptions { Mode = "distance" };
        var m = new FollowMapper();
        for (long t = 1000; t <= 1060; t += 30)
            m.Update(Pair(t, 200, 100, 80, 0) with { Quality = "flow" }, cfg, t);
        Assert.False(m.Arm(1060, .5, .5));
        for (long t = 1100; t <= 1160; t += 30)
            m.Update(Pair(t, 200, 100, 80, 0), cfg, t);
        Assert.True(m.Arm(1160, .5, .5));
        for (long t = 1200; t <= 1550; t += 50)
            m.Update(Pair(t, 200, 100, 45, 0) with { Quality = "flow" }, cfg, t);
        Assert.True(m.Estimated && m.Armed);
        Assert.True(m.Frame.L0 > .52);
        m.Update(Pair(1620, 200, 100, 40, 0) with { Quality = "flow" }, cfg, 1620);
        Assert.Null(m.Frame);
        m.Update(new MotionPacket(7, 1700, new(), "hold"), cfg, 1700);
        Assert.True(m.Armed);
        Assert.Null(m.Frame);
        m.Update(Pair(1815, 200, 100, 45, 0), cfg, 1815);
        Assert.False(m.Armed);
    }

    [Fact]
    public void SamePairCanResumeAfterBriefSupportedHold()
    {
        var cfg = new FollowOptions { Mode = "vector" };
        var m = new FollowMapper();
        for (long t = 1000; t <= 1060; t += 30)
            m.Update(Pair(t, 100, 100, 80, 0), cfg, t);
        Assert.True(m.Arm(1060, .5, .5));
        for (long t = 1100; t <= 1480; t += 40)
        {
            m.Update(new MotionPacket(7, t, new(), "hold"), cfg, t);
            Assert.True(m.Armed);
            Assert.Null(m.Frame);
        }
        m.Update(Pair(1500, 100, 100, 80, -25), cfg, 1500);
        Assert.True(m.Armed && m.Visible && !m.Estimated);
        Assert.True(m.Frame.L0 > .5);
        m.Update(null, cfg, 1750);
        Assert.False(m.Armed);
    }

    [Theory]
    [InlineData("vector")]
    [InlineData("distance")]
    public void VerifiedContextBridgesRepeatedOcclusionWithoutAutoArming(string mode)
    {
        var cfg = new FollowOptions { Mode = mode };
        var m = new FollowMapper();
        void Feed(long t, int gap, string quality)
        {
            var pan = t*.04;
            m.Update(Pair(t, 320+pan, 520+pan, 0, -gap) with { Quality = quality }, cfg, t+35);
        }
        for (long t = 1000; t <= 1200; t += 50) Feed(t, 100, "anchor");
        Assert.False(m.Ready || m.Arm(1240, .5, .5));
        for (long t = 1300; t <= 1400; t += 50) Feed(t, 100, "paired");
        Assert.True(m.Arm(1440, .5, .5));
        for (long start = 1450; start < 5100; start += 1250)
        {
            for (long t = start; t < start+1050; t += 50)
            {
                Feed(t, 55, "anchor");
                Assert.True(m.Armed && m.Anchored && m.Estimated && !m.Ready);
                Assert.NotNull(m.Frame);
                Assert.InRange(m.Frame.L0.Value, .28, .72);
            }
            Assert.True(mode == "vector" ? m.Frame.L0 < .47 : m.Frame.L0 > .53);
            for (long t = start+1050; t < start+1250; t += 50) Feed(t, 100, "paired");
            Assert.True(m.Armed && !m.Estimated && !m.Anchored);
        }
        m.Reset();
        Feed(5200, 100, "anchor");
        Assert.False(m.Armed);
        Assert.Null(m.Frame);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("stale")]
    [InlineData("timeout")]
    [InlineData("identity")]
    public void ContextCannotExtendWithHoldStaleSamplesOrLostIdentity(string end)
    {
        var cfg = new FollowOptions { Mode = "vector" };
        var m = new FollowMapper();
        for (long t = 1000; t <= 1100; t+=50) m.Update(Pair(t, 100, 100, 0, 80), cfg, t);
        Assert.True(m.Arm(1100, .5, .5));
        for (long t = 1150; t <= 2000; t+=50)
            m.Update(Pair(t, 100, 100, 0, 50) with { Quality = "anchor" }, cfg, t);
        Assert.True(m.Anchored && m.Armed);
        if (end == "hold")
        {
            for (long t = 2050; t <= 2350; t+=50)
            {
                m.Update(new MotionPacket(7, t, new(), "hold"), cfg, t);
                Assert.Null(m.Frame);
                if (t <= 2300) Assert.True(m.Armed);
            }
        }
        else if (end == "stale")
        {
            m.Update(Pair(2010, 100, 100, 0, 60) with { Quality = "anchor" }, cfg, 2150);
            Assert.Null(m.Frame);
            m.Update(null, cfg, 2250);
        }
        else if (end == "identity")
            m.Update(Pair(2050, 100, 100, 0, 50) with { Track = 9, Quality = "anchor" }, cfg, 2050);
        else
            for (long t = 2050; t <= 2650; t+=50)
                m.Update(Pair(t, 100, 100, 0, 50) with { Quality = "anchor" }, cfg, t);
        Assert.False(m.Armed || m.Ready);
        Assert.Null(m.Frame);
    }

    [Fact]
    public void ProcessingDelayDoesNotCountTwiceDuringAnchorRecovery()
    {
        var cfg = new FollowOptions { Mode = "vector" };
        var m = new FollowMapper();
        for (long t = 1000; t <= 1100; t+=50) m.Update(Pair(t, 100, 100, 0, 80), cfg, t+58);
        Assert.True(m.Arm(1160, .5, .5));
        for (long t = 1150; t <= 2000; t+=50)
            m.Update(Pair(t, 100, 100, 0, 60) with { Quality = "anchor" }, cfg, t+58);
        m.Update(new MotionPacket(7, 2110, new(), "hold"), cfg, 2168);
        m.Update(null, cfg, 2208);
        Assert.Null(m.Frame);
        Assert.True(m.Armed);
        m.Update(new MotionPacket(7, 2200, new(), "hold"), cfg, 2258);
        Assert.Null(m.Frame);
        m.Update(Pair(2280, 100, 100, 0, 50), cfg, 2338);
        Assert.True(m.Armed && m.Visible && !m.Estimated);
    }

    private static MotionPacket Pair(long t, double x, double y, double dx, double dy) =>
        new(7, t, new() { ["mouth"] = [x+dx, y+dy], ["penis"] = [x, y] });

    [Theory]
    [InlineData("distance")]
    [InlineData("vector")]
    public void PairRejectsCommonPanAndMissingReference(string mode)
    {
        var m = new FollowMapper();
        var cfg = new FollowOptions { Mode = mode, Horizontal = true };
        for (long t = 1000; t <= 1060; t += 30)
            m.Update(Pair(t, -600, 300, 60, 80), cfg, t);
        Assert.True(m.Arm(1060, .5, .5));
        m.Update(Pair(1100, -475, 150, 60, 80), cfg, 1100);
        Assert.Equal(.5, m.Frame.L0.Value, 6);
        Assert.Equal(.5, m.Frame.L2.Value, 6);
        m.Update(new MotionPacket(7, 1150, new() { ["mouth"] = [-430, 230], ["pelvis"] = [-475, 150] }), cfg, 1150);
        Assert.Null(m.Frame);
        m.Update(null, cfg, 1350);
        Assert.False(m.Armed);
    }

    [Fact]
    public void DistanceUsesBothCoordinatesRatherThanScreenHeight()
    {
        var m = new FollowMapper();
        var cfg = new FollowOptions { Mode = "distance" };
        for (long t = 1000; t <= 1060; t += 30)
            m.Update(Pair(t, 800, 300, 100, 0), cfg, t);
        Assert.True(m.Arm(1060, .5, .5));
        m.Update(Pair(1100, 800, 300, 60, 80), cfg, 1100);
        Assert.Equal(.5, m.Frame.L0.Value, 6);
        m.Update(Pair(1160, 800, 300, 20, 0), cfg, 1160);
        Assert.InRange(m.Frame.L0.Value, .77, .79);
        Assert.Null(m.Frame.L2);
        m.Update(Pair(1250, 800, 300, 150, 0), cfg, 1250);
        Assert.InRange(m.Frame.L0.Value, .35, .38);
    }

    [Fact]
    public void VectorTracksRelativeDirectionsAndDisarmsOnPairChange()
    {
        var m = new FollowMapper();
        var cfg = new FollowOptions { Mode = "vector", Horizontal = true };
        for (long t = 1000; t <= 1060; t += 30)
            m.Update(Pair(t, 300, 400, 0, 75), cfg, t);
        Assert.True(m.Arm(1060, .5, .5));
        m.Update(Pair(1100, 320, 410, 50, 15), cfg, 1100);
        Assert.True(m.Frame.L0 > .5 && m.Frame.L2 > .5);
        m.Update(Pair(1150, 320, 410, 40, 25) with { Track = 9 }, cfg, 1150);
        Assert.False(m.Armed);
        Assert.Null(m.Frame);
    }
    private static MotionPacket Sample(long time, double x, double y, int track = 1) =>
        new(track, time, new() { ["pelvis"] = [x, y], ["shoulders"] = [x, y - 90] });

    private static FollowMapper Begin(FollowOptions options)
    {
        var mapper = new FollowMapper();
        for (long time = 1000; time <= 1060; time += 30)
            mapper.Update(Sample(time, -100, 300), options, time);
        Assert.True(mapper.Ready);
        Assert.Null(mapper.Frame);
        Assert.True(mapper.Arm(1060, .4, .5));
        return mapper;
    }

    [Fact]
    public void UpRightClampsAndOtherAxesRemainUnbound()
    {
        var cfg = new FollowOptions { Horizontal = true };
        var m = Begin(cfg);
        m.Update(Sample(1100, -98, 299), cfg, 1100);
        Assert.Equal(.4, m.Frame.L0.Value, 5);
        Assert.Equal(.5, m.Frame.L2.Value, 5);
        for (long time = 1120; time <= 1500; time += 20)
            m.Update(Sample(time, 35, 170), cfg, time);
        Assert.Equal(1, m.Frame.L0.Value, 5);
        Assert.Equal(1, m.Frame.L2.Value, 5);
        Assert.Null(m.Frame.Target("R0", 1500));
        Assert.Null(m.Frame.Target("L1", 1500));
        Assert.Null(m.Frame.Target("L0", 1621));
        Assert.Equal(.515, FollowFrame.Approach(.5, 1, 1), 6);
        Assert.Equal(.494, FollowFrame.Approach(.5, 0, .01), 6);
    }

    [Fact]
    public void InversionAndRelativeMovement()
    {
        var cfg = new FollowOptions { ReverseY = true };
        var m = Begin(cfg);
        m.Update(Sample(1100, -40, 240), cfg, 1100);
        Assert.True(m.Frame.L0 < .4);
        Assert.Null(m.Frame.L2);
        cfg.Reference = "shoulders";
        m = Begin(cfg);
        m.Update(Sample(1100, -40, 240), cfg, 1100);
        Assert.Equal(.4, m.Frame.L0.Value, 5);
    }

    [Fact]
    public void MissingDataAndFrozenFramesDisarmWithoutResuming()
    {
        var cfg = new FollowOptions();
        var m = Begin(cfg);
        m.Update(new MotionPacket(1, 1100, new()), cfg, 1100);
        Assert.Null(m.Frame);
        Assert.True(m.Armed);
        m.Update(null, cfg, 1300);
        Assert.False(m.Armed);
        for (long t = 1320; t < 1600; t += 20)
            m.Update(Sample(t, 340, -223), cfg, t);
        Assert.True(m.Ready);
        Assert.Null(m.Frame);
        Assert.False(m.Armed);
        m = Begin(cfg);
        m.Update(Sample(1060, -100, 300), cfg, 1400);
        Assert.False(m.Armed);
    }

    [Fact]
    public void ReacquisitionAndDiscontinuitiesRequireExplicitRestart()
    {
        var cfg = new FollowOptions();
        foreach (var packet in new[] { Sample(1100, -100, 300, 2), Sample(1100, 800, 300), MotionPacket.Decode("{}",1100) })
        {
            var m = Begin(cfg);
            m.Update(packet, cfg, 1100);
            Assert.False(m.Armed);
            Assert.Null(m.Frame);
        }
    }

    [Fact]
    public void UsesCaptureAgeAndRejectsInvalidMeasurements()
    {
        var p = MotionPacket.Decode("""{"id":2,"age":39,"points":{"left_index":[-9.5,177]}}""", 1000);
        Assert.Equal(961, p.Captured);
        Assert.True(p.TryPosition("left_index", "screen", out var x, out _));
        Assert.Equal(-9.5, x);
        Assert.False(p.TryPosition("genitals", "screen", out _, out _));
        Assert.False(Sample(10, double.NaN, 3).TryPosition("pelvis", "screen", out _, out _));
    }
}
