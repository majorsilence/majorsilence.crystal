using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace Majorsilence.Crystal.AotSmoke;

/// <summary>
/// Compares two folders of renders byte for byte, leaving out only what differs between any
/// two runs: a PDF's random /ID, the creation time in a PDF or RTF, and the times an .xlsx
/// (a zip) keeps for its entries.
///
/// Pictures are compared by their pixels, with a tolerance. A chart is drawn as a picture, and
/// the edges of its letters now and then come out a few shades lighter or darker, on the
/// normal runtime as on a native one: some 50 pixels of a chart's 240,000, by up to 47 of 255.
/// A missing dark line or letter is beyond the shade allowed, a missing pale line beyond the
/// number of pixels.
/// </summary>
internal static class RenderComparison
{
    /// <summary>The most any colour channel of any pixel may differ by, of 255.</summary>
    private const int ShadeTolerance = 64;

    /// <summary>A pixel this much off, or less, is not counted as different.</summary>
    private const int UnseenShade = 8;

    /// <summary>One pixel in this many may be different.</summary>
    private const int PixelsPerDifferent = 1000;

    private sealed record Render(byte[] Rest, List<byte[]> Pictures);

    public static int Run(string left, string right)
    {
        var names = Names(left).Union(Names(right)).Order(StringComparer.Ordinal).ToList();
        int different = 0;
        foreach (var name in names)
        {
            string a = Path.Combine(left, name), b = Path.Combine(right, name);
            string? problem = !File.Exists(a) ? $"only in {right}"
                : !File.Exists(b) ? $"only in {left}"
                : Difference(Read(a), Read(b), name);
            if (problem is null) continue;
            different++;
            Console.WriteLine($"{name}: {problem}");
        }

        Console.WriteLine($"compared {names.Count} files, {different} different");
        return different == 0 && names.Count > 0 ? 0 : 1;
    }

    private static IEnumerable<string> Names(string dir) => Directory.EnumerateFiles(dir).Select(f => Path.GetFileName(f));

    private static string? Difference(Render a, Render b, string name)
    {
        if (!a.Rest.AsSpan().SequenceEqual(b.Rest)) return "differs";
        if (a.Pictures.Count != b.Pictures.Count) return $"{a.Pictures.Count} pictures against {b.Pictures.Count}";
        for (int i = 0; i < a.Pictures.Count; i++)
        {
            if (a.Pictures[i].AsSpan().SequenceEqual(b.Pictures[i])) continue;
            if (PictureDifference(a.Pictures[i], b.Pictures[i]) is not { } found) return $"picture {i + 1} has another size or cannot be read";
            var (shades, count, pixels) = found;
            string said = $"{count} of {pixels} pixels differ, by up to {shades} of 255";
            if (shades > ShadeTolerance || count > pixels / PixelsPerDifferent) return $"picture {i + 1}: {said}";
            Console.WriteLine($"{name}: picture {i + 1} is within tolerance, {said}");
        }
        return null;
    }

    // The largest difference in any channel of any pixel, and how many pixels differ; null when
    // the two cannot be compared.
    private static (int Shades, int Count, int Pixels)? PictureDifference(byte[] a, byte[] b)
    {
        using var left = SKBitmap.Decode(a);
        using var right = SKBitmap.Decode(b);
        if (left is null || right is null || left.Info != right.Info) return null;

        ReadOnlySpan<byte> x = left.GetPixelSpan(), y = right.GetPixelSpan();
        int most = 0, count = 0, size = left.BytesPerPixel;
        for (int pixel = 0; pixel < x.Length; pixel += size)
        {
            int worst = 0;
            for (int i = pixel; i < pixel + size; i++)
                worst = Math.Max(worst, Math.Abs(x[i] - y[i]));
            most = Math.Max(most, worst);
            if (worst > UnseenShade) count++;
        }
        return (most, count, x.Length / size);
    }

    private static Render Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return Path.GetExtension(path) switch
        {
            ".pdf" => Pdf(bytes),
            ".rtf" => Rtf(bytes),
            ".xlsx" => Xlsx(bytes),
            _ => new Render(bytes, [])
        };
    }

    // Taking out JPEG pictures leaves the lengths and offsets that depend on their size, which
    // go too. Latin-1 maps every byte to one character and back.
    private static Render Pdf(byte[] bytes)
    {
        var pictures = new List<byte[]>();
        string text = Regex.Replace(Encoding.Latin1.GetString(bytes),
            @"(/DCTDecode[^>]*>>\s*stream\r?\n)(.*?)(\r?\nendstream)", m =>
            {
                pictures.Add(Encoding.Latin1.GetBytes(m.Groups[2].Value));
                return m.Groups[1].Value + m.Groups[3].Value;
            }, RegexOptions.Singleline);
        text = Regex.Replace(text, @"/ID\s*\[[^\]]*\]|\(D:[^)]*\)", "");
        if (pictures.Count > 0)
            text = Regex.Replace(text, @"/Length \d+|^\d{10} \d{5} [nf]|startxref\s+\d+", "", RegexOptions.Multiline);
        return new Render(Encoding.Latin1.GetBytes(text), pictures);
    }

    private static Render Rtf(byte[] bytes)
    {
        var pictures = new List<byte[]>();
        string text = Regex.Replace(Encoding.Latin1.GetString(bytes), @"(\\pngblip[^ }]* )([0-9a-fA-F\s]+)", m =>
        {
            pictures.Add(Convert.FromHexString(Regex.Replace(m.Groups[2].Value, @"\s", "")));
            return m.Groups[1].Value;
        });
        return new Render(Encoding.Latin1.GetBytes(Regex.Replace(text, @"\{\\creattime[^}]*\}", "")), pictures);
    }

    private static Render Xlsx(byte[] bytes)
    {
        var pictures = new List<byte[]>();
        using var zip = new ZipArchive(new MemoryStream(bytes));
        using var rest = new MemoryStream();
        foreach (var entry in zip.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            rest.Write(Encoding.UTF8.GetBytes(entry.FullName));
            using var content = entry.Open();
            using var copy = new MemoryStream();
            content.CopyTo(copy);
            if (Path.GetExtension(entry.FullName).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg")
                pictures.Add(copy.ToArray());
            else
                rest.Write(copy.ToArray());
        }
        return new Render(rest.ToArray(), pictures);
    }
}
