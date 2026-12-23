using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A section's background colour. Crystal draws it from the left margin to the right one,
/// whatever the section holds: a list's black heading band, whose table ended at its last
/// column, stopped short of that column's white heading.
/// </summary>
[TestFixture]
public class SectionColorWidthTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    // A list of two columns, the first an inch in, grouped, on a page with 10800 twips between
    // its margins. stacked puts a second value under the last column's, which no grid holds.
    private static XElement Table(string? heading = null, string? group = null, string? details = null, bool stacked = false)
    {
        static FieldObject Field(string name, int left, int top = 0) => new()
        {
            Name = $"{name}Field", FieldName = name, Bounds = new(left, top, 1500, 220),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 9 },
        };
        List<ReportObject> record = [Field("Name", 1440), Field("City", 7000)];
        if (stacked) record.Add(Field("Street", 7000, 240));
        var report = new ReportDefinition
        {
            Page = new PageLayout { WidthTwips = 12240, HeightTwips = 15840, LeftMarginTwips = 720, RightMarginTwips = 720 },
            Fields = [.. new[] { "Name", "City", "Street", "Region" }.Select(n => new DatabaseField { Name = n, TableName = "T", ColumnName = n })],
            Groups = [new GroupDefinition { FieldName = "Region" }],
            Sections =
            [
                new Section { Type = SectionType.PageHeader, HeightTwips = 400, BackColor = heading, Objects = [Field("City", 7000)] },
                new Section { Type = SectionType.GroupHeader, HeightTwips = 300, BackColor = group, Objects = [Field("Region", 1440)] },
                new Section { Type = SectionType.Details, HeightTwips = 480, BackColor = details, Objects = record },
                new Section { Type = SectionType.GroupFooter, HeightTwips = 300 },
            ],
        };
        return XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Table").Single(t => (string?)t.Attribute("Name") == "Table1");
    }

    private static double Points(XElement? length) =>
        length is null ? 0 : double.Parse(((string)length).Replace("pt", ""), CultureInfo.InvariantCulture);

    [TestCase("#000000", null, null, false)]
    [TestCase("#000000", null, null, true)]
    [TestCase(null, "#C0C0C0", null, false)]
    [TestCase(null, null, "#C0C0C0", false)]
    [TestCase(null, null, "#C0C0C0", true)]
    public void AColouredSection_ReachesBothMargins(string? heading, string? group, string? details, bool stacked)
    {
        var table = Table(heading, group, details, stacked);
        var columns = table.Element(Rdl + "TableColumns")!.Elements().Select(c => Points(c.Element(Rdl + "Width"))).ToList();
        var spans = table.Descendants(Rdl + "TableRow")
            .Select(r => r.Element(Rdl + "TableCells")!.Elements().Sum(c => (int?)c.Element(Rdl + "ColSpan") ?? 1)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(Points(table.Element(Rdl + "Left")), Is.Zero);
            Assert.That(Points(table.Element(Rdl + "Width")), Is.EqualTo(540).Within(0.1));
            Assert.That(columns.Sum(), Is.EqualTo(540).Within(0.1));
            Assert.That(spans, Is.All.EqualTo(columns.Count), "every row fills the table");
        });
    }

    // The empty column at the left moves nothing: the first field stays an inch in.
    [Test]
    public void TheColumns_StayWhereTheyWereDrawn() =>
        Assert.That(Points(Table(details: "#C0C0C0").Element(Rdl + "TableColumns")!.Elements().First().Element(Rdl + "Width")), Is.EqualTo(72).Within(0.1));

    // White is the paper's colour, and no colour is none: neither needs the room.
    [TestCase(null)]
    [TestCase("#FFFFFF")]
    public void AListWithNoColour_IsAsWideAsItsColumns(string? color) =>
        Assert.That(Points(Table(details: color).Element(Rdl + "Width")), Is.LessThan(540));
}
