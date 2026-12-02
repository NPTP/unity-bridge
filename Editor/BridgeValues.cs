using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Converts between .NET or Unity values and json, in both directions.
    /// <para>
    /// Everything a client sees comes through here, so it is where readability is decided: a Vector3
    /// reads as <c>{x,y,z}</c>, a Unity object as a usable reference rather than as "UnityEngine.Object",
    /// and anything unrecognised degrades to a type tagged string instead of failing the command.
    /// </para>
    /// </summary>
    internal static class BridgeValues
    {
        public const int DefaultMaxDepth = 3;
        public const int DefaultMaxItems = 128;

        public static Json ToJson(object value, int maxDepth = DefaultMaxDepth, int maxItems = DefaultMaxItems)
        {
            return Convert(value, maxDepth, maxItems, new HashSet<object>(ReferenceEqualityComparer.Instance));
        }

        private static Json Convert(object value, int depth, int maxItems, HashSet<object> seen)
        {
            if (value == null) return Json.Null;

            if (value is Object unityObject)
            {
                // A destroyed object is non null in managed terms but null to Unity.
                if (unityObject == null) return Json.Null;
                return DescribeObject(unityObject);
            }

            switch (value)
            {
                case string text: return Json.String(text);
                case bool flag: return Json.Bool(flag);
                case char character: return Json.String(character.ToString());
                case float number: return Json.Number(number);
                case double number: return Json.Number(number);
                case decimal number: return Json.Number((double)number);
                case sbyte number: return Json.Number(number);
                case byte number: return Json.Number(number);
                case short number: return Json.Number(number);
                case ushort number: return Json.Number(number);
                case int number: return Json.Number(number);
                case uint number: return Json.Number(number);
                case long number: return Json.Number(number);
                case ulong number: return Json.Number(number);
                case Enum enumeration:
                    return Json.Object()
                        .Set("enum", enumeration.GetType().Name)
                        .Set("name", enumeration.ToString())
                        .Set("value", System.Convert.ToInt64(enumeration, CultureInfo.InvariantCulture));
                case Vector2 vector:
                    return Json.Object().Set("x", vector.x).Set("y", vector.y);
                case Vector3 vector:
                    return Json.Object().Set("x", vector.x).Set("y", vector.y).Set("z", vector.z);
                case Vector4 vector:
                    return Json.Object().Set("x", vector.x).Set("y", vector.y).Set("z", vector.z).Set("w", vector.w);
                case Vector2Int vector:
                    return Json.Object().Set("x", vector.x).Set("y", vector.y);
                case Vector3Int vector:
                    return Json.Object().Set("x", vector.x).Set("y", vector.y).Set("z", vector.z);
                case Quaternion rotation:
                    return Json.Object()
                        .Set("x", rotation.x).Set("y", rotation.y).Set("z", rotation.z).Set("w", rotation.w)
                        .Set("euler", Convert(rotation.eulerAngles, depth, maxItems, seen));
                case Color color:
                    return Json.Object().Set("r", color.r).Set("g", color.g).Set("b", color.b).Set("a", color.a)
                        .Set("hex", "#" + ColorUtility.ToHtmlStringRGBA(color));
                case Color32 color:
                    return Convert((Color)color, depth, maxItems, seen);
                case Rect rect:
                    return Json.Object().Set("x", rect.x).Set("y", rect.y)
                        .Set("width", rect.width).Set("height", rect.height);
                case RectInt rect:
                    return Json.Object().Set("x", rect.x).Set("y", rect.y)
                        .Set("width", rect.width).Set("height", rect.height);
                case Bounds bounds:
                    return Json.Object()
                        .Set("center", Convert(bounds.center, depth, maxItems, seen))
                        .Set("size", Convert(bounds.size, depth, maxItems, seen));
                case LayerMask mask:
                    return Json.Object().Set("value", mask.value);
                case Matrix4x4 matrix:
                {
                    Json rows = Json.Array();
                    for (int row = 0; row < 4; row++)
                    {
                        Json values = Json.Array();
                        for (int column = 0; column < 4; column++) values.Add(Json.Number(matrix[row, column]));
                        rows.Add(values);
                    }

                    return rows;
                }
                case AnimationCurve curve:
                    return Json.Object().Set("keys", curve.keys.Length);
                case Type type:
                    return Json.String(type.FullName);
                case Json json:
                    return json;
            }

            if (value is IDictionary dictionary)
            {
                if (depth <= 0) return Json.String("{...} " + dictionary.Count + " entries");
                Json result = Json.Object();
                int count = 0;
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (count++ >= maxItems)
                    {
                        result.Set("...", Json.String("truncated at " + maxItems + " of " + dictionary.Count));
                        break;
                    }

                    string key = entry.Key == null ? "null" : entry.Key.ToString();
                    result.Set(key, Convert(entry.Value, depth - 1, maxItems, seen));
                }

                return result;
            }

            if (value is IEnumerable enumerable)
            {
                if (depth <= 0) return Json.String("[...] " + value.GetType().Name);
                Json array = Json.Array();
                int count = 0;
                foreach (object item in enumerable)
                {
                    if (count++ >= maxItems)
                    {
                        array.Add(Json.String("truncated at " + maxItems + " items"));
                        break;
                    }

                    array.Add(Convert(item, depth - 1, maxItems, seen));
                }

                return array;
            }

            Type valueType = value.GetType();

            if (depth <= 0) return Json.String(valueType.Name + ": " + SafeToString(value));

            if (!valueType.IsValueType)
            {
                if (seen.Contains(value)) return Json.String("<cycle: " + valueType.Name + ">");
                seen.Add(value);
            }

            try
            {
                Json members = Json.Object().Set("$type", FriendlyTypeName(valueType));
                int emitted = 0;

                foreach (FieldInfo field in valueType.GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (emitted++ >= maxItems) break;
                    members.Set(field.Name, SafeConvert(() => field.GetValue(value), depth - 1, maxItems, seen));
                }

                foreach (PropertyInfo property in valueType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (emitted++ >= maxItems) break;
                    if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
                    members.Set(property.Name, SafeConvert(() => property.GetValue(value), depth - 1, maxItems, seen));
                }

                if (members.Count == 1) members.Set("$value", SafeToString(value));
                return members;
            }
            finally
            {
                if (!valueType.IsValueType) seen.Remove(value);
            }
        }

        /// <summary>
        /// A type name worth printing. The CLR's own name for a generic is assembly qualified per
        /// argument, so a three field anonymous type reads as a 300 character line of mscorlib versions
        /// that tells a reader nothing.
        /// </summary>
        public static string FriendlyTypeName(Type type)
        {
            if (type == null) return null;

            if (type.IsArray) return FriendlyTypeName(type.GetElementType()) + "[]";

            // Anonymous types are compiler generated and their real name is noise.
            if (type.IsGenericType && type.Name.StartsWith("<>", StringComparison.Ordinal))
                return "anonymous";

            if (!type.IsGenericType) return type.FullName ?? type.Name;

            string name = type.Name;
            int tick = name.IndexOf('`');
            if (tick > 0) name = name.Substring(0, tick);

            var arguments = new List<string>();
            foreach (Type argument in type.GetGenericArguments()) arguments.Add(FriendlyTypeName(argument));

            string prefix = string.IsNullOrEmpty(type.Namespace) ? string.Empty : type.Namespace + ".";
            return prefix + name + "<" + string.Join(", ", arguments) + ">";
        }

        private static Json SafeConvert(Func<object> getter, int depth, int maxItems, HashSet<object> seen)
        {
            try
            {
                return Convert(getter(), depth, maxItems, seen);
            }
            catch (Exception exception)
            {
                return Json.String("<threw " + exception.GetType().Name + ">");
            }
        }

        private static string SafeToString(object value)
        {
            try
            {
                return value.ToString();
            }
            catch (Exception exception)
            {
                return "<ToString threw " + exception.GetType().Name + ">";
            }
        }

        /// <summary>A Unity object as a reference a client can act on again later.</summary>
        public static Json DescribeObject(Object unityObject)
        {
            if (unityObject == null) return Json.Null;

            Json result = Json.Object()
                .Set("name", unityObject.name)
                .Set("type", unityObject.GetType().FullName)
                .Set("instanceId", unityObject.GetInstanceID());

            string assetPath = AssetDatabase.GetAssetPath(unityObject);
            if (!string.IsNullOrEmpty(assetPath))
            {
                result.Set("assetPath", assetPath);
                string guid = AssetDatabase.AssetPathToGUID(assetPath);
                if (!string.IsNullOrEmpty(guid)) result.Set("guid", guid);
            }

            switch (unityObject)
            {
                case GameObject gameObject:
                    result.Set("hierarchyPath", BridgeObjects.HierarchyPath(gameObject.transform));
                    result.Set("scene", gameObject.scene.IsValid() ? gameObject.scene.path : null);
                    break;
                case Component component:
                    if (component.gameObject != null)
                    {
                        result.Set("hierarchyPath", BridgeObjects.HierarchyPath(component.transform));
                        result.Set("scene", component.gameObject.scene.IsValid()
                            ? component.gameObject.scene.path
                            : null);
                    }

                    break;
            }

            return result;
        }

        // ---------------------------------------------------------------- json to value

        /// <summary>
        /// Converts json back to a value of <paramref name="targetType"/>, for assigning fields,
        /// properties and serialized properties from a command's arguments.
        /// </summary>
        public static object FromJson(Json value, Type targetType)
        {
            if (targetType == null) throw new ArgumentNullException(nameof(targetType));

            if (value == null || value.IsNull)
                return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;

            if (targetType == typeof(Json)) return value;
            if (targetType == typeof(string)) return value.AsString();
            if (targetType == typeof(bool)) return value.AsBool();
            if (targetType == typeof(float)) return value.AsFloat();
            if (targetType == typeof(double)) return value.AsDouble();
            if (targetType == typeof(decimal)) return (decimal)value.AsDouble();
            if (targetType == typeof(int)) return value.AsInt();
            if (targetType == typeof(uint)) return (uint)value.AsLong();
            if (targetType == typeof(long)) return value.AsLong();
            if (targetType == typeof(ulong)) return (ulong)value.AsLong();
            if (targetType == typeof(short)) return (short)value.AsInt();
            if (targetType == typeof(ushort)) return (ushort)value.AsInt();
            if (targetType == typeof(byte)) return (byte)value.AsInt();
            if (targetType == typeof(sbyte)) return (sbyte)value.AsInt();
            if (targetType == typeof(char))
            {
                string text = value.AsString(string.Empty);
                return text.Length > 0 ? text[0] : '\0';
            }

            if (targetType.IsEnum)
            {
                if (value.IsNumber) return Enum.ToObject(targetType, value.AsLong());
                string name = value.AsString(string.Empty);
                if (name.Length == 0) return Activator.CreateInstance(targetType);
                return Enum.Parse(targetType, name, true);
            }

            if (targetType == typeof(Vector2)) return new Vector2(Axis(value, "x", 0), Axis(value, "y", 1));
            if (targetType == typeof(Vector3))
                return new Vector3(Axis(value, "x", 0), Axis(value, "y", 1), Axis(value, "z", 2));
            if (targetType == typeof(Vector4))
                return new Vector4(Axis(value, "x", 0), Axis(value, "y", 1), Axis(value, "z", 2),
                    Axis(value, "w", 3));
            if (targetType == typeof(Vector2Int))
                return new Vector2Int((int)Axis(value, "x", 0), (int)Axis(value, "y", 1));
            if (targetType == typeof(Vector3Int))
                return new Vector3Int((int)Axis(value, "x", 0), (int)Axis(value, "y", 1),
                    (int)Axis(value, "z", 2));
            if (targetType == typeof(Quaternion))
            {
                if (value.Has("euler") || value.Count == 3)
                {
                    Json euler = value.Has("euler") ? value["euler"] : value;
                    return Quaternion.Euler(Axis(euler, "x", 0), Axis(euler, "y", 1),
                        Axis(euler, "z", 2));
                }

                return new Quaternion(Axis(value, "x", 0), Axis(value, "y", 1), Axis(value, "z", 2),
                    Axis(value, "w", 3));
            }

            if (targetType == typeof(Color) || targetType == typeof(Color32))
            {
                Color color;
                if (value.IsString)
                {
                    if (!ColorUtility.TryParseHtmlString(value.AsString(), out color))
                        throw new FormatException("'" + value.AsString() + "' is not a colour. Use #rrggbb or #rrggbbaa.");
                }
                else
                {
                    color = new Color(Axis(value, "r", 0), Axis(value, "g", 1), Axis(value, "b", 2),
                        value.Has("a") || value.Count > 3 ? Axis(value, "a", 3) : 1f);
                }

                return targetType == typeof(Color32) ? (object)(Color32)color : color;
            }

            if (targetType == typeof(Rect))
                return new Rect(Axis(value, "x", 0), Axis(value, "y", 1), Axis(value, "width", 2),
                    Axis(value, "height", 3));
            if (targetType == typeof(Bounds))
                return new Bounds((Vector3)FromJson(value["center"], typeof(Vector3)),
                    (Vector3)FromJson(value["size"], typeof(Vector3)));
            if (targetType == typeof(LayerMask))
            {
                LayerMask mask = default;
                mask.value = value.Has("value") ? value["value"].AsInt() : value.AsInt();
                return mask;
            }

            if (typeof(Object).IsAssignableFrom(targetType))
            {
                Object resolved = BridgeObjects.ResolveObjectReference(value, targetType);
                if (resolved == null && !value.IsNull)
                    throw new ArgumentException("Could not resolve a " + targetType.Name + " from " + value.ToJson() +
                                               ". Pass an asset path, a guid, an instanceId, or a hierarchy path.");
                return resolved;
            }

            if (targetType.IsArray)
            {
                Type elementType = targetType.GetElementType();
                var source = value.IsArray ? value.Items : new List<Json> { value };
                Array array = Array.CreateInstance(elementType ?? typeof(object), source.Count);
                for (int i = 0; i < source.Count; i++) array.SetValue(FromJson(source[i], elementType), i);
                return array;
            }

            if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(List<>))
            {
                Type elementType = targetType.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(targetType);
                var source = value.IsArray ? value.Items : new List<Json> { value };
                foreach (Json item in source) list.Add(FromJson(item, elementType));
                return list;
            }

            // Last resort: a plain object graph set member by member.
            if (value.IsObject)
            {
                object instance = targetType.IsValueType
                    ? Activator.CreateInstance(targetType)
                    : Activator.CreateInstance(targetType, true);
                foreach (string key in value.Keys)
                {
                    FieldInfo field = targetType.GetField(key, BindingFlags.Public | BindingFlags.Instance);
                    if (field != null)
                    {
                        field.SetValue(instance, FromJson(value[key], field.FieldType));
                        continue;
                    }

                    PropertyInfo property = targetType.GetProperty(key, BindingFlags.Public | BindingFlags.Instance);
                    if (property != null && property.CanWrite)
                        property.SetValue(instance, FromJson(value[key], property.PropertyType));
                }

                return instance;
            }

            throw new NotSupportedException("Cannot convert " + value.ToJson() + " to " + targetType.FullName + ".");
        }

        /// <summary>Reads a vector style component by name, falling back to array position.</summary>
        private static float Axis(Json value, string name, int index)
        {
            if (value.Has(name)) return value[name].AsFloat();
            if (value.IsArray) return value[index].AsFloat();
            if (value.IsNumber) return value.AsFloat();
            return 0f;
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();

            public new bool Equals(object left, object right)
            {
                return ReferenceEquals(left, right);
            }

            public int GetHashCode(object value)
            {
                return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
            }
        }
    }
}
