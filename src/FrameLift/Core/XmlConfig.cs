using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FrameLift.Core;

/// <param name="Path">Slash-separated element path starting at the root element, e.g. <c>config/MotionBlur</c>.</param>
/// <param name="Attribute">The attribute to change, or null to change the element's text.</param>
public sealed record XmlSetting(string File, string Path, string? Attribute, string Value);

/// <summary>Edits values in a game's XML config while keeping its whitespace, declaration and encoding.</summary>
public static class XmlConfig
{
    private sealed class EncodedWriter : StringWriter
    {
        private readonly Encoding _enc;
        public EncodedWriter(Encoding enc) => _enc = enc;
        public override Encoding Encoding => _enc;
    }

    /// <summary>Throws <see cref="InvalidDataException"/> if a path does not exist: we never invent elements in a game's file.</summary>
    public static string Edit(string text, Encoding enc, IEnumerable<XmlSetting> settings)
    {
        var doc = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        foreach (var s in settings)
        {
            var el = Find(doc, s.Path);
            if (s.Attribute is null) el.Value = s.Value;
            else (el.Attribute(s.Attribute) ?? throw new InvalidDataException($"Attribute '{s.Attribute}' not found at {s.Path}")).Value = s.Value;
        }

        var sw = new EncodedWriter(enc);
        var ws = new XmlWriterSettings { OmitXmlDeclaration = doc.Declaration is null, NewLineHandling = NewLineHandling.None, Indent = false };
        using (var xw = XmlWriter.Create(sw, ws)) doc.Save(xw);
        var result = sw.ToString();
        // An XML parser reads CRLF as LF; put the file's original line endings back.
        return text.Contains("\r\n") ? result.Replace("\r\n", "\n").Replace("\n", "\r\n") : result;
    }

    public static string? Get(string text, string path, string? attribute)
    {
        var el = Find(XDocument.Parse(text, LoadOptions.PreserveWhitespace), path);
        return attribute is null ? el.Value : el.Attribute(attribute)?.Value;
    }

    private static XElement Find(XDocument doc, string path)
    {
        var parts = path.Split('/');
        var el = doc.Root;
        if (el is null || el.Name.LocalName != parts[0]) throw new InvalidDataException($"Root element '{parts[0]}' not found");
        foreach (var p in parts.Skip(1))
            el = el.Element(p) ?? throw new InvalidDataException($"Element '{p}' not found in {path}");
        return el;
    }
}
