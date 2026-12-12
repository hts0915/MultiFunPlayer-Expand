using NLog;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MultiFunPlayer.TCodeServer;

/// <summary>
/// 本地 TCode UDP 接收服务器（默认监听 <c>127.0.0.1:7777</c>）：
/// 用于接收 CubiLink、OFS、VAM 等支持多轴 UDP TCode 输出的游戏与工具，
/// 直接驱动 MultiFunPlayer 的完整 6 轴管线（保留限位/限速/输出目标与 3D 模拟器）。
/// </summary>
internal sealed class TCodeUdpServer : IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly ITCodeAxisSink _sink;
    private readonly object _sync = new();

    private UdpClient _udp;
    private CancellationTokenSource _cts;
    private Task _receiveTask;
    private Task _watchdogTask;

    private TCodeUdpServerOptions _options = new();
    private int _boundPort = TCodeUdpServerOptions.DefaultPort;
    private long _totalPackets;
    private long _lastPacketTicks;
    private long _rateWindowStartTicks;
    private int _rateWindowPackets;
    private double _packetsPerSecond;
    private string _lastCommand;
    private string _lastRemote;
    private string _lastError;
    private bool _disposed;

    public event Action StatusChanged;

    public bool IsRunning { get; private set; }
    public int Port => IsRunning ? _boundPort : _options.Port;
    public string ListenAddress => $"udp://127.0.0.1:{Port}";
    public bool HasTakenOverAxes => IsRunning && _sink.HasTakenOverAxes;
    public bool HasRecentTraffic => IsRunning && _lastPacketTicks > 0 && (Environment.TickCount64 - Volatile.Read(ref _lastPacketTicks)) < 1500;
    public IReadOnlyList<string> ActiveAxisNames => _sink.ActiveAxisNames;
    public long TotalPackets => Volatile.Read(ref _totalPackets);
    public double PacketsPerSecond => HasRecentTraffic ? _packetsPerSecond : 0.0;
    public string LastCommand => _lastCommand;
    public string LastRemote => _lastRemote;
    public string LastError => _lastError;

    public TCodeUdpServer(ITCodeAxisSink sink) => _sink = sink;

    public void Start(TCodeUdpServerOptions options)
    {
        lock (_sync)
        {
            if (_disposed || IsRunning)
                return;

            _options = options ?? new TCodeUdpServerOptions();
            _lastError = null;
            _lastCommand = null;
            _lastRemote = null;
            _packetsPerSecond = 0;
            _rateWindowPackets = 0;
            _rateWindowStartTicks = Environment.TickCount64;
            Volatile.Write(ref _lastPacketTicks, 0);
            Volatile.Write(ref _totalPackets, 0);

            _sink.Configure(_options);

            try
            {
                _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, _options.Port));
                // 抑制 Windows UDP ICMP 端口不可达引发的 WSAECONNRESET 异常
                const int SIO_UDP_CONNRESET = -1744830452;
                try { _udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, [0, 0, 0, 0], null); } catch { }

                _boundPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;

                IsRunning = true;
                _receiveTask = Task.Run(() => ReceiveLoopAsync(_udp, token), token);
                _watchdogTask = Task.Run(() => WatchdogLoopAsync(token), token);

                Logger.Info("TCode UDP 接收服务已启动 [{0}]", ListenAddress);
            }
            catch (Exception e)
            {
                _lastError = e.Message;
                Logger.Warn(e, "启动 TCode UDP 接收服务失败 [端口: {0}]", _options.Port);
                CleanupLocked();
            }
        }

        StatusChanged?.Invoke();
    }

    public void UpdateOptions(TCodeUdpServerOptions options)
    {
        if (options == null)
            return;

        lock (_sync)
        {
            _options = options;
            _sink.Configure(_options);
        }

        StatusChanged?.Invoke();
    }

    public void ReleaseControl()
    {
        _sink.ReleaseAll();
        StatusChanged?.Invoke();
    }

    public void Stop()
    {
        Task recv, wd;
        lock (_sync)
        {
            if (!IsRunning && _udp == null)
                return;

            recv = _receiveTask;
            wd = _watchdogTask;
            CleanupLocked();
            Logger.Info("TCode UDP 接收服务已停止");
        }

        try { recv?.Wait(500); } catch { }
        try { wd?.Wait(500); } catch { }
        StatusChanged?.Invoke();
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken token)
    {
        var lastNotifyTicks = 0L;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(token).ConfigureAwait(false);
                if (result.Buffer.Length == 0)
                    continue;

                var text = Encoding.UTF8.GetString(result.Buffer);
                var parsed = TCodeCommandParser.Parse(text);
                if (!parsed.IsStopRequested && parsed.Commands.Count == 0)
                    continue;

                var now = Environment.TickCount64;
                Volatile.Write(ref _lastPacketTicks, now);
                Interlocked.Increment(ref _totalPackets);
                _lastRemote = result.RemoteEndPoint?.ToString();
                _lastCommand = text.Trim().Replace("\r", string.Empty).Replace("\n", " ");
                if (_lastCommand.Length > 96)
                    _lastCommand = _lastCommand[..96] + "…";

                _rateWindowPackets++;
                var winElapsed = now - _rateWindowStartTicks;
                if (winElapsed >= 500)
                {
                    _packetsPerSecond = (_rateWindowPackets * 1000.0) / winElapsed;
                    _rateWindowPackets = 0;
                    _rateWindowStartTicks = now;
                }

                if (parsed.IsStopRequested)
                {
                    _sink.ReleaseAll();
                    StatusChanged?.Invoke();
                    continue;
                }

                foreach (var cmd in parsed.Commands)
                    _sink.ApplyAxis(cmd.AxisName, cmd.Position, cmd.DurationSeconds, cmd.SpeedPerSecond);

                if (now - lastNotifyTicks >= 200)
                {
                    lastNotifyTicks = now;
                    StatusChanged?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                Logger.Debug(e, "TCode UDP 接收循环遇到异常，继续监听");
            }
        }
    }

    private async Task WatchdogLoopAsync(CancellationToken token)
    {
        var wasActive = false;

        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(500, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_sink.TryTakeBackForOwnPlayback())
            {
                wasActive = false;
                StatusChanged?.Invoke();
                continue;
            }

            var idleSec = _options.IdleRestoreSeconds;
            var lastTicks = Volatile.Read(ref _lastPacketTicks);
            if (idleSec > 0 && _sink.HasTakenOverAxes && lastTicks > 0)
            {
                if (Environment.TickCount64 - lastTicks >= idleSec * 1000L)
                {
                    Logger.Info("TCode UDP 已空闲 {0} 秒，自动交还轴控制权", idleSec);
                    _sink.ReleaseAll();
                    _packetsPerSecond = 0;
                    wasActive = false;
                    StatusChanged?.Invoke();
                    continue;
                }
            }

            var isActive = HasRecentTraffic || _sink.HasTakenOverAxes;
            if (wasActive != isActive)
            {
                wasActive = isActive;
                StatusChanged?.Invoke();
            }
        }
    }

    private void CleanupLocked()
    {
        IsRunning = false;

        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); } catch { }
        try { _udp?.Dispose(); } catch { }
        _udp = null;

        _cts?.Dispose();
        _cts = null;
        _receiveTask = null;
        _watchdogTask = null;
        _packetsPerSecond = 0;
        _sink.ReleaseAll();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Stop();
    }
}
