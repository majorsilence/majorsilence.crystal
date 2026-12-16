using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Crystal draws a box's lines inside its bounds and a line down the page to the right of its
/// place, where the engine centres every line on the edge given it. The item is written half
/// the line's width in, so that the ink lands where Crystal's does.
/// </summary>
[TestFixture]
public class BoxLinePlacementTests
{
    private static XElement Shape(ShapeObject shape)
    {
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }],
            Sections = [
                new Section { Type = SectionType.PageHeader, HeightTwips = 1600, Objects = [shape] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "Amt", FieldName = "Amount", Bounds = new(0, 0, 1440, 240) }] }]
        };
        return XDocument.Parse(new RdlConverter().Convert(report)).Descendants()
            .Single(e => (string?)e.Attribute("Name") == shape.Name);
    }

    private static double[] Place(XElement item) => new[] { "Left", "Top", "Width", "Height" }
        .Select(n => item.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value ?? "0pt")
        .Select(v => Math.Round(double.Parse(v[..^2], CultureInfo.InvariantCulture) * (v.EndsWith("pt") ? 20 : 1440), 0)).ToArray();

    // The second header holds nothing but the box's last 400 twips. Written out only where it
    // had an object of its own, it left the box open at the bottom of the first.
    [TestCase(SectionType.PageHeader)]
    [TestCase(SectionType.ReportHeader)]
    [TestCase(SectionType.GroupHeader)]
    public void ABoxEndingInAnEmptySection_IsClosedThere(SectionType type)
    {
        var end = new Section { Type = type, HeightTwips = 600 };
        var box = new BoxObject { Name = "Frame", Bounds = new(1440, 200, 4000, 1800), Format = Lines(20),
            EndSection = end, EndBottomTwips = 400 };
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" },
                new DatabaseField { Name = "Owner", ColumnName = "Owner", DataType = "String" }],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Owner" }],
            Sections = [
                new Section { Type = type, HeightTwips = 1600, Objects = [box, new TextObject { Name = "Title", Text = "Amounts", Bounds = new(1600, 400, 1440, 240) }] },
                end,
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "Amt", FieldName = "Amount", Bounds = new(0, 0, 1440, 240) }] }]
        };
        var pieces = XDocument.Parse(new RdlConverter().Convert(report)).Descendants()
            .Where(e => (string?)e.Attribute("Name") is { } n && n.StartsWith("Frame") && !n.EndsWith("_NoRows")).ToList();
        string? Edge(XElement piece, string side) =>
            piece.Descendants().First(e => e.Name.LocalName == "BorderStyle").Elements().FirstOrDefault(e => e.Name.LocalName == side)?.Value;

        Assert.That(pieces.Select(p => (Edge(p, "Top"), Edge(p, "Bottom"))), Is.EqualTo(new[] { ((string?)null, (string?)"None"), ("None", null) }));
        Assert.That(Place(pieces[1])[3], Is.EqualTo(390)); // less half the line at the bottom
    }

    private static ObjectFormat Lines(int width, byte style = 1, string? fill = null) => new()
    {
        BorderLeft = style, BorderRight = style, BorderTop = style, BorderBottom = style, BorderWidthTwips = width, BackColor = fill
    };

    [TestCase(20, 10)]
    [TestCase(40, 20)]
    public void ABoxsLines_LieInsideItsBounds(int width, int half)
    {
        var box = Shape(new BoxObject { Name = "Frame", Bounds = new(1440, 200, 4000, 800), Format = Lines(width) });

        Assert.That(Place(box), Is.EqualTo(new double[] { 1440 + half, 200 + half, 4000 - 2 * half, 800 - 2 * half }));
    }

    // Its border records nothing, and the line drawn is the 1pt one.
    [Test]
    public void ABoxWithNoBorderRecorded_IsSetInByHalfAPoint()
    {
        var box = Shape(new BoxObject { Name = "Frame", Bounds = new(1440, 200, 4000, 800) });

        Assert.That(Place(box), Is.EqualTo(new double[] { 1450, 210, 3980, 780 }));
    }

    [Test]
    public void AFilledBoxWithNoLine_FillsItsBounds()
    {
        var box = Shape(new BoxObject { Name = "Frame", Bounds = new(1440, 200, 4000, 800), Format = Lines(20, 0, "#C0C0C0") });

        Assert.That(Place(box), Is.EqualTo(new double[] { 1440, 200, 4000, 800 }));
    }

    [Test]
    public void ALineDownThePage_HasItsLeftEdgeAtItsPlace()
    {
        var line = Shape(new LineObject { Name = "Rule", Bounds = new(1440, 200, 0, 800), Format = Lines(20) });

        Assert.That(Place(line), Is.EqualTo(new double[] { 1450, 200, 0, 800 }));
    }
}
