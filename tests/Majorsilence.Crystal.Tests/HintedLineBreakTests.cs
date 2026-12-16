using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// In a report set for no printer Crystal breaks a text object's lines where GDI's hinted
/// whole-pixel advances at the screen's em say, glyph by glyph (GdiAdvances), and the
/// converter gives the engine the room that makes the same breaks.
/// </summary>
[TestFixture]
public class HintedLineBreakTests
{
    private const string Words = "Wim Wow Wax Wig Wad Wok Wit Wed Won Wry Wag Wee";

    // Arial 10pt is 13 pixels to the em at 96 dpi, where GDI hints a capital W a pixel wider
    // than its design width: "Wim Wow Wax Wig Wad Wok" is 180 pixels, and with " Wit" 204,
    // more than a 3,000-twip (200-pixel) box holds, so Crystal ends the first line before
    // "Wit". By Arial's average hinting at that size the engine's room held "Wit" too.
    [TestCase(HorizontalAlignment.Justify)]
    [TestCase(HorizontalAlignment.Left)]
    public void TextInAReportForNoPrinter_BreaksWhereHintedWidthsSay(HorizontalAlignment align)
    {
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [
                new TextObject { Name = "Letter", Bounds = new(0, 0, 3000, 1440), Text = Words,
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 10, HAlign = align } }] }]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        var box = doc.Descendants(ns + "Textbox").Single(t => (string?)t.Attribute("Name") == "Letter");
        double inset = Points((string?)box.Element(ns + "Custom")?.Element(ns + "WrapInset"))
                       + Points((string?)box.Element(ns + "Style")?.Element(ns + "PaddingRight"));
        double room = 150 - inset;
        double drawn = RdlConverter.EmPointsFor("Arial", 10);
        double firstLine = TextWidths.Points("Arial", drawn, false, false, "Wim Wow Wax Wig Wad Wok")!.Value;
        double withNext = TextWidths.Points("Arial", drawn, false, false, "Wim Wow Wax Wig Wad Wok Wit")!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(GdiAdvances.Pixels("Arial", false, false, 13, "Wim Wow Wax Wig Wad Wok"), Is.EqualTo(180));
            Assert.That(GdiAdvances.Pixels("Arial", false, false, 13, "Wim Wow Wax Wig Wad Wok Wit"), Is.EqualTo(204));
            Assert.That(room, Is.GreaterThanOrEqualTo(firstLine), "the first line fits");
            Assert.That(room, Is.LessThan(withNext), "\"Wit\" goes to the second line");
        });
    }

    // A report set for a printer is measured at the printer's 600 dpi, again in GDI's hinted
    // advances: Arial 8pt is 67 pixels to the em there, where a capital W is 66 pixels to its
    // design 63. "Wim Wow Wax Wig Wad Wok" is 907 pixels, more than a 2,160-twip (900-pixel)
    // box holds, so Crystal ends the first line before "Wok"; by design widths it fitted.
    [Test]
    public void TextInAReportForAPrinter_BreaksWhereHintedWidthsSay()
    {
        var report = new ReportDefinition
        {
            PrinterName = "Laser",
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [
                new TextObject { Name = "Letter", Bounds = new(0, 0, 2160, 1440), Text = Words,
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 8 } }] }]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        var box = doc.Descendants(ns + "Textbox").Single(t => (string?)t.Attribute("Name") == "Letter");
        double inset = Points((string?)box.Element(ns + "Custom")?.Element(ns + "WrapInset"))
                       + Points((string?)box.Element(ns + "Style")?.Element(ns + "PaddingRight"));
        double room = 108 - inset;
        double drawn = RdlConverter.EmPointsFor("Arial", 8);
        // The engine kerns from the same table.
        double Kerned(string line) => TextWidths.Points("Arial", drawn, false, false, line)!.Value
                                      + GdiKerning.Units("Arial", false, false, line) * drawn / 2048;
        double firstLine = Kerned("Wim Wow Wax Wig Wad");
        double withNext = Kerned("Wim Wow Wax Wig Wad Wok");

        Assert.Multiple(() =>
        {
            Assert.That(GdiAdvances.KernedPixels("Arial", false, false, 67, "Wim Wow Wax Wig Wad Wok"), Is.EqualTo(907));
            Assert.That(room, Is.GreaterThanOrEqualTo(firstLine), "the first line fits");
            Assert.That(room, Is.LessThan(withNext), "\"Wok\" goes to the second line");
        });
    }

    // A report whose printer settings ask for 300 or 1200 dpi is measured at that. In Arial
    // 10pt "Wim Wow Wax Wig Wad Wok" needs 2,746 twips at 300 dpi and 2,717 at 600, so a box
    // 2,730 wide ends the first line before "Wok" at 300 and after it at 600. 200 dpi, which
    // the printer does not offer, is measured at 600.
    [TestCase(300, false)]
    [TestCase(600, true)]
    [TestCase(200, true)]
    [TestCase(null, true)]
    public void TextInAReportForAPrinter_IsMeasuredAtTheResolutionItAsksFor(int? resolution, bool holdsWok)
    {
        var report = new ReportDefinition
        {
            PrinterName = "Laser",
            PrinterResolution = resolution,
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [
                new TextObject { Name = "Letter", Bounds = new(0, 0, 2730, 1440), Text = Words,
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 10 } }] }]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        var box = doc.Descendants(ns + "Textbox").Single(t => (string?)t.Attribute("Name") == "Letter");
        double room = 136.5 - Points((string?)box.Element(ns + "Style")?.Element(ns + "PaddingRight"));
        double drawn = RdlConverter.EmPointsFor("Arial", 10);
        const string line = "Wim Wow Wax Wig Wad Wok";
        double width = TextWidths.Points("Arial", drawn, false, false, line)!.Value
                       + GdiKerning.Units("Arial", false, false, line) * drawn / 2048;

        Assert.That(room >= width, Is.EqualTo(holdsWok));
    }

    // Its lines are set at the printer's metrics at that resolution too, and a text object's first
    // baseline, where a field's single line keeps the depth it has at any. Arial 10's ascent is 38
    // pixels at 300 dpi, 182 twips, and 74 at 600, 178; the engine sets it 162 down.
    [TestCase(300, 11.5, 1.0)]
    [TestCase(1200, 11.5, 0.9)]
    [TestCase(600, 11.4, 0.8)]
    [TestCase(200, 11.4, 0.8)]
    [TestCase(null, 11.4, 0.8)]
    public void LinesInAReportForAPrinter_AreSetAtTheResolutionItAsksFor(int? resolution, double pitch, double textTop)
    {
        var format = new ObjectFormat { FontName = "Arial", FontSize = 10 };
        var report = new ReportDefinition
        {
            PrinterName = "Laser",
            PrinterResolution = resolution,
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [
                new TextObject { Name = "Letter", Bounds = new(0, 0, 2730, 1440), Text = Words,
                    Format = format with { IsTextObject = true } },
                new FieldObject { Name = "Amount", Bounds = new(3000, 0, 1440, 240), FieldName = "Amount", Format = format }] }]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        XElement Style(string name) => doc.Descendants(ns + "Textbox")
            .Single(t => (string?)t.Attribute("Name") == name).Element(ns + "Style")!;

        Assert.Multiple(() =>
        {
            Assert.That(Points((string?)Style("Letter").Element(ns + "LineHeight")), Is.EqualTo(pitch).Within(1e-9));
            Assert.That(Points((string?)Style("Amount").Element(ns + "LineHeight")), Is.EqualTo(pitch).Within(1e-9));
            Assert.That(Points((string?)Style("Letter").Element(ns + "PaddingTop")), Is.EqualTo(textTop).Within(1e-9));
            Assert.That(Points((string?)Style("Amount").Element(ns + "PaddingTop")), Is.EqualTo(0.85).Within(1e-9));
        });
    }

    // The text before a field is known, and breaks as it would without the field: "Wit" goes to
    // the second line, whether the text is plain or, in two fonts, written as html.
    [TestCase(false)]
    [TestCase(true)]
    public void TextWithAField_BreaksTheLinesBeforeItWhereHintedWidthsSay(bool inRuns)
    {
        const string text = Words + " {@Name}";
        var box = Letter(text, HorizontalAlignment.Justify,
            inRuns ? [new(text[..^7], "Arial", 10, false, false, false), new("{@Name}", "Arial", 10, true, false, false)] : []);
        double room = 150 - Points((string?)box.Element(box.Name.Namespace + "Custom")?.Element(box.Name.Namespace + "WrapInset"));
        double drawn = RdlConverter.EmPointsFor("Arial", 10);

        Assert.Multiple(() =>
        {
            Assert.That(room, Is.GreaterThan(TextWidths.Points("Arial", drawn, false, false, "Wim Wow Wax Wig Wad Wok")!.Value));
            Assert.That(room, Is.LessThan(TextWidths.Points("Arial", drawn, false, false, "Wim Wow Wax Wig Wad Wok Wit")!.Value));
        });
    }

    // In a 200-pixel box Crystal ends the second line before "trees", with which it would be
    // too wide in pixels; but at 13 pixels to the em its "t", "s" and spaces are hinted wide
    // and the first line's "r" and "w" narrow, and by design widths the first line is wider
    // still. No one room breaks both, so "trees" is joined to the word after it, and the two
    // do not fit.
    [TestCase(HorizontalAlignment.Left)]
    [TestCase(HorizontalAlignment.Justify)]
    public void ALineTheRoomWouldNotEnd_EndsByJoiningTheNextWords(HorizontalAlignment align) =>
        Assert.That(Value(Letter("garden willow old their before down to a foxes anyone all coop so trees missing near", align)),
            Is.EqualTo("garden willow old their before down to a foxes anyone all coop so trees\u00A0missing near"));

    // The same where the next line is the last and one word long: there is nothing to join it
    // to, so a line break ends the line. A justified line is not spread before a line break, so
    // there the word is left to fall where it fits.
    [TestCase(HorizontalAlignment.Left, "his\" & Chr(10) & \"gate")]
    [TestCase(HorizontalAlignment.Justify, "his gate")]
    public void ALastWordTheRoomWouldKeep_IsBrokenBefore(HorizontalAlignment align, string end) =>
        Assert.That(Value(Letter("open down garden coop roof willow trees sat was hens a back his gate", align)),
            Does.Contain(end));

    private static string? Value(XElement box) => (string?)box.Element(box.Name.Namespace + "Value");

    private static XElement Letter(string text, HorizontalAlignment align, params TextRun[] runs)
    {
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [
                new TextObject { Name = "Letter", Bounds = new(0, 0, 3000, 1440), Text = text, Runs = runs,
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 10, HAlign = align } }] }]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        return doc.Descendants(doc.Root!.Name.Namespace + "Textbox").Single(t => (string?)t.Attribute("Name") == "Letter");
    }

    private static double Points(string? value) =>
        value is null ? 0 : double.Parse(value.TrimEnd('p', 't'), CultureInfo.InvariantCulture);

    private static readonly string[] Families =
        ["Arial", "Arial Black", "Calibri", "Courier New", "Tahoma", "Times New Roman", "Verdana"];

    private static IEnumerable<TestCaseData> Faces() =>
        from family in Families
        from style in new[] { (false, false), (true, false), (false, true), (true, true) }
        select new TestCaseData(family, style.Item1, style.Item2)
            .SetName($"Advances {family}{(style.Item1 ? " Bold" : "")}{(style.Item2 ? " Italic" : "")}");

    // The table against GDI's own GetTextExtentPoint32, character by character at every em
    // it holds (Arial's run on to a printer's sizes). Windows only, and per family only where
    // the font is installed.
    [TestCaseSource(nameof(Faces))]
    public void HintedAdvances_AreGdisOwn(string family, bool bold, bool italic)
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI is Windows-only");
        Assume.That(Gdi.FaceFor(family), Is.EqualTo(family).IgnoreCase, $"{family} is not installed");

        var wrong = new List<string>();
        for (int ppem = GdiAdvances.FirstPpem; ppem <= 300; ppem++)
            for (char c = ' '; c <= '~'; c++)
            {
                if (GdiAdvances.Pixels(family, bold, italic, ppem, c.ToString()) is not int ours)
                    continue;
                int gdi = Gdi.Width(family, ppem, bold, italic, c.ToString());
                if (ours != gdi)
                    wrong.Add($"{ppem}px '{c}': {ours} against {gdi}");
            }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} differ, among them {string.Join("; ", wrong.Take(5))}");
    }

    private static class Gdi
    {
        private static readonly object Gate = new();
        private static readonly IntPtr Dc = CreateCompatibleDC(IntPtr.Zero);

        internal static int Width(string family, int ppem, bool bold, bool italic, string text)
        {
            lock (Gate)
            {
                var font = CreateFontW(-ppem, 0, 0, 0, bold ? 700 : 400, italic ? 1u : 0u, 0, 0, 1, 0, 0, 0, 0, family);
                var old = SelectObject(Dc, font);
                GetTextExtentPoint32W(Dc, text, text.Length, out var size);
                SelectObject(Dc, old);
                DeleteObject(font);
                return size.cx;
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

        [StructLayout(LayoutKind.Sequential)] private struct Size { public int cx, cy; }
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFontW(int h, int w, int esc, int ori, int weight, uint italic, uint ul, uint so, uint cs, uint op, uint cp, uint q, uint pf, string face);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern bool GetTextExtentPoint32W(IntPtr dc, string s, int n, out Size size);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern int GetTextFaceW(IntPtr dc, int n, [Out] char[] name);
    }
}
