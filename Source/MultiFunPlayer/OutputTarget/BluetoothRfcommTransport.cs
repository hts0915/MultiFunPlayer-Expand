using NLog;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MultiFunPlayer.OutputTarget;

/// <summary>
/// Windows 原生 Winsock 蓝牙 RFCOMM（AF_BTH / SPP）直连传输层：
/// 直接按设备 MAC + 标准串口服务 UUID（00001101-...）建立 RFCOMM 连接，
/// 彻底绕开容易卡死在旧状态的 Windows 蓝牙虚拟串口驱动（bthmodem.sys / COMx）。
/// 若首次连接因设备重启后残留 ACL 链路失败，会自动通过 IOCTL_BTH_DISCONNECT_DEVICE 清理该设备的旧链路再重试；
/// 同时缓存已解析的 RFCOMM 通道号以跳过重复 SDP 查询，缩短冷重连延迟。
/// </summary>
internal sealed class BluetoothRfcommTransport(ulong macAddress, SerialPortOptions options, bool allowAclResetOnRetry = true, int connectTimeoutMs = 4500) : ISerialTransport
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    // 标准蓝牙串口协议（SPP）UUID：{00001101-0000-1000-8000-00805F9B34FB}
    private static readonly Guid SerialPortServiceClassUuid = new("00001101-0000-1000-8000-00805F9B34FB");

    private const int AF_BTH = 32;
    private const int SOCK_STREAM = 1;
    private const int BTHPROTO_RFCOMM = 3;
    private const int SOL_SOCKET = 0xFFFF;
    private const int SO_ERROR = 0x1007;
    private const int SO_SNDTIMEO = 0x1005;
    private const int SO_RCVTIMEO = 0x1006;
    private const int SD_BOTH = 2;
    private const int MSG_PEEK = 0x2;
    private const int SOCKET_ERROR = -1;
    private const int WSAEWOULDBLOCK = 10035;
    private const int WSAETIMEDOUT = 10060;
    private const uint FIONBIO = 0x8004667E;
    private const uint FIONREAD = 0x4004667F;
    private static readonly IntPtr InvalidSocket = new(-1);

    private static readonly object WsaInitLock = new();
    private static bool _wsaInitialized;

    private IntPtr _socket = InvalidSocket;
    private volatile bool _isOpen;

    public ulong MacAddress => macAddress;
    public string Description => $"蓝牙 RFCOMM 直连 ({SerialPortUtils.FormatBluetoothMac(macAddress)})";
    public bool IsOpen => _isOpen && _socket != InvalidSocket;

    internal static int SockAddrBthSize => Marshal.SizeOf<SockAddrBth>();

    /// <summary>非阻塞探测已建立的 RFCOMM 通道是否仍然存活（用于热备接管前校验）。</summary>
    public bool CheckAlive()
    {
        if (!IsOpen)
            return false;

        _ = BytesToRead;
        return IsOpen;
    }

    public int BytesToRead
    {
        get
        {
            if (!IsOpen)
                return 0;

            uint available = 0;
            if (ioctlsocket(_socket, FIONREAD, ref available) == SOCKET_ERROR)
            {
                _isOpen = false;
                return 0;
            }

            if (available > 0)
                return (int)Math.Min(available, int.MaxValue);

            // 快速非阻塞检查远端是否已优雅断开（例如设备断电重启）
            var readSet = FdSet.Single(_socket);
            var zeroTimeout = new TimeVal { tv_sec = 0, tv_usec = 0 };
            var ready = select(0, ref readSet, IntPtr.Zero, IntPtr.Zero, ref zeroTimeout);
            if (ready > 0)
            {
                var probe = new byte[1];
                var peeked = recv(_socket, probe, 1, MSG_PEEK);
                if (peeked <= 0)
                    _isOpen = false;
            }

            return 0;
        }
    }

    public void Open() => Open(CancellationToken.None);

    public void Open(CancellationToken token)
    {
        if (IsOpen)
            return;

        token.ThrowIfCancellationRequested();
        EnsureWsaStarted();

        var macText = SerialPortUtils.FormatBluetoothMac(macAddress);
        try
        {
            // 始终通过标准 SPP ServiceClassUuid（port=0）发起 RFCOMM 连接，
            // 避免部分 Windows 蓝牙驱动在复用缓存通道号（ServiceClassId=Empty）时返回 WSA 10022 (WSAEINVAL)
            _socket = ConnectSocketWithTimeout(macAddress, port: 0, timeoutMs: connectTimeoutMs, token);
            ConfigureConnectedSocket(_socket);
            _isOpen = true;
            Logger.Info("{0} 已通过蓝牙 RFCOMM 直连打开 [MAC: {1}]", options.PortName, macText);
            return;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception firstEx)
        {
            if (!allowAclResetOnRetry || token.IsCancellationRequested)
                throw;

            Logger.Info("蓝牙 RFCOMM 首次直连 {0}（{1}）失败：{2}；尝试清理残留 ACL 链路后重连",
                options.PortName, macText, firstEx.Message);
        }

        // 清理 Windows 蓝牙协议栈里该设备的残留 ACL 链路（等效于“断开蓝牙再重连”，不取消配对）
        SerialPortUtils.TryDisconnectBluetoothAcl(macAddress);
        token.WaitHandle.WaitOne(400);
        token.ThrowIfCancellationRequested();

        _socket = ConnectSocketWithTimeout(macAddress, port: 0, timeoutMs: Math.Max(connectTimeoutMs, 5000), token);
        ConfigureConnectedSocket(_socket);
        _isOpen = true;
        Logger.Info("{0} 在清理残留 ACL 链路后已通过蓝牙 RFCOMM 直连打开 [MAC: {1}]", options.PortName, macText);
    }

    public string ReadExisting()
    {
        var available = BytesToRead;
        if (!IsOpen || available <= 0)
            return string.Empty;

        var buffer = new byte[available];
        var read = recv(_socket, buffer, buffer.Length, 0);
        if (read == 0)
        {
            _isOpen = false;
            return string.Empty;
        }
        if (read < 0)
        {
            var err = Marshal.GetLastWin32Error();
            if (err == WSAEWOULDBLOCK || err == WSAETIMEDOUT)
                return string.Empty;

            _isOpen = false;
            throw new IOException($"蓝牙 RFCOMM 读取失败（{options.PortName}）：{FormatWsaError(err)}");
        }

        return SerialTextEncoding.Device.GetString(buffer, 0, read);
    }

    public void Write(string text)
    {
        if (!IsOpen || string.IsNullOrEmpty(text))
            return;

        var buffer = Encoding.ASCII.GetBytes(text);
        var offset = 0;
        while (offset < buffer.Length)
        {
            var sent = send(_socket, buffer, offset, buffer.Length - offset, 0);
            if (sent <= 0)
            {
                var err = Marshal.GetLastWin32Error();
                _isOpen = false;
                throw new IOException($"蓝牙 RFCOMM 写入失败（{options.PortName}）：{FormatWsaError(err)}");
            }

            offset += sent;
        }
    }

    public void Dispose()
    {
        _isOpen = false;
        var sock = Interlocked.Exchange(ref _socket, InvalidSocket);
        if (sock == InvalidSocket)
            return;

        try { shutdown(sock, SD_BOTH); }
        catch { }

        try { closesocket(sock); }
        catch { }
    }

    private IntPtr ConnectSocketWithTimeout(ulong btAddr, uint port, int timeoutMs, CancellationToken token)
    {
        var sock = socket(AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM);
        if (sock == InvalidSocket)
            throw new IOException($"创建蓝牙 RFCOMM 套接字失败：{FormatWsaError(Marshal.GetLastWin32Error())}");

        try
        {
            uint nonBlocking = 1;
            if (ioctlsocket(sock, FIONBIO, ref nonBlocking) == SOCKET_ERROR)
                throw new IOException($"设置蓝牙套接字非阻塞模式失败：{FormatWsaError(Marshal.GetLastWin32Error())}");

            var addr = new SockAddrBth
            {
                AddressFamily = AF_BTH,
                BtAddr = btAddr,
                ServiceClassId = port == 0 ? SerialPortServiceClassUuid : Guid.Empty,
                Port = port,
            };

            var res = connect(sock, ref addr, Marshal.SizeOf<SockAddrBth>());
            if (res == SOCKET_ERROR)
            {
                // 必须用 Marshal.GetLastWin32Error()：前面 P/Invoke 设置了 SetLastError=true，
                // 再额外 P/Invoke 调用 WSAGetLastError() 会丢失原本的 WSAEWOULDBLOCK(10035) 错误码。
                var err = Marshal.GetLastWin32Error();
                if (err != WSAEWOULDBLOCK)
                    throw new IOException($"连接蓝牙 RFCOMM 失败：{FormatWsaError(err)}");

                // 分片 100ms 轮询 select，确保关闭软件或插回数据线时能瞬间取消、绝不卡退
                var deadline = Environment.TickCount64 + Math.Max(200, timeoutMs);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var remaining = (int)(deadline - Environment.TickCount64);
                    if (remaining <= 0)
                        throw new TimeoutException($"连接蓝牙 RFCOMM 超时（{timeoutMs}ms）");

                    var sliceMs = Math.Min(100, remaining);
                    var writeSet = FdSet.Single(sock);
                    var exceptSet = FdSet.Single(sock);
                    var timeout = new TimeVal
                    {
                        tv_sec = sliceMs / 1000,
                        tv_usec = (sliceMs % 1000) * 1000,
                    };

                    var selected = select(0, IntPtr.Zero, ref writeSet, ref exceptSet, ref timeout);
                    if (selected == 0)
                        continue;
                    if (selected == SOCKET_ERROR)
                        throw new IOException($"等待蓝牙 RFCOMM 连接失败：{FormatWsaError(Marshal.GetLastWin32Error())}");

                    var sockErr = 0;
                    var sockErrLen = sizeof(int);
                    getsockopt(sock, SOL_SOCKET, SO_ERROR, out sockErr, ref sockErrLen);
                    if (exceptSet.fd_count > 0 || sockErr != 0)
                        throw new IOException($"蓝牙 RFCOMM 连接被拒绝或设备不可达：{FormatWsaError(sockErr != 0 ? sockErr : Marshal.GetLastWin32Error())}");

                    break;
                }
            }

            uint blocking = 0;
            if (ioctlsocket(sock, FIONBIO, ref blocking) == SOCKET_ERROR)
                throw new IOException($"恢复蓝牙套接字阻塞模式失败：{FormatWsaError(Marshal.GetLastWin32Error())}");

            var connected = sock;
            sock = InvalidSocket;
            return connected;
        }
        finally
        {
            if (sock != InvalidSocket)
                closesocket(sock);
        }
    }

    private void ConfigureConnectedSocket(IntPtr sock)
    {
        var writeTimeout = Math.Clamp(options.WriteTimeout, 250, 5000);
        var readTimeout = Math.Clamp(options.ReadTimeout, 100, 3000);
        setsockopt(sock, SOL_SOCKET, SO_SNDTIMEO, ref writeTimeout, sizeof(int));
        setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, ref readTimeout, sizeof(int));
    }

    private static void EnsureWsaStarted()
    {
        if (_wsaInitialized)
            return;

        lock (WsaInitLock)
        {
            if (_wsaInitialized)
                return;

            var rc = WSAStartup(0x0202, out _);
            if (rc != 0)
                throw new IOException($"初始化 Winsock 失败：{FormatWsaError(rc)}");

            _wsaInitialized = true;
        }
    }

    private static string FormatWsaError(int code)
        => code == 0 ? "未知错误" : $"{new Win32Exception(code).Message} (WSA {code})";

    // <ws2bth.h> 中 SOCKADDR_BTH 使用 #include <pshpack1.h>，精确 30 字节
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct SockAddrBth
    {
        public ushort AddressFamily;
        public ulong BtAddr;
        public Guid ServiceClassId;
        public uint Port;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeVal
    {
        public int tv_sec;
        public int tv_usec;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FdSet
    {
        public uint fd_count;
        public fixed long fd_array[64];

        public static FdSet Single(IntPtr sock)
        {
            var set = new FdSet { fd_count = 1 };
            set.fd_array[0] = sock.ToInt64();
            return set;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WsaData
    {
        public ushort wVersion;
        public ushort wHighVersion;
        public ushort iMaxSockets;
        public ushort iMaxUdpDg;
        public IntPtr lpVendorInfo;
        public fixed byte szDescription[257];
        public fixed byte szSystemStatus[129];
    }

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int WSAStartup(ushort wVersionRequested, out WsaData lpWSAData);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern IntPtr socket(int af, int type, int protocol);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int connect(IntPtr s, ref SockAddrBth name, int namelen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int ioctlsocket(IntPtr s, uint cmd, ref uint argp);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int select(int nfds, IntPtr readfds, ref FdSet writefds, ref FdSet exceptfds, ref TimeVal timeout);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int select(int nfds, ref FdSet readfds, IntPtr writefds, IntPtr exceptfds, ref TimeVal timeout);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int setsockopt(IntPtr s, int level, int optname, ref int optval, int optlen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int getsockopt(IntPtr s, int level, int optname, out int optval, ref int optlen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int recv(IntPtr s, [Out] byte[] buf, int len, int flags);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int send(IntPtr s, IntPtr buf, int len, int flags);

    private static unsafe int send(IntPtr s, byte[] buf, int offset, int len, int flags)
    {
        fixed (byte* p = &buf[offset])
            return send(s, (IntPtr)p, len, flags);
    }

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int shutdown(IntPtr s, int how);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int closesocket(IntPtr s);
}
