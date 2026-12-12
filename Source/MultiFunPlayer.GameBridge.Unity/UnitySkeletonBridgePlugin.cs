using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MultiFunPlayer.GameBridge.Unity
{
    [DefaultExecutionOrder(-10000)]
    public sealed class UnitySkeletonBridgePlugin : MonoBehaviour
    {
        private const int DefaultDataPort = 8910;
        private const int DefaultCommandPort = 8911;
        private const int MaxUdpPayloadBytes = 56000;
        private const int MaxTransformNodes = 900;
        private const float ScanIntervalSeconds = 0.25f;

        private static readonly string[] AxisNames = { "L0", "L1", "L2", "R0", "R1", "R2" };
        private static readonly Dictionary<Type, Dictionary<string, MemberInfo>> MemberCache = new Dictionary<Type, Dictionary<string, MemberInfo>>();

        private static Type _canvasType;
        private static bool _canvasTypeResolved;
        private static Type _cubismModelType;
        private static Type _cubismDrawableType;
        private static Type _spriteSkinType;
        private static Type _uiRawImageType;
        private static Type _uiImageType;
        private static Type _uiGraphicType;
        private static Type _dicingImageType;
        private static bool _runtimeTypesResolved;

        private enum NodeKind
        {
            Spine = 0,
            Transform = 1,
            Live2D = 2
        }

        private enum RigMode
        {
            All,
            Auto,
            Spine,
            Transform,
            Live2D
        }

        private sealed class BoneState
        {
            public string Key;
            public string Skeleton;
            public string ShortSkeleton;
            public string Name;
            public string Slot;
            public int Depth;
            public int Order;
            public int ParentOrder = -1;
            public NodeKind Kind;
            public Component Root;
            public Camera Cam;
            public bool IsScreenSpace;
            public bool IsUiGraphic;
            public float BaseScale = 1f;
            public float ToLocal = 1f;
            public object Handle;
            public MeshFilter DeformMesh;
            public Component DeformDrawable;
            public float X;
            public float Y;
            public float Z;
            public float ProjX;
            public float ProjY;
            public float ProjZ;
            public float Sx;
            public float Sy;
            public bool Visible;
            public float Travel;
            public float Rate;
            public bool Seen;
        }

        private struct RigNode
        {
            public string Key;
            public string Group;
            public string ShortGroup;
            public string Name;
            public string Slot;
            public string ParentKey;
            public int Depth;
            public NodeKind Kind;
            public object Handle;
            public Component Root;
            public Camera Cam;
            public bool IsScreenSpace;
            public bool IsUiGraphic;
            public float BaseScale;
            public float LocalScale;
            public MeshFilter DeformMesh;
            public Component DeformDrawable;
            public float X;
            public float Y;
            public float Z;
            public float ProjX;
            public float ProjY;
            public float ProjZ;
        }

        private sealed class AxisPick
        {
            public string Axis = "L0";
            public int Order = -1;
            public string Key = "";
            public string Name = "";
            public int RefOrder = -1;
            public string RefKey = "";
            public float Lo;
            public float Hi;
            public bool IsLive2D;
        }

        private interface IRigSource
        {
            string Name { get; }
            int Count { get; }
            void Scan();
            IEnumerable<RigNode> Read();
        }

        private sealed class SpineRigSource : IRigSource
        {
            private readonly List<Type> _types = new List<Type>();
            private readonly List<Component> _live = new List<Component>();
            private readonly Dictionary<string, string> _boneToSlot = new Dictionary<string, string>();
            private bool _resolved;

            public string Name => "spine";
            public int Count => _live.Count;

            private static bool IsSpineComponent(string name)
            {
                return name == "SkeletonAnimation"
                    || name == "SkeletonRenderer"
                    || name == "SkeletonGraphic"
                    || name == "SkeletonMecanim";
            }

            private bool EnsureTypes()
            {
                if (_resolved && _types.Count > 0)
                    return true;

                _types.Clear();
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch { continue; }

                    for (int i = 0; i < types.Length; i++)
                    {
                        var t = types[i];
                        if (t != null && !t.IsAbstract && IsSpineComponent(t.Name))
                            _types.Add(t);
                    }
                }

                _resolved = true;
                return _types.Count > 0;
            }

            public void Scan()
            {
                _live.Clear();
                if (!EnsureTypes())
                    return;

                for (int i = 0; i < _types.Count; i++)
                {
                    List<Component> found;
                    try { found = FindAll(_types[i]); }
                    catch { continue; }

                    for (int j = 0; j < found.Count; j++)
                    {
                        var comp = found[j];
                        if (comp != null && !_live.Contains(comp))
                            _live.Add(comp);
                    }
                }

                ScanSlots();
            }

            private void ScanSlots()
            {
                _boneToSlot.Clear();
                for (int i = 0; i < _live.Count; i++)
                {
                    var comp = _live[i];
                    if (comp == null)
                        continue;

                    var skeleton = GetMemberValue(comp, "skeleton", "Skeleton");
                    if (skeleton == null || !(GetMemberValue(skeleton, "Slots", "slots") is IEnumerable slots))
                        continue;

                    var path = PathOf(comp.transform);
                    foreach (var slot in slots)
                    {
                        if (slot == null)
                            continue;

                        var slotData = GetMemberValue(slot, "Data", "data");
                        var slotName = slotData != null ? GetMemberValue(slotData, "Name", "name") as string : null;
                        if (string.IsNullOrEmpty(slotName))
                            continue;

                        var bone = GetMemberValue(slot, "Bone", "bone");
                        var boneData = bone != null ? GetMemberValue(bone, "Data", "data") : null;
                        var boneName = boneData != null ? GetMemberValue(boneData, "Name", "name") as string : null;
                        if (string.IsNullOrEmpty(boneName))
                            continue;

                        var key = path + "#" + boneName;
                        if (!_boneToSlot.ContainsKey(key))
                            _boneToSlot[key] = slotName;
                    }
                }
            }

            public IEnumerable<RigNode> Read()
            {
                for (int i = 0; i < _live.Count; i++)
                {
                    var comp = _live[i];
                    if (comp == null)
                        continue;

                    var skeleton = GetMemberValue(comp, "skeleton", "Skeleton");
                    if (skeleton == null || !(GetMemberValue(skeleton, "Bones", "bones") is IEnumerable bones))
                        continue;

                    var path = PathOf(comp.transform);
                    var slash = path.LastIndexOf('/');
                    var shortName = slash >= 0 ? path.Substring(slash + 1) : path;
                    ResolveCanvasProjection(comp, out var cam, out var isScreenSpace);
                    var localScale = SpineLocalScaleFor(comp);

                    foreach (var bone in bones)
                    {
                        if (bone == null)
                            continue;

                        var data = GetMemberValue(bone, "Data", "data");
                        var boneName = data != null ? GetMemberValue(data, "Name", "name") as string : null;
                        if (string.IsNullOrEmpty(boneName))
                            continue;

                        var key = path + "#" + boneName;
                        string parentKey = null;
                        int depth = 0;
                        try
                        {
                            var parent = GetMemberValue(bone, "Parent", "parent");
                            if (parent != null)
                            {
                                var pData = GetMemberValue(parent, "Data", "data");
                                var pName = pData != null ? GetMemberValue(pData, "Name", "name") as string : null;
                                if (!string.IsNullOrEmpty(pName))
                                    parentKey = path + "#" + pName;

                                var cursor = parent;
                                while (cursor != null && depth < 64)
                                {
                                    depth++;
                                    cursor = GetMemberValue(cursor, "Parent", "parent");
                                }
                            }
                        }
                        catch
                        {
                            parentKey = null;
                            depth = 0;
                        }

                        _boneToSlot.TryGetValue(key, out var slotName);
                        yield return new RigNode
                        {
                            Key = key,
                            Group = path,
                            ShortGroup = shortName,
                            Name = boneName,
                            Slot = slotName,
                            ParentKey = parentKey,
                            Depth = depth,
                            Kind = NodeKind.Spine,
                            Handle = bone,
                            Root = comp,
                            Cam = cam,
                            IsScreenSpace = isScreenSpace,
                            BaseScale = 1f,
                            LocalScale = localScale,
                            X = ToFloat(GetMemberValue(bone, "WorldX", "worldX")),
                            Y = ToFloat(GetMemberValue(bone, "WorldY", "worldY")),
                            Z = 0f
                        };
                    }
                }
            }
        }

        private sealed class Live2DRigSource : IRigSource
        {
            private const int MaxModels = 8;
            private const int MaxParamsPerModel = 400;
            private const int MaxTotalParams = 600;
            public const float ValueSpan = 3f;

            private readonly List<Type> _types = new List<Type>();
            private readonly List<Component> _live = new List<Component>();
            private bool _resolved;

            public string Name => "live2d";
            public int Count => _live.Count;

            private bool EnsureTypes()
            {
                if (_resolved && _types.Count > 0)
                    return true;

                _types.Clear();
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch { continue; }

                    for (int i = 0; i < types.Length; i++)
                    {
                        var t = types[i];
                        if (t != null && !t.IsAbstract && t.Name == "CubismModel")
                        {
                            _types.Add(t);
                            if (_cubismModelType == null)
                                _cubismModelType = t;
                        }
                    }
                }

                _resolved = true;
                return _types.Count > 0;
            }

            public void Scan()
            {
                _live.Clear();
                if (!EnsureTypes())
                    return;

                for (int i = 0; i < _types.Count && _live.Count < MaxModels; i++)
                {
                    List<Component> found;
                    try { found = FindAll(_types[i]); }
                    catch { continue; }

                    for (int j = 0; j < found.Count && _live.Count < MaxModels; j++)
                    {
                        var comp = found[j];
                        if (comp == null || _live.Contains(comp))
                            continue;

                        var go = comp.gameObject;
                        if (go != null && go.activeInHierarchy)
                            _live.Add(comp);
                    }
                }
            }

            public static float Normalize(float v, float lo, float hi)
            {
                if (hi - lo <= 1e-6f)
                    return 0f;

                float n = 2f * (v - lo) / (hi - lo) - 1f;
                return Mathf.Clamp(n, -1f, 1f);
            }

            public IEnumerable<RigNode> Read()
            {
                int row = 0;
                int emitted = 0;

                for (int i = 0; i < _live.Count; i++)
                {
                    var comp = _live[i];
                    if (comp == null || !(GetMemberValue(comp, "Parameters", "parameters", "_parameters") is IEnumerable parameters))
                        continue;

                    var path = PathOf(comp.transform);
                    var slash = path.LastIndexOf('/');
                    var shortName = slash >= 0 ? path.Substring(slash + 1) : path;
                    int count = 0;

                    foreach (var p in parameters)
                    {
                        if (p == null)
                            continue;

                        if (++count > MaxParamsPerModel)
                            break;

                        var id = GetMemberValue(p, "Id", "id") as string;
                        if (string.IsNullOrEmpty(id))
                            continue;

                        var lo = ToFloat(GetMemberValue(p, "MinimumValue", "minimumValue"));
                        var hi = ToFloat(GetMemberValue(p, "MaximumValue", "maximumValue"));
                        var val = ToFloat(GetMemberValue(p, "Value", "value"));

                        yield return new RigNode
                        {
                            Key = path + "#" + id,
                            Group = path,
                            ShortGroup = shortName,
                            Name = id,
                            ParentKey = null,
                            Depth = 0,
                            Kind = NodeKind.Live2D,
                            Handle = p,
                            Root = comp,
                            Cam = null,
                            LocalScale = 1f,
                            X = Normalize(val, lo, hi) * ValueSpan,
                            Y = row,
                            Z = 0f
                        };

                        row++;
                        if (++emitted >= MaxTotalParams)
                            yield break;
                    }
                }
            }
        }

        private sealed class TransformRigSource : IRigSource
        {
            private readonly List<Transform> _order = new List<Transform>();
            private readonly Dictionary<Transform, string> _keys = new Dictionary<Transform, string>();
            private readonly Dictionary<Transform, string> _groups = new Dictionary<Transform, string>();
            private readonly Dictionary<Transform, string> _parentKeys = new Dictionary<Transform, string>();
            private readonly Dictionary<Transform, int> _depths = new Dictionary<Transform, int>();
            private readonly Dictionary<Transform, MeshFilter> _deformMeshes = new Dictionary<Transform, MeshFilter>();
            private readonly Dictionary<Transform, Component> _deformDrawables = new Dictionary<Transform, Component>();
            private readonly HashSet<Transform> _uiTransforms = new HashSet<Transform>();
            private readonly Dictionary<Transform, float> _baseScales = new Dictionary<Transform, float>();

            public string Name => "transform";
            public int Count => _order.Count;

            public void Reset()
            {
                _order.Clear();
                _keys.Clear();
                _groups.Clear();
                _parentKeys.Clear();
                _depths.Clear();
                _deformMeshes.Clear();
                _deformDrawables.Clear();
                _uiTransforms.Clear();
                _baseScales.Clear();
            }

            public void Scan()
            {
                PruneDead();
                if (_order.Count < MaxTransformNodes)
                {
                    EnrollCharacterRigs();
                    EnrollUiCgLayers();
                    EnrollSpriteRenderers();
                    EnrollMeshRenderers();
                    EnrollUiFallbackImages();
                }
                ResolveHierarchy();
            }

            private void PruneDead()
            {
                for (int i = _order.Count - 1; i >= 0; i--)
                {
                    var t = _order[i];
                    bool remove = t == null;
                    if (!remove)
                    {
                        try
                        {
                            var go = t.gameObject;
                            if (go == null || !go.activeInHierarchy)
                                remove = true;
                        }
                        catch
                        {
                            remove = true;
                        }
                    }

                    if (remove)
                    {
                        _keys.Remove(t);
                        _groups.Remove(t);
                        _parentKeys.Remove(t);
                        _depths.Remove(t);
                        _deformMeshes.Remove(t);
                        _deformDrawables.Remove(t);
                        _uiTransforms.Remove(t);
                        _baseScales.Remove(t);
                        _order.RemoveAt(i);
                    }
                }
            }

            private static bool IsActive(Component comp)
            {
                if (comp == null) return false;
                try
                {
                    var go = comp.gameObject;
                    return go != null && go.activeInHierarchy;
                }
                catch { return false; }
            }

            private void EnrollCharacterRigs()
            {
                // 1. 最高优先级：当前激活的 3D SkinnedMeshRenderer 骨骼树
                List<Component> skinned = null;
                try { skinned = FindAll(typeof(SkinnedMeshRenderer)); }
                catch { }

                if (skinned != null)
                {
                    for (int i = 0; i < skinned.Count && _order.Count < MaxTransformNodes; i++)
                    {
                        if (!(skinned[i] is SkinnedMeshRenderer smr) || !IsActive(smr))
                            continue;

                        var group = PathOf(smr.transform);
                        if (smr.rootBone != null)
                            Enroll(smr.rootBone, group, false);

                        var bones = smr.bones;
                        if (bones != null)
                        {
                            for (int b = 0; b < bones.Length && _order.Count < MaxTransformNodes; b++)
                                Enroll(bones[b], group, false);
                        }

                        Enroll(smr.transform, group, false);
                    }
                }

                // 2. Unity 2D Animation (SpriteSkin.boneTransforms)
                EnsureRuntimeTypesResolved();
                if (_spriteSkinType != null && _order.Count < MaxTransformNodes)
                {
                    List<Component> skins = null;
                    try { skins = FindAll(_spriteSkinType); }
                    catch { }

                    if (skins != null)
                    {
                        for (int i = 0; i < skins.Count && _order.Count < MaxTransformNodes; i++)
                        {
                            var skin = skins[i];
                            if (!IsActive(skin)) continue;
                            var group = PathOf(skin.transform);
                            if (GetMemberValue(skin, "boneTransforms", "BoneTransforms") is Transform[] bones)
                            {
                                for (int b = 0; b < bones.Length && _order.Count < MaxTransformNodes; b++)
                                    Enroll(bones[b], group, false);
                            }
                            Enroll(skin.transform, group, false);
                        }
                    }
                }

                // 3. Live2D ArtMesh (CubismDrawable) 优先于普通场景静态道具
                if (_cubismDrawableType != null && _order.Count < MaxTransformNodes)
                {
                    List<Component> drawables = null;
                    try { drawables = FindAll(_cubismDrawableType); }
                    catch { }

                    if (drawables != null)
                    {
                        for (int i = 0; i < drawables.Count && _order.Count < MaxTransformNodes; i++)
                        {
                            var d = drawables[i];
                            if (IsActive(d) && !_keys.ContainsKey(d.transform))
                                Enroll(d.transform, GroupOf(d.transform), false);
                        }
                    }
                }
            }

            private void EnrollUiCgLayers()
            {
                EnsureRuntimeTypesResolved();
                // 4. RawImage 与 Utage DicingImage 几乎只用于 CG / 立绘 / 视频图层，优先于静态房建 MeshRenderer
                EnrollActiveUiType(_uiRawImageType, false);
                EnrollActiveUiType(_dicingImageType, false);
            }

            private void EnrollSpriteRenderers()
            {
                List<Component> sprites = null;
                try { sprites = FindAll(typeof(SpriteRenderer)); }
                catch { }

                if (sprites == null)
                    return;

                for (int i = 0; i < sprites.Count && _order.Count < MaxTransformNodes; i++)
                {
                    if (sprites[i] is SpriteRenderer sr && IsActive(sr) && sr.enabled && !_keys.ContainsKey(sr.transform))
                        Enroll(sr.transform, GroupOf(sr.transform), false);
                }
            }

            private void EnrollMeshRenderers()
            {
                List<Component> meshes = null;
                try { meshes = FindAll(typeof(MeshRenderer)); }
                catch { }

                if (meshes == null)
                    return;

                for (int i = 0; i < meshes.Count && _order.Count < MaxTransformNodes; i++)
                {
                    if (meshes[i] is MeshRenderer mr && IsActive(mr) && mr.enabled && !_keys.ContainsKey(mr.transform))
                        Enroll(mr.transform, GroupOf(mr.transform), false);
                }
            }

            private void EnrollUiFallbackImages()
            {
                EnsureRuntimeTypesResolved();
                int nonUiCount = _order.Count - _uiTransforms.Count;
                if (nonUiCount < 16 && _order.Count < MaxTransformNodes)
                {
                    EnrollActiveUiType(_uiImageType, false);
                    if (_order.Count == 0)
                        EnrollActiveUiType(_uiGraphicType, true);
                }
            }

            private void EnrollActiveUiType(Type uiType, bool skipTextComponents)
            {
                if (uiType == null || _order.Count >= MaxTransformNodes)
                    return;

                List<Component> found = null;
                try { found = FindAll(uiType); }
                catch { }

                if (found == null)
                    return;

                for (int i = 0; i < found.Count && _order.Count < MaxTransformNodes; i++)
                {
                    var comp = found[i];
                    if (comp == null)
                        continue;

                    if (skipTextComponents)
                    {
                        var tn = comp.GetType().Name;
                        if (tn.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0
                            || tn.IndexOf("TMP", StringComparison.OrdinalIgnoreCase) >= 0
                            || tn.IndexOf("Caret", StringComparison.OrdinalIgnoreCase) >= 0)
                            continue;
                    }

                    try
                    {
                        var go = comp.gameObject;
                        if (go == null || !go.activeInHierarchy)
                            continue;
                        if (comp is Behaviour beh && !beh.enabled)
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    var t = comp.transform;
                    if (t != null && !_keys.ContainsKey(t))
                        Enroll(t, GroupOf(t), true);
                }
            }

            private void Enroll(Transform t, string group, bool isUiGraphic)
            {
                if (t == null || _keys.ContainsKey(t) || _order.Count >= MaxTransformNodes)
                    return;

                _order.Add(t);
                _keys[t] = PathOf(t);
                _groups[t] = group;
                if (isUiGraphic)
                {
                    _uiTransforms.Add(t);
                    _baseScales[t] = ReadPlanarScale(t);
                }

                EnsureRuntimeTypesResolved();
                var drawable = ResolveCubismDrawable(t);
                if (drawable != null)
                    _deformDrawables[t] = drawable;

                var mf = ResolveDeformMesh(t, drawable != null);
                if (mf != null)
                    _deformMeshes[t] = mf;
            }

            private static Component ResolveCubismDrawable(Transform t)
            {
                if (_cubismDrawableType == null)
                    return null;

                try { return t.GetComponent(_cubismDrawableType); }
                catch { return null; }
            }

            private static MeshFilter ResolveDeformMesh(Transform t, bool hasCubismDrawable)
            {
                try
                {
                    if (!hasCubismDrawable && (_cubismModelType == null || t.GetComponentInParent(_cubismModelType) == null))
                        return null;

                    var mf = t.GetComponent<MeshFilter>();
                    return mf != null && mf.sharedMesh != null ? mf : null;
                }
                catch
                {
                    return null;
                }
            }

            private void ResolveHierarchy()
            {
                for (int i = 0; i < _order.Count; i++)
                {
                    var t = _order[i];
                    if (t == null)
                        continue;

                    string parentKey = null;
                    int depth = 0;
                    var p = t.parent;
                    while (p != null && depth < 64)
                    {
                        if (_keys.TryGetValue(p, out var pk))
                        {
                            if (parentKey == null)
                                parentKey = pk;
                            depth++;
                        }
                        p = p.parent;
                    }

                    _parentKeys[t] = parentKey;
                    _depths[t] = depth;
                }
            }

            private static string GroupOf(Transform t)
            {
                var canvas = GetCanvasInParent(t);
                Transform cur = t;
                Transform p = t.parent;
                int steps = 0;
                while (p != null && steps++ < 64)
                {
                    if (canvas != null && p == canvas.transform)
                        break;
                    cur = p;
                    p = p.parent;
                }
                return PathOf(cur);
            }

            public IEnumerable<RigNode> Read()
            {
                for (int i = 0; i < _order.Count; i++)
                {
                    var t = _order[i];
                    if (t == null)
                        continue;

                    var key = _keys[t];
                    var group = _groups[t];
                    bool isUi = _uiTransforms.Contains(t);
                    if (isUi)
                    {
                        try
                        {
                            if (t.gameObject == null || !t.gameObject.activeInHierarchy)
                                continue;
                        }
                        catch
                        {
                            continue;
                        }
                    }

                    _parentKeys.TryGetValue(t, out var parentKey);
                    _depths.TryGetValue(t, out var depth);
                    _deformMeshes.TryGetValue(t, out var mf);
                    _deformDrawables.TryGetValue(t, out var drawable);

                    Vector3 world;
                    if (!TryLiveDeformCenter(t, drawable, mf, out world))
                        world = t.position;

                    float baseScale = 1f;
                    float zCoord = world.z;
                    if (isUi)
                    {
                        if (!_baseScales.TryGetValue(t, out baseScale) || baseScale <= 1e-5f)
                        {
                            baseScale = ReadPlanarScale(t);
                            _baseScales[t] = baseScale;
                        }
                        // 对 2D UGUI 图层将相对缩放比例编码进 Z，让 HcgMotionManager 等缩放律动自动被 PCA 捕获
                        zCoord = (ReadPlanarScale(t) / baseScale) * 100f;
                    }

                    ResolveCanvasProjection(t, out var cam, out var isScreenSpace);
                    var slash = group.LastIndexOf('/');
                    yield return new RigNode
                    {
                        Key = key,
                        Group = group,
                        ShortGroup = slash >= 0 ? group.Substring(slash + 1) : group,
                        Name = t.name ?? "",
                        ParentKey = parentKey,
                        Depth = depth,
                        Kind = NodeKind.Transform,
                        Handle = t,
                        Root = t,
                        Cam = cam,
                        IsScreenSpace = isScreenSpace,
                        IsUiGraphic = isUi,
                        BaseScale = baseScale,
                        LocalScale = 1f,
                        DeformMesh = mf,
                        DeformDrawable = drawable,
                        X = world.x,
                        Y = world.y,
                        Z = zCoord,
                        ProjX = world.x,
                        ProjY = world.y,
                        ProjZ = world.z
                    };
                }
            }
        }

        private int _dataPort = DefaultDataPort;
        private int _commandPort = DefaultCommandPort;
        private bool _runInBackground = true;
        private bool _appFocused = true;
        private int _pid;

        private UdpClient _dataUdp;
        private int _udpFails;
        private UdpClient _cmdUdp;
        private IPEndPoint _cmdFrom = new IPEndPoint(IPAddress.Any, 0);

        private SpineRigSource _spine;
        private Live2DRigSource _live2d;
        private TransformRigSource _xform;
        private RigMode _rigMode = RigMode.All;
        private bool _xformEnabled = true;
        private int _specificRuns;
        private int _xformQuiet;

        private readonly Dictionary<string, BoneState> _bones = new Dictionary<string, BoneState>();
        private readonly Dictionary<int, BoneState> _bonesByOrder = new Dictionary<int, BoneState>();
        private readonly List<string> _orderSpine = new List<string>();
        private readonly List<string> _orderLive2D = new List<string>();
        private readonly List<string> _orderXform = new List<string>();
        private readonly Dictionary<string, Vector3> _lastPos = new Dictionary<string, Vector3>();
        private readonly Dictionary<string, AxisPick> _picks = new Dictionary<string, AxisPick>();

        private int _nextOrder = 1;
        private int _rigSeq;
        private float _reportInterval = 0.2f; // 5 Hz default
        private float _sampleHz = 120f;
        private float _sampleInterval = 1f / 120f;
        private float _nextScanAt;
        private float _nextXformScanAt;
        private float _nextReportAt;
        private float _lastReportAt;
        private float _nextSampleAt;
        private float _clockBase = -1f;

        private float _probeLeft;
        private float _probeT0;
        private string _probeAxis = "L0";
        private float _probeSavedValue;
        private bool _probeHasSaved;
        private bool _closing;
        private int _lastLoggedSpine = -1;
        private int _lastLoggedLive2D = -1;
        private int _lastLoggedXform = -1;
        private string _lastLoggedScene = "";
        private readonly HashSet<string> _dumpedZeroScenes = new HashSet<string>();

        private void Awake()
        {
            _pid = Process.GetCurrentProcess().Id;
            _runInBackground = true;
            _rigMode = RigMode.All;
            _dataPort = ReadEnvPort("MFP_BRIDGE_DATA_PORT", DefaultDataPort);
            _commandPort = ReadEnvPort("MFP_BRIDGE_CMD_PORT", DefaultCommandPort);

            if (_runInBackground)
                Application.runInBackground = true;

            _spine = new SpineRigSource();
            _live2d = new Live2DRigSource();
            _xform = new TransformRigSource();

            OpenSockets();
            _lastReportAt = Time.realtimeSinceStartup;
            BridgeLog.Info($"Ready pid={_pid} dataPort={_dataPort} cmdPort={_commandPort} rig={_rigMode}");
        }

        private static int ReadEnvPort(string envName, int fallback)
        {
            try
            {
                var raw = Environment.GetEnvironmentVariable(envName);
                if (!string.IsNullOrEmpty(raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 1 && parsed <= 65535)
                    return parsed;
            }
            catch { }
            return fallback;
        }

        private void OpenSockets()
        {
            try
            {
                _dataUdp = new UdpClient();
                _dataUdp.Connect("127.0.0.1", _dataPort);
            }
            catch (Exception ex)
            {
                BridgeLog.Error("Data UDP error: " + ex.Message);
            }

            try
            {
                _cmdUdp = new UdpClient(_commandPort);
                _cmdUdp.Client.Blocking = false;
            }
            catch (Exception ex)
            {
                BridgeLog.Error("Command UDP error: " + ex.Message);
            }
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            _appFocused = hasFocus;
            if (!hasFocus)
                KeepRunningInBackground();
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused)
            {
                _appFocused = false;
                KeepRunningInBackground();
            }
        }

        private void KeepRunningInBackground()
        {
            if (!_runInBackground)
                return;

            if (!Application.runInBackground)
                Application.runInBackground = true;

            if (!_appFocused && Time.timeScale <= 0.0001f)
                Time.timeScale = 1f;
        }

        private void OnApplicationQuit() => Shutdown();
        private void OnDestroy() => Shutdown();

        private void Shutdown()
        {
            if (!_closing)
            {
                _closing = true;
                try { SendUdp(Encoding.UTF8.GetBytes("{\"type\":\"bye\",\"pid\":" + _pid + "}")); } catch { }
            }
            try { _cmdUdp?.Close(); } catch { }
            try { _dataUdp?.Close(); } catch { }
            _cmdUdp = null;
            _dataUdp = null;
        }

        private void Update()
        {
            if (_closing)
                return;

            KeepRunningInBackground();
            PollCommands();

            float now = Time.realtimeSinceStartup;
            if (now >= _nextScanAt)
            {
                _nextScanAt = now + ScanIntervalSeconds;
                ScanRigs(now);
            }

            if (now >= _nextReportAt)
            {
                float dt = Mathf.Max(now - _lastReportAt, 0.05f);
                _lastReportAt = now;
                _nextReportAt = now + _reportInterval;
                try
                {
                    CollectRigSnapshot(dt);
                    PublishRigSnapshot();
                }
                catch (Exception ex)
                {
                    BridgeLog.Warn("Snapshot error: " + ex.Message);
                }
            }

            SendSamples(now);
        }

        private void LateUpdate()
        {
            if (_closing || _probeLeft <= 0f)
                return;

            if (!_picks.TryGetValue(_probeAxis, out var pick) || !pick.IsLive2D || !_bonesByOrder.TryGetValue(pick.Order, out var bone) || bone.Handle == null)
            {
                _probeLeft = 0f;
                return;
            }

            float elapsed = Time.realtimeSinceStartup - _probeT0;
            if (elapsed >= _probeLeft)
            {
                _probeLeft = 0f;
                if (_probeHasSaved)
                    SetMemberValue(bone.Handle, _probeSavedValue, "Value", "value");
                _probeHasSaved = false;
                return;
            }

            if (!_probeHasSaved)
            {
                _probeSavedValue = ToFloat(GetMemberValue(bone.Handle, "Value", "value"));
                _probeHasSaved = true;
            }

            float lo = pick.Lo;
            float hi = pick.Hi;
            if (hi - lo < 1e-6f)
            {
                lo = _probeSavedValue - 1f;
                hi = _probeSavedValue + 1f;
            }

            float mid = 0.5f * (lo + hi);
            float amp = 0.5f * (hi - lo) * 0.95f;
            SetMemberValue(bone.Handle, mid + amp * Mathf.Sin(elapsed * (float)Math.PI * 2f), "Value", "value");
        }

        private void PollCommands()
        {
            if (_cmdUdp == null)
                return;

            for (int i = 0; i < 64; i++)
            {
                try
                {
                    if (_cmdUdp.Available <= 0)
                        break;

                    var bytes = _cmdUdp.Receive(ref _cmdFrom);
                    var json = Encoding.UTF8.GetString(bytes);
                    HandleCommand(json);
                }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode != SocketError.WouldBlock)
                        BridgeLog.Warn("Cmd receive error: " + ex.Message);
                    break;
                }
                catch
                {
                    break;
                }
            }
        }

        private void HandleCommand(string s)
        {
            if (string.IsNullOrEmpty(s))
                return;

            TryGetStringField(s, "cmd", out var cmd);

            if (cmd == "clear" || s.IndexOf("\"clear\"", StringComparison.Ordinal) >= 0)
            {
                _picks.Clear();
                PublishRigSnapshot();
                return;
            }

            if (cmd == "unbind")
            {
                var axis = TryGetStringField(s, "axis", out var a) ? a : "L0";
                if (_picks.Remove(axis))
                    PublishRigSnapshot();
                return;
            }

            if (cmd == "rig_source" || s.IndexOf("\"rig_source\"", StringComparison.Ordinal) >= 0)
            {
                if (TryGetStringField(s, "mode", out var modeStr) || TryGetStringField(s, "rig_source", out modeStr))
                {
                    var mode = ParseRigMode(modeStr);
                    if (mode != _rigMode)
                    {
                        _rigMode = mode;
                        ResetAllBones();
                        _nextScanAt = 0f;
                        _nextXformScanAt = 0f;
                        _nextReportAt = 0f;
                    }
                }
                return;
            }

            if (cmd == "report_hz" || s.IndexOf("\"report_hz\"", StringComparison.Ordinal) >= 0)
            {
                if (TryGetFloatField(s, "hz", out var hz) || TryGetFloatField(s, "report_hz", out hz))
                {
                    hz = Mathf.Clamp(hz, 0.5f, 60f);
                    _reportInterval = 1f / hz;
                    _nextReportAt = 0f;
                }
                return;
            }

            if (cmd == "sample_hz" || s.IndexOf("\"sample_hz\"", StringComparison.Ordinal) >= 0)
            {
                if (TryGetFloatField(s, "hz", out var hz) || TryGetFloatField(s, "sample_hz", out hz))
                {
                    _sampleHz = Mathf.Clamp(hz, 10f, 240f);
                    _sampleInterval = 1f / _sampleHz;
                    _nextSampleAt = 0f;
                }
                return;
            }

            if (cmd == "probe")
            {
                _probeAxis = TryGetStringField(s, "axis", out var axis) ? axis : "L0";
                _probeLeft = TryGetFloatField(s, "sec", out var sec) ? Mathf.Clamp(sec, 0.5f, 15f) : 3f;
                _probeT0 = Time.realtimeSinceStartup;
                _probeHasSaved = false;
                return;
            }

            if (cmd == "select" || s.IndexOf("\"select\"", StringComparison.Ordinal) >= 0)
            {
                var axis = TryGetStringField(s, "axis", out var a) && !string.IsNullOrEmpty(a) ? a : "L0";
                int nodeOrder = -1;
                string nodeKey = null;

                if (TryGetFloatField(s, "node", out var nf))
                    nodeOrder = (int)nf;
                else if (TryGetFloatField(s, "select", out var sf))
                    nodeOrder = (int)sf;
                else
                    TryGetStringField(s, "key", out nodeKey);

                int refOrder = -1;
                if (TryGetFloatField(s, "ref", out var rf))
                    refOrder = (int)rf;

                BindAxis(axis, nodeOrder, nodeKey, refOrder);
            }
        }

        private void BindAxis(string axis, int nodeOrder, string nodeKey, int refOrder)
        {
            if (nodeOrder < 0 && string.IsNullOrEmpty(nodeKey))
            {
                if (_picks.Remove(axis))
                    PublishRigSnapshot();
                return;
            }

            BoneState target = null;
            if (nodeOrder >= 0)
                _bonesByOrder.TryGetValue(nodeOrder, out target);

            if (target == null && !string.IsNullOrEmpty(nodeKey))
                _bones.TryGetValue(nodeKey, out target);

            if (target == null)
                return;

            var pick = new AxisPick
            {
                Axis = axis,
                Order = target.Order,
                Key = target.Key,
                Name = target.Name,
                IsLive2D = target.Kind == NodeKind.Live2D
            };

            if (pick.IsLive2D && target.Handle != null)
            {
                pick.Lo = ToFloat(GetMemberValue(target.Handle, "MinimumValue", "minimumValue"));
                pick.Hi = ToFloat(GetMemberValue(target.Handle, "MaximumValue", "maximumValue"));
            }

            if (refOrder >= 0 && _bonesByOrder.TryGetValue(refOrder, out var refBone))
            {
                pick.RefOrder = refBone.Order;
                pick.RefKey = refBone.Key;
            }

            _picks[axis] = pick;
            _nextSampleAt = 0f;
            BridgeLog.Info($"Bound {axis} -> {target.Key} (order={target.Order}, ref={pick.RefOrder})");
            PublishRigSnapshot();
        }

        private void ResetAllBones()
        {
            _bones.Clear();
            _bonesByOrder.Clear();
            _orderSpine.Clear();
            _orderLive2D.Clear();
            _orderXform.Clear();
            _lastPos.Clear();
            _xform.Reset();
            _picks.Clear();
        }

        private void ScanRigs(float now)
        {
            string curScene = "";
            try { curScene = SceneManager.GetActiveScene().name ?? ""; } catch { }
            if (curScene != _lastLoggedScene)
            {
                _xformQuiet = 0;
                _nextXformScanAt = 0f;
            }

            try { _spine.Scan(); } catch { }
            try { _live2d.Scan(); } catch { }

            bool useXform = _rigMode == RigMode.Transform || _rigMode == RigMode.All;
            if (_rigMode == RigMode.Auto)
            {
                bool hasSpecific = _spine.Count > 0 || _live2d.Count > 0;
                _specificRuns = hasSpecific ? _specificRuns + 1 : 0;
                useXform = _xformEnabled ? _specificRuns < 3 : !hasSpecific;
            }
            else
            {
                _specificRuns = 0;
            }

            _xformEnabled = useXform;
            if (useXform && now >= _nextXformScanAt)
            {
                int prev = _xform.Count;
                try { _xform.Scan(); } catch { }
                _xformQuiet = (_xform.Count == prev && prev > 0) ? _xformQuiet + 1 : 0;
                _nextXformScanAt = now + (_xformQuiet >= 2 ? 1.5f : 0.25f);
            }

            if (curScene != _lastLoggedScene || _spine.Count != _lastLoggedSpine || _live2d.Count != _lastLoggedLive2D || _xform.Count != _lastLoggedXform)
            {
                _lastLoggedScene = curScene;
                _lastLoggedSpine = _spine.Count;
                _lastLoggedLive2D = _live2d.Count;
                _lastLoggedXform = _xform.Count;
                BridgeLog.Info($"Scan scene='{curScene}' spine={_spine.Count} live2d={_live2d.Count} xform={_xform.Count} src={ActiveSourceSummary()}");
                if (_spine.Count == 0 && _live2d.Count == 0 && _xform.Count == 0)
                    DumpSceneDiagnosticsOnce(curScene);
            }
        }

        private void DumpSceneDiagnosticsOnce(string sceneName)
        {
            var key = sceneName ?? "";
            if (!_dumpedZeroScenes.Add(key))
                return;

            try
            {
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                int totalTransforms = 0;
                int activeTransforms = 0;
                var allTransforms = FindAll(typeof(Transform));
                totalTransforms = allTransforms.Count;
                int limit = Math.Min(allTransforms.Count, 2000);
                for (int i = 0; i < limit; i++)
                {
                    if (!(allTransforms[i] is Transform t) || t == null)
                        continue;
                    var go = t.gameObject;
                    if (go == null || !go.activeInHierarchy)
                        continue;
                    activeTransforms++;
                    Component[] comps = null;
                    try { comps = go.GetComponents(typeof(Component)); }
                    catch { continue; }
                    if (comps == null) continue;
                    for (int j = 0; j < comps.Length; j++)
                    {
                        var c = comps[j];
                        if (c == null) continue;
                        var n = c.GetType().Name;
                        if (n == "Transform" || n == "RectTransform") continue;
                        counts[n] = counts.TryGetValue(n, out var cur) ? cur + 1 : 1;
                    }
                }

                var top = new List<KeyValuePair<string, int>>(counts);
                top.Sort((a, b) => b.Value.CompareTo(a.Value));
                var sb = new StringBuilder();
                int take = Math.Min(top.Count, 12);
                for (int i = 0; i < take; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(top[i].Key).Append(':').Append(top[i].Value);
                }
                BridgeLog.Info($"SceneDump scene='{key}' transforms={totalTransforms} active={activeTransforms} top=[{sb}]");
            }
            catch (Exception ex)
            {
                BridgeLog.Warn("SceneDump error: " + ex.Message);
            }
        }

        private bool IsSourceActive(IRigSource src)
        {
            bool allowSpine = _rigMode != RigMode.Transform && _rigMode != RigMode.Live2D;
            bool allowLive2D = _rigMode != RigMode.Spine && _rigMode != RigMode.Transform;
            bool allowXform = _rigMode != RigMode.Spine && _rigMode != RigMode.Live2D;

            if (src == _spine) return allowSpine && _spine.Count > 0;
            if (src == _live2d) return allowLive2D && _live2d.Count > 0;
            return allowXform && _xformEnabled && _xform.Count > 0;
        }

        private string ActiveSourceSummary()
        {
            var sb = new StringBuilder();
            if (IsSourceActive(_spine)) sb.Append("spine+");
            if (IsSourceActive(_live2d)) sb.Append("live2d+");
            if (IsSourceActive(_xform)) sb.Append("transform+");
            if (sb.Length == 0) return "none";
            sb.Length -= 1;
            return sb.ToString();
        }

        private void CollectRigSnapshot(float dt)
        {
            foreach (var b in _bones.Values)
                b.Seen = false;

            Dictionary<BoneState, string> pendingParents = null;
            IRigSource[] sources = { _spine, _live2d, _xform };

            for (int s = 0; s < sources.Length; s++)
            {
                var src = sources[s];
                if (!IsSourceActive(src))
                    continue;

                try
                {
                    foreach (var node in src.Read())
                    {
                        if (string.IsNullOrEmpty(node.Key))
                            continue;

                        TouchNode(node, ref pendingParents);
                    }
                }
                catch { }
            }

            if (pendingParents != null)
            {
                foreach (var kv in pendingParents)
                {
                    if (_bones.TryGetValue(kv.Value, out var parentBone))
                        kv.Key.ParentOrder = parentBone.Order;
                }
            }

            PruneUnseen();

            float invDt = 1f / dt;
            foreach (var b in _bones.Values)
            {
                b.Rate = b.Travel * invDt;
                b.Travel = 0f;
                b.Visible = ProjectNormalized(b, out b.Sx, out b.Sy);
            }
        }

        private void TouchNode(RigNode node, ref Dictionary<BoneState, string> pendingParents)
        {
            if (!_bones.TryGetValue(node.Key, out var state))
            {
                state = new BoneState
                {
                    Key = node.Key,
                    Skeleton = node.Group,
                    ShortSkeleton = node.ShortGroup,
                    Name = node.Name,
                    Depth = node.Depth,
                    Order = _nextOrder++,
                    Kind = node.Kind
                };
                _bones[node.Key] = state;
                _bonesByOrder[state.Order] = state;
                OrderListFor(state.Kind).Add(node.Key);
            }

            if (!string.IsNullOrEmpty(node.ParentKey))
            {
                if (pendingParents == null)
                    pendingParents = new Dictionary<BoneState, string>();
                pendingParents[state] = node.ParentKey;
            }

            state.Handle = node.Handle;
            state.Root = node.Root;
            state.Cam = node.Cam;
            state.IsScreenSpace = node.IsScreenSpace;
            state.IsUiGraphic = node.IsUiGraphic;
            state.BaseScale = node.BaseScale > 1e-5f ? node.BaseScale : 1f;
            state.Kind = node.Kind;
            state.DeformMesh = node.DeformMesh;
            state.DeformDrawable = node.DeformDrawable;
            state.ToLocal = node.LocalScale == 0f ? 1f : node.LocalScale;
            if (!string.IsNullOrEmpty(node.Slot))
                state.Slot = node.Slot;

            if (_lastPos.TryGetValue(node.Key, out var prev))
            {
                float dx = node.X - prev.x;
                float dy = node.Y - prev.y;
                float dz = node.Z - prev.z;
                state.Travel += Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
            }

            _lastPos[node.Key] = new Vector3(node.X, node.Y, node.Z);
            state.X = node.X;
            state.Y = node.Y;
            state.Z = node.Z;
            state.ProjX = node.ProjX;
            state.ProjY = node.ProjY;
            state.ProjZ = node.ProjZ;
            state.Seen = true;
        }

        private void PruneUnseen()
        {
            if (_bones.Count == 0)
                return;

            List<string> dead = null;
            foreach (var kv in _bones)
            {
                if (!kv.Value.Seen)
                    (dead ?? (dead = new List<string>())).Add(kv.Key);
            }

            if (dead == null)
                return;

            for (int i = 0; i < dead.Count; i++)
            {
                var key = dead[i];
                if (_bones.TryGetValue(key, out var st))
                {
                    OrderListFor(st.Kind).Remove(key);
                    _bonesByOrder.Remove(st.Order);
                }
                _bones.Remove(key);
                _lastPos.Remove(key);

                List<string> unbound = null;
                foreach (var pk in _picks)
                {
                    if (pk.Value.Key == key)
                        (unbound ?? (unbound = new List<string>())).Add(pk.Key);
                }
                if (unbound != null)
                {
                    for (int u = 0; u < unbound.Count; u++)
                        _picks.Remove(unbound[u]);
                }
            }
        }

        private List<string> OrderListFor(NodeKind kind)
        {
            switch (kind)
            {
                case NodeKind.Spine: return _orderSpine;
                case NodeKind.Live2D: return _orderLive2D;
                default: return _orderXform;
            }
        }

        private void PublishRigSnapshot()
        {
            if (_dataUdp == null)
                return;

            var items = new List<string>();
            var lists = new[] { _orderSpine, _orderLive2D, _orderXform };
            var itemSb = new StringBuilder(256);

            for (int l = 0; l < lists.Length; l++)
            {
                var list = lists[l];
                for (int i = 0; i < list.Count; i++)
                {
                    if (!_bones.TryGetValue(list[i], out var b))
                        continue;

                    itemSb.Length = 0;
                    itemSb.Append("{\"i\":").Append(b.Order);
                    itemSb.Append(",\"sk\":"); AppendJsonString(itemSb, b.ShortSkeleton);
                    itemSb.Append(",\"n\":"); AppendJsonString(itemSb, b.Name);
                    itemSb.Append(",\"p\":").Append(b.ParentOrder);
                    itemSb.Append(",\"d\":").Append(b.Depth);
                    itemSb.Append(",\"k\":").Append((int)b.Kind);
                    itemSb.Append(",\"r\":").Append(b.Rate.ToString("F3", CultureInfo.InvariantCulture));
                    itemSb.Append(",\"x\":").Append(b.X.ToString("F3", CultureInfo.InvariantCulture));
                    itemSb.Append(",\"y\":").Append(b.Y.ToString("F3", CultureInfo.InvariantCulture));
                    itemSb.Append(",\"z\":").Append(b.Z.ToString("F3", CultureInfo.InvariantCulture));
                    itemSb.Append(",\"sx\":").Append(b.Sx.ToString("F4", CultureInfo.InvariantCulture));
                    itemSb.Append(",\"sy\":").Append(b.Sy.ToString("F4", CultureInfo.InvariantCulture));
                    itemSb.Append(",\"v\":").Append(b.Visible ? 1 : 0);
                    if (!string.IsNullOrEmpty(b.Slot))
                    {
                        itemSb.Append(",\"s\":");
                        AppendJsonString(itemSb, b.Slot);
                    }
                    itemSb.Append('}');
                    items.Add(itemSb.ToString());
                }
            }

            string sceneName = "";
            try { sceneName = SceneManager.GetActiveScene().name ?? ""; } catch { }
            string gameTitle = "";
            try { gameTitle = Application.productName ?? ""; } catch { }

            var footerSb = new StringBuilder(512);
            footerSb.Append(",\"pid\":").Append(_pid);
            footerSb.Append(",\"game\":"); AppendJsonString(footerSb, gameTitle);
            footerSb.Append(",\"scene\":"); AppendJsonString(footerSb, sceneName);
            footerSb.Append(",\"sw\":").Append(Screen.width);
            footerSb.Append(",\"sh\":").Append(Screen.height);
            footerSb.Append(",\"src\":"); AppendJsonString(footerSb, ActiveSourceSummary());
            footerSb.Append(",\"picks\":{");
            bool firstPick = true;
            for (int a = 0; a < AxisNames.Length; a++)
            {
                if (_picks.TryGetValue(AxisNames[a], out var pk))
                {
                    if (!firstPick) footerSb.Append(',');
                    firstPick = false;
                    footerSb.Append('"').Append(pk.Axis).Append("\":").Append(pk.Order);
                }
            }
            footerSb.Append('}');
            string footer = footerSb.ToString();

            int budget = Math.Max(2048, MaxUdpPayloadBytes - Encoding.UTF8.GetByteCount(footer) - 160);
            var chunks = new List<List<string>>();
            var curChunk = new List<string>();
            int curBytes = 0;

            for (int i = 0; i < items.Count; i++)
            {
                int itemBytes = Encoding.UTF8.GetByteCount(items[i]) + 1;
                if (curChunk.Count > 0 && curBytes + itemBytes > budget)
                {
                    chunks.Add(curChunk);
                    curChunk = new List<string>();
                    curBytes = 0;
                }
                curChunk.Add(items[i]);
                curBytes += itemBytes;
            }

            if (curChunk.Count > 0 || chunks.Count == 0)
                chunks.Add(curChunk);

            int seq = ++_rigSeq;
            var pktSb = new StringBuilder(budget + footer.Length + 128);
            for (int c = 0; c < chunks.Count; c++)
            {
                pktSb.Length = 0;
                pktSb.Append("{\"type\":\"rig\",\"seq\":").Append(seq)
                     .Append(",\"part\":").Append(c)
                     .Append(",\"of\":").Append(chunks.Count)
                     .Append(",\"b\":[");
                var ch = chunks[c];
                for (int j = 0; j < ch.Count; j++)
                {
                    if (j > 0) pktSb.Append(',');
                    pktSb.Append(ch[j]);
                }
                pktSb.Append(']');
                if (c == chunks.Count - 1)
                    pktSb.Append(footer);
                pktSb.Append('}');
                SendUdp(Encoding.UTF8.GetBytes(pktSb.ToString()));
            }
        }

        private void SendSamples(float now)
        {
            if (_dataUdp == null || _picks.Count == 0 || now < _nextSampleAt)
                return;

            _nextSampleAt = now + _sampleInterval;
            if (_clockBase < 0f)
                _clockBase = now;

            var sb = new StringBuilder(512);
            sb.Append("{\"type\":\"sample\",\"t\":")
              .Append(((double)(now - _clockBase) * 1000.0).ToString("F1", CultureInfo.InvariantCulture))
              .Append(",\"n\":[");

            int count = 0;
            for (int i = 0; i < AxisNames.Length; i++)
            {
                if (!_picks.TryGetValue(AxisNames[i], out var pk))
                    continue;

                if (!SampleBone(pk, out var x, out var y, out var z, out var sx, out var sy, out var hasRef, out var rx, out var ry, out var rz))
                    continue;

                if (count++ > 0) sb.Append(',');
                sb.Append("{\"a\":\"").Append(pk.Axis).Append("\",\"i\":").Append(pk.Order)
                  .Append(",\"x\":").Append(x.ToString("F5", CultureInfo.InvariantCulture))
                  .Append(",\"y\":").Append(y.ToString("F5", CultureInfo.InvariantCulture))
                  .Append(",\"z\":").Append(z.ToString("F5", CultureInfo.InvariantCulture))
                  .Append(",\"sx\":").Append(sx.ToString("F4", CultureInfo.InvariantCulture))
                  .Append(",\"sy\":").Append(sy.ToString("F4", CultureInfo.InvariantCulture));

                if (hasRef)
                {
                    sb.Append(",\"rx\":").Append(rx.ToString("F5", CultureInfo.InvariantCulture))
                      .Append(",\"ry\":").Append(ry.ToString("F5", CultureInfo.InvariantCulture))
                      .Append(",\"rz\":").Append(rz.ToString("F5", CultureInfo.InvariantCulture));
                }

                sb.Append('}');
            }

            if (count == 0)
                return;

            sb.Append("]}");
            SendUdp(Encoding.UTF8.GetBytes(sb.ToString()));
        }

        private bool SampleBone(
            AxisPick pk,
            out float x, out float y, out float z,
            out float sx, out float sy,
            out bool hasRef, out float rx, out float ry, out float rz)
        {
            x = y = z = sx = sy = rx = ry = rz = 0f;
            hasRef = false;

            if (!_bones.TryGetValue(pk.Key, out var st) && !_bonesByOrder.TryGetValue(pk.Order, out st))
                return false;

            if (!ReadLiveCoordinates(st, pk.IsLive2D, pk.Lo, pk.Hi, out x, out y, out z, out var px, out var py, out var pz))
                return false;

            st.X = x;
            st.Y = y;
            st.Z = z;
            st.ProjX = px;
            st.ProjY = py;
            st.ProjZ = pz;
            ProjectNormalized(st, out sx, out sy);

            if (pk.RefOrder >= 0 && (_bones.TryGetValue(pk.RefKey, out var refSt) || _bonesByOrder.TryGetValue(pk.RefOrder, out refSt)))
            {
                if (ReadLiveCoordinates(refSt, refSt.Kind == NodeKind.Live2D, 0f, 1f, out rx, out ry, out rz, out _, out _, out _))
                    hasRef = true;
            }

            return true;
        }

        private static bool ReadLiveCoordinates(
            BoneState st,
            bool isLive2D,
            float lo,
            float hi,
            out float x, out float y, out float z,
            out float px, out float py, out float pz)
        {
            x = y = z = px = py = pz = 0f;
            if (st == null || st.Handle == null)
                return false;

            if (st.Kind == NodeKind.Spine)
            {
                x = ToFloat(GetMemberValue(st.Handle, "WorldX", "worldX"), st.X);
                y = ToFloat(GetMemberValue(st.Handle, "WorldY", "worldY"), st.Y);
                z = 0f;
                px = x;
                py = y;
                pz = 0f;
                return true;
            }

            if (isLive2D || st.Kind == NodeKind.Live2D)
            {
                var v = GetMemberValue(st.Handle, "Value", "value");
                if (v == null) return false;
                x = Live2DRigSource.Normalize(ToFloat(v), lo, hi) * Live2DRigSource.ValueSpan;
                y = st.Y;
                z = 0f;
                return true;
            }

            if (!(st.Handle is Transform t) || t == null)
                return false;

            Vector3 world;
            if (!TryLiveDeformCenter(t, st.DeformDrawable, st.DeformMesh, out world))
                world = t.position;

            x = world.x;
            y = world.y;
            px = world.x;
            py = world.y;
            pz = world.z;
            if (st.IsUiGraphic)
            {
                float baseScale = st.BaseScale > 1e-5f ? st.BaseScale : 1f;
                z = (ReadPlanarScale(t) / baseScale) * 100f;
            }
            else
            {
                z = world.z;
            }
            return true;
        }

        private void SendUdp(byte[] bytes)
        {
            var udp = _dataUdp;
            if (udp == null)
                return;

            try
            {
                udp.Send(bytes, bytes.Length);
                _udpFails = 0;
            }
            catch
            {
                if (++_udpFails < 3)
                    return;

                _udpFails = 0;
                try { udp.Close(); } catch { }
                try
                {
                    _dataUdp = new UdpClient();
                    _dataUdp.Connect("127.0.0.1", _dataPort);
                }
                catch
                {
                    _dataUdp = null;
                }
            }
        }

        private static bool ProjectNormalized(BoneState st, out float nx, out float ny)
        {
            nx = 0f;
            ny = 0f;
            if (st.Kind == NodeKind.Live2D)
                return false;

            int sw = Screen.width;
            int sh = Screen.height;
            if (sw <= 1 || sh <= 1)
                return false;

            try
            {
                Vector3 world;
                if (st.Kind == NodeKind.Spine)
                {
                    if (st.Root == null)
                        return false;
                    world = st.Root.transform.TransformPoint(new Vector3(st.X * st.ToLocal, st.Y * st.ToLocal, 0f));
                }
                else
                {
                    world = new Vector3(st.ProjX, st.ProjY, st.ProjZ);
                }

                Vector3 sp;
                if (st.IsScreenSpace)
                {
                    sp = new Vector3(world.x, world.y, 0f);
                }
                else
                {
                    var cam = st.Cam ?? Camera.main ?? FirstActiveCamera();
                    sp = cam != null ? cam.WorldToScreenPoint(world) : world;
                    if (cam != null && !cam.orthographic && sp.z < 0f)
                        return false;
                }

                if (float.IsNaN(sp.x) || float.IsNaN(sp.y) || float.IsInfinity(sp.x) || float.IsInfinity(sp.y))
                    return false;

                nx = sp.x / sw;
                ny = 1f - (sp.y / sh);
                return nx >= -0.05f && nx <= 1.05f && ny >= -0.05f && ny <= 1.05f;
            }
            catch
            {
                return false;
            }
        }

        private static void ResolveCanvasProjection(Component c, out Camera cam, out bool isScreenSpace)
        {
            cam = null;
            isScreenSpace = false;
            try
            {
                var canvas = GetCanvasInParent(c);
                if (canvas != null)
                {
                    var rootCanvas = GetMemberValue(canvas, "rootCanvas") as Component ?? canvas;
                    var rmObj = GetMemberValue(rootCanvas, "renderMode");
                    int renderMode = rmObj != null ? Convert.ToInt32(rmObj, CultureInfo.InvariantCulture) : -1;
                    // UnityEngine.RenderMode: 0 = ScreenSpaceOverlay, 1 = ScreenSpaceCamera, 2 = WorldSpace
                    if (renderMode == 0)
                    {
                        isScreenSpace = true;
                        cam = null;
                        return;
                    }

                    var wcam = GetMemberValue(rootCanvas, "worldCamera") as Camera
                            ?? GetMemberValue(canvas, "worldCamera") as Camera;
                    if (wcam != null)
                    {
                        cam = wcam;
                        return;
                    }
                }
            }
            catch { }

            cam = Camera.main ?? FirstActiveCamera();
        }

        private static float ReadPlanarScale(Transform t)
        {
            try
            {
                var ls = t.lossyScale;
                float s = (Math.Abs(ls.x) + Math.Abs(ls.y)) * 0.5f;
                return s > 1e-5f ? s : 1f;
            }
            catch
            {
                return 1f;
            }
        }

        private static Camera FirstActiveCamera()
        {
            try
            {
                var cams = Camera.allCameras;
                if (cams != null)
                {
                    for (int i = 0; i < cams.Length; i++)
                    {
                        if (cams[i] != null && cams[i].enabled)
                            return cams[i];
                    }
                }
            }
            catch { }
            return null;
        }

        private static Component GetCanvasInParent(Component c)
        {
            if (c == null)
                return null;

            if (!_canvasTypeResolved)
            {
                _canvasTypeResolved = true;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        var t = asm.GetType("UnityEngine.Canvas", false);
                        if (t != null)
                        {
                            _canvasType = t;
                            break;
                        }
                    }
                    catch { }
                }
            }

            if (_canvasType == null)
                return null;

            try { return c.GetComponentInParent(_canvasType); }
            catch { return null; }
        }

        private static float SpineLocalScaleFor(Component c)
        {
            try
            {
                var asset = GetMemberValue(c, "skeletonDataAsset", "SkeletonDataAsset");
                if (asset == null)
                    return 1f;
                float s = ToFloat(GetMemberValue(asset, "scale", "Scale"), 1f);
                return s > 1e-6f ? 1f / s : 1f;
            }
            catch
            {
                return 1f;
            }
        }

        private static void EnsureRuntimeTypesResolved()
        {
            if (_runtimeTypesResolved)
                return;

            _runtimeTypesResolved = true;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch { continue; }

                for (int i = 0; i < types.Length; i++)
                {
                    var t = types[i];
                    if (t == null)
                        continue;

                    if (_uiGraphicType == null && t.FullName == "UnityEngine.UI.Graphic")
                        _uiGraphicType = t;
                    else if (_uiImageType == null && t.FullName == "UnityEngine.UI.Image")
                        _uiImageType = t;
                    else if (_uiRawImageType == null && t.FullName == "UnityEngine.UI.RawImage")
                        _uiRawImageType = t;
                    else if (!t.IsAbstract)
                    {
                        if (_cubismModelType == null && t.Name == "CubismModel")
                            _cubismModelType = t;
                        else if (_cubismDrawableType == null && t.Name == "CubismDrawable")
                            _cubismDrawableType = t;
                        else if (_spriteSkinType == null && t.Name == "SpriteSkin")
                            _spriteSkinType = t;
                        else if (_dicingImageType == null && t.Name == "DicingImage")
                            _dicingImageType = t;
                    }
                }
            }
        }

        private static bool TryLiveDeformCenter(Transform t, Component cubismDrawable, MeshFilter mf, out Vector3 world)
        {
            world = Vector3.zero;
            if (t == null)
                return false;

            // 1. 优先读 Live2D CubismDrawable.VertexPositions（每帧由原生 CubismCore 实时更新，不依赖陈旧的 mesh.bounds）
            if (cubismDrawable != null)
            {
                try
                {
                    if (GetMemberValue(cubismDrawable, "VertexPositions", "vertexPositions") is Vector3[] verts && TryVertexCentroid(verts, out var localCenter))
                    {
                        world = t.TransformPoint(localCenter);
                        return true;
                    }
                }
                catch { }
            }

            // 2. 次选读 MeshFilter.sharedMesh.vertices（实时变形顶点质心）
            if (mf != null)
            {
                try
                {
                    var mesh = mf.sharedMesh;
                    if (mesh != null)
                    {
                        var verts = mesh.vertices;
                        if (verts != null && TryVertexCentroid(verts, out var localCenter))
                        {
                            world = t.TransformPoint(localCenter);
                            return true;
                        }

                        world = t.TransformPoint(mesh.bounds.center);
                        return true;
                    }
                }
                catch { }
            }

            return false;
        }

        private static bool TryVertexCentroid(Vector3[] verts, out Vector3 center)
        {
            center = Vector3.zero;
            if (verts == null || verts.Length == 0)
                return false;

            int len = verts.Length;
            int step = len > 48 ? len / 24 : 1;
            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            int sampled = 0;

            for (int i = 0; i < len; i += step)
            {
                var v = verts[i];
                if (float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z))
                    continue;

                if (v.x < minX) minX = v.x;
                if (v.x > maxX) maxX = v.x;
                if (v.y < minY) minY = v.y;
                if (v.y > maxY) maxY = v.y;
                if (v.z < minZ) minZ = v.z;
                if (v.z > maxZ) maxZ = v.z;
                sampled++;
            }

            if (sampled == 0)
                return false;

            center = new Vector3(0.5f * (minX + maxX), 0.5f * (minY + maxY), 0.5f * (minZ + maxZ));
            return true;
        }

        private static List<Component> FindAll(Type tp)
        {
            var result = new List<Component>();
            try
            {
                var all = Resources.FindObjectsOfTypeAll(tp);
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i] is Component comp && comp != null && comp.gameObject != null && comp.gameObject.scene.IsValid())
                            result.Add(comp);
                    }
                    if (result.Count > 0)
                        return result;
                }
            }
            catch { }

            int scenes = 0;
            try { scenes = SceneManager.sceneCount; } catch { }
            for (int s = 0; s < scenes; s++)
            {
                Scene sc;
                try { sc = SceneManager.GetSceneAt(s); }
                catch { continue; }
                if (!sc.IsValid() || !sc.isLoaded)
                    continue;

                GameObject[] roots;
                try { roots = sc.GetRootGameObjects(); }
                catch { continue; }

                for (int r = 0; r < roots.Length; r++)
                {
                    if (roots[r] == null) continue;
                    Component[] found;
                    try { found = roots[r].GetComponentsInChildren(tp, true); }
                    catch { continue; }
                    for (int k = 0; k < found.Length; k++)
                    {
                        if (found[k] != null && !result.Contains(found[k]))
                            result.Add(found[k]);
                    }
                }
            }

            return result;
        }

        private static string PathOf(Transform t)
        {
            if (t == null) return "";
            var sb = new StringBuilder(t.name ?? "");
            var p = t.parent;
            int depth = 0;
            while (p != null && depth++ < 32)
            {
                sb.Insert(0, (p.name ?? "") + "/");
                p = p.parent;
            }
            return sb.ToString();
        }

        private static MemberInfo ResolveMember(Type t, string name)
        {
            if (!MemberCache.TryGetValue(t, out var map))
            {
                map = new Dictionary<string, MemberInfo>();
                MemberCache[t] = map;
            }
            if (map.TryGetValue(name, out var cached))
                return cached;

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase;
            MemberInfo mi = t.GetProperty(name, flags);
            if (mi == null)
                mi = t.GetField(name, flags);
            map[name] = mi;
            return mi;
        }

        private static object GetMemberValue(object o, params string[] names)
        {
            if (o == null) return null;
            var t = o.GetType();
            for (int i = 0; i < names.Length; i++)
            {
                var mi = ResolveMember(t, names[i]);
                if (mi == null) continue;
                try
                {
                    if (mi is PropertyInfo pi) return pi.GetValue(o, null);
                    if (mi is FieldInfo fi) return fi.GetValue(o);
                }
                catch { }
            }
            return null;
        }

        private static void SetMemberValue(object o, float v, params string[] names)
        {
            if (o == null) return;
            var t = o.GetType();
            for (int i = 0; i < names.Length; i++)
            {
                var mi = ResolveMember(t, names[i]);
                if (mi == null) continue;
                try
                {
                    if (mi is PropertyInfo pi && pi.CanWrite)
                    {
                        pi.SetValue(o, Convert.ChangeType(v, pi.PropertyType, CultureInfo.InvariantCulture), null);
                        return;
                    }
                    if (mi is FieldInfo fi)
                    {
                        fi.SetValue(o, Convert.ChangeType(v, fi.FieldType, CultureInfo.InvariantCulture));
                        return;
                    }
                }
                catch { }
            }
        }

        private static float ToFloat(object v, float fallback = 0f)
        {
            if (v == null) return fallback;
            try { return Convert.ToSingle(v, CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        private static RigMode ParseRigMode(string mode)
        {
            if (string.IsNullOrEmpty(mode))
                return RigMode.All;

            switch (mode.Trim().ToLowerInvariant())
            {
                case "auto": return RigMode.Auto;
                case "spine": return RigMode.Spine;
                case "transform": return RigMode.Transform;
                case "live2d": return RigMode.Live2D;
                default: return RigMode.All;
            }
        }

        private static bool TryGetStringField(string json, string key, out string value)
        {
            value = "";
            int k = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return false;
            int colon = json.IndexOf(':', k + key.Length + 2);
            if (colon < 0) return false;
            int q1 = json.IndexOf('"', colon + 1);
            if (q1 < 0) return false;
            var sb = new StringBuilder();
            for (int i = q1 + 1; i < json.Length; i++)
            {
                char ch = json[i];
                if (ch == '\\' && i + 1 < json.Length)
                {
                    sb.Append(json[++i]);
                    continue;
                }
                if (ch == '"')
                {
                    value = sb.ToString();
                    return true;
                }
                sb.Append(ch);
            }
            return false;
        }

        private static bool TryGetFloatField(string json, string key, out float value)
        {
            value = 0f;
            int k = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return false;
            int colon = json.IndexOf(':', k + key.Length + 2);
            if (colon < 0) return false;
            int start = colon + 1;
            while (start < json.Length && (json[start] == ' ' || json[start] == '\t' || json[start] == '"'))
                start++;
            int end = start;
            while (end < json.Length && (char.IsDigit(json[end]) || json[end] == '-' || json[end] == '+' || json[end] == '.' || json[end] == 'e' || json[end] == 'E'))
                end++;
            if (end <= start) return false;
            return float.TryParse(json.Substring(start, end - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static void AppendJsonString(StringBuilder sb, string text)
        {
            sb.Append('"');
            if (!string.IsNullOrEmpty(text))
            {
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20)
                                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            else
                                sb.Append(c);
                            break;
                    }
                }
            }
            sb.Append('"');
        }
    }
}
