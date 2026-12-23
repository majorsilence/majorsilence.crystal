using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

// A form longer than its page prints its end on a page of its own, for each record, where it
// ran down over the bottom margin and off the paper.
[TestFixture]
public class SectionLongerThanAPageRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    [Test]
    public async Task ItsEndPrintsAtTheTopOfTheNextPage()
    {
        TextObject Text(string text, int top) => new() { Name = text, Text = text, Bounds = new(0, top, 4320, 240) };
        var form = new ReportDefinition
        {
            ReportTitle = "Form",
            Page = new PageLayout { WidthTwips = 12240, HeightTwips = 15840, TopMarginTwips = 720, BottomMarginTwips = 720 },
            Fields = [new DatabaseField { Name = "Number", ColumnName = "Number", TableName = "T", DataType = "String" }],
            Sections = [
                new Section { Type = SectionType.PageHeader, HeightTwips = 480, Objects = [Text("PERMIT", 0)] },
                new Section { Type = SectionType.Details, HeightTwips = 16000, Objects = [
                    new FieldObject { Name = "NumberField", FieldName = "Number", Bounds = new(0, 0, 2880, 240) },
                    Text("Date", 13500), Text("Signature", 13800), Text("Conditions", 15000)] }]
        };
        var data = new DataTable();
        data.Columns.Add("Number", typeof(string));
        data.Rows.Add("P1");
        data.Rows.Add("P2");

        string dir = Path.Combine(Path.GetTempPath(), "longsection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(form, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await report.BuildPages();
            var texts = pages.Cast<Page>().Select(p => p.Cast<PageItem>().OfType<PageText>()
                .Where(t => t.Text.Length > 0 && t.Text != "PERMIT").ToList()).ToList();

            Assert.That(texts.Select(p => string.Join(",", p.OrderBy(t => t.Y).Select(t => t.Text))), Is.EqualTo(new[]
            {
                "P1,Date", "Signature,Conditions", "P2,Date", "Signature,Conditions"
            }));
            Assert.That(texts[1].First(t => t.Text == "Signature").Y, Is.EqualTo(texts[0].First(t => t.Text == "P1").Y).Within(2));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
