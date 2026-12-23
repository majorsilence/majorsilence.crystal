using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Crystal rounds a box's corners as quarters of the box's corner ellipse: half the ellipse's
/// width along the top and bottom edges and half its height down the sides. The sizes in the
/// corpus tests are the Crystal runtime's own for each file.
/// </summary>
[TestFixture]
public class RoundedBoxTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static ReportDefinition Corpus(string name)
    {
        string path = Path.GetFullPath($"../../../../rpt-corpus/{name}", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, $"{name} not found — run scripts/download-test-rpts.sh");
        var result = RptParser.Parse(path);
        Assert.That(result.Success, Is.True);
        return result.Report!;
    }

    private static ReportDefinition Framed(BoxObject box) => new()
    {
        Sections =
        [
            new Section { Type = SectionType.ReportHeader, HeightTwips = 1200, Objects = [box] },
            new Section { Type = SectionType.Details, HeightTwips = 240 }
        ]
    };

    private static BoxObject Box(int ellipseWidth, int ellipseHeight) => new()
    {
        Name = "Frame", Bounds = new(3740, 300, 4880, 680),
        Format = new ObjectFormat { BorderTop = 1, BorderBottom = 1, BorderLeft = 1, BorderRight = 1, BorderWidthTwips = 40 },
        CornerEllipseWidthTwips = ellipseWidth, CornerEllipseHeightTwips = ellipseHeight
    };

    private static string? CornerRadius(ReportDefinition report) =>
        (string?)XDocument.Parse(new RdlConverter().Convert(report))
            .Descendants(Rdl + "Rectangle").Single(r => (string?)r.Attribute("Name") == "Frame")
            .Element(Rdl + "Style")!.Element(Rdl + "CornerRadius");

    [Test]
    public void ABoxsCornerEllipse_IsRead()
    {
        // The runtime: the title's frame has CornerEllipseWidth 375 and CornerEllipseHeight 375.
        var title = Corpus("benbrahim777__USA-Orders-RWB.rpt").Sections.SelectMany(s => s.Objects).OfType<BoxObject>().Single();

        Assert.That((title.CornerEllipseWidthTwips, title.CornerEllipseHeightTwips), Is.EqualTo((375, 375)));
    }

    [Test]
    public void ABoxWithSquareCorners_HasNoCornerEllipse()
    {
        // The runtime: no box of this report is rounded.
        var boxes = Corpus("benbrahim777__Top5USA-piechart.rpt").Sections.SelectMany(s => s.Objects).OfType<BoxObject>().ToList();

        Assert.That(boxes, Is.Not.Empty);
        Assert.That(boxes.Select(b => (b.CornerEllipseWidthTwips, b.CornerEllipseHeightTwips)), Is.All.EqualTo((0, 0)));
    }

    [Test]
    public void ARoundedBox_IsWrittenWithHalfItsCornerEllipseAsTheRadius()
    {
        Assert.That(CornerRadius(Framed(Box(375, 375))), Is.EqualTo("9.375pt"));
    }

    [Test]
    public void ACornerEllipseWiderThanTall_IsWrittenAsTwoRadii_AcrossThenDown()
    {
        Assert.That(CornerRadius(Framed(Box(500, 200))), Is.EqualTo("12.5pt 5pt"));
    }

    [Test]
    public void ASquareBox_IsWrittenWithNoCornerRadius()
    {
        Assert.That(CornerRadius(Framed(Box(0, 0))), Is.Null);
    }

    // A panel from one section of a group's footer into the next, as a meter bill has under its totals.
    private static List<XElement> Panel(params Section[] footers)
    {
        var box = Box(200, 200);
        box.EndSection = footers[^1];
        box.EndBottomTwips = 345;
        footers[0].Objects.Add(box);
        var rdl = new RdlConverter().Convert(new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Owner", ColumnName = "Owner", DataType = "String" }],
            Groups = [new GroupDefinition { FieldName = "Owner" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240,
                Objects = [new FieldObject { Name = "OwnerField", FieldName = "Owner", Bounds = new(0, 0, 1440, 240) }] }, .. footers]
        });
        return XDocument.Parse(rdl).Descendants(Rdl + "Rectangle").Where(r => (string?)r.Attribute("Name") == "Frame").ToList();
    }

    private static Section Footer(int height, string? suppress = null) =>
        new() { Type = SectionType.GroupFooter, HeightTwips = height, SuppressFormula = suppress };

    [Test]
    public void ARoundedBoxAcrossSectionsOfOneHeight_IsDrawnWhole()
    {
        var panel = Panel(Footer(547), Footer(4920)).Single();

        // 547 - 300 to the foot of the first section and 345 into the second, inside its 2pt lines.
        Assert.That((panel.Element(Rdl + "Height")!.Value, panel.Descendants(Rdl + "CornerRadius").Single().Value),
            Is.EqualTo(("27.6pt", "5pt")));
    }

    // A section between its ends that may not print leaves its height unknown: a piece in each.
    [Test]
    public void ARoundedBoxAcrossASectionThatMayNotPrint_IsLeftInPieces()
    {
        Assert.That(Panel(Footer(547), Footer(300, "{Owner} = 'A'"), Footer(4920)), Has.Count.EqualTo(3));
    }
}
