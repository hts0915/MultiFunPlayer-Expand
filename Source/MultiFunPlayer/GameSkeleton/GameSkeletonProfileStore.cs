using Newtonsoft.Json;
using NLog;
using System.IO;

namespace MultiFunPlayer.GameSkeleton;

internal sealed class SavedAxisBindingRecord
{
    public string AxisName { get; set; } = "L0";
    public string Skeleton { get; set; } = string.Empty;
    public string BoneName { get; set; } = string.Empty;
    public List<string> AncestorChain { get; set; } = [];
    public string ReferenceBoneName { get; set; } = string.Empty;
    public List<string> ReferenceAncestorChain { get; set; } = [];
    public MotionProjectionMode ProjectionMode { get; set; } = MotionProjectionMode.AutoPrincipal;
    public bool Invert { get; set; }
    public double Smoothness { get; set; } = 0.45;
    public double Gain { get; set; } = 1.0;
    public double MinOutput { get; set; } = 0.05;
    public double MaxOutput { get; set; } = 0.95;
}

internal sealed class GameSkeletonSceneProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string GameKey { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string SceneName { get; set; } = string.Empty;
    public string PrimarySkeleton { get; set; } = string.Empty;
    public List<string> BoneFingerprint { get; set; } = [];
    public List<SavedAxisBindingRecord> Bindings { get; set; } = [];
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 游戏场景骨架绑定存档库：
/// 通过「游戏名 + 场景名 + 骨架名称集合指纹 + 骨骼祖先链」识别场景并自动恢复多轴骨骼绑定，
/// 避免依赖每次启动/切场景都会变化的临时节点编号。
/// </summary>
internal sealed class GameSkeletonProfileStore
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly string _filePath;
    private readonly object _sync = new();
    private List<GameSkeletonSceneProfile> _profiles = [];

    public GameSkeletonProfileStore(string filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(AppContext.BaseDirectory, "GameSkeletonProfiles.json")
            : filePath;
        Load();
    }

    public IReadOnlyList<GameSkeletonSceneProfile> GetProfilesForGame(string gameKey)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(gameKey))
                return _profiles.OrderByDescending(p => p.UpdatedAtUtc).ToList();

            return _profiles
                .Where(p => string.Equals(p.GameKey, gameKey, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.UpdatedAtUtc)
                .ToList();
        }
    }

    public GameSkeletonSceneProfile SaveProfile(
        string gameKey,
        string name,
        SkeletonSnapshot snapshot,
        IEnumerable<AxisBindingConfig> bindings)
    {
        if (snapshot == null)
            throw new ArgumentNullException(nameof(snapshot));

        var boundList = bindings.Where(b => b.IsBound).ToList();
        if (boundList.Count == 0)
            return null;

        var primarySkeleton = boundList[0].BoundSkeleton;
        var fingerprint = BuildFingerprint(snapshot.Nodes, primarySkeleton);
        var records = new List<SavedAxisBindingRecord>(boundList.Count);
        foreach (var b in boundList)
        {
            var chain = BuildAncestorChain(snapshot.Nodes, b.BoundNodeOrder);
            var refChain = b.ReferenceNodeOrder >= 0 ? BuildAncestorChain(snapshot.Nodes, b.ReferenceNodeOrder) : [];
            records.Add(new SavedAxisBindingRecord
            {
                AxisName = b.AxisName,
                Skeleton = b.BoundSkeleton,
                BoneName = b.BoundNodeName,
                AncestorChain = chain,
                ReferenceBoneName = b.ReferenceNodeName,
                ReferenceAncestorChain = refChain,
                ProjectionMode = b.ProjectionMode,
                Invert = b.Invert,
                Smoothness = b.Smoothness,
                Gain = b.Gain,
                MinOutput = b.MinOutput,
                MaxOutput = b.MaxOutput,
            });
        }

        var normalizedGame = NormalizeGameKey(gameKey, snapshot.GameName);
        var profileName = string.IsNullOrWhiteSpace(name)
            ? BuildDefaultProfileName(normalizedGame, snapshot.SceneName, boundList[0].BoundNodeName)
            : name.Trim();

        lock (_sync)
        {
            var existing = _profiles.FirstOrDefault(p =>
                string.Equals(p.GameKey, normalizedGame, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                existing.SceneName = snapshot.SceneName;
                existing.PrimarySkeleton = primarySkeleton;
                existing.BoneFingerprint = fingerprint;
                existing.Bindings = records;
                existing.UpdatedAtUtc = DateTime.UtcNow;
                SaveLocked();
                return existing;
            }

            var created = new GameSkeletonSceneProfile
            {
                GameKey = normalizedGame,
                Name = profileName,
                SceneName = snapshot.SceneName,
                PrimarySkeleton = primarySkeleton,
                BoneFingerprint = fingerprint,
                Bindings = records,
                UpdatedAtUtc = DateTime.UtcNow,
            };
            _profiles.Add(created);
            SaveLocked();
            return created;
        }
    }

    public bool DeleteProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
            return false;

        lock (_sync)
        {
            var removed = _profiles.RemoveAll(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
                SaveLocked();
            return removed;
        }
    }

    /// <summary>
    /// 尝试根据当前骨骼快照匹配唯一高置信度存档。若有多个模糊候选返回 null，避免误绑定。
    /// </summary>
    public GameSkeletonSceneProfile FindBestMatch(string gameKey, SkeletonSnapshot snapshot)
    {
        if (snapshot == null || snapshot.Nodes.Count == 0)
            return null;

        var normalizedGame = NormalizeGameKey(gameKey, snapshot.GameName);
        var liveNames = new HashSet<string>(snapshot.Nodes.Select(n => n.Name).Where(n => !string.IsNullOrEmpty(n)), StringComparer.OrdinalIgnoreCase);
        if (liveNames.Count == 0)
            return null;

        List<GameSkeletonSceneProfile> candidates;
        lock (_sync)
        {
            candidates = _profiles
                .Where(p => string.Equals(p.GameKey, normalizedGame, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (candidates.Count == 0)
            return null;

        var scored = new List<(GameSkeletonSceneProfile Profile, double Score, int MatchedCount)>();
        foreach (var profile in candidates)
        {
            if (profile.BoneFingerprint.Count == 0)
                continue;

            int matched = 0;
            foreach (var name in profile.BoneFingerprint)
            {
                if (liveNames.Contains(name))
                    matched++;
            }

            var denom = Math.Min(profile.BoneFingerprint.Count, liveNames.Count);
            if (denom == 0)
                continue;

            var overlap = (double)matched / denom;
            var sceneBonus = !string.IsNullOrEmpty(profile.SceneName)
                && string.Equals(profile.SceneName, snapshot.SceneName, StringComparison.OrdinalIgnoreCase)
                ? 0.08
                : 0.0;

            var totalScore = overlap + sceneBonus;
            // 确保至少 75% 指纹吻合且主绑定节点能唯一解析
            if (overlap >= 0.75 && profile.Bindings.Any(b => ResolveNode(snapshot.Nodes, b.Skeleton, b.BoneName, b.AncestorChain) != null))
                scored.Add((profile, totalScore, matched));
        }

        if (scored.Count == 0)
            return null;

        scored.Sort((a, b) =>
        {
            var c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : b.MatchedCount.CompareTo(a.MatchedCount);
        });

        // 两个候选分数极其接近时拒绝猜测
        if (scored.Count >= 2 && Math.Abs(scored[0].Score - scored[1].Score) < 0.02 && scored[0].MatchedCount == scored[1].MatchedCount)
            return null;

        return scored[0].Profile;
    }

    public static List<string> BuildAncestorChain(IReadOnlyList<SkeletonNode> nodes, int nodeOrder)
    {
        var chain = new List<string>();
        if (nodes == null || nodeOrder < 0)
            return chain;

        var map = new Dictionary<int, SkeletonNode>(nodes.Count);
        foreach (var n in nodes)
            map[n.Order] = n;

        var visited = new HashSet<int>();
        var curOrder = nodeOrder;
        int guard = 0;
        while (curOrder >= 0 && guard++ < 48 && visited.Add(curOrder) && map.TryGetValue(curOrder, out var node))
        {
            chain.Add(node.Name);
            curOrder = node.ParentOrder;
        }

        chain.Reverse();
        return chain;
    }

    public static SkeletonNode ResolveNode(
        IReadOnlyList<SkeletonNode> nodes,
        string expectedSkeleton,
        string boneName,
        IReadOnlyList<string> expectedChain)
    {
        if (nodes == null || nodes.Count == 0 || string.IsNullOrWhiteSpace(boneName))
            return null;

        var sameName = nodes
            .Where(n => string.Equals(n.Name, boneName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (sameName.Count == 0)
            return null;

        if (sameName.Count == 1)
            return sameName[0];

        // 优先精确匹配祖先链 + 骨架名
        if (expectedChain is { Count: > 0 })
        {
            var exactChain = sameName.Where(n =>
            {
                var actual = BuildAncestorChain(nodes, n.Order);
                return actual.Count == expectedChain.Count
                    && actual.Zip(expectedChain, (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)).All(x => x);
            }).ToList();

            if (exactChain.Count == 1)
                return exactChain[0];

            if (exactChain.Count > 1 && !string.IsNullOrEmpty(expectedSkeleton))
            {
                var bySkel = exactChain.Where(n => string.Equals(n.Skeleton, expectedSkeleton, StringComparison.OrdinalIgnoreCase)).ToList();
                if (bySkel.Count == 1)
                    return bySkel[0];
            }
        }

        if (!string.IsNullOrEmpty(expectedSkeleton))
        {
            var sameSkel = sameName.Where(n => string.Equals(n.Skeleton, expectedSkeleton, StringComparison.OrdinalIgnoreCase)).ToList();
            if (sameSkel.Count == 1)
                return sameSkel[0];
        }

        return null;
    }

    public static List<string> BuildFingerprint(IReadOnlyList<SkeletonNode> nodes, string skeleton)
    {
        if (nodes == null || nodes.Count == 0)
            return [];

        IEnumerable<SkeletonNode> source = nodes;
        if (!string.IsNullOrWhiteSpace(skeleton))
        {
            var matching = nodes.Where(n => string.Equals(n.Skeleton, skeleton, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matching.Count >= 3)
                source = matching;
        }

        return source
            .Select(n => n.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Take(256)
            .ToList();
    }

    public static string NormalizeGameKey(string explicitKey, string fallbackProductName)
    {
        var raw = !string.IsNullOrWhiteSpace(explicitKey) ? explicitKey : fallbackProductName;
        return string.IsNullOrWhiteSpace(raw) ? "unknown-game" : raw.Trim();
    }

    private static string BuildDefaultProfileName(string gameKey, string sceneName, string boneName)
    {
        var scene = string.IsNullOrWhiteSpace(sceneName) ? "场景" : sceneName;
        return $"{scene} · {boneName}";
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath))
                return;

            var json = File.ReadAllText(_filePath);
            var list = JsonConvert.DeserializeObject<List<GameSkeletonSceneProfile>>(json);
            if (list != null)
                _profiles = list;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "读取游戏骨架存档失败: {0}", _filePath);
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonConvert.SerializeObject(_profiles, Formatting.Indented);
            File.WriteAllText(_filePath, json);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "保存游戏骨架存档失败: {0}", _filePath);
        }
    }
}
