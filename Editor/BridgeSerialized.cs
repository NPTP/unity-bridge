using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Reads and writes objects through SerializedObject, which is how the Inspector does it.
    /// <para>
    /// Reflection would be the obvious alternative, and it is the wrong tool here: SerializedObject
    /// understands Unity's own serialisation rules, records undo, marks the object dirty so the change is
    /// saved, and routes a change on a prefab instance into an override rather than silently losing it.
    /// Property paths are the same strings the Inspector uses, so what a client reads it can write back.
    /// </para>
    /// </summary>
    internal static class BridgeSerialized
    {
        public static Json Describe(Object target, int maxDepth = 4, bool includeInvisible = false)
        {
            if (target == null) throw new ArgumentException("No object to inspect.");

            var serialized = new SerializedObject(target);
            Json properties = Json.Array();

            SerializedProperty property = serialized.GetIterator();
            bool enterChildren = true;

            while (includeInvisible ? property.Next(enterChildren) : property.NextVisible(enterChildren))
            {
                // Depth is zero for top level members, so maxDepth counts nesting levels.
                enterChildren = property.depth < maxDepth - 1 && HasChildren(property);
                properties.Add(DescribeProperty(property));
            }

            serialized.Dispose();

            return properties;
        }

        private static bool HasChildren(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Generic:
                    return true;
                case SerializedPropertyType.ObjectReference:
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector4:
                case SerializedPropertyType.Quaternion:
                case SerializedPropertyType.Color:
                case SerializedPropertyType.Rect:
                case SerializedPropertyType.Bounds:
                    // These have children, but their value is already reported whole.
                    return false;
                default:
                    return property.isArray && property.propertyType != SerializedPropertyType.String;
            }
        }

        private static Json DescribeProperty(SerializedProperty property)
        {
            Json entry = Json.Object()
                .Set("path", property.propertyPath)
                .Set("name", property.displayName)
                .Set("type", property.propertyType.ToString())
                .Set("depth", property.depth);

            if (!string.IsNullOrEmpty(property.type)) entry.Set("fieldType", property.type);

            if (property.isArray && property.propertyType != SerializedPropertyType.String)
            {
                entry.Set("arraySize", property.arraySize);
                return entry;
            }

            entry.Set("value", ReadValue(property));
            return entry;
        }

        public static Json ReadValue(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Integer:
                    return Json.Number(property.longValue);
                case SerializedPropertyType.Boolean:
                    return Json.Bool(property.boolValue);
                case SerializedPropertyType.Float:
                    return Json.Number(property.doubleValue);
                case SerializedPropertyType.String:
                    return Json.String(property.stringValue);
                case SerializedPropertyType.Color:
                    return BridgeValues.ToJson(property.colorValue);
                case SerializedPropertyType.ObjectReference:
                    return property.objectReferenceValue == null
                        ? Json.Null
                        : BridgeValues.DescribeObject(property.objectReferenceValue);
                case SerializedPropertyType.LayerMask:
                    return Json.Number(property.intValue);
                case SerializedPropertyType.Enum:
                    return Json.Object()
                        .Set("value", property.intValue)
                        .Set("index", property.enumValueIndex)
                        .Set("name", property.enumValueIndex >= 0 &&
                                     property.enumValueIndex < property.enumNames.Length
                            ? property.enumNames[property.enumValueIndex]
                            : null)
                        .Set("options", Json.FromStrings(property.enumNames));
                case SerializedPropertyType.Vector2:
                    return BridgeValues.ToJson(property.vector2Value);
                case SerializedPropertyType.Vector3:
                    return BridgeValues.ToJson(property.vector3Value);
                case SerializedPropertyType.Vector4:
                    return BridgeValues.ToJson(property.vector4Value);
                case SerializedPropertyType.Vector2Int:
                    return BridgeValues.ToJson(property.vector2IntValue);
                case SerializedPropertyType.Vector3Int:
                    return BridgeValues.ToJson(property.vector3IntValue);
                case SerializedPropertyType.Rect:
                    return BridgeValues.ToJson(property.rectValue);
                case SerializedPropertyType.RectInt:
                    return BridgeValues.ToJson(property.rectIntValue);
                case SerializedPropertyType.Bounds:
                    return BridgeValues.ToJson(property.boundsValue);
                case SerializedPropertyType.Quaternion:
                    return BridgeValues.ToJson(property.quaternionValue);
                case SerializedPropertyType.Character:
                    return Json.String(((char)property.intValue).ToString());
                case SerializedPropertyType.ArraySize:
                    return Json.Number(property.intValue);
                case SerializedPropertyType.AnimationCurve:
                    return Json.Object().Set("keys", property.animationCurveValue?.keys.Length ?? 0);
                case SerializedPropertyType.ExposedReference:
                    return property.exposedReferenceValue == null
                        ? Json.Null
                        : BridgeValues.DescribeObject(property.exposedReferenceValue);
                case SerializedPropertyType.Generic:
                    return Json.String("<generic>");
                default:
                    return Json.String("<" + property.propertyType + " not readable as json>");
            }
        }

        /// <summary>
        /// Applies a map of property path to value. Reports every path individually, so a partially
        /// applied change is visible rather than silent.
        /// </summary>
        public static Json Apply(Object target, Json properties, string undoName)
        {
            if (target == null) throw new ArgumentException("No object to modify.");
            if (properties == null || !properties.IsObject)
                throw new ArgumentException("'properties' must be an object of property path to value.");

            var serialized = new SerializedObject(target);
            Json applied = Json.Array();
            var failures = new List<string>();

            BridgeEditing.RecordObject(target, undoName ?? "Bridge set properties");

            foreach (string path in properties.Keys)
            {
                SerializedProperty property = serialized.FindProperty(path);
                if (property == null)
                {
                    failures.Add(path + ": no serialised property by that path");
                    continue;
                }

                try
                {
                    Json before = property.isArray && property.propertyType != SerializedPropertyType.String
                        ? Json.Number(property.arraySize)
                        : ReadValue(property);

                    WriteValue(property, properties[path]);

                    applied.Add(Json.Object()
                        .Set("path", path)
                        .Set("type", property.propertyType.ToString())
                        .Set("before", before)
                        .Set("after", property.isArray && property.propertyType != SerializedPropertyType.String
                            ? Json.Number(property.arraySize)
                            : ReadValue(property)));
                }
                catch (Exception exception)
                {
                    failures.Add(path + ": " + exception.Message);
                }
            }

            serialized.ApplyModifiedProperties();
            BridgeEditing.SetDirty(target);
            serialized.Dispose();

            if (failures.Count > 0)
            {
                throw new BridgeCommandException(
                    "Some properties could not be set: " + string.Join("; ", failures),
                    Json.Object().Set("applied", applied).Set("failures", Json.FromStrings(failures)));
            }

            return applied;
        }

        public static void WriteValue(SerializedProperty property, Json value)
        {
            if (property.isArray && property.propertyType != SerializedPropertyType.String)
            {
                if (value.IsArray)
                {
                    property.arraySize = value.Count;
                    for (int i = 0; i < value.Count; i++)
                        WriteValue(property.GetArrayElementAtIndex(i), value[i]);
                    return;
                }

                property.arraySize = value.AsInt();
                return;
            }

            switch (property.propertyType)
            {
                case SerializedPropertyType.Integer:
                    property.longValue = value.AsLong();
                    break;
                case SerializedPropertyType.Boolean:
                    property.boolValue = value.AsBool();
                    break;
                case SerializedPropertyType.Float:
                    property.doubleValue = value.AsDouble();
                    break;
                case SerializedPropertyType.String:
                    property.stringValue = value.AsString(string.Empty);
                    break;
                case SerializedPropertyType.Color:
                    property.colorValue = (Color)BridgeValues.FromJson(value, typeof(Color));
                    break;
                case SerializedPropertyType.ObjectReference:
                    property.objectReferenceValue = BridgeObjects.ResolveObjectReference(value, ResolvedType(property));
                    if (property.objectReferenceValue == null && !value.IsNull)
                        throw new ArgumentException("could not resolve an object from " + value.ToJson());
                    break;
                case SerializedPropertyType.LayerMask:
                    property.intValue = value.Has("value") ? value["value"].AsInt() : value.AsInt();
                    break;
                case SerializedPropertyType.Enum:
                    WriteEnum(property, value);
                    break;
                case SerializedPropertyType.Vector2:
                    property.vector2Value = (Vector2)BridgeValues.FromJson(value, typeof(Vector2));
                    break;
                case SerializedPropertyType.Vector3:
                    property.vector3Value = (Vector3)BridgeValues.FromJson(value, typeof(Vector3));
                    break;
                case SerializedPropertyType.Vector4:
                    property.vector4Value = (Vector4)BridgeValues.FromJson(value, typeof(Vector4));
                    break;
                case SerializedPropertyType.Vector2Int:
                    property.vector2IntValue = (Vector2Int)BridgeValues.FromJson(value, typeof(Vector2Int));
                    break;
                case SerializedPropertyType.Vector3Int:
                    property.vector3IntValue = (Vector3Int)BridgeValues.FromJson(value, typeof(Vector3Int));
                    break;
                case SerializedPropertyType.Rect:
                    property.rectValue = (Rect)BridgeValues.FromJson(value, typeof(Rect));
                    break;
                case SerializedPropertyType.Bounds:
                    property.boundsValue = (Bounds)BridgeValues.FromJson(value, typeof(Bounds));
                    break;
                case SerializedPropertyType.Quaternion:
                    property.quaternionValue = (Quaternion)BridgeValues.FromJson(value, typeof(Quaternion));
                    break;
                case SerializedPropertyType.Character:
                {
                    string text = value.AsString(string.Empty);
                    property.intValue = text.Length > 0 ? text[0] : value.AsInt();
                    break;
                }
                case SerializedPropertyType.ArraySize:
                    property.intValue = value.AsInt();
                    break;
                case SerializedPropertyType.ExposedReference:
                    property.exposedReferenceValue = BridgeObjects.ResolveObjectReference(value, typeof(Object));
                    break;
                default:
                    throw new NotSupportedException(property.propertyType +
                                                    " cannot be set through the bridge. Use script.eval for it.");
            }
        }

        private static void WriteEnum(SerializedProperty property, Json value)
        {
            if (value.IsString)
            {
                string wanted = value.AsString();
                string[] names = property.enumNames;
                for (int i = 0; i < names.Length; i++)
                {
                    if (!string.Equals(names[i], wanted, StringComparison.OrdinalIgnoreCase)) continue;
                    property.enumValueIndex = i;
                    return;
                }

                throw new ArgumentException("'" + wanted + "' is not one of: " + string.Join(", ", names));
            }

            if (value.IsObject && value.Has("name"))
            {
                WriteEnum(property, value["name"]);
                return;
            }

            // Numbers go in as the underlying value, which is what flag enums need.
            property.intValue = value.Has("value") ? value["value"].AsInt() : value.AsInt();
        }

        /// <summary>
        /// The type an object reference field accepts, read from the property's type string. Unity reports
        /// it as "PPtr&lt;$Rigidbody&gt;", and knowing it lets a client pass a plain name instead of a path.
        /// </summary>
        private static Type ResolvedType(SerializedProperty property)
        {
            string type = property.type;
            if (string.IsNullOrEmpty(type)) return typeof(Object);

            int start = type.IndexOf('$');
            int end = type.LastIndexOf('>');
            if (start < 0 || end <= start) return typeof(Object);

            string name = type.Substring(start + 1, end - start - 1);
            return BridgeObjects.ResolveType(name) ?? typeof(Object);
        }
    }
}
