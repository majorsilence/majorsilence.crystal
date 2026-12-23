using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Boxes and upright lines that end in a footer printed at the foot of the page. Crystal draws
/// them over the blank paper between the last record and that footer.
/// </summary>
[TestFixture]
public class ShapeToPageFootTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static Section Band(SectionType type, int height, params ReportObject[] objects) =>
        new() { Type = type, HeightTwips = height, Objects = [.. objects] };

    private static FieldObject Owner(int top = 0, bool canGrow = false) => new() { Name = "OwnerField", FieldName = "Owner",
        Bounds = new(1440, top, 2880, 240), Format = new ObjectFormat { CanGrow = canGrow } };

    private static Section Totals(bool atBottom = true) => new() { Type = SectionType.GroupFooter, HeightTwips = 2000,
        PrintAtBottomOfPage = atBottom, Objects = [Owner()] };

    // A Letter page with margins of 360 twips: its foot is 15,480 twips from the top.
    private static ReportDefinition Invoice(int groups, params Section[] sections) => new()
    {
        Fields = [new DatabaseField { Name = "Owner", ColumnName = "Owner", DataType = "String" }],
        Groups = [.. Enumerable.Range(0, groups).Select(_ => new GroupDefinition { FieldName = "Owner" })],
        Page = new PageLayout { WidthTwips = 12240, HeightTwips = 15840, LeftMarginTwips = 360, RightMarginTwips = 360, TopMarginTwips = 360, BottomMarginTwips = 360 },
        Sections = [.. sections]
    };

    private static void Down(ShapeObject shape, Section from, Section to, int bottom)
    {
        shape.EndSection = to;
        shape.EndBottomTwips = bottom;
        from.Objects.Add(shape);
    }

    private static LineObject Rule() => new() { Name = "Rule", Bounds = new(3600, 100, 0, 500) };

    private static BoxObject Frame(int corner = 0) => new() { Name = "Frame", Bounds = new(720, 100, 7200, 500),
        CornerEllipseWidthTwips = corner, CornerEllipseHeightTwips = corner, Format = new ObjectFormat { BorderTop = 1, BorderWidthTwips = 20 } };

    private static List<XElement> Named(ReportDefinition report, string name) =>
        XDocument.Parse(new RdlConverter().Convert(report)).Descendants().Where(e => (string?)e.Attribute("Name") == name).ToList();

    private static string Height(XElement item) => item.Element(Rdl + "Height")!.Value;

    private static string Edge(XElement item, string edge)
    {
        var style = item.Element(Rdl + "Style")!.Element(Rdl + "BorderStyle")!;
        return (style.Element(Rdl + edge) ?? style.Element(Rdl + "Default"))?.Value ?? "None";
    }

    private static ReportDefinition RuledInvoice(Section heading, Section footer, Section letterhead, params Section[] others) =>
        Invoice(1, [letterhead, heading, Band(SectionType.Details, 240, Owner()), footer, .. others]);

    [Test]
    public void ARuleFromAGroupsHeader_RunsToItsFooterAtTheFootOfThePage()
    {
        Section heading = Band(SectionType.GroupHeader, 400), footer = Totals();
        Down(Rule(), heading, footer, 300);

        var pieces = Named(RuledInvoice(heading, footer, Band(SectionType.PageHeader, 3000, Owner()),
            Band(SectionType.PageFooter, 480, Owner())), "Rule");

        // The footer starts at 15,480 - 480 - 2,000 = 13,000 and the rule at 360 + 3,000 + 100.
        Assert.That(pieces.Select(Height), Is.EqualTo(new[] { "492pt", "15pt", "12pt" }),
            "9,840 twips from the header, with its parts in the footer and the record");
    }

    // The footers after the one at the foot of the page stand below it.
    [Test]
    public void ARuleToAFooterWithOthersBelowIt_EndsAboveThem()
    {
        Section heading = Band(SectionType.GroupHeader, 400), footer = Totals();
        Down(Rule(), heading, footer, 300);

        var pieces = Named(RuledInvoice(heading, footer, Band(SectionType.PageHeader, 3000, Owner()),
            Band(SectionType.GroupFooter, 1000, Owner())), "Rule");

        Assert.That(Height(pieces[0]), Is.EqualTo("466pt"));
    }

    [Test]
    public void ABox_IsOpenAboveTheFooterThatClosesIt()
    {
        Section heading = Band(SectionType.GroupHeader, 400), footer = Totals();
        Down(Frame(), heading, footer, 300);

        var pieces = Named(RuledInvoice(heading, footer, Band(SectionType.PageHeader, 3000, Owner())), "Frame");

        Assert.Multiple(() =>
        {
            Assert.That(pieces.Select(p => Edge(p, "Top")), Is.EqualTo(new[] { "Solid", "None", "None" }), "in the header, the footer and the record");
            Assert.That(pieces.Select(p => Edge(p, "Bottom")), Is.EqualTo(new[] { "None", "Solid", "None" }));
        });
    }

    [Test]
    public void ABoxWithRoundedCorners_IsOneBox()
    {
        Section heading = Band(SectionType.GroupHeader, 400), footer = Totals();
        Down(Frame(corner: 200), heading, footer, 300);

        var pieces = Named(RuledInvoice(heading, footer, Band(SectionType.PageHeader, 3000, Owner())), "Frame");

        Assert.Multiple(() =>
        {
            Assert.That(pieces, Has.Count.EqualTo(2), "the box and its sides in the record");
            Assert.That(Edge(pieces[0], "Bottom"), Is.EqualTo("Solid"));
            Assert.That(pieces[0].Descendants(Rdl + "CornerRadius").Select(r => r.Value), Is.EqualTo(new[] { "5pt" }));
        });
    }

    // A permit's frame: a page holds one record, so the record starts at one place on it.
    [Test]
    public void ABoxFromTheOneRecordOfAPageToThePageFooter_IsAsTallAsThePageLeavesIt()
    {
        Section record = Band(SectionType.Details, 8000, Owner()), footer = Band(SectionType.PageFooter, 480, Owner());
        Down(Frame(), record, footer, 460);

        var pieces = Named(Invoice(0, Band(SectionType.PageHeader, 3000, Owner()), record, footer), "Frame");

        // From 360 + 3,000 + 100 to 15,480 - 480 + 460, inside its lines of a point.
        Assert.Multiple(() =>
        {
            Assert.That(pieces.Select(Height), Is.EqualTo(new[] { "599pt" }));
            Assert.That(Edge(pieces[0], "Bottom"), Is.EqualTo("Solid"));
        });
    }

    [Test]
    public void WhereARecordHasOthersOnItsPage_TheBoxIsLeftAsItWas()
    {
        Section record = Band(SectionType.Details, 2000, Owner()), footer = Band(SectionType.PageFooter, 480, Owner());
        Down(Frame(), record, footer, 460);

        Assert.That(Named(Invoice(0, Band(SectionType.PageHeader, 3000, Owner()), record, footer), "Frame").Select(Height),
            Is.EqualTo(new[] { "24pt" }));
    }

    // Where the header starts is not known: something above it grows, or prints for some groups only.
    [TestCase(true, 0, true)]
    [TestCase(false, 500, true)]
    [TestCase(false, 0, false)]
    public void WhereTheDistanceIsNotKnown_TheShapeIsLeftInPieces(bool grows, int outerHeader, bool atBottom)
    {
        Section heading = new() { Type = SectionType.GroupHeader, GroupLevel = 1, HeightTwips = 400 },
            footer = new() { Type = SectionType.GroupFooter, GroupLevel = 1, HeightTwips = 2000, PrintAtBottomOfPage = atBottom, Objects = [Owner()] };
        Down(Rule(), heading, footer, 300);

        var pieces = Named(Invoice(2, Band(SectionType.PageHeader, 3000, Owner(2700, grows)),
            Band(SectionType.GroupHeader, outerHeader), heading, Band(SectionType.Details, 240, Owner()), footer), "Rule");

        Assert.That(Height(pieces[0]), Is.EqualTo("15pt"));
    }

    // An address that has room to grow in above the header's foot moves nothing.
    [Test]
    public void AnAddressWithRoomToGrow_LeavesTheDistanceKnown()
    {
        Section heading = Band(SectionType.GroupHeader, 400), footer = Totals();
        Down(Rule(), heading, footer, 300);

        var pieces = Named(RuledInvoice(heading, footer, Band(SectionType.PageHeader, 3000, Owner(1200, canGrow: true))), "Rule");

        Assert.That(Height(pieces[0]), Is.EqualTo("516pt"));
    }
}
