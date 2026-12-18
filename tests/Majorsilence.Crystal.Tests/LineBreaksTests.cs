using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A field's text is not known when the report is converted, so the engine is given what
/// Crystal breaks its lines by: the font's widths in whole pixels of the device, the object's
/// width in the same, and how much lower it is drawn when it prints more than one line.
/// </summary>
[TestFixture]
public class LineBreaksTests
{
    private static (XElement Box, XElement Report) Convert(ReportObject obj, string? printer = null, string type = "String",
        int? resolution = null)
    {
        var report = new ReportDefinition
        {
            PrinterName = printer, PrinterResolution = resolution,
            Fields = [new DatabaseField { Name = "Lines.Note", ColumnName = "Note", TableName = "Lines", DataType = type }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [obj] }]
        };
        var root = XDocument.Parse(new RdlConverter().Convert(report)).Root!;
        var ns = root.Name.Namespace;
        return (root.Descendants(ns + "Details").Single().Descendants(ns + "Textbox").First(), root);
    }

    private static FieldObject Note(int width, ObjectFormat format, int left = 0) =>
        new() { Name = $"Note{left}", FieldName = "Note", Bounds = new(left, 0, width, 210), Format = format };

    private static readonly ObjectFormat Growing = new() { FontName = "Arial", FontSize = 8, CanGrow = true };

    private static XElement? LineBreaks(XElement box) =>
        box.Element(box.Name.Namespace + "Custom")?.Element(box.Name.Namespace + "LineBreaks");

    // The width the named font of the report gives text, as the engine adds it up.
    private static int Units(XElement report, string font, string text)
    {
        var ns = report.Name.Namespace;
        var table = report.Element(ns + "Custom")!.Elements(ns + "LineBreakFont").Single(f => (string?)f.Attribute("Name") == font);
        var widths = table.Elements(ns + "Width")
            .SelectMany(w => ((string)w.Attribute("Characters")!).Select(c => (c, (int)w.Attribute("Units")!))).ToDictionary();
        var kerns = table.Elements(ns + "Kern")
            .SelectMany(k => ((string)k.Attribute("Pairs")!).Chunk(2).Select(p => (new string(p), (int)k.Attribute("Units")!))).ToDictionary();
        return text.Sum(c => widths[c]) + text.Zip(text.Skip(1), (a, b) => kerns.GetValueOrDefault($"{a}{b}")).Sum();
    }

    // A pair with a full stop or a comma in it is left as wide as its letters, as Crystal seems
    // to measure it (GdiKerning.MeasuredPixels): "y." closes up by a pixel in GDI.
    // For no printer: 11 pixels to the em at 96 dpi, and 9,940 twips are 663 pixels.
    [Test]
    public void AGrowingField_BreaksByTheScreensPixels()
    {
        var (box, report) = Convert(Note(9940, Growing));
        var breaks = LineBreaks(box)!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)breaks.Attribute("Font"), Is.EqualTo("Arial 11"));
            Assert.That((string?)breaks.Attribute("Width"), Is.EqualTo("663"));
            foreach (string text in new[] { "Total Amount", "AVENUE To Way, 1-2", "Wim Wow", "Ave. P., Roy. Way", "caf\u00E9 \u2013 \u20AC5" })
                Assert.That(Units(report, "Arial 11", text), Is.EqualTo(GdiAdvances.KernedPixels("Arial", false, false, 11, text)), text);
        });
    }

    // For a printer: 67 pixels to the em at 600 dpi, where the runtime keeps "Total Amount" on
    // one line in a box 392 pixels wide: 389 kerned, 400 without.
    [Test]
    public void AGrowingFieldOfAReportForAPrinter_BreaksByThePrintersPixels()
    {
        var (box, report) = Convert(Note(941, Growing), printer: "Laser");
        var breaks = LineBreaks(box)!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)breaks.Attribute("Font"), Is.EqualTo("Arial 67"));
            Assert.That((string?)breaks.Attribute("Width"), Is.EqualTo("392"));
            Assert.That(Units(report, "Arial 67", "Total Amount"), Is.EqualTo(389));
        });
    }

    // The runtime draws a no-printer report's Arial 8 field 1.05pt lower when it prints two lines.
    // One line is all a field limited to one has.
    [Test]
    public void AField_IsDrawnLowerWhenItPrintsMoreThanOneLine()
    {
        Assert.Multiple(() =>
        {
            Assert.That((string?)LineBreaks(Convert(Note(1440, Growing)).Box)!.Attribute("Drop"), Is.EqualTo("1.05pt"));
            Assert.That(LineBreaks(Convert(Note(1440, Growing with { MaxLines = 1 })).Box)?.Attribute("Drop"), Is.Null);
        });
    }

    // On a printer the field's baseline is in twips and a text object's in whole pixels at the
    // printer's resolution, so how far apart they are, and which is lower, depends on it.
    [TestCase(300)]
    [TestCase(600)]
    [TestCase(1200)]
    public void ThePrintersResolution_DecidesHowMuchLower(int dpi)
    {
        var format = Growing with { FontSize = 10 };
        int expected = RdlConverter.FirstBaselineTwips("Arial", 10, false, false, textObject: true, dpi)!.Value
            - RdlConverter.FirstBaselineTwips("Arial", 10, false, false, textObject: false, dpi)!.Value;
        string? drop = (string?)LineBreaks(Convert(Note(1440, format), "Laser", resolution: dpi).Box)!.Attribute("Drop");

        TestContext.Out.WriteLine($"{dpi}: {expected} twips, {drop}");
        Assert.That(drop is null ? 0 : double.Parse(drop[..^2], System.Globalization.CultureInfo.InvariantCulture) * 20,
            Is.EqualTo(expected).Within(0.01));
    }

    // A text object in more than one font, or justified with a value in it, is written as html, and
    // the engine breaks it once it has the values: by the font most of it is in, the other runs
    // naming their own, with the pixels of an inch for its indents.
    [TestCase(HorizontalAlignment.Left, true, null, "96", "Arial 13", "200")]
    [TestCase(HorizontalAlignment.Left, true, "Laser", "600", "Arial 83", "1250")]
    [TestCase(HorizontalAlignment.Justify, false, null, "96", "Arial 13", "200")]
    public void TextTheEngineSets_IsBrokenByIt(HorizontalAlignment align, bool inRuns, string? printer, string dpi, string font, string width)
    {
        var (box, report) = Convert(Letter(align, inRuns), printer);
        var ns = box.Name.Namespace;
        var breaks = LineBreaks(box)!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)box.Element(ns + "Style")!.Element(ns + "Format"), Is.EqualTo("html"));
            Assert.That((string?)breaks.Attribute("Font"), Is.EqualTo(font));
            Assert.That((string?)breaks.Attribute("Width"), Is.EqualTo(width));
            Assert.That((string?)breaks.Attribute("UnitsPerInch"), Is.EqualTo(dpi));
            Assert.That(breaks.Attribute("Drop"), Is.Null);
            Assert.That(report.Descendants(ns + "LineBreakFont").Select(f => (string?)f.Attribute("Name")),
                Is.EquivalentTo(inRuns ? new[] { font, font + " Bold" } : [font]));
            Assert.That(((string?)box.Element(ns + "Value"))!.Contains($"line-break-font:{font} Bold"), Is.EqualTo(inRuns));
            Assert.That(((string?)box.Element(ns + "Value"))!, Does.Not.Contain($"line-break-font:{font}\""));
        });
    }

    // Justified text whose words are all known is broken here, and stays plain.
    [Test]
    public void JustifiedTextWithNoValue_StaysPlain()
    {
        var text = Letter(HorizontalAlignment.Justify, false);
        text.Text = "Dear customer, the balance of your account is now due";
        var box = Convert(text).Box;

        Assert.That(LineBreaks(box), Is.Null);
        Assert.That((string?)box.Element(box.Name.Namespace + "Style")!.Element(box.Name.Namespace + "Format"), Is.Not.EqualTo("html"));
    }

    private static TextObject Letter(HorizontalAlignment align, bool inRuns)
    {
        const string text = "Dear {Lines.Note}, the balance of your account is now due";
        return new TextObject { Name = "Letter", Text = inRuns ? text + " today" : text, Bounds = new(0, 0, 3000, 1440),
            Runs = inRuns ? [new(text, "Arial", 10, false, false, false), new(" today", "Arial", 10, true, false, false)] : [],
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true, HAlign = align } };
    }

    // A text object in one font has its lines broken as it is converted (CrystalLines), not by
    // the engine.
    [Test]
    public void ATextObject_IsBrokenHere()
    {
        var text = new TextObject { Name = "Note1", Text = "Note: {Lines.Note}", Bounds = new(0, 0, 1440, 210),
            Format = Growing with { IsTextObject = true } };
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Lines.Note", ColumnName = "Note", TableName = "Lines", DataType = "String" }],
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Objects = [text] }]
        };

        Assert.That(new RdlConverter().Convert(report), Does.Not.Contain("LineBreak"));
    }

    // A label's cell has a fixed height its field may not grow, and the field's lines run on
    // down it: they are placed as several lines are.
    [Test]
    public void AFieldInALabelOfFixedHeight_IsDrawnLowerToo()
    {
        var report = new ReportDefinition
        {
            DetailColumns = new DetailColumns { WidthTwips = 5000, HeightTwips = 2880 },
            Fields = [new DatabaseField { Name = "Lines.Note", ColumnName = "Note", TableName = "Lines", DataType = "String" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [Note(1440, Growing)] }]
        };
        var root = XDocument.Parse(new RdlConverter().Convert(report)).Root!;
        var box = root.Descendants(root.Name.Namespace + "Details").Single().Descendants(root.Name.Namespace + "Textbox").First();

        Assert.Multiple(() =>
        {
            Assert.That((string?)box.Element(root.Name.Namespace + "CanGrow"), Is.EqualTo("false"));
            Assert.That((string?)LineBreaks(box)!.Attribute("Drop"), Is.EqualTo("1.05pt"));
        });
    }

    // Each font is written once, by its style and its pixels.
    [Test]
    public void EachFont_IsWrittenOnce()
    {
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Lines.Note", ColumnName = "Note", TableName = "Lines", DataType = "String" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects =
            [
                Note(1440, Growing),
                Note(1440, Growing, 1440),
                Note(1440, Growing with { Bold = true }, 2880),
            ] }]
        };
        var root = XDocument.Parse(new RdlConverter().Convert(report)).Root!;
        var ns = root.Name.Namespace;

        Assert.That(root.Element(ns + "Custom")!.Elements(ns + "LineBreakFont").Select(f => (string?)f.Attribute("Name")),
            Is.EqualTo(new[] { "Arial 11", "Arial 11 Bold" }));
    }

    private static IEnumerable<TestCaseData> OtherwiseBroken()
    {
        yield return new TestCaseData(Growing with { HAlign = HorizontalAlignment.Justify }, "String").SetArgDisplayNames("justified");
        yield return new TestCaseData(Growing with { InterpretsHtml = true }, "String").SetArgDisplayNames("html");
        yield return new TestCaseData(Growing with { CanGrow = false }, "String").SetArgDisplayNames("may not grow");
        yield return new TestCaseData(Growing with { FontSizeFormula = "if {Lines.Note} = \"x\" then 12 else 8" }, "String").SetArgDisplayNames("size by formula");
        yield return new TestCaseData(Growing with { FontName = "Nowhere Sans" }, "String").SetArgDisplayNames("unknown font");
        yield return new TestCaseData(Growing, "Float64").SetArgDisplayNames("number");
    }

    // What prints on one line has none to break, and justified and html text, a size that
    // changes by the record and a font whose widths are not held are left to the engine.
    [TestCaseSource(nameof(OtherwiseBroken))]
    public void OtherText_IsLeftAsItWas(ObjectFormat format, string type)
    {
        var (box, report) = Convert(Note(1440, format), type: type);

        Assert.Multiple(() =>
        {
            Assert.That(LineBreaks(box), Is.Null);
            Assert.That(report.Descendants(report.Name.Namespace + "LineBreakFont"), Is.Empty);
        });
    }
}
