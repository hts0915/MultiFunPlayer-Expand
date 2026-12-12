using MultiFunPlayer.OutputTarget.ViewModels;
using NLog;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SerialPortInfo = MultiFunPlayer.OutputTarget.ViewModels.SerialOutputTarget.SerialPortInfo;

namespace MultiFunPlayer.OutputTarget;

/// <summary>串口的可用状态。</summary>
internal enum SerialPortAvailability
{
    /// <summary>端口存在，且当前没有被其他程序占用。</summary>
    Free,
    /// <summary>端口存在，但已经被其他程序打开（例如管理软件、播放器）。</summary>
    Busy,
    /// <summary>端口当前不存在（设备没插、没上电或驱动没起来）。</summary>
    Missing,
    /// <summary>探测失败，原因未知。</summary>
    Unknown,
}

/// <summary>
/// 启动时判断"数据线连的设备端口能不能用"所需的工具。
/// 探测只用 CreateFile 独占打开再立刻关闭，不碰 DCB/DTR/RTS，所以不会让设备抖一下。
/// </summary>
internal static class SerialPortUtils
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;

    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;
    private const int ERROR_ACCESS_DENIED = 5;

    private static readonly IntPtr InvalidHandleValue = new(-1);
    private static readonly Regex BluetoothMacRegex = new(@"DEV_(?<mac>[0-9A-F]{12})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BluetoothComMacRegex = new(@"[&_](?<mac>[0-9A-F]{12})(?:_[A-Z0-9]+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const uint IOCTL_BTH_DISCONNECT_DEVICE = 0x0041000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct BluetoothFindRadioParams
    {
        public uint dwSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct BluetoothDeviceInfo
    {
        public uint dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
        public SystemTime stLastSeen;
        public SystemTime stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
    }

    internal static int BluetoothDeviceInfoSize => Marshal.SizeOf<BluetoothDeviceInfo>();

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BluetoothFindRadioParams pbtfrp, out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextRadio(IntPtr hFind, out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern uint BluetoothGetDeviceInfo(IntPtr hRadio, ref BluetoothDeviceInfo pbtdi);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode,
                                               ref ulong lpInBuffer, uint nInBufferSize,
                                               IntPtr lpOutBuffer, uint nOutBufferSize,
                                               out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
                                            uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>枚举本机所有串口（WMI 全量枚举，约 1 秒，务必在后台线程调用）。</summary>
    public static List<SerialPortInfo> EnumeratePorts()
    {
        var ports = new List<SerialPortInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(new SelectQuery("Win32_PnPEntity"));
            foreach (var o in searcher.Get())
            {
                using var entity = (ManagementObject)o;
                var info = SerialPortInfo.FromManagementObject(entity);
                if (info != null)
                    ports.Add(info);
            }
        }
        catch (Exception e)
        {
            Logger.Warn(e, "Failed to enumerate serial ports");
        }

        return ports;
    }

    /// <summary>探测端口：能不能独占打开。独占打开失败即代表有别的程序占着。</summary>
    public static SerialPortAvailability Probe(string portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
            return SerialPortAvailability.Missing;

        var handle = IntPtr.Zero;
        try
        {
            handle = CreateFile($@"\\.\{portName}", GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle != InvalidHandleValue)
                return SerialPortAvailability.Free;

            var error = Marshal.GetLastWin32Error();
            var availability = error switch
            {
                ERROR_ACCESS_DENIED => SerialPortAvailability.Busy,
                ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND => SerialPortAvailability.Missing,
                _ => SerialPortAvailability.Unknown,
            };

            Logger.Debug("Probe \"{0}\" -> {1} [Win32Error: {2}]", portName, availability, error);
            return availability;
        }
        catch (Exception e)
        {
            Logger.Warn(e, "Failed to probe serial port \"{0}\"", portName);
            return SerialPortAvailability.Unknown;
        }
        finally
        {
            if (handle != IntPtr.Zero && handle != InvalidHandleValue)
                CloseHandle(handle);
        }
    }

    /// <summary>
    /// 找数据线连接设备的串口。默认按 CH340 的 VID/PID（VID_1A86&amp;PID_7523）匹配，
    /// 匹配串可以用分号分隔多个片段；都不中时再退回按芯片型号名匹配。
    /// </summary>
    public static SerialPortInfo FindUsbDevicePort(IEnumerable<SerialPortInfo> ports, string deviceIdMatch)
    {
        if (ports == null)
            return null;

        if (!string.IsNullOrWhiteSpace(deviceIdMatch))
        {
            foreach (var match in deviceIdMatch.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var port = ports.FirstOrDefault(p => p.DeviceID != null && p.DeviceID.Contains(match, StringComparison.OrdinalIgnoreCase));
                if (port != null)
                    return port;
            }
        }

        return ports.FirstOrDefault(p => (p.Name != null && p.Name.Contains("CH340", StringComparison.OrdinalIgnoreCase))
                                      || (p.Description != null && p.Description.Contains("CH340", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// 找设备的蓝牙串口：先按名字找到已配对的蓝牙设备拿到它的 MAC，
    /// 再找 DeviceID 里带这个 MAC 的 SPP 串口。
    /// 蓝牙设备 DeviceID 形如 BTHENUM\DEV_5CF15014D593\...，对应串口形如 BTHENUM\{00001101-...}_LOCALMFG&amp;0002\...&amp;5CF15014D593_...
    /// </summary>
    public static SerialPortInfo FindBluetoothPort(IEnumerable<SerialPortInfo> ports, string deviceNameMatch)
    {
        if (ports == null || string.IsNullOrWhiteSpace(deviceNameMatch))
            return null;

        var mac = FindBluetoothDeviceMac(deviceNameMatch);
        if (mac == null)
        {
            Logger.Info("No paired bluetooth device matching \"{0}\"", deviceNameMatch);
            return null;
        }

        var port = ports.FirstOrDefault(p => p.DeviceID != null
                                          && p.DeviceID.StartsWith("BTHENUM", StringComparison.OrdinalIgnoreCase)
                                          && p.DeviceID.Contains(mac, StringComparison.OrdinalIgnoreCase));
        if (port == null && ulong.TryParse(mac, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedMac) && parsedMac != 0)
        {
            port = SerialPortInfo.FromPortName($@"BTHENUM\DEV_{mac}", $"BT-{FormatBluetoothMac(parsedMac)}");
            Logger.Info("Bluetooth device \"{0}\" [MAC: {1}] has no COM port, using direct RFCOMM target {2}", deviceNameMatch, mac, port.PortName);
            return port;
        }

        Logger.Info("Bluetooth device \"{0}\" [MAC: {1}] -> port {2}", deviceNameMatch, mac, port?.PortName ?? "<none>");
        return port;
    }

    /// <summary>判断某个串口是不是蓝牙串口（用于下拉列表只展示蓝牙口）。</summary>
    public static bool IsBluetoothPort(SerialPortInfo port)
        => IsBluetoothDeviceId(port?.DeviceID);

    /// <summary>判断某个设备 ID 是否属于 Windows 蓝牙虚拟串口（BTHENUM）。</summary>
    public static bool IsBluetoothDeviceId(string deviceId)
        => !string.IsNullOrWhiteSpace(deviceId)
        && deviceId.StartsWith("BTHENUM", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 从蓝牙设备或蓝牙虚拟串口的 DeviceID 中提取 48 位蓝牙 MAC 地址。
    /// 支持如 BTHENUM\{00001101-...}\7&amp;...&amp;5CF15014D593_C00000000 与 BTHENUM\DEV_5CF15014D593\...
    /// </summary>
    public static bool TryExtractBluetoothMac(string deviceId, out ulong macAddress)
    {
        macAddress = 0;
        if (!IsBluetoothDeviceId(deviceId))
            return false;

        var match = BluetoothMacRegex.Match(deviceId);
        if (!match.Success)
            match = BluetoothComMacRegex.Match(deviceId);

        if (!match.Success)
            return false;

        var hex = match.Groups["mac"].Value;
        if (!ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed) || parsed == 0)
            return false;

        macAddress = parsed;
        return true;
    }

    public static string FormatBluetoothMac(ulong macAddress)
    {
        var hex = macAddress.ToString("X12", CultureInfo.InvariantCulture);
        return $"{hex[0..2]}:{hex[2..4]}:{hex[4..6]}:{hex[6..8]}:{hex[8..10]}:{hex[10..12]}";
    }

    /// <summary>判断指定蓝牙 MAC 是否仍在 Windows 已配对设备列表中。</summary>
    public static bool IsBluetoothDevicePaired(ulong macAddress)
    {
        if (macAddress == 0)
            return false;

        try
        {
            var info = new BluetoothDeviceInfo
            {
                dwSize = (uint)Marshal.SizeOf<BluetoothDeviceInfo>(),
                Address = macAddress,
            };

            return BluetoothGetDeviceInfo(IntPtr.Zero, ref info) == 0
                && (info.fRemembered || info.fAuthenticated);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 查询 Windows 蓝牙协议栈中指定 MAC 设备的硬件 ACL 连接状态。
    /// 返回 true 表示当前在线，false 表示已断开，null 表示查询失败或设备未找到。
    /// </summary>
    public static bool? TryIsBluetoothDeviceConnected(ulong macAddress)
    {
        if (macAddress == 0)
            return null;

        try
        {
            var info = new BluetoothDeviceInfo
            {
                dwSize = (uint)Marshal.SizeOf<BluetoothDeviceInfo>(),
                Address = macAddress,
            };

            var rc = BluetoothGetDeviceInfo(IntPtr.Zero, ref info);
            if (rc == 0)
                return info.fConnected;
        }
        catch (Exception e)
        {
            Logger.Trace(e, "查询蓝牙设备 {0} 在线状态失败", FormatBluetoothMac(macAddress));
        }

        return null;
    }

    /// <summary>
    /// 请求本机蓝牙适配器主动断开指定 MAC 的残留 ACL 链路（无需管理员权限、不取消配对、不影响其他蓝牙设备）。
    /// 解决 ESP32 / OSR6 重启后 Windows 蓝牙仍卡在旧链路导致连接失效的问题。
    /// </summary>
    public static bool TryDisconnectBluetoothAcl(ulong macAddress)
    {
        if (macAddress == 0)
            return false;

        var disconnected = false;
        var findParams = new BluetoothFindRadioParams { dwSize = (uint)Marshal.SizeOf<BluetoothFindRadioParams>() };
        var hFind = IntPtr.Zero;

        try
        {
            hFind = BluetoothFindFirstRadio(ref findParams, out var hRadio);
            if (hFind == IntPtr.Zero)
                return false;

            do
            {
                if (hRadio != IntPtr.Zero && hRadio != InvalidHandleValue)
                {
                    try
                    {
                        var addr = macAddress;
                        if (DeviceIoControl(hRadio, IOCTL_BTH_DISCONNECT_DEVICE, ref addr, sizeof(ulong), IntPtr.Zero, 0, out _, IntPtr.Zero))
                        {
                            disconnected = true;
                            Logger.Info("已清理蓝牙设备 {0} 的残留 ACL 链路", FormatBluetoothMac(macAddress));
                        }
                        else
                        {
                            Logger.Debug("清理蓝牙设备 {0} 的 ACL 链路返回 Win32Error={1}（若当前未建立链路属正常）",
                                FormatBluetoothMac(macAddress), Marshal.GetLastWin32Error());
                        }
                    }
                    finally
                    {
                        CloseHandle(hRadio);
                    }
                }
            }
            while (BluetoothFindNextRadio(hFind, out hRadio));
        }
        catch (Exception e)
        {
            Logger.Debug(e, "清理蓝牙设备 {0} 残留 ACL 链路时出错", FormatBluetoothMac(macAddress));
        }
        finally
        {
            if (hFind != IntPtr.Zero)
                BluetoothFindRadioClose(hFind);
        }

        return disconnected;
    }

    private static string FindBluetoothDeviceMac(string deviceNameMatch)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var patterns = deviceNameMatch
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        // 兼容旧配置只写了 OSR6，而设备蓝牙名为 DKSJ-BT / DKSJ-OSR6-SPP 的情况
        if (patterns.Any(p => p.Equals("OSR6", StringComparison.OrdinalIgnoreCase))
            && !patterns.Any(p => p.Equals("DKSJ", StringComparison.OrdinalIgnoreCase)))
        {
            patterns.Add("DKSJ");
        }

        try
        {
            var devices = new List<(string Name, string Mac)>();
            using var searcher = new ManagementObjectSearcher(new SelectQuery("Win32_PnPEntity"));
            foreach (var o in searcher.Get())
            {
                using var entity = (ManagementObject)o;

                var deviceId = entity.GetPropertyValue("DeviceID") as string;
                if (string.IsNullOrEmpty(deviceId) || !deviceId.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase))
                    continue;

                var name = entity.GetPropertyValue("Name") as string;
                if (string.IsNullOrEmpty(name))
                    continue;

                var match = BluetoothMacRegex.Match(deviceId);
                if (match.Success)
                    devices.Add((name, match.Groups["mac"].Value));
            }

            foreach (var pattern in patterns)
            {
                var found = devices.FirstOrDefault(d => d.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(found.Mac))
                {
                    Logger.Debug("Matched bluetooth device \"{0}\" [Pattern: {1}] in {2:F0}ms",
                        found.Name, pattern, stopwatch.Elapsed.TotalMilliseconds);
                    return found.Mac;
                }
            }
        }
        catch (Exception e)
        {
            Logger.Warn(e, "Failed to look up bluetooth device \"{0}\"", deviceNameMatch);
        }

        Logger.Debug("Bluetooth device lookup took {0:F0}ms", stopwatch.Elapsed.TotalMilliseconds);
        return null;
    }
}
