using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;
using NUnit.Framework;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A field's value, known only when the report runs, breaks where Crystal breaks it: by GDI's
/// hinted widths, which the RDL carries for the engine.
/// </summary>
[TestFixture]
public class LineBreaksRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    // Arial 8pt on the screen, in a field 153 pixels wide. The capitals are 152 pixels hinted
    // and the other line 154, where the engine's own widths have the capitals 9pt the wider.
    [Test]
    public async Task AFieldsValue_BreaksByTheHintedWidths()
    {
        var texts = await Printed("GREEN BARN, MEADOW ROAD", "seven hens under a willow tree");

        Assert.That(texts.Select(t => t.Text), Is.EqualTo(new[] { "GREEN BARN, MEADOW ROAD", "seven hens under a willow\ntree" }));
    }

    // The value on two lines is drawn 1.05pt lower in its box, where a text object's first
    // line is, and makes its row two lines of 10.5pt tall in place of the section's 12pt.
    [Test]
    public async Task AValueThatWraps_IsDrawnLowerInItsBox()
    {
        var texts = await Printed("seven hens", "seven hens under a willow tree", "seven hens");

        Assert.Multiple(() =>
        {
            Assert.That(texts[1].PaddingTop - texts[0].PaddingTop, Is.EqualTo(1.05).Within(0.01));
            Assert.That(texts[2].PaddingTop, Is.EqualTo(texts[0].PaddingTop));
            Assert.That(texts[2].Y - texts[1].Y - (texts[1].Y - texts[0].Y), Is.EqualTo(9).Within(0.1));
        });
    }

    private static async Task<List<(string Text, float Y, float PaddingTop)>> Printed(params string[] notes)
    {
        var definition = new ReportDefinition
        {
            ReportTitle = "Notes",
            Fields = [new DatabaseField { Name = "Note", ColumnName = "Note", TableName = "T", DataType = "String" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "NoteField", FieldName = "Note", Bounds = new(0, 0, 2295, 225),
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 8, CanGrow = true } }] }]
        };
        var data = new DataTable();
        data.Columns.Add("Note");
        foreach (string note in notes)
            data.Rows.Add(note);

        string dir = Path.Combine(Path.GetTempPath(), "linebreaks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(definition, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await report.BuildPages();
            return pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>()
                .Where(t => t.Text?.Length > 0).Select(t => (t.Text, t.Y, t.SI.PaddingTop)).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
