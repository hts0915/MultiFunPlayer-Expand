using System.Runtime.InteropServices;
using System.Globalization;
using Utf8 = System.Runtime.InteropServices.MarshalAsAttribute;

namespace DouyinPlayer.Core.Playback;

internal enum Format { None, Text, Osd, Flag, Int64, Double }

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEvent
{
    internal int Id, Error;
    internal ulong Cookie;
    internal nint Data;
}

internal static class MpvNative
{
    const string Lib = "libmpv-2.dll";
    const UnmanagedType Str = UnmanagedType.LPUTF8Str;
    [DllImport(Lib)] internal static extern nint mpv_create();
    [DllImport(Lib)] internal static extern int mpv_initialize(nint h);
    [DllImport(Lib)] internal static extern void mpv_terminate_destroy(nint h);
    [DllImport(Lib)] internal static extern void mpv_wakeup(nint h);
    [DllImport(Lib)] internal static extern int mpv_set_option_string(nint h, [Utf8(Str)] string name, [Utf8(Str)] string value);
    [DllImport(Lib)] internal static extern int mpv_set_property_string(nint h, [Utf8(Str)] string name, [Utf8(Str)] string value);
    [DllImport(Lib)] internal static extern int mpv_set_property(nint h, [Utf8(Str)] string name, Format type, ref double value);
    [DllImport(Lib)] internal static extern int mpv_get_property(nint h, [Utf8(Str)] string name, Format type, out double value);
    [DllImport(Lib)] internal static extern nint mpv_get_property_string(nint h, [Utf8(Str)] string name);
    [DllImport(Lib)] internal static extern void mpv_free(nint data);
    [DllImport(Lib)] internal static extern int mpv_command(nint h, nint[] args);
    [DllImport(Lib)] internal static extern int mpv_command_async(nint h, ulong id, nint[] args);
    [DllImport(Lib)] internal static extern int mpv_observe_property(nint h, ulong id, [Utf8(Str)] string name, Format type);
    [DllImport(Lib)] internal static extern nint mpv_wait_event(nint h, double seconds);
    [DllImport(Lib)] internal static extern nint mpv_error_string(int code);

    internal static void Check(int code, string action)
    {
        if (code < 0) throw new InvalidOperationException($"{action} · {Marshal.PtrToStringUTF8(mpv_error_string(code))}");
    }

    internal static string Number(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);
    internal static string Get(nint h, string name)
    {
        var p = mpv_get_property_string(h, name);
        try { return Marshal.PtrToStringUTF8(p) ?? ""; }
        finally { if (p != 0) mpv_free(p); }
    }

    internal static double Read(nint h, string name) =>
        mpv_get_property(h, name, Format.Double, out var value) >= 0 && double.IsFinite(value) ? value : 0;

    internal static void Command(nint h, params string[] args)
    {
        var argv = new nint[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++) argv[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            Check(mpv_command(h, argv), args[0]);
        }
        finally { foreach (var p in argv) Marshal.FreeCoTaskMem(p); }
    }

    internal static nint Create(Dictionary<string, string> options)
    {
        CoreBootstrap.EnsureInitialized();
        var h = mpv_create();
        if (h == 0) throw new InvalidOperationException("无法创建 libmpv 实例");
        try
        {
            options["config"] = options["load-scripts"] = options["ytdl"] = options["osc"] = "no";
            options["idle"] = "yes";
            foreach (var (key, value) in options) Check(mpv_set_option_string(h, key, value), key);
            Check(mpv_initialize(h), "初始化 libmpv");
            return h;
        }
        catch { mpv_terminate_destroy(h); throw; }
    }

    internal static MpvEvent Wait(nint h, double timeout) => Marshal.PtrToStructure<MpvEvent>(mpv_wait_event(h, timeout));
}
