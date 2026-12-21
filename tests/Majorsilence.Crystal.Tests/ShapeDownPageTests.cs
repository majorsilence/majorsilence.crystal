using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Boxes and upright lines that start in a page header or a report header and end in a section
/// printed below it. Crystal draws them down everything printed between the two.
/// </summary>
[TestFixture]
public class ShapeDownPageTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static Section Band(SectionType type, int height, params ReportObject[] objects) =>
        new() { Type = type, HeightTwips = height, Objects = [.. objects] };

    private static Section Records(bool canGrow = false, int left = 1440, params ReportObject[] others) => Band(SectionType.Details, 240,
        [.. others, new FieldObject { Name = "OwnerField", FieldName = "Owner", Bounds = new(left, 0, 2880, 240),
            Format = new ObjectFormat { CanGrow = canGrow } }]);

    // A Letter page with margins of 360 twips.
    private static ReportDefinition Form(params Section[] sections) => new()
    {
        Fields = [new DatabaseField { Name = "Owner", ColumnName = "Owner", DataType = "String" }],
        Page = new PageLayout { WidthTwips = 12240, HeightTwips = 15840, LeftMarginTwips = 360, RightMarginTwips = 360, TopMarginTwips = 360, BottomMarginTwips = 360 },
        Sections = [.. sections]
    };

    private static T Down<T>(T shape, Section from, Section to, int bottom) where T : ShapeObject
    {
        shape.EndSection = to;
        shape.EndBottomTwips = bottom;
        from.Objects.Add(shape);
        return shape;
    }

    private static LineObject Rule(int left = 3600) => new() { Name = "Rule", Bounds = new(left, 200, 0, 500) };

    private static BoxObject Frame(int left = 720) => new() { Name = "Frame", Bounds = new(left, 200, 7200, 500),
        Format = new ObjectFormat { BorderTop = 1, BorderWidthTwips = 20 } };

    private static XElement Converted(ReportDefinition report) => XDocument.Parse(new RdlConverter().Convert(report)).Root!;

    private static List<XElement> Named(XElement rdl, string name) =>
        rdl.Descendants().Where(e => (string?)e.Attribute("Name") == name).ToList();

    private static string[] Heights(XElement rdl, string name) =>
        Named(rdl, name).Select(e => e.Element(Rdl + "Height")!.Value).ToArray();

    private static string Edge(XElement item, string edge)
    {
        var style = item.Element(Rdl + "Style")!.Element(Rdl + "BorderStyle")!;
        return (style.Element(Rdl + edge) ?? style.Element(Rdl + "Default"))?.Value ?? "None";
    }

    // A form's column rules: drawn whole, they stopped in the first record.
    [Test]
    public void ARuleFromThePageHeaderIntoTheDetails_RunsThroughEveryRecord()
    {
        Section header = Band(SectionType.PageHeader, 480), records = Records();
        Down(Rule(), header, records, 100);

        var details = Converted(Form(header, records)).Descendants(Rdl + "Details").Single();

        Assert.That(Heights(details, "Rule"), Is.EqualTo(new[] { "12pt" }), "the record's height, not the 100 twips the rule ends at");
    }

    [Test]
    public void ARuleThroughARecordThatGrows_IsTheEdgeOfWhatHoldsItsFields()
    {
        Section header = Band(SectionType.PageHeader, 480), records = Records(canGrow: true);
        Down(Rule(), header, records, 100);

        var details = Converted(Form(header, records)).Descendants(Rdl + "Details").Single();
        var holder = Named(details, "OwnerField").Single().Parent!.Parent!;

        Assert.Multiple(() =>
        {
            Assert.That(Edge(holder, "Right"), Is.EqualTo("Solid"));
            // It moves to the next page whole, as it did before a rule ran through it.
            Assert.That(details.Descendants(Rdl + "KeepTogether").Select(k => k.Value), Is.EqualTo(new[] { "true" }));
        });
    }

    // What holds a record's objects is drawn before them, so a panel in the record would paint
    // over a rule that was its edge.
    [Test]
    public void ARuleThroughARecordWithAPanel_IsDrawnOverThePanel()
    {
        Section header = Band(SectionType.PageHeader, 480),
            records = Records(true, 1440, new BoxObject { Name = "Panel", Bounds = new(720, 0, 7200, 240), Format = new ObjectFormat { BackColor = "#E6E6E6" } });
        Down(Rule(), header, records, 100);

        var details = Converted(Form(header, records)).Descendants(Rdl + "Details").Single();

        Assert.That(Heights(details, "Rule"), Is.EqualTo(new[] { "12pt" }));
    }

    [Test]
    public void ABoxFromThePageHeaderToTheReportFooter_HasAPieceInEachSection()
    {
        Section header = Band(SectionType.PageHeader, 480), records = Records(), footer = Band(SectionType.ReportFooter, 400);
        Down(Frame(), header, footer, 100);

        var pieces = Named(Converted(Form(header, records, footer)), "Frame");

        Assert.Multiple(() =>
        {
            Assert.That(pieces.Select(p => Edge(p, "Top")), Is.EquivalentTo(new[] { "Solid", "None", "None" }));
            Assert.That(pieces.Select(p => Edge(p, "Bottom")), Is.EquivalentTo(new[] { "None", "None", "Solid" }));
            Assert.That(pieces.Select(p => p.Element(Rdl + "Height")!.Value), Is.EquivalentTo(new[] { "13.5pt", "12pt", "4.5pt" }));
        });
    }

    // The records' table starts at the box, or its piece would be moved to the first column.
    [Test]
    public void ABoxLeftOfTheFirstColumn_KeepsItsPlaceInTheRecord()
    {
        Section header = Band(SectionType.ReportHeader, 480), records = Records(), footer = Band(SectionType.ReportFooter, 400);
        Down(Frame(), header, footer, 100);

        var rdl = Converted(Form(header, records, footer));
        var table = rdl.Descendants(Rdl + "Table").Single();
        var details = table.Element(Rdl + "Details")!;

        Assert.Multiple(() =>
        {
            Assert.That(table.Element(Rdl + "Left")?.Value, Is.EqualTo("36pt"));
            Assert.That(Named(details, "Frame").Single().Element(Rdl + "Left")!.Value, Is.EqualTo("0.5pt"));
            Assert.That(Named(details, "OwnerField").Single().Element(Rdl + "Left")!.Value, Is.EqualTo("36pt"));
        });
    }

    // A page footer stands at the page's foot: the box is as tall as the page leaves it.
    [Test]
    public void ABoxFromTheReportHeaderToThePageFooter_ReachesThePagesFoot()
    {
        Section header = Band(SectionType.ReportHeader, 480), records = Records(), foot = Band(SectionType.PageFooter, 1000);
        Down(Frame(), header, foot, 900);

        var rdl = Converted(Form(header, records, foot));

        // From 560 twips down the page to 900 down the footer, which starts at 14,480; less its line.
        Assert.That(Heights(rdl, "Frame"), Is.EqualTo(new[] { $"{(14480 + 900 - 560 - 20) / 20.0:0.##}pt" }));
    }

    // A rounded box has no pieces with square ends; it is drawn whole, as before.
    [Test]
    public void ARoundedBox_IsDrawnWhole()
    {
        Section header = Band(SectionType.ReportHeader, 480), records = Records();
        Down(new BoxObject { Name = "Frame", Bounds = new(720, 200, 7200, 500), CornerEllipseWidthTwips = 200, CornerEllipseHeightTwips = 200,
            Format = new ObjectFormat { BorderTop = 1, BorderWidthTwips = 20 } }, header, records, 200);

        var details = Converted(Form(header, records)).Descendants(Rdl + "Details").Single();

        Assert.That(details.Descendants(Rdl + "Rectangle").SelectMany(r => r.Descendants(Rdl + "BorderStyle")), Is.Empty);
    }

    // Drawn whole, it is as tall as the sections it crosses make it for one record, not the
    // height it was designed with: 280 twips of the header under its top and 200 of the record.
    [Test]
    public void ARoundedBoxIntoTheRecords_EndsWhereItEndsInTheFirstRecord()
    {
        Section header = Band(SectionType.ReportHeader, 480), records = Records();
        Down(new BoxObject { Name = "Frame", Bounds = new(720, 200, 7200, 900), CornerEllipseWidthTwips = 200, CornerEllipseHeightTwips = 200,
            Format = new ObjectFormat { BorderTop = 1, BorderWidthTwips = 20 } }, header, records, 200);

        var frame = Named(Converted(Form(header, records)), "Frame").Single();

        Assert.Multiple(() =>
        {
            // Inside its 1pt line: 480 twips less half the line above and below.
            Assert.That(frame.Element(Rdl + "Height")!.Value, Is.EqualTo("23pt"));
            Assert.That(frame.Element(Rdl + "Style")!.Element(Rdl + "CornerRadius")?.Value, Is.EqualTo("5pt"));
        });
    }

    // An empty report footer that closes a subreport's box is a row of its own: its height is
    // not added again as room under the subreport's table.
    [Test]
    public void AnEmptyFooterThatClosesASubreportsBox_IsCountedOnce()
    {
        Section header = Band(SectionType.ReportHeader, 480), records = Records(), footer = Band(SectionType.ReportFooter, 240);
        Down(Frame(), header, footer, 100);

        var rdl = XDocument.Parse(new RdlConverter { Root = new ReportDefinition() }.Convert(Form(header, records, footer), "Main_")).Root!;

        Assert.That(rdl.Descendants(Rdl + "Footer").Single().Descendants(Rdl + "TableRow")
            .Count(r => r.Element(Rdl + "Height")!.Value == "12pt" && r.Element(Rdl + "Visibility") is null), Is.EqualTo(1));
    }
}
