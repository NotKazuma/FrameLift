using System.Text;

namespace FrameLift.Core;

/// <summary>
/// Line-based INI editor that changes only the keys asked for and leaves every other byte alone
/// (comments, ordering, spacing, line endings). Games are picky about their config files.
/// </summary>
public static class IniFile
{
    public static string Set(string text, string section, string key, string value)
    {
        var nl = text.Contains("\r\n") || text.Length == 0 ? "\r\n" : "\n";
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();
        int secStart = -1, secEnd = lines.Count;

        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (t.Length > 1 && t[0] == '[' && t[^1] == ']')
            {
                if (secStart >= 0) { secEnd = i; break; }
                if (string.Equals(t[1..^1].Trim(), section, StringComparison.OrdinalIgnoreCase)) secStart = i;
            }
        }

        if (secStart < 0)
        {
            if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            lines.Add("[" + section + "]");
            lines.Add(key + "=" + value);
            lines.Add("");
            return string.Join(nl, lines);
        }

        int lastKeyLine = secStart;
        for (int i = secStart + 1; i < secEnd; i++)
        {
            var t = lines[i].TrimStart();
            if (t.Length == 0 || t[0] is ';' or '#') continue;
            lastKeyLine = i;
            int eq = t.IndexOf('=');
            if (eq > 0 && string.Equals(t[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                int indent = lines[i].Length - t.Length;
                lines[i] = lines[i][..indent] + lines[i].Substring(indent, eq).TrimEnd() + "=" + value;
                return string.Join(nl, lines);
            }
        }
        lines.Insert(lastKeyLine + 1, key + "=" + value);
        return string.Join(nl, lines);
    }

    public static string? Get(string text, string section, string key)
    {
        bool inSection = false;
        foreach (var raw in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            var t = raw.Trim();
            if (t.Length > 1 && t[0] == '[' && t[^1] == ']') { inSection = string.Equals(t[1..^1].Trim(), section, StringComparison.OrdinalIgnoreCase); continue; }
            if (!inSection || t.Length == 0 || t[0] is ';' or '#') continue;
            int eq = t.IndexOf('=');
            if (eq > 0 && string.Equals(t[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase)) return t[(eq + 1)..].Trim();
        }
        return null;
    }

    /// <summary>Reads a game file keeping its encoding (UTF-8 with or without BOM, UTF-16), so it can be written back the same way.</summary>
    public static (string text, Encoding enc) Read(string path)
    {
        var bytes = File.ReadAllBytes(path);

        // Some games (Elden Ring's GraphicsConfig.xml) write UTF-16 with no byte order mark. UTF-8 text never
        // has a zero byte next to a letter, so a zero in the second or first byte of a pair gives it away.
        Encoding? bomless = null;
        if (bytes.Length >= 2 && !(bytes[0] == 0xFF && bytes[1] == 0xFE) && !(bytes[0] == 0xFE && bytes[1] == 0xFF))
        {
            if (bytes[0] != 0 && bytes[1] == 0) bomless = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
            else if (bytes[0] == 0 && bytes[1] != 0) bomless = new UnicodeEncoding(bigEndian: true, byteOrderMark: false);
        }
        if (bomless is not null) return (bomless.GetString(bytes), bomless);

        using var sr = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        var text = sr.ReadToEnd();
        return (text, sr.CurrentEncoding);
    }
}
