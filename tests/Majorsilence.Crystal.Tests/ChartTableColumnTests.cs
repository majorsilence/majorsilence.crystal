using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;

namespace Majorsilence.Crystal.Tests;

// Two tables with a column of one name: Crystal charts the column of the table the chart, or
// the group it charts, names. A DataSet has one field per name, the first table's.
[TestFixture]
public class ChartTableColumnTests
{
    private static ReportDefinition Report(ChartObject chart, GroupDefinition? group = null) => new()
    {
        ReportTitle = "Two Tables",
        DataSources = [new DataSource { Name = "DS", Tables = [.. new[] { "Account", "Ledger" }.Select(t => new TableDefinition
        {
            Name = t, Alias = t, Columns = [new ColumnDefinition { Name = "Branch", DataType = "String" },
                new ColumnDefinition { Name = "Posted", DataType = "DateTime" }, new ColumnDefinition { Name = "Balance", DataType = "Float64" }],
        })] }],
        Fields =
        [
            new DatabaseField { Name = "Branch", TableName = "Account", ColumnName = "Branch", DataType = "String" },
            new DatabaseField { Name = "Posted", TableName = "Account", ColumnName = "Posted", DataType = "DateTime" },
            new DatabaseField { Name = "Balance", TableName = "Account", ColumnName = "Balance", DataType = "Float64" },
            new DatabaseField { Name = "Branch", TableName = "Ledger", ColumnName = "Branch", DataType = "Int32" },
            new DatabaseField { Name = "Posted", TableName = "Ledger", ColumnName = "Posted", DataType = "DateTime" },
            new DatabaseField { Name = "Balance", TableName = "Ledger", ColumnName = "Balance", DataType = "Float64" },
        ],
        Groups = group is null ? [] : [group],
        Sections = [new Section { Type = SectionType.ReportFooter, HeightTwips = 4400, Objects = [chart] }],
    };

    private static ChartObject Chart(string[] fields, string[] tables, string seriesTable) => new()
    {
        Name = "Graph1", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
        CategoryFields = [.. fields], CategoryTables = [.. tables], SeriesField = "Balance", SeriesTable = seriesTable,
    };

    private static (string Group, string Label, string Value, string? Sort) Charted(ReportDefinition report)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        var chart = doc.Descendants(ns + "Chart").Single();
        var category = chart.Descendants(ns + "DynamicCategories").First();
        return (category.Descendants(ns + "GroupExpression").First().Value, category.Element(ns + "Label")!.Value,
            chart.Descendants(ns + "DataValue").First().Element(ns + "Value")!.Value,
            category.Descendants(ns + "SortExpression").FirstOrDefault()?.Value);
    }

    [Test]
    public void AChart_ReadsTheTablesItNames()
    {
        var (group, label, value, _) = Charted(Report(Chart(["Branch"], ["Ledger"], "Ledger")));

        Assert.That(group, Is.EqualTo("=Fields!Ledger_Branch.Value"));
        Assert.That(label, Does.StartWith("=Format(Fields!Ledger_Branch.Value"), "the ledger's is a whole number, the account's is text");
        Assert.That(value, Does.Contain("Fields!Ledger_Balance.Value"));
    }

    // A chart on the first table's column, or one that names only the column, is as it was.
    [TestCase("Account")]
    [TestCase("")]
    public void AChartOfTheFirstTable_ReadsTheColumnsField(string table)
    {
        var (group, label, value, _) = Charted(Report(Chart(["Branch"], [table], table)));

        Assert.That((group, label), Is.EqualTo(("=Fields!Branch.Value", "=Fields!Branch.Value")));
        Assert.That(value, Does.Contain("Fields!Balance.Value"));
    }

    // A chart of one of the report's groups breaks on that group's interval, and in its order.
    [Test]
    public void AChartOfADateGroup_BreaksOnItsInterval()
    {
        var group = new GroupDefinition { Level = 0, FieldName = "Posted", TableName = "Ledger", Condition = GroupCondition.Annually };

        var (yearly, _, _, sort) = Charted(Report(Chart(["Posted"], ["Ledger"], "Account"), group));

        Assert.That(yearly, Does.Contain("\"yyyy\"").And.Contain("Fields!Ledger_Posted.Value").And.Not.Contain("Fields!Posted.Value"));
        Assert.That(sort, Does.Contain("Fields!Ledger_Posted.Value").And.Not.Contain("Fields!Posted.Value"));
    }

    // The second's value is stored by its column alone, with no table.
    [TestCase("parking__chart_stock.rpt", "orders")]
    [TestCase("parking__orders.rpt", "")]
    public void TheParser_KeepsTheTablesAChartNames(string name, string seriesTable)
    {
        string path = Path.GetFullPath($"../../../../rpt-corpus-external/{name}", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, $"{name} not found - run scripts/download-test-rpts.sh");
        var charts = RptParser.Parse(path).Report!.Sections.SelectMany(s => s.Objects).OfType<ChartObject>().ToList();

        Assert.That(charts, Is.Not.Empty);
        foreach (var chart in charts)
        {
            Assert.That(chart.CategoryTables, Has.Count.EqualTo(chart.CategoryFields.Count).And.All.EqualTo("orders"));
            Assert.That(chart.SeriesTable, Is.EqualTo(seriesTable));
        }
    }
}
