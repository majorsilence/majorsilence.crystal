using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;
using DataSource = Majorsilence.Crystal.Model.DataSource;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// Two tables with a column of one name, both placed: each prints its own table's value, from
/// data given table by table and from a joined table with qualified columns. A joined table
/// with one column of the name gives both that one, as it did.
/// </summary>
[TestFixture]
public class TwoTablesOneColumnRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static ReportDefinition Report() => new()
    {
        ReportTitle = "Two Tables",
        DataSources = [new DataSource { Name = "DS", Tables = [.. new[] { "Account", "Ledger" }.Select(t => new TableDefinition
        {
            Name = t, Alias = t, Columns = [new ColumnDefinition { Name = "Code", DataType = "Int32" },
                new ColumnDefinition { Name = "Balance", DataType = "Float64" }],
        })] }],
        TableLinks = [new TableLink { SourceTable = "Account", SourceColumn = "Code", TargetTable = "Ledger", TargetColumn = "Code" }],
        Fields =
        [
            new DatabaseField { Name = "Balance", TableName = "Account", ColumnName = "Balance", DataType = "Float64" },
            new DatabaseField { Name = "Balance", TableName = "Ledger", ColumnName = "Balance", DataType = "Float64" },
        ],
        Sections = [new Section { Type = SectionType.Details, HeightTwips = 300, Objects = [.. new[] { "Account", "Ledger" }
            .Select((t, i) => new FieldObject
            {
                Name = "Show" + i, TableName = t, FieldName = "Balance", Bounds = new(i * 1440, 0, 1400, 240),
                Format = new ObjectFormat { FormatString = "0.00" },
            })] }],
    };

    private static DataTable Table(string[] columns, params double[][] rows)
    {
        var table = new DataTable();
        foreach (string c in columns) table.Columns.Add(c, c.EndsWith("Code") ? typeof(int) : typeof(double));
        foreach (var r in rows) table.Rows.Add(r.Cast<object>().ToArray());
        return table;
    }

    private static async Task<List<string>> Lines(RuntimeOverrides data)
    {
        string dir = Path.Combine(Path.GetTempPath(), "twotables-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(Report(), data, dir, []);
            using var pages = await report.BuildPages();
            return pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>()
                .Where(t => t.Text.Length > 0)
                .GroupBy(t => t.Y).OrderBy(g => g.Key)
                .Select(g => string.Join(" ", g.OrderBy(t => t.X).Select(t => t.Text))).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task DataGivenTableByTable_PrintsEachTablesOwn() =>
        Assert.That(await Lines(new RuntimeOverrides { TableData =
        {
            ["Account"] = Table(["Code", "Balance"], [1, 10], [2, 20]),
            ["Ledger"] = Table(["Code", "Balance"], [1, 11.5], [2, 22.5]),
        } }), Is.EqualTo(new[] { "10.00 11.50", "20.00 22.50" }));

    [Test]
    public async Task AJoinedTable_PrintsEachTablesOwnWhereItHasBoth()
    {
        Assert.That(await Lines(new RuntimeOverrides { Data = Table(["Account.Balance", "Ledger.Balance"], [10, 11.5]) }),
            Is.EqualTo(new[] { "10.00 11.50" }));
        Assert.That(await Lines(new RuntimeOverrides { Data = Table(["Balance"], [10]) }),
            Is.EqualTo(new[] { "10.00 10.00" }), "one column of the name is both tables'");
    }
}
