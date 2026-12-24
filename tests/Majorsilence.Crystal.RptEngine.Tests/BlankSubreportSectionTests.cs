using System.Data;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A subreport set to Suppress Blank Subreport prints nothing where it has no records, its
/// report header and frame included, and a section set to Suppress Blank Section that holds
/// nothing else takes no room on that record. Ours left the section's height under every
/// record, and a work order that fits on a page ran to two.
/// </summary>
[TestFixture]
public class BlankSubreportSectionTests
{
    private const int LineTwips = 240, NotesTwips = 600;

    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static DatabaseField Column(string table, string column, string type = "String") =>
        new() { Name = $"{table}.{column}", TableName = table, ColumnName = column, DataType = type };

    // Jobs, each with its notes in a subreport under its line: a heading in the subreport's
    // report header, and a line for each note.
    private static ReportDefinition Jobs(bool suppressBlankSection = true, string selection = "{Notes.Job} = {?Pm-Jobs.Job}", string? suppress = null) => new()
    {
        ReportTitle = "Jobs",
        Fields = [Column("Jobs", "Job")],
        Sections =
        [
            new Section { Type = SectionType.Details, HeightTwips = LineTwips, Objects =
                [new FieldObject { Name = "JobField", FieldName = "Job", Bounds = new(0, 0, 1440, LineTwips) }] },
            new Section { Type = SectionType.Details, HeightTwips = NotesTwips, SuppressBlank = suppressBlankSection, SuppressFormula = suppress, Objects =
                [new SubreportObject
                {
                    Name = "Notes", SubreportName = "Notes", SuppressBlank = true, Bounds = new(1440, 0, 5760, NotesTwips),
                    Format = new ObjectFormat { BorderTop = 1, BorderBottom = 1, BorderLeft = 1, BorderRight = 1 },
                    Links = { ["Pm-Jobs.Job"] = "Jobs.Job" },
                    Report = new()
                    {
                        ReportTitle = "Notes",
                        Fields = [Column("Notes", "Job"), Column("Notes", "Note"), new ParameterField { Name = "Pm-Jobs.Job", DataType = "String" }],
                        RecordSelectionFormula = selection,
                        Sections =
                        [
                            new Section { Type = SectionType.ReportHeader, HeightTwips = LineTwips, Objects =
                                [new TextObject { Name = "Heading", Text = "Notes:", Bounds = new(0, 0, 1440, LineTwips) }] },
                            new Section { Type = SectionType.Details, HeightTwips = LineTwips, Objects =
                                [new FieldObject { Name = "NoteField", FieldName = "Note", Bounds = new(0, 0, 2880, LineTwips) }] },
                        ],
                    },
                }] },
        ],
    };

    private static DataTable Table(string[] columns, params object?[][] rows)
    {
        var table = new DataTable();
        foreach (string column in columns) table.Columns.Add(column);
        foreach (var row in rows) table.Rows.Add(row);
        return table;
    }

    // What prints down the page, with each line's distance in twips below the first job.
    private static async Task<List<(string Text, int Down)>> Printed(ReportDefinition report)
    {
        string dir = Path.Combine(Path.GetTempPath(), "blanksubreport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var overrides = new RuntimeOverrides
            {
                Data = Table(["Job"], ["J1"], ["J2"], ["J3"]),
                SubreportData = { ["Notes"] = Table(["Job", "Note"], ["J2", "Call first"]) },
            };
            using var loaded = await ReportEngine.LoadAsync(report, overrides, dir, []);
            using var pages = await loaded.BuildPages();
            Assert.That(loaded.ErrorMaxSeverity, Is.LessThan(8), string.Join(" | ", loaded.ErrorItems?.Cast<string>() ?? []));
            var texts = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>()
                .Where(t => !string.IsNullOrWhiteSpace(t.Text)).OrderBy(t => t.Y).ToList();
            return texts.Select(t => (t.Text, (int)Math.Round((t.Y - texts[0].Y) * 20))).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task ASectionOfABlankSubreport_TakesNoRoomOnThatRecordAlone()
    {
        var printed = await Printed(Jobs());

        Assert.That(printed.Select(p => p.Text), Is.EqualTo(new[] { "J1", "J2", "Notes:", "Call first", "J3" }));
        Assert.That(printed.First(p => p.Text == "J2").Down, Is.EqualTo(LineTwips).Within(2), "J1 has no notes");
        Assert.That(printed.First(p => p.Text == "J3").Down, Is.EqualTo(2 * LineTwips + NotesTwips).Within(20), "J2 has");
    }

    [Test]
    public async Task WithoutSuppressBlankSection_TheRoomIsKept_AndTheHeadingIsNotPrinted()
    {
        var printed = await Printed(Jobs(suppressBlankSection: false));

        Assert.That(printed.Select(p => p.Text), Is.EqualTo(new[] { "J1", "J2", "Notes:", "Call first", "J3" }));
        Assert.That(printed.First(p => p.Text == "J2").Down, Is.EqualTo(LineTwips + NotesTwips).Within(20));
    }

    [Test]
    public async Task ASectionsOwnSuppressFormula_StillHidesIt()
    {
        var printed = await Printed(Jobs(suppress: "{Jobs.Job} = 'J2'"));

        Assert.That(printed.Select(p => p.Text), Is.EqualTo(new[] { "J1", "J2", "J3" }));
        Assert.That(printed[^1].Down, Is.EqualTo(2 * LineTwips).Within(2));
    }

    [Test]
    public void OnlyASelectionOnTheLinksAlone_IsFollowed()
    {
        static int Count(ReportDefinition report) => RdlConverter.BlankSubreports(report).Count();

        Assert.Multiple(() =>
        {
            Assert.That(Count(Jobs()), Is.EqualTo(1));
            Assert.That(Count(Jobs(selection: "")), Is.EqualTo(1), "prints all it is given");
            Assert.That(Count(Jobs(selection: "{?Pm-Jobs.Job} = {Notes.Job}\r\n// and {Notes.Note} <> ''")), Is.EqualTo(1));
            Assert.That(Count(Jobs(selection: "{Notes.Job} = {?Pm-Jobs.Job} and {Notes.Note} <> ''")), Is.Zero);
            Assert.That(Count(Jobs(selection: "{Notes.Job} = {?Pm-@Job Code}")), Is.Zero, "a formula of the report's");
            Assert.That(Count(Jobs(suppressBlankSection: false)), Is.Zero);
        });
    }

    [Test]
    public void AddBlankSubreports_TellsARecordNothingIsLinkedTo_AndLeavesTheCallersTable()
    {
        // Numbers and text that may be the same to the selection count as linked.
        var report = Jobs();
        var sub = report.Sections[1].Objects.OfType<SubreportObject>().Single();
        var data = new DataTable();
        data.Columns.Add("Job", typeof(object));
        foreach (object? job in new object?[] { "a1 ", 7.0, "8", null }) data.Rows.Add(job);

        List<int> Blank(DataTable? notes)
        {
            var result = TableJoiner.AddBlankSubreports(report, data, _ => notes);
            Assert.That(data.Columns, Has.Count.EqualTo(1));
            return result.Rows.Cast<DataRow>().Select(r => (int)r[RdlConverter.BlankSubreportField(sub)]).ToList();
        }

        Assert.Multiple(() =>
        {
            Assert.That(Blank(Table(["Job", "Note"], ["A1", "n"], ["7", "n"], ["", "n"])), Is.EqualTo(new[] { 0, 0, 1, 0 }));
            Assert.That(Blank(Table(["Job", "Note"])), Is.EqualTo(new[] { 1, 1, 1, 1 }), "no rows");
            Assert.That(Blank(null), Is.EqualTo(new[] { 1, 1, 1, 1 }), "no data");
            Assert.That(Blank(Table(["Task", "Note"], ["A1", "n"])), Is.EqualTo(new[] { 0, 0, 0, 0 }), "no such column: not known");
        });
    }
}
