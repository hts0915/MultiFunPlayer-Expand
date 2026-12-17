namespace MultiFunPlayer.ScreenRecognition;

// All samples are A minus B in desktop pixels. No camera origin or idle time
// is included in the covariance. The simulator and hardware use the same fit.
internal sealed class DuoCalibration
{
    private readonly record struct Point(long T, double X, double Y);
    private readonly List<Point> _history = new(100);
    private double _angle, _midX, _midY;
    public bool Calibrated { get; private set; }
    public double HalfSpan { get; private set; }
    public double Degrees => (_angle * 180 / Math.PI % 360 + 360) % 360;
    private static readonly string[] Directions = ["右", "右下", "下", "左下", "左", "左上", "上", "右上"];
    public string Direction => Directions[(int)((Degrees + 22.5) / 45) % 8];

    public void Reset()
    {
        _history.Clear();
        Calibrated = false;
        HalfSpan = _angle = _midX = _midY = 0;
    }

    public void Add(long t, double x, double y, double size)
    {
        var dt = _history.Count == 0 ? 0 : Math.Clamp(t-_history[^1].T, 0, 80);
        _history.Add(new(t, x, y));
        while (_history[0].T < t - 1600 || _history.Count > 128)
            _history.RemoveAt(0);
        var n = _history.Count;
        if (n < 8 || t-_history[0].T < 260) return;
        double mx = 0, my = 0, recent = 0;
        foreach (var p in _history)
        {
            mx += p.X;
            my += p.Y;
            if (t-p.T < 240)
                recent = Math.Max(recent, Math.Max(Math.Abs(p.X-x), Math.Abs(p.Y-y)));
        }
        // A stopped pair must not generate motion as old extrema age out.
        if (recent < Math.Max(4, .018*size)) return;
        mx /= n;
        my /= n;
        double xx = 0, yy = 0, xy = 0;
        foreach (var p in _history)
        {
            var dx = p.X-mx;
            var dy = p.Y-my;
            xx += dx*dx;
            yy += dy*dy;
            xy += dx*dy;
        }
        var separation = Math.Sqrt((xx-yy)*(xx-yy)+4*xy*xy);
        if (separation < .55*(xx+yy) || xx+yy < n*16) return;
        var axis = .5*Math.Atan2(2*xy, xx-yy);
        // The eigenvector is unsigned. Prefer right/up on acquisition and
        // align the sign with the previous frame while directions rotate.
        if (!Calibrated)
        {
            if (axis > Math.PI/4) axis -= Math.PI;
        }
        // Measure on the new principal axis before limiting its rotation.
        // Otherwise a 90-degree change can project below the noise floor
        // indefinitely, preventing a new direction from ever being learned.
        var u = Math.Cos(axis);
        var v = Math.Sin(axis);
        Span<double> projections = stackalloc double[n];
        for (int i = 0; i < n; i++)
            projections[i] = (_history[i].X-mx)*u+(_history[i].Y-my)*v;
        if (!Calibrated)
        {
            // A single cut, pan correction or first-frame localization shift
            // is not a calibrated motion range. Require travel in both
            // directions after the initial landmark locations have settled.
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            double positive = 0, negative = 0;
            for (int i = 1; i < n-1; i++)
            {
                if (_history[i].T-_history[0].T < 100) continue;
                var p = (projections[i-1]+projections[i]+projections[i+1])/3;
                min = Math.Min(min, p);
                max = Math.Max(max, p);
                positive = Math.Max(positive, p-min);
                negative = Math.Max(negative, max-p);
            }
            if (Math.Min(positive, negative) < Math.Max(7, .04*size)) return;
        }
        projections.Sort();
        int trim = Math.Max(1, n/16);
        var lower = projections[trim];
        var upper = projections[n-1-trim];
        if (upper-lower < Math.Max(14, .085*size)) return;
        var mid = (upper+lower)*.5;
        var span = Math.Max(Math.Max(12, .06*size), (upper-lower)*.5);
        var gain = Calibrated ? 1-Math.Exp(-dt/(span > HalfSpan ? 220.0 : 700.0)) : 1;
        var shift = Calibrated ? 1-Math.Exp(-dt/430.0) : 1;
        _midX += shift*(mx+mid*u-_midX);
        _midY += shift*(my+mid*v-_midY);
        HalfSpan += gain*(span-HalfSpan);
        _angle = Calibrated ? _angle + Math.Clamp(Math.IEEERemainder(axis-_angle, Math.PI),
                                                 -.003*dt, .003*dt) : axis;
        Calibrated = true;
    }

    public (double Main, double Side) Project(double x, double y)
    {
        var u = Math.Cos(_angle);
        var v = Math.Sin(_angle);
        x -= _midX;
        y -= _midY;
        return (x*u+y*v, y*u-x*v);
    }
}
