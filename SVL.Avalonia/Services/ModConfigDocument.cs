using System.Text;
using System.Text.Json;

namespace SVL.Avalonia.Services;

// Token offsets, not a reserialized JSON object, allow mods to keep comments,
// indentation, unknown fields, the UTF-8 BOM and untouched number spellings.
internal sealed class ModConfigDocument
{
    internal const int MaxBytes = 1024 * 1024;
    internal sealed record Field(string Label, JsonTokenType Kind, string Value, int Start, int End)
    {
        public bool TopLevel { get; init; }
        public string[] Choices { get; init; } = [];
        public bool Boolean => Kind is JsonTokenType.True or JsonTokenType.False;
        public bool Integer => Kind == JsonTokenType.Number && Value.IndexOfAny(['.', 'e', 'E']) < 0;
        public bool Color => Choices.Length == 0 && Kind == JsonTokenType.String && IsColor(Value);
        private static bool IsColor(string value) => value.Length is 7 or 9 && value[0] == '#' &&
            value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

        internal byte[] Encode(string value)
        {
            if (Kind == JsonTokenType.String)
            {
                if (Choices.Length > 0 && !Choices.Contains(value))
                    throw new InvalidDataException("请从列表中选择一个选项。");
                if (Color && (!IsColor(value) || value.Length != Value.Length))
                    throw new InvalidDataException($"请填写 # 加 {Value.Length - 1} 位十六进制颜色值。");
                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream)) writer.WriteStringValue(value);
                return stream.ToArray();
            }
            if (Boolean)
            {
                if (value is not ("true" or "false")) throw new InvalidDataException("请使用开关修改布尔值。");
                return Encoding.UTF8.GetBytes(value);
            }
            if (value.Length is > 0 and <= 128 && value == value.Trim() &&
                (!Integer || value.IndexOfAny(['.', 'e', 'E']) < 0))
            {
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(value);
                    var reader = new Utf8JsonReader(bytes);
                    if (reader.Read() && reader.TokenType == JsonTokenType.Number &&
                        reader.TryGetDouble(out double n) && double.IsFinite(n) && !reader.Read())
                        return bytes;
                }
                catch (JsonException) { }
            }
            throw new InvalidDataException(Integer ? "请输入有效整数。" : "请输入有效数字，小数点使用英文句点。");
        }
    }

    private readonly byte[] _original;
    private readonly List<Field> _fields = [];
    internal IReadOnlyList<Field> Fields => _fields;
    internal int Hidden { get; private set; }

    internal ModConfigDocument(byte[] original)
    {
        if (original.Length is 0 or > MaxBytes) throw new InvalidDataException("仅支持非空且不超过 1 MiB 的配置文件。");
        _original = original;
        int offset = original.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        var reader = new Utf8JsonReader(original.AsSpan(offset), new JsonReaderOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32
        });
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException("配置文件最外层必须是 JSON 对象。");
            Visit(ref reader, "", offset);
            if (reader.Read()) throw new InvalidDataException("配置文件包含多余内容。");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("无法解析配置，请检查 JSON 格式和 UTF-8 编码。");
        }
    }

    private void Visit(ref Utf8JsonReader reader, string path, int offset)
    {
        if (path.Length > 1024 || _fields.Count >= 4096)
            throw new InvalidDataException("配置结构过大，无法安全编辑。");
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    string key = reader.GetString()!;
                    if (!seen.Add(key)) throw new InvalidDataException("配置中有重复的键，请先手动核对。");
                    if (!reader.Read()) throw new InvalidDataException("配置字段缺少值。");
                    var normalized = key.Replace("_", "").Replace("-", "").Replace(" ", "").ToLowerInvariant();
                    if (normalized.Contains("password") || normalized.Contains("token") || normalized.Contains("apikey") ||
                        normalized.Contains("secret") || normalized.Contains("credential") || normalized.Contains("密码"))
                    {
                        Hidden++;
                        reader.Skip();
                        continue;
                    }
                    Visit(ref reader, path.Length == 0 ? key : $"{path} › {key}", offset);
                }
                break;
            case JsonTokenType.StartArray:
                int index = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    Visit(ref reader, $"{path}[{index++}]", offset);
                break;
            case JsonTokenType.Null:
                Hidden++;
                break;
            default:
                var value = reader.TokenType == JsonTokenType.String ? reader.GetString()! : Encoding.UTF8.GetString(reader.ValueSpan);
                if (value.Length > 8192 || value.IndexOfAny(['\r', '\n', '\0']) >= 0)
                {
                    Hidden++;
                    break;
                }
                _fields.Add(new(path, reader.TokenType, value,
                    checked(offset + (int)reader.TokenStartIndex), checked(offset + (int)reader.BytesConsumed)) { TopLevel = reader.CurrentDepth == 1 });
                break;
        }
    }

    // Only explicit single-choice schemas are safe to turn into a drop-down.
    // Everything else retains the original JSON type and is still editable.
    internal void UseContentPatcherSchema(byte[] content)
    {
        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(content).TrimStart('\uFEFF'),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("ConfigSchema", out var schema) || schema.ValueKind != JsonValueKind.Object) return;
        var properties = schema.EnumerateObject().ToLookup(p => p.Name, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _fields.Count; i++)
        {
            var field = _fields[i];
            if (!field.TopLevel || field.Kind != JsonTokenType.String || properties[field.Label].Count() != 1) continue;
            var rule = properties[field.Label].Single().Value;
            if (rule.ValueKind != JsonValueKind.Object ||
                rule.TryGetProperty("AllowMultiple", out var multiple) && multiple.ValueKind != JsonValueKind.False ||
                rule.TryGetProperty("AllowBlank", out var blank) && blank.ValueKind != JsonValueKind.False ||
                !rule.TryGetProperty("AllowValues", out var options) || options.ValueKind != JsonValueKind.String) continue;
            var raw = options.GetString()!;
            if (raw.Length > 8192 || raw.Contains("{{", StringComparison.Ordinal)) continue;
            var choices = raw.Split(',', StringSplitOptions.TrimEntries);
            if (choices.Length is < 2 or > 128 || choices.Any(c => c.Length is 0 or > 128) ||
                !choices.Contains(field.Value) || choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Length) continue;
            _fields[i] = field with { Choices = choices };
        }
    }

    internal byte[] Render(IReadOnlyList<string> values)
    {
        if (values.Count != Fields.Count) throw new InvalidDataException("字段已变化，请重新打开。");
        using var stream = new MemoryStream();
        int cursor = 0;
        for (int i = 0; i < values.Count; ++i)
        {
            var field = Fields[i];
            if (field.Value == values[i]) continue;
            stream.Write(_original.AsSpan(cursor, field.Start - cursor));
            stream.Write(field.Encode(values[i]));
            cursor = field.End;
            if (stream.Length > MaxBytes) throw new InvalidDataException("配置超过 1 MiB。");
        }
        stream.Write(_original.AsSpan(cursor));
        var result = stream.ToArray();
        _ = new ModConfigDocument(result);
        return result;
    }
}
