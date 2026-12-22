// JsonUtility 替身：按 Unity 序列化规则解析 / 生成 JSON (逻辑层加载角色配置依赖其结果，必须与 Unity 语义一致)
//
// 序列化字段 (与 Unity 相同)：实例字段，public 或带 [SerializeField]，不是 static / const / readonly，没有 [NonSerialized]；
//   基类字段在前，按声明顺序；字段类型须是 Unity 可序列化的类型：基元、string、枚举 (按整数)、Unity 内置结构 (Vector2 / Vector2Int / Vector3 / Color …)、
//   带 [Serializable] 的自定义 class / struct、上述类型的一维数组与 List<T>；UnityEngine.Object 引用在无头环境恒为 null。其他类型的字段被忽略。
// FromJson：先调用构造函数 (字段初始值生效)，再按字段名 (区分大小写) 读取 JSON；JSON 中类型不符的字段保持构造后的值。
//   与 Unity 2022.3 原生 JsonUtility.FromJson 一致：
//   - 缺失字段：string / T[] 保持构造后的值 (通常为 null)；struct 不递归进入 (其内部 class 保持 null)；List<T> 实例化为空列表；
//     自定义 [Serializable] class 实例化为默认对象 (并递归初始化其自身的 List / class 字段，深度上限 10)。
//   - 显式 null：string 变为 ""，List<T> 为空列表，自定义 class 实例化为默认对象；数组/List 中的 null 元素按同规则处理。
// ToJson：按序列化字段顺序输出紧凑 JSON (prettyPrint 时缩进 4 空格)，null 按 Unity 规则输出为 "" / [] / 默认对象。
// 以上规则在 Unity 中的复核方式见 LogicDataPack 的解析校验转储 (P2)。
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace UnityEngine
{
    public static class JsonUtility
    {
        /// <summary>自定义 class 的嵌套深度上限 (超过后不再实例化 / 读取更深的 class 字段)</summary>
        public const int MaxDepth = 10;

        public static T FromJson<T>(string json) => (T)FromJson(json, typeof(T));

        public static object FromJson(string json, Type type)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            if (string.IsNullOrEmpty(json)) return type.IsValueType ? Activator.CreateInstance(type) : null;
            object root = JsonText.Parse(json);
            if (!(root is Dictionary<string, object> obj)) throw new ArgumentException("JSON must represent an object type.");
            object instance = SerializedTypes.Create(type);
            instance = SerializedTypes.Populate(instance, type, obj, 0);
            return instance;
        }

        public static void FromJsonOverwrite(string json, object objectToOverwrite)
        {
            if (objectToOverwrite == null) throw new ArgumentNullException(nameof(objectToOverwrite));
            if (string.IsNullOrEmpty(json)) return;
            object root = JsonText.Parse(json);
            if (!(root is Dictionary<string, object> obj)) throw new ArgumentException("JSON must represent an object type.");
            if (objectToOverwrite.GetType().IsValueType) throw new ArgumentException("Cannot overwrite a value type.");
            SerializedTypes.Populate(objectToOverwrite, objectToOverwrite.GetType(), obj, 0);
        }

        public static string ToJson(object obj) => ToJson(obj, false);

        public static string ToJson(object obj, bool prettyPrint)
        {
            if (obj == null) return string.Empty;
            var sb = new StringBuilder(256);
            JsonText.WriteObject(sb, obj, obj.GetType(), prettyPrint, 0);
            return sb.ToString();
        }
    }

    /// <summary>
    /// Unity 序列化规则：哪些字段参与序列化、字段类型如何读取、null 如何规范化
    /// </summary>
    internal static class SerializedTypes
    {
        private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new Dictionary<Type, FieldInfo[]>();

        /// <summary>[NonSerialized] 的元数据标志 FieldAttributes.NotSerialized (0x0080；直接用枚举在 .NET 8 下有过时警告)</summary>
        private const int NotSerializedFlag = 0x0080;

        public static object Create(Type type)
        {
            if (type == typeof(string)) return string.Empty;
            if (type.IsArray) return Array.CreateInstance(type.GetElementType(), 0);
            return Activator.CreateInstance(type, true);
        }

        /// <summary>参与序列化的字段 (基类在前，声明顺序)</summary>
        public static FieldInfo[] Fields(Type type)
        {
            lock (FieldCache)
            {
                if (FieldCache.TryGetValue(type, out FieldInfo[] cached)) return cached;
                var chain = new List<Type>();
                for (Type t = type; t != null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType) chain.Insert(0, t);
                var result = new List<FieldInfo>();
                foreach (Type t in chain)
                {
                    foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (f.IsInitOnly || f.IsLiteral || ((int)f.Attributes & NotSerializedFlag) != 0) continue;
                        if (!f.IsPublic && f.GetCustomAttribute<SerializeField>() == null) continue;
                        if (Classify(f.FieldType) == Kind.Unsupported) continue;
                        result.Add(f);
                    }
                }
                cached = result.ToArray();
                FieldCache[type] = cached;
                return cached;
            }
        }

        public enum Kind { Unsupported, String, Bool, Integer, Float, Enum, UnityObject, Composite, Array, List }

        public static Kind Classify(Type t)
        {
            if (t == typeof(string)) return Kind.String;
            if (t == typeof(bool)) return Kind.Bool;
            if (t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong) || t == typeof(short) || t == typeof(ushort) ||
                t == typeof(byte) || t == typeof(sbyte) || t == typeof(char)) return Kind.Integer;
            if (t == typeof(float) || t == typeof(double)) return Kind.Float;
            if (t.IsEnum) return Kind.Enum;
            if (typeof(Object).IsAssignableFrom(t)) return Kind.UnityObject;
            if (t.IsArray)
            {
                if (t.GetArrayRank() != 1) return Kind.Unsupported;
                Type e = t.GetElementType();
                return IsElementSupported(e) ? Kind.Array : Kind.Unsupported;
            }
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
            {
                return IsElementSupported(t.GetGenericArguments()[0]) ? Kind.List : Kind.Unsupported;
            }
            if (IsComposite(t)) return Kind.Composite;
            return Kind.Unsupported;
        }

        /// <summary>数组 / List 的元素不能再是数组或 List (Unity 不支持嵌套集合)</summary>
        private static bool IsElementSupported(Type e)
        {
            Kind k = Classify(e);
            return k != Kind.Unsupported && k != Kind.Array && k != Kind.List;
        }

        /// <summary>带 [Serializable] 的自定义 class / struct，或 UnityEngine 命名空间的内置结构 (Vector2 等)</summary>
        private static bool IsComposite(Type t)
        {
            if (t.IsPrimitive || t.IsPointer || t.IsInterface || t.IsAbstract) return false;
            if (typeof(Delegate).IsAssignableFrom(t)) return false;
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Nullable<>)) return false;
            if (t.IsValueType && t.Namespace == "UnityEngine") return true;
            // 基础类库的类型 (Dictionary、HashSet 等) 即使标了 [Serializable]，Unity 也不序列化
            if (t.Assembly == typeof(object).Assembly) return false;
            if (t.GetCustomAttribute<SerializableAttribute>() == null) return false;
            if (t.IsGenericTypeDefinition) return false;
            if (t.IsClass && t.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) == null) return false;
            return t.IsClass || t.IsValueType;
        }

        /// <summary>按 JSON 对象填充实例 (值类型返回新的装箱值)，缺失字段按 Unity FromJson 规则处理</summary>
        public static object Populate(object instance, Type type, Dictionary<string, object> json, int depth)
        {
            foreach (FieldInfo f in Fields(type))
            {
                if (json.TryGetValue(f.Name, out object node))
                {
                    if (node == null)
                    {
                        SetExplicitNull(instance, f, depth + 1);
                        continue;
                    }
                    object current = f.GetValue(instance);
                    if (TryRead(f.FieldType, node, current, depth + 1, out object value)) f.SetValue(instance, value);
                }
                else
                {
                    InitMissingField(instance, f, depth + 1);
                }
            }
            return instance;
        }

        private static void SetExplicitNull(object instance, FieldInfo f, int depth)
        {
            switch (Classify(f.FieldType))
            {
                case Kind.String:
                    f.SetValue(instance, string.Empty);
                    break;
                case Kind.List:
                    f.SetValue(instance, Activator.CreateInstance(f.FieldType));
                    break;
                case Kind.Composite:
                    if (!f.FieldType.IsValueType && depth <= JsonUtility.MaxDepth)
                        f.SetValue(instance, CreateDefaultClass(f.FieldType, depth));
                    break;
            }
        }

        private static void InitMissingField(object instance, FieldInfo f, int depth)
        {
            if (f.GetValue(instance) != null) return;
            switch (Classify(f.FieldType))
            {
                case Kind.List:
                    f.SetValue(instance, Activator.CreateInstance(f.FieldType));
                    break;
                case Kind.Composite:
                    if (!f.FieldType.IsValueType && depth <= JsonUtility.MaxDepth)
                        f.SetValue(instance, CreateDefaultClass(f.FieldType, depth));
                    break;
            }
        }

        private static object CreateDefaultClass(Type t, int depth)
        {
            object inst = Create(t);
            if (depth >= JsonUtility.MaxDepth) return inst;
            foreach (FieldInfo f in Fields(t)) InitMissingField(inst, f, depth + 1);
            return inst;
        }

        /// <summary>读取一个字段值；类型不符或不支持时返回 false (保持原值)</summary>
        private static bool TryRead(Type t, object node, object current, int depth, out object value)
        {
            value = null;
            switch (Classify(t))
            {
                case Kind.String:
                    if (node is string s) { value = s; return true; }
                    return false;
                case Kind.Bool:
                    if (node is bool b) { value = b; return true; }
                    return false;
                case Kind.Integer:
                    if (node is JsonText.Number n && n.TryInteger(out long l)) { value = ConvertInteger(t, l, n); return true; }
                    return false;
                case Kind.Float:
                    if (node is JsonText.Number fn) { double d = fn.Double; value = t == typeof(float) ? (object)(float)d : d; return true; }
                    return false;
                case Kind.Enum:
                    if (node is JsonText.Number en && en.TryInteger(out long ev)) { value = Enum.ToObject(t, ev); return true; }
                    return false;
                case Kind.UnityObject:
                    return false;
                case Kind.Composite:
                    if (!(node is Dictionary<string, object> obj)) return false;
                    if (depth > JsonUtility.MaxDepth) return false;
                    object inst = current ?? Create(t);
                    value = Populate(inst, t, obj, depth);
                    return true;
                case Kind.Array:
                {
                    if (!(node is List<object> arr)) return false;
                    Type e = t.GetElementType();
                    Array result = Array.CreateInstance(e, arr.Count);
                    for (int i = 0; i < arr.Count; i++) result.SetValue(ReadElement(e, arr[i], depth), i);
                    value = result;
                    return true;
                }
                case Kind.List:
                {
                    if (!(node is List<object> arr)) return false;
                    Type e = t.GetGenericArguments()[0];
                    var list = (IList)Activator.CreateInstance(t);
                    for (int i = 0; i < arr.Count; i++) list.Add(ReadElement(e, arr[i], depth));
                    value = list;
                    return true;
                }
                default:
                    return false;
            }
        }

        /// <summary>集合元素：读取失败或为 null 时按 Unity FromJson 规则生成默认元素</summary>
        private static object ReadElement(Type e, object node, int depth)
        {
            if (node != null && TryRead(e, node, null, depth, out object v)) return v;
            switch (Classify(e))
            {
                case Kind.String: return string.Empty;
                case Kind.Composite:
                    if (!e.IsValueType) return depth <= JsonUtility.MaxDepth ? CreateDefaultClass(e, depth) : null;
                    return Activator.CreateInstance(e);
                default:
                    return e.IsValueType ? Activator.CreateInstance(e) : null;
            }
        }

        private static object ConvertInteger(Type t, long l, JsonText.Number n)
        {
            if (t == typeof(ulong)) return n.TryUInt64(out ulong u) ? u : unchecked((ulong)l);
            if (t == typeof(int)) return unchecked((int)l);
            if (t == typeof(uint)) return unchecked((uint)l);
            if (t == typeof(long)) return l;
            if (t == typeof(short)) return unchecked((short)l);
            if (t == typeof(ushort)) return unchecked((ushort)l);
            if (t == typeof(byte)) return unchecked((byte)l);
            if (t == typeof(sbyte)) return unchecked((sbyte)l);
            return unchecked((char)l);
        }

        /// <summary>该类型在 Unity 序列化下的"空"值：string 为 ""，集合为空，class 为默认对象 (深度超限为 null)，值类型为默认值</summary>
        public static object DefaultOf(Type t, int depth)
        {
            switch (Classify(t))
            {
                case Kind.String: return string.Empty;
                case Kind.Array: return Array.CreateInstance(t.GetElementType(), 0);
                case Kind.List: return Activator.CreateInstance(t);
                case Kind.Composite:
                    if (!t.IsValueType && depth > JsonUtility.MaxDepth) return null;
                    object inst = Create(t);
                    Normalize(inst, t, depth);
                    return inst;
                case Kind.UnityObject: return null;
                default: return t.IsValueType ? Activator.CreateInstance(t) : null;
            }
        }

        /// <summary>Unity 序列化不保留 null：逐层把 null 的 string / 集合 / class 字段换成空值，并规范化已有的子对象与集合元素</summary>
        public static void Normalize(object instance, Type type, int depth)
        {
            if (instance == null) return;
            foreach (FieldInfo f in Fields(type))
            {
                object v = f.GetValue(instance);
                Kind k = Classify(f.FieldType);
                if (v == null)
                {
                    object empty = DefaultOf(f.FieldType, depth + 1);
                    if (empty != null) f.SetValue(instance, empty);
                    continue;
                }
                if (k == Kind.Composite)
                {
                    if (f.FieldType.IsValueType)
                    {
                        Normalize(v, f.FieldType, depth + 1);
                        f.SetValue(instance, v);
                    }
                    else if (depth + 1 <= JsonUtility.MaxDepth) Normalize(v, f.FieldType, depth + 1);
                }
                else if (k == Kind.Array || k == Kind.List)
                {
                    Type e = k == Kind.Array ? f.FieldType.GetElementType() : f.FieldType.GetGenericArguments()[0];
                    Kind ek = Classify(e);
                    if (ek != Kind.Composite && ek != Kind.String) continue;
                    var items = (IList)v;
                    for (int i = 0; i < items.Count; i++)
                    {
                        object item = items[i];
                        if (item == null) { items[i] = DefaultOf(e, depth + 1); continue; }
                        if (ek == Kind.Composite)
                        {
                            Normalize(item, e, depth + 1);
                            if (e.IsValueType) items[i] = item;
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// 严格 JSON (RFC 8259) 解析与输出：不支持注释与尾逗号 (与 Unity 一致，不合法时抛出 ArgumentException)
    /// 对象 → Dictionary (重复键取第一次出现)，数组 → List，数字保留原文 (Number)，true/false → bool，null → null
    /// </summary>
    internal static class JsonText
    {
        public sealed class Number
        {
            public readonly string Text;
            public Number(string text) { Text = text; }
            public double Double => double.Parse(Text, NumberStyles.Float, CultureInfo.InvariantCulture);

            public bool TryInteger(out long value)
            {
                if (long.TryParse(Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)) return true;
                if (ulong.TryParse(Text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong u)) { value = unchecked((long)u); return true; }
                double d = Double;
                if (double.IsNaN(d) || double.IsInfinity(d)) return false;
                value = (long)d;
                return true;
            }

            public bool TryUInt64(out ulong value) => ulong.TryParse(Text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        public static object Parse(string json)
        {
            int pos = 0;
            SkipWs(json, ref pos);
            object v = ReadValue(json, ref pos, 0);
            SkipWs(json, ref pos);
            if (pos != json.Length) throw Error("The document root must not be followed by other values.", pos);
            return v;
        }

        private static ArgumentException Error(string msg, int pos) => new ArgumentException($"JSON parse error: {msg} (at {pos})");

        private static void SkipWs(string s, ref int p)
        {
            while (p < s.Length && (s[p] == ' ' || s[p] == '\t' || s[p] == '\n' || s[p] == '\r')) p++;
        }

        private static object ReadValue(string s, ref int p, int nesting)
        {
            if (nesting > 512) throw Error("Nesting too deep.", p);
            if (p >= s.Length) throw Error("Invalid value.", p);
            char c = s[p];
            switch (c)
            {
                case '{':
                {
                    p++;
                    var obj = new Dictionary<string, object>(StringComparer.Ordinal);
                    SkipWs(s, ref p);
                    if (p < s.Length && s[p] == '}') { p++; return obj; }
                    while (true)
                    {
                        SkipWs(s, ref p);
                        if (p >= s.Length || s[p] != '"') throw Error("Missing a name for object member.", p);
                        string key = ReadString(s, ref p);
                        SkipWs(s, ref p);
                        if (p >= s.Length || s[p] != ':') throw Error("Missing a colon after a name of object member.", p);
                        p++;
                        SkipWs(s, ref p);
                        object v = ReadValue(s, ref p, nesting + 1);
                        if (!obj.ContainsKey(key)) obj[key] = v;
                        SkipWs(s, ref p);
                        if (p < s.Length && s[p] == ',') { p++; continue; }
                        if (p < s.Length && s[p] == '}') { p++; return obj; }
                        throw Error("Missing a comma or '}' after an object member.", p);
                    }
                }
                case '[':
                {
                    p++;
                    var arr = new List<object>();
                    SkipWs(s, ref p);
                    if (p < s.Length && s[p] == ']') { p++; return arr; }
                    while (true)
                    {
                        SkipWs(s, ref p);
                        arr.Add(ReadValue(s, ref p, nesting + 1));
                        SkipWs(s, ref p);
                        if (p < s.Length && s[p] == ',') { p++; continue; }
                        if (p < s.Length && s[p] == ']') { p++; return arr; }
                        throw Error("Missing a comma or ']' after an array element.", p);
                    }
                }
                case '"':
                    return ReadString(s, ref p);
                case 't':
                    Expect(s, ref p, "true"); return true;
                case 'f':
                    Expect(s, ref p, "false"); return false;
                case 'n':
                    Expect(s, ref p, "null"); return null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber(s, ref p);
                    throw Error("Invalid value.", p);
            }
        }

        private static void Expect(string s, ref int p, string word)
        {
            if (string.CompareOrdinal(s, p, word, 0, word.Length) != 0) throw Error("Invalid value.", p);
            p += word.Length;
        }

        private static Number ReadNumber(string s, ref int p)
        {
            int start = p;
            if (s[p] == '-') p++;
            if (p >= s.Length) throw Error("Invalid value.", p);
            if (s[p] == '0') p++;
            else if (s[p] >= '1' && s[p] <= '9') { while (p < s.Length && char.IsDigit(s[p])) p++; }
            else throw Error("Invalid value.", p);
            if (p < s.Length && s[p] == '.')
            {
                p++;
                if (p >= s.Length || !char.IsDigit(s[p])) throw Error("Missing fraction part in number.", p);
                while (p < s.Length && char.IsDigit(s[p])) p++;
            }
            if (p < s.Length && (s[p] == 'e' || s[p] == 'E'))
            {
                p++;
                if (p < s.Length && (s[p] == '+' || s[p] == '-')) p++;
                if (p >= s.Length || !char.IsDigit(s[p])) throw Error("Missing exponent in number.", p);
                while (p < s.Length && char.IsDigit(s[p])) p++;
            }
            return new Number(s.Substring(start, p - start));
        }

        private static string ReadString(string s, ref int p)
        {
            p++; // 开头的引号
            var sb = new StringBuilder();
            while (true)
            {
                if (p >= s.Length) throw Error("Missing a closing quotation mark in string.", p);
                char c = s[p++];
                if (c == '"') return sb.ToString();
                if (c < 0x20) throw Error("Invalid encoding in string.", p - 1);
                if (c != '\\') { sb.Append(c); continue; }
                if (p >= s.Length) throw Error("Invalid escape character in string.", p);
                char e = s[p++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (p + 4 > s.Length || !int.TryParse(s.Substring(p, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code))
                            throw Error("Incorrect hex digit after \\u escape in string.", p);
                        sb.Append((char)code);
                        p += 4;
                        break;
                    default:
                        throw Error("Invalid escape character in string.", p - 1);
                }
            }
        }

        // ---------------- 输出 ----------------

        public static void WriteObject(StringBuilder sb, object obj, Type type, bool pretty, int indent)
        {
            FieldInfo[] fields = SerializedTypes.Fields(type);
            sb.Append('{');
            for (int i = 0; i < fields.Length; i++)
            {
                if (i > 0) sb.Append(',');
                if (pretty) { sb.Append('\n'); sb.Append(' ', (indent + 1) * 4); }
                WriteString(sb, fields[i].Name);
                sb.Append(pretty ? ": " : ":");
                WriteValue(sb, fields[i].GetValue(obj), fields[i].FieldType, pretty, indent + 1, indent + 1);
            }
            if (pretty && fields.Length > 0) { sb.Append('\n'); sb.Append(' ', indent * 4); }
            sb.Append('}');
        }

        private static void WriteValue(StringBuilder sb, object v, Type t, bool pretty, int indent, int depth)
        {
            switch (SerializedTypes.Classify(t))
            {
                case SerializedTypes.Kind.String: WriteString(sb, (string)v ?? string.Empty); break;
                case SerializedTypes.Kind.Bool: sb.Append((bool)v ? "true" : "false"); break;
                case SerializedTypes.Kind.Integer:
                    sb.Append(t == typeof(char) ? ((int)(char)v).ToString(CultureInfo.InvariantCulture) : Convert.ToString(v, CultureInfo.InvariantCulture));
                    break;
                case SerializedTypes.Kind.Float:
                    sb.Append(t == typeof(float) ? ((float)v).ToString("R", CultureInfo.InvariantCulture) : ((double)v).ToString("R", CultureInfo.InvariantCulture));
                    break;
                case SerializedTypes.Kind.Enum:
                    sb.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                    break;
                case SerializedTypes.Kind.UnityObject:
                    sb.Append(pretty ? "{\n" + new string(' ', (indent + 1) * 4) + "\"instanceID\": 0\n" + new string(' ', indent * 4) + "}" : "{\"instanceID\":0}");
                    break;
                case SerializedTypes.Kind.Composite:
                    if (v == null) v = SerializedTypes.DefaultOf(t, depth);
                    if (v == null) { sb.Append("{}"); break; }
                    WriteObject(sb, v, t, pretty, indent);
                    break;
                case SerializedTypes.Kind.Array:
                case SerializedTypes.Kind.List:
                {
                    Type e = t.IsArray ? t.GetElementType() : t.GetGenericArguments()[0];
                    var items = (IList)v;
                    sb.Append('[');
                    int n = items != null ? items.Count : 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (i > 0) sb.Append(',');
                        if (pretty) { sb.Append('\n'); sb.Append(' ', (indent + 1) * 4); }
                        WriteValue(sb, items[i], e, pretty, indent + 1, depth + 1);
                    }
                    if (pretty && n > 0) { sb.Append('\n'); sb.Append(' ', indent * 4); }
                    sb.Append(']');
                    break;
                }
                default:
                    sb.Append("null");
                    break;
            }
        }

        public static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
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
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
