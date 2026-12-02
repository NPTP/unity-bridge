using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NPTP.UnityBridge
{
    public enum JsonType
    {
        Null,
        Bool,
        Number,
        String,
        Array,
        Object
    }

    /// <summary>
    /// Minimal, dependency-free JSON value model, parser and writer. The bridge avoids Newtonsoft
    /// deliberately, so the package drops into any Unity project regardless of which other packages
    /// happen to pull a json library in.
    /// </summary>
    public sealed class Json : IEnumerable<Json>
    {
        private static readonly Json nullSingleton = new Json(JsonType.Null);

        public JsonType Type { get; private set; }
        public bool BoolValue { get; private set; }
        public double NumberValue { get; private set; }
        public string StringValue { get; private set; }
        public List<Json> Items { get; private set; }
        public Dictionary<string, Json> Members { get; private set; }

        private Json(JsonType type)
        {
            Type = type;
        }

        public static Json Null => nullSingleton;

        public static Json Bool(bool value)
        {
            return new Json(JsonType.Bool) { BoolValue = value };
        }

        public static Json Number(double value)
        {
            return new Json(JsonType.Number) { NumberValue = value };
        }

        public static Json String(string value)
        {
            return value == null ? nullSingleton : new Json(JsonType.String) { StringValue = value };
        }

        public static Json Array()
        {
            return new Json(JsonType.Array) { Items = new List<Json>() };
        }

        public static Json Object()
        {
            return new Json(JsonType.Object) { Members = new Dictionary<string, Json>(StringComparer.Ordinal) };
        }

        public bool IsNull => Type == JsonType.Null;
        public bool IsObject => Type == JsonType.Object;
        public bool IsArray => Type == JsonType.Array;
        public bool IsString => Type == JsonType.String;
        public bool IsNumber => Type == JsonType.Number;
        public bool IsBool => Type == JsonType.Bool;

        public int Count
        {
            get
            {
                if (Type == JsonType.Array) return Items.Count;
                if (Type == JsonType.Object) return Members.Count;
                return 0;
            }
        }

        public IEnumerable<string> Keys =>
            Type == JsonType.Object ? (IEnumerable<string>)Members.Keys : new string[0];

        /// <summary>Object member access. A missing member reads as Null instead of throwing.</summary>
        public Json this[string key]
        {
            get
            {
                if (Type != JsonType.Object) return nullSingleton;
                return Members.TryGetValue(key, out Json value) ? value : nullSingleton;
            }
            set
            {
                if (Type != JsonType.Object)
                    throw new InvalidOperationException("Cannot set a member on a json " + Type + " value.");
                Members[key] = value ?? nullSingleton;
            }
        }

        /// <summary>Array element access. An out of range index reads as Null instead of throwing.</summary>
        public Json this[int index]
        {
            get
            {
                if (Type != JsonType.Array || index < 0 || index >= Items.Count) return nullSingleton;
                return Items[index];
            }
        }

        public bool Has(string key)
        {
            return Type == JsonType.Object && Members.ContainsKey(key);
        }

        public Json Add(Json value)
        {
            if (Type != JsonType.Array)
                throw new InvalidOperationException("Cannot add an item to a json " + Type + " value.");
            Items.Add(value ?? nullSingleton);
            return this;
        }

        public Json Set(string key, Json value)
        {
            this[key] = value;
            return this;
        }

        public Json Set(string key, string value)
        {
            return Set(key, String(value));
        }

        public Json Set(string key, bool value)
        {
            return Set(key, Bool(value));
        }

        public Json Set(string key, double value)
        {
            return Set(key, Number(value));
        }

        public Json Set(string key, long value)
        {
            return Set(key, Number(value));
        }

        public Json Set(string key, int value)
        {
            return Set(key, Number(value));
        }

        public string AsString(string fallback = null)
        {
            switch (Type)
            {
                case JsonType.String: return StringValue;
                case JsonType.Number: return NumberValue.ToString("R", CultureInfo.InvariantCulture);
                case JsonType.Bool: return BoolValue ? "true" : "false";
                default: return fallback;
            }
        }

        public double AsDouble(double fallback = 0)
        {
            if (Type == JsonType.Number) return NumberValue;
            if (Type == JsonType.String &&
                double.TryParse(StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                return parsed;
            if (Type == JsonType.Bool) return BoolValue ? 1 : 0;
            return fallback;
        }

        public float AsFloat(float fallback = 0)
        {
            return (float)AsDouble(fallback);
        }

        public int AsInt(int fallback = 0)
        {
            double value = AsDouble(fallback);
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            return (int)Math.Round(value, MidpointRounding.AwayFromZero);
        }

        public long AsLong(long fallback = 0)
        {
            double value = AsDouble(fallback);
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            return (long)Math.Round(value, MidpointRounding.AwayFromZero);
        }

        public bool AsBool(bool fallback = false)
        {
            switch (Type)
            {
                case JsonType.Bool: return BoolValue;
                case JsonType.Number: return Math.Abs(NumberValue) > double.Epsilon;
                case JsonType.String:
                    if (bool.TryParse(StringValue, out bool parsed)) return parsed;
                    if (StringValue == "1") return true;
                    if (StringValue == "0") return false;
                    return fallback;
                default: return fallback;
            }
        }

        public IEnumerator<Json> GetEnumerator()
        {
            return (Type == JsonType.Array ? Items : new List<Json>()).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        public List<string> AsStringList()
        {
            var list = new List<string>();
            if (Type == JsonType.Array)
            {
                foreach (Json item in Items)
                {
                    string value = item.AsString();
                    if (value != null) list.Add(value);
                }
            }
            else if (Type == JsonType.String)
            {
                list.Add(StringValue);
            }

            return list;
        }

        public static Json FromStrings(IEnumerable<string> values)
        {
            Json array = Array();
            if (values != null)
            {
                foreach (string value in values) array.Add(String(value));
            }

            return array;
        }

        // ------------------------------------------------------------------ writing

        public override string ToString()
        {
            return ToJson(false);
        }

        public string ToJson(bool pretty = false)
        {
            var builder = new StringBuilder(256);
            Write(builder, pretty, 0);
            return builder.ToString();
        }

        private void Write(StringBuilder builder, bool pretty, int depth)
        {
            switch (Type)
            {
                case JsonType.Null:
                    builder.Append("null");
                    break;
                case JsonType.Bool:
                    builder.Append(BoolValue ? "true" : "false");
                    break;
                case JsonType.Number:
                    WriteNumber(builder, NumberValue);
                    break;
                case JsonType.String:
                    WriteString(builder, StringValue);
                    break;
                case JsonType.Array:
                    WriteArray(builder, pretty, depth);
                    break;
                case JsonType.Object:
                    WriteObject(builder, pretty, depth);
                    break;
            }
        }

        private void WriteArray(StringBuilder builder, bool pretty, int depth)
        {
            if (Items.Count == 0)
            {
                builder.Append("[]");
                return;
            }

            builder.Append('[');
            for (int i = 0; i < Items.Count; i++)
            {
                if (i > 0) builder.Append(',');
                if (pretty) Indent(builder, depth + 1);
                Items[i].Write(builder, pretty, depth + 1);
            }

            if (pretty) Indent(builder, depth);
            builder.Append(']');
        }

        private void WriteObject(StringBuilder builder, bool pretty, int depth)
        {
            if (Members.Count == 0)
            {
                builder.Append("{}");
                return;
            }

            builder.Append('{');
            bool first = true;
            foreach (KeyValuePair<string, Json> member in Members)
            {
                if (!first) builder.Append(',');
                first = false;
                if (pretty) Indent(builder, depth + 1);
                WriteString(builder, member.Key);
                builder.Append(':');
                if (pretty) builder.Append(' ');
                member.Value.Write(builder, pretty, depth + 1);
            }

            if (pretty) Indent(builder, depth);
            builder.Append('}');
        }

        private static void Indent(StringBuilder builder, int depth)
        {
            builder.Append('\n');
            builder.Append(' ', depth * 2);
        }

        private static void WriteNumber(StringBuilder builder, double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                // Not representable in json, and null keeps the document parseable.
                builder.Append("null");
                return;
            }

            if (value == Math.Floor(value) && Math.Abs(value) < 9.2233720368547758E+18)
            {
                builder.Append(((long)value).ToString(CultureInfo.InvariantCulture));
                return;
            }

            builder.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void WriteString(StringBuilder builder, string value)
        {
            if (value == null)
            {
                builder.Append("null");
                return;
            }

            builder.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    case '\b':
                        builder.Append("\\b");
                        break;
                    case '\f':
                        builder.Append("\\f");
                        break;
                    default:
                        if (c < ' ' || c == '\u2028' || c == '\u2029')
                        {
                            builder.Append("\\u");
                            builder.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(c);
                        }

                        break;
                }
            }

            builder.Append('"');
        }

        // ------------------------------------------------------------------ parsing

        public static Json Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return nullSingleton;
            int index = 0;
            Json value = ParseValue(text, ref index);
            SkipWhitespace(text, ref index);
            return value;
        }

        public static bool TryParse(string text, out Json value, out string error)
        {
            try
            {
                value = Parse(text);
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                value = nullSingleton;
                error = exception.Message;
                return false;
            }
        }

        private static Json ParseValue(string text, ref int index)
        {
            SkipWhitespace(text, ref index);
            if (index >= text.Length) throw new FormatException("Unexpected end of json input.");

            char c = text[index];
            switch (c)
            {
                case '{': return ParseObject(text, ref index);
                case '[': return ParseArray(text, ref index);
                case '"': return String(ParseString(text, ref index));
                case 't':
                    Expect(text, ref index, "true");
                    return Bool(true);
                case 'f':
                    Expect(text, ref index, "false");
                    return Bool(false);
                case 'n':
                    Expect(text, ref index, "null");
                    return nullSingleton;
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(text, ref index);
                    throw new FormatException("Unexpected character '" + c + "' at position " + index + ".");
            }
        }

        private static Json ParseObject(string text, ref int index)
        {
            Json result = Object();
            index++;
            SkipWhitespace(text, ref index);
            if (index < text.Length && text[index] == '}')
            {
                index++;
                return result;
            }

            while (true)
            {
                SkipWhitespace(text, ref index);
                if (index >= text.Length || text[index] != '"')
                    throw new FormatException("Expected a member name at position " + index + ".");
                string key = ParseString(text, ref index);
                SkipWhitespace(text, ref index);
                if (index >= text.Length || text[index] != ':')
                    throw new FormatException("Expected ':' at position " + index + ".");
                index++;
                result.Members[key] = ParseValue(text, ref index);
                SkipWhitespace(text, ref index);
                if (index >= text.Length) throw new FormatException("Unterminated json object.");
                if (text[index] == ',')
                {
                    index++;
                    continue;
                }

                if (text[index] == '}')
                {
                    index++;
                    return result;
                }

                throw new FormatException("Expected ',' or '}' at position " + index + ".");
            }
        }

        private static Json ParseArray(string text, ref int index)
        {
            Json result = Array();
            index++;
            SkipWhitespace(text, ref index);
            if (index < text.Length && text[index] == ']')
            {
                index++;
                return result;
            }

            while (true)
            {
                result.Items.Add(ParseValue(text, ref index));
                SkipWhitespace(text, ref index);
                if (index >= text.Length) throw new FormatException("Unterminated json array.");
                if (text[index] == ',')
                {
                    index++;
                    continue;
                }

                if (text[index] == ']')
                {
                    index++;
                    return result;
                }

                throw new FormatException("Expected ',' or ']' at position " + index + ".");
            }
        }

        private static string ParseString(string text, ref int index)
        {
            index++;
            var builder = new StringBuilder();
            while (true)
            {
                if (index >= text.Length) throw new FormatException("Unterminated json string.");
                char c = text[index++];
                if (c == '"') return builder.ToString();
                if (c != '\\')
                {
                    builder.Append(c);
                    continue;
                }

                if (index >= text.Length) throw new FormatException("Unterminated json escape.");
                char escape = text[index++];
                switch (escape)
                {
                    case '"':
                        builder.Append('"');
                        break;
                    case '\\':
                        builder.Append('\\');
                        break;
                    case '/':
                        builder.Append('/');
                        break;
                    case 'b':
                        builder.Append('\b');
                        break;
                    case 'f':
                        builder.Append('\f');
                        break;
                    case 'n':
                        builder.Append('\n');
                        break;
                    case 'r':
                        builder.Append('\r');
                        break;
                    case 't':
                        builder.Append('\t');
                        break;
                    case 'u':
                        if (index + 4 > text.Length) throw new FormatException("Truncated unicode json escape.");
                        builder.Append((char)int.Parse(text.Substring(index, 4), NumberStyles.HexNumber,
                            CultureInfo.InvariantCulture));
                        index += 4;
                        break;
                    default:
                        throw new FormatException("Unsupported json escape '\\" + escape + "'.");
                }
            }
        }

        private static Json ParseNumber(string text, ref int index)
        {
            int start = index;
            if (index < text.Length && (text[index] == '-' || text[index] == '+')) index++;
            while (index < text.Length)
            {
                char c = text[index];
                if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') index++;
                else break;
            }

            string slice = text.Substring(start, index - start);
            if (!double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                throw new FormatException("Invalid json number '" + slice + "'.");
            return Number(value);
        }

        private static void Expect(string text, ref int index, string literal)
        {
            if (index + literal.Length > text.Length ||
                string.CompareOrdinal(text, index, literal, 0, literal.Length) != 0)
                throw new FormatException("Expected '" + literal + "' at position " + index + ".");
            index += literal.Length;
        }

        private static void SkipWhitespace(string text, ref int index)
        {
            while (index < text.Length)
            {
                char c = text[index];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') index++;
                else break;
            }
        }
    }
}
