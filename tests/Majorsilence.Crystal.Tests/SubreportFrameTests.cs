using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// The border Crystal draws round a subreport: outside its bounds, as a field's is, with what the
/// subreport prints left where it was.
/// </summary>
[TestFixture]
public class SubreportFrameTests
{
    private static (string[] Frame, string[] Inside) Place(int edges)
    {
        var child = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 240,
                Objects = [new TextObject { Name = "Caption", Text = "Taxes", Bounds = new(0, 0, 1440, 240) }] }]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }],
            Sections =
            [
                new Section { Type = SectionType.ReportHeader, HeightTwips = 960, Objects =
                    [new SubreportObject { Name = "Taxes", SubreportName = "Taxes", Bounds = new(720, 240, 4320, 480), Report = child,
                        Format = new ObjectFormat { BorderLeft = (byte)edges, BorderRight = (byte)edges, BorderTop = (byte)edges, BorderBottom = (byte)edges } }] },
                new Section { Type = SectionType.Details, HeightTwips = 240,
                    Objects = [new FieldObject { FieldName = "Amount", Bounds = new(0, 0, 1440, 240) }] }
            ]
        }));
        var inside = doc.Descendants().Single(e => e.Name.LocalName == "Subreport");
        var frame = inside.Parent!.Parent!;
        // The frame's place in the section, through the Rectangle that gives it room to grow.
        var room = frame.Parent!.Parent!;
        double Points(XElement e, string n) => double.Parse(
            e.Elements().First(c => c.Name.LocalName == n).Value.Replace("pt", ""), System.Globalization.CultureInfo.InvariantCulture);
        string Pt(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        return ([Pt(Points(room, "Left") + Points(frame, "Left")), Pt(Points(room, "Top") + Points(frame, "Top")),
                Pt(Points(frame, "Width")), Pt(Points(frame, "Height"))],
            [Pt(Points(inside, "Left")), Pt(Points(inside, "Top"))]);
    }

    // 720,240 to 5040,720: the middle of a 1pt line is 1.5pt outside.
    [Test]
    public void ASubreportsBorder_IsOutsideItsBounds()
    {
        var (frame, inside) = Place(1);

        Assert.That(frame, Is.EqualTo(new[] { "34.5", "10.5", "219", "27" }));
        Assert.That(inside, Is.EqualTo(new[] { "1.5", "1.5" }), "what it prints stays where it was");
    }

    [Test]
    public void ASubreportWithNoBorder_IsAtItsBounds()
    {
        var (frame, inside) = Place(0);

        Assert.That(frame, Is.EqualTo(new[] { "36", "12", "216", "24" }));
        Assert.That(inside, Is.EqualTo(new[] { "0", "0" }));
    }

    // The leftmost thing in the table its section prints in. Under a report footer that prints
    // free-form the table starts at the border, so neither the border nor what the subreport
    // prints moves. A group's footer may place it in a cell, at the cell's edge, so there the
    // table starts where it did.
    [TestCase(SectionType.ReportFooter, 34.5)]
    [TestCase(SectionType.GroupFooter, 36)]
    public void ASubreportAtTheTablesLeftEdge_PrintsWhereItWas(SectionType footer, double frameLeft)
    {
        var child = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 240,
                Objects = [new TextObject { Name = "Caption", Text = "Taxes", Bounds = new(0, 0, 1440, 240) }] }]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" },
                new DatabaseField { Name = "Owner", ColumnName = "Owner", DataType = "String" }],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Owner" }],
            Sections =
            [
                new Section { Type = SectionType.GroupHeader, HeightTwips = 240, GroupLevel = 0 },
                new Section { Type = SectionType.Details, HeightTwips = 240,
                    Objects = [new FieldObject { FieldName = "Amount", Bounds = new(720, 0, 1440, 240) }] },
                new Section { Type = footer, HeightTwips = 960, GroupLevel = 0, Objects =
                    [new FieldObject { Name = "Last", FieldName = "Owner", Bounds = new(1440, 0, 1440, 240) }, new SubreportObject { Name = "Taxes", SubreportName = "Taxes", Bounds = new(720, 240, 4320, 480), Report = child,
                        Format = new ObjectFormat { BorderLeft = 1, BorderRight = 1, BorderTop = 1, BorderBottom = 1 } }] }
            ]
        }));
        // The first of two: the pass for a report without records is written after it.
        var inside = doc.Descendants().First(e => e.Name.LocalName == "Subreport");
        var frame = inside.Parent!.Parent!;
        static double Left(XElement e) => e.AncestorsAndSelf()
            .Select(a => a.Elements().FirstOrDefault(c => c.Name.LocalName == "Left")?.Value)
            .Sum(v => v is null ? 0 : double.Parse(v.Replace("pt", ""), System.Globalization.CultureInfo.InvariantCulture));

        Assert.That(Left(frame), Is.EqualTo(frameLeft).Within(0.01));
        Assert.That(Left(inside), Is.EqualTo(36).Within(0.01));
    }
}
