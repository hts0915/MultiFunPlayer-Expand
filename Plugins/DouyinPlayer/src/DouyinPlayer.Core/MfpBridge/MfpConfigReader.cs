using Newtonsoft.Json.Linq;

namespace DouyinPlayer.Core.MfpBridge;

internal static class MfpConfigReader
{
    public static Folder[] Libraries(string root)
    {
        var path = Path.Combine(root, "MultiFunPlayer.config.json");
        if (!File.Exists(path)) return [];
        var config = JObject.Parse(File.ReadAllText(path));
        return config.SelectToken("Script.Repositories.Local.ScriptLibraries")?
            .Where(v => !string.IsNullOrWhiteSpace((string?)v["Directory"]))
            .Select(v => new Folder(Path.GetFullPath((string)v["Directory"]!, root), (bool?)v["Recursive"] ?? false))
            .ToArray() ?? [];
    }
}
