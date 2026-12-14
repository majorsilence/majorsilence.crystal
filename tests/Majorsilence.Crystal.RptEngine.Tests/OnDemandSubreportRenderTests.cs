using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// An on-demand subreport prints its caption in its place. Crystal prints the caption whole
/// however short the object is drawn, and the section grows to hold it.
/// </summary>
[TestFixture]
public class OnDemandSubreportRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static ReportDefinition Report() => new()
    {
        ReportTitle = "Accounts",
        Fields = [new DatabaseField { Name = "Name", ColumnName = "Name", TableName = "T", DataType = "String" }],
        Sections = [
            new Section { Type = SectionType.Details, HeightTwips = 245, Objects = [
                new FieldObject { Name = "Shown", FieldName = "Name", Bounds = new(0, 0, 1400, 180) },
                new SubreportObject { Name = "More", SubreportName = "More", ReportName = "Account Detail",
                    Bounds = new(1680, 120, 2485, 80), OnDemand = true,
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 12 },
                    Report = new ReportDefinition { Sections = [new Section { Type = SectionType.Details, HeightTwips = 240 }] } }] }]
    };

    // A 12pt caption drawn 80 twips tall, 120 down a 245-twip detail: Crystal prints each
    // detail a 12pt line below the caption's top, not 245 twips (12.25pt) after the last.
    [Test]
    public async Task AShortOnDemandCaption_GrowsItsSection_ToHoldItsLine()
    {
        var data = new DataTable();
        data.Columns.Add("Name");
        data.Rows.Add("first");
        data.Rows.Add("second");
        string dir = Path.Combine(Path.GetTempPath(), "ondemand-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var engineReport = await ReportEngine.LoadAsync(Report(), new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await engineReport.BuildPages();
            var texts = pages.Cast<Page>().First().Cast<PageItem>().OfType<PageText>().ToList();
            float step = texts.Single(t => t.Text == "second").Y - texts.Single(t => t.Text == "first").Y;

            Assert.That(step, Is.GreaterThan(6 + 13).And.LessThan(6 + 15), "the caption's top, 6pt, and one 12pt line");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
