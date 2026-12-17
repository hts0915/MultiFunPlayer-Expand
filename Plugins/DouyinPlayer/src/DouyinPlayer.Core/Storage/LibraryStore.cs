using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace DouyinPlayer.Core.Storage;

// Mutations and snapshots are confined to the UI dispatcher. Disk writes are ordered on a single task chain.
internal sealed class LibraryStore
{
    static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();
    static readonly JsonSerializerSettings Json = new() { ContractResolver = new CamelCasePropertyNamesContractResolver { NamingStrategy = new CamelCaseNamingStrategy { ProcessDictionaryKeys = false } } };
    readonly string root;
    readonly HashSet<string> damaged = [];
    Task writer = Task.CompletedTask;
    bool pending, indexDirty, settingsDirty;
    long lastWrite;
    public UserData Data { get; }
    public AppSettings Settings { get; }
    public IndexData Index { get; }
    public string ThumbDir => Path.Combine(root, "thumbs");
    public string? Error { get; private set; }

    internal LibraryStore(string root)
    {
        this.root = root;
        Data = Load<UserData>("user-data");
        Settings = Load<AppSettings>("settings");
        Index = Load<IndexData>("library-index");
    }

    T Load<T>(string name) where T : new()
    {
        string path = Path.Combine(root, name + ".json");
        foreach (string file in new[] { path, path + ".bak" })
        {
            if (!File.Exists(file)) continue;
            try
            {
                var item = JsonConvert.DeserializeObject<T>(File.ReadAllText(file), Json) ?? throw new JsonException("空数据");
                if (file != path)
                {
                    Log.Warn("从备份恢复 {0}", name);
                    File.Copy(file, path, true);
                }
                return item;
            }
            catch (Exception e) { Log.Warn(e, "读取失败 {0}", file); }
        }
        if (name != "library-index" && (File.Exists(path) || File.Exists(path + ".bak")))
        {
            damaged.Add(name);
            Error = $"{name}.json 无法读取，已保留原文件并暂停写入";
        }
        return new();
    }

    public void Save(bool progress = false, bool index = false, bool settings = false)
    {
        pending = true;
        indexDirty |= index;
        settingsDirty |= settings;
        if (progress && Environment.TickCount64 - lastWrite < 500) return;
        FlushPending();
    }
    public void FlushPending()
    {
        if (!pending) return;
        pending = false;
        lastWrite = Environment.TickCount64;
        Enqueue("user-data", Data);
        if (indexDirty) Enqueue("library-index", Index);
        if (settingsDirty) Enqueue("settings", Settings);
        indexDirty = settingsDirty = false;
    }
    public void Finish() { FlushPending(); writer.GetAwaiter().GetResult(); }

    void Enqueue(string name, object data)
    {
        if (damaged.Contains(name)) return;
        // Capture immutable snapshots before returning to the dispatcher.
        var snapshot = data is IndexData index
            ? new IndexData { Videos = index.Videos.Select(v => v with { }).ToList() } : null;
        string? json = snapshot == null ? JsonConvert.SerializeObject(data, Json) : null;
        writer = writer.ContinueWith(_ =>
        {
            try
            {
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, name + ".json");
                using (var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    using var output = new StreamWriter(file, leaveOpen: true);
                    output.Write(json ?? JsonConvert.SerializeObject(snapshot, Json));
                    output.Flush();
                    file.Flush(true);
                }
                if (File.Exists(path)) File.Replace(path + ".tmp", path, path + ".bak");
                else File.Move(path + ".tmp", path);
            }
            catch (Exception e) { Error = "保存失败 · " + e.Message; Log.Error(e, "保存失败 {0}", name); }
        }, TaskScheduler.Default);
    }
}
