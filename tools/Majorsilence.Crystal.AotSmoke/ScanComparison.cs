using System.Text.Json.Nodes;

namespace Majorsilence.Crystal.AotSmoke;

/// <summary>
/// Compares two JSON reports of <c>crystalcli scan</c>, value by value. A scan reads files on
/// several threads, so the order of its lists, and which files a summary line names as
/// examples ("e.g. a.rpt; b.rpt"), differ between any two runs; those are left out.
/// </summary>
internal static class ScanComparison
{
    private const string Examples = "e.g. ";

    public static int Run(string left, string right)
    {
        bool same = Stable(JsonNode.Parse(File.ReadAllText(left))) == Stable(JsonNode.Parse(File.ReadAllText(right)));
        Console.WriteLine(same ? "scan reports are the same" : $"scan reports differ: {left} {right}");
        return same ? 0 : 1;
    }

    private static string Stable(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                return "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => JsonValue.Create(p.Key).ToJsonString() + ":" + Stable(p.Value))) + "}";
            case JsonArray a:
                return "[" + string.Join(",", a.Select(Stable).Order(StringComparer.Ordinal)) + "]";
            case JsonValue v when v.TryGetValue(out string? text):
                int examples = text.IndexOf(Examples, StringComparison.Ordinal);
                return JsonValue.Create(examples < 0 ? text : text[..examples]).ToJsonString();
            default:
                return node?.ToJsonString() ?? "null";
        }
    }
}
