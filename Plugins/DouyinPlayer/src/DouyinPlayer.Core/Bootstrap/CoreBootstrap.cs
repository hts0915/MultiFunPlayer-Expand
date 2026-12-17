using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace DouyinPlayer.Core.Bootstrap;

public static class CoreBootstrap
{
    internal static readonly string Folder = Path.GetDirectoryName(typeof(CoreBootstrap).Assembly.Location)!;
    private static readonly Lazy<nint> Mpv = new(() => NativeLibrary.Load(Path.Combine(Folder, "native", "libmpv-2.dll")));
    static CoreBootstrap()
    {
        var assembly = typeof(CoreBootstrap).Assembly;
        NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => name == "libmpv-2.dll" ? Mpv.Value : 0);
        AssemblyLoadContext.GetLoadContext(assembly)!.Resolving += (context, name) =>
        {
            var file = Path.Combine(Folder, name.Name + ".dll");
            return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        };
    }
    public static void EnsureInitialized() { }

    internal static bool HostChanged()
    {
        var file = Path.Combine(Folder, "host-fingerprint.txt");
        if (!File.Exists(file)) return false;
        using var stream = File.OpenRead(typeof(DeviceAxis).Assembly.Location);
        return !File.ReadAllText(file).Trim().Equals(Convert.ToHexString(SHA256.HashData(stream)), StringComparison.OrdinalIgnoreCase);
    }
}
