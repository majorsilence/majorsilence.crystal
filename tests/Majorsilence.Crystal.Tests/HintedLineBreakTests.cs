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

    // Embedded fields leave the text unknown: the room stays the font's average one.
    [Test]
    public void TextWithAField_KeepsTheAverageRoom()
    {
        static string? Inset(string text)
        {
            var report = new ReportDefinition
            {
                Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [
                    new TextObject { Name = "Letter", Bounds = new(0, 0, 3000, 1440), Text = text,
                        Format = new ObjectFormat { FontName = "Arial", FontSize = 10, HAlign = HorizontalAlignment.Justify } }] }]
            };
            var doc = XDocument.Parse(new RdlConverter().Convert(report));
            var ns = doc.Root!.Name.Namespace;
            return (string?)doc.Descendants(ns + "Textbox").Single(t => (string?)t.Attribute("Name") == "Letter")
                .Element(ns + "Custom")?.Element(ns + "WrapInset");
        }

        Assert.That(Inset(Words + " {@Name}"), Is.EqualTo(Inset("an ordinary line of words")));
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
    // it holds. Windows only, and per family only where the font is installed.
    [TestCaseSource(nameof(Faces))]
    public void HintedAdvances_AreGdisOwn(string family, bool bold, bool italic)
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI is Windows-only");
        Assume.That(Gdi.FaceFor(family), Is.EqualTo(family).IgnoreCase, $"{family} is not installed");

        var wrong = new List<string>();
        for (int ppem = GdiAdvances.FirstPpem; ppem <= 40; ppem++)
            for (char c = ' '; c <= '~'; c++)
            {
                int? ours = GdiAdvances.Pixels(family, bold, italic, ppem, c.ToString());
                int gdi = Gdi.Width(family, ppem, bold, italic, c.ToString());
                if (ours is int o && o != gdi)
                    wrong.Add($"{ppem}px '{c}': {o} against {gdi}");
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
