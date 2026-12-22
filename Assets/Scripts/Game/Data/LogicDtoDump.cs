using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace KiHan.Logic.Data
{
    /// <summary>
    /// 配置 DTO 的规范化转储：把 JsonUtility 解析出的对象 (ActionDataContainer 等) 递归写成与运行时无关的文本并求 FNV-1a 64。
    /// 导出逻辑数据包时 Unity 用真实 JsonUtility 解析并记下哈希；无头环境 (JsonUtility 替身) 加载同一份 JSON 后重算比对，
    /// 不一致说明替身与 Unity 的解析语义有差异 (缺省字段、null 归一化、类型不匹配等)，校验器会算出不同结果。
    ///
    /// 规则 (Mono 与 CoreCLR 一致)：
    /// - 遍历全部实例字段 (含私有与基类字段，不论是否参与序列化)，按「字段名 + 声明类型名」排序，不依赖反射顺序
    /// - Unity 内置数学类型 (Vector2Int / Vector3Int / Vector2 / Vector3 / Vector4 / Color 等) 按 x / y / z / w (r / g / b / a) 读取
    /// - UnityEngine.Object 引用只记是否为 null；委托跳过；浮点按位记录；字符串记长度与码元
    /// - 递归深度上限 16 (配置 DTO 都是树)
    /// </summary>
    public static class LogicDtoDump
    {
        private const int MaxDepth = 16;

        private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new Dictionary<Type, FieldInfo[]>();
        private static readonly object CacheLock = new object();

        private static readonly string[] VectorAxes = { "x", "y", "z", "w" };
        private static readonly string[] ColorAxes = { "r", "g", "b", "a" };

        public static string Dump(object value)
        {
            var sb = new StringBuilder(1024);
            Write(sb, value, 0);
            return sb.ToString();
        }

        public static ulong Hash(object value)
        {
            return Fnv1a64.HashUtf8(Dump(value));
        }

        private static void Write(StringBuilder sb, object value, int depth)
        {
            if (depth > MaxDepth)
            {
                sb.Append("<depth>");
                return;
            }
            if (value == null)
            {
                sb.Append("null");
                return;
            }

            Type t = value.GetType();
            if (t == typeof(string))
            {
                string s = (string)value;
                sb.Append('s').Append(s.Length).Append(':');
                foreach (char c in s)
                {
                    if (c == '\\' || c == ';' || c == '}' || c == ']' || c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                }
                return;
            }
            if (t == typeof(bool))
            {
                sb.Append((bool)value ? "T" : "F");
                return;
            }
            if (t.IsEnum)
            {
                sb.Append('e').Append(Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (t == typeof(float))
            {
                sb.Append('f').Append(BitConverter.SingleToInt32Bits((float)value).ToString("x8"));
                return;
            }
            if (t == typeof(double))
            {
                sb.Append('d').Append(BitConverter.DoubleToInt64Bits((double)value).ToString("x16"));
                return;
            }
            if (t == typeof(char))
            {
                sb.Append('c').Append((int)(char)value);
                return;
            }
            if (t.IsPrimitive || t == typeof(decimal))
            {
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }
            if (typeof(Delegate).IsAssignableFrom(t))
            {
                sb.Append("delegate");
                return;
            }
            if (IsUnityObject(t))
            {
                // Unity 重载了 ==：已销毁的对象等于 null；JsonUtility 不会从 JSON 创建对象引用
                sb.Append((value as UnityEngine.Object) == null ? "uobj:null" : "uobj");
                return;
            }
            string axes = UnityMathAxes(t);
            if (axes != null)
            {
                WriteAxes(sb, value, t, axes == "color" ? ColorAxes : VectorAxes);
                return;
            }
            if (value is IList list)
            {
                sb.Append('[').Append(list.Count).Append(':');
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0) sb.Append(';');
                    Write(sb, list[i], depth + 1);
                }
                sb.Append(']');
                return;
            }
            if (value is ICollection collection)
            {
                // 字典 / 集合不参与 Unity 序列化，只记元素数
                sb.Append("coll").Append(collection.Count);
                return;
            }

            sb.Append('{');
            FieldInfo[] fields = FieldsOf(t);
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo f = fields[i];
                if (typeof(Delegate).IsAssignableFrom(f.FieldType)) continue;
                if (i > 0) sb.Append(';');
                sb.Append(f.Name).Append('=');
                Write(sb, f.GetValue(value), depth + 1);
            }
            sb.Append('}');
        }

        private static void WriteAxes(StringBuilder sb, object value, Type t, string[] names)
        {
            sb.Append('<');
            bool first = true;
            foreach (string axis in names)
            {
                object v = ReadMember(value, t, axis);
                if (v == null) continue;
                if (!first) sb.Append(',');
                first = false;
                Write(sb, v, 0);
            }
            sb.Append('>');
        }

        private static object ReadMember(object value, Type t, string name)
        {
            FieldInfo field = t.GetField(name, BindingFlags.Instance | BindingFlags.Public);
            if (field != null) return field.GetValue(value);
            PropertyInfo prop = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            return prop != null && prop.GetIndexParameters().Length == 0 ? prop.GetValue(value) : null;
        }

        private static string UnityMathAxes(Type t)
        {
            if (t.Namespace != "UnityEngine" || !t.IsValueType) return null;
            switch (t.Name)
            {
                case "Vector2":
                case "Vector3":
                case "Vector4":
                case "Vector2Int":
                case "Vector3Int":
                case "Quaternion":
                    return "vector";
                case "Color":
                case "Color32":
                    return "color";
                default:
                    return null;
            }
        }

        private static bool IsUnityObject(Type t)
        {
            return typeof(UnityEngine.Object).IsAssignableFrom(t);
        }

        private static FieldInfo[] FieldsOf(Type t)
        {
            lock (CacheLock)
            {
                if (FieldCache.TryGetValue(t, out FieldInfo[] cached)) return cached;
                var fields = new List<FieldInfo>();
                for (Type c = t; c != null && c != typeof(object) && c != typeof(ValueType); c = c.BaseType)
                {
                    foreach (FieldInfo f in c.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        fields.Add(f);
                    }
                }
                fields.Sort((a, b) =>
                {
                    int byName = string.CompareOrdinal(a.Name, b.Name);
                    return byName != 0 ? byName : string.CompareOrdinal(a.DeclaringType.FullName, b.DeclaringType.FullName);
                });
                FieldInfo[] result = fields.ToArray();
                FieldCache[t] = result;
                return result;
            }
        }
    }

    /// <summary>
    /// FNV-1a 64 (数据包哈希、DTO 转储哈希)
    /// </summary>
    public static class Fnv1a64
    {
        public const ulong OffsetBasis = 14695981039346656037UL;
        public const ulong Prime = 1099511628211UL;

        public static ulong Hash(byte[] data, int offset, int count)
        {
            ulong h = OffsetBasis;
            for (int i = offset; i < offset + count; i++)
            {
                h ^= data[i];
                h *= Prime;
            }
            return h;
        }

        public static ulong HashUtf8(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
            return Hash(bytes, 0, bytes.Length);
        }
    }
}
