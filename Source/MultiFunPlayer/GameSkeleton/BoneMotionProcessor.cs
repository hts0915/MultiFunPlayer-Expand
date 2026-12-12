namespace MultiFunPlayer.GameSkeleton;

/// <summary>
/// 单轴骨骼信号处理管线：
/// 原始 3D 骨骼坐标 -> 方向投影（自动 PCA 主轴 / Y / X / Z / 相对参考点距离）
/// -> 去慢漂移 + 只扩不缩自适应归一化 -> 增益 / 反转 / 限幅 -> One Euro Filter 平滑 -> 切换骨骼平滑过渡。
/// </summary>
internal sealed class BoneMotionProcessor
{
    private const double WindowSeconds = 4.0;
    private const double HighPassCutoffHz = 0.22;
    private const double HandOffSeconds = 0.25;
    private const double MinSpanFloor = 1e-4;

    private readonly record struct WindowPoint(double TimeSec, double X, double Y, double Z);

    private readonly Queue<WindowPoint> _window = new();
    private readonly OneEuroFilter _filter = new();

    private MotionProjectionMode _projectionMode = MotionProjectionMode.AutoPrincipal;
    private bool _invert;
    private double _gain = 1.0;
    private double _minOutput = 0.05;
    private double _maxOutput = 0.95;

    // 低频基准（用于去缓慢镜头/身位漂移）
    private bool _hasLow;
    private double _lowX;
    private double _lowY;
    private double _lowZ;

    // 当前 PCA 主方向单位向量
    private double _axisX;
    private double _axisY = 1.0;
    private double _axisZ;
    private bool _axisLatched;

    // 只扩不缩行程半幅（静止时不会放大微抖）
    private double _expandedHalfSpan;
    private double _lastTimestampSec = double.NaN;
    private double _lastOutput = 0.5;

    // 切换骨骼时的过渡缓动
    private bool _handingOff;
    private double _handOffStartSec;
    private double _handOffFrom;

    public double LastOutput => _lastOutput;
    public double PrincipalAngleDegrees => Math.Atan2(_axisY, _axisX) * (180.0 / Math.PI);
    public double CurrentSpan => _expandedHalfSpan * 2.0;

    public BoneMotionProcessor()
    {
        _filter.ConfigureFromSmoothness(0.45);
    }

    public void Configure(AxisBindingConfig cfg)
    {
        if (cfg == null)
            return;

        var modeChanged = _projectionMode != cfg.ProjectionMode;
        _projectionMode = cfg.ProjectionMode;
        _invert = cfg.Invert;
        _gain = Math.Clamp(cfg.Gain, 0.2, 3.0);
        _minOutput = Math.Clamp(cfg.MinOutput, 0.0, 0.95);
        _maxOutput = Math.Clamp(cfg.MaxOutput, _minOutput + 0.05, 1.0);
        _filter.ConfigureFromSmoothness(cfg.Smoothness);

        if (modeChanged)
            ResetRange();
    }

    /// <summary>切换跟踪骨骼时调用：重置统计窗口但平滑过渡输出，避免设备突跳。</summary>
    public void BeginHandOff(double currentOutput)
    {
        _handOffFrom = Math.Clamp(currentOutput, 0.0, 1.0);
        _handingOff = true;
        _handOffStartSec = double.NaN;
        ResetInternal(keepLastOutput: true);
    }

    /// <summary>重新标定当前场景的行程范围。</summary>
    public void ResetRange()
    {
        _expandedHalfSpan = 0;
        _axisLatched = false;
        _window.Clear();
    }

    public void Reset() => ResetInternal(keepLastOutput: false);

    private void ResetInternal(bool keepLastOutput)
    {
        _window.Clear();
        _hasLow = false;
        _lowX = _lowY = _lowZ = 0;
        _axisX = 0;
        _axisY = 1.0;
        _axisZ = 0;
        _axisLatched = false;
        _expandedHalfSpan = 0;
        _lastTimestampSec = double.NaN;
        _filter.Reset();
        if (!keepLastOutput)
            _lastOutput = 0.5;
    }

    public double Process(in BoneAxisSample sample, double timestampSeconds)
    {
        var dt = double.IsNaN(_lastTimestampSec) ? (1.0 / 60.0) : Math.Clamp(timestampSeconds - _lastTimestampSec, 1e-4, 0.5);
        _lastTimestampSec = timestampSeconds;

        double rawScalar;
        if (_projectionMode == MotionProjectionMode.DistanceToRef && sample.HasReference)
        {
            var dx = sample.X - sample.RefX;
            var dy = sample.Y - sample.RefY;
            var dz = sample.Z - sample.RefZ;
            rawScalar = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            UpdateLowPass(rawScalar, 0, 0, dt);
            var hp = rawScalar - _lowX;
            PushWindow(timestampSeconds, hp, 0, 0);
            rawScalar = hp;
        }
        else
        {
            var sx = sample.HasReference ? sample.X - sample.RefX : sample.X;
            var sy = sample.HasReference ? sample.Y - sample.RefY : sample.Y;
            var sz = sample.HasReference ? sample.Z - sample.RefZ : sample.Z;

            UpdateLowPass(sx, sy, sz, dt);
            var hx = sx - _lowX;
            var hy = sy - _lowY;
            var hz = sz - _lowZ;
            PushWindow(timestampSeconds, hx, hy, hz);

            rawScalar = _projectionMode switch
            {
                MotionProjectionMode.VerticalY => hy,
                MotionProjectionMode.HorizontalX => hx,
                MotionProjectionMode.DepthZ => hz,
                _ => ProjectAutoPrincipal(hx, hy, hz),
            };
        }

        // 在滑窗内按当前投影方向求中心与半幅
        ComputeWindowCenterAndHalfSpan(out var center, out var windowHalfSpan);
        if (windowHalfSpan > _expandedHalfSpan)
            _expandedHalfSpan = windowHalfSpan;

        double normalized;
        if (_expandedHalfSpan < MinSpanFloor)
        {
            normalized = 0.5;
        }
        else
        {
            var centered = (rawScalar - center) / _expandedHalfSpan; // 大致在 [-1, +1]
            centered *= _gain;
            if (_invert)
                centered = -centered;
            normalized = Math.Clamp(0.5 + 0.5 * centered, 0.0, 1.0);
        }

        var filtered = Math.Clamp(_filter.Filter(normalized, dt), 0.0, 1.0);
        var mapped = _minOutput + filtered * (_maxOutput - _minOutput);

        if (_handingOff)
        {
            if (double.IsNaN(_handOffStartSec))
                _handOffStartSec = timestampSeconds;

            var u = Math.Clamp((timestampSeconds - _handOffStartSec) / HandOffSeconds, 0.0, 1.0);
            var smoothU = u * u * (3.0 - 2.0 * u); // smoothstep
            mapped = _handOffFrom + (mapped - _handOffFrom) * smoothU;
            if (u >= 1.0)
                _handingOff = false;
        }

        _lastOutput = Math.Clamp(mapped, 0.0, 1.0);
        return _lastOutput;
    }

    private void UpdateLowPass(double x, double y, double z, double dt)
    {
        if (!_hasLow)
        {
            _hasLow = true;
            _lowX = x;
            _lowY = y;
            _lowZ = z;
            return;
        }

        var tau = 1.0 / (2.0 * Math.PI * HighPassCutoffHz);
        var alpha = dt / (tau + dt);
        _lowX += alpha * (x - _lowX);
        _lowY += alpha * (y - _lowY);
        _lowZ += alpha * (z - _lowZ);
    }

    private void PushWindow(double tSec, double hx, double hy, double hz)
    {
        _window.Enqueue(new WindowPoint(tSec, hx, hy, hz));
        var cutoff = tSec - WindowSeconds;
        while (_window.Count > 1 && _window.Peek().TimeSec < cutoff)
            _window.Dequeue();
    }

    private double ProjectAutoPrincipal(double hx, double hy, double hz)
    {
        UpdatePrincipalAxis();
        return hx * _axisX + hy * _axisY + hz * _axisZ;
    }

    private void UpdatePrincipalAxis()
    {
        var n = _window.Count;
        if (n < 6)
            return;

        double mx = 0, my = 0, mz = 0;
        foreach (var pt in _window)
        {
            mx += pt.X;
            my += pt.Y;
            mz += pt.Z;
        }
        mx /= n;
        my /= n;
        mz /= n;

        double cxx = 0, cxy = 0, cxz = 0, cyy = 0, cyz = 0, czz = 0;
        foreach (var pt in _window)
        {
            var dx = pt.X - mx;
            var dy = pt.Y - my;
            var dz = pt.Z - mz;
            cxx += dx * dx;
            cxy += dx * dy;
            cxz += dx * dz;
            cyy += dy * dy;
            cyz += dy * dz;
            czz += dz * dz;
        }

        var trace = cxx + cyy + czz;
        if (trace < 1e-10)
            return;

        // 幂迭代求 3x3 协方差矩阵最大特征向量（2D 场景 z=0 时自动退化为精确 2D 主轴）
        double vx = _axisX, vy = _axisY, vz = _axisZ;
        bool needReseed = !_axisLatched || vx * vx + vy * vy + vz * vz < 0.5;
        if (!needReseed)
        {
            var tx = cxx * vx + cxy * vy + cxz * vz;
            var ty = cxy * vx + cyy * vy + cyz * vz;
            var tz = cxz * vx + cyz * vy + czz * vz;
            if (tx * tx + ty * ty + tz * tz < 1e-18 * trace * trace)
                needReseed = true;
        }
        if (needReseed)
        {
            if (cxx >= cyy && cxx >= czz) { vx = 1; vy = 0.01; vz = 0.01; }
            else if (cyy >= cxx && cyy >= czz) { vx = 0.01; vy = 1; vz = 0.01; }
            else { vx = 0.01; vy = 0.01; vz = 1; }
        }

        for (int iter = 0; iter < 8; iter++)
        {
            var nx = cxx * vx + cxy * vy + cxz * vz;
            var ny = cxy * vx + cyy * vy + cyz * vz;
            var nz = cxz * vx + cyz * vy + czz * vz;
            var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-12)
                return;
            vx = nx / len;
            vy = ny / len;
            vz = nz / len;
        }

        // 计算主方向占比（方差解释度）
        var lambda = vx * (cxx * vx + cxy * vy + cxz * vz)
                   + vy * (cxy * vx + cyy * vy + cyz * vz)
                   + vz * (cxz * vx + cyz * vy + czz * vz);
        var confidence = lambda / trace;
        if (confidence < 0.55 && _axisLatched)
            return;

        // 保持符号连续，不让方向突然翻转 180°
        if (_axisLatched)
        {
            var dot = vx * _axisX + vy * _axisY + vz * _axisZ;
            if (dot < 0)
            {
                vx = -vx;
                vy = -vy;
                vz = -vz;
            }
            // 轻微阻尼平滑主方向过渡
            _axisX = 0.85 * _axisX + 0.15 * vx;
            _axisY = 0.85 * _axisY + 0.15 * vy;
            _axisZ = 0.85 * _axisZ + 0.15 * vz;
            var len = Math.Sqrt(_axisX * _axisX + _axisY * _axisY + _axisZ * _axisZ);
            if (len > 1e-9)
            {
                _axisX /= len;
                _axisY /= len;
                _axisZ /= len;
            }
        }
        else
        {
            // 初次锁定时偏好 +Y、+X 或 +Z 为正方向，符合直觉
            if (vy < -0.1
                || (Math.Abs(vy) <= 0.1 && vx < -0.1)
                || (Math.Abs(vy) <= 0.1 && Math.Abs(vx) <= 0.1 && vz < 0))
            {
                vx = -vx;
                vy = -vy;
                vz = -vz;
            }
            _axisX = vx;
            _axisY = vy;
            _axisZ = vz;
            _axisLatched = true;
        }
    }

    private void ComputeWindowCenterAndHalfSpan(out double center, out double halfSpan)
    {
        if (_window.Count == 0)
        {
            center = 0;
            halfSpan = 0;
            return;
        }

        var minV = double.MaxValue;
        var maxV = double.MinValue;
        foreach (var pt in _window)
        {
            var v = _projectionMode switch
            {
                MotionProjectionMode.DistanceToRef => pt.X,
                MotionProjectionMode.VerticalY => pt.Y,
                MotionProjectionMode.HorizontalX => pt.X,
                MotionProjectionMode.DepthZ => pt.Z,
                _ => pt.X * _axisX + pt.Y * _axisY + pt.Z * _axisZ,
            };
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        center = 0.5 * (minV + maxV);
        halfSpan = 0.5 * (maxV - minV);
    }
}
