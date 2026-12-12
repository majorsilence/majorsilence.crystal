using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// Crystal's New Page After N Visible Records on the Details area: a new page before the
/// record after every Nth, with the footers that close the Nth record's groups kept on its
/// page. N is the area's count, or its formula's value - a parameter on a receipt - and 0 is
/// no break.
/// </summary>
[TestFixture]
public class RecordsPerPageRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static ReportDefinition Report(int count = 0, string? formula = null) => new()
    {
        ReportTitle = "Lines",
        Fields = [
            new DatabaseField { Name = "Account", ColumnName = "Account", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Line", ColumnName = "Line", TableName = "T", DataType = "String" },
            new ParameterField { Name = "LinesPerPage", DataType = "Number" }],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Account", TableName = "T" }],
        Sections = [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 0 },
            new Section { Type = SectionType.Details, HeightTwips = 240,
                NewPageAfterRecords = count, NewPageAfterRecordsFormula = formula, Objects = [
                    new FieldObject { Name = "LineField", FieldName = "Line", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, Objects = [
                new TextObject { Name = "Total", Text = "TOTAL", Bounds = new(0, 0, 1440, 240) }] }]
    };

    private static DataTable Lines(int count)
    {
        var data = new DataTable();
        data.Columns.Add("Account", typeof(string));
        data.Columns.Add("Line", typeof(string));
        for (int i = 1; i <= count; i++)
            data.Rows.Add("A", $"L{i:00}");
        return data;
    }

    // Each page's printed text, in order.
    private static async Task<List<List<string>>> Pages(ReportDefinition definition, DataTable data,
        Dictionary<string, object?>? parameters = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "recsperpage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(definition,
                new RuntimeOverrides { Data = data, Parameters = parameters ?? [] }, dir, []);
            using var pages = await report.BuildPages();
            return pages.Cast<Page>()
                .Select(p => p.Cast<PageItem>().OfType<PageText>().Select(t => t.Text).ToList())
                .ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task ACount_StartsAPageAfterEveryNthRecord()
    {
        var pages = await Pages(Report(count: 5), Lines(12));

        Assert.That(pages.Select(p => p.Count(t => t.StartsWith('L'))), Is.EqualTo(new[] { 5, 5, 2 }));
        Assert.That(pages[^1], Does.Contain("TOTAL"));
    }

    // The group ends with the 10th record: its footer stays on that page, and no page follows.
    [Test]
    public async Task NoPageFollowsTheLastRecord()
    {
        var pages = await Pages(Report(count: 5), Lines(10));

        Assert.That(pages.Select(p => p.Count(t => t.StartsWith('L'))), Is.EqualTo(new[] { 5, 5 }));
        Assert.That(pages[^1], Does.Contain("TOTAL"));
    }

    [TestCase(5, new[] { 5, 5, 2 })]
    [TestCase(0, new[] { 12 })]
    public async Task AParameterFormula_TakesTheParametersValue(int perPage, int[] expected)
    {
        var pages = await Pages(Report(formula: "{?LinesPerPage}"), Lines(12),
            new Dictionary<string, object?> { ["LinesPerPage"] = perPage });

        Assert.That(pages.Select(p => p.Count(t => t.StartsWith('L'))), Is.EqualTo(expected));
    }

    // Invoices whose header prints: a header row per account, then its lines, and a footer
    // whose New Page After formula is footerBreak.
    private static ReportDefinition Invoices(int count, string? footerBreak = null) => new()
    {
        ReportTitle = "Invoices",
        Fields = [
            new DatabaseField { Name = "Account", ColumnName = "Account", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Line", ColumnName = "Line", TableName = "T", DataType = "String" }],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Account", TableName = "T" }],
        Sections = [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [
                new FieldObject { Name = "AccountField", FieldName = "T.Account", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.Details, HeightTwips = 240, NewPageAfterRecords = count, Objects = [
                new FieldObject { Name = "LineField", FieldName = "Line", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, NewPageAfterFormula = footerBreak,
                Objects = [new TextObject { Name = "Total", Text = "TOTAL", Bounds = new(0, 0, 1440, 240) }] }]
    };

    // perAccount lines for each of the accounts, read in turn (A, B, C, A, B, C, ...), so the
    // groups are not in the order the records come.
    private static DataTable Accounts(int accounts, int perAccount)
    {
        var data = new DataTable();
        data.Columns.Add("Account", typeof(string));
        data.Columns.Add("Line", typeof(string));
        for (int i = 0; i < perAccount; i++)
            for (int a = 0; a < accounts; a++)
                data.Rows.Add($"Acct{(char)('A' + a)}", $"L{(char)('A' + a)}{i + 1}");
        return data;
    }

    // Each page as its accounts (an account header) and lines, in order.
    private static List<string> Summary(List<List<string>> pages) =>
        pages.Select(p => string.Join(" ", p.Where(t => t.StartsWith("Acct") || t.StartsWith('L') || t == "TOTAL")
            .Select(t => t.StartsWith("Acct") ? "H" + t[4..] : t == "TOTAL" ? "F" : t[1..]))).ToList();

    // The count runs on across groups: four groups of three, four lines a page, and the
    // header of a group opened on the 4th line prints with it.
    [Test]
    public async Task WithGroupHeaders_TheCountRunsOnAcrossGroups()
    {
        var pages = await Pages(Invoices(count: 4), Accounts(4, 3));

        Assert.That(pages.Select(p => p.Count(t => t.StartsWith('L'))), Is.EqualTo(new[] { 4, 4, 4 }));
        Assert.That(Summary(pages)[0], Does.StartWith("HA A1 A2 A3 F HB B1"));
    }

    // A record after the Nth that opens a group starts the new page with the group's header:
    // three groups of three, three lines a page, are a group to a page.
    [Test]
    public async Task WithGroupHeaders_AGroupOpenedAfterTheNthStartsTheNewPage()
    {
        var pages = await Pages(Invoices(count: 3), Accounts(3, 3));

        Assert.That(Summary(pages), Is.EqualTo(new[] { "HA A1 A2 A3 F", "HB B1 B2 B3 F", "HC C1 C2 C3 F" }));
    }

    // A footer's New Page After formula whose Count names no group reads the whole report's
    // count: twelve here, so "> 11" starts a page after every group and "= 3" after none.
    [TestCase("Count({T.Line}) > 11", 4)]
    [TestCase("Count({T.Line}) = 3", 1)]
    public async Task AFootersNewPageAfter_CountsTheWholeReport(string formula, int expectedPages)
    {
        var pages = await Pages(Invoices(count: 0, footerBreak: formula), Accounts(4, 3));

        Assert.That(pages, Has.Count.EqualTo(expectedPages));
    }
}
