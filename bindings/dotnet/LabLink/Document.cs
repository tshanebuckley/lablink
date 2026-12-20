using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace LabLink;

/// <summary>Not a lablink message.</summary>
public sealed class MessageException(string message) : Exception(message);

/// <summary>A message: YAML with inline documentation. What a field means is a comment on its
/// line (or on the lines directly above it), so the documentation travels with the data:
/// <code>
/// lablink: 1
/// kind: recap.metadata
/// kind_version: 1
/// # Slide metadata scanned at the microscope.
/// fields:
///   viral_strain: KOS    # Virus strain the culture was infected with.
///   moi: 1               # Multiplicity of infection.
/// </code>
/// Values are text, numbers, true / false or null.</summary>
public sealed partial class Document
{
    public const int Envelope = 1;

    public string Kind { get; set; } = "";
    public int KindVersion { get; set; } = 1;
    public string SentBy { get; set; } = "";
    /// <summary>The documentation of the message as a whole.</summary>
    public string Description { get; set; } = "";
    /// <summary>The fields, in order: text, long, double, bool or null.</summary>
    public List<KeyValuePair<string, object?>> Fields { get; } = [];
    /// <summary>What each field means.</summary>
    public Dictionary<string, string> Docs { get; } = [];

    public Document() { }
    public Document(string kind) => Kind = kind;

    /// <summary>Add a field with what it means (optional).</summary>
    public Document Add(string name, object? value, string doc = "")
    {
        if (!KeyRegex().IsMatch(name + ":")) throw new MessageException($"field name '{name}': letters, digits, '_', '.' and '-', starting with a letter");
        Fields.Add(new(name, value));
        if (doc.Trim().Length > 0) Docs[name] = doc;
        return this;
    }

    public object? this[string name] => Fields.FirstOrDefault(f => f.Key == name).Value;

    private static readonly HashSet<string> Special = new(StringComparer.OrdinalIgnoreCase) { "", "null", "~", "true", "false", "yes", "no", "on", "off" };

    private static string Scalar(object? v) => v switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        string s => Quote(s),
        IFormattable f when v is sbyte or byte or short or ushort or int or uint or long or ulong => f.ToString(null, CultureInfo.InvariantCulture),
        float or double or decimal => Convert.ToDouble(v, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture) is var t && t.Contains('.') || t.Contains('E') || t.Contains("NaN") || t.Contains("Inf") ? t : t + ".0",
        _ => throw new MessageException($"a field's value is text, a number, true / false or null, not {v.GetType().Name}"),
    };

    private static string Quote(string s)
    {
        // text that starts with a digit is quoted: unquoted, a YAML reader may take 2026-12-18 for a
        // date or 1_000 for a number (lablink's own readers don't, since 0.1.4; older ones did)
        var plain = s.Length > 0 && !Special.Contains(s) && PlainRegex().IsMatch(s) && !char.IsAsciiDigit(s[0])
                    && !double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out _);
        return plain ? s : "'" + s.Replace("'", "''") + "'";
    }

    /// <summary>The YAML text of the message.</summary>
    public string Text()
    {
        var sb = new StringBuilder();
        sb.Append("lablink: ").Append(Envelope).Append('\n');
        sb.Append("kind: ").Append(Quote(Kind)).Append('\n');
        sb.Append("kind_version: ").Append(KindVersion).Append('\n');
        if (SentBy.Length > 0) sb.Append("sent_by: ").Append(Quote(SentBy)).Append('\n');
        foreach (var line in Lines(Description)) sb.Append("# ").Append(line).Append('\n');
        sb.Append(Fields.Count > 0 ? "fields:\n" : "fields: {}\n");
        foreach (var (name, value) in Fields)
        {
            var doc = Lines(Docs.GetValueOrDefault(name, "")).ToList();
            if (doc.Count > 1) foreach (var d in doc) sb.Append("  # ").Append(d).Append('\n');
            sb.Append("  ").Append(name).Append(": ").Append(Scalar(value));
            if (doc.Count == 1) sb.Append("  # ").Append(doc[0]);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static IEnumerable<string> Lines(string s) => s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    private static object? Value(YamlScalarNode n)
    {
        var s = n.Value ?? "";
        if (n.Style is YamlDotNet.Core.ScalarStyle.SingleQuoted or YamlDotNet.Core.ScalarStyle.DoubleQuoted) return s;
        if (s is "" or "~" || s.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
        if (s.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return s;
    }

    /// <summary>A message's values and documentation. Throws <see cref="MessageException"/> if the
    /// text is not a lablink message.</summary>
    public static Document Parse(string text)
    {
        YamlMappingNode root;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            root = stream.Documents.Count > 0 && stream.Documents[0].RootNode is YamlMappingNode m ? m : throw new MessageException("not a lablink message: it needs a first line `lablink: 1`");
        }
        catch (YamlDotNet.Core.YamlException e) { throw new MessageException($"not valid YAML: {e.Message}"); }
        string? Top(string key) => root.Children.TryGetValue(new YamlScalarNode(key), out var n) && n is YamlScalarNode s ? s.Value : null;
        if (Top("lablink") != Envelope.ToString(CultureInfo.InvariantCulture)) throw new MessageException("not a lablink message: it needs a first line `lablink: 1`");
        var doc = new Document(Top("kind") is { Length: > 0 } k ? k : throw new MessageException("a message needs a `kind`"))
        {
            KindVersion = int.TryParse(Top("kind_version"), out var kv) ? kv : 1,
            SentBy = Top("sent_by") ?? "",
        };
        if (root.Children.TryGetValue(new YamlScalarNode("fields"), out var fields))
        {
            if (fields is not YamlMappingNode map) throw new MessageException("`fields` must be a mapping");
            foreach (var (key, node) in map.Children)
            {
                var name = ((YamlScalarNode)key).Value ?? "";
                if (node is not YamlScalarNode scalar) throw new MessageException($"field {name}: its value is text, a number, true / false or null");
                doc.Fields.Add(new(name, Value(scalar)));
            }
        }
        // the documentation: comments above `fields:` describe the message; in the fields block, a
        // comment on a field's line or on the lines directly above it describes that field
        var above = new List<string>();
        var inFields = false;
        var names = doc.Fields.Select(f => f.Key).ToHashSet();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            var stripped = line.Trim();
            if (stripped.StartsWith('#')) { above.Add(stripped[1..].Trim()); continue; }
            var m = KeyRegex().Match(line);
            if (stripped.Length == 0 || !m.Success) { above.Clear(); continue; }
            var (indent, key, rest) = (m.Groups[1].Length, m.Groups[2].Value, m.Groups[3].Value);
            if (indent == 0)
            {
                inFields = key == "fields";
                if (inFields) doc.Description = string.Join(" ", above);
            }
            else if (inFields && names.Contains(key))
            {
                var note = string.Join(" ", above.Concat(Comment(rest) is { Length: > 0 } c ? [c] : Array.Empty<string>()));
                if (note.Length > 0) doc.Docs[key] = note;
            }
            above.Clear();
        }
        return doc;
    }

    private static string Comment(string rest)
    {
        char? quote = null;
        for (var i = 0; i < rest.Length; i++)
        {
            var ch = rest[i];
            if (quote is not null) { if (ch == quote) quote = null; }
            else if (ch is '"' or '\'') quote = ch;
            else if (ch == '#' && (i == 0 || rest[i - 1] is ' ' or '\t')) return rest[(i + 1)..].Trim();
        }
        return "";
    }

    [GeneratedRegex(@"^( *)([A-Za-z_][A-Za-z0-9_.-]*) *:(.*)$")]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_ ./()+-]*[A-Za-z0-9_.)]$|^[A-Za-z0-9_]$")]
    private static partial Regex PlainRegex();
}
