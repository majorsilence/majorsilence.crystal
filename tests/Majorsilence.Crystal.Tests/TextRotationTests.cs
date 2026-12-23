using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// An object with a text rotation: a table's title set up its left side. Crystal prints it as
/// one line along the height of its box, where it was broken between its letters across the
/// narrow width of the box, one letter to a line.
/// </summary>
[TestFixture]
public class TextRotationTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    [TestCase(0, 0)]
    [TestCase(90, 90)]
    [TestCase(270, 270)]
    [TestCase(45, 0)]
    public void AnObjectsRotation_IsRead(int stored, int expected)
    {
        byte[] inner = [0, 1, 0, 6, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, (byte)(stored >> 8), (byte)stored, 0, 0];
        var text = RptParser.TextObjectFrom(
        [
            new() { Tag = 165 }, new() { Tag = 192, Data = new byte[23] },
            new() { Tag = 194, Data = [0, 0, 0, 5, .. "Side\0"u8] }, new() { Tag = 193 },
            new() { Tag = 253, Data = [0xE0, 0xFC, 0, 0, 0, 0, 0, (byte)inner.Length, .. inner.Select(b => (byte)(b ^ 0xFC))] },
            new() { Tag = 166 },
        ])!;

        Assert.That(text.Format.TextRotation, Is.EqualTo(expected));
    }

    private static XElement Label(int rotation)
    {
        var label = new TextObject
        {
            Name = "Label", Text = "SCHEDULE", Bounds = new(100, 0, 225, 1905),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 9, Bold = true, HAlign = HorizontalAlignment.Center, TextRotation = rotation, IsTextObject = true },
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 2000, Objects = [label] }],
        };
        return XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Textbox").Single(t => (string?)t.Attribute("Name") == "Label");
    }

    private static double Points(XElement style, string element) =>
        double.Parse(((string?)style.Element(Rdl + element) ?? "0pt").Replace("pt", ""), CultureInfo.InvariantCulture);

    // Up the page for 90 degrees and down it for 270, whole, along the whole height of the box,
    // its baseline as far from the edge the letters' tops face as an upright line's from the top.
    [TestCase(90, "tb-lr", "PaddingLeft", "PaddingRight")]
    [TestCase(270, "tb-rl", "PaddingRight", "PaddingLeft")]
    public void ALabelOnItsSide_IsOneLineAlongItsBox(int rotation, string mode, string near, string far)
    {
        var label = Label(rotation);
        var style = label.Element(Rdl + "Style")!;
        double em = Points(style, "FontSize");
        double ascent = RdlConverter.FirstBaselineTwips("Arial", 9, true, false, true, 96)!.Value / 20.0;

        Assert.Multiple(() =>
        {
            Assert.That((string?)label.Element(Rdl + "Value"), Is.EqualTo("SCHEDULE"));
            Assert.That((string?)style.Element(Rdl + "WritingMode"), Is.EqualTo(mode));
            Assert.That((string?)style.Element(Rdl + "TextAlign"), Is.EqualTo("Center"));
            Assert.That(Points(style, "PaddingTop"), Is.Zero);
            Assert.That(Points(style, "PaddingBottom"), Is.Zero);
            Assert.That(Points(style, far), Is.Zero);
            Assert.That(Points(style, near) + 0.8 * em, Is.EqualTo(ascent).Within(0.08));
        });
    }

    // A letterhead set up the page's edge: its name in 15pt, an empty line, and its motto and
    // address in 9pt, at the right.
    private static List<XElement> Letterhead(int rotation, int width = 1500, bool canGrow = false, byte border = 0, string name = "Riverside")
    {
        var letterhead = new TextObject
        {
            Name = "Side", Text = $"{name}\n\nOn the river\n1 Main Street", Bounds = new(300, 0, width, 2900),
            Runs = [new(name, "Arial", 15, true, false, false), new("\n\nOn the river\n1 Main Street", "Arial", 9, false, false, false)],
            Format = new ObjectFormat
            {
                FontName = "Arial", FontSize = 9, HAlign = HorizontalAlignment.Right, TextRotation = rotation, CanGrow = canGrow,
                ForeColor = "#4D4D4D", BorderLeft = border, BorderRight = border, BorderTop = border, BorderBottom = border, IsTextObject = true,
            },
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 3000, Objects = [letterhead] }],
        };
        return [.. XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Textbox")
            .Where(t => ((string?)t.Attribute("Name"))?.StartsWith("Side") == true && !string.IsNullOrWhiteSpace((string?)t.Element(Rdl + "Value")))];
    }

    // How far a line's near edge is from the box's, the left one up the page and the right one down it.
    private static double Across(XElement line, int rotation, double boxRight) =>
        rotation == 90 ? Points(line, "Left") : boxRight - Points(line, "Left") - Points(line, "Width");

    // Crystal sets the lines as it does an upright text's: the first at the edge the letters'
    // tops face, each a pitch past the one before it, in its own font.
    [TestCase(90, "tb-lr")]
    [TestCase(270, "tb-rl")]
    public void ATurnedTextsLines_StandSideBySideEachInItsFont(int rotation, string mode)
    {
        var lines = Letterhead(rotation);
        var styles = lines.Select(l => l.Element(Rdl + "Style")!).ToList();
        var across = lines.Select(l => Across(l, rotation, 90) - (rotation == 90 ? 15 : 0)).ToList();
        double large = Points(styles[0], "LineHeight"), small = Points(styles[1], "LineHeight");

        Assert.Multiple(() =>
        {
            Assert.That(lines.Select(l => (string?)l.Element(Rdl + "Value")), Is.EqualTo(new[] { "Riverside", "On the river", "1 Main Street" }));
            Assert.That(styles.Select(s => (string?)s.Element(Rdl + "WritingMode")), Is.All.EqualTo(mode));
            Assert.That(styles.Select(s => (string?)s.Element(Rdl + "TextAlign")), Is.All.EqualTo("Right"));
            Assert.That(styles.Select(s => (string?)s.Element(Rdl + "Color")), Is.All.EqualTo("#4D4D4D"));
            Assert.That((string?)styles[0].Element(Rdl + "FontWeight"), Is.EqualTo("Bold"));
            Assert.That(styles[1].Element(Rdl + "FontWeight"), Is.Null);
            Assert.That(Points(styles[0], "FontSize"), Is.GreaterThan(Points(styles[1], "FontSize") * 1.5));
            Assert.That(across[0], Is.Zero.Within(0.05));
            Assert.That(across[1], Is.EqualTo(large + small).Within(0.1));
            Assert.That(across[2], Is.EqualTo(large + 2 * small).Within(0.1));
        });
    }

    // The box is 25pt wide: the name's line and the empty one fill it.
    [TestCase(false, 1)]
    [TestCase(true, 3)]
    public void ATurnedLineThatStartsPastTheBoxsEdge_PrintsOnlyWhereItMayGrow(bool canGrow, int printed) =>
        Assert.That(Letterhead(90, 500, canGrow), Has.Count.EqualTo(printed));

    [Test]
    public void ATurnedTextsFrame_IsDrawnOnceAroundTheWholeBox()
    {
        var framed = Letterhead(90, border: 1).Where(l => l.Element(Rdl + "Style")!.Element(Rdl + "BorderStyle") is not null).ToList();

        Assert.That(framed, Has.Count.EqualTo(1));
        Assert.That(Points(framed[0], "Width"), Is.GreaterThanOrEqualTo(75));
    }

    [Test]
    public void AnUprightLabel_HasNoWritingMode() =>
        Assert.That(Label(0).Element(Rdl + "Style")!.Element(Rdl + "WritingMode"), Is.Null);
}
