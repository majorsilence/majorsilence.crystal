using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// Two things Crystal's runtime does with a field's text, rendered: it prints a string's last
/// line break as no line at all, and it draws no border around a field whose text is empty,
/// nor a background behind it.
/// </summary>
[TestFixture]
public class FieldPrintingTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static ReportDefinition Listed(string field, ObjectFormat format, string ending = "chr(10)") => new()
    {
        ReportTitle = "Fields",
        Fields = [
            new DatabaseField { Name = "Name", ColumnName = "Name", TableName = "T", DataType = "String" },
            new FormulaField { Name = "Plain", FormulaText = "{T.Name}", ResultType = "String" },
            new FormulaField { Name = "Ended", FormulaText = "{T.Name} + " + ending, ResultType = "String" }],
        Sections = [
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "Shown", FieldName = field, Bounds = new(0, 0, 2880, 240), Format = format }] }]
    };

    private static async Task<List<(string Text, float Y, BorderStyleEnum Top, System.Drawing.Color Back)>> Printed(ReportDefinition report, params string[] names)
    {
        var data = new DataTable();
        data.Columns.Add("Name");
        foreach (var name in names)
            data.Rows.Add(name);
        string dir = Path.Combine(Path.GetTempPath(), "fieldprint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var engineReport = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await engineReport.BuildPages();
            return pages.Cast<Page>().First().Cast<PageItem>().OfType<PageText>().OrderBy(t => t.Y)
                .Select(t => (t.Text, t.Y, t.SI.BStyleTop, t.SI.BackgroundColor)).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // The Crystal runtime exports "a" + chr(10) as one line and "a" + chr(10) + chr(10) as two,
    // the second empty. This engine starts a line after every line break, so a growing field
    // ending in one was a line taller than Crystal's, and pushed what follows down. A carriage
    // return, alone or before a line feed, is a line break to both.
    [TestCase("chr(10)")]
    [TestCase("chr(13)")]
    [TestCase("chr(13) + chr(10)")]
    public async Task AStringsLastLineBreak_PrintsNoLine(string ending)
    {
        var grows = new ObjectFormat { CanGrow = true };
        var plain = await Printed(Listed("@Plain", grows), "one", "two");
        var ended = await Printed(Listed("@Ended", grows, ending), "one", "two");

        Assert.That(ended[1].Y - ended[0].Y, Is.EqualTo(plain[1].Y - plain[0].Y).Within(0.01));
    }

    // The runtime exports a field with a top border, its formula giving "", with no rule, and
    // with the rule for " " or "x". A bill's comment line, ruled above for when there is a
    // comment, drew its rule across every bill without one.
    [TestCase("x", BorderStyleEnum.Solid)]
    [TestCase("", BorderStyleEnum.None)]
    [TestCase(" ", BorderStyleEnum.Solid)]
    public async Task AnEmptyField_DrawsNoBorder(string value, BorderStyleEnum drawn)
    {
        var report = Listed("Name", new ObjectFormat { BorderTop = 1 });
        report.Sections[0] = new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Objects = report.Sections[0].Objects };
        report.Sections.Add(new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true });
        var printed = await Printed(report, value);

        Assert.That(printed.Single(t => t.Text == value).Top, Is.EqualTo(drawn));
    }

    // A work order's grey boxes behind a parameter left empty are not in Crystal's print. In a
    // row of cells the row's own colour is what shows, where it has one. The field's is red.
    [TestCase("x", true, null, "#FF0000")]
    [TestCase("", true, null, "none")]
    [TestCase("x", false, null, "#FF0000")]
    [TestCase("", false, null, "none")]
    [TestCase("", false, "#0000FF", "#0000FF")]
    public async Task AnEmptyField_PaintsNoBackground(string value, bool inAHeader, string? rowColour, string painted)
    {
        var report = Listed("Name", new ObjectFormat { BackColor = "#FF0000" });
        report.Sections[0] = new Section { Type = inAHeader ? SectionType.ReportHeader : SectionType.Details,
            HeightTwips = 240, BackColor = rowColour, Objects = report.Sections[0].Objects };
        if (inAHeader)
            report.Sections.Add(new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true });
        var printed = await Printed(report, value);

        // The field's cell is the first; a coloured row has an empty one after it, to the margin.
        var back = printed.First(t => t.Text == value).Back;
        Assert.That(back.A == 0 ? "none" : $"#{back.R:X2}{back.G:X2}{back.B:X2}", Is.EqualTo(painted));
    }

    // A text object's background is painted whatever its text, as Crystal paints a budget's
    // blank coloured headings.
    [Test]
    public async Task ATextObjectWithNoText_KeepsItsBackground()
    {
        var report = Listed("Name", new ObjectFormat());
        report.Sections[0].Objects.Add(new TextObject { Name = "Blank", Text = "", Bounds = new(4320, 0, 1440, 240),
            Format = new ObjectFormat { BackColor = "#FF0000", IsTextObject = true } });
        var printed = await Printed(report, "x");

        Assert.That(printed.Single(t => t.Text == "").Back.ToArgb(), Is.EqualTo(unchecked((int)0xFFFF0000)));
    }
}
