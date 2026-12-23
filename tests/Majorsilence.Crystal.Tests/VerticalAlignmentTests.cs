using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// An object set to stand in the middle of its box or at its foot. Crystal places its lines as
/// a block at their pitch, an empty line that ends the text included, and starts lines taller
/// than the box at its top.
/// </summary>
[TestFixture]
public class VerticalAlignmentTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    // ── The record ─────────────────────────────────────────────────────────────────────

    // An object properties record (tag 253) whose tag-252 child gives the vertical alignment.
    private static TslvRecord Properties(byte vertical)
    {
        byte[] inner = [0, 1, 0, vertical, 0, 1, 0, 0, 0, 0, 0, 0];
        return new() { Tag = 253, Data = [0xE0, 0xFC, 0, 0, 0, 0, 0, (byte)inner.Length, .. inner.Select(b => (byte)(b ^ 0xFC))] };
    }

    private static List<TslvRecord> Label(byte vertical, params string[] paragraphs)
    {
        var records = new List<TslvRecord> { new() { Tag = 165 } };
        foreach (string text in paragraphs)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text + "\0");
            records.Add(new() { Tag = 192, Data = new byte[23] });
            records.Add(new() { Tag = 194, Data = [0, 0, 0, (byte)bytes.Length, .. bytes] });
            records.Add(new() { Tag = 193 });
        }
        records.Add(Properties(vertical));
        records.Add(new() { Tag = 166 });
        return records;
    }

    [TestCase((byte)6, VerticalAlignment.Top)]
    [TestCase((byte)7, VerticalAlignment.Middle)]
    [TestCase((byte)8, VerticalAlignment.Bottom)]
    public void AnObjectsVerticalAlignment_IsRead(byte code, VerticalAlignment expected) =>
        Assert.That(RptParser.TextObjectFrom(Label(code, "Year"))!.Format.VAlign, Is.EqualTo(expected));

    [Test]
    public void EmptyParagraphsAfterTheText_AreCounted()
    {
        var text = RptParser.TextObjectFrom(Label(7, "Amount", "", ""))!;

        Assert.Multiple(() =>
        {
            Assert.That(text.Text, Is.EqualTo("Amount"));
            Assert.That(text.EmptyLinesAfter, Is.EqualTo(2));
        });
    }

    // ── Where the lines stand ──────────────────────────────────────────────────────────

    private static TextObject Text(string text, VerticalAlignment align, int height, int emptyAfter = 0, params TextRun[] runs) => new()
    {
        Name = "Label", Text = text, Bounds = new(0, 0, 3000, height), EmptyLinesAfter = emptyAfter, Runs = runs,
        Format = new ObjectFormat { FontName = "Arial", FontSize = 8, VAlign = align, IsTextObject = true },
    };

    private static List<XElement> Textboxes(ReportObject obj) =>
        XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 2000, Objects = [obj] }],
        })).Descendants(Rdl + "Textbox").Where(t => ((string)t.Attribute("Name")!).StartsWith("Label")).ToList();

    private static double Points(XElement item, string element) =>
        double.Parse(((string?)item.Element(Rdl + element) ?? "0pt").Replace("pt", ""), System.Globalization.CultureInfo.InvariantCulture);

    private static XElement Style(ReportObject obj) => Textboxes(obj)[0].Element(Rdl + "Style")!;

    // How much lower the first line stands than one set at the top of the box, in points.
    private static double Lowered(string text, VerticalAlignment align, int height, int emptyAfter = 0) =>
        Points(Style(Text(text, align, height, emptyAfter)), "PaddingTop")
        - Points(Style(Text(text, VerticalAlignment.Top, height, emptyAfter)), "PaddingTop");

    private static double Pitch => Points(Style(Text("Year", VerticalAlignment.Top, 465)), "LineHeight");

    [TestCase("Year", 1)]
    [TestCase("Total\nMonths", 2)]
    public void LinesInTheMiddle_LeaveHalfTheRoomAboveThem(string text, int lines) =>
        Assert.That(Lowered(text, VerticalAlignment.Middle, 465), Is.EqualTo((23.25 - lines * Pitch) / 2).Within(0.06));

    [Test]
    public void LinesAtTheFoot_LeaveAllTheRoomAboveThem() =>
        Assert.That(Lowered("Year", VerticalAlignment.Bottom, 465), Is.EqualTo(23.25 - Pitch).Within(0.06));

    [Test]
    public void AnEmptyLineAfterTheText_IsOneOfTheLines() =>
        Assert.That(Lowered("Amount", VerticalAlignment.Middle, 690, emptyAfter: 1), Is.EqualTo((34.5 - 2 * Pitch) / 2).Within(0.06));

    [TestCase(VerticalAlignment.Middle)]
    [TestCase(VerticalAlignment.Bottom)]
    public void LinesTallerThanTheBox_StartAtItsTop(VerticalAlignment align) =>
        Assert.That(Lowered("One\nTwo", align, 465, emptyAfter: 2), Is.Zero);

    // What the padding takes from the box is what it took: the lines that print are counted by it.
    [TestCase(VerticalAlignment.Middle)]
    [TestCase(VerticalAlignment.Bottom)]
    public void TheRoomForLines_IsUnchanged(VerticalAlignment align)
    {
        static double Both(XElement style) => Points(style, "PaddingTop") + Points(style, "PaddingBottom");

        Assert.Multiple(() =>
        {
            Assert.That(Both(Style(Text("Year", align, 465))), Is.EqualTo(Both(Style(Text("Year", VerticalAlignment.Top, 465)))).Within(0.06));
            Assert.That(Both(Style(Text("{Name}", align, 690))), Is.EqualTo(Both(Style(Text("{Name}", VerticalAlignment.Top, 690)))).Within(0.06));
        });
    }

    // A value may make any number of lines, so the engine places them. It centres the letters
    // of the lines, ascent and descent, and the padding puts the block's first baseline where
    // Crystal has it: for one line, as far down as half the room at the line's pitch.
    [Test]
    public void AValueOfUnknownLines_IsPlacedByTheEngine()
    {
        var style = Style(Text("{Name}", VerticalAlignment.Middle, 690));
        double top = Points(style, "PaddingTop"), bottom = Points(style, "PaddingBottom");
        double letters = Points(style, "FontSize") * (1854 + 434) / 2048;
        double engineTop = top + (34.5 - top - bottom - letters) / 2;
        double atTop = Points(Style(Text("{Name}", VerticalAlignment.Top, 690)), "PaddingTop");

        Assert.Multiple(() =>
        {
            Assert.That((string?)style.Element(Rdl + "VerticalAlign"), Is.EqualTo("Middle"));
            Assert.That(engineTop - atTop, Is.EqualTo((34.5 - Pitch) / 2).Within(0.06));
        });
    }

    // A letterhead's name in one size over its address in another is written as a textbox for
    // each, and they stand in the box together.
    [Test]
    public void LinesInTwoSizes_MoveTogether()
    {
        TextRun[] runs = [new("Town Office", "Arial", 14, true, false, false), new("\n1 Main Street\nTel 555-0100", "Arial", 8, false, false, false)];
        List<double> Tops(VerticalAlignment align) =>
            Textboxes(Text(string.Concat(runs.Select(r => r.Text)), align, 1155, 0, runs)).Select(t => Points(t, "Top")).ToList();
        var top = Tops(VerticalAlignment.Top);
        var middle = Tops(VerticalAlignment.Middle);

        Assert.That(middle, Has.Count.EqualTo(2));
        double printed = top[1] - top[0] + 2 * Pitch;
        Assert.Multiple(() =>
        {
            Assert.That(middle[0] - top[0], Is.EqualTo((57.75 - printed) / 2).Within(0.06));
            Assert.That(middle[1] - top[1], Is.EqualTo(middle[0] - top[0]).Within(0.06));
        });
    }
}
