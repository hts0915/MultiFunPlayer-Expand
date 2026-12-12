#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <mmsystem.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "il2cpp_api.h"

#pragma comment(lib, "ws2_32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "winmm.lib")

namespace {

constexpr int kDefaultDataPort = 8910;
constexpr int kDefaultCmdPort = 8911;
constexpr size_t kMaxUdpPayloadBytes = 56000;
constexpr int kMaxTransformNodes = 900;
constexpr int kMaxLive2DModels = 8;
constexpr int kMaxLive2DParamsPerModel = 400;
constexpr int kMaxLive2DTotalParams = 600;
constexpr float kLive2DValueSpan = 3.0f;
constexpr float kScanIntervalSec = 0.25f;
constexpr UINT kWmMfpTick = WM_APP + 0x4D46;

const char* const kAxisNames[] = { "L0", "L1", "L2", "R0", "R1", "R2" };

enum class NodeKind : int {
    Spine = 0,
    Transform = 1,
    Live2D = 2,
};

enum class RigMode : int {
    All = 0,
    Auto = 1,
    Spine = 2,
    Transform = 3,
    Live2D = 4,
};

// ============================================================================
// Logging (writes only inside payload folder, never touches game folder)
// ============================================================================
HMODULE g_selfModule = nullptr;
std::mutex g_logMutex;
std::wstring g_logPath;

void InitLog() {
    wchar_t dllPath[MAX_PATH] = {};
    if (g_selfModule && GetModuleFileNameW(g_selfModule, dllPath, MAX_PATH) > 0) {
        std::wstring p(dllPath);
        auto slash = p.find_last_of(L"\\/");
        if (slash != std::wstring::npos) {
            g_logPath = p.substr(0, slash + 1) + L"MFP_GameBridge_IL2CPP.log";
        }
    }
    if (g_logPath.empty()) {
        wchar_t tmp[MAX_PATH] = {};
        GetTempPathW(MAX_PATH, tmp);
        g_logPath = std::wstring(tmp) + L"MFP_GameBridge_IL2CPP.log";
    }

    FILE* fp = nullptr;
    if (_wfopen_s(&fp, g_logPath.c_str(), L"wb") == 0 && fp) {
        SYSTEMTIME st;
        GetLocalTime(&st);
        std::fprintf(fp, "[%04d-%02d-%02d %02d:%02d:%02d] MultiFunPlayer IL2CPP GameBridge starting...\r\n",
                     st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
        std::fclose(fp);
    }
}

void LogMsg(const char* level, const char* fmt, ...) {
    std::lock_guard<std::mutex> lock(g_logMutex);
    if (g_logPath.empty()) return;

    char buf[2048];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(buf, sizeof(buf), fmt, args);
    va_end(args);

    FILE* fp = nullptr;
    if (_wfopen_s(&fp, g_logPath.c_str(), L"ab") == 0 && fp) {
        SYSTEMTIME st;
        GetLocalTime(&st);
        std::fprintf(fp, "[%02d:%02d:%02d.%03d] [%s] %s\r\n",
                     st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, level, buf);
        std::fclose(fp);
    }
}

#define LOG_INFO(...) LogMsg("INFO", __VA_ARGS__)
#define LOG_WARN(...) LogMsg("WARN", __VA_ARGS__)
#define LOG_ERR(...)  LogMsg("ERROR", __VA_ARGS__)

// ============================================================================
// Pure-C SEH wrappers (no C++ destructors inside __try blocks)
// ============================================================================
Il2CppApi g_api;
Il2CppDomain* g_domain = nullptr;

Il2CppObject* SafeInvoke(const MethodInfo* method, void* obj, void** params, bool* outExc = nullptr) {
    if (!method || !g_api.runtime_invoke) {
        if (outExc) *outExc = true;
        return nullptr;
    }
    Il2CppObject* exc = nullptr;
    Il2CppObject* ret = nullptr;
    __try {
        ret = g_api.runtime_invoke(method, obj, params, &exc);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        if (outExc) *outExc = true;
        return nullptr;
    }
    if (exc != nullptr) {
        if (outExc) *outExc = true;
        return nullptr;
    }
    if (outExc) *outExc = false;
    return ret;
}

bool SafeFieldGetValue(Il2CppObject* obj, FieldInfo* field, void* outBuf) {
    if (!obj || !field || !outBuf || !g_api.field_get_value)
        return false;
    __try {
        g_api.field_get_value(obj, field, outBuf);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

Il2CppObject* SafeFieldGetObject(Il2CppObject* obj, FieldInfo* field) {
    if (!obj || !field || !g_api.field_get_value_object)
        return nullptr;
    __try {
        return g_api.field_get_value_object(field, obj);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
}

bool SafeFieldSetValue(Il2CppObject* obj, FieldInfo* field, void* valPtr) {
    if (!obj || !field || !valPtr || !g_api.field_set_value)
        return false;
    __try {
        g_api.field_set_value(obj, field, valPtr);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

template <typename T>
bool SafeUnbox(Il2CppObject* boxed, T& out) {
    if (!boxed || !g_api.object_unbox)
        return false;
    __try {
        void* p = g_api.object_unbox(boxed);
        if (!p) return false;
        out = *reinterpret_cast<const T*>(p);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ============================================================================
// Unity IL2CPP Type & Method Cache
// ============================================================================
struct UnityBindings {
    bool initialized = false;
    bool runtimeScanned = false;

    // Core classes
    Il2CppClass* c_Object = nullptr;
    Il2CppClass* c_GameObject = nullptr;
    Il2CppClass* c_Component = nullptr;
    Il2CppClass* c_Behaviour = nullptr;
    Il2CppClass* c_Transform = nullptr;
    Il2CppClass* c_Camera = nullptr;
    Il2CppClass* c_Screen = nullptr;
    Il2CppClass* c_Time = nullptr;
    Il2CppClass* c_Application = nullptr;
    Il2CppClass* c_Resources = nullptr;
    Il2CppClass* c_ResourcesApiInternal = nullptr;
    Il2CppClass* c_SkinnedMeshRenderer = nullptr;
    Il2CppClass* c_MeshRenderer = nullptr;
    Il2CppClass* c_SpriteRenderer = nullptr;
    Il2CppClass* c_MeshFilter = nullptr;
    Il2CppClass* c_Mesh = nullptr;
    Il2CppClass* c_Scene = nullptr;
    Il2CppClass* c_SceneManager = nullptr;
    Il2CppClass* c_Canvas = nullptr;
    Il2CppClass* c_UiRawImage = nullptr;
    Il2CppClass* c_UiImage = nullptr;
    Il2CppClass* c_UiGraphic = nullptr;
    Il2CppClass* c_DicingImage = nullptr;
    Il2CppClass* c_SpriteSkin = nullptr;
    Il2CppClass* c_CubismModel = nullptr;
    Il2CppClass* c_CubismDrawable = nullptr;
    std::vector<Il2CppClass*> c_SpineTypes;

    // System.Type cached objects
    Il2CppObject* t_Transform = nullptr;
    Il2CppObject* t_SkinnedMeshRenderer = nullptr;
    Il2CppObject* t_MeshRenderer = nullptr;
    Il2CppObject* t_SpriteRenderer = nullptr;
    Il2CppObject* t_MeshFilter = nullptr;
    Il2CppObject* t_Canvas = nullptr;
    Il2CppObject* t_UiRawImage = nullptr;
    Il2CppObject* t_UiImage = nullptr;
    Il2CppObject* t_UiGraphic = nullptr;
    Il2CppObject* t_DicingImage = nullptr;
    Il2CppObject* t_SpriteSkin = nullptr;
    Il2CppObject* t_CubismModel = nullptr;
    Il2CppObject* t_CubismDrawable = nullptr;
    Il2CppObject* t_Component = nullptr;

    // Fields
    FieldInfo* f_objCachedPtr = nullptr;

    // Methods
    const MethodInfo* m_Object_get_name = nullptr;
    const MethodInfo* m_Object_op_Inequality = nullptr;
    const MethodInfo* m_GameObject_get_transform = nullptr;
    const MethodInfo* m_GameObject_get_activeInHierarchy = nullptr;
    const MethodInfo* m_GameObject_get_scene = nullptr;
    const MethodInfo* m_GameObject_GetComponentsInChildren = nullptr;
    const MethodInfo* m_GameObject_GetComponents = nullptr;
    const MethodInfo* m_Component_get_transform = nullptr;
    const MethodInfo* m_Component_get_gameObject = nullptr;
    const MethodInfo* m_Component_GetComponent = nullptr;
    const MethodInfo* m_Component_GetComponentInParent = nullptr;
    const MethodInfo* m_Behaviour_get_enabled = nullptr;
    const MethodInfo* m_Transform_get_parent = nullptr;
    const MethodInfo* m_Transform_get_position = nullptr;
    const MethodInfo* m_Transform_get_lossyScale = nullptr;
    const MethodInfo* m_Transform_TransformPoint = nullptr;
    const MethodInfo* m_SkinnedMesh_get_bones = nullptr;
    const MethodInfo* m_SkinnedMesh_get_rootBone = nullptr;
    const MethodInfo* m_MeshFilter_get_sharedMesh = nullptr;
    const MethodInfo* m_Mesh_get_vertices = nullptr;
    const MethodInfo* m_Camera_get_main = nullptr;
    const MethodInfo* m_Camera_get_allCameras = nullptr;
    const MethodInfo* m_Camera_get_orthographic = nullptr;
    const MethodInfo* m_Camera_WorldToScreenPoint = nullptr;
    const MethodInfo* m_Screen_get_width = nullptr;
    const MethodInfo* m_Screen_get_height = nullptr;
    const MethodInfo* m_Time_get_realtimeSinceStartup = nullptr;
    const MethodInfo* m_Time_get_timeScale = nullptr;
    const MethodInfo* m_Time_set_timeScale = nullptr;
    const MethodInfo* m_App_get_runInBackground = nullptr;
    const MethodInfo* m_App_set_runInBackground = nullptr;
    const MethodInfo* m_App_get_productName = nullptr;
    const MethodInfo* m_Resources_FindObjectsOfTypeAll = nullptr;
    const MethodInfo* m_ResourcesApiInternal_FindObjectsOfTypeAll = nullptr;
    const MethodInfo* m_Object_FindObjectsOfType_2 = nullptr;
    const MethodInfo* m_Object_FindObjectsOfType_1 = nullptr;
    const MethodInfo* m_Object_FindObjectsByType_3 = nullptr;
    const MethodInfo* m_SceneManager_get_sceneCount = nullptr;
    const MethodInfo* m_SceneManager_GetSceneAt = nullptr;
    const MethodInfo* m_SceneManager_GetActiveScene = nullptr;
    const MethodInfo* m_Scene_get_name = nullptr;
    const MethodInfo* m_Scene_get_isLoaded = nullptr;
    const MethodInfo* m_Scene_IsValid = nullptr;
    const MethodInfo* m_Scene_GetRootGameObjects = nullptr;
    const MethodInfo* m_Canvas_get_rootCanvas = nullptr;
    const MethodInfo* m_Canvas_get_renderMode = nullptr;
    const MethodInfo* m_Canvas_get_worldCamera = nullptr;

    // Native icall fallbacks (immune to IL2CPP Managed Code Stripping!)
    Il2CppArray* (*ic_ResourcesFindObjectsOfTypeAll)(Il2CppObject* typeObj) = nullptr;
    Il2CppArray* (*ic_ObjectFindObjectsOfType)(Il2CppObject* typeObj, bool includeInactive) = nullptr;
    Il2CppArray* (*ic_ObjectFindObjectsByType)(Il2CppObject* typeObj, int inactive, int sortMode) = nullptr;
    int (*ic_ScreenGetWidth)() = nullptr;
    int (*ic_ScreenGetHeight)() = nullptr;
    Il2CppObject* (*ic_CameraGetMain)() = nullptr;
    Il2CppArray* (*ic_SkinnedMeshGetBones)(Il2CppObject* smr) = nullptr;
    Il2CppObject* (*ic_SkinnedMeshGetRootBone)(Il2CppObject* smr) = nullptr;
    Il2CppObject* (*ic_ComponentGetTransform)(Il2CppObject* comp) = nullptr;
    Il2CppObject* (*ic_ComponentGetGameObject)(Il2CppObject* comp) = nullptr;
    bool (*ic_GameObjectGetActiveInHierarchy)(Il2CppObject* go) = nullptr;
};

UnityBindings g_u;

Il2CppObject* TypeObjOf(Il2CppClass* klass) {
    if (!klass || !g_api.class_get_type || !g_api.type_get_object)
        return nullptr;
    const Il2CppType* t = g_api.class_get_type(klass);
    return t ? g_api.type_get_object(t) : nullptr;
}

Il2CppClass* FindClassAcrossAssemblies(const char* ns, const char* name) {
    if (!g_domain) return nullptr;
    size_t count = 0;
    const Il2CppAssembly** asms = g_api.domain_get_assemblies(g_domain, &count);
    if (!asms) return nullptr;

    for (size_t i = 0; i < count; ++i) {
        const Il2CppImage* img = g_api.assembly_get_image(asms[i]);
        if (!img) continue;
        Il2CppClass* k = g_api.class_from_name(img, ns, name);
        if (k) return k;
    }
    return nullptr;
}

const MethodInfo* FindMethodInHierarchy(Il2CppClass* klass, const char* name, int argCount) {
    Il2CppClass* cur = klass;
    int guard = 0;
    while (cur && guard++ < 16) {
        const MethodInfo* m = g_api.class_get_method_from_name(cur, name, argCount);
        if (m) return m;
        cur = g_api.class_get_parent ? g_api.class_get_parent(cur) : nullptr;
    }
    return nullptr;
}

FieldInfo* FindFieldInHierarchy(Il2CppClass* klass, const char* name) {
    if (!g_api.class_get_field_from_name) return nullptr;
    Il2CppClass* cur = klass;
    int guard = 0;
    while (cur && guard++ < 16) {
        FieldInfo* f = g_api.class_get_field_from_name(cur, name);
        if (f) return f;
        cur = g_api.class_get_parent ? g_api.class_get_parent(cur) : nullptr;
    }
    return nullptr;
}

const PropertyInfo* FindPropertyInHierarchy(Il2CppClass* klass, const char* name) {
    if (!g_api.class_get_property_from_name) return nullptr;
    Il2CppClass* cur = klass;
    int guard = 0;
    while (cur && guard++ < 16) {
        const PropertyInfo* p = g_api.class_get_property_from_name(cur, name);
        if (p) return p;
        cur = g_api.class_get_parent ? g_api.class_get_parent(cur) : nullptr;
    }
    return nullptr;
}

bool InitUnityBindings() {
    if (g_u.initialized) return true;
    g_domain = g_api.domain_get();
    if (!g_domain) return false;

    size_t asmCount = 0;
    const Il2CppAssembly** asms = g_api.domain_get_assemblies(g_domain, &asmCount);
    if (!asms || asmCount == 0) return false;

    g_u.c_Object = FindClassAcrossAssemblies("UnityEngine", "Object");
    g_u.c_Transform = FindClassAcrossAssemblies("UnityEngine", "Transform");
    g_u.c_GameObject = FindClassAcrossAssemblies("UnityEngine", "GameObject");
    g_u.c_Component = FindClassAcrossAssemblies("UnityEngine", "Component");
    if (!g_u.c_Object || !g_u.c_Transform || !g_u.c_GameObject || !g_u.c_Component)
        return false;

    g_u.c_Behaviour = FindClassAcrossAssemblies("UnityEngine", "Behaviour");
    g_u.c_Camera = FindClassAcrossAssemblies("UnityEngine", "Camera");
    g_u.c_Screen = FindClassAcrossAssemblies("UnityEngine", "Screen");
    g_u.c_Time = FindClassAcrossAssemblies("UnityEngine", "Time");
    g_u.c_Application = FindClassAcrossAssemblies("UnityEngine", "Application");
    g_u.c_Resources = FindClassAcrossAssemblies("UnityEngine", "Resources");
    g_u.c_ResourcesApiInternal = FindClassAcrossAssemblies("UnityEngine", "ResourcesAPIInternal");
    g_u.c_SkinnedMeshRenderer = FindClassAcrossAssemblies("UnityEngine", "SkinnedMeshRenderer");
    g_u.c_MeshRenderer = FindClassAcrossAssemblies("UnityEngine", "MeshRenderer");
    g_u.c_SpriteRenderer = FindClassAcrossAssemblies("UnityEngine", "SpriteRenderer");
    g_u.c_MeshFilter = FindClassAcrossAssemblies("UnityEngine", "MeshFilter");
    g_u.c_Mesh = FindClassAcrossAssemblies("UnityEngine", "Mesh");
    g_u.c_Scene = FindClassAcrossAssemblies("UnityEngine.SceneManagement", "Scene");
    g_u.c_SceneManager = FindClassAcrossAssemblies("UnityEngine.SceneManagement", "SceneManager");
    g_u.c_Canvas = FindClassAcrossAssemblies("UnityEngine", "Canvas");
    g_u.c_UiRawImage = FindClassAcrossAssemblies("UnityEngine.UI", "RawImage");
    g_u.c_UiImage = FindClassAcrossAssemblies("UnityEngine.UI", "Image");
    g_u.c_UiGraphic = FindClassAcrossAssemblies("UnityEngine.UI", "Graphic");

    // Scan images once for Spine / Live2D / SpriteSkin / DicingImage
    if (g_api.image_get_class_count && g_api.image_get_class) {
        for (size_t i = 0; i < asmCount; ++i) {
            const Il2CppImage* img = g_api.assembly_get_image(asms[i]);
            if (!img) continue;
            const char* imgName = g_api.image_get_name(img);
            if (!imgName) continue;
            if (std::strncmp(imgName, "mscorlib", 8) == 0 ||
                std::strncmp(imgName, "System", 6) == 0 ||
                std::strncmp(imgName, "Mono.", 5) == 0 ||
                std::strncmp(imgName, "netstandard", 11) == 0) {
                continue;
            }
            size_t cc = g_api.image_get_class_count(img);
            for (size_t j = 0; j < cc; ++j) {
                Il2CppClass* k = const_cast<Il2CppClass*>(g_api.image_get_class(img, j));
                if (!k) continue;
                if (g_api.class_is_abstract && g_api.class_is_abstract(k)) continue;
                const char* cname = g_api.class_get_name(k);
                if (!cname) continue;

                if (std::strcmp(cname, "SkeletonAnimation") == 0 ||
                    std::strcmp(cname, "SkeletonRenderer") == 0 ||
                    std::strcmp(cname, "SkeletonGraphic") == 0 ||
                    std::strcmp(cname, "SkeletonMecanim") == 0) {
                    if (std::find(g_u.c_SpineTypes.begin(), g_u.c_SpineTypes.end(), k) == g_u.c_SpineTypes.end())
                        g_u.c_SpineTypes.push_back(k);
                } else if (!g_u.c_CubismModel && std::strcmp(cname, "CubismModel") == 0) {
                    g_u.c_CubismModel = k;
                } else if (!g_u.c_CubismDrawable && std::strcmp(cname, "CubismDrawable") == 0) {
                    g_u.c_CubismDrawable = k;
                } else if (!g_u.c_SpriteSkin && std::strcmp(cname, "SpriteSkin") == 0) {
                    g_u.c_SpriteSkin = k;
                } else if (!g_u.c_DicingImage && std::strcmp(cname, "DicingImage") == 0) {
                    g_u.c_DicingImage = k;
                }
            }
        }
    }

    // Cache System.Type objects
    g_u.t_Transform = TypeObjOf(g_u.c_Transform);
    g_u.t_Component = TypeObjOf(g_u.c_Component);
    g_u.t_SkinnedMeshRenderer = TypeObjOf(g_u.c_SkinnedMeshRenderer);
    g_u.t_MeshRenderer = TypeObjOf(g_u.c_MeshRenderer);
    g_u.t_SpriteRenderer = TypeObjOf(g_u.c_SpriteRenderer);
    g_u.t_MeshFilter = TypeObjOf(g_u.c_MeshFilter);
    g_u.t_Canvas = TypeObjOf(g_u.c_Canvas);
    g_u.t_UiRawImage = TypeObjOf(g_u.c_UiRawImage);
    g_u.t_UiImage = TypeObjOf(g_u.c_UiImage);
    g_u.t_UiGraphic = TypeObjOf(g_u.c_UiGraphic);
    g_u.t_DicingImage = TypeObjOf(g_u.c_DicingImage);
    g_u.t_SpriteSkin = TypeObjOf(g_u.c_SpriteSkin);
    g_u.t_CubismModel = TypeObjOf(g_u.c_CubismModel);
    g_u.t_CubismDrawable = TypeObjOf(g_u.c_CubismDrawable);

    // Core field & methods
    g_u.f_objCachedPtr = FindFieldInHierarchy(g_u.c_Object, "m_CachedPtr");
    g_u.m_Object_get_name = FindMethodInHierarchy(g_u.c_Object, "get_name", 0);
    g_u.m_Object_op_Inequality = FindMethodInHierarchy(g_u.c_Object, "op_Inequality", 2);
    g_u.m_GameObject_get_transform = FindMethodInHierarchy(g_u.c_GameObject, "get_transform", 0);
    g_u.m_GameObject_get_activeInHierarchy = FindMethodInHierarchy(g_u.c_GameObject, "get_activeInHierarchy", 0);
    g_u.m_GameObject_get_scene = FindMethodInHierarchy(g_u.c_GameObject, "get_scene", 0);
    g_u.m_GameObject_GetComponentsInChildren = FindMethodInHierarchy(g_u.c_GameObject, "GetComponentsInChildren", 2);
    g_u.m_GameObject_GetComponents = FindMethodInHierarchy(g_u.c_GameObject, "GetComponents", 1);
    g_u.m_Component_get_transform = FindMethodInHierarchy(g_u.c_Component, "get_transform", 0);
    g_u.m_Component_get_gameObject = FindMethodInHierarchy(g_u.c_Component, "get_gameObject", 0);
    g_u.m_Component_GetComponent = FindMethodInHierarchy(g_u.c_Component, "GetComponent", 1);
    g_u.m_Component_GetComponentInParent = FindMethodInHierarchy(g_u.c_Component, "GetComponentInParent", 1);
    g_u.m_Behaviour_get_enabled = FindMethodInHierarchy(g_u.c_Behaviour, "get_enabled", 0);
    g_u.m_Transform_get_parent = FindMethodInHierarchy(g_u.c_Transform, "get_parent", 0);
    g_u.m_Transform_get_position = FindMethodInHierarchy(g_u.c_Transform, "get_position", 0);
    g_u.m_Transform_get_lossyScale = FindMethodInHierarchy(g_u.c_Transform, "get_lossyScale", 0);
    g_u.m_Transform_TransformPoint = FindMethodInHierarchy(g_u.c_Transform, "TransformPoint", 1);
    g_u.m_SkinnedMesh_get_bones = FindMethodInHierarchy(g_u.c_SkinnedMeshRenderer, "get_bones", 0);
    g_u.m_SkinnedMesh_get_rootBone = FindMethodInHierarchy(g_u.c_SkinnedMeshRenderer, "get_rootBone", 0);
    g_u.m_MeshFilter_get_sharedMesh = FindMethodInHierarchy(g_u.c_MeshFilter, "get_sharedMesh", 0);
    g_u.m_Mesh_get_vertices = FindMethodInHierarchy(g_u.c_Mesh, "get_vertices", 0);
    g_u.m_Camera_get_main = FindMethodInHierarchy(g_u.c_Camera, "get_main", 0);
    g_u.m_Camera_get_allCameras = FindMethodInHierarchy(g_u.c_Camera, "get_allCameras", 0);
    g_u.m_Camera_get_orthographic = FindMethodInHierarchy(g_u.c_Camera, "get_orthographic", 0);
    g_u.m_Camera_WorldToScreenPoint = FindMethodInHierarchy(g_u.c_Camera, "WorldToScreenPoint", 1);
    g_u.m_Screen_get_width = FindMethodInHierarchy(g_u.c_Screen, "get_width", 0);
    g_u.m_Screen_get_height = FindMethodInHierarchy(g_u.c_Screen, "get_height", 0);
    g_u.m_Time_get_realtimeSinceStartup = FindMethodInHierarchy(g_u.c_Time, "get_realtimeSinceStartup", 0);
    g_u.m_Time_get_timeScale = FindMethodInHierarchy(g_u.c_Time, "get_timeScale", 0);
    g_u.m_Time_set_timeScale = FindMethodInHierarchy(g_u.c_Time, "set_timeScale", 1);
    g_u.m_App_get_runInBackground = FindMethodInHierarchy(g_u.c_Application, "get_runInBackground", 0);
    g_u.m_App_set_runInBackground = FindMethodInHierarchy(g_u.c_Application, "set_runInBackground", 1);
    g_u.m_App_get_productName = FindMethodInHierarchy(g_u.c_Application, "get_productName", 0);
    g_u.m_Resources_FindObjectsOfTypeAll = FindMethodInHierarchy(g_u.c_Resources, "FindObjectsOfTypeAll", 1);
    g_u.m_ResourcesApiInternal_FindObjectsOfTypeAll = FindMethodInHierarchy(g_u.c_ResourcesApiInternal, "FindObjectsOfTypeAll", 1);
    g_u.m_Object_FindObjectsOfType_2 = FindMethodInHierarchy(g_u.c_Object, "FindObjectsOfType", 2);
    g_u.m_Object_FindObjectsOfType_1 = FindMethodInHierarchy(g_u.c_Object, "FindObjectsOfType", 1);
    g_u.m_Object_FindObjectsByType_3 = FindMethodInHierarchy(g_u.c_Object, "FindObjectsByType", 3);
    g_u.m_SceneManager_get_sceneCount = FindMethodInHierarchy(g_u.c_SceneManager, "get_sceneCount", 0);
    g_u.m_SceneManager_GetSceneAt = FindMethodInHierarchy(g_u.c_SceneManager, "GetSceneAt", 1);
    g_u.m_SceneManager_GetActiveScene = FindMethodInHierarchy(g_u.c_SceneManager, "GetActiveScene", 0);
    g_u.m_Scene_get_name = FindMethodInHierarchy(g_u.c_Scene, "get_name", 0);
    g_u.m_Scene_get_isLoaded = FindMethodInHierarchy(g_u.c_Scene, "get_isLoaded", 0);
    g_u.m_Scene_IsValid = FindMethodInHierarchy(g_u.c_Scene, "IsValid", 0);
    g_u.m_Scene_GetRootGameObjects = FindMethodInHierarchy(g_u.c_Scene, "GetRootGameObjects", 0);
    g_u.m_Canvas_get_rootCanvas = FindMethodInHierarchy(g_u.c_Canvas, "get_rootCanvas", 0);
    g_u.m_Canvas_get_renderMode = FindMethodInHierarchy(g_u.c_Canvas, "get_renderMode", 0);
    g_u.m_Canvas_get_worldCamera = FindMethodInHierarchy(g_u.c_Canvas, "get_worldCamera", 0);

    // Resolve native UnityPlayer icalls as stripping-proof fallbacks
    if (g_api.resolve_icall) {
        auto resolveFirst = [](std::initializer_list<const char*> names) -> void* {
            for (const char* n : names) {
                if (void* p = g_api.resolve_icall(n)) return p;
            }
            return nullptr;
        };
        g_u.ic_ResourcesFindObjectsOfTypeAll = reinterpret_cast<decltype(g_u.ic_ResourcesFindObjectsOfTypeAll)>(
            resolveFirst({ "UnityEngine.ResourcesAPIInternal::FindObjectsOfTypeAll",
                           "UnityEngine.Resources::FindObjectsOfTypeAll",
                           "UnityEngine.Object::FindObjectsOfTypeIncludingAssets" }));
        g_u.ic_ObjectFindObjectsOfType = reinterpret_cast<decltype(g_u.ic_ObjectFindObjectsOfType)>(
            resolveFirst({ "UnityEngine.Object::FindObjectsOfType(System.Type,System.Boolean)",
                           "UnityEngine.Object::FindObjectsOfType" }));
        g_u.ic_ObjectFindObjectsByType = reinterpret_cast<decltype(g_u.ic_ObjectFindObjectsByType)>(
            resolveFirst({ "UnityEngine.Object::FindObjectsByType(System.Type,UnityEngine.FindObjectsInactive,UnityEngine.FindObjectsSortMode)",
                           "UnityEngine.Object::FindObjectsByType" }));
        g_u.ic_ScreenGetWidth = reinterpret_cast<decltype(g_u.ic_ScreenGetWidth)>(
            resolveFirst({ "UnityEngine.Screen::get_width" }));
        g_u.ic_ScreenGetHeight = reinterpret_cast<decltype(g_u.ic_ScreenGetHeight)>(
            resolveFirst({ "UnityEngine.Screen::get_height" }));
        g_u.ic_CameraGetMain = reinterpret_cast<decltype(g_u.ic_CameraGetMain)>(
            resolveFirst({ "UnityEngine.Camera::get_main" }));
        g_u.ic_SkinnedMeshGetBones = reinterpret_cast<decltype(g_u.ic_SkinnedMeshGetBones)>(
            resolveFirst({ "UnityEngine.SkinnedMeshRenderer::get_bones" }));
        g_u.ic_SkinnedMeshGetRootBone = reinterpret_cast<decltype(g_u.ic_SkinnedMeshGetRootBone)>(
            resolveFirst({ "UnityEngine.SkinnedMeshRenderer::get_rootBone" }));
        g_u.ic_ComponentGetTransform = reinterpret_cast<decltype(g_u.ic_ComponentGetTransform)>(
            resolveFirst({ "UnityEngine.Component::get_transform" }));
        g_u.ic_ComponentGetGameObject = reinterpret_cast<decltype(g_u.ic_ComponentGetGameObject)>(
            resolveFirst({ "UnityEngine.Component::get_gameObject" }));
        g_u.ic_GameObjectGetActiveInHierarchy = reinterpret_cast<decltype(g_u.ic_GameObjectGetActiveInHierarchy)>(
            resolveFirst({ "UnityEngine.GameObject::get_activeInHierarchy" }));
    }

    g_u.initialized = true;
    LOG_INFO("IL2CPP bindings ready: asms=%zu spine=%zu cubism=%d spriteSkin=%d ui=%d cachedPtr=%d | findRes=%d/%d icRes=%d findObj=%d/%d icObj=%d getScene=%d getBones=%d/%d getPos=%d w2s=%d",
             asmCount,
             g_u.c_SpineTypes.size(),
             g_u.c_CubismModel ? 1 : 0,
             g_u.c_SpriteSkin ? 1 : 0,
             g_u.c_UiImage ? 1 : 0,
             g_u.f_objCachedPtr ? 1 : 0,
             g_u.m_Resources_FindObjectsOfTypeAll ? 1 : 0,
             g_u.m_ResourcesApiInternal_FindObjectsOfTypeAll ? 1 : 0,
             g_u.ic_ResourcesFindObjectsOfTypeAll ? 1 : 0,
             g_u.m_Object_FindObjectsOfType_2 ? 1 : 0,
             g_u.m_Object_FindObjectsByType_3 ? 1 : 0,
             g_u.ic_ObjectFindObjectsOfType ? 1 : 0,
             g_u.m_GameObject_get_scene ? 1 : 0,
             g_u.m_SkinnedMesh_get_bones ? 1 : 0,
             g_u.ic_SkinnedMeshGetBones ? 1 : 0,
             g_u.m_Transform_get_position ? 1 : 0,
             g_u.m_Camera_WorldToScreenPoint ? 1 : 0);
    return true;
}

// ============================================================================
// Unity Helper Calls
// ============================================================================
bool IsUnityAlive(Il2CppObject* obj) {
    if (!obj) return false;
    if (g_u.f_objCachedPtr) {
        void* ptr = nullptr;
        if (!SafeFieldGetValue(obj, g_u.f_objCachedPtr, &ptr))
            return false;
        return ptr != nullptr;
    }
    if (g_u.m_Object_op_Inequality) {
        void* args[2] = { obj, nullptr };
        Il2CppObject* res = SafeInvoke(g_u.m_Object_op_Inequality, nullptr, args);
        bool b = false;
        return SafeUnbox(res, b) && b;
    }
    return true;
}

std::string GetObjectName(Il2CppObject* obj) {
    if (!IsUnityAlive(obj) || !g_u.m_Object_get_name) return {};
    Il2CppObject* s = SafeInvoke(g_u.m_Object_get_name, obj, nullptr);
    return g_api.ReadStringUtf8(reinterpret_cast<Il2CppString*>(s));
}

Il2CppArray* SafeCallFindResIcall(Il2CppArray* (*fn)(Il2CppObject*), Il2CppObject* typeObj) {
    if (!fn || !typeObj) return nullptr;
    __try { return fn(typeObj); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return nullptr; }
}

Il2CppArray* SafeCallFindObjIcall(Il2CppArray* (*fn)(Il2CppObject*, bool), Il2CppObject* typeObj, bool incInactive) {
    if (!fn || !typeObj) return nullptr;
    __try { return fn(typeObj, incInactive); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return nullptr; }
}

Il2CppArray* SafeCallFindByTypeIcall(Il2CppArray* (*fn)(Il2CppObject*, int, int), Il2CppObject* typeObj, int incInactive, int sortMode) {
    if (!fn || !typeObj) return nullptr;
    __try { return fn(typeObj, incInactive, sortMode); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return nullptr; }
}

Il2CppObject* SafeCallObj1Icall(Il2CppObject* (*fn)(Il2CppObject*), Il2CppObject* arg) {
    if (!fn || !arg) return nullptr;
    __try { return fn(arg); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return nullptr; }
}

Il2CppObject* SafeCallObj0Icall(Il2CppObject* (*fn)()) {
    if (!fn) return nullptr;
    __try { return fn(); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return nullptr; }
}

bool SafeCallBool1Icall(bool (*fn)(Il2CppObject*), Il2CppObject* arg) {
    if (!fn || !arg) return false;
    __try { return fn(arg); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

int SafeCallInt0Icall(int (*fn)()) {
    if (!fn) return 0;
    __try { return fn(); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return 0; }
}

Il2CppObject* GetTransform(Il2CppObject* comp) {
    if (!IsUnityAlive(comp)) return nullptr;
    Il2CppClass* k = g_api.object_get_class(comp);
    if (k == g_u.c_Transform || (g_api.class_is_subclass_of && g_u.c_Transform && g_api.class_is_subclass_of(k, g_u.c_Transform, false)))
        return comp;
    Il2CppObject* t = g_u.m_Component_get_transform
        ? SafeInvoke(g_u.m_Component_get_transform, comp, nullptr)
        : SafeCallObj1Icall(g_u.ic_ComponentGetTransform, comp);
    return IsUnityAlive(t) ? t : nullptr;
}

Il2CppObject* GetGameObject(Il2CppObject* comp) {
    if (!IsUnityAlive(comp)) return nullptr;
    Il2CppObject* go = g_u.m_Component_get_gameObject
        ? SafeInvoke(g_u.m_Component_get_gameObject, comp, nullptr)
        : SafeCallObj1Icall(g_u.ic_ComponentGetGameObject, comp);
    return IsUnityAlive(go) ? go : nullptr;
}

bool IsGameObjectActive(Il2CppObject* go) {
    if (!IsUnityAlive(go)) return false;
    if (g_u.m_GameObject_get_activeInHierarchy) {
        Il2CppObject* r = SafeInvoke(g_u.m_GameObject_get_activeInHierarchy, go, nullptr);
        bool b = false;
        return SafeUnbox(r, b) && b;
    }
    if (g_u.ic_GameObjectGetActiveInHierarchy)
        return SafeCallBool1Icall(g_u.ic_GameObjectGetActiveInHierarchy, go);
    return true;
}

bool IsBehaviourEnabled(Il2CppObject* comp) {
    if (!IsUnityAlive(comp)) return false;
    if (!g_u.c_Behaviour || !g_u.m_Behaviour_get_enabled || !g_api.class_is_subclass_of)
        return true;
    Il2CppClass* k = g_api.object_get_class(comp);
    if (!k || !g_api.class_is_subclass_of(k, g_u.c_Behaviour, false))
        return true;
    Il2CppObject* r = SafeInvoke(g_u.m_Behaviour_get_enabled, comp, nullptr);
    bool b = false;
    return SafeUnbox(r, b) && b;
}

bool IsSceneValidForGo(Il2CppObject* go) {
    if (!IsUnityAlive(go)) return false;
    // 若 GameObject.get_scene 被 IL2CPP 裁剪，则改用 activeInHierarchy 过滤，绝不整批丢弃！
    if (!g_u.m_GameObject_get_scene)
        return IsGameObjectActive(go);
    Il2CppObject* boxedScene = SafeInvoke(g_u.m_GameObject_get_scene, go, nullptr);
    if (!boxedScene) return IsGameObjectActive(go);
    void* sceneVal = g_api.object_unbox(boxedScene);
    if (!sceneVal) return false;
    if (g_u.m_Scene_IsValid) {
        Il2CppObject* r = SafeInvoke(g_u.m_Scene_IsValid, sceneVal, nullptr);
        bool b = false;
        return SafeUnbox(r, b) && b;
    }
    int32_t handle = *reinterpret_cast<int32_t*>(sceneVal);
    return handle != 0;
}

Il2CppObject* GetParentTransform(Il2CppObject* t) {
    if (!IsUnityAlive(t) || !g_u.m_Transform_get_parent) return nullptr;
    Il2CppObject* p = SafeInvoke(g_u.m_Transform_get_parent, t, nullptr);
    return IsUnityAlive(p) ? p : nullptr;
}

bool GetTransformPosition(Il2CppObject* t, Vector3& out) {
    out = { 0.0f, 0.0f, 0.0f };
    if (!IsUnityAlive(t) || !g_u.m_Transform_get_position) return false;
    Il2CppObject* r = SafeInvoke(g_u.m_Transform_get_position, t, nullptr);
    return SafeUnbox(r, out);
}

bool GetTransformLossyScale(Il2CppObject* t, Vector3& out) {
    out = { 1.0f, 1.0f, 1.0f };
    if (!IsUnityAlive(t) || !g_u.m_Transform_get_lossyScale) return false;
    Il2CppObject* r = SafeInvoke(g_u.m_Transform_get_lossyScale, t, nullptr);
    return SafeUnbox(r, out);
}

float ReadPlanarScale(Il2CppObject* t) {
    Vector3 ls;
    if (!GetTransformLossyScale(t, ls)) return 1.0f;
    float s = (std::fabs(ls.x) + std::fabs(ls.y)) * 0.5f;
    return s > 1e-5f ? s : 1.0f;
}

Vector3 TransformPoint(Il2CppObject* t, Vector3 local) {
    if (!IsUnityAlive(t) || !g_u.m_Transform_TransformPoint) return local;
    void* args[1] = { &local };
    Il2CppObject* r = SafeInvoke(g_u.m_Transform_TransformPoint, t, args);
    Vector3 out = local;
    SafeUnbox(r, out);
    return out;
}

Il2CppObject* GetComponentOfType(Il2CppObject* comp, Il2CppObject* typeObj) {
    if (!IsUnityAlive(comp) || !typeObj || !g_u.m_Component_GetComponent) return nullptr;
    void* args[1] = { typeObj };
    Il2CppObject* r = SafeInvoke(g_u.m_Component_GetComponent, comp, args);
    return IsUnityAlive(r) ? r : nullptr;
}

Il2CppObject* GetComponentInParentOfType(Il2CppObject* comp, Il2CppObject* typeObj) {
    if (!IsUnityAlive(comp) || !typeObj || !g_u.m_Component_GetComponentInParent) return nullptr;
    void* args[1] = { typeObj };
    Il2CppObject* r = SafeInvoke(g_u.m_Component_GetComponentInParent, comp, args);
    return IsUnityAlive(r) ? r : nullptr;
}

std::string PathOf(Il2CppObject* t) {
    if (!IsUnityAlive(t)) return {};
    std::string path = GetObjectName(t);
    Il2CppObject* p = GetParentTransform(t);
    int depth = 0;
    while (p && depth++ < 32) {
        std::string pn = GetObjectName(p);
        path = pn + "/" + path;
        p = GetParentTransform(p);
    }
    return path;
}

std::string GetActiveSceneName() {
    if (!g_u.m_SceneManager_GetActiveScene || !g_u.m_Scene_get_name) return {};
    Il2CppObject* boxedScene = SafeInvoke(g_u.m_SceneManager_GetActiveScene, nullptr, nullptr);
    if (!boxedScene) return {};
    void* sceneVal = g_api.object_unbox(boxedScene);
    if (!sceneVal) return {};
    Il2CppObject* s = SafeInvoke(g_u.m_Scene_get_name, sceneVal, nullptr);
    return g_api.ReadStringUtf8(reinterpret_cast<Il2CppString*>(s));
}

std::string GetProductName() {
    if (!g_u.m_App_get_productName) return {};
    Il2CppObject* s = SafeInvoke(g_u.m_App_get_productName, nullptr, nullptr);
    return g_api.ReadStringUtf8(reinterpret_cast<Il2CppString*>(s));
}

int GetScreenWidth() {
    if (g_u.m_Screen_get_width) {
        Il2CppObject* r = SafeInvoke(g_u.m_Screen_get_width, nullptr, nullptr);
        int v = 0;
        if (SafeUnbox(r, v)) return v;
    }
    if (g_u.ic_ScreenGetWidth) return SafeCallInt0Icall(g_u.ic_ScreenGetWidth);
    return 0;
}

int GetScreenHeight() {
    if (g_u.m_Screen_get_height) {
        Il2CppObject* r = SafeInvoke(g_u.m_Screen_get_height, nullptr, nullptr);
        int v = 0;
        if (SafeUnbox(r, v)) return v;
    }
    if (g_u.ic_ScreenGetHeight) return SafeCallInt0Icall(g_u.ic_ScreenGetHeight);
    return 0;
}

float GetRealtimeSinceStartup() {
    if (g_u.m_Time_get_realtimeSinceStartup) {
        Il2CppObject* r = SafeInvoke(g_u.m_Time_get_realtimeSinceStartup, nullptr, nullptr);
        float v = 0.0f;
        if (SafeUnbox(r, v)) return v;
    }
    static ULONGLONG t0 = GetTickCount64();
    return static_cast<float>(GetTickCount64() - t0) / 1000.0f;
}

void KeepRunningInBackground() {
    if (g_u.m_App_get_runInBackground && g_u.m_App_set_runInBackground) {
        Il2CppObject* r = SafeInvoke(g_u.m_App_get_runInBackground, nullptr, nullptr);
        bool cur = false;
        if (!SafeUnbox(r, cur) || !cur) {
            bool on = true;
            void* args[1] = { &on };
            SafeInvoke(g_u.m_App_set_runInBackground, nullptr, args);
        }
    }
}

Il2CppObject* GetMainOrFirstCamera() {
    if (g_u.m_Camera_get_main) {
        Il2CppObject* cam = SafeInvoke(g_u.m_Camera_get_main, nullptr, nullptr);
        if (IsUnityAlive(cam)) return cam;
    } else if (g_u.ic_CameraGetMain) {
        Il2CppObject* cam = SafeCallObj0Icall(g_u.ic_CameraGetMain);
        if (IsUnityAlive(cam)) return cam;
    }
    if (g_u.m_Camera_get_allCameras) {
        Il2CppArray* arr = reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_Camera_get_allCameras, nullptr, nullptr));
        if (arr) {
            uint32_t len = g_api.array_length(arr);
            for (uint32_t i = 0; i < len; ++i) {
                Il2CppObject* c = g_api.ReadArrayObject(arr, i);
                if (IsUnityAlive(c) && IsBehaviourEnabled(c))
                    return c;
            }
        }
    }
    return nullptr;
}

void ResolveCanvasProjection(Il2CppObject* comp, Il2CppObject*& outCam, bool& outScreenSpace) {
    outCam = nullptr;
    outScreenSpace = false;
    if (g_u.t_Canvas && IsUnityAlive(comp)) {
        Il2CppObject* canvas = GetComponentInParentOfType(comp, g_u.t_Canvas);
        if (IsUnityAlive(canvas)) {
            Il2CppObject* rootCanvas = canvas;
            if (g_u.m_Canvas_get_rootCanvas) {
                Il2CppObject* rc = SafeInvoke(g_u.m_Canvas_get_rootCanvas, canvas, nullptr);
                if (IsUnityAlive(rc)) rootCanvas = rc;
            }
            if (g_u.m_Canvas_get_renderMode) {
                Il2CppObject* r = SafeInvoke(g_u.m_Canvas_get_renderMode, rootCanvas, nullptr);
                int rm = -1;
                if (SafeUnbox(r, rm) && rm == 0) {
                    outScreenSpace = true;
                    outCam = nullptr;
                    return;
                }
            }
            if (g_u.m_Canvas_get_worldCamera) {
                Il2CppObject* wcam = SafeInvoke(g_u.m_Canvas_get_worldCamera, rootCanvas, nullptr);
                if (!IsUnityAlive(wcam) && rootCanvas != canvas)
                    wcam = SafeInvoke(g_u.m_Canvas_get_worldCamera, canvas, nullptr);
                if (IsUnityAlive(wcam)) {
                    outCam = wcam;
                    return;
                }
            }
        }
    }
    outCam = GetMainOrFirstCamera();
}

std::string GroupOfTransform(Il2CppObject* t) {
    if (!IsUnityAlive(t)) return {};
    Il2CppObject* canvas = g_u.t_Canvas ? GetComponentInParentOfType(t, g_u.t_Canvas) : nullptr;
    Il2CppObject* canvasT = IsUnityAlive(canvas) ? GetTransform(canvas) : nullptr;
    Il2CppObject* cur = t;
    Il2CppObject* p = GetParentTransform(t);
    int steps = 0;
    while (p && steps++ < 64) {
        if (canvasT && p == canvasT) break;
        cur = p;
        p = GetParentTransform(p);
    }
    return PathOf(cur);
}

std::vector<Il2CppObject*> FindAllComponents(Il2CppObject* typeObj) {
    std::vector<Il2CppObject*> result;
    if (!typeObj) return result;

    auto collectFromArray = [&](Il2CppArray* arr, bool checkScene) -> bool {
        if (!arr) return false;
        uint32_t len = g_api.array_length(arr);
        if (len == 0) return false;
        for (uint32_t i = 0; i < len; ++i) {
            Il2CppObject* obj = g_api.ReadArrayObject(arr, i);
            if (!IsUnityAlive(obj)) continue;
            if (checkScene) {
                Il2CppObject* go = GetGameObject(obj);
                if (!go || !IsSceneValidForGo(go)) continue;
            }
            result.push_back(obj);
        }
        return !result.empty();
    };

    // 1. 优先用仅返回场景激活/非激活对象的 Object.FindObjectsOfType / FindObjectsByType（受裁剪影响小，不含 Prefab 资产）
    if (g_u.m_Object_FindObjectsOfType_2) {
        bool incInactive = false;
        void* args[2] = { typeObj, &incInactive };
        if (collectFromArray(reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_Object_FindObjectsOfType_2, nullptr, args)), false))
            return result;
    }
    if (g_u.m_Object_FindObjectsByType_3) {
        int inactive = 0; // Exclude
        int sortMode = 0; // None
        void* args[3] = { typeObj, &inactive, &sortMode };
        if (collectFromArray(reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_Object_FindObjectsByType_3, nullptr, args)), false))
            return result;
    }
    if (g_u.m_Object_FindObjectsOfType_1) {
        void* args[1] = { typeObj };
        if (collectFromArray(reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_Object_FindObjectsOfType_1, nullptr, args)), false))
            return result;
    }

    // 2. Managed Resources.FindObjectsOfTypeAll / ResourcesAPIInternal.FindObjectsOfTypeAll
    if (g_u.m_Resources_FindObjectsOfTypeAll) {
        void* args[1] = { typeObj };
        if (collectFromArray(reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_Resources_FindObjectsOfTypeAll, nullptr, args)), true))
            return result;
    }
    if (g_u.m_ResourcesApiInternal_FindObjectsOfTypeAll) {
        void* args[1] = { typeObj };
        if (collectFromArray(reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_ResourcesApiInternal_FindObjectsOfTypeAll, nullptr, args)), true))
            return result;
    }

    // 3. 原生 UnityPlayer icall 回退（不受 IL2CPP Managed Code Stripping 裁剪！）
    if (g_u.ic_ObjectFindObjectsOfType) {
        if (collectFromArray(SafeCallFindObjIcall(g_u.ic_ObjectFindObjectsOfType, typeObj, false), false))
            return result;
    }
    if (g_u.ic_ObjectFindObjectsByType) {
        if (collectFromArray(SafeCallFindByTypeIcall(g_u.ic_ObjectFindObjectsByType, typeObj, 0, 0), false))
            return result;
    }
    if (g_u.ic_ResourcesFindObjectsOfTypeAll) {
        if (collectFromArray(SafeCallFindResIcall(g_u.ic_ResourcesFindObjectsOfTypeAll, typeObj), true))
            return result;
    }

    // 4. Fallback: iterate loaded scenes' root GameObjects
    if (g_u.m_SceneManager_get_sceneCount && g_u.m_SceneManager_GetSceneAt &&
        g_u.m_Scene_GetRootGameObjects && g_u.m_GameObject_GetComponentsInChildren) {
        Il2CppObject* cntObj = SafeInvoke(g_u.m_SceneManager_get_sceneCount, nullptr, nullptr);
        int scenes = 0;
        if (SafeUnbox(cntObj, scenes)) {
            std::unordered_set<Il2CppObject*> seen;
            for (int s = 0; s < scenes; ++s) {
                void* sargs[1] = { &s };
                Il2CppObject* boxedScene = SafeInvoke(g_u.m_SceneManager_GetSceneAt, nullptr, sargs);
                if (!boxedScene) continue;
                void* sceneVal = g_api.object_unbox(boxedScene);
                if (!sceneVal) continue;
                if (g_u.m_Scene_get_isLoaded) {
                    Il2CppObject* lr = SafeInvoke(g_u.m_Scene_get_isLoaded, sceneVal, nullptr);
                    bool loaded = false;
                    if (!SafeUnbox(lr, loaded) || !loaded) continue;
                }
                Il2CppArray* roots = reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_Scene_GetRootGameObjects, sceneVal, nullptr));
                if (!roots) continue;
                uint32_t rlen = g_api.array_length(roots);
                for (uint32_t r = 0; r < rlen; ++r) {
                    Il2CppObject* rootGo = g_api.ReadArrayObject(roots, r);
                    if (!IsUnityAlive(rootGo)) continue;
                    bool incInactive = false;
                    void* cargs[2] = { typeObj, &incInactive };
                    Il2CppArray* comps = reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_GameObject_GetComponentsInChildren, rootGo, cargs));
                    if (!comps) continue;
                    uint32_t clen = g_api.array_length(comps);
                    for (uint32_t k = 0; k < clen; ++k) {
                        Il2CppObject* c = g_api.ReadArrayObject(comps, k);
                        if (IsUnityAlive(c) && seen.insert(c).second)
                            result.push_back(c);
                    }
                }
            }
        }
    }

    return result;
}

// ============================================================================
// Generic IL2CPP Member Reflection (for Spine / Live2D / SpriteSkin)
// ============================================================================
Il2CppObject* GetMemberObj(Il2CppObject* obj, std::initializer_list<const char*> names) {
    if (!obj) return nullptr;
    Il2CppClass* klass = g_api.object_get_class(obj);
    if (!klass) return nullptr;

    for (const char* name : names) {
        if (const PropertyInfo* p = FindPropertyInHierarchy(klass, name)) {
            const MethodInfo* getter = g_api.property_get_get_method ? g_api.property_get_get_method(p) : nullptr;
            if (getter) {
                Il2CppObject* r = SafeInvoke(getter, obj, nullptr);
                if (r) return r;
            }
        }
        std::string getterName = std::string("get_") + name;
        if (const MethodInfo* m = FindMethodInHierarchy(klass, getterName.c_str(), 0)) {
            Il2CppObject* r = SafeInvoke(m, obj, nullptr);
            if (r) return r;
        }
        if (FieldInfo* f = FindFieldInHierarchy(klass, name)) {
            Il2CppObject* r = SafeFieldGetObject(obj, f);
            if (r) return r;
        }
    }
    return nullptr;
}

bool GetMemberFloat(Il2CppObject* obj, std::initializer_list<const char*> names, float& out) {
    if (!obj) return false;
    Il2CppClass* klass = g_api.object_get_class(obj);
    if (!klass) return false;

    for (const char* name : names) {
        if (const PropertyInfo* p = FindPropertyInHierarchy(klass, name)) {
            const MethodInfo* getter = g_api.property_get_get_method ? g_api.property_get_get_method(p) : nullptr;
            if (getter) {
                Il2CppObject* r = SafeInvoke(getter, obj, nullptr);
                if (SafeUnbox(r, out)) return true;
            }
        }
        std::string getterName = std::string("get_") + name;
        if (const MethodInfo* m = FindMethodInHierarchy(klass, getterName.c_str(), 0)) {
            Il2CppObject* r = SafeInvoke(m, obj, nullptr);
            if (SafeUnbox(r, out)) return true;
        }
        if (FieldInfo* f = FindFieldInHierarchy(klass, name)) {
            float v = 0.0f;
            if (SafeFieldGetValue(obj, f, &v)) {
                out = v;
                return true;
            }
        }
    }
    return false;
}

bool GetMemberInt(Il2CppObject* obj, std::initializer_list<const char*> names, int& out) {
    if (!obj) return false;
    Il2CppClass* klass = g_api.object_get_class(obj);
    if (!klass) return false;

    for (const char* name : names) {
        if (const PropertyInfo* p = FindPropertyInHierarchy(klass, name)) {
            const MethodInfo* getter = g_api.property_get_get_method ? g_api.property_get_get_method(p) : nullptr;
            if (getter) {
                Il2CppObject* r = SafeInvoke(getter, obj, nullptr);
                if (SafeUnbox(r, out)) return true;
            }
        }
        if (FieldInfo* f = FindFieldInHierarchy(klass, name)) {
            int v = 0;
            if (SafeFieldGetValue(obj, f, &v)) {
                out = v;
                return true;
            }
        }
    }
    return false;
}

std::string GetMemberString(Il2CppObject* obj, std::initializer_list<const char*> names) {
    Il2CppObject* s = GetMemberObj(obj, names);
    return s ? g_api.ReadStringUtf8(reinterpret_cast<Il2CppString*>(s)) : std::string{};
}

void SetMemberFloat(Il2CppObject* obj, float val, std::initializer_list<const char*> names) {
    if (!obj) return;
    Il2CppClass* klass = g_api.object_get_class(obj);
    if (!klass) return;

    for (const char* name : names) {
        if (const PropertyInfo* p = FindPropertyInHierarchy(klass, name)) {
            const MethodInfo* setter = g_api.property_get_set_method ? g_api.property_get_set_method(p) : nullptr;
            if (setter) {
                void* args[1] = { &val };
                SafeInvoke(setter, obj, args);
                return;
            }
        }
        std::string setterName = std::string("set_") + name;
        if (const MethodInfo* m = FindMethodInHierarchy(klass, setterName.c_str(), 1)) {
            void* args[1] = { &val };
            SafeInvoke(m, obj, args);
            return;
        }
        if (FieldInfo* f = FindFieldInHierarchy(klass, name)) {
            if (SafeFieldSetValue(obj, f, &val))
                return;
        }
    }
}

// Helper: extract elements from either an Il2CppArray or a Spine ExposedList<T> / List<T> (Items + Count)
void ExtractListElements(Il2CppObject* listOrArray, std::vector<Il2CppObject*>& out) {
    if (!listOrArray) return;
    Il2CppClass* k = g_api.object_get_class(listOrArray);
    if (!k) return;
    const char* name = g_api.class_get_name(k);
    if (name && std::strchr(name, '[') != nullptr) {
        Il2CppArray* arr = reinterpret_cast<Il2CppArray*>(listOrArray);
        uint32_t len = g_api.array_length(arr);
        if (len > 4096) len = 4096;
        for (uint32_t i = 0; i < len; ++i) {
            Il2CppObject* e = g_api.ReadArrayObject(arr, i);
            if (e) out.push_back(e);
        }
        return;
    }

    Il2CppObject* itemsObj = GetMemberObj(listOrArray, { "Items", "items", "_items" });
    if (!itemsObj) return;
    Il2CppArray* arr = reinterpret_cast<Il2CppArray*>(itemsObj);
    uint32_t arrLen = g_api.array_length(arr);
    int cnt = static_cast<int>(arrLen);
    GetMemberInt(listOrArray, { "Count", "count", "_size" }, cnt);
    if (cnt < 0) cnt = 0;
    uint32_t limit = std::min<uint32_t>(static_cast<uint32_t>(cnt), std::min<uint32_t>(arrLen, 4096));
    for (uint32_t i = 0; i < limit; ++i) {
        Il2CppObject* e = g_api.ReadArrayObject(arr, i);
        if (e) out.push_back(e);
    }
}

bool TryVertexCentroid(Il2CppArray* vertsArr, Vector3& center) {
    if (!vertsArr) return false;
    uint32_t len = g_api.array_length(vertsArr);
    if (len == 0) return false;
    uint32_t step = len > 48 ? len / 24 : 1;
    float minX = 1e30f, maxX = -1e30f;
    float minY = 1e30f, maxY = -1e30f;
    float minZ = 1e30f, maxZ = -1e30f;
    int sampled = 0;
    for (uint32_t i = 0; i < len; i += step) {
        Vector3 v = g_api.ReadArrayVector3(vertsArr, i);
        if (std::isnan(v.x) || std::isnan(v.y) || std::isnan(v.z)) continue;
        minX = std::min(minX, v.x); maxX = std::max(maxX, v.x);
        minY = std::min(minY, v.y); maxY = std::max(maxY, v.y);
        minZ = std::min(minZ, v.z); maxZ = std::max(maxZ, v.z);
        sampled++;
    }
    if (sampled == 0) return false;
    center = { 0.5f * (minX + maxX), 0.5f * (minY + maxY), 0.5f * (minZ + maxZ) };
    return true;
}

bool TryLiveDeformCenter(Il2CppObject* t, Il2CppObject* drawable, Il2CppObject* mf, Vector3& world) {
    if (!IsUnityAlive(t)) return false;
    if (IsUnityAlive(drawable)) {
        Il2CppObject* verts = GetMemberObj(drawable, { "VertexPositions", "vertexPositions" });
        Vector3 localC;
        if (verts && TryVertexCentroid(reinterpret_cast<Il2CppArray*>(verts), localC)) {
            world = TransformPoint(t, localC);
            return true;
        }
    }
    if (IsUnityAlive(mf) && g_u.m_MeshFilter_get_sharedMesh && g_u.m_Mesh_get_vertices) {
        Il2CppObject* mesh = SafeInvoke(g_u.m_MeshFilter_get_sharedMesh, mf, nullptr);
        if (IsUnityAlive(mesh)) {
            Il2CppObject* verts = SafeInvoke(g_u.m_Mesh_get_vertices, mesh, nullptr);
            Vector3 localC;
            if (verts && TryVertexCentroid(reinterpret_cast<Il2CppArray*>(verts), localC)) {
                world = TransformPoint(t, localC);
                return true;
            }
        }
    }
    return false;
}

// ============================================================================
// Weak GC Handle Wrapper
// ============================================================================
struct WeakRef {
    uint32_t handle = 0;

    WeakRef() = default;
    explicit WeakRef(Il2CppObject* obj) { Reset(obj); }
    ~WeakRef() { Clear(); }
    WeakRef(const WeakRef&) = delete;
    WeakRef& operator=(const WeakRef&) = delete;
    WeakRef(WeakRef&& other) noexcept : handle(other.handle) { other.handle = 0; }
    WeakRef& operator=(WeakRef&& other) noexcept {
        if (this != &other) {
            Clear();
            handle = other.handle;
            other.handle = 0;
        }
        return *this;
    }

    void Reset(Il2CppObject* obj) {
        Clear();
        if (obj && g_api.gchandle_new_weakref)
            handle = g_api.gchandle_new_weakref(obj, false);
    }

    void Clear() {
        if (handle != 0 && g_api.gchandle_free) {
            g_api.gchandle_free(handle);
            handle = 0;
        }
    }

    Il2CppObject* Get() const {
        if (handle == 0 || !g_api.gchandle_get_target) return nullptr;
        return g_api.gchandle_get_target(handle);
    }
};

// ============================================================================
// Bridge State & Rig Sources
// ============================================================================
struct TransformEntry {
    WeakRef transform;
    WeakRef deformMesh;
    WeakRef deformDrawable;
    std::string key;
    std::string group;
    std::string parentKey;
    int depth = 0;
    bool isUi = false;
    float baseScale = 1.0f;
};

struct BoneState {
    std::string key;
    std::string skeleton;
    std::string shortSkeleton;
    std::string name;
    std::string slot;
    int depth = 0;
    int order = 0;
    int parentOrder = -1;
    NodeKind kind = NodeKind::Transform;
    WeakRef root;
    WeakRef cam;
    WeakRef handle;
    WeakRef deformMesh;
    WeakRef deformDrawable;
    bool isScreenSpace = false;
    bool isUiGraphic = false;
    float baseScale = 1.0f;
    float toLocal = 1.0f;
    float x = 0, y = 0, z = 0;
    float projX = 0, projY = 0, projZ = 0;
    float sx = 0, sy = 0;
    bool visible = false;
    float travel = 0;
    float rate = 0;
    bool seen = false;
};

struct AxisPick {
    std::string axis;
    int order = -1;
    std::string key;
    int refOrder = -1;
    std::string refKey;
    float lo = 0.0f;
    float hi = 1.0f;
    bool isLive2D = false;
};

struct BridgeState {
    DWORD pid = 0;
    int dataPort = kDefaultDataPort;
    int cmdPort = kDefaultCmdPort;
    SOCKET dataSock = INVALID_SOCKET;
    SOCKET cmdSock = INVALID_SOCKET;
    sockaddr_in dataAddr{};
    bool wsaInit = false;
    bool closing = false;
    bool byeSent = false;

    RigMode rigMode = RigMode::All;
    bool xformEnabled = true;
    int specificRuns = 0;
    int xformQuiet = 0;

    std::vector<WeakRef> spineLive;
    std::unordered_map<std::string, std::string> spineBoneToSlot;
    std::vector<WeakRef> live2dLive;

    std::vector<TransformEntry> xformList;
    std::unordered_map<Il2CppObject*, size_t> xformIndexByPtr;

    std::unordered_map<std::string, BoneState> bones;
    std::unordered_map<int, std::string> orderToKey;
    std::vector<std::string> orderSpine;
    std::vector<std::string> orderLive2D;
    std::vector<std::string> orderXform;
    std::unordered_map<std::string, Vector3> lastPos;
    std::unordered_map<std::string, AxisPick> picks;

    int nextOrder = 1;
    int rigSeq = 0;
    float reportInterval = 0.2f;
    float sampleHz = 120.0f;
    float sampleInterval = 1.0f / 120.0f;
    float nextScanAt = 0.0f;
    float nextXformScanAt = 0.0f;
    float nextReportAt = 0.0f;
    float lastReportAt = 0.0f;
    float nextSampleAt = 0.0f;
    float clockBase = -1.0f;

    float probeLeft = 0.0f;
    float probeT0 = 0.0f;
    std::string probeAxis = "L0";
    float probeSavedValue = 0.0f;
    bool probeHasSaved = false;

    int lastLoggedSpine = -1;
    int lastLoggedLive2D = -1;
    int lastLoggedXform = -1;
    std::string lastLoggedScene;
    std::unordered_set<std::string> dumpedZeroScenes;
};

BridgeState g_state;
ULONGLONG g_startMs = 0;

// ============================================================================
// JSON Helpers
// ============================================================================
void AppendJsonString(std::string& sb, const std::string& text) {
    sb.push_back('"');
    for (unsigned char c : text) {
        switch (c) {
            case '"':  sb += "\\\""; break;
            case '\\': sb += "\\\\"; break;
            case '\b': sb += "\\b"; break;
            case '\f': sb += "\\f"; break;
            case '\n': sb += "\\n"; break;
            case '\r': sb += "\\r"; break;
            case '\t': sb += "\\t"; break;
            default:
                if (c < 0x20) {
                    char tmp[8];
                    std::snprintf(tmp, sizeof(tmp), "\\u%04x", c);
                    sb += tmp;
                } else {
                    sb.push_back(static_cast<char>(c));
                }
                break;
        }
    }
    sb.push_back('"');
}

void AppendFmt(std::string& sb, const char* fmt, ...) {
    char buf[128];
    va_list args;
    va_start(args, fmt);
    int n = std::vsnprintf(buf, sizeof(buf), fmt, args);
    va_end(args);
    if (n > 0) sb.append(buf, static_cast<size_t>(n));
}

bool TryGetJsonString(const std::string& json, const char* key, std::string& out) {
    out.clear();
    std::string pat = std::string("\"") + key + "\"";
    auto k = json.find(pat);
    if (k == std::string::npos) return false;
    auto colon = json.find(':', k + pat.size());
    if (colon == std::string::npos) return false;
    auto q1 = json.find('"', colon + 1);
    if (q1 == std::string::npos) return false;
    for (size_t i = q1 + 1; i < json.size(); ++i) {
        char ch = json[i];
        if (ch == '\\' && i + 1 < json.size()) {
            out.push_back(json[++i]);
            continue;
        }
        if (ch == '"') return true;
        out.push_back(ch);
    }
    return false;
}

bool TryGetJsonFloat(const std::string& json, const char* key, float& out) {
    out = 0.0f;
    std::string pat = std::string("\"") + key + "\"";
    auto k = json.find(pat);
    if (k == std::string::npos) return false;
    auto colon = json.find(':', k + pat.size());
    if (colon == std::string::npos) return false;
    size_t start = colon + 1;
    while (start < json.size() && (json[start] == ' ' || json[start] == '\t' || json[start] == '"'))
        start++;
    size_t end = start;
    while (end < json.size() && (std::isdigit(static_cast<unsigned char>(json[end])) ||
                                 json[end] == '-' || json[end] == '+' || json[end] == '.' ||
                                 json[end] == 'e' || json[end] == 'E')) {
        end++;
    }
    if (end <= start) return false;
    char* endPtr = nullptr;
    out = std::strtof(json.substr(start, end - start).c_str(), &endPtr);
    return endPtr != nullptr;
}

// ============================================================================
// UDP Networking
// ============================================================================
int ReadEnvPort(const char* name, int fallback) {
    char buf[32] = {};
    DWORD n = GetEnvironmentVariableA(name, buf, sizeof(buf));
    if (n > 0 && n < sizeof(buf)) {
        int v = std::atoi(buf);
        if (v >= 1 && v <= 65535) return v;
    }
    return fallback;
}

void SendUdp(const std::string& payload) {
    if (g_state.dataSock == INVALID_SOCKET || payload.empty()) return;
    sendto(g_state.dataSock, payload.data(), static_cast<int>(payload.size()), 0,
           reinterpret_cast<const sockaddr*>(&g_state.dataAddr), sizeof(g_state.dataAddr));
}

void SendByeOnce() {
    if (g_state.byeSent) return;
    g_state.byeSent = true;
    char buf[64];
    std::snprintf(buf, sizeof(buf), "{\"type\":\"bye\",\"pid\":%lu}", static_cast<unsigned long>(g_state.pid));
    SendUdp(buf);
    LOG_INFO("Sent bye packet (pid=%lu)", static_cast<unsigned long>(g_state.pid));
}

void InitSockets() {
    if (g_state.wsaInit) return;
    WSADATA wsa{};
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        LOG_ERR("WSAStartup failed");
        return;
    }
    g_state.wsaInit = true;
    g_state.pid = GetCurrentProcessId();
    g_state.dataPort = ReadEnvPort("MFP_BRIDGE_DATA_PORT", kDefaultDataPort);
    g_state.cmdPort = ReadEnvPort("MFP_BRIDGE_CMD_PORT", kDefaultCmdPort);

    g_state.dataSock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    g_state.dataAddr.sin_family = AF_INET;
    g_state.dataAddr.sin_port = htons(static_cast<u_short>(g_state.dataPort));
    inet_pton(AF_INET, "127.0.0.1", &g_state.dataAddr.sin_addr);

    g_state.cmdSock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (g_state.cmdSock != INVALID_SOCKET) {
        u_long nonBlock = 1;
        ioctlsocket(g_state.cmdSock, FIONBIO, &nonBlock);
        sockaddr_in bindAddr{};
        bindAddr.sin_family = AF_INET;
        bindAddr.sin_port = htons(static_cast<u_short>(g_state.cmdPort));
        inet_pton(AF_INET, "127.0.0.1", &bindAddr.sin_addr);
        if (bind(g_state.cmdSock, reinterpret_cast<const sockaddr*>(&bindAddr), sizeof(bindAddr)) == SOCKET_ERROR) {
            LOG_WARN("Command UDP bind(%d) failed: %d", g_state.cmdPort, WSAGetLastError());
            closesocket(g_state.cmdSock);
            g_state.cmdSock = INVALID_SOCKET;
        }
    }

    LOG_INFO("Ready pid=%lu dataPort=%d cmdPort=%d", static_cast<unsigned long>(g_state.pid), g_state.dataPort, g_state.cmdPort);
}

void CloseSockets() {
    SendByeOnce();
    if (g_state.cmdSock != INVALID_SOCKET) {
        closesocket(g_state.cmdSock);
        g_state.cmdSock = INVALID_SOCKET;
    }
    if (g_state.dataSock != INVALID_SOCKET) {
        closesocket(g_state.dataSock);
        g_state.dataSock = INVALID_SOCKET;
    }
    if (g_state.wsaInit) {
        WSACleanup();
        g_state.wsaInit = false;
    }
}

// ============================================================================
// Rig Scanning (Spine, Live2D, SkinnedMesh, Mesh, Sprite, SpriteSkin, UGUI)
// ============================================================================
void ScanSpine() {
    g_state.spineLive.clear();
    g_state.spineBoneToSlot.clear();
    if (g_u.c_SpineTypes.empty()) return;

    std::unordered_set<Il2CppObject*> seen;
    for (Il2CppClass* st : g_u.c_SpineTypes) {
        Il2CppObject* typeObj = TypeObjOf(st);
        if (!typeObj) continue;
        auto found = FindAllComponents(typeObj);
        for (Il2CppObject* comp : found) {
            if (!IsUnityAlive(comp) || !seen.insert(comp).second) continue;
            g_state.spineLive.emplace_back(comp);

            Il2CppObject* skel = GetMemberObj(comp, { "skeleton", "Skeleton" });
            Il2CppObject* slotsObj = skel ? GetMemberObj(skel, { "Slots", "slots" }) : nullptr;
            if (!slotsObj) continue;
            std::vector<Il2CppObject*> slots;
            ExtractListElements(slotsObj, slots);
            std::string path = PathOf(GetTransform(comp));
            for (Il2CppObject* slot : slots) {
                Il2CppObject* sdata = GetMemberObj(slot, { "Data", "data" });
                std::string sname = GetMemberString(sdata, { "Name", "name" });
                if (sname.empty()) continue;
                Il2CppObject* bone = GetMemberObj(slot, { "Bone", "bone" });
                Il2CppObject* bdata = GetMemberObj(bone, { "Data", "data" });
                std::string bname = GetMemberString(bdata, { "Name", "name" });
                if (bname.empty()) continue;
                std::string key = path + "#" + bname;
                g_state.spineBoneToSlot.emplace(std::move(key), std::move(sname));
            }
        }
    }
}

void ScanLive2D() {
    g_state.live2dLive.clear();
    if (!g_u.t_CubismModel) return;

    std::unordered_set<Il2CppObject*> seen;
    auto found = FindAllComponents(g_u.t_CubismModel);
    for (Il2CppObject* comp : found) {
        if (static_cast<int>(g_state.live2dLive.size()) >= kMaxLive2DModels) break;
        if (!IsUnityAlive(comp) || !seen.insert(comp).second) continue;
        Il2CppObject* go = GetGameObject(comp);
        if (go && IsGameObjectActive(go))
            g_state.live2dLive.emplace_back(comp);
    }
}

void RebuildTransformIndex() {
    g_state.xformIndexByPtr.clear();
    for (size_t i = 0; i < g_state.xformList.size(); ++i) {
        Il2CppObject* t = g_state.xformList[i].transform.Get();
        if (t) g_state.xformIndexByPtr[t] = i;
    }
}

void PruneDeadTransforms() {
    bool removed = false;
    for (int i = static_cast<int>(g_state.xformList.size()) - 1; i >= 0; --i) {
        auto& e = g_state.xformList[static_cast<size_t>(i)];
        Il2CppObject* t = e.transform.Get();
        bool dead = !IsUnityAlive(t);
        if (!dead) {
            Il2CppObject* go = GetGameObject(t);
            if (!go || !IsGameObjectActive(go))
                dead = true;
        }
        if (dead) {
            g_state.xformList.erase(g_state.xformList.begin() + i);
            removed = true;
        }
    }
    if (removed) RebuildTransformIndex();
}

void EnrollTransform(Il2CppObject* t, const std::string& group, bool isUi) {
    if (!IsUnityAlive(t) || static_cast<int>(g_state.xformList.size()) >= kMaxTransformNodes)
        return;
    if (g_state.xformIndexByPtr.find(t) != g_state.xformIndexByPtr.end())
        return;

    TransformEntry entry;
    entry.transform.Reset(t);
    entry.key = PathOf(t);
    entry.group = group;
    entry.isUi = isUi;
    if (isUi) entry.baseScale = ReadPlanarScale(t);

    if (g_u.t_CubismDrawable) {
        Il2CppObject* drawable = GetComponentOfType(t, g_u.t_CubismDrawable);
        if (IsUnityAlive(drawable))
            entry.deformDrawable.Reset(drawable);
    }
    bool hasDrawable = entry.deformDrawable.Get() != nullptr;
    if ((hasDrawable || (g_u.t_CubismModel && IsUnityAlive(GetComponentInParentOfType(t, g_u.t_CubismModel)))) && g_u.t_MeshFilter) {
        Il2CppObject* mf = GetComponentOfType(t, g_u.t_MeshFilter);
        if (IsUnityAlive(mf))
            entry.deformMesh.Reset(mf);
    }

    size_t idx = g_state.xformList.size();
    g_state.xformList.push_back(std::move(entry));
    g_state.xformIndexByPtr[t] = idx;
}

void EnrollUiType(Il2CppObject* typeObj, bool skipText) {
    if (!typeObj || static_cast<int>(g_state.xformList.size()) >= kMaxTransformNodes)
        return;
    auto found = FindAllComponents(typeObj);
    for (Il2CppObject* comp : found) {
        if (static_cast<int>(g_state.xformList.size()) >= kMaxTransformNodes) break;
        if (!IsUnityAlive(comp)) continue;
        if (skipText) {
            Il2CppClass* ck = g_api.object_get_class(comp);
            const char* cn = ck ? g_api.class_get_name(ck) : nullptr;
            if (cn && (std::strstr(cn, "Text") || std::strstr(cn, "TMP") || std::strstr(cn, "Caret")))
                continue;
        }
        Il2CppObject* go = GetGameObject(comp);
        if (!go || !IsGameObjectActive(go) || !IsBehaviourEnabled(comp))
            continue;
        Il2CppObject* t = GetTransform(comp);
        if (t && g_state.xformIndexByPtr.find(t) == g_state.xformIndexByPtr.end())
            EnrollTransform(t, GroupOfTransform(t), true);
    }
}

void ScanTransforms() {
    PruneDeadTransforms();
    RebuildTransformIndex();

    if (static_cast<int>(g_state.xformList.size()) < kMaxTransformNodes) {
        // 1. 最高优先级：当前激活的 3D SkinnedMeshRenderer 骨骼树
        if (g_u.t_SkinnedMeshRenderer) {
            auto skinned = FindAllComponents(g_u.t_SkinnedMeshRenderer);
            for (Il2CppObject* smr : skinned) {
                if (static_cast<int>(g_state.xformList.size()) >= kMaxTransformNodes) break;
                Il2CppObject* go = GetGameObject(smr);
                if (!go || !IsGameObjectActive(go)) continue;
                Il2CppObject* smrT = GetTransform(smr);
                if (!smrT) continue;
                std::string group = PathOf(smrT);

                Il2CppObject* rb = g_u.m_SkinnedMesh_get_rootBone
                    ? SafeInvoke(g_u.m_SkinnedMesh_get_rootBone, smr, nullptr)
                    : SafeCallObj1Icall(g_u.ic_SkinnedMeshGetRootBone, smr);
                if (IsUnityAlive(rb)) EnrollTransform(rb, group, false);

                Il2CppArray* bones = g_u.m_SkinnedMesh_get_bones
                    ? reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_SkinnedMesh_get_bones, smr, nullptr))
                    : SafeCallFindResIcall(g_u.ic_SkinnedMeshGetBones, smr);
                if (bones) {
                    uint32_t blen = g_api.array_length(bones);
                    for (uint32_t b = 0; b < blen && static_cast<int>(g_state.xformList.size()) < kMaxTransformNodes; ++b) {
                        Il2CppObject* boneT = g_api.ReadArrayObject(bones, b);
                        if (IsUnityAlive(boneT)) EnrollTransform(boneT, group, false);
                    }
                }
                EnrollTransform(smrT, group, false);
            }
        }

        // 2. 2D 骨骼动画 SpriteSkin.boneTransforms
        if (g_u.t_SpriteSkin && static_cast<int>(g_state.xformList.size()) < kMaxTransformNodes) {
            auto skins = FindAllComponents(g_u.t_SpriteSkin);
            for (Il2CppObject* skin : skins) {
                if (static_cast<int>(g_state.xformList.size()) >= kMaxTransformNodes) break;
                Il2CppObject* go = GetGameObject(skin);
                if (!go || !IsGameObjectActive(go)) continue;
                Il2CppObject* skinT = GetTransform(skin);
                if (!skinT) continue;
                std::string group = PathOf(skinT);
                Il2CppObject* bonesObj = GetMemberObj(skin, { "boneTransforms", "BoneTransforms" });
                std::vector<Il2CppObject*> bones;
                ExtractListElements(bonesObj, bones);
                for (Il2CppObject* bt : bones) {
                    if (static_cast<int>(g_state.xformList.size()) >= kMaxTransformNodes) break;
                    if (IsUnityAlive(bt)) EnrollTransform(bt, group, false);
                }
                EnrollTransform(skinT, group, false);
            }
        }

        // 3. Live2D ArtMesh (CubismDrawable) 优先于普通场景道具
        if (g_u.t_CubismDrawable && static_cast<int>(g_state.xformList.size()) < kMaxTransformNodes) {
            auto drawables = FindAllComponents(g_u.t_CubismDrawable);
            for (Il2CppObject* d : drawables) {
                if (static_cast<int>(g_state.xformList.size()) >= kMaxTransformNodes) break;
                Il2CppObject* go = GetGameObject(d);
                if (!go || !IsGameObjectActive(go)) continue;
                Il2CppObject* t = GetTransform(d);
                if (t && g_state.xformIndexByPtr.find(t) == g_state.xformIndexByPtr.end())
                    EnrollTransform(t, GroupOfTransform(t), false);
            }
        }

        // 4. UGUI CG / 视频 / 立绘专用图层 (RawImage & DicingImage) 优先于静态场景 MeshRenderer
        EnrollUiType(g_u.t_UiRawImage, false);
        EnrollUiType(g_u.t_DicingImage, false);

        // 5. 当前激活的 2D SpriteRenderer
        if (g_u.t_SpriteRenderer && static_cast<int>(g_state.xformList.size()) < kMaxTransformNodes) {
            auto sprites = FindAllComponents(g_u.t_SpriteRenderer);
            for (Il2CppObject* sr : sprites) {
                if (static_cast<int>(g_state.xformList.size()) >= kMaxTransformNodes) break;
                Il2CppObject* go = GetGameObject(sr);
                if (!go || !IsGameObjectActive(go)) continue;
                Il2CppObject* t = GetTransform(sr);
                if (t && g_state.xformIndexByPtr.find(t) == g_state.xformIndexByPtr.end())
                    EnrollTransform(t, GroupOfTransform(t), false);
            }
        }

        // 6. 当前激活的 3D MeshRenderer（放在角色骨骼与 CG 图层之后，防止静态房建/道具占满名额）
        if (g_u.t_MeshRenderer && static_cast<int>(g_state.xformList.size()) < kMaxTransformNodes) {
            auto meshes = FindAllComponents(g_u.t_MeshRenderer);
            for (Il2CppObject* mr : meshes) {
                if (static_cast<int>(g_state.xformList.size()) >= kMaxTransformNodes) break;
                Il2CppObject* go = GetGameObject(mr);
                if (!go || !IsGameObjectActive(go)) continue;
                Il2CppObject* t = GetTransform(mr);
                if (t && g_state.xformIndexByPtr.find(t) == g_state.xformIndexByPtr.end())
                    EnrollTransform(t, GroupOfTransform(t), false);
            }
        }

        // 7. 视觉小说 / 2D UI 场景中的普通 Image（非 UI 节点较少时启用）
        int nonUi = 0;
        for (const auto& e : g_state.xformList)
            if (!e.isUi) nonUi++;
        if (nonUi < 16 && static_cast<int>(g_state.xformList.size()) < kMaxTransformNodes) {
            EnrollUiType(g_u.t_UiImage, false);
            if (g_state.xformList.empty())
                EnrollUiType(g_u.t_UiGraphic, true);
        }
    }

    // Resolve parent hierarchy
    for (auto& e : g_state.xformList) {
        Il2CppObject* t = e.transform.Get();
        if (!IsUnityAlive(t)) continue;
        e.parentKey.clear();
        e.depth = 0;
        Il2CppObject* p = GetParentTransform(t);
        int steps = 0;
        while (p && steps++ < 64) {
            auto it = g_state.xformIndexByPtr.find(p);
            if (it != g_state.xformIndexByPtr.end()) {
                if (e.parentKey.empty())
                    e.parentKey = g_state.xformList[it->second].key;
                e.depth++;
            }
            p = GetParentTransform(p);
        }
    }
}

void DumpSceneDiagnosticsOnce(const std::string& scene) {
    if (!g_state.dumpedZeroScenes.insert(scene).second) return;
    if (!g_u.t_Transform || !g_u.t_Component || !g_u.m_GameObject_GetComponents) return;

    auto allT = FindAllComponents(g_u.t_Transform);
    std::unordered_map<std::string, int> counts;
    int active = 0;
    size_t lim = std::min<size_t>(allT.size(), 1500);
    for (size_t i = 0; i < lim; ++i) {
        Il2CppObject* go = GetGameObject(allT[i]);
        if (!go || !IsGameObjectActive(go)) continue;
        active++;
        void* args[1] = { g_u.t_Component };
        Il2CppArray* comps = reinterpret_cast<Il2CppArray*>(SafeInvoke(g_u.m_GameObject_GetComponents, go, args));
        if (!comps) continue;
        uint32_t clen = g_api.array_length(comps);
        for (uint32_t j = 0; j < clen; ++j) {
            Il2CppObject* c = g_api.ReadArrayObject(comps, j);
            if (!c) continue;
            Il2CppClass* ck = g_api.object_get_class(c);
            const char* cn = ck ? g_api.class_get_name(ck) : nullptr;
            if (!cn || std::strcmp(cn, "Transform") == 0 || std::strcmp(cn, "RectTransform") == 0) continue;
            counts[cn]++;
        }
    }
    std::vector<std::pair<std::string, int>> top(counts.begin(), counts.end());
    std::sort(top.begin(), top.end(), [](const auto& a, const auto& b) { return a.second > b.second; });
    std::string summary;
    for (size_t i = 0; i < std::min<size_t>(top.size(), 12); ++i) {
        if (i > 0) summary += ", ";
        summary += top[i].first + ":" + std::to_string(top[i].second);
    }
    LOG_INFO("SceneDump scene='%s' transforms=%zu active=%d top=[%s]", scene.c_str(), allT.size(), active, summary.c_str());
}

bool IsSpineActive() {
    return g_state.rigMode != RigMode::Transform && g_state.rigMode != RigMode::Live2D && !g_state.spineLive.empty();
}

bool IsLive2DActive() {
    return g_state.rigMode != RigMode::Spine && g_state.rigMode != RigMode::Transform && !g_state.live2dLive.empty();
}

bool IsXformActive() {
    return g_state.rigMode != RigMode::Spine && g_state.rigMode != RigMode::Live2D && g_state.xformEnabled && !g_state.xformList.empty();
}

std::string ActiveSourceSummary() {
    std::string s;
    if (IsSpineActive()) s += "spine+";
    if (IsLive2DActive()) s += "live2d+";
    if (IsXformActive()) s += "transform+";
    if (s.empty()) return "none";
    s.pop_back();
    return s;
}

void ScanRigs(float now) {
    std::string scene = GetActiveSceneName();
    if (scene != g_state.lastLoggedScene) {
        g_state.xformQuiet = 0;
        g_state.nextXformScanAt = 0.0f;
    }

    ScanSpine();
    ScanLive2D();

    bool useXform = g_state.rigMode == RigMode::Transform || g_state.rigMode == RigMode::All;
    if (g_state.rigMode == RigMode::Auto) {
        bool hasSpecific = !g_state.spineLive.empty() || !g_state.live2dLive.empty();
        g_state.specificRuns = hasSpecific ? g_state.specificRuns + 1 : 0;
        useXform = g_state.xformEnabled ? (g_state.specificRuns < 3) : !hasSpecific;
    } else {
        g_state.specificRuns = 0;
    }

    g_state.xformEnabled = useXform;
    if (useXform && now >= g_state.nextXformScanAt) {
        size_t prev = g_state.xformList.size();
        ScanTransforms();
        g_state.xformQuiet = (g_state.xformList.size() == prev && prev > 0) ? g_state.xformQuiet + 1 : 0;
        g_state.nextXformScanAt = now + (g_state.xformQuiet >= 2 ? 1.5f : 0.25f);
    }

    int sc = static_cast<int>(g_state.spineLive.size());
    int lc = static_cast<int>(g_state.live2dLive.size());
    int xc = static_cast<int>(g_state.xformList.size());
    if (scene != g_state.lastLoggedScene || sc != g_state.lastLoggedSpine ||
        lc != g_state.lastLoggedLive2D || xc != g_state.lastLoggedXform) {
        g_state.lastLoggedScene = scene;
        g_state.lastLoggedSpine = sc;
        g_state.lastLoggedLive2D = lc;
        g_state.lastLoggedXform = xc;
        LOG_INFO("Scan scene='%s' spine=%d live2d=%d xform=%d src=%s",
                 scene.c_str(), sc, lc, xc, ActiveSourceSummary().c_str());
        if (sc == 0 && lc == 0 && xc == 0)
            DumpSceneDiagnosticsOnce(scene);
    }
}

// ============================================================================
// Snapshot Collection, Projection & Publishing
// ============================================================================
bool ProjectNormalized(const BoneState& st, float& nx, float& ny) {
    nx = 0.0f;
    ny = 0.0f;
    if (st.kind == NodeKind::Live2D) return false;

    int sw = GetScreenWidth();
    int sh = GetScreenHeight();
    if (sw <= 1 || sh <= 1) return false;

    Vector3 world;
    if (st.kind == NodeKind::Spine) {
        Il2CppObject* root = st.root.Get();
        Il2CppObject* rootT = GetTransform(root);
        if (!rootT) return false;
        world = TransformPoint(rootT, { st.x * st.toLocal, st.y * st.toLocal, 0.0f });
    } else {
        world = { st.projX, st.projY, st.projZ };
    }

    Vector3 sp;
    if (st.isScreenSpace) {
        sp = { world.x, world.y, 0.0f };
    } else {
        Il2CppObject* cam = st.cam.Get();
        if (!IsUnityAlive(cam)) cam = GetMainOrFirstCamera();
        if (IsUnityAlive(cam) && g_u.m_Camera_WorldToScreenPoint) {
            void* args[1] = { &world };
            Il2CppObject* r = SafeInvoke(g_u.m_Camera_WorldToScreenPoint, cam, args);
            if (!SafeUnbox(r, sp)) return false;

            bool ortho = false;
            if (g_u.m_Camera_get_orthographic) {
                Il2CppObject* orObj = SafeInvoke(g_u.m_Camera_get_orthographic, cam, nullptr);
                SafeUnbox(orObj, ortho);
            }
            if (!ortho && sp.z < 0.0f) return false;
        } else {
            sp = world;
        }
    }

    if (std::isnan(sp.x) || std::isnan(sp.y) || std::isinf(sp.x) || std::isinf(sp.y))
        return false;

    nx = sp.x / static_cast<float>(sw);
    ny = 1.0f - (sp.y / static_cast<float>(sh));
    return nx >= -0.05f && nx <= 1.05f && ny >= -0.05f && ny <= 1.05f;
}

std::vector<std::string>& OrderListFor(NodeKind k) {
    switch (k) {
        case NodeKind::Spine: return g_state.orderSpine;
        case NodeKind::Live2D: return g_state.orderLive2D;
        default: return g_state.orderXform;
    }
}

void TouchNode(
    const std::string& key,
    const std::string& group,
    const std::string& shortGroup,
    const std::string& name,
    const std::string& slot,
    const std::string& parentKey,
    int depth,
    NodeKind kind,
    Il2CppObject* handle,
    Il2CppObject* root,
    Il2CppObject* cam,
    bool isScreenSpace,
    bool isUiGraphic,
    float baseScale,
    float localScale,
    Il2CppObject* deformMesh,
    Il2CppObject* deformDrawable,
    float x, float y, float z,
    float px, float py, float pz,
    std::vector<std::pair<std::string, std::string>>& pendingParents) {

    auto it = g_state.bones.find(key);
    if (it == g_state.bones.end()) {
        BoneState st;
        st.key = key;
        st.skeleton = group;
        st.shortSkeleton = shortGroup;
        st.name = name;
        st.depth = depth;
        st.order = g_state.nextOrder++;
        st.kind = kind;
        g_state.orderToKey[st.order] = key;
        OrderListFor(kind).push_back(key);
        it = g_state.bones.emplace(key, std::move(st)).first;
    }

    BoneState& st = it->second;
    if (!parentKey.empty())
        pendingParents.emplace_back(key, parentKey);

    st.handle.Reset(handle);
    st.root.Reset(root);
    st.cam.Reset(cam);
    st.deformMesh.Reset(deformMesh);
    st.deformDrawable.Reset(deformDrawable);
    st.isScreenSpace = isScreenSpace;
    st.isUiGraphic = isUiGraphic;
    st.baseScale = baseScale > 1e-5f ? baseScale : 1.0f;
    st.toLocal = localScale == 0.0f ? 1.0f : localScale;
    st.kind = kind;
    if (!slot.empty()) st.slot = slot;

    auto pit = g_state.lastPos.find(key);
    if (pit != g_state.lastPos.end()) {
        float dx = x - pit->second.x;
        float dy = y - pit->second.y;
        float dz = z - pit->second.z;
        st.travel += std::sqrt(dx * dx + dy * dy + dz * dz);
    }
    g_state.lastPos[key] = { x, y, z };
    st.x = x; st.y = y; st.z = z;
    st.projX = px; st.projY = py; st.projZ = pz;
    st.seen = true;
}

float NormalizeLive2D(float v, float lo, float hi) {
    if (hi - lo <= 1e-6f) return 0.0f;
    float n = 2.0f * (v - lo) / (hi - lo) - 1.0f;
    return std::clamp(n, -1.0f, 1.0f);
}

void CollectRigSnapshot(float dt) {
    for (auto& kv : g_state.bones) kv.second.seen = false;
    std::vector<std::pair<std::string, std::string>> pendingParents;

    // 1. Spine
    if (IsSpineActive()) {
        for (const auto& wcomp : g_state.spineLive) {
            Il2CppObject* comp = wcomp.Get();
            if (!IsUnityAlive(comp)) continue;
            Il2CppObject* skel = GetMemberObj(comp, { "skeleton", "Skeleton" });
            Il2CppObject* bonesObj = skel ? GetMemberObj(skel, { "Bones", "bones" }) : nullptr;
            if (!bonesObj) continue;

            std::string path = PathOf(GetTransform(comp));
            auto slash = path.find_last_of('/');
            std::string shortName = slash != std::string::npos ? path.substr(slash + 1) : path;
            Il2CppObject* cam = nullptr;
            bool isScreenSpace = false;
            ResolveCanvasProjection(comp, cam, isScreenSpace);

            float localScale = 1.0f;
            if (Il2CppObject* asset = GetMemberObj(comp, { "skeletonDataAsset", "SkeletonDataAsset" })) {
                float s = 1.0f;
                if (GetMemberFloat(asset, { "scale", "Scale" }, s) && s > 1e-6f)
                    localScale = 1.0f / s;
            }

            std::vector<Il2CppObject*> bones;
            ExtractListElements(bonesObj, bones);
            for (Il2CppObject* bone : bones) {
                Il2CppObject* data = GetMemberObj(bone, { "Data", "data" });
                std::string bname = GetMemberString(data, { "Name", "name" });
                if (bname.empty()) continue;

                std::string key = path + "#" + bname;
                std::string parentKey;
                int depth = 0;
                Il2CppObject* parent = GetMemberObj(bone, { "Parent", "parent" });
                if (parent) {
                    Il2CppObject* pdata = GetMemberObj(parent, { "Data", "data" });
                    std::string pname = GetMemberString(pdata, { "Name", "name" });
                    if (!pname.empty()) parentKey = path + "#" + pname;
                    Il2CppObject* cur = parent;
                    while (cur && depth < 64) {
                        depth++;
                        cur = GetMemberObj(cur, { "Parent", "parent" });
                    }
                }
                float wx = 0, wy = 0;
                GetMemberFloat(bone, { "WorldX", "worldX" }, wx);
                GetMemberFloat(bone, { "WorldY", "worldY" }, wy);
                std::string slot;
                auto sit = g_state.spineBoneToSlot.find(key);
                if (sit != g_state.spineBoneToSlot.end()) slot = sit->second;

                TouchNode(key, path, shortName, bname, slot, parentKey, depth, NodeKind::Spine,
                          bone, comp, cam, isScreenSpace, false, 1.0f, localScale, nullptr, nullptr,
                          wx, wy, 0.0f, wx, wy, 0.0f, pendingParents);
            }
        }
    }

    // 2. Live2D
    if (IsLive2DActive()) {
        int row = 0, emitted = 0;
        for (const auto& wcomp : g_state.live2dLive) {
            Il2CppObject* comp = wcomp.Get();
            if (!IsUnityAlive(comp)) continue;
            Il2CppObject* paramsObj = GetMemberObj(comp, { "Parameters", "parameters", "_parameters" });
            if (!paramsObj) continue;

            std::string path = PathOf(GetTransform(comp));
            auto slash = path.find_last_of('/');
            std::string shortName = slash != std::string::npos ? path.substr(slash + 1) : path;

            std::vector<Il2CppObject*> params;
            ExtractListElements(paramsObj, params);
            int count = 0;
            for (Il2CppObject* p : params) {
                if (++count > kMaxLive2DParamsPerModel || emitted >= kMaxLive2DTotalParams) break;
                std::string id = GetMemberString(p, { "Id", "id" });
                if (id.empty()) continue;
                float lo = 0, hi = 1, val = 0;
                GetMemberFloat(p, { "MinimumValue", "minimumValue" }, lo);
                GetMemberFloat(p, { "MaximumValue", "maximumValue" }, hi);
                GetMemberFloat(p, { "Value", "value" }, val);
                float x = NormalizeLive2D(val, lo, hi) * kLive2DValueSpan;
                TouchNode(path + "#" + id, path, shortName, id, "", "", 0, NodeKind::Live2D,
                          p, comp, nullptr, false, false, 1.0f, 1.0f, nullptr, nullptr,
                          x, static_cast<float>(row), 0.0f, x, static_cast<float>(row), 0.0f, pendingParents);
                row++;
                emitted++;
            }
        }
    }

    // 3. Transform / SkinnedMesh / Mesh / Sprite / UGUI
    if (IsXformActive()) {
        for (auto& e : g_state.xformList) {
            Il2CppObject* t = e.transform.Get();
            if (!IsUnityAlive(t)) continue;
            if (e.isUi) {
                Il2CppObject* go = GetGameObject(t);
                if (!go || !IsGameObjectActive(go)) continue;
            }

            Il2CppObject* drawable = e.deformDrawable.Get();
            Il2CppObject* mf = e.deformMesh.Get();
            Vector3 world;
            if (!TryLiveDeformCenter(t, drawable, mf, world)) {
                if (!GetTransformPosition(t, world)) continue;
            }

            float zCoord = world.z;
            if (e.isUi) {
                if (e.baseScale <= 1e-5f) e.baseScale = ReadPlanarScale(t);
                zCoord = (ReadPlanarScale(t) / e.baseScale) * 100.0f;
            }

            Il2CppObject* cam = nullptr;
            bool isScreenSpace = false;
            ResolveCanvasProjection(t, cam, isScreenSpace);
            auto slash = e.group.find_last_of('/');
            std::string shortGroup = slash != std::string::npos ? e.group.substr(slash + 1) : e.group;
            std::string name = GetObjectName(t);

            TouchNode(e.key, e.group, shortGroup, name, "", e.parentKey, e.depth, NodeKind::Transform,
                      t, t, cam, isScreenSpace, e.isUi, e.baseScale, 1.0f, mf, drawable,
                      world.x, world.y, zCoord, world.x, world.y, world.z, pendingParents);
        }
    }

    for (const auto& pp : pendingParents) {
        auto cit = g_state.bones.find(pp.first);
        auto pit = g_state.bones.find(pp.second);
        if (cit != g_state.bones.end() && pit != g_state.bones.end())
            cit->second.parentOrder = pit->second.order;
    }

    // Prune unseen bones
    std::vector<std::string> dead;
    for (const auto& kv : g_state.bones) {
        if (!kv.second.seen) dead.push_back(kv.first);
    }
    for (const auto& key : dead) {
        auto it = g_state.bones.find(key);
        if (it != g_state.bones.end()) {
            auto& ol = OrderListFor(it->second.kind);
            ol.erase(std::remove(ol.begin(), ol.end(), key), ol.end());
            g_state.orderToKey.erase(it->second.order);
            g_state.bones.erase(it);
        }
        g_state.lastPos.erase(key);
        for (auto pit = g_state.picks.begin(); pit != g_state.picks.end(); ) {
            if (pit->second.key == key) pit = g_state.picks.erase(pit);
            else ++pit;
        }
    }

    float invDt = 1.0f / std::max(dt, 0.05f);
    for (auto& kv : g_state.bones) {
        BoneState& b = kv.second;
        b.rate = b.travel * invDt;
        b.travel = 0.0f;
        b.visible = ProjectNormalized(b, b.sx, b.sy);
    }
}

void PublishRigSnapshot() {
    if (g_state.dataSock == INVALID_SOCKET) return;

    std::vector<std::string> items;
    const std::vector<std::string>* lists[] = { &g_state.orderSpine, &g_state.orderLive2D, &g_state.orderXform };
    std::string item;
    item.reserve(256);

    for (const auto* list : lists) {
        for (const auto& key : *list) {
            auto it = g_state.bones.find(key);
            if (it == g_state.bones.end()) continue;
            const BoneState& b = it->second;
            item.clear();
            AppendFmt(item, "{\"i\":%d,\"sk\":", b.order);
            AppendJsonString(item, b.shortSkeleton);
            item += ",\"n\":";
            AppendJsonString(item, b.name);
            AppendFmt(item, ",\"p\":%d,\"d\":%d,\"k\":%d,\"r\":%.3f,\"x\":%.3f,\"y\":%.3f,\"z\":%.3f,\"sx\":%.4f,\"sy\":%.4f,\"v\":%d",
                      b.parentOrder, b.depth, static_cast<int>(b.kind),
                      b.rate, b.x, b.y, b.z, b.sx, b.sy, b.visible ? 1 : 0);
            if (!b.slot.empty()) {
                item += ",\"s\":";
                AppendJsonString(item, b.slot);
            }
            item.push_back('}');
            items.push_back(item);
        }
    }

    std::string footer;
    footer.reserve(512);
    AppendFmt(footer, ",\"pid\":%lu,\"game\":", static_cast<unsigned long>(g_state.pid));
    AppendJsonString(footer, GetProductName());
    footer += ",\"scene\":";
    AppendJsonString(footer, GetActiveSceneName());
    AppendFmt(footer, ",\"sw\":%d,\"sh\":%d,\"src\":", GetScreenWidth(), GetScreenHeight());
    AppendJsonString(footer, ActiveSourceSummary());
    footer += ",\"picks\":{";
    bool firstPick = true;
    for (const char* axis : kAxisNames) {
        auto it = g_state.picks.find(axis);
        if (it != g_state.picks.end()) {
            if (!firstPick) footer.push_back(',');
            firstPick = false;
            AppendFmt(footer, "\"%s\":%d", axis, it->second.order);
        }
    }
    footer.push_back('}');

    size_t budget = (kMaxUdpPayloadBytes > footer.size() + 160) ? (kMaxUdpPayloadBytes - footer.size() - 160) : 2048;
    std::vector<std::vector<std::string>> chunks;
    std::vector<std::string> cur;
    size_t curBytes = 0;

    for (const auto& s : items) {
        size_t sz = s.size() + 1;
        if (!cur.empty() && curBytes + sz > budget) {
            chunks.push_back(std::move(cur));
            cur.clear();
            curBytes = 0;
        }
        cur.push_back(s);
        curBytes += sz;
    }
    if (!cur.empty() || chunks.empty())
        chunks.push_back(std::move(cur));

    int seq = ++g_state.rigSeq;
    std::string pkt;
    pkt.reserve(budget + footer.size() + 128);
    for (size_t c = 0; c < chunks.size(); ++c) {
        pkt.clear();
        AppendFmt(pkt, "{\"type\":\"rig\",\"seq\":%d,\"part\":%zu,\"of\":%zu,\"b\":[", seq, c, chunks.size());
        const auto& ch = chunks[c];
        for (size_t j = 0; j < ch.size(); ++j) {
            if (j > 0) pkt.push_back(',');
            pkt += ch[j];
        }
        pkt.push_back(']');
        if (c == chunks.size() - 1) pkt += footer;
        pkt.push_back('}');
        SendUdp(pkt);
    }
}

// ============================================================================
// High-Rate Sampling & Commands
// ============================================================================
bool ReadLiveCoordinates(
    const BoneState& st,
    bool isLive2D,
    float lo, float hi,
    float& x, float& y, float& z,
    float& px, float& py, float& pz) {

    Il2CppObject* h = st.handle.Get();
    if (!h) return false;

    if (st.kind == NodeKind::Spine) {
        x = st.x; y = st.y; z = 0.0f;
        GetMemberFloat(h, { "WorldX", "worldX" }, x);
        GetMemberFloat(h, { "WorldY", "worldY" }, y);
        px = x; py = y; pz = 0.0f;
        return true;
    }

    if (isLive2D || st.kind == NodeKind::Live2D) {
        float v = 0.0f;
        if (!GetMemberFloat(h, { "Value", "value" }, v)) return false;
        x = NormalizeLive2D(v, lo, hi) * kLive2DValueSpan;
        y = st.y;
        z = 0.0f;
        px = x; py = y; pz = 0.0f;
        return true;
    }

    if (!IsUnityAlive(h)) return false;
    Vector3 world;
    if (!TryLiveDeformCenter(h, st.deformDrawable.Get(), st.deformMesh.Get(), world)) {
        if (!GetTransformPosition(h, world)) return false;
    }

    x = world.x; y = world.y;
    px = world.x; py = world.y; pz = world.z;
    if (st.isUiGraphic) {
        float bs = st.baseScale > 1e-5f ? st.baseScale : 1.0f;
        z = (ReadPlanarScale(h) / bs) * 100.0f;
    } else {
        z = world.z;
    }
    return true;
}

void SendSamples(float now) {
    if (g_state.dataSock == INVALID_SOCKET || g_state.picks.empty() || now < g_state.nextSampleAt)
        return;

    g_state.nextSampleAt = now + g_state.sampleInterval;
    if (g_state.clockBase < 0.0f) g_state.clockBase = now;

    std::string sb;
    sb.reserve(512);
    AppendFmt(sb, "{\"type\":\"sample\",\"t\":%.1f,\"n\":[", static_cast<double>(now - g_state.clockBase) * 1000.0);

    int count = 0;
    for (const char* axis : kAxisNames) {
        auto pit = g_state.picks.find(axis);
        if (pit == g_state.picks.end()) continue;
        const AxisPick& pk = pit->second;

        auto bit = g_state.bones.find(pk.key);
        if (bit == g_state.bones.end()) {
            auto oit = g_state.orderToKey.find(pk.order);
            if (oit != g_state.orderToKey.end()) bit = g_state.bones.find(oit->second);
        }
        if (bit == g_state.bones.end()) continue;
        BoneState& st = bit->second;

        float x = 0, y = 0, z = 0, px = 0, py = 0, pz = 0;
        if (!ReadLiveCoordinates(st, pk.isLive2D, pk.lo, pk.hi, x, y, z, px, py, pz))
            continue;
        st.x = x; st.y = y; st.z = z;
        st.projX = px; st.projY = py; st.projZ = pz;
        float sx = 0, sy = 0;
        ProjectNormalized(st, sx, sy);

        bool hasRef = false;
        float rx = 0, ry = 0, rz = 0;
        if (pk.refOrder >= 0) {
            auto rit = g_state.bones.find(pk.refKey);
            if (rit == g_state.bones.end()) {
                auto oit = g_state.orderToKey.find(pk.refOrder);
                if (oit != g_state.orderToKey.end()) rit = g_state.bones.find(oit->second);
            }
            if (rit != g_state.bones.end()) {
                float rpx, rpy, rpz;
                if (ReadLiveCoordinates(rit->second, rit->second.kind == NodeKind::Live2D, 0.0f, 1.0f, rx, ry, rz, rpx, rpy, rpz))
                    hasRef = true;
            }
        }

        if (count++ > 0) sb.push_back(',');
        AppendFmt(sb, "{\"a\":\"%s\",\"i\":%d,\"x\":%.5f,\"y\":%.5f,\"z\":%.5f,\"sx\":%.4f,\"sy\":%.4f",
                  pk.axis.c_str(), pk.order, x, y, z, sx, sy);
        if (hasRef)
            AppendFmt(sb, ",\"rx\":%.5f,\"ry\":%.5f,\"rz\":%.5f", rx, ry, rz);
        sb.push_back('}');
    }

    if (count == 0) return;
    sb += "]}";
    SendUdp(sb);
}

void ResetAllBones() {
    g_state.bones.clear();
    g_state.orderToKey.clear();
    g_state.orderSpine.clear();
    g_state.orderLive2D.clear();
    g_state.orderXform.clear();
    g_state.lastPos.clear();
    g_state.xformList.clear();
    g_state.xformIndexByPtr.clear();
    g_state.picks.clear();
}

void BindAxis(const std::string& axis, int nodeOrder, const std::string& nodeKey, int refOrder) {
    if (nodeOrder < 0 && nodeKey.empty()) {
        if (g_state.picks.erase(axis) > 0)
            PublishRigSnapshot();
        return;
    }

    BoneState* target = nullptr;
    if (nodeOrder >= 0) {
        auto oit = g_state.orderToKey.find(nodeOrder);
        if (oit != g_state.orderToKey.end()) {
            auto bit = g_state.bones.find(oit->second);
            if (bit != g_state.bones.end()) target = &bit->second;
        }
    }
    if (!target && !nodeKey.empty()) {
        auto bit = g_state.bones.find(nodeKey);
        if (bit != g_state.bones.end()) target = &bit->second;
    }
    if (!target) return;

    AxisPick pk;
    pk.axis = axis;
    pk.order = target->order;
    pk.key = target->key;
    pk.isLive2D = target->kind == NodeKind::Live2D;
    if (pk.isLive2D) {
        Il2CppObject* h = target->handle.Get();
        if (h) {
            GetMemberFloat(h, { "MinimumValue", "minimumValue" }, pk.lo);
            GetMemberFloat(h, { "MaximumValue", "maximumValue" }, pk.hi);
        }
    }
    if (refOrder >= 0) {
        auto oit = g_state.orderToKey.find(refOrder);
        if (oit != g_state.orderToKey.end()) {
            auto rit = g_state.bones.find(oit->second);
            if (rit != g_state.bones.end()) {
                pk.refOrder = rit->second.order;
                pk.refKey = rit->second.key;
            }
        }
    }

    g_state.picks[axis] = pk;
    g_state.nextSampleAt = 0.0f;
    LOG_INFO("Bound %s -> %s (order=%d, ref=%d)", axis.c_str(), target->key.c_str(), target->order, pk.refOrder);
    PublishRigSnapshot();
}

RigMode ParseRigMode(std::string m) {
    for (char& c : m) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    if (m == "auto") return RigMode::Auto;
    if (m == "spine") return RigMode::Spine;
    if (m == "transform") return RigMode::Transform;
    if (m == "live2d") return RigMode::Live2D;
    return RigMode::All;
}

void HandleCommand(const std::string& s) {
    if (s.empty()) return;
    std::string cmd;
    TryGetJsonString(s, "cmd", cmd);

    if (cmd == "clear" || s.find("\"clear\"") != std::string::npos) {
        g_state.picks.clear();
        PublishRigSnapshot();
        return;
    }
    if (cmd == "unbind") {
        std::string axis = "L0";
        TryGetJsonString(s, "axis", axis);
        if (axis.empty()) axis = "L0";
        if (g_state.picks.erase(axis) > 0)
            PublishRigSnapshot();
        return;
    }
    if (cmd == "rig_source" || s.find("\"rig_source\"") != std::string::npos) {
        std::string ms;
        if (TryGetJsonString(s, "mode", ms) || TryGetJsonString(s, "rig_source", ms)) {
            RigMode mode = ParseRigMode(ms);
            if (mode != g_state.rigMode) {
                g_state.rigMode = mode;
                ResetAllBones();
                g_state.nextScanAt = 0.0f;
                g_state.nextXformScanAt = 0.0f;
                g_state.nextReportAt = 0.0f;
            }
        }
        return;
    }
    if (cmd == "report_hz" || s.find("\"report_hz\"") != std::string::npos) {
        float hz = 5.0f;
        if (TryGetJsonFloat(s, "hz", hz) || TryGetJsonFloat(s, "report_hz", hz)) {
            hz = std::clamp(hz, 0.5f, 60.0f);
            g_state.reportInterval = 1.0f / hz;
            g_state.nextReportAt = 0.0f;
        }
        return;
    }
    if (cmd == "sample_hz" || s.find("\"sample_hz\"") != std::string::npos) {
        float hz = 120.0f;
        if (TryGetJsonFloat(s, "hz", hz) || TryGetJsonFloat(s, "sample_hz", hz)) {
            g_state.sampleHz = std::clamp(hz, 10.0f, 240.0f);
            g_state.sampleInterval = 1.0f / g_state.sampleHz;
            g_state.nextSampleAt = 0.0f;
        }
        return;
    }
    if (cmd == "probe") {
        std::string axis = "L0";
        TryGetJsonString(s, "axis", axis);
        float sec = 3.0f;
        TryGetJsonFloat(s, "sec", sec);
        g_state.probeAxis = axis.empty() ? "L0" : axis;
        g_state.probeLeft = std::clamp(sec, 0.5f, 15.0f);
        g_state.probeT0 = GetRealtimeSinceStartup();
        g_state.probeHasSaved = false;
        return;
    }
    if (cmd == "select" || s.find("\"select\"") != std::string::npos) {
        std::string axis = "L0";
        TryGetJsonString(s, "axis", axis);
        if (axis.empty()) axis = "L0";
        int nodeOrder = -1;
        std::string nodeKey;
        float nf = 0;
        if (TryGetJsonFloat(s, "node", nf) || TryGetJsonFloat(s, "select", nf))
            nodeOrder = static_cast<int>(nf);
        else
            TryGetJsonString(s, "key", nodeKey);

        int refOrder = -1;
        float rf = 0;
        if (TryGetJsonFloat(s, "ref", rf))
            refOrder = static_cast<int>(rf);

        BindAxis(axis, nodeOrder, nodeKey, refOrder);
    }
}

void PollCommands() {
    if (g_state.cmdSock == INVALID_SOCKET) return;
    char buf[4096];
    for (int i = 0; i < 64; ++i) {
        sockaddr_in from{};
        int fromLen = sizeof(from);
        int n = recvfrom(g_state.cmdSock, buf, sizeof(buf) - 1, 0,
                         reinterpret_cast<sockaddr*>(&from), &fromLen);
        if (n <= 0) break;
        buf[n] = '\0';
        HandleCommand(std::string(buf, static_cast<size_t>(n)));
    }
}

void StepLive2DProbe(float now) {
    if (g_state.probeLeft <= 0.0f) return;
    auto pit = g_state.picks.find(g_state.probeAxis);
    if (pit == g_state.picks.end() || !pit->second.isLive2D) {
        g_state.probeLeft = 0.0f;
        return;
    }
    auto bit = g_state.bones.find(pit->second.key);
    if (bit == g_state.bones.end()) {
        g_state.probeLeft = 0.0f;
        return;
    }
    Il2CppObject* h = bit->second.handle.Get();
    if (!h) {
        g_state.probeLeft = 0.0f;
        return;
    }
    float elapsed = now - g_state.probeT0;
    if (elapsed >= g_state.probeLeft) {
        g_state.probeLeft = 0.0f;
        if (g_state.probeHasSaved)
            SetMemberFloat(h, g_state.probeSavedValue, { "Value", "value" });
        g_state.probeHasSaved = false;
        return;
    }
    if (!g_state.probeHasSaved) {
        GetMemberFloat(h, { "Value", "value" }, g_state.probeSavedValue);
        g_state.probeHasSaved = true;
    }
    float lo = pit->second.lo;
    float hi = pit->second.hi;
    if (hi - lo < 1e-6f) {
        lo = g_state.probeSavedValue - 1.0f;
        hi = g_state.probeSavedValue + 1.0f;
    }
    float mid = 0.5f * (lo + hi);
    float amp = 0.5f * (hi - lo) * 0.95f;
    SetMemberFloat(h, mid + amp * std::sin(elapsed * 6.2831853f), { "Value", "value" });
}

void OnMainThreadTickImpl() {
    if (g_state.closing) return;

    // 关键：绝不在未完成 il2cpp_init 或未注册到 BoehmGC 的线程上调用 il2cpp_domain_get()！
    // il2cpp_thread_current() 仅读取 TLS，零分配；Unity 主线程在 il2cpp_init() 完成后会返回非空。
    if (!g_api.thread_current || !g_api.thread_current()) {
        static int s_nullThreadLogs = 0;
        if (s_nullThreadLogs < 3 && GetTickCount64() - g_startMs > 5000) {
            s_nullThreadLogs++;
            LOG_WARN("Waiting for IL2CPP main thread (thread_current is null on hwnd tid=%lu)", GetCurrentThreadId());
        }
        return;
    }

    if (!g_u.initialized) {
        if (!InitUnityBindings()) return;
        InitSockets();
        g_state.lastReportAt = GetRealtimeSinceStartup();
    }

    KeepRunningInBackground();
    PollCommands();

    float now = GetRealtimeSinceStartup();
    if (now >= g_state.nextScanAt) {
        g_state.nextScanAt = now + kScanIntervalSec;
        ScanRigs(now);
    }

    if (now >= g_state.nextReportAt) {
        float dt = std::max(now - g_state.lastReportAt, 0.05f);
        g_state.lastReportAt = now;
        g_state.nextReportAt = now + g_state.reportInterval;
        CollectRigSnapshot(dt);
        PublishRigSnapshot();
    }

    SendSamples(now);
    StepLive2DProbe(now);
}

void SafeMainThreadTick() {
    __try {
        OnMainThreadTickImpl();
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        LOG_WARN("SEH exception caught in main thread tick (code=0x%08lX)", GetExceptionCode());
    }
}

// ============================================================================
// UnityWndClass Window Subclassing + Watcher Thread
// ============================================================================
std::atomic<bool> g_stopWatcher{ false };
std::atomic<bool> g_tickPending{ false };
std::atomic<bool> g_inTick{ false };
std::atomic<ULONGLONG> g_lastTickMs{ 0 };
HWND g_gameHwnd = nullptr;
WNDPROC g_origWndProc = nullptr;

LRESULT CALLBACK SubclassWndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
    if (msg == kWmMfpTick) {
        g_tickPending.store(false, std::memory_order_release);
        if (!g_inTick.exchange(true, std::memory_order_acq_rel)) {
            g_lastTickMs.store(GetTickCount64(), std::memory_order_relaxed);
            SafeMainThreadTick();
            g_inTick.store(false, std::memory_order_release);
        }
        return 0;
    }

    if (msg == WM_CLOSE || msg == WM_DESTROY) {
        g_state.closing = true;
        SendByeOnce();
    }

    WNDPROC orig = g_origWndProc;
    if (msg == WM_NCDESTROY && orig) {
        SetWindowLongPtrW(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(orig));
        g_origWndProc = nullptr;
        g_gameHwnd = nullptr;
    }

    return orig ? CallWindowProcW(orig, hwnd, msg, wParam, lParam) : DefWindowProcW(hwnd, msg, wParam, lParam);
}

struct FindWindowCtx {
    DWORD pid;
    HWND unityHwnd;
    HWND fallbackHwnd;
};

BOOL CALLBACK EnumUnityWindowsProc(HWND hwnd, LPARAM lParam) {
    auto* ctx = reinterpret_cast<FindWindowCtx*>(lParam);
    DWORD wpid = 0;
    GetWindowThreadProcessId(hwnd, &wpid);
    if (wpid != ctx->pid) return TRUE;
    if (!IsWindowVisible(hwnd)) return TRUE;

    wchar_t cls[128] = {};
    GetClassNameW(hwnd, cls, 128);
    if (wcscmp(cls, L"UnityWndClass") == 0) {
        ctx->unityHwnd = hwnd;
        return FALSE;
    }

    RECT rc{};
    if (!ctx->fallbackHwnd && GetClientRect(hwnd, &rc) && (rc.right - rc.left) >= 200 && (rc.bottom - rc.top) >= 150)
        ctx->fallbackHwnd = hwnd;
    return TRUE;
}

HWND FindUnityMainWindow() {
    FindWindowCtx ctx{ GetCurrentProcessId(), nullptr, nullptr };
    EnumWindows(EnumUnityWindowsProc, reinterpret_cast<LPARAM>(&ctx));
    return ctx.unityHwnd ? ctx.unityHwnd : ctx.fallbackHwnd;
}

bool TrySubclassGameWindow() {
    HWND hwnd = FindUnityMainWindow();
    if (!hwnd) return false;
    WNDPROC cur = reinterpret_cast<WNDPROC>(GetWindowLongPtrW(hwnd, GWLP_WNDPROC));
    if (cur == SubclassWndProc) {
        g_gameHwnd = hwnd;
        return true;
    }
    WNDPROC prev = reinterpret_cast<WNDPROC>(SetWindowLongPtrW(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(SubclassWndProc)));
    if (!prev) {
        LOG_WARN("SetWindowLongPtrW failed on hwnd=0x%p err=%lu", hwnd, GetLastError());
        return false;
    }
    g_origWndProc = prev;
    g_gameHwnd = hwnd;
    g_tickPending.store(false, std::memory_order_release);
    g_lastTickMs.store(GetTickCount64(), std::memory_order_relaxed);
    LOG_INFO("Subclassed Unity window hwnd=0x%p tid=%lu", hwnd, GetWindowThreadProcessId(hwnd, nullptr));
    return true;
}

DWORD WINAPI WatcherThreadProc(LPVOID) {
    InitLog();
    g_startMs = GetTickCount64();
    LOG_INFO("Watcher thread started pid=%lu", GetCurrentProcessId());

    // 1. 仅用纯 Win32 API 等待 GameAssembly.dll 加载，绝不在后台线程调用任何 il2cpp_* 运行时函数
    HMODULE ga = nullptr;
    while (!g_stopWatcher.load(std::memory_order_relaxed)) {
        ga = GetModuleHandleW(L"GameAssembly.dll");
        if (ga) break;
        Sleep(50);
    }
    if (!ga || g_stopWatcher.load()) return 0;

    if (!g_api.Load(ga)) {
        LOG_ERR("Failed to resolve required il2cpp_* exports from GameAssembly.dll");
        return 0;
    }
    LOG_INFO("Loaded il2cpp_* exports from GameAssembly.dll");

    // 2. 等待 Unity 主窗口出现并子类化（全部 IL2CPP 调用推迟到主线程 SubclassWndProc 内执行）
    while (!g_stopWatcher.load(std::memory_order_relaxed)) {
        if (TrySubclassGameWindow()) break;
        Sleep(100);
    }
    if (g_stopWatcher.load()) return 0;
    Sleep(300);

    timeBeginPeriod(1);
    while (!g_stopWatcher.load(std::memory_order_relaxed) && !g_state.closing) {
        if (!g_gameHwnd || !IsWindow(g_gameHwnd)) {
            g_gameHwnd = nullptr;
            g_origWndProc = nullptr;
            TrySubclassGameWindow();
            Sleep(100);
            continue;
        }

        if (!g_tickPending.exchange(true, std::memory_order_acq_rel)) {
            if (!PostMessageW(g_gameHwnd, kWmMfpTick, 0, 0))
                g_tickPending.store(false, std::memory_order_release);
        } else {
            // If window replaced its WndProc (e.g. fullscreen switch), re-subclass after 2s stall
            ULONGLONG nowMs = GetTickCount64();
            if (nowMs - g_lastTickMs.load(std::memory_order_relaxed) > 2500) {
                g_tickPending.store(false, std::memory_order_release);
                TrySubclassGameWindow();
            }
        }

        Sleep(8);
    }
    timeEndPeriod(1);

    CloseSockets();
    return 0;
}

} // namespace

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID) {
    if (ul_reason_for_call == DLL_PROCESS_ATTACH) {
        g_selfModule = hModule;
        DisableThreadLibraryCalls(hModule);
        HANDLE hThread = CreateThread(nullptr, 0, WatcherThreadProc, nullptr, 0, nullptr);
        if (hThread) CloseHandle(hThread);
    } else if (ul_reason_for_call == DLL_PROCESS_DETACH) {
        g_stopWatcher.store(true, std::memory_order_release);
        g_state.closing = true;
        SendByeOnce();
    }
    return TRUE;
}
