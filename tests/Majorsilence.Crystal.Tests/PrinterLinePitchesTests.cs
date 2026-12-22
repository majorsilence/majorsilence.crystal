using System.Runtime.InteropServices;
using Majorsilence.Crystal.Converter;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// The line pitch of a report set for a printer, against the runtime's own and against GDI's
/// metrics. The runtime's numbers are the gaps between the lines of four-line text objects and
/// multi-line fields in reports set for a 600-dpi printer, exported to PDF. GDI's are the
/// ascent, descent and external leading of the font asked for by its em in pixels, which is
/// the same font at any resolution; that comparison is Windows only, and per family only where
/// the font is installed.
///
/// A failure of the GDI comparison prints the rows GDI gives, in the table's own encoding.
/// </summary>
[TestFixture]
public class PrinterLinePitchesTests
{
    [TestCase("Arial", 8.0, false, false, 9.25)]
    [TestCase("Arial", 8.0, true, false, 9.6)]
    [TestCase("Arial", 9.0, false, false, 10.2)]
    [TestCase("Arial", 10.0, false, false, 11.4)]
    [TestCase("Arial", 10.0, true, false, 11.9)]
    [TestCase("Arial", 10.0, true, true, 11.6)]
    [TestCase("Arial", 7.95, false, false, 9.15)]
    [TestCase("Arial", 36.0, false, false, 41.55)]
    [TestCase("Times New Roman", 9.0, false, false, 10.55)]
    [TestCase("Times New Roman", 10.0, true, false, 11.65)]
    [TestCase("Courier New", 10.0, false, false, 10.55)]
    [TestCase("Verdana", 8.0, true, false, 9.6)]
    [TestCase("Tahoma", 8.0, false, false, 9.75)]
    [TestCase("Calibri", 10.0, false, false, 12.15)]
    public void Pitch_IsTheRuntimes(string family, double size, bool bold, bool italic, double points)
    {
        Assert.That(PrinterLinePitches.PitchPoints(family, size, bold, italic), Is.EqualTo(points).Within(1e-9));
    }

    // At the resolution a report's printer settings ask for: the ascent, descent and leading in
    // that printer's pixels. Arial 10's lines measured over a page of a letter that asks for 300
    // dpi are 11.5pt apart.
    [TestCase("Arial", 10.0, false, 300, 11.5)]
    [TestCase("Arial", 10.0, false, 1200, 11.5)]
    [TestCase("Arial", 8.0, false, 300, 9.4)]
    [TestCase("Arial", 12.0, false, 300, 14.2)]
    [TestCase("Arial", 12.0, true, 300, 14.7)]
    [TestCase("Arial", 9.0, false, 1200, 10.4)]
    public void Pitch_IsAtThePrintersResolution(string family, double size, bool bold, int dpi, double points)
    {
        Assert.That(PrinterLinePitches.PitchPoints(family, size, bold, false, dpi), Is.EqualTo(points).Within(1e-9));
    }

    [Test]
    public void Pitch_OfAFamilyNotHeld_IsNull()
    {
        Assert.That(PrinterLinePitches.PitchPoints("Garamond", 10, false, false), Is.Null);
    }

    private static readonly string[] Families =
        ["Arial", "Arial Black", "Verdana", "Times New Roman", "Courier New",
         "Tahoma", "Calibri", "Impact", "Cambria"];

    private static IEnumerable<TestCaseData> Cases() =>
        from family in Families
        from style in new[] { (false, false), (true, false), (false, true), (true, true) }
        select new TestCaseData(family, style.Item1, style.Item2)
            .SetName($"{family}{(style.Item1 ? " Bold" : "")}{(style.Item2 ? " Italic" : "")}");

    // Every em from the table's first to 72 points at 600 dpi.
    [TestCaseSource(nameof(Cases))]
    public void Pitch_IsGdisOwn(string family, bool bold, bool italic)
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI is Windows-only");
        Assume.That(Gdi.FaceFor(family), Is.EqualTo(family).IgnoreCase, $"{family} is not installed");

        var wrong = new List<string>();
        var ascents = new System.Text.StringBuilder();
        var descents = new System.Text.StringBuilder();
        for (int ppem = PrinterLinePitches.FirstPpem; ppem <= 600; ppem++)
        {
            var (ascent, descent, leading) = Gdi.Metrics(family, ppem, bold, italic);
            int gdi = Twips(ascent) + Twips(descent) + Twips(leading);
            double points = ppem * 72.0 / PrinterLinePitches.Dpi;
            int ours = (int)Math.Round(PrinterLinePitches.PitchPoints(family, points, bold, italic)!.Value * 20);
            if (ours != gdi) wrong.Add($"{ppem}px: {ours} against {gdi}");
            if (ppem < PrinterLinePitches.FirstPpem + PrinterLinePitches.RowLength)
            {
                ascents.Append((char)('J' + ascent - Scaled(family, ppem, ascent: true)));
                descents.Append((char)('J' + descent - Scaled(family, ppem, ascent: false)));
            }
        }

        Assert.That(wrong, Is.Empty,
            $"{wrong.Count} sizes differ, among them {string.Join("; ", wrong.Take(5))}. GDI's rows: {ascents} {descents}");
    }

    // The same at 300 dpi, where the sizes in use are fewer pixels to the em than the rows start at.
    [TestCaseSource(nameof(Cases))]
    public void Pitch_At300Dpi_IsGdisOwn(string family, bool bold, bool italic)
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI is Windows-only");
        Assume.That(Gdi.FaceFor(family), Is.EqualTo(family).IgnoreCase, $"{family} is not installed");

        var wrong = new List<string>();
        for (int ppem = 4; ppem <= 300; ppem++)
        {
            var (ascent, descent, leading) = Gdi.Metrics(family, ppem, bold, italic);
            int gdi = Twips(ascent, 300) + Twips(descent, 300) + Twips(leading, 300);
            int ours = (int)Math.Round(PrinterLinePitches.PitchPoints(family, ppem * 72.0 / 300, bold, italic, 300)!.Value * 20);
            if (ours != gdi) wrong.Add($"{ppem}px: {ours} against {gdi}");
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} sizes differ, among them {string.Join("; ", wrong.Take(5))}");
    }

    // The ascent alone, from 4 pixels to the em (GDI makes smaller ones taller) to 600, which
    // covers the screen's pixels and the twips a field's first baseline is set in as well as
    // the printer's.
    [TestCaseSource(nameof(Cases))]
    public void Ascent_IsGdisOwn(string family, bool bold, bool italic)
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI is Windows-only");
        Assume.That(Gdi.FaceFor(family), Is.EqualTo(family).IgnoreCase, $"{family} is not installed");

        var wrong = new List<string>();
        for (int ppem = 4; ppem <= 600; ppem++)
        {
            int gdi = Gdi.Metrics(family, ppem, bold, italic).Ascent;
            int ours = PrinterLinePitches.AscentPixels(family, ppem, bold, italic)!.Value;
            if (ours != gdi) wrong.Add($"{ppem}px: {ours} against {gdi}");
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} sizes differ, among them {string.Join("; ", wrong.Take(5))}");
    }

    // A report set for no printer is laid out on the screen, at 96 dpi, where every pitch
    // measured through the runtime is GDI's for the font asked for by its point size as the em
    // (GdiLinePitches). A family that table does not list takes this table's at 96 dpi, which
    // must then be GDI's at every size a report uses. Arial Black 18 is 33 pixels.
    [Test]
    public void ScreenPitch_OfArialBlack_IsItsMetricsAtTheScreensResolution()
    {
        Assert.That(GdiLinePitches.PitchPoints("Arial Black", 18, false, false), Is.EqualTo(24.75).Within(1e-9));
    }

    private static IEnumerable<TestCaseData> ScreenCases() =>
        from family in GdiLinePitches.ScreenFromMetrics
        from style in new[] { (false, false), (true, false), (false, true), (true, true) }
        select new TestCaseData(family, style.Item1, style.Item2)
            .SetName($"Screen {family}{(style.Item1 ? " Bold" : "")}{(style.Item2 ? " Italic" : "")}");

    [TestCaseSource(nameof(ScreenCases))]
    public void ScreenPitch_IsGdisOwn(string family, bool bold, bool italic)
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI is Windows-only");
        Assume.That(Gdi.FaceFor(family), Is.EqualTo(family).IgnoreCase, $"{family} is not installed");

        var wrong = new List<string>();
        for (int twips = 100; twips <= 720; twips += 10)
        {
            int ppem = (int)Math.Round(twips / 20.0 * 96 / 72, MidpointRounding.AwayFromZero);
            var (ascent, descent, leading) = Gdi.Metrics(family, ppem, bold, italic);
            double ours = GdiLinePitches.PitchPoints(family, twips / 20.0, bold, italic)!.Value * 96 / 72;
            if (Math.Abs(ours - (ascent + descent + leading)) > 1e-6) wrong.Add($"{twips / 20.0}pt: {ours} against {ascent + descent + leading}");
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} sizes differ, among them {string.Join("; ", wrong.Take(5))}");
    }

    // A size between the screen table's measured ones takes GDI's metrics at that size, as every
    // measured size does. Crystal sets an empty Verdana Bold line at 7.5, 8, 10 and 14 points 12,
    // 13, 16 and 23 pixels high; scaling Verdana 7's 12 pixels to 7.5 gave 13.
    [TestCase("Verdana", 7.5, true, false, 12)]
    [TestCase("Verdana", 8.0, true, false, 13)]
    [TestCase("Verdana", 10.0, true, false, 16)]
    [TestCase("Verdana", 14.0, true, false, 23)]
    [TestCase("Tahoma", 8.5, false, false, 13)]
    [TestCase("Calibri", 11.5, false, false, 18)]
    [TestCase("Times New Roman", 9.5, false, false, 16)]
    public void ScreenPitch_BetweenMeasuredSizes_IsTheFontsMetrics(string family, double points, bool bold, bool italic, int pixels)
    {
        Assert.That(GdiLinePitches.PitchPoints(family, points, bold, italic)!.Value * 96 / 72, Is.EqualTo(pixels).Within(1e-9));
    }

    private static int Twips(int pixels, int dpi = PrinterLinePitches.Dpi) =>
        (int)Math.Round(pixels * 1440.0 / dpi, MidpointRounding.AwayFromZero);

    // The ascent or descent the font's usWinAscent or usWinDescent scales to, before the
    // table's correction, for printing GDI's rows on a failure.
    private static int Scaled(string family, int ppem, bool ascent)
    {
        var (winAscent, winDescent) = family switch
        {
            "Arial" => (1854, 434),
            "Times New Roman" => (1825, 443),
            "Courier New" => (1705, 615),
            "Verdana" => (2059, 430),
            "Impact" => (2066, 432),
            "Arial Black" => (2254, 634),
            "Tahoma" => (2049, 423),
            "Calibri" => (1950, 550),
            _ => (1946, 455),
        };
        return (int)Math.Round((ascent ? winAscent : winDescent) * ppem / 2048.0, MidpointRounding.AwayFromZero);
    }

    private static class Gdi
    {
        private static readonly object Gate = new();
        private static readonly IntPtr Dc = CreateCompatibleDC(IntPtr.Zero);

        public static (int Ascent, int Descent, int Leading) Metrics(string family, int ppem, bool bold, bool italic) =>
            WithFont(family, -ppem, bold, italic, () =>
            {
                GetTextMetricsW(Dc, out var tm);
                return (tm.tmAscent, tm.tmDescent, tm.tmExternalLeading);
            });

        public static string FaceFor(string family) =>
            WithFont(family, -80, false, false, () =>
            {
                var name = new char[64];
                GetTextFaceW(Dc, name.Length, name);
                return new string(name).TrimEnd('\0');
            });

        // A negative height asks for the em; DEFAULT_CHARSET.
        private static T WithFont<T>(string family, int height, bool bold, bool italic, Func<T> read)
        {
            lock (Gate)
            {
                IntPtr font = CreateFontW(height, 0, 0, 0, bold ? 700 : 400, italic ? 1u : 0u,
                    0, 0, 1, 0, 0, 0, 0, family);
                IntPtr old = SelectObject(Dc, font);
                try { return read(); }
                finally { SelectObject(Dc, old); DeleteObject(font); }
            }
        }

        [DllImport("gdi32")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation,
            int weight, uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision,
            uint clipPrecision, uint quality, uint pitchAndFamily, string face);
        [DllImport("gdi32")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32", CharSet = CharSet.Unicode)] private static extern bool GetTextMetricsW(IntPtr dc, out TextMetric tm);
        [DllImport("gdi32", CharSet = CharSet.Unicode)] private static extern int GetTextFaceW(IntPtr dc, int count, char[] face);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TextMetric
        {
            public int tmHeight, tmAscent, tmDescent, tmInternalLeading, tmExternalLeading,
                tmAveCharWidth, tmMaxCharWidth, tmWeight, tmOverhang, tmDigitizedAspectX, tmDigitizedAspectY;
            public char tmFirstChar, tmLastChar, tmDefaultChar, tmBreakChar;
            public byte tmItalic, tmUnderlined, tmStruckOut, tmPitchAndFamily, tmCharSet;
        }
    }
}
