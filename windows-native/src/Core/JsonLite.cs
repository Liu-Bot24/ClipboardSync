using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;

namespace ClipboardSync.Core;

public enum JsonKind
{
    Null,
    Boolean,
    Number,
    String,
    Array,
    Object
}

public sealed class JsonFormatException : FormatException
{
    public JsonFormatException(string message) : base(message)
    {
    }
}

public sealed class JsonObject
{
    private readonly List<KeyValuePair<string, JsonValue>> _entries = new();
    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);

    public int Count => _entries.Count;
    public IReadOnlyList<KeyValuePair<string, JsonValue>> Entries => _entries;

    public JsonValue this[string key]
    {
        get => TryGetValue(key, out var val) ? val : JsonValue.Null;
        set => Set(key, value);
    }

    public void Set(string key, JsonValue value)
    {
        if (_index.TryGetValue(key, out int existing))
        {
            _entries[existing] = new KeyValuePair<string, JsonValue>(key, value);
        }
        else
        {
            _index[key] = _entries.Count;
            _entries.Add(new KeyValuePair<string, JsonValue>(key, value));
        }
    }

    public bool Remove(string key)
    {
        if (!_index.TryGetValue(key, out int idx))
        {
            return false;
        }
        _entries.RemoveAt(idx);
        _index.Remove(key);
        for (int i = idx; i < _entries.Count; i++)
        {
            _index[_entries[i].Key] = i;
        }
        return true;
    }

    public bool ContainsKey(string key) => _index.ContainsKey(key);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out JsonValue value)
    {
        if (_index.TryGetValue(key, out int idx))
        {
            value = _entries[idx].Value;
            return true;
        }
        value = null;
        return false;
    }

    public string? GetStringOrNull(string key) =>
        TryGetValue(key, out var val) && val.Kind == JsonKind.String ? val.AsString() : null;

    public bool? GetBoolOrNull(string key) =>
        TryGetValue(key, out var val) && val.Kind == JsonKind.Boolean ? val.AsBoolean() : null;

    public int? GetIntOrNull(string key) =>
        TryGetValue(key, out var val) && val.TryGetInt32(out int n) ? n : null;

    public long? GetLongOrNull(string key) =>
        TryGetValue(key, out var val) && val.TryGetInt64(out long n) ? n : null;

    public JsonObject? GetObjectOrNull(string key) =>
        TryGetValue(key, out var val) && val.Kind == JsonKind.Object ? val.AsObject() : null;

    public IReadOnlyList<JsonValue>? GetArrayOrNull(string key) =>
        TryGetValue(key, out var val) && val.Kind == JsonKind.Array ? val.AsArray() : null;
}

public sealed class JsonValue
{
    public static readonly JsonValue Null = new(JsonKind.Null, null);
    public static readonly JsonValue True = new(JsonKind.Boolean, true);
    public static readonly JsonValue False = new(JsonKind.Boolean, false);

    private readonly object? _value;

    private JsonValue(JsonKind kind, object? value)
    {
        Kind = kind;
        _value = value;
    }

    public JsonKind Kind { get; }

    public static JsonValue FromBool(bool value) => value ? True : False;
    public static JsonValue FromNumber(long value) => new(JsonKind.Number, value.ToString(CultureInfo.InvariantCulture));
    public static JsonValue FromNumber(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentException("JSON numbers cannot be NaN or Infinity.", nameof(value));
        }
        return new JsonValue(JsonKind.Number, value.ToString("R", CultureInfo.InvariantCulture));
    }

    internal static JsonValue FromRawNumber(string raw) => new(JsonKind.Number, raw);
    public static JsonValue FromString(string? value) => value == null ? Null : new JsonValue(JsonKind.String, value);
    public static JsonValue FromArray(List<JsonValue> items) => new(JsonKind.Array, items);
    public static JsonValue FromObject(JsonObject obj) => new(JsonKind.Object, obj);

    public bool AsBoolean() => Kind == JsonKind.Boolean && (bool)_value!;
    public string AsString() => Kind == JsonKind.String ? (string)_value! : throw new InvalidOperationException("Not a JSON string.");
    public string RawNumber() => Kind == JsonKind.Number ? (string)_value! : throw new InvalidOperationException("Not a JSON number.");
    public IReadOnlyList<JsonValue> AsArray() => Kind == JsonKind.Array ? (List<JsonValue>)_value! : throw new InvalidOperationException("Not a JSON array.");
    public JsonObject AsObject() => Kind == JsonKind.Object ? (JsonObject)_value! : throw new InvalidOperationException("Not a JSON object.");

    public bool TryGetInt32(out int result)
    {
        if (Kind == JsonKind.Number)
        {
            var raw = (string)_value!;
            if (int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result))
            {
                return true;
            }
        }
        result = 0;
        return false;
    }

    public bool TryGetInt64(out long result)
    {
        if (Kind == JsonKind.Number)
        {
            var raw = (string)_value!;
            if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result))
            {
                return true;
            }
        }
        result = 0;
        return false;
    }
}

public static class JsonLite
{
    private static readonly char[] HexDigits = "0123456789abcdef".ToCharArray();
    private static readonly UTF8Encoding Utf8StrictRead = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding Utf8Write = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static JsonValue Parse(string json)
    {
        if (json == null)
        {
            throw new JsonFormatException("JSON input is null.");
        }
        var parser = new Parser(json);
        var value = parser.ParseRoot();
        return value;
    }

    public static JsonValue ParseUtf8(byte[] utf8Bytes, int offset, int count)
    {
        string text;
        try
        {
            text = Utf8StrictRead.GetString(utf8Bytes, offset, count);
        }
        catch (DecoderFallbackException ex)
        {
            throw new JsonFormatException("Invalid UTF-8 sequence in JSON: " + ex.Message);
        }
        return Parse(text);
    }

    public static JsonObject ParseObject(string json)
    {
        var val = Parse(json);
        if (val.Kind != JsonKind.Object)
        {
            throw new JsonFormatException("Expected a JSON object at root.");
        }
        return val.AsObject();
    }

    public static string Serialize(JsonValue value, bool indented = false)
    {
        var sb = new StringBuilder(256);
        WriteValue(sb, value, indented, 0);
        return sb.ToString();
    }

    public static string SerializeObject(JsonObject obj, bool indented = false) =>
        Serialize(JsonValue.FromObject(obj), indented);

    public static byte[] SerializeToUtf8Bytes(JsonValue value) =>
        Utf8Write.GetBytes(Serialize(value, indented: false));

    public static void AppendEscapedString(StringBuilder sb, string value)
    {
        sb.Append('"');
        int start = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c >= ' ' && c != '"' && c != '\\' && !char.IsSurrogate(c)) continue;
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
                continue;
            }
            sb.Append(value, start, i - start);
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: AppendUnicodeEscape(sb, c); break;
            }
            start = i + 1;
        }
        sb.Append(value, start, value.Length - start);
        sb.Append('"');
    }

    private static void AppendUnicodeEscape(StringBuilder sb, char c)
    {
        int v = c;
        sb.Append("\\u");
        sb.Append(HexDigits[(v >> 12) & 0xF]);
        sb.Append(HexDigits[(v >> 8) & 0xF]);
        sb.Append(HexDigits[(v >> 4) & 0xF]);
        sb.Append(HexDigits[v & 0xF]);
    }

    private static void WriteValue(StringBuilder sb, JsonValue value, bool indented, int depth)
    {
        switch (value.Kind)
        {
            case JsonKind.Null:
                sb.Append("null");
                break;
            case JsonKind.Boolean:
                sb.Append(value.AsBoolean() ? "true" : "false");
                break;
            case JsonKind.Number:
                sb.Append(value.RawNumber());
                break;
            case JsonKind.String:
                AppendEscapedString(sb, value.AsString());
                break;
            case JsonKind.Array:
                WriteArray(sb, value.AsArray(), indented, depth);
                break;
            case JsonKind.Object:
                WriteObject(sb, value.AsObject(), indented, depth);
                break;
        }
    }

    private static void WriteArray(StringBuilder sb, IReadOnlyList<JsonValue> items, bool indented, int depth)
    {
        if (items.Count == 0)
        {
            sb.Append("[]");
            return;
        }
        sb.Append('[');
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            if (indented)
            {
                sb.Append('\n');
                AppendIndent(sb, depth + 1);
            }
            WriteValue(sb, items[i], indented, depth + 1);
        }
        if (indented)
        {
            sb.Append('\n');
            AppendIndent(sb, depth);
        }
        sb.Append(']');
    }

    private static void WriteObject(StringBuilder sb, JsonObject obj, bool indented, int depth)
    {
        var entries = obj.Entries;
        if (entries.Count == 0)
        {
            sb.Append("{}");
            return;
        }
        sb.Append('{');
        for (int i = 0; i < entries.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            if (indented)
            {
                sb.Append('\n');
                AppendIndent(sb, depth + 1);
            }
            AppendEscapedString(sb, entries[i].Key);
            sb.Append(indented ? ": " : ":");
            WriteValue(sb, entries[i].Value, indented, depth + 1);
        }
        if (indented)
        {
            sb.Append('\n');
            AppendIndent(sb, depth);
        }
        sb.Append('}');
    }

    private static void AppendIndent(StringBuilder sb, int depth)
    {
        sb.Append(' ', depth * 2);
    }

    // Structural JSON tokens are ASCII. Decode only a completed literal, so a large history
    // response never also needs one UTF-16 string containing every event.
    internal static JsonObject ParseObjectUtf8(ArraySegment<byte> bytes)
    {
        Utf8StrictRead.GetCharCount(bytes.Array!, bytes.Offset, bytes.Count);
        try
        {
            var parser = new Parser(new JsonInput(bytes));
            var value = parser.ParseRoot();
            if (value.Kind != JsonKind.Object) throw new JsonFormatException("Expected a JSON object at root.");
            return value.AsObject();
        }
        catch (JsonFormatException)
        {
            // Preserve the string parser's UTF-16 offset and offending character on malformed input.
            return ParseObject(Utf8StrictRead.GetString(bytes.Array!, bytes.Offset, bytes.Count));
        }
    }

    private readonly struct JsonInput
    {
        private readonly string? _text;
        private readonly ArraySegment<byte> _bytes;
        public readonly int Length;

        public JsonInput(string text) { _text = text; _bytes = default; Length = text.Length; }
        public JsonInput(ArraySegment<byte> bytes) { _text = null; _bytes = bytes; Length = bytes.Count; }

        public char this[int i] => _text != null ? _text[i] : (char)_bytes.Array![_bytes.Offset + i];
        public string Substring(int i, int count) => _text != null
            ? _text.Substring(i, count) : Utf8StrictRead.GetString(_bytes.Array!, _bytes.Offset + i, count);

        public bool Matches(int i, string literal)
        {
            if (Length - i < literal.Length) return false;
            for (int j = 0; j < literal.Length; j++) if (this[i + j] != literal[j]) return false;
            return true;
        }
    }

    private struct Parser
    {
        private readonly JsonInput _s;
        private int _pos;
        private int _depth;
        private const int MaxDepth = 128;

        public Parser(string s) : this(new JsonInput(s)) { }

        public Parser(JsonInput s)
        {
            _s = s;
            _pos = 0;
            _depth = 0;
        }

        public JsonValue ParseRoot()
        {
            SkipWhitespace();
            var value = ParseValue();
            SkipWhitespace();
            if (_pos != _s.Length)
            {
                throw Error("Unexpected trailing characters in JSON.");
            }
            return value;
        }

        private JsonValue ParseValue()
        {
            if (_pos >= _s.Length)
            {
                throw Error("Unexpected end of JSON input.");
            }
            char c = _s[_pos];
            switch (c)
            {
                case '"':
                    return JsonValue.FromString(ParseString());
                case '{':
                    return JsonValue.FromObject(ParseObject());
                case '[':
                    return JsonValue.FromArray(ParseArray());
                case 't':
                    ExpectLiteral("true");
                    return JsonValue.True;
                case 'f':
                    ExpectLiteral("false");
                    return JsonValue.False;
                case 'n':
                    ExpectLiteral("null");
                    return JsonValue.Null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9'))
                    {
                        return JsonValue.FromRawNumber(ParseNumber());
                    }
                    throw Error($"Unexpected character '{c}'.");
            }
        }

        private JsonObject ParseObject()
        {
            if (++_depth > MaxDepth)
            {
                throw Error("JSON maximum nesting depth exceeded.");
            }
            _pos++; // '{'
            SkipWhitespace();
            var obj = new JsonObject();
            if (_pos < _s.Length && _s[_pos] == '}')
            {
                _pos++;
                _depth--;
                return obj;
            }
            while (true)
            {
                SkipWhitespace();
                if (_pos >= _s.Length || _s[_pos] != '"')
                {
                    throw Error("Expected string property name in JSON object.");
                }
                string key = ParseString();
                SkipWhitespace();
                if (_pos >= _s.Length || _s[_pos] != ':')
                {
                    throw Error("Expected ':' after property name.");
                }
                _pos++;
                SkipWhitespace();
                var value = ParseValue();
                obj.Set(key, value);
                SkipWhitespace();
                if (_pos >= _s.Length)
                {
                    throw Error("Unterminated JSON object.");
                }
                if (_s[_pos] == '}')
                {
                    _pos++;
                    _depth--;
                    return obj;
                }
                if (_s[_pos] != ',')
                {
                    throw Error("Expected ',' or '}' in JSON object.");
                }
                _pos++;
            }
        }

        private List<JsonValue> ParseArray()
        {
            if (++_depth > MaxDepth)
            {
                throw Error("JSON maximum nesting depth exceeded.");
            }
            _pos++; // '['
            SkipWhitespace();
            var list = new List<JsonValue>();
            if (_pos < _s.Length && _s[_pos] == ']')
            {
                _pos++;
                _depth--;
                return list;
            }
            while (true)
            {
                SkipWhitespace();
                list.Add(ParseValue());
                SkipWhitespace();
                if (_pos >= _s.Length)
                {
                    throw Error("Unterminated JSON array.");
                }
                if (_s[_pos] == ']')
                {
                    _pos++;
                    _depth--;
                    return list;
                }
                if (_s[_pos] != ',')
                {
                    throw Error("Expected ',' or ']' in JSON array.");
                }
                _pos++;
            }
        }

        private string ParseString()
        {
            _pos++; // '"'
            int start = _pos;
            StringBuilder? sb = null;
            while (_pos < _s.Length)
            {
                char c = _s[_pos];
                if (c == '"')
                {
                    string tail = _s.Substring(start, _pos - start);
                    _pos++;
                    return sb == null ? tail : sb.Append(tail).ToString();
                }
                if (c < (char)0x20)
                {
                    throw Error("Unescaped control character in JSON string.");
                }
                if (c == '\\')
                {
                    sb ??= new StringBuilder();
                    if (_pos > start) sb.Append(_s.Substring(start, _pos - start));
                    _pos++;
                    if (_pos >= _s.Length)
                    {
                        throw Error("Unterminated escape sequence.");
                    }
                    char esc = _s[_pos++];
                    switch (esc)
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
                            sb.Append(ParseHexChar());
                            break;
                        default:
                            throw Error($"Invalid JSON escape character '\\{esc}'.");
                    }
                    start = _pos;
                    continue;
                }
                _pos++;
            }
            throw Error("Unterminated JSON string.");
        }

        private char ParseHexChar()
        {
            if (_pos + 4 > _s.Length)
            {
                throw Error("Incomplete \\uXXXX escape sequence.");
            }
            int code = 0;
            for (int i = 0; i < 4; i++)
            {
                char h = _s[_pos++];
                int digit = h switch
                {
                    >= '0' and <= '9' => h - '0',
                    >= 'a' and <= 'f' => h - 'a' + 10,
                    >= 'A' and <= 'F' => h - 'A' + 10,
                    _ => -1
                };
                if (digit < 0)
                {
                    throw Error("Invalid hex digit in \\uXXXX escape.");
                }
                code = (code << 4) | digit;
            }
            return (char)code;
        }

        private string ParseNumber()
        {
            int start = _pos;
            if (_s[_pos] == '-')
            {
                _pos++;
                if (_pos >= _s.Length || _s[_pos] < '0' || _s[_pos] > '9')
                {
                    throw Error("Invalid JSON number.");
                }
            }
            if (_s[_pos] == '0')
            {
                _pos++;
                if (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9')
                {
                    throw Error("Leading zeros are not permitted in JSON numbers.");
                }
            }
            else
            {
                while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9')
                {
                    _pos++;
                }
            }
            if (_pos < _s.Length && _s[_pos] == '.')
            {
                _pos++;
                if (_pos >= _s.Length || _s[_pos] < '0' || _s[_pos] > '9')
                {
                    throw Error("Invalid fraction in JSON number.");
                }
                while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9')
                {
                    _pos++;
                }
            }
            if (_pos < _s.Length && (_s[_pos] == 'e' || _s[_pos] == 'E'))
            {
                _pos++;
                if (_pos < _s.Length && (_s[_pos] == '+' || _s[_pos] == '-'))
                {
                    _pos++;
                }
                if (_pos >= _s.Length || _s[_pos] < '0' || _s[_pos] > '9')
                {
                    throw Error("Invalid exponent in JSON number.");
                }
                while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9')
                {
                    _pos++;
                }
            }
            return _s.Substring(start, _pos - start);
        }

        private void ExpectLiteral(string literal)
        {
            if (!_s.Matches(_pos, literal))
            {
                throw Error($"Expected JSON literal '{literal}'.");
            }
            _pos += literal.Length;
        }

        private void SkipWhitespace()
        {
            while (_pos < _s.Length)
            {
                char c = _s[_pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                {
                    _pos++;
                }
                else
                {
                    break;
                }
            }
        }

        private JsonFormatException Error(string message) =>
            new($"{message} (at offset {_pos})");
    }
}
