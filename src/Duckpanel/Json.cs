using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace Duckpanel;

internal readonly struct JsonValue
{
    internal readonly object? Data;
    internal JsonValue(object? data) => Data = data;
    internal string GetRawText() => Json.Write(Data);
}

internal static class Json
{
    [ThreadStatic] internal static bool MissingGetters;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static string Write(object? value)
    {
        var output = new StringBuilder();
        Append(output, value, 0);
        return output.ToString();
    }

    private static void Quote(StringBuilder output, string text)
    {
        output.Append('"');
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '"': case '\\': output.Append('\\').Append(c); break;
                case '\n': output.Append("\\n"); break;
                case '\r': output.Append("\\r"); break;
                case '\t': output.Append("\\t"); break;
                case '\b': output.Append("\\b"); break;
                case '\f': output.Append("\\f"); break;
                default:
                    if (char.IsSurrogatePair(text, i))
                    {
                        Escape(output, c);
                        Escape(output, text[++i]);
                    }
                    else if (char.IsSurrogate(c)) output.Append('\ufffd');
                    else if (c != ' ' && char.GetUnicodeCategory(c) is UnicodeCategory.Control or
                        UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or
                        UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
                        Escape(output, c);
                    else output.Append(c);
                    break;
            }
        }
        output.Append('"');
    }

    private static void Escape(StringBuilder output, char c) =>
        output.Append("\\u").Append(((int)c).ToString("X4", Invariant));

    private static void Append(StringBuilder output, object? value, int depth)
    {
        if (depth > 64) throw new ArgumentException("JSON nesting limit exceeded");
        if (value is JsonValue snapshot) value = snapshot.Data;
        switch (value)
        {
            case null: output.Append("null"); return;
            case string s: Quote(output, s); return;
            case bool b: output.Append(b ? "true" : "false"); return;
            case double d when double.IsFinite(d): output.Append(d.ToString("R", Invariant)); return;
            case float f when float.IsFinite(f): output.Append(f.ToString("R", Invariant)); return;
            case double or float: throw new ArgumentException("Non-finite number");
            case byte or sbyte or short or ushort or int or uint or long or ulong or decimal:
                output.Append(Convert.ToString(value, Invariant)); return;
            case Guid or char: Quote(output, value.ToString()!); return;
            case DateTime or DateTimeOffset: Quote(output, ((IFormattable)value).ToString("O", Invariant)); return;
        }

        bool first = true;
        void Field(string key, object? item)
        {
            if (!first) output.Append(',');
            first = false;
            Quote(output, key);
            output.Append(':');
            Append(output, item, depth + 1);
        }

        if (value is IDictionary map)
        {
            output.Append('{');
            foreach (DictionaryEntry entry in map) Field((string)entry.Key, entry.Value);
            output.Append('}');
        }
        else if (value is IEnumerable items)
        {
            output.Append('[');
            foreach (var item in items)
            {
                if (!first) output.Append(',');
                first = false;
                Append(output, item, depth + 1);
            }
            output.Append(']');
        }
        else
        {
            var type = value.GetType();
            // Accept boxed DOM values from callers without linking their JSON library.
            if (type.FullName == "System.Text.Json.JsonElement")
            {
                var raw = (string)type.GetMethod("GetRawText", Type.EmptyTypes)!.Invoke(value, null)!;
                Append(output, Read(raw), depth);
                return;
            }
            output.Append('{');
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                if (property.GetMethod?.IsPublic == true && property.GetIndexParameters().Length == 0)
                    Field(property.Name, property.GetValue(value));
            if (first && type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length > 0)
                MissingGetters = true;
            output.Append('}');
        }
    }

    internal static object? Read(string input) => new Reader(input).Parse();

    private sealed class Reader
    {
        private readonly string text;
        private int at;
        internal Reader(string text) => this.text = text;
        private char Current => at < text.Length ? text[at] : '\0';
        private void Space() { while (Current is ' ' or '\t' or '\n' or '\r') at++; }
        private bool Take(char c)
        {
            if (Current != c) return false;
            at++;
            return true;
        }
        private void Require(char c)
        {
            if (!Take(c)) throw new FormatException();
        }

        internal object? Parse()
        {
            var result = Value(0);
            Space();
            if (at != text.Length) throw new FormatException();
            return result;
        }

        private object? Value(int depth)
        {
            if (depth > 64) throw new FormatException();
            Space();
            if (Take('{'))
            {
                var map = new Dictionary<string, object?>();
                Space();
                if (Take('}')) return map;
                do
                {
                    Space();
                    string key = String();
                    Space();
                    Require(':');
                    map[key] = Value(depth + 1);
                    Space();
                } while (Take(','));
                Require('}');
                return map;
            }
            if (Take('['))
            {
                var list = new List<object?>();
                Space();
                if (Take(']')) return list;
                do
                {
                    list.Add(Value(depth + 1));
                    Space();
                } while (Take(','));
                Require(']');
                return list;
            }
            if (Current == '"') return String();
            if (Current is 't' or 'f' or 'n')
            {
                var literal = Current == 't' ? "true" : Current == 'f' ? "false" : "null";
                foreach (char c in literal) Require(c);
                return literal == "null" ? null : literal == "true";
            }
            int start = at;
            Take('-');
            if (!Take('0')) Digits();
            if (Take('.')) Digits();
            if (Take('e') || Take('E'))
            {
                if (!Take('+')) Take('-');
                Digits();
            }
            var token = text.Substring(start, at - start);
            if (long.TryParse(token, NumberStyles.Integer, Invariant, out long integer) && token != "-0") return integer;
            if (double.TryParse(token, NumberStyles.Float, Invariant, out double number) && double.IsFinite(number)) return number;
            throw new FormatException();
        }

        private void Digits()
        {
            int start = at;
            while (Current is >= '0' and <= '9') at++;
            if (at == start) throw new FormatException();
        }

        private string String()
        {
            Require('"');
            var result = new StringBuilder();
            while (!Take('"'))
            {
                if (Current < ' ') throw new FormatException();
                if (!Take('\\')) result.Append(text[at++]);
                else if (Take('u'))
                {
                    int value = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        int digit = Current switch
                        {
                            >= '0' and <= '9' => Current - '0',
                            >= 'a' and <= 'f' => Current - 'a' + 10,
                            >= 'A' and <= 'F' => Current - 'A' + 10,
                            _ => throw new FormatException()
                        };
                        value = value * 16 + digit;
                        at++;
                    }
                    result.Append((char)value);
                }
                else
                {
                    const string escapes = "\"\\/bfnrt";
                    int index = escapes.IndexOf(Current);
                    if (index < 0) throw new FormatException();
                    result.Append("\"\\/\b\f\n\r\t"[index]);
                    at++;
                }
            }
            return result.ToString();
        }
    }
}
