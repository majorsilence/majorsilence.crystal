using System.Runtime.InteropServices;
using Majorsilence.Crystal.Converter;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// The kerning pairs the converter takes Crystal to measure lines with, against GDI's own
/// GetKerningPairs: every pair of Windows-1252 characters at the design size, and the
/// amounts at whole-pixel ems on the screen and on a printer. Windows only, and per family
/// only where the font is installed.
/// </summary>
[TestFixture]
public class GdiKerningTests
{
    private static readonly string[] Families = ["Arial", "Times New Roman", "Verdana"];

    private static IEnumerable<TestCaseData> Faces() =>
        from family in Families
        from style in new[] { (false, false), (true, false), (false, true), (true, true) }
        select new TestCaseData(family, style.Item1, style.Item2)
            .SetName($"Kerning {family}{(style.Item1 ? " Bold" : "")}{(style.Item2 ? " Italic" : "")}");

    [TestCaseSource(nameof(Faces))]
    public void KerningPairs_AreGdisOwn(string family, bool bold, bool italic)
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI is Windows-only");
        Assume.That(Gdi.FaceFor(family), Is.EqualTo(family).IgnoreCase, $"{family} is not installed");

        var wrong = new List<string>();
        foreach (int ppem in new[] { 2048, 8, 11, 13, 16, 67, 83, 100 })
            foreach (var (first, second, amount) in Gdi.Pairs(family, ppem, bold, italic))
            {
                if (!InTable(first) || !InTable(second))
                    continue;
                int ours = ppem == 2048
                    ? GdiKerning.Units(family, bold, italic, first, second)
                    : GdiKerning.Pixels(family, bold, italic, ppem, first, second);
                if (ours != amount)
                    wrong.Add($"{ppem}px \"{first}{second}\": {ours} against {amount}");
            }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} differ, among them {string.Join("; ", wrong.Take(5))}");
    }

    // "To" and " A" each close up by a pixel in Arial at 11 pixels to the em.
    [Test]
    public void KernedPixels_CloseUpKernedPairs()
    {
        Assert.Multiple(() =>
        {
            Assert.That(GdiAdvances.Pixels("Arial", false, false, 11, "Total Amount"), Is.EqualTo(63));
            Assert.That(GdiAdvances.KernedPixels("Arial", false, false, 11, "Total Amount"), Is.EqualTo(61));
            Assert.That(GdiKerning.Units("Arial", false, false, "AVA"), Is.EqualTo(-304));
            Assert.That(GdiKerning.MeasuredPixels("Courier New", false, false, 11, "AVA"), Is.Zero);
        });
    }

    // GDI closes "Y." up by two pixels at 13 to the em and "y," by one, and "AV" by one: where
    // Crystal measures a line, only the last is closed up.
    [TestCase("Y.", false)]
    [TestCase("y,", false)]
    [TestCase("AV", true)]
    public void KernedPixels_LeaveAPairWithAFullStopOrCommaOpen(string pair, bool closed)
    {
        int apart = GdiAdvances.Pixels("Arial", false, false, 13, pair)!.Value;
        int gdi = GdiKerning.Pixels("Arial", false, false, 13, pair[0], pair[1]);

        Assert.Multiple(() =>
        {
            Assert.That(gdi, Is.Negative);
            Assert.That(GdiAdvances.KernedPixels("Arial", false, false, 13, pair), Is.EqualTo(closed ? apart + gdi : apart));
        });
    }

    private static bool InTable(char c) =>
        c is >= ' ' and <= '~' or >= ' ' and <= 'ÿ' || "€‚ƒ„…†‡ˆ‰Š‹ŒŽ‘’“”•–—˜™š›œžŸ".Contains(c);

    private static class Gdi
    {
        private static readonly object Gate = new();
        private static readonly IntPtr Dc = CreateCompatibleDC(IntPtr.Zero);

        internal static List<(char, char, int)> Pairs(string family, int ppem, bool bold, bool italic)
        {
            lock (Gate)
            {
                var font = CreateFontW(-ppem, 0, 0, 0, bold ? 700 : 400, italic ? 1u : 0u, 0, 0, 1, 0, 0, 0, 0, family);
                var old = SelectObject(Dc, font);
                try
                {
                    int n = GetKerningPairsW(Dc, 0, null);
                    var pairs = new KerningPair[Math.Max(n, 1)];
                    n = GetKerningPairsW(Dc, n, pairs);
                    return pairs.Take(n).Select(p => ((char)p.First, (char)p.Second, p.Amount)).ToList();
                }
                finally
                {
                    SelectObject(Dc, old);
                    DeleteObject(font);
                }
            }
        }

        internal static string FaceFor(string family)
        {
            lock (Gate)
            {
                var font = CreateFontW(-20, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, family);
                var old = SelectObject(Dc, font);
                var name = new char[64];
                int n = GetTextFaceW(Dc, name.Length, name);
                SelectObject(Dc, old);
                DeleteObject(font);
                return new string(name, 0, Math.Max(0, n - 1));
            }
        }

        [StructLayout(LayoutKind.Sequential)] private struct KerningPair { public ushort First, Second; public int Amount; }
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFontW(int h, int w, int esc, int ori, int weight, uint italic, uint ul, uint so, uint cs, uint op, uint cp, uint q, uint pf, string face);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern int GetKerningPairsW(IntPtr dc, int n, [Out] KerningPair[]? pairs);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern int GetTextFaceW(IntPtr dc, int n, [Out] char[] name);
    }
}
