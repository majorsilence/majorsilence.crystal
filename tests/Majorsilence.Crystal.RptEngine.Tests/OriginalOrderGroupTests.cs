using System.Data;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A group in original order prints its records as they come, starting an instance wherever
/// its value or a group's above it changes, so one value can head several instances; the
/// groups around it still sort.
/// </summary>
[TestFixture]
public class OriginalOrderGroupTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static ReportDefinition Report(params GroupDefinition[] groups) => new()
    {
        ReportTitle = "Runs",
        Fields =
        [
            new DatabaseField { Name = "T.Region", TableName = "T", ColumnName = "Region", DataType = "String" },
            new DatabaseField { Name = "T.Dept", TableName = "T", ColumnName = "Dept", DataType = "String" },
            new DatabaseField { Name = "T.Code", TableName = "T", ColumnName = "Code", DataType = "String" },
        ],
        Groups = [.. groups],
        Sections =
        [
            .. groups.Select(g => new Section
            {
                Type = SectionType.GroupHeader, GroupLevel = g.Level, HeightTwips = 300, Objects =
                    [new FieldObject { FieldName = $"Group #{g.Level + 1} Name", Bounds = new(g.Level * 1440, 0, 1440, 240) }]
            }),
            new Section { Type = SectionType.Details, HeightTwips = 300, Objects =
                [new FieldObject { FieldName = "Code", Bounds = new(3000, 0, 1440, 240) }] },
        ]
    };

    private static DataTable Data(params (string Region, string Dept, string Code)[] rows)
    {
        var data = new DataTable();
        data.Columns.Add("Region", typeof(string));
        data.Columns.Add("Dept", typeof(string));
        data.Columns.Add("Code", typeof(string));
        foreach (var (region, dept, code) in rows)
            data.Rows.Add(region, dept, code);
        return data;
    }

    // Every line printed, top to bottom.
    private static async Task<List<string>> Printed(ReportDefinition definition, DataTable data,
        Dictionary<string, object?>? parameters = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "originalorder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var overrides = new RuntimeOverrides { Data = data };
            foreach (var (name, value) in parameters ?? [])
                overrides.Parameters[name] = value;
            using var report = await ReportEngine.LoadAsync(definition, overrides, dir, []);
            using var pages = await report.BuildPages();
            return pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>()
                .Where(t => !string.IsNullOrEmpty(t.Text) && t.Text != "Runs")
                .OrderBy(t => t.Y).Select(t => t.Text).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task OriginalOrder_PrintsEachRunAsItComes()
    {
        var report = Report(new GroupDefinition { Level = 0, FieldName = "Dept", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder });
        var data = Data(("", "D2", "c1"), ("", "D2", "c2"), ("", "D1", "c3"), ("", "D3", "c4"), ("", "D1", "c5"));

        Assert.That(await Printed(report, data),
            Is.EqualTo(new[] { "D2", "c1", "c2", "D1", "c3", "D3", "c4", "D1", "c5" }));
    }

    [Test]
    public async Task Ascending_StillGathersEachValue()
    {
        var report = Report(new GroupDefinition { Level = 0, FieldName = "Dept", TableName = "T" });
        var data = Data(("", "D2", "c1"), ("", "D2", "c2"), ("", "D1", "c3"), ("", "D3", "c4"), ("", "D1", "c5"));

        Assert.That(await Printed(report, data),
            Is.EqualTo(new[] { "D1", "c3", "c5", "D2", "c1", "c2", "D3", "c4" }));
    }

    [Test]
    public async Task UnderASortedGroup_RunsAreTakenInTheSortedOrder()
    {
        // Sorted by region, the north's records come together and its two D1 records meet; the
        // south's D1 is another instance, under its own region.
        var report = Report(
            new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" },
            new GroupDefinition { Level = 1, FieldName = "Dept", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder });
        var data = Data(("N", "D2", "c1"), ("S", "D1", "c2"), ("N", "D1", "c3"), ("S", "D3", "c4"), ("N", "D1", "c5"));

        Assert.That(await Printed(report, data),
            Is.EqualTo(new[] { "N", "D2", "c1", "D1", "c3", "c5", "S", "D1", "c2", "D3", "c4" }));
    }

    // A group in original order with one that sorts inside it, and a record sort field.
    private static ReportDefinition SortedInsideOriginalOrder(string? formula = null, bool convertNulls = true)
    {
        var report = Report(
            new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder, SortOrderFormula = formula },
            new GroupDefinition { Level = 1, FieldName = "Dept", TableName = "T" });
        return new()
        {
            ReportTitle = report.ReportTitle, Fields = report.Fields, Groups = report.Groups, Sections = report.Sections,
            SortFields = [new SortField { FieldName = "Code", TableName = "T", Direction = SortDirection.Descending }],
            ConvertDatabaseNulls = convertNulls,
        };
    }

    [Test]
    public async Task InsideAGroupInOriginalOrder_EachInstanceSorts()
    {
        // The two D1 records of the first N meet, the codes under them run down, and the N
        // that comes back after S is an instance of its own.
        var data = Data(("N", "D2", "c1"), ("N", "D1", "c2"), ("N", "D2", "c3"), ("N", "D1", "c4"), ("S", "D1", "c5"), ("N", "D1", "c6"));

        Assert.That(await Printed(SortedInsideOriginalOrder(), data),
            Is.EqualTo(new[] { "N", "D1", "c4", "c2", "D2", "c3", "c1", "S", "D1", "c5", "N", "D1", "c6" }));
    }

    [Test]
    public async Task InsideAnOriginalOrderAFormulaGives_WithNullsKept_NothingSorts()
    {
        // Where the direction is a formula's and Convert Database NULL Values to Default is
        // off, the D1 records under N are two instances and the codes print as they came.
        var data = Data(("N", "D1", "c1"), ("N", "D2", "c2"), ("N", "D1", "c3"), ("S", "D1", "c4"), ("S", "D1", "c5"));
        Task<List<string>> With(string? formula, bool convertNulls) => Printed(SortedInsideOriginalOrder(formula, convertNulls), data);

        string[] sorted = ["N", "D1", "c3", "c1", "D2", "c2", "S", "D1", "c5", "c4"];
        Assert.That(await With("crOriginalOrder", false), Is.EqualTo(new[] { "N", "D1", "c1", "D2", "c2", "D1", "c3", "S", "D1", "c4", "c5" }));
        Assert.That(await With("crOriginalOrder", true), Is.EqualTo(sorted));
        Assert.That(await With(null, false), Is.EqualTo(sorted));
    }

    [Test]
    public async Task ADirectionAFormulaTakesFromAParameter_IsTheOneTheValueGives()
    {
        var data = Data(("", "D2", "c1"), ("", "D1", "c2"), ("", "D2", "c3"));
        async Task<List<string>> With(object value)
        {
            var report = Report(new GroupDefinition { Level = 0, FieldName = "Dept", TableName = "T",
                SortOrderFormula = "if {?As Entered} then crOriginalOrder else crDescendingOrder" });
            report.Fields.Add(new ParameterField { Name = "As Entered", DataType = "Boolean" });
            return await Printed(report, data, new() { ["As Entered"] = value });
        }

        Assert.That(await With(true), Is.EqualTo(new[] { "D2", "c1", "D1", "c2", "D2", "c3" }));
        Assert.That(await With(false), Is.EqualTo(new[] { "D2", "c1", "c3", "D1", "c2" }));
    }

    [Test]
    public void TheGroupBreaksAndSortsOnItsRun_BeforeItsValue()
    {
        // Without the run column the run is empty everywhere and the value decides, as before.
        string rdl = new RdlConverter().Convert(Report(
            new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" },
            new GroupDefinition { Level = 1, FieldName = "Dept", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder }));

        var doc = System.Xml.Linq.XDocument.Parse(rdl);
        var ns = doc.Root!.Name.Namespace;
        List<string> Keys(string group, string element) => doc.Descendants(ns + "TableGroup")
            .Single(g => (string?)g.Element(ns + "Grouping")?.Attribute("Name") == group)
            .Descendants(ns + element).Select(e => e.Value).ToList();

        Assert.That(Keys("Group2", "GroupExpression"), Is.EqualTo(new[] { "=Fields!CrystalGroupRun1.Value", "=Fields!Dept.Value" }));
        Assert.That(Keys("Group2", "SortExpression"), Is.EqualTo(new[] { "=Fields!CrystalGroupRun1.Value", "=Fields!Dept.Value" }));
        Assert.That(Keys("Group1", "GroupExpression"), Is.EqualTo(new[] { "=Fields!Region.Value" }));
        Assert.That(doc.Descendants(ns + "Field").Select(f => (string?)f.Attribute("Name")), Has.Member("CrystalGroupRun1"));
    }

    [Test]
    public void OnTwoLinkedTables_TheGroupKeepsBreakingOnItsValue()
    {
        // Records from two linked tables come in the order Crystal joins them, which the data
        // given the renderer need not have.
        var report = Report(new GroupDefinition { Level = 0, FieldName = "Dept", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder });
        report.DataSources.Add(new Model.DataSource { Name = "Db", Tables = [new TableDefinition { Name = "T", Alias = "T" }, new TableDefinition { Name = "U", Alias = "U" }] });
        report.Fields.Add(new DatabaseField { Name = "U.Note", TableName = "U", ColumnName = "Note", DataType = "String" });
        report.TableLinks.Add(new TableLink { SourceTable = "T", SourceColumn = "Code", TargetTable = "U", TargetColumn = "Code" });

        string rdl = new RdlConverter().Convert(report);
        Assert.That(rdl, Does.Not.Contain("CrystalGroupRun"));
        var data = Data(("", "D2", "c1"), ("", "D1", "c2"));
        Assert.That(TableJoiner.AddGroupRuns(report, data), Is.SameAs(data));
    }

    [Test]
    public async Task WithASecondTableNothingReads_RecordsStillComeInTheirOrder()
    {
        // Crystal reads no records from a table that no field, formula or link names, so the
        // records come as the one table has them: a report listing its procedure twice
        // printed its groups sorted, every value gathered into one instance.
        var report = Report(new GroupDefinition { Level = 0, FieldName = "Dept", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder });
        report.DataSources.Add(new Model.DataSource { Name = "Db", Tables = [new TableDefinition { Name = "T", Alias = "T" }, new TableDefinition { Name = "U", Alias = "U" }] });
        var data = Data(("", "D2", "c1"), ("", "D1", "c2"), ("", "D2", "c3"));

        Assert.That(new RdlConverter().Convert(report), Does.Contain("CrystalGroupRun0"));
        Assert.That(await Printed(report, data), Is.EqualTo(new[] { "D2", "c1", "D1", "c2", "D2", "c3" }));
    }

    [Test]
    public void ASecondTableOnlyAFormulaReads_StillCounts()
    {
        var report = Report(new GroupDefinition { Level = 0, FieldName = "Dept", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder });
        report.DataSources.Add(new Model.DataSource { Name = "Db", Tables = [new TableDefinition { Name = "T", Alias = "T" }, new TableDefinition { Name = "U", Alias = "U" }] });
        report.RecordSelectionFormula = "{U.Active} = true";
        report.TableLinks.Add(new TableLink { SourceTable = "T", SourceColumn = "Code", TargetTable = "U", TargetColumn = "Code" });

        Assert.That(new RdlConverter().Convert(report), Does.Not.Contain("CrystalGroupRun"));
    }

    [Test]
    public async Task OnTwoTablesNoLinkJoins_EachRowOfTheFirstIsAnInstanceOfItsOwn()
    {
        // Crystal takes every row of the second table with each row of the first, so a value
        // comes back once the other rows have come between. Gathered into one instance, a form
        // printed for each customer printed once, with its amounts doubled.
        var report = Report(
            new GroupDefinition { Level = 0, FieldName = "Dept", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder },
            new GroupDefinition { Level = 1, FieldName = "Note", TableName = "U", SortOrder = GroupSortOrder.OriginalOrder });
        report.DataSources.Add(new Model.DataSource { Name = "Db", Tables = [new TableDefinition { Name = "T", Alias = "T" }, new TableDefinition { Name = "U", Alias = "U" }] });
        report.Fields.Add(new DatabaseField { Name = "U.Note", TableName = "U", ColumnName = "Note", DataType = "String" });
        var notes = new DataTable();
        notes.Columns.Add("Note", typeof(string));
        notes.Rows.Add("n1");
        notes.Rows.Add("n2");
        var warnings = new List<string>();

        var joined = TableJoiner.Join(report, new Dictionary<string, DataTable>
            { ["T"] = Data(("", "D1", "c1"), ("", "D2", "c2"), ("", "D1", "c3")), ["U"] = notes }, warnings);

        Assert.That(await Printed(report, joined), Is.EqualTo(new[]
            { "D1", "n1", "c1", "n2", "c1", "D2", "n1", "c2", "n2", "c2", "D1", "n1", "c3", "n2", "c3" }));
    }

    [Test]
    public void AddGroupRuns_NumbersRunsInCrystalsOrder_AndLeavesTheCallersTable()
    {
        var report = Report(
            new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" },
            new GroupDefinition { Level = 1, FieldName = "Dept", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder });
        var data = Data(("N", "D2", "c1"), ("S", "D1", "c2"), ("N", "D1", "c3"), ("S", "D3", "c4"), ("N", "D1", "c5"));

        var runs = TableJoiner.AddGroupRuns(report, data);

        Assert.That(data.Columns.Contains(RdlConverter.GroupRunField(1)), Is.False);
        Assert.That(runs.Rows.Cast<DataRow>().Select(r => (int)r[RdlConverter.GroupRunField(1)]),
            Is.EqualTo(new[] { 1, 3, 2, 4, 2 }));
    }

    [Test]
    public void AddGroupRuns_WithAGroupOnAFormula_AndNoValuesForIt_AddsNoRun()
    {
        // A formula group's values cannot be read from the data; without the values the
        // renderer evaluated, the group in original order breaks on its value, as it would
        // with no run.
        var report = Report(
            new GroupDefinition { Level = 0, FieldName = "@Zone" },
            new GroupDefinition { Level = 1, FieldName = "Dept", TableName = "T", SortOrder = GroupSortOrder.OriginalOrder });
        var data = Data(("N", "D2", "c1"), ("S", "D1", "c2"));

        Assert.That(TableJoiner.AddGroupRuns(report, data), Is.SameAs(data));
    }

    [Test]
    public void AddGroupRuns_OnAFormula_NumbersRunsOnItsValues()
    {
        var report = Report(new GroupDefinition { Level = 0, FieldName = "@Zone", SortOrder = GroupSortOrder.OriginalOrder });
        var data = Data(("", "", "c1"), ("", "", "c2"), ("", "", "c3"), ("", "", "c4"));
        var zones = new Dictionary<int, IReadOnlyList<object?>> { [0] = new object?[] { "Z2", "Z2", "Z1", "Z2" } };

        var runs = TableJoiner.AddGroupRuns(report, data, null, zones);

        Assert.That(runs.Rows.Cast<DataRow>().Select(r => (int)r[RdlConverter.GroupRunField(0)]),
            Is.EqualTo(new[] { 1, 1, 2, 3 }));
    }

    private static ReportDefinition FormulaGroupReport(params GroupDefinition[] groups)
    {
        var report = Report(groups);
        report.Fields.Add(new FormulaField { Name = "Zone", FormulaText = "{T.Dept} + \"-\" + {T.Region}", ResultType = "String" });
        return report;
    }

    [Test]
    public void OnAFormula_TheGroupBreaksOnItsRun()
    {
        string rdl = new RdlConverter().Convert(FormulaGroupReport(
            new GroupDefinition { Level = 0, FieldName = "@Zone", SortOrder = GroupSortOrder.OriginalOrder }));

        var doc = System.Xml.Linq.XDocument.Parse(rdl);
        var ns = doc.Root!.Name.Namespace;
        Assert.That(doc.Descendants(ns + "Grouping").Single().Descendants(ns + "GroupExpression").First().Value,
            Is.EqualTo("=Fields!CrystalGroupRun0.Value"));
    }

    [Test]
    public async Task OnAFormula_PrintsEachRunAsItComes()
    {
        // Crystal evaluates the formula on each record and starts an instance wherever its
        // value changes, so the same value heads two instances.
        var report = FormulaGroupReport(new GroupDefinition { Level = 0, FieldName = "@Zone", SortOrder = GroupSortOrder.OriginalOrder });
        report.Sections[0].Objects[0] = new FieldObject { FieldName = "@Zone", Bounds = new(0, 0, 1440, 240) };
        var data = Data(("N", "D2", "c1"), ("N", "D2", "c2"), ("N", "D1", "c3"), ("S", "D2", "c4"), ("N", "D2", "c5"));

        Assert.That(await Printed(report, data),
            Is.EqualTo(new[] { "D2-N", "c1", "c2", "D1-N", "c3", "D2-S", "c4", "D2-N", "c5" }));
    }

    [Test]
    public async Task OnAFormula_UnderARecordSelection_RunsCountTheRowsItKeeps()
    {
        // With c2 left out, c1 and c3 come together as one instance; c5 is another.
        var report = FormulaGroupReport(new GroupDefinition { Level = 0, FieldName = "@Zone", SortOrder = GroupSortOrder.OriginalOrder });
        report.Sections[0].Objects[0] = new FieldObject { FieldName = "@Zone", Bounds = new(0, 0, 1440, 240) };
        report.RecordSelectionFormula = "{T.Code} <> \"c2\"";
        var data = Data(("N", "D1", "c1"), ("N", "D2", "c2"), ("N", "D1", "c3"), ("N", "D2", "c4"), ("N", "D1", "c5"));

        Assert.That(await Printed(report, data),
            Is.EqualTo(new[] { "D1-N", "c1", "c3", "D2-N", "c4", "D1-N", "c5" }));
    }
}
