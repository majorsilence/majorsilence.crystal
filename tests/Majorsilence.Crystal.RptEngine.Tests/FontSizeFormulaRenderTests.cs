using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A statement's rows in the size their data asks for, rendered: a field's Font Size formula
/// sets its size record by record, and a growing one-line description makes its row a line of
/// that size tall, as Crystal's section grows to a 17pt line.
/// </summary>
[TestFixture]
public class FontSizeFormulaRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    [Test]
    public async Task AFontSizeFormula_PrintsEachRowInItsSize()
    {
        var data = new DataTable();
        data.Columns.Add("Desc");
        data.Columns.Add("Size", typeof(double));
        data.Rows.Add("first", 17.0);
        data.Rows.Add("second", 8.0);
        data.Rows.Add("third", 8.0);
        var definition = new ReportDefinition
        {
            ReportTitle = "Statement",
            Fields = [
                new DatabaseField { Name = "Desc", ColumnName = "Desc", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "Size", ColumnName = "Size", TableName = "T", DataType = "Float64" }],
            Sections = [
                new Section { Type = SectionType.Details, HeightTwips = 270, Objects = [
                    new FieldObject { Name = "DescField", FieldName = "Desc", Bounds = new(105, 30, 4920, 240),
                        Format = new ObjectFormat { FontName = "Arial", FontSize = 8, CanGrow = true, MaxLines = 1,
                                                    FontSizeFormula = "{T.Size}" } }] }]
        };

        string dir = Path.Combine(Path.GetTempPath(), "fontsize-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(definition, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await report.BuildPages();
            var texts = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>().OfType<PageText>())
                .Where(t => t.Text.Trim().Length > 0).ToDictionary(t => t.Text.Trim());

            Assert.Multiple(() =>
            {
                Assert.That(texts["first"].SI.FontSize, Is.EqualTo(15.2).Within(0.01));
                Assert.That(texts["second"].SI.FontSize, Is.EqualTo(7.15).Within(0.01));
                // Rows of the field's own size keep the section's 13.5pt; the 17pt row is a
                // 17pt line below the field's top, not 13.5pt.
                Assert.That(texts["third"].Y - texts["second"].Y, Is.EqualTo(13.5).Within(0.1));
                Assert.That(texts["second"].Y - texts["first"].Y, Is.GreaterThan(19));
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
