using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DouyinPlayer.Core.Playback;

public sealed class MpvVideoHost : HwndHost
{
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowEx(int ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint module, nint param);
    [DllImport("user32")] static extern bool DestroyWindow(nint hwnd);

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        var handle = CreateWindowEx(0, "STATIC", "", 0x56000004, 0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (handle == 0) throw new System.ComponentModel.Win32Exception();
        return new(this, handle);
    }
    protected override void DestroyWindowCore(HandleRef hwnd) => DestroyWindow(hwnd.Handle);
}
