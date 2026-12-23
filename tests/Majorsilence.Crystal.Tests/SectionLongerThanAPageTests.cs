using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;

namespace Majorsilence.Crystal.Tests;

// A section longer than the room between the page header and the page footer: Crystal prints
// what fits, cuts above the first object that would cross the page's end, and goes on at the
// top of the next page.
[TestFixture]
public class SectionLongerThanAPageTests
{
    // Letter with half-inch margins: 14,400 twips, all of them the section's.
    private static ReportDefinition Form(int height, Section? pageFooter = null, bool keepTogether = true,
        bool suppress = false, params ReportObject[] objects) => new()
    {
        Fields = [new DatabaseField { Name = "Permit.Number", TableName = "Permit", ColumnName = "Number", DataType = "String" }],
        Page = new PageLayout { WidthTwips = 12240, HeightTwips = 15840, TopMarginTwips = 720, BottomMarginTwips = 720 },
        Sections =
        [
            new Section { Type = SectionType.Details, HeightTwips = height, KeepTogether = keepTogether, Suppress = suppress, Objects = [
                new FieldObject { Name = "Number", FieldName = "Permit.Number", Bounds = new(0, 0, 2880, 240) },
                .. objects] },
            .. pageFooter is null ? Array.Empty<Section>() : [pageFooter]
        ]
    };

    private static TextObject Text(string text, int top, bool keepTogether = true) => new()
    {
        Name = text, Text = text, Bounds = new(0, top, 2880, 240), Format = new ObjectFormat { KeepTogether = keepTogether }
    };

    private static List<XElement> DetailRows(ReportDefinition report)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        return doc.Descendants(ns + "Details").First().Descendants(ns + "TableRow").ToList();
    }

    private static string? Height(XElement row) => row.Element(row.Name.Namespace + "Height")?.Value;

    private static bool StartsPage(XElement row) =>
        row.Descendants(row.Name.Namespace + "PageBreakAtStart").Any(b => b.Value == "true");

    [Test]
    public void ItIsCutAboveTheObjectThatWouldCrossThePagesEnd()
    {
        // "Signature" ends 60 twips past the 14,400 the page has; "Date", above it, fits.
        var rows = DetailRows(Form(16000, objects: [Text("Date", 13900), Text("Signature", 14220), Text("Conditions", 15000)]));

        Assert.That(rows, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(Height(rows[0]), Is.EqualTo("711pt"), "14,220 twips");
            Assert.That(Height(rows[1]), Is.EqualTo("89pt"), "the other 1,780");
            Assert.That(rows[0].Value, Does.Contain("Date").And.Not.Contain("Signature"));
            Assert.That(rows[1].Value, Does.Contain("Signature").And.Contain("Conditions"));
            Assert.That(StartsPage(rows[0]), Is.False);
            Assert.That(StartsPage(rows[1]), Is.True);
        });
    }

    [Test]
    public void ThePageFootersHeightIsNotItsRoom()
    {
        var footer = new Section { Type = SectionType.PageFooter, HeightTwips = 400 };

        var rows = DetailRows(Form(14400, footer, objects: [Text("Signature", 13900)]));

        Assert.That(rows.Select(Height), Is.EqualTo(new[] { "695pt", "25pt" }));
    }

    [Test]
    public void OneThatFitsIsOneRow()
    {
        Assert.That(DetailRows(Form(14400, objects: [Text("Signature", 14160)])), Has.Count.EqualTo(1));
    }

    [Test]
    public void OneWithOnlyBlankRoomPastThePagesEndIsOneRow()
    {
        Assert.That(DetailRows(Form(16000, objects: [Text("Signature", 14100)])), Has.Count.EqualTo(1));
    }

    [Test]
    public void OneWhoseTextAcrossThePagesEndIsNotKeptTogether_IsLeftWhole()
    {
        Assert.That(DetailRows(Form(16000, objects: [Text("Letter", 14220, keepTogether: false)])), Has.Count.EqualTo(1));
    }

    [Test]
    public void OneThatIsNotKeptTogether_IsNotCutHere()
    {
        Assert.That(DetailRows(Form(16000, keepTogether: false, objects: [Text("Signature", 14220)])).Any(StartsPage), Is.False);
    }

    // Keep Object Together, an Int16 in the format record of every object.
    [TestCase("rpt-corpus-external/typography__font_styles.rpt", false)]
    [TestCase("rpt-corpus/benbrahim777__ChinaOrders-Grouped.rpt", true)]
    public void AnObjectsKeepTogetherIsRead(string file, bool keeps)
    {
        string path = Path.GetFullPath($"../../../../{file}", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, $"{file} not found — run scripts/download-test-rpts.sh");

        var texts = RptParser.Parse(path).Report!.Sections.SelectMany(s => s.Objects).OfType<TextObject>().ToList();

        Assert.That(texts, Is.Not.Empty);
        Assert.That(texts.Select(t => t.Format.KeepTogether), Is.All.EqualTo(keeps));
    }
}
