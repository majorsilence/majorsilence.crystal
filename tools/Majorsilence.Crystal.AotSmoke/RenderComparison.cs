using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Majorsilence.Crystal.AotSmoke;

/// <summary>
/// Compares two folders of renders byte for byte, leaving out only what differs between any
/// two runs: a PDF's random /ID, the creation time in a PDF or RTF, and the times an .xlsx
/// (a zip) keeps for its entries.
/// </summary>
internal static class RenderComparison
{
    public static int Run(string left, string right)
    {
        var names = Names(left).Union(Names(right)).Order(StringComparer.Ordinal).ToList();
        int different = 0;
        foreach (var name in names)
        {
            string a = Path.Combine(left, name), b = Path.Combine(right, name);
            string? problem = !File.Exists(a) ? $"only in {right}"
                : !File.Exists(b) ? $"only in {left}"
                : !Stable(a).AsSpan().SequenceEqual(Stable(b)) ? "differs"
                : null;
            if (problem is null) continue;
            different++;
            Console.WriteLine($"{name}: {problem}");
        }

        Console.WriteLine($"compared {names.Count} files, {different} different");
        return different == 0 && names.Count > 0 ? 0 : 1;
    }

    private static IEnumerable<string> Names(string dir) => Directory.EnumerateFiles(dir).Select(f => Path.GetFileName(f));

    private static byte[] Stable(string path) => Path.GetExtension(path) switch
    {
        ".pdf" => Without(File.ReadAllBytes(path), @"/ID\s*\[[^\]]*\]|\(D:[^)]*\)"),
        ".rtf" => Without(File.ReadAllBytes(path), @"\{\\creattime[^}]*\}"),
        ".xlsx" => Entries(path),
        _ => File.ReadAllBytes(path)
    };

    // Latin-1 maps every byte to one character and back.
    private static byte[] Without(byte[] bytes, string pattern) =>
        Encoding.Latin1.GetBytes(Regex.Replace(Encoding.Latin1.GetString(bytes), pattern, ""));

    private static byte[] Entries(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        using var all = new MemoryStream();
        foreach (var entry in zip.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            all.Write(Encoding.UTF8.GetBytes(entry.FullName));
            using var content = entry.Open();
            content.CopyTo(all);
        }
        return all.ToArray();
    }
}
