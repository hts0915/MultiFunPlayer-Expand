using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MultiFunPlayer.GameSkeleton;

internal readonly record struct GameClientBounds(
    IntPtr Handle,
    double LeftDip,
    double TopDip,
    double WidthDip,
    double HeightDip,
    int PixelWidth,
    int PixelHeight,
    bool IsMinimized);

/// <summary>
/// 目标游戏窗口追踪与实时画面采集：
/// - 根据桥接插件上报的 PID 定位游戏主窗口并实时计算客户区 DIP 坐标（用于 1:1 贴合透明悬浮层）
/// - 优先通过 Windows Graphics Capture (D3D11) 采集游戏真实画面（完美支持 DX12/Unreal 5/Unity/无边框/被遮挡窗口，Win11 无黄框）
/// - 若 WGC 暂不可用或尚未产出首帧，自动回退 PrintWindow(PW_RENDERFULLCONTENT) 与桌面 Screen BitBlt（带黑屏检测，绝不用黑屏覆盖有效画面）
/// </summary>
internal static class GameWindowTracker
{
    private const uint PW_CLIENTONLY = 0x00000001;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    private static readonly object WgcSync = new();
    private static bool _wgcLoadAttempted;
    private static IntPtr _wgcModule;
    private static WgcStartCaptureDelegate _wgcStart;
    private static WgcTryCopyLatestFrameDelegate _wgcTryCopy;
    private static WgcStopCaptureDelegate _wgcStop;

    private static IntPtr _wgcSession;
    private static IntPtr _wgcHwnd;
    private static ulong _wgcLastSeq;
    private static bool _wgcDeliveredAnyFrame;
    private static DateTime _wgcSessionStartUtc = DateTime.MinValue;
    private static byte[] _wgcScratch = [];

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr WgcStartCaptureDelegate(IntPtr hwnd);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int WgcTryCopyLatestFrameDelegate(
        IntPtr handle,
        ulong lastFrameSeq,
        int maxWidth,
        IntPtr dstBuffer,
        int dstBufferBytes,
        out int outWidth,
        out int outHeight,
        out ulong outFrameSeq);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void WgcStopCaptureDelegate(IntPtr handle);

    public static IntPtr FindMainWindowByProcessId(int processId)
    {
        if (processId <= 0)
            return IntPtr.Zero;

        IntPtr best = IntPtr.Zero;
        long bestArea = -1;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            if ((int)pid != processId)
                return true;

            if (!GetClientRect(hwnd, out var rect))
                return true;

            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;
            if (w < 64 || h < 64)
                return true;

            var area = (long)w * h;
            if (area > bestArea)
            {
                bestArea = area;
                best = hwnd;
            }
            return true;
        }, IntPtr.Zero);

        return best;
    }

    public static bool TryGetClientBounds(int processId, out GameClientBounds bounds)
    {
        bounds = default;
        var hwnd = FindMainWindowByProcessId(processId);
        if (hwnd == IntPtr.Zero)
            return false;

        if (IsIconic(hwnd))
        {
            bounds = new GameClientBounds(hwnd, 0, 0, 0, 0, 0, 0, IsMinimized: true);
            return true;
        }

        if (!GetClientRect(hwnd, out var clientRect))
            return false;

        var widthPx = clientRect.Right - clientRect.Left;
        var heightPx = clientRect.Bottom - clientRect.Top;
        if (widthPx <= 1 || heightPx <= 1)
            return false;

        var topLeft = new POINT { X = 0, Y = 0 };
        if (!ClientToScreen(hwnd, ref topLeft))
            return false;

        var dpi = GetWindowDpiSafe(hwnd);
        var scale = dpi / 96.0;
        bounds = new GameClientBounds(
            Handle: hwnd,
            LeftDip: topLeft.X / scale,
            TopDip: topLeft.Y / scale,
            WidthDip: widthPx / scale,
            HeightDip: heightPx / scale,
            PixelWidth: widthPx,
            PixelHeight: heightPx,
            IsMinimized: false);
        return true;
    }

    /// <summary>释放正在进行的 WGC 窗口采集会话（游戏断开或关闭预览时调用）。</summary>
    public static void StopCaptureSession()
    {
        lock (WgcSync)
            StopWgcSessionLocked();
    }

    /// <summary>
    /// 抓取目标游戏客户区画面用于面板/放大窗口实时预览（返回已冻结的 BitmapSource，可安全跨线程传递到 WPF）。
    /// 当 WGC 正常运行且画面暂无新帧时返回 null（调用方应保留上一帧不闪烁）。
    /// </summary>
    public static BitmapSource CaptureClientFrame(int processId, int maxWidth = 720, bool forceRefresh = false)
    {
        var hwnd = FindMainWindowByProcessId(processId);
        if (hwnd == IntPtr.Zero || IsIconic(hwnd))
            return null;

        return CaptureWindowHandle(hwnd, maxWidth, forceRefresh);
    }

    /// <summary>直接按窗口句柄抓取客户区画面（便于对任意窗口进行实时捕获与测试）。</summary>
    public static BitmapSource CaptureWindowHandle(IntPtr hwnd, int maxWidth = 720, bool forceRefresh = false)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || IsIconic(hwnd))
            return null;

        // 1. 首选 Windows Graphics Capture (D3D11)：支持 DX12 / Unreal 5 / Unity / 无边框 / 被遮挡窗口
        if (TryCaptureViaWgc(hwnd, maxWidth, forceRefresh, out var wgcFrame, out var wgcActiveNoNewFrame))
            return wgcFrame;

        if (wgcActiveNoNewFrame)
            return null;

        // 2. 回退 GDI：先试 PrintWindow(PW_RENDERFULLCONTENT)，若全黑或失败则回退桌面 Screen BitBlt
        return CaptureViaGdiWithFallback(hwnd, maxWidth);
    }

    private static bool TryCaptureViaWgc(
        IntPtr hwnd,
        int maxWidth,
        bool forceRefresh,
        out BitmapSource frame,
        out bool activeButNoNewFrame)
    {
        frame = null;
        activeButNoNewFrame = false;

        lock (WgcSync)
        {
            if (!EnsureWgcLoadedLocked())
                return false;

            if (_wgcSession != IntPtr.Zero && _wgcHwnd != hwnd)
                StopWgcSessionLocked();

            if (_wgcSession == IntPtr.Zero)
            {
                _wgcSession = _wgcStart(hwnd);
                if (_wgcSession == IntPtr.Zero)
                    return false;

                _wgcHwnd = hwnd;
                _wgcLastSeq = 0;
                _wgcDeliveredAnyFrame = false;
                _wgcSessionStartUtc = DateTime.UtcNow;
            }

            var querySeq = forceRefresh ? 0UL : _wgcLastSeq;
            var status = CopyWgcFrameLocked(querySeq, maxWidth, out var w, out var h, out var seq);
            if (status == -1)
            {
                StopWgcSessionLocked();
                return false;
            }

            if (status == 0)
            {
                // 若 WGC 已经成功输出过帧，说明当前仅是画面未刷新，保留上一帧即可
                if (_wgcDeliveredAnyFrame)
                {
                    activeButNoNewFrame = true;
                    return false;
                }

                // 刚启动不到 600ms 等待首帧到达，超过 600ms 仍无帧时允许回退 GDI
                if ((DateTime.UtcNow - _wgcSessionStartUtc).TotalMilliseconds < 600)
                {
                    activeButNoNewFrame = true;
                    return false;
                }
                return false;
            }

            if (status == 1 && w > 0 && h > 0)
            {
                _wgcLastSeq = seq;
                _wgcDeliveredAnyFrame = true;
                var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, _wgcScratch, w * 4);
                bmp.Freeze();
                frame = bmp;
                return true;
            }
        }

        return false;
    }

    private static unsafe int CopyWgcFrameLocked(ulong lastSeq, int maxWidth, out int width, out int height, out ulong seq)
    {
        width = 0;
        height = 0;
        seq = 0;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (_wgcScratch.Length == 0)
                _wgcScratch = new byte[Math.Max(1, maxWidth) * Math.Max(1, maxWidth) * 4];

            fixed (byte* ptr = _wgcScratch)
            {
                var status = _wgcTryCopy(_wgcSession, lastSeq, maxWidth, (IntPtr)ptr, _wgcScratch.Length, out width, out height, out seq);
                if (status == 2 && width > 0 && height > 0)
                {
                    var needed = width * height * 4;
                    if (needed > _wgcScratch.Length)
                        _wgcScratch = new byte[needed];
                    continue;
                }
                return status;
            }
        }

        return 0;
    }

    private static bool EnsureWgcLoadedLocked()
    {
        if (_wgcLoadAttempted)
            return _wgcModule != IntPtr.Zero && _wgcStart != null && _wgcTryCopy != null && _wgcStop != null;

        _wgcLoadAttempted = true;
        try
        {
            var payloadRoot = UnityGameInjector.ResolveDefaultPayloadRoot();
            var candidates = new[]
            {
                Path.Combine(payloadRoot, "MultiFunPlayer.WindowCapture.dll"),
                Path.Combine(AppContext.BaseDirectory, "Assets", "GameBridge", "MultiFunPlayer.WindowCapture.dll"),
                Path.Combine(AppContext.BaseDirectory, "MultiFunPlayer.WindowCapture.dll"),
            };

            foreach (var path in candidates)
            {
                if (!File.Exists(path))
                    continue;

                if (NativeLibrary.TryLoad(path, out var mod))
                {
                    if (NativeLibrary.TryGetExport(mod, "WgcStartCapture", out var pStart)
                        && NativeLibrary.TryGetExport(mod, "WgcTryCopyLatestFrame", out var pCopy)
                        && NativeLibrary.TryGetExport(mod, "WgcStopCapture", out var pStop))
                    {
                        _wgcModule = mod;
                        _wgcStart = Marshal.GetDelegateForFunctionPointer<WgcStartCaptureDelegate>(pStart);
                        _wgcTryCopy = Marshal.GetDelegateForFunctionPointer<WgcTryCopyLatestFrameDelegate>(pCopy);
                        _wgcStop = Marshal.GetDelegateForFunctionPointer<WgcStopCaptureDelegate>(pStop);
                        return true;
                    }

                    NativeLibrary.Free(mod);
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static void StopWgcSessionLocked()
    {
        if (_wgcSession != IntPtr.Zero)
        {
            try { _wgcStop?.Invoke(_wgcSession); } catch { }
            _wgcSession = IntPtr.Zero;
        }
        _wgcHwnd = IntPtr.Zero;
        _wgcLastSeq = 0;
        _wgcDeliveredAnyFrame = false;
    }

    private static BitmapSource CaptureViaGdiWithFallback(IntPtr hwnd, int maxWidth)
    {
        if (!GetClientRect(hwnd, out var clientRect))
            return null;

        var cw = clientRect.Right - clientRect.Left;
        var ch = clientRect.Bottom - clientRect.Top;
        if (cw <= 8 || ch <= 8)
            return null;

        var dstW = (cw > maxWidth && maxWidth > 64) ? maxWidth : cw;
        var dstH = dstW == cw ? ch : Math.Max(1, (int)Math.Round(ch * (dstW / (double)cw)));

        // 1) PrintWindow(PW_CLIENTONLY | PW_RENDERFULLCONTENT)
        var bmp = TryCapturePrintWindow(hwnd, cw, ch, dstW, dstH, fullWindowCrop: false);
        if (bmp != null)
            return bmp;

        // 2) PrintWindow(PW_RENDERFULLCONTENT) 整窗后裁剪客户区（部分 DX11 窗口仅整窗标志有效）
        bmp = TryCapturePrintWindow(hwnd, cw, ch, dstW, dstH, fullWindowCrop: true);
        if (bmp != null)
            return bmp;

        // 3) 桌面 Screen DC BitBlt（对所有屏幕上可见的 DX12/DX11/Vulkan/OpenGL 游戏窗口均有效）
        return TryCaptureDesktopBitBlt(hwnd, cw, ch, dstW, dstH);
    }

    private static BitmapSource TryCapturePrintWindow(IntPtr hwnd, int cw, int ch, int dstW, int dstH, bool fullWindowCrop)
    {
        int srcW = cw, srcH = ch, cropX = 0, cropY = 0;
        if (fullWindowCrop)
        {
            if (!GetWindowRect(hwnd, out var winRc))
                return null;
            var pt = new POINT { X = 0, Y = 0 };
            if (!ClientToScreen(hwnd, ref pt))
                return null;
            srcW = winRc.Right - winRc.Left;
            srcH = winRc.Bottom - winRc.Top;
            cropX = Math.Max(0, pt.X - winRc.Left);
            cropY = Math.Max(0, pt.Y - winRc.Top);
            if (srcW < cropX + cw || srcH < cropY + ch)
                return null;
        }

        var hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero)
            return null;

        var hdcMem = CreateCompatibleDC(hdcScreen);
        var hBmp = CreateCompatibleBitmap(hdcScreen, srcW, srcH);
        var hOld = SelectObject(hdcMem, hBmp);
        try
        {
            var flags = fullWindowCrop ? PW_RENDERFULLCONTENT : (PW_CLIENTONLY | PW_RENDERFULLCONTENT);
            if (!PrintWindow(hwnd, hdcMem, flags))
                return null;

            return ExtractNonBlackBitmapSource(hdcScreen, hdcMem, cropX, cropY, cw, ch, dstW, dstH);
        }
        catch
        {
            return null;
        }
        finally
        {
            SelectObject(hdcMem, hOld);
            DeleteObject(hBmp);
            DeleteDC(hdcMem);
            ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    private static BitmapSource TryCaptureDesktopBitBlt(IntPtr hwnd, int cw, int ch, int dstW, int dstH)
    {
        var origin = new POINT { X = 0, Y = 0 };
        if (!ClientToScreen(hwnd, ref origin))
            return null;

        var hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero)
            return null;

        try
        {
            return ExtractNonBlackBitmapSource(hdcScreen, hdcScreen, origin.X, origin.Y, cw, ch, dstW, dstH, useCaptureBlt: true);
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    private static BitmapSource ExtractNonBlackBitmapSource(
        IntPtr hdcRef,
        IntPtr hdcSrc,
        int srcX,
        int srcY,
        int srcW,
        int srcH,
        int dstW,
        int dstH,
        bool useCaptureBlt = false)
    {
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = dstW,
                biHeight = -dstH, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
            },
        };

        var hdcDst = CreateCompatibleDC(hdcRef);
        var hDib = CreateDIBSection(hdcRef, ref bmi, DIB_RGB_COLORS, out var bitsPtr, IntPtr.Zero, 0);
        if (hDib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
        {
            if (hDib != IntPtr.Zero) DeleteObject(hDib);
            DeleteDC(hdcDst);
            return null;
        }

        var hOld = SelectObject(hdcDst, hDib);
        try
        {
            var rop = useCaptureBlt ? (SRCCOPY | CAPTUREBLT) : SRCCOPY;
            bool ok;
            if (srcW == dstW && srcH == dstH)
            {
                ok = BitBlt(hdcDst, 0, 0, dstW, dstH, hdcSrc, srcX, srcY, rop);
            }
            else
            {
                SetStretchBltMode(hdcDst, 4); // HALFTONE
                ok = StretchBlt(hdcDst, 0, 0, dstW, dstH, hdcSrc, srcX, srcY, srcW, srcH, rop);
            }

            if (!ok)
                return null;

            var byteCount = dstW * dstH * 4;
            var pixels = new byte[byteCount];
            Marshal.Copy(bitsPtr, pixels, 0, byteCount);

            if (IsImageAllBlack(pixels, dstW, dstH))
                return null;

            var bmp = BitmapSource.Create(dstW, dstH, 96, 96, PixelFormats.Bgr32, null, pixels, dstW * 4);
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            SelectObject(hdcDst, hOld);
            DeleteObject(hDib);
            DeleteDC(hdcDst);
        }
    }

    private static bool IsImageAllBlack(byte[] bgra, int w, int h)
    {
        // 均匀抽检 8x8 = 64 个像素点，若全部为极暗纯黑则判定 GDI 抓到了 DX 黑屏
        int nonBlack = 0;
        for (int gy = 1; gy <= 8; gy++)
        {
            int y = Math.Clamp((h * gy) / 9, 0, h - 1);
            for (int gx = 1; gx <= 8; gx++)
            {
                int x = Math.Clamp((w * gx) / 9, 0, w - 1);
                int off = (y * w + x) * 4;
                if (bgra[off] > 3 || bgra[off + 1] > 3 || bgra[off + 2] > 3)
                {
                    nonBlack++;
                    if (nonBlack >= 2)
                        return false;
                }
            }
        }
        return true;
    }

    private static double GetWindowDpiSafe(IntPtr hwnd)
    {
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            if (dpi >= 48 && dpi <= 480)
                return dpi;
        }
        catch { }

        return 96.0;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);
}
