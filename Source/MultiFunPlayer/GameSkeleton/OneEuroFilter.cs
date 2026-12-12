namespace MultiFunPlayer.GameSkeleton;

/// <summary>
/// One Euro Filter 自适应低通滤波器：
/// 低速/静止时强平滑消除骨骼微抖，高速往复时自动提高截止频率保持低延迟跟手。
/// </summary>
internal sealed class OneEuroFilter
{
    private double _minCutoff;
    private double _beta;
    private double _dCutoff;

    private bool _initialized;
    private double _prevX;
    private double _prevDx;

    public OneEuroFilter(double minCutoff = 1.5, double beta = 0.08, double dCutoff = 1.0)
    {
        Configure(minCutoff, beta, dCutoff);
    }

    public void Configure(double minCutoff, double beta, double dCutoff = 1.0)
    {
        _minCutoff = Math.Max(0.05, minCutoff);
        _beta = Math.Max(0.0, beta);
        _dCutoff = Math.Max(0.1, dCutoff);
    }

    public void ConfigureFromSmoothness(double smoothness)
    {
        var s = Math.Clamp(smoothness, 0.0, 1.0);
        // smoothness=0 -> 极度跟手（minCutoff=6.0, beta=0.65）
        // smoothness=0.5 -> 均衡高响应（minCutoff=2.0, beta=0.14）
        // smoothness=1 -> 极度丝滑（minCutoff=0.50, beta=0.015）
        var minCutoff = 6.0 * Math.Pow(0.50 / 6.0, s);
        var beta = 0.65 * Math.Pow(0.015 / 0.65, s);
        Configure(minCutoff, beta, 1.0);
    }

    public void Reset()
    {
        _initialized = false;
        _prevX = 0;
        _prevDx = 0;
    }

    public double Filter(double x, double dtSeconds)
    {
        if (!double.IsFinite(x))
            return _initialized ? _prevX : 0.5;

        if (!_initialized)
        {
            _initialized = true;
            _prevX = x;
            _prevDx = 0;
            return x;
        }

        var dt = Math.Clamp(dtSeconds, 1e-4, 0.5);
        var dx = (x - _prevX) / dt;
        var aD = Alpha(_dCutoff, dt);
        var dxHat = aD * dx + (1.0 - aD) * _prevDx;

        var cutoff = _minCutoff + _beta * Math.Abs(dxHat);
        var a = Alpha(cutoff, dt);
        var xHat = a * x + (1.0 - a) * _prevX;

        _prevX = xHat;
        _prevDx = dxHat;
        return xHat;
    }

    private static double Alpha(double cutoff, double dt)
    {
        var tau = 1.0 / (2.0 * Math.PI * cutoff);
        return 1.0 / (1.0 + tau / dt);
    }
}
