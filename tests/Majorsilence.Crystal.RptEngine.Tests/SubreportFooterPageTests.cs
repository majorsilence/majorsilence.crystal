using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A subreport whose own report footer has New Page Before on and holds nothing. Crystal starts
/// a page at that footer, so the subreport does not fit on the page the report had got to and
/// prints whole on the next, with the blank footer on the page after.
/// </summary>
[TestFixture]
public class SubreportFooterPageTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static DatabaseField Item() => new() { Name = "Item", ColumnName = "Item", TableName = "Orders", DataType = "String" };

    private static ReportDefinition Child(bool newPage, bool suppressed) => new()
    {
        ReportTitle = "Child",
        Fields = [Item()],
        Sections = [
            // On by default for every report's header, and starts no page.
            new Section { Type = SectionType.ReportHeader, HeightTwips = 300, NewPageBefore = true, Objects = [
                new TextObject { Name = "ChildTitle", Text = "CHILD", Bounds = new(0, 0, 2880, 240) }] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "ChildItem", FieldName = "Item", Bounds = new(0, 0, 2880, 240) }] },
            new Section { Type = SectionType.ReportFooter, HeightTwips = 240, NewPageBefore = newPage, Suppress = suppressed },
            new Section { Type = SectionType.ReportFooter, HeightTwips = 240, Suppress = true }]
    };

    private static Section Footer(string name, ReportDefinition child, bool keepTogether) => new()
    {
        Type = SectionType.ReportFooter, HeightTwips = 300, KeepTogether = keepTogether,
        Objects = [new SubreportObject { Name = name, SubreportName = name, Bounds = new(0, 0, 8000, 300), Report = child }]
    };

    private static async Task<List<string[]>> Pages(params Section[] footers)
    {
        var parent = new ReportDefinition
        {
            ReportTitle = "Parent",
            Fields = [Item()],
            Sections = [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 2880, 240) }] },
                .. footers]
        };
        static DataTable Rows(string prefix)
        {
            var rows = new DataTable();
            rows.Columns.Add("Item", typeof(string));
            for (int i = 0; i < 3; i++) rows.Rows.Add($"{prefix}{i}");
            return rows;
        }
        var overrides = new RuntimeOverrides { Data = Rows("main") };
        foreach (var sub in footers.SelectMany(f => f.Objects).OfType<SubreportObject>())
            overrides.SubreportData[sub.Name] = Rows(sub.Name);

        string dir = Path.Combine(Path.GetTempPath(), "subfooterpage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(parent, overrides, dir, []);
            using var pages = await report.BuildPages();
            return pages.Cast<Page>().Select(p => p.Cast<PageItem>().OfType<PageText>()
                .Select(t => t.Text).Where(t => t is { Length: > 0 }).ToArray()).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestCase(true)]
    [TestCase(false, Description = "Keep Together off on the section that holds the subreport changes nothing")]
    public async Task ABlankFooterThatStartsAPage_MovesTheSubreportToTheNextPage(bool keepTogether)
    {
        var pages = await Pages(Footer("Sub1", Child(newPage: true, suppressed: false), keepTogether));

        Assert.That(pages, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(pages[0], Is.EqualTo(new[] { "main0", "main1", "main2" }));
            Assert.That(pages[1], Is.EqualTo(new[] { "CHILD", "Sub10", "Sub11", "Sub12" }));
            Assert.That(pages[2], Is.Empty, "the blank footer");
        });
    }

    [TestCase(true, true, Description = "the footer is suppressed")]
    [TestCase(false, false, Description = "the footer starts no page")]
    public async Task WithoutIt_TheSubreportPrintsUnderTheReport(bool newPage, bool suppressed)
    {
        var pages = await Pages(Footer("Sub1", Child(newPage, suppressed), keepTogether: true));

        Assert.That(pages, Has.Count.EqualTo(1));
        Assert.That(pages[0], Does.Contain("main2").And.Contain("Sub12"));
    }

    // Two such subreports in two report footers: each starts a page and ends in a blank one.
    [Test]
    public async Task TwoOfThem_TakeTwoPagesEach()
    {
        var pages = await Pages(
            Footer("Sub1", Child(newPage: true, suppressed: false), keepTogether: true),
            Footer("Sub2", Child(newPage: true, suppressed: false), keepTogether: true));

        Assert.That(pages.Select(p => p.FirstOrDefault() ?? ""), Is.EqualTo(new[] { "main0", "CHILD", "", "CHILD", "" }));
    }
}
