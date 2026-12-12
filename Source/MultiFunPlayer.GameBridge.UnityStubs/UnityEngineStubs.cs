// Compile-time ABI stubs for UnityEngine core types (matching BepInEx 5's [UnityEngine] assembly reference).
// This assembly is marked Private=false and is NEVER deployed at runtime; Unity's own UnityEngine.dll provides all types.
using System;

namespace UnityEngine
{
    public struct Vector2
    {
        public float x;
        public float y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }
        public static Vector2 zero => default;
    }

    public struct Vector3
    {
        public float x;
        public float y;
        public float z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static Vector3 zero => default;
        public float magnitude => (float)Math.Sqrt(x * x + y * y + z * z);
        public static Vector3 operator -(Vector3 a, Vector3 b) => new Vector3(a.x - b.x, a.y - b.y, a.z - b.z);
    }

    public struct Bounds
    {
        public Vector3 center { get; set; }
        public Vector3 size { get; set; }
    }

    [Flags]
    public enum HideFlags
    {
        None = 0,
        HideAndDontSave = 61
    }

    public class Object
    {
        public string name { get; set; }
        public HideFlags hideFlags { get; set; }
        public static bool operator ==(Object x, Object y) => ReferenceEquals(x, y);
        public static bool operator !=(Object x, Object y) => !ReferenceEquals(x, y);
        public static void Destroy(Object obj) { }
        public static void DontDestroyOnLoad(Object target) { }
    }

    public sealed class GameObject : Object
    {
        public GameObject() { }
        public GameObject(string name) { }
        public Transform transform { get; }
        public bool activeInHierarchy { get; }
        public SceneManagement.Scene scene { get; }
        public Component AddComponent(Type componentType) => null;
        public T AddComponent<T>() where T : Component => null;
        public Component GetComponent(Type type) => null;
        public T GetComponent<T>() => default;
        public Component[] GetComponents(Type type) => null;
        public T[] GetComponents<T>() => null;
        public Component[] GetComponentsInChildren(Type type, bool includeInactive) => null;
    }

    public class Component : Object
    {
        public Transform transform { get; }
        public GameObject gameObject { get; }
        public T GetComponent<T>() => default;
        public Component GetComponent(Type type) => null;
        public Component[] GetComponents(Type type) => null;
        public T[] GetComponents<T>() => null;
        public Component GetComponentInParent(Type type) => null;
        public T GetComponentInParent<T>() => default;
    }

    public class Behaviour : Component
    {
        public bool enabled { get; set; }
    }

    public class MonoBehaviour : Behaviour
    {
    }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class DefaultExecutionOrder : Attribute
    {
        public DefaultExecutionOrder(int order) { }
    }

    public class Transform : Component
    {
        public Transform parent { get; }
        public int childCount { get; }
        public Vector3 position { get; set; }
        public Vector3 localPosition { get; set; }
        public Vector3 lossyScale { get; }
        public Transform GetChild(int index) => null;
        public Vector3 TransformPoint(Vector3 position) => default;
    }

    public class Mesh : Object
    {
        public Bounds bounds { get; }
        public Vector3[] vertices { get; }
    }

    public sealed class MeshFilter : Component
    {
        public Mesh sharedMesh { get; }
    }

    public class Renderer : Component
    {
        public bool enabled { get; set; }
        public Bounds bounds { get; }
    }

    public class MeshRenderer : Renderer
    {
    }

    public class SkinnedMeshRenderer : Renderer
    {
        public Transform[] bones { get; }
        public Transform rootBone { get; }
    }

    public class SpriteRenderer : Renderer
    {
    }

    public sealed class Camera : Behaviour
    {
        public static Camera main { get; }
        public static Camera[] allCameras { get; }
        public bool orthographic { get; }
        public Vector3 WorldToScreenPoint(Vector3 position) => default;
    }

    public static class Screen
    {
        public static int width { get; }
        public static int height { get; }
    }

    public static class Time
    {
        public static float realtimeSinceStartup { get; }
        public static float timeScale { get; set; }
    }

    public static class Application
    {
        public static bool runInBackground { get; set; }
        public static string productName { get; }
    }

    public static class Resources
    {
        public static Object[] FindObjectsOfTypeAll(Type type) => null;
    }

    public static class Mathf
    {
        public static float Sqrt(float f) => (float)Math.Sqrt(f);
        public static float Sin(float f) => (float)Math.Sin(f);
        public static float Max(float a, float b) => Math.Max(a, b);
        public static float Clamp(float value, float min, float max) => value < min ? min : (value > max ? max : value);
    }
}

namespace UnityEngine.SceneManagement
{
    public struct Scene
    {
        public string name { get; }
        public bool isLoaded { get; }
        public bool IsValid() => false;
        public GameObject[] GetRootGameObjects() => null;
    }

    public static class SceneManager
    {
        public static int sceneCount { get; }
        public static Scene GetSceneAt(int index) => default;
        public static Scene GetActiveScene() => default;
    }
}
