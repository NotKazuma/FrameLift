using System.Text;
using System.Text.Json;

namespace FrameLift.Core;

/// <param name="Path">Slash-separated property path from the root object, e.g. <c>graphics/motionBlur</c>. Arrays are not addressed.</param>
/// <param name="Value">The new value as raw JSON text: <c>false</c>, <c>0</c> or <c>"Low"</c> (with its quotes).</param>
public sealed record JsonSetting(string File, string Path, string Value);

/// <param name="Path">Full registry path, always under HKCU, e.g. <c>HKCU\Software\Studio\Game</c>.</param>
/// <param name="Value">DWORD value as text.</param>
public sealed record RegSetting(string Path, string Name, string Value);

/// <summary>
/// Edits values in a game's JSON settings by replacing just the value's own bytes, so comments, indentation, key order and
/// line endings stay exactly as the game wrote them.
/// </summary>
public static class JsonConfig
{
    internal static readonly JsonReaderOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Throws <see cref="InvalidDataException"/> if a path does not exist: we never invent properties in a game's file.</summary>
    public static string Edit(string text, IEnumerable<JsonSetting> settings)
    {
        var wanted = settings.ToDictionary(s => s.Path, s => s.Value, StringComparer.Ordinal);
        var bytes = new UTF8Encoding(false).GetBytes(text);
        var edits = new List<(int Start, int Length, string Text)>();

        foreach (var (path, start, length) in Scalars(bytes))
            if (wanted.TryGetValue(path, out var v)) { edits.Add((start, length, v)); wanted.Remove(path); }
        if (wanted.Count > 0) throw new InvalidDataException($"Property '{wanted.Keys.First()}' not found");

        var sb = new List<byte>(bytes);
        foreach (var e in edits.OrderByDescending(e => e.Start))
        {
            sb.RemoveRange(e.Start, e.Length);
            sb.InsertRange(e.Start, Encoding.UTF8.GetBytes(e.Text));
        }
        return new UTF8Encoding(false).GetString(sb.ToArray());
    }

    /// <summary>The raw JSON text of the value at a path, or null.</summary>
    public static string? Get(string text, string path)
    {
        var bytes = new UTF8Encoding(false).GetBytes(text);
        foreach (var (p, start, length) in Scalars(bytes))
            if (p == path) return Encoding.UTF8.GetString(bytes, start, length);
        return null;
    }

    /// <summary>Every string, number, true and false value that is a property of an object (not inside an array), with its byte range.</summary>
    private static List<(string Path, int Start, int Length)> Scalars(byte[] bytes)
    {
        var found = new List<(string, int, int)>();
        var reader = new Utf8JsonReader(bytes, Lenient);
        var stack = new List<string>();
        string? pending = null;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    pending = reader.GetString();
                    break;
                case JsonTokenType.StartObject:
                    // The root object has no name and adds no path segment; every other object is a named property (arrays are skipped whole).
                    if (pending is not null) stack.Add(pending);
                    pending = null;
                    break;
                case JsonTokenType.EndObject:
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    break;
                case JsonTokenType.StartArray:
                    reader.Skip();
                    pending = null;
                    break;
                case JsonTokenType.String:
                case JsonTokenType.Number:
                case JsonTokenType.True:
                case JsonTokenType.False:
                    if (pending is not null)
                    {
                        int start = (int)reader.TokenStartIndex;
                        int len = reader.TokenType == JsonTokenType.String ? reader.ValueSpan.Length + 2 : reader.ValueSpan.Length;
                        found.Add((string.Join("/", stack.Append(pending)), start, len));
                    }
                    pending = null;
                    break;
                default:
                    pending = null;
                    break;
            }
        }
        return found;
    }
}
