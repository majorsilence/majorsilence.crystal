using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A text field that may not grow, in a detail row that another field grows: Crystal keeps the
/// fixed box at the height it was drawn and prints only the lines that fit in it.
/// </summary>
[TestFixture]
public class FixedBoxInGrownRowTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static ReportDefinition Report(bool codeGrows) => new()
    {
        ReportTitle = "Ledger",
        Fields = [
            new DatabaseField { Name = "Note", ColumnName = "Note", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Code", ColumnName = "Code", TableName = "T", DataType = "String" }],
        Sections = [
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "NoteField", FieldName = "Note", Bounds = new(0, 0, 2880, 240),
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 10, CanGrow = true } },
                new FieldObject { Name = "CodeField", FieldName = "Code", Bounds = new(3600, 0, 1440, 240),
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 10, CanGrow = codeGrows } }] }]
    };

    // The note's and the code's boxes, as the engine lays them out: the lines a box holds are
    // drawn only as far as its height reaches.
    private static async Task<(PageText Note, PageText Code)> Boxes(ReportDefinition definition)
    {
        var data = new DataTable();
        data.Columns.Add("Note");
        data.Columns.Add("Code");
        data.Rows.Add("north\nsouth\neast", "alpha\nbeta");
        string dir = Path.Combine(Path.GetTempPath(), "fixedbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(definition, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await report.BuildPages();
            var texts = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>().OfType<PageText>()).ToList();
            return (texts.Single(t => t.Text.StartsWith("north")), texts.Single(t => t.Text.StartsWith("alpha")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // The note grows its row to three lines; the code, one line tall and not allowed to grow,
    // keeps its one line's height, as Crystal prints it: its second line is not printed.
    [Test]
    public async Task AFixedField_KeepsItsOwnHeight_InARowAnotherGrows()
    {
        var (note, code) = await Boxes(Report(codeGrows: false));

        Assert.Multiple(() =>
        {
            Assert.That(note.H, Is.EqualTo(36).Within(0.5));
            Assert.That(code.H, Is.EqualTo(12).Within(0.1));
            Assert.That(code.Y, Is.EqualTo(note.Y).Within(0.1));
        });
    }

    // A code that may grow grows to its two lines.
    [Test]
    public async Task AGrowingField_GrowsToItsLines_InARowAnotherGrows()
    {
        var (_, code) = await Boxes(Report(codeGrows: true));

        Assert.That(code.H, Is.GreaterThan(20));
    }
}
