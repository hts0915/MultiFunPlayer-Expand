using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DouyinPlayer.Core.UI;

internal sealed class OverlaySyncHelper : IDisposable
{
    readonly Window main, overlay;
    readonly FrameworkElement viewport;
    Rect last;
    bool syncing;
    [DllImport("user32")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32")] static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size, L, T, R, B, WL, WT, WR, WB, Flags; }

    public static void Fullscreen(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info))
            SetWindowPos(hwnd, 0, info.L, info.T, info.R - info.L, info.B - info.T, 0x14);
    }

    internal OverlaySyncHelper(Window main, FrameworkElement viewport, Window overlay)
    {
        this.main = main; this.overlay = overlay; this.viewport = viewport;
        overlay.Owner = main;
        main.LocationChanged += Sync;
        main.SizeChanged += Sync;
        main.StateChanged += Sync;
        main.Activated += Sync;
        main.IsVisibleChanged += Visibility;
        main.DpiChanged += Dpi;
        viewport.LayoutUpdated += Sync;
        Sync(null, EventArgs.Empty);
    }
    void Dpi(object sender, DpiChangedEventArgs args) { last = Rect.Empty; main.Dispatcher.InvokeAsync(() => Sync(null, args)); }
    void Visibility(object sender, DependencyPropertyChangedEventArgs args) => Sync(null, EventArgs.Empty);
    void Sync(object? sender, EventArgs e)
    {
        if (syncing) return;
        syncing = true;
        try
        {
            if (!main.IsVisible || main.WindowState == WindowState.Minimized || PresentationSource.FromVisual(viewport) == null)
            {
                if (overlay.IsVisible) overlay.Hide();
                return;
            }
            var bounds = new Rect(viewport.PointToScreen(new()), viewport.PointToScreen(new(viewport.ActualWidth, viewport.ActualHeight)));
            if (bounds.Width < 1 || bounds.Height < 1 || (bounds == last && overlay.IsVisible)) return;
            last = bounds;
            var hwnd = new WindowInteropHelper(overlay).EnsureHandle();
            // Both corners and SetWindowPos use physical pixels, including on monitors with different DPI.
            SetWindowPos(hwnd, 0, (int)bounds.X, (int)bounds.Y, (int)Math.Round(bounds.Width), (int)Math.Round(bounds.Height), 0x14);
            if (!overlay.IsVisible) overlay.Show();
        }
        finally { syncing = false; }
    }
    public void Dispose()
    {
        syncing = true;
        main.LocationChanged -= Sync;
        main.SizeChanged -= Sync;
        main.StateChanged -= Sync;
        main.Activated -= Sync;
        main.IsVisibleChanged -= Visibility;
        main.DpiChanged -= Dpi;
        viewport.LayoutUpdated -= Sync;
    }
}
