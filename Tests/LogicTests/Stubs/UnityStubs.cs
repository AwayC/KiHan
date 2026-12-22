// Unity 替身 (只用于不依赖 Unity 编译逻辑层：Tests/LogicTests 命令行测试、无头客户端、服务器校验器，不进入游戏)
// 规则：只放逻辑层用到的 Unity 类型；凡是逻辑会依赖其结果的 API (如 Mathf、Vector2Int.RoundToInt、AddComponent / SetActive 触发 Awake、
//       JsonUtility) 必须与 Unity 语义一致；不在这里写任何游戏逻辑。逻辑层新用到 Unity API 时在此补充。详见 .agents/testing.md
using System;
using System.Collections.Generic;
using System.Reflection;
namespace UnityEngine {
  public class Object {
    public string name;
    public static void Destroy(Object o){}
    public static void Destroy(Object o, float t){}
    public static void DestroyImmediate(Object o){}
  }

  /// <summary>
  /// 组件：gameObject / transform 由 GameObject.AddComponent 设置；GetComponent 按 Unity 语义在所属 GameObject 上查找
  /// </summary>
  public class Component : Object {
    public GameObject gameObject; public Transform transform;
    public T GetComponent<T>() => gameObject != null ? gameObject.GetComponent<T>() : default;
    public T[] GetComponentsInChildren<T>(bool b=false) => gameObject != null ? gameObject.GetComponents<T>() : Array.Empty<T>();
    public T GetComponentInChildren<T>(bool b=false) => GetComponent<T>();
  }
  public class Behaviour : Component { public bool enabled = true; }
  public class MonoBehaviour : Behaviour {}

  public class ScriptableObject : Object {
    /// <summary>与 Unity 一致：创建实例并调用 Awake / OnEnable</summary>
    public static T CreateInstance<T>() where T : ScriptableObject {
      T so = Activator.CreateInstance<T>();
      so.name = string.Empty;
      Lifecycle.Invoke(so, "Awake");
      Lifecycle.Invoke(so, "OnEnable");
      return so;
    }
  }

  /// <summary>
  /// 与 Unity 一致的组件生命周期 (逻辑层依赖)：
  /// - 新建 GameObject 默认激活，自带 Transform；
  /// - AddComponent 时若 GameObject 已激活，立即调用该组件的 Awake，否则在首次 SetActive(true) 时按添加顺序调用 (每个组件只调用一次)；
  /// - 激活时 Behaviour (enabled) 再调用 OnEnable，失活时调用 OnDisable；Destroy 为空操作 (无头环境没有场景，由 GC 回收)
  /// </summary>
  public class GameObject : Object {
    public Transform transform;
    private readonly List<Component> _components = new List<Component>(4);
    private readonly HashSet<Component> _awakened = new HashSet<Component>();
    private bool _activeSelf = true;
    public GameObject() : this("New Game Object") {}
    public GameObject(string name) { this.name = name; transform = new Transform { gameObject = this, name = name }; transform.transform = transform; _components.Add(transform); }
    public bool activeSelf => _activeSelf;
    public bool activeInHierarchy => _activeSelf;
    public int GetInstanceID() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    public T AddComponent<T>() where T : Component {
      T comp = Activator.CreateInstance<T>();
      comp.gameObject = this; comp.transform = transform; comp.name = name;
      _components.Add(comp);
      if (_activeSelf) Activate(comp);
      return comp;
    }
    public T GetComponent<T>() {
      foreach (Component c in _components) if (c is T t) return t;
      return default;
    }
    public T[] GetComponents<T>() {
      var list = new List<T>();
      foreach (Component c in _components) if (c is T t) list.Add(t);
      return list.ToArray();
    }
    public void SetActive(bool value) {
      if (_activeSelf == value) return;
      _activeSelf = value;
      Component[] snapshot = _components.ToArray();
      foreach (Component c in snapshot) {
        if (value) Activate(c);
        else if (c is Behaviour b && b.enabled) Lifecycle.Invoke(c, "OnDisable");
      }
    }
    private void Activate(Component c) {
      if (_awakened.Add(c)) Lifecycle.Invoke(c, "Awake");
      if (c is Behaviour b && b.enabled) Lifecycle.Invoke(c, "OnEnable");
    }
  }

  /// <summary>按名称调用 Unity 消息方法 (无参实例方法，含私有与基类声明)，结果按类型缓存</summary>
  internal static class Lifecycle {
    private static readonly Dictionary<(Type, string), MethodInfo> Cache = new Dictionary<(Type, string), MethodInfo>();
    public static void Invoke(object target, string message) {
      MethodInfo m;
      lock (Cache) {
        var key = (target.GetType(), message);
        if (!Cache.TryGetValue(key, out m)) {
          for (Type t = key.Item1; t != null && m == null; t = t.BaseType)
            m = t.GetMethod(message, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
          Cache[key] = m;
        }
      }
      if (m == null) return;
      try { m.Invoke(target, null); }
      catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
    }
  }

  public class Transform : Component { public Vector3 position; public Vector3 localPosition; }
  public class Sprite : Object {}
  public class TextAsset : Object { public string text; public TextAsset() { text = string.Empty; } public TextAsset(string text) { this.text = text ?? string.Empty; } }
  public struct Color { public float r,g,b,a; public Color(float r,float g,float b,float a=1){this.r=r;this.g=g;this.b=b;this.a=a;} public static Color white => new Color(1,1,1,1); }
  public struct Quaternion { public static Quaternion identity => default; }
  public struct Vector2 { public float x,y; public Vector2(float x,float y){this.x=x;this.y=y;} public static Vector2 zero=>default;
    public static Vector2 operator+(Vector2 a,Vector2 b)=>new Vector2(a.x+b.x,a.y+b.y); public static Vector2 operator-(Vector2 a,Vector2 b)=>new Vector2(a.x-b.x,a.y-b.y);
    public static Vector2 operator*(Vector2 a,float d)=>new Vector2(a.x*d,a.y*d); public static Vector2 operator/(Vector2 a,float d)=>new Vector2(a.x/d,a.y/d);
    public static Vector2 Min(Vector2 a,Vector2 b)=>a; public static Vector2 Max(Vector2 a,Vector2 b)=>b; public static float Distance(Vector2 a,Vector2 b)=>0; }
  public struct Vector2Int { public int x,y; public Vector2Int(int x,int y){this.x=x;this.y=y;} public static Vector2Int RoundToInt(Vector2 v)=>new Vector2Int((int)System.Math.Round(v.x),(int)System.Math.Round(v.y)); public static Vector2Int zero=>default;
    public static Vector2Int operator+(Vector2Int a,Vector2Int b)=>new Vector2Int(a.x+b.x,a.y+b.y); }
  public struct Vector3 { public float x,y,z; public Vector3(float x,float y,float z){this.x=x;this.y=y;this.z=z;} public Vector3(float x,float y){this.x=x;this.y=y;this.z=0;} public static Vector3 zero=>default; public static Vector3 forward=>default; }
  public static class Mathf { public static float Clamp(float v,float a,float b)=>v<a?a:(v>b?b:v); public static int Clamp(int v,int a,int b)=>v<a?a:(v>b?b:v); public static float Abs(float v)=>System.Math.Abs(v); public static int Max(int a,int b)=>System.Math.Max(a,b); public static float Max(float a,float b)=>System.Math.Max(a,b); public static int Min(int a,int b)=>System.Math.Min(a,b); public static float Min(float a,float b)=>System.Math.Min(a,b); public static float Clamp01(float v)=>Clamp(v,0f,1f); public static int RoundToInt(float f)=>(int)System.Math.Round(f); }

  /// <summary>
  /// 日志替身：ErrorCount / LastError 供测试断言；Sink 为宿主 (无头客户端 / 服务器) 可选的日志出口，不影响逻辑
  /// </summary>
  public static class Debug {
    public static int ErrorCount; public static string LastError;
    public static Action<string, string> Sink;
    public static void Log(object o){ Sink?.Invoke("log", o?.ToString()); }
    public static void LogWarning(object o){ Sink?.Invoke("warning", o?.ToString()); }
    public static void LogError(object o){ System.Threading.Interlocked.Increment(ref ErrorCount); LastError = o?.ToString(); Sink?.Invoke("error", LastError); }
  }
  public static class Time { public static float deltaTime; }
  public static class Resources { public static T Load<T>(string p) where T:Object => default; }
  public class TooltipAttribute : Attribute { public TooltipAttribute(string s){} }
  public class HeaderAttribute : Attribute { public HeaderAttribute(string s){} }
  public class HideInInspector : Attribute {}
  [AttributeUsage(AttributeTargets.Field)] public class SerializeField : Attribute {}
  public class CreateAssetMenuAttribute : Attribute { public string fileName, menuName; }
}
