using System.Text.RegularExpressions;

namespace OpenStore.Core.Internal;

/// <summary>
/// Minimal YAML reader tailored to WinGet manifests: nested mappings, block lists and
/// literal (| / |-) blocks. A full YAML library is overkill for these well formed files,
/// and this keeps the dependency surface small.
/// </summary>
public static partial class MiniYaml
{
    public sealed record YamlNode(string? Scalar, Dictionary<string, YamlNode> Map, List<YamlNode> List)
    {
        public static YamlNode ScalarNode(string? value) => new(value, new(), new());
        public bool IsScalar => Scalar is not null || (Map.Count == 0 && List.Count == 0);
        public override string ToString() => Scalar ?? (Map.Count > 0 ? $"{{{Map.Count} keys}}" : $"[{List.Count} items]");
    }

    [GeneratedRegex(@"^\s*-\s+(.*)$")]
    private static partial Regex DashItemRegex();

    [GeneratedRegex(@"^\s*-\s*$")]
    private static partial Regex EmptyDashRegex();

    public static YamlNode Parse(string yaml)
    {
        var lines = yaml.Replace("\r\n", "\n").Split('\n');
        var index = 0;
        var root = ParseMapping(lines, ref index, 0);
        return root;
    }

    private static YamlNode ParseMapping(string[] lines, ref int index, int indent)
    {
        var map = new Dictionary<string, YamlNode>(StringComparer.OrdinalIgnoreCase);
        while (index < lines.Length)
        {
            var raw = lines[index];
            if (string.IsNullOrWhiteSpace(raw)) { index++; continue; }

            var lineIndent = CountIndent(raw);
            if (lineIndent < indent) break;

            var trimmed = raw.Trim();
            if (trimmed.StartsWith('#')) { index++; continue; }
            if (trimmed.StartsWith("- ")) break; // handled by the list parser
            if (lineIndent > indent) { index++; continue; } // stray deeper line

            var colon = FindKeyColon(trimmed);
            if (colon < 0) { index++; continue; }

            var key = trimmed[..colon].Trim();
            var rest = trimmed[(colon + 1)..].Trim();

            if (!string.IsNullOrEmpty(rest) && !rest.StartsWith('#'))
            {
                if (rest is "|" or "|-" or ">" or ">-" or "|+")
                {
                    index++;
                    map[key] = YamlNode.ScalarNode(ReadBlock(lines, ref index, indent));
                }
                else
                {
                    index++;
                    map[key] = YamlNode.ScalarNode(Unquote(rest));
                }
                continue;
            }

            index++;
            // Decide whether the nested value is a list or a mapping.
            var next = NextContentLine(lines, index);
            if (next is null)
            {
                map[key] = YamlNode.ScalarNode(null);
                break;
            }

            var nextIndent = CountIndent(lines[next.Value]);
            if (nextIndent <= indent && lines[next.Value].TrimStart().StartsWith('-'))
            {
                // A list at the same indent is only valid for top level keys; still accept it.
                map[key] = ParseList(lines, ref index, nextIndent);
            }
            else if (lines[next.Value].TrimStart().StartsWith('-'))
            {
                map[key] = ParseList(lines, ref index, nextIndent);
            }
            else if (nextIndent > indent)
            {
                map[key] = ParseMapping(lines, ref index, nextIndent);
            }
            else
            {
                map[key] = YamlNode.ScalarNode(null);
            }
        }
        return new YamlNode(null, map, new List<YamlNode>());
    }

    private static YamlNode ParseList(string[] lines, ref int index, int indent)
    {
        var list = new List<YamlNode>();
        while (index < lines.Length)
        {
            var raw = lines[index];
            if (string.IsNullOrWhiteSpace(raw)) { index++; continue; }
            var lineIndent = CountIndent(raw);
            if (lineIndent < indent) break;

            var trimmed = raw.Trim();
            if (!trimmed.StartsWith('-')) break;

            if (trimmed.Length == 1 || trimmed == "-")
            {
                index++;
                var next = NextContentLine(lines, index);
                if (next is not null && CountIndent(lines[next.Value]) > indent)
                {
                    list.Add(ParseMapping(lines, ref index, CountIndent(lines[next.Value])));
                }
                continue;
            }

            var item = trimmed[1..].Trim();
            var colon = FindKeyColon(item);
            if (colon > 0 && !item.StartsWith('"') && !item.StartsWith('\''))
            {
                // "- key: value" starts an inline mapping item.
                var itemIndent = lineIndent + 2;
                var itemLines = new List<string> { new string(' ', itemIndent) + item };
                index++;
                while (index < lines.Length)
                {
                    var candidate = lines[index];
                    if (string.IsNullOrWhiteSpace(candidate)) { itemLines.Add(candidate); index++; continue; }
                    if (CountIndent(candidate) > indent) { itemLines.Add(candidate); index++; continue; }
                    break;
                }
                var subIndex = 0;
                list.Add(ParseMapping(itemLines.ToArray(), ref subIndex, itemIndent));
            }
            else
            {
                list.Add(YamlNode.ScalarNode(Unquote(item)));
                index++;
            }
        }
        return new YamlNode(null, new Dictionary<string, YamlNode>(), list);
    }

    private static string ReadBlock(string[] lines, ref int index, int baseIndent)
    {
        var builder = new System.Text.StringBuilder();
        int? blockIndent = null;
        while (index < lines.Length)
        {
            var line = lines[index];
            if (string.IsNullOrWhiteSpace(line))
            {
                builder.AppendLine();
                index++;
                continue;
            }
            var lineIndent = CountIndent(line);
            if (lineIndent <= baseIndent) break;
            blockIndent ??= lineIndent;
            var content = line.Length >= blockIndent ? line[blockIndent.Value..] : string.Empty;
            builder.AppendLine(content);
            index++;
        }
        return builder.ToString().TrimEnd('\n');
    }

    private static int? NextContentLine(string[] lines, int start)
    {
        for (var i = start; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            return i;
        }
        return null;
    }

    private static int CountIndent(string line)
    {
        var count = 0;
        foreach (var c in line)
        {
            if (c == ' ') count++;
            else if (c == '\t') count += 2;
            else break;
        }
        return count;
    }

    private static int FindKeyColon(string text)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == ':' && !inSingle && !inDouble)
            {
                if (i + 1 >= text.Length || text[i + 1] is ' ' or '\t') return i;
            }
        }
        return -1;
    }

    private static string? Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        }
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
        {
            return value[1..^1].Replace("''", "'");
        }
        return value;
    }

    // --- typed accessors -------------------------------------------------

    public static string? Str(YamlNode? node, string key) =>
        node is not null && node.Map.TryGetValue(key, out var v) ? v.Scalar : null;

    public static YamlNode? Node(YamlNode? node, string key) =>
        node is not null && node.Map.TryGetValue(key, out var v) ? v : null;

    public static IReadOnlyList<YamlNode> Items(YamlNode? node, string key) =>
        node is not null && node.Map.TryGetValue(key, out var v) ? v.List : Array.Empty<YamlNode>();

    public static IReadOnlyList<string> Strings(YamlNode? node, string key) =>
        Items(node, key).Select(i => i.Scalar ?? string.Empty).Where(s => s.Length > 0).ToList();
}
