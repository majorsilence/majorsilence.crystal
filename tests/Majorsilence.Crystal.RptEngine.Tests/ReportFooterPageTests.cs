using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// Where a report's footer goes when it does not fit under the last record: to the next page,
/// alone. An empty one takes its height as well, and Crystal prints a last page with nothing
/// but the page header; ours was a page short. The last record stays where it fits.
/// </summary>
[TestFixture]
public class ReportFooterPageTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    // A page of eleven and a half lines under its header.
    private static ReportDefinition Listing(Section footer, Section? groupHeader = null, Section? groupFooter = null) => new()
    {
        ReportTitle = "Codes",
        Page = new PageLayout { WidthTwips = 12240, HeightTwips = 4000, TopMarginTwips = 500, BottomMarginTwips = 500, LeftMarginTwips = 500, RightMarginTwips = 500 },
        Fields =
        [
            new DatabaseField { Name = "T.Kind", TableName = "T", ColumnName = "Kind", DataType = "String" },
            new DatabaseField { Name = "T.Code", TableName = "T", ColumnName = "Code", DataType = "String" },
        ],
        Groups = groupHeader is null && groupFooter is null ? [] : [new GroupDefinition { Level = 0, FieldName = "Kind", TableName = "T" }],
        Sections =
        [
            new Section { Type = SectionType.PageHeader, HeightTwips = 240, Objects =
                [new TextObject { Name = "Head", Text = "HEAD", Bounds = new(0, 0, 1440, 240) }] },
            .. groupHeader is null ? Array.Empty<Section>() : [groupHeader],
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects =
                [new FieldObject { Name = "CodeField", FieldName = "Code", Bounds = new(0, 0, 1440, 240) }] },
            .. groupFooter is null ? Array.Empty<Section>() : [groupFooter],
            footer,
        ]
    };

    private static Section Empty(int height = 220) => new() { Type = SectionType.ReportFooter, HeightTwips = height };

    // What each page prints: its first and last text and how many records.
    private static async Task<List<string>> Printed(ReportDefinition report, params string[] codes)
    {
        var data = new DataTable();
        data.Columns.Add("Kind", typeof(string));
        data.Columns.Add("Code", typeof(string));
        foreach (string code in codes) data.Rows.Add(code[..1], code);

        string dir = Path.Combine(Path.GetTempPath(), "footerpage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var loaded = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await loaded.BuildPages();
            return pages.Cast<Page>().Select(p => string.Join(" ", p.Cast<PageItem>().OfType<PageText>()
                .Where(t => !string.IsNullOrWhiteSpace(t.Text)).OrderBy(t => t.Y).Select(t => t.Text))).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string[] Codes(int count) => Enumerable.Range(1, count).Select(i => $"A{i}").ToArray();

    [TestCase(10, 1)]
    [TestCase(11, 2)]
    public async Task AnEmptyReportFooterThatDoesNotFit_IsAPageOfItsOwn(int records, int pages)
    {
        var printed = await Printed(Listing(Empty()), Codes(records));

        Assert.That(printed, Is.EqualTo(new[] { "HEAD " + string.Join(" ", Codes(records)), "HEAD" }.Take(pages)));
    }

    [Test]
    public async Task ASuppressedEmptyReportFooter_TakesNoPage()
    {
        var footer = new Section { Type = SectionType.ReportFooter, HeightTwips = 220, Suppress = true };

        Assert.That(await Printed(Listing(footer), Codes(11)), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AReportFooterThatDoesNotFit_LeavesTheLastRecordWhereItFits()
    {
        var footer = new Section { Type = SectionType.ReportFooter, HeightTwips = 720, Objects =
            [new TextObject { Name = "End", Text = "END", Bounds = new(0, 0, 1440, 240) }] };

        Assert.That(await Printed(Listing(footer), Codes(10)), Is.EqualTo(new[] { "HEAD " + string.Join(" ", Codes(10)), "HEAD END" }));
    }

    [Test]
    public async Task ANewPageBeforeEachGroup_IsNoneAfterTheLast()
    {
        // The report's footer, empty or not, prints under the last group.
        Section Header() => new() { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, NewPageBefore = true };
        var end = new Section { Type = SectionType.ReportFooter, HeightTwips = 240, Objects =
            [new TextObject { Name = "End", Text = "END", Bounds = new(0, 0, 1440, 240) }] };

        Assert.That(await Printed(Listing(Empty(), groupHeader: Header()), "A1", "B1"), Is.EqualTo(new[] { "HEAD A1", "HEAD B1" }));
        Assert.That(await Printed(Listing(end, groupHeader: Header()), "A1", "B1"), Is.EqualTo(new[] { "HEAD A1", "HEAD B1 END" }));
    }

    [Test]
    public async Task ANewPageAfterEachGroup_LeavesTheEmptyReportFooterAPage()
    {
        var groupFooter = new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, NewPageAfter = true };

        Assert.That(await Printed(Listing(Empty(), groupFooter: groupFooter), "A1", "B1"), Is.EqualTo(new[] { "HEAD A1", "HEAD B1", "HEAD" }));
    }
}
