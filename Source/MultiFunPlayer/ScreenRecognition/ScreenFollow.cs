using Newtonsoft.Json;

namespace MultiFunPlayer.ScreenRecognition;

// A packet represents an actual capture. Repainting the preview never extends its lifetime.
internal sealed record MotionPacket(long Track, long Captured, Dictionary<string, double[]> Points,
                                    string Quality = "direct", double Size = 0, double[] Pelvis = null)
{
    private sealed record Data(long Id, long Age, Dictionary<string, double[]> Points, string Quality, double Size, double[] Pelvis);

    public static MotionPacket Decode(string json, long now)
    {
        var data = JsonConvert.DeserializeObject<Data>(json);
        if (data?.Id <= 0 || data?.Points == null || data.Age is < 0 or > 1000)
            return new MotionPacket(0, now, null);
        return new MotionPacket(data.Id, now - data.Age, data.Points, data.Quality ?? "direct", data.Size, data.Pelvis);
    }

    public bool TryPosition(string part, string reference, out double x, out double y)
    {
        x = y = 0;
        bool Read(string name, out double[] p)
        {
            p = null;
            return Points != null && Points.TryGetValue(name, out p) && p is { Length: 2 }
                && double.IsFinite(p[0]) && double.IsFinite(p[1]);
        }
        if (!Read(part, out var target)) return false;
        x = target[0];
        y = target[1];
        if (reference == "screen") return true;
        if (reference == part || !Read(reference, out var anchor)) return false;
        x -= anchor[0];
        y -= anchor[1];
        return double.IsFinite(x) && double.IsFinite(y);
    }
}

internal sealed class FollowOptions
{
    public string Mode { get; set; } = "body";
    [JsonIgnore] public bool Pair => Mode is "distance" or "vector";
    [JsonIgnore] public bool Duo => Mode == "duo";
    [JsonIgnore] public bool Six => Mode == "pelvis6";
    [JsonIgnore] public bool Skeleton => Six || Mode == "skeleton";
    [JsonIgnore] public string TargetKey => Six ? "sk_pelvis" : Skeleton ? Joint : Duo ? "hip_a" : Pair ? "mouth" : Part;
    [JsonIgnore] public string AnchorKey => Six ? "screen" : Skeleton ? JointReference : Duo ? "hip_b" : Pair ? "penis" : Reference;
    public static readonly string[] AxisNames = ["L0", "L1", "L2", "R0", "R1", "R2"];
    public int SixEnabled { get; set; } = 63;
    public int SixReverse { get; set; }
    private static bool Selected(int flags, string key)
    {
        int i = Array.IndexOf(AxisNames, key);
        return i >= 0 && (flags & (1 << i)) != 0;
    }
    public bool Enabled(string key) => Six ? Selected(SixEnabled, key) :
        (key == "L0" && Vertical) || (key == "L2" && Horizontal);
    public bool Reversed(string key) => Six ? Selected(SixReverse, key) :
        (key == "L0" && ReverseY) || (key == "L2" && ReverseX);
    public string Joint { get; set; } = "sk_pelvis";
    public string JointReference { get; set; } = "screen";
    public bool AutoScale { get; set; } = true;
    public string Part { get; set; } = "pelvis";
    public string Reference { get; set; } = "screen";
    public bool Vertical { get; set; } = true;
    public bool Horizontal { get; set; }
    public bool ReverseY { get; set; }
    public bool ReverseX { get; set; }
    public int Pixels { get; set; } = 100;
    public const double MinMultiplier = .5, MaxMultiplier = 3, MultiplierStep = .05;
    private double _strokeMultiplier = 1;
    public double StrokeMultiplier
    {
        get => _strokeMultiplier;
        set => _strokeMultiplier = double.IsFinite(value)
            ? Math.Round(Math.Clamp(value, MinMultiplier, MaxMultiplier) * 20) / 20 : 1;
    }

    // One reference displacement at 1x traverses half the axis. Apply gain
    // before clipping to the available travel from the captured neutral.
    public double StrokeOffset(string key, double delta, double deadZone, double span, double origin, double fade = 1)
    {
        if (!Enabled(key) || span <= deadZone || Math.Abs(delta) <= deadZone) return 0;
        double motion = (Math.Abs(delta) - deadZone) / (span - deadZone);
        double offset = Math.CopySign(.5 * motion * StrokeMultiplier * fade, delta);
        return Math.Clamp(Reversed(key) ? -offset : offset, -origin, 1 - origin);
    }
}

// Only selected axes have a value. Check freshness again in the high-frequency
// output loop so a blocked WPF dispatcher cannot keep driving to an old position.
internal sealed record FollowFrame(long Captured, double? L0, double? L2,
    double? L1 = null, double? R0 = null, double? R1 = null, double? R2 = null)
{
    public double? Target(string axis, long now) => now - Captured is >= 0 and <= 120
        ? axis switch { "L0" => L0, "L1" => L1, "L2" => L2,
                        "R0" => R0, "R1" => R1, "R2" => R2, _ => null } : null;

    public static double Approach(double current, double target, double seconds)
    {
        // No catch-up jump after a stall, even if the axis has no configured limit.
        var step = .60 * Math.Clamp(seconds, 0, .025);
        return Math.Clamp(current + Math.Clamp(target - current, -step, step), 0, 1);
    }
}

// The two image coordinates use the regular skeleton filter. The other four
// inputs are a projected scale and three angles, each with its own noise floor.
internal sealed class PelvisMotion
{
    private static readonly string[] Keys = ["L1", "R0", "R1", "R2"];
    private static readonly double[] DeadZone = [.025, 3, 2, 3];
    private static readonly double[] FullSpan = [.20, 35, 18, 25];
    private readonly double[] _last = new double[4], _travel = new double[4],
        _filtered = new double[4], _offset = new double[4], _origin = new double[4];

    public static bool Valid(double[] pose) => pose is { Length: 4 } && pose.All(double.IsFinite)
        && pose[0] is > 10 and < 100000 && Math.Abs(pose[1]) <= 180
        && Math.Abs(pose[2]) <= 90 && Math.Abs(pose[3]) <= 180;

    private double Delta(int i, double value) => i == 0 ? Math.Log(value/_last[i])
        : Math.IEEERemainder(value-_last[i], 360);

    public bool Jump(double[] pose)
    {
        for (int i = 0; i < Keys.Length; i++)
            if (Math.Abs(Delta(i, pose[i])) > (i == 0 ? .35 : 65)) return true;
        return false;
    }

    public void Center(Func<string, double> current = null)
    {
        Array.Clear(_travel);
        Array.Clear(_filtered);
        Array.Clear(_offset);
        if (current == null) return;
        for (int i = 0; i < Keys.Length; i++)
        {
            double value = current(Keys[i]);
            _origin[i] = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : .5;
        }
    }

    public void Update(double[] pose, bool calibrating, double dt, FollowOptions options)
    {
        for (int i = 0; i < Keys.Length; i++)
        {
            if (!calibrating)
            {
                // Accumulating shortest increments keeps a turn through +/-180 continuous.
                _travel[i] += Delta(i, pose[i]);
                var alpha = 1 - Math.Exp(-dt / (i == 0 ? 120 : 72));
                _filtered[i] += alpha * (_travel[i] - _filtered[i]);
                _offset[i] = options.StrokeOffset(Keys[i], _filtered[i], DeadZone[i], FullSpan[i], _origin[i]);
            }
            _last[i] = pose[i];
        }
    }

    public double Offset(string key)
    {
        int i = Array.IndexOf(Keys, key);
        return i >= 0 ? _offset[i] : 0;
    }
    public double? Target(string key, FollowOptions options)
    {
        int i = Array.IndexOf(Keys, key);
        return options.Enabled(key) && i >= 0 ? Math.Clamp(_origin[i]+_offset[i], 0, 1) : null;
    }
}

internal sealed class FollowMapper
{
    public const int LostMs = 220;
    private const int AnchorMs = 1500;
    private const int AnchorGraceMs = 320;
    private long _track, _last, _lastDirect, _lastEvidence, _lastAnchor;
    private int _samples;
    private double _x, _y, _x0, _y0, _base0, _base2, _filteredX, _filteredY;
    public bool Armed { get; private set; }
    public bool Estimated { get; private set; }
    public bool Anchored => Estimated && _lastAnchor != 0 && _lastAnchor == _last;
    private long _armedAt;
    private bool _duo, _skeleton, _six;
    private readonly PelvisMotion _pelvis = new();
    private readonly double[] _sizes = new double[3];
    public double SkeletonPixels { get; private set; }
    public DuoCalibration Calibration { get; } = new();
    public bool Ready => _samples >= 3 && Visible && !Estimated && (!_duo || Calibration.Calibrated);
    public bool Visible { get; private set; }
    public string StopReason { get; private set; }
    public double Offset0 { get; private set; }
    public double Offset2 { get; private set; }
    public double Offset(string key) => key switch
    {
        "L0" => Offset0, "L2" => Offset2, _ => _six ? _pelvis.Offset(key) : 0
    };
    public FollowFrame Frame { get; private set; }

    public void Reset(string reason = null)
    {
        Armed = Visible = Estimated = false;
        Frame = null;
        StopReason = reason;
        _samples = 0;
        SkeletonPixels = 0;
        _pelvis.Center();
        Calibration.Reset();
        _track = _last = _lastDirect = _lastEvidence = _lastAnchor = 0;
        Offset0 = Offset2 = 0;
    }

    public bool Arm(long now, double current0, double current2, Func<string, double> current = null)
    {
        if (Armed || !Ready || now - _last is < 0 or > 120) return false;
        Armed = true;
        _armedAt = now;
        StopReason = null;
        _base0 = double.IsFinite(current0) ? Math.Clamp(current0, 0, 1) : .5;
        _base2 = double.IsFinite(current2) ? Math.Clamp(current2, 0, 1) : .5;
        if (!_duo) Center(current);
        else Offset0 = Offset2 = 0;
        return true;
    }

    public void Center(Func<string, double> current = null)
    {
        _x0 = _filteredX = _x;
        _y0 = _filteredY = _y;
        if (_six) _pelvis.Center(current ?? (_ => .5));
        Offset0 = Offset2 = 0;
        Frame = null;
    }

    public void Update(MotionPacket sample, FollowOptions options, long now)
    {
        if (_duo != options.Duo || _skeleton != options.Skeleton || _six != options.Six)
        {
            Reset();
            _duo = options.Duo;
            _skeleton = options.Skeleton;
            _six = options.Six;
        }
        // Compare capture timestamps, as in PairLock. Inference time is not
        // an extra interval of occlusion. While the next capture is in flight
        // retain only the identity until even the oldest usable frame is late.
        // Output freshness, absence of evidence and the hard cap use wall time.
        long observedAt = Math.Max(now-120, sample?.Captured ?? now-120);
        int lifetime = options.Pair && _lastAnchor > _lastDirect && observedAt-_lastAnchor <= AnchorGraceMs ? AnchorMs : 650;
        if (_samples > 0 && (now - _lastEvidence > LostMs || now - _lastDirect > lifetime ||
            (sample != null && sample.Track != _track)))
            Reset(Armed ? "目标丢失，已停止跟随" : StopReason);
        if (sample == null)
        {
            if (now - _last > 120) { Visible = false; Frame = null; }
            return;
        }
        bool flow = sample.Quality == "flow";
        bool anchor = sample.Quality == "anchor";
        bool held = sample.Quality == "hold";
        bool fresh = now - sample.Captured is >= 0 and <= 120;
        bool continuing = options.Pair && _samples >= 3 && fresh && sample.Track == _track
            && sample.Captured > _lastEvidence && sample.Captured - _lastDirect <= lifetime;
        if (held && continuing) _lastEvidence = sample.Captured;
        bool invalidSkeleton = _skeleton && (sample.Quality != "skeleton" || sample.Track <= 0 ||
            !double.IsFinite(sample.Size) || sample.Size is < 24 or > 100000 ||
            (_six && !PelvisMotion.Valid(sample.Pelvis)));
        if (!fresh || held || (anchor && !continuing) || (_duo && sample.Quality != "duo") ||
            invalidSkeleton ||
            (flow && (!continuing || sample.Captured - _lastDirect > 450)) ||
            !sample.TryPosition(options.TargetKey, options.AnchorKey, out var x, out var y))
        {
            Visible = Estimated = false;
            Frame = null;
            if (!Armed && !continuing && !_duo) _samples = 0;
            return;
        }
        // A closer pair increases L0 by default, regardless of the camera angle.
        // L2 always measures the signed horizontal displacement of the mouth.
        if (options.Mode == "distance") y = Math.Sqrt(x*x + y*y);
        if (!double.IsFinite(y) || Math.Abs(y) > 1_000_000 || Math.Abs(x) > 1_000_000)
        {
            Reset("坐标异常，已停止跟随");
            return;
        }
        if (_samples > 0 && sample.Captured <= _last) return;
        double pixels = Math.Clamp(options.Pixels, 30, 300);
        double size = 0;
        if (_duo)
        {
            if (!sample.TryPosition("shoulder_a", "hip_a", out var ax, out var ay) ||
                !sample.TryPosition("shoulder_b", "hip_b", out var bx, out var by) ||
                (size = .5*(Math.Sqrt(ax*ax+ay*ay)+Math.Sqrt(bx*bx+by*by))) > 100000 ||
                x*x+y*y < 49)
            {
                Reset("双人定位无效，已停止跟随");
                return;
            }
        }
        var jump = _skeleton ? Math.Max(56, sample.Size * (options.TargetKey.Contains("wrist") ? 1.65 : .90))
                             : _duo ? Math.Max(40, size*.65) : Math.Max(120, pixels * 1.6);
        if (_samples > 0 && (Math.Max(Math.Abs(x - _x), Math.Abs(y - _y)) > jump ||
                             (_six && _pelvis.Jump(sample.Pelvis))))
        {
            Reset(Armed ? "位置突变，已停止跟随" : StopReason);
            if (anchor || flow) return;
        }
        var dt = Math.Min(80, sample.Captured - _last);
        (_x, _y, _last, _track) = (x, y, sample.Captured, sample.Track);
        Estimated = flow || anchor;
        _lastEvidence = _last;
        if (anchor) _lastAnchor = _last;
        if (!Estimated) _lastDirect = _last;
        Visible = true;
        if (++_samples == 1) Center();
        double tau = anchor ? 58 : flow ? 85 : _duo ? 34 : 48;
        if (_skeleton)
        {
            if (_six) _pelvis.Update(sample.Pelvis, _samples <= 3, dt, options);
            // Lock the scale after three reliable measurements. Breathing,
            // foreshortening or changes of posture cannot modulate the gain.
            if (_samples <= _sizes.Length)
            {
                _sizes[_samples-1] = sample.Size;
                if (_samples == _sizes.Length)
                {
                    Array.Sort(_sizes);
                    var factor = options.TargetKey.Contains("wrist") || options.TargetKey.Contains("ankle") ? .8 : .45;
                    SkeletonPixels = Math.Clamp(Math.Round(_sizes[1]*factor), 30, 300);
                }
            }
            if (!Ready)
            {
                Frame = null;
                Offset0 = Offset2 = 0;
                return;
            }
            if (_samples == 3) Center();
            if (options.AutoScale) pixels = SkeletonPixels;
            // Stronger filtering near rest, shorter response on deliberate moves.
            double delta = Math.Max(Math.Abs(x-_filteredX), Math.Abs(y-_filteredY));
            tau = 68 - 48*Math.Clamp((delta-3)/Math.Max(8, .20*pixels), 0, 1);
        }
        var alpha = 1 - Math.Exp(-dt / tau);
        _filteredX += (x - _filteredX) * alpha;
        _filteredY += (y - _filteredY) * alpha;
        double fade = 1;
        double main = _y0 - _filteredY, side = _filteredX - _x0;
        if (_duo)
        {
            Calibration.Add(_last, _filteredX, _filteredY, size);
            if (!Calibration.Calibrated) return;
            (main, side) = Calibration.Project(_filteredX, _filteredY);
            pixels = Calibration.HalfSpan;
            // Keep the learned midpoint across arming and fade in from the
            // actual current axes, even if armed at the end of a stroke.
            if (Armed) fade = Math.Clamp((_last-_armedAt)/350.0, 0, 1);
        }
        Offset0 = options.StrokeOffset("L0", main, 3, pixels, Armed ? _base0 : .5, fade);
        Offset2 = options.StrokeOffset("L2", side, 3, pixels, Armed ? _base2 : .5, fade);
        if (Armed)
            Frame = new FollowFrame(_last, options.Enabled("L0") ? Math.Clamp(_base0 + Offset0, 0, 1) : null,
                                   options.Enabled("L2") ? Math.Clamp(_base2 + Offset2, 0, 1) : null,
                                   L1: _pelvis.Target("L1", options), R0: _pelvis.Target("R0", options),
                                   R1: _pelvis.Target("R1", options), R2: _pelvis.Target("R2", options));
    }
}
