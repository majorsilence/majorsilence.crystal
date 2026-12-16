using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;

namespace Majorsilence.Crystal.Tests;

// Two tables with a column of one name. Crystal reads the column of the table a field names,
// wherever it names it: placed, in a text object, summarised, in a running total, sorted on,
// linked to a subreport or in a condition. A DataSet has one field per name, the first table's.
[TestFixture]
public class TwoTablesOneColumnTests
{
    private static ReportDefinition Report(ReportObject[] details, ReportField[]? extra = null,
        SortField[]? sorts = null, string? suppress = null, string[]? tables = null) => new()
    {
        ReportTitle = "Two Tables",
        ConvertDatabaseNulls = false,
        DataSources = [new DataSource { Name = "DS", Tables = [.. (tables ?? ["Account", "Ledger"]).Select(t => new TableDefinition
        {
            Name = t, Alias = t, Columns = [new ColumnDefinition { Name = "Balance", DataType = "Float64" }],
        })] }],
        Fields =
        [
            new DatabaseField { Name = "Balance", TableName = "Account", ColumnName = "Balance", DataType = "Float64" },
            new DatabaseField { Name = "Balance", TableName = "Ledger", ColumnName = "Balance", DataType = "Float64" },
            .. extra ?? [],
        ],
        SortFields = [.. sorts ?? []],
        Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, SuppressFormula = suppress, Objects = [.. details] }],
    };

    private static FieldObject Place(string table, int left, string field = "Balance", AggregateFunction? summary = null) =>
        new() { Name = "Show" + left, TableName = table, FieldName = field, SummaryFunction = summary, Bounds = new(left, 0, 1400, 240) };

    private static XDocument Convert(ReportDefinition report) => XDocument.Parse(new RdlConverter().Convert(report));

    private static Dictionary<string, string?> DataFields(XDocument doc) => doc.Descendants(doc.Root!.Name.Namespace + "Field")
        .ToDictionary(f => (string)f.Attribute("Name")!, f => (string?)f.Element(doc.Root.Name.Namespace + "DataField"));

    private static List<string> Values(XDocument doc) =>
        doc.Descendants(doc.Root!.Name.Namespace + "Textbox").Select(t => (string?)t.Element(doc.Root.Name.Namespace + "Value") ?? "").ToList();

    [Test]
    public void TwoPlacedColumns_EachReadsItsOwnTable()
    {
        var doc = Convert(Report([Place("Account", 0), Place("Ledger", 1440)]));

        Assert.That(DataFields(doc)["Balance"], Is.EqualTo("Account.Balance"));
        Assert.That(DataFields(doc)["Ledger_Balance"], Is.EqualTo("Ledger.Balance"));
        Assert.That(Values(doc).Where(v => v.Length > 0).Take(2),
            Is.EqualTo(new[] { "=Fields!Balance.Value", "=Fields!Ledger_Balance.Value" }));
    }

    [Test]
    public void ASummary_AddsUpItsOwnTablesColumn()
    {
        var report = Report([Place("Account", 0)]);
        report.Sections.Add(new Section { Type = SectionType.ReportFooter, HeightTwips = 240, Objects = [
            Place("Ledger", 0, summary: AggregateFunction.Sum)] });

        Assert.That(Values(Convert(report)), Has.Some.Contains("Sum(Fields!Ledger_Balance.Value"));
    }

    [Test]
    public void ATextObject_ReadsTheTableItNames()
    {
        var text = new TextObject { Name = "T", Text = "Owing {Ledger.Balance} of {Account.Balance}", Bounds = new(0, 0, 4000, 240) };
        string value = Values(Convert(Report([text]))).First(v => v.Contains("Owing"));

        Assert.That(value, Does.Contain("Fields!Ledger_Balance.Value").And.Contain("Fields!Balance.Value"));
    }

    [Test]
    public void ARunningTotal_AddsUpItsOwnTablesColumn()
    {
        var total = new RunningTotalField { Name = "Total", DataType = "Float64", SummarizedTableName = "Ledger", SummarizedFieldName = "Balance" };
        var doc = Convert(Report([Place("", 0, "#Total")], [total]));
        var ns = doc.Root!.Name.Namespace;

        Assert.That(doc.Descendants(ns + "Field").Single(f => (string?)f.Attribute("Name") == "Total").Element(ns + "Value")!.Value,
            Does.StartWith("=RunningValue(Fields!Ledger_Balance.Value"));
    }

    [Test]
    public void ASort_OrdersByItsOwnTablesColumn()
    {
        var doc = Convert(Report([Place("Account", 0)], sorts: [new SortField { TableName = "Ledger", FieldName = "Balance" }]));

        Assert.That(doc.Descendants(doc.Root!.Name.Namespace + "SortExpression").Select(e => e.Value),
            Is.EqualTo(new[] { "=Fields!Ledger_Balance.Value" }));
    }

    [Test]
    public void ASectionsCondition_TestsTheTableItNames()
    {
        var doc = Convert(Report([Place("Account", 0)], suppress: "{Ledger.Balance} = 0"));

        Assert.That(doc.Descendants(doc.Root!.Name.Namespace + "Hidden").Select(h => h.Value),
            Has.Some.Contains("Fields!Ledger_Balance.Value"));
    }

    [Test]
    public void ASubreportsLink_PassesTheTableItNames()
    {
        var sub = new SubreportObject { Name = "Sub1", SubreportName = "Sub1", Bounds = new(2880, 0, 2880, 240), Report = new ReportDefinition
        {
            Fields = [new ParameterField { Name = "Pm-Ledger.Balance", DataType = "Float64" }],
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Objects = [
                new TextObject { Name = "T", Text = "Sub", Bounds = new(0, 0, 1440, 240) }] }],
        } };
        sub.Links["Pm-Ledger.Balance"] = "Ledger.Balance";
        var doc = Convert(Report([Place("Account", 0), sub]));
        var ns = doc.Root!.Name.Namespace;

        Assert.That(doc.Descendants(ns + "Parameter").First().Element(ns + "Value")!.Value, Is.EqualTo("=Fields!Ledger_Balance.Value"));
    }

    // Nothing changes for a report that reads only the first table's column, whether or not its
    // fields name the table.
    [Test]
    public void OnlyTheFirstTablesColumnRead_AddsNoField()
    {
        string named = new RdlConverter().Convert(Report([Place("Account", 0)]));

        Assert.That(named, Is.EqualTo(new RdlConverter().Convert(Report([Place("", 0)]))));
        Assert.That(named, Does.Not.Contain("Ledger_Balance"));
    }

    // A field can keep the name of a table the report was moved off. Data given table by table
    // has no such column, so it stays with the field there is.
    [Test]
    public void AColumnOfATableTheReportDoesNotList_AddsNoField()
    {
        var doc = Convert(Report([Place("Ledger", 0)], tables: ["Account"]));

        Assert.That(DataFields(doc).Keys, Does.Not.Contain("Ledger_Balance"));
    }

    // The freight manifest heads each group with its own table's name column: region, country,
    // province, city, facility, carrier and service level each printed the shipment mode's.
    [Test]
    public void AReportThatPlacesSevenTablesNameColumns_PrintsEachTables()
    {
        string path = Path.GetFullPath("../../../../rpt-corpus-external/meridian_freight__07_operational_manifest.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "manifest not found - run scripts/download-test-rpts.sh");
        var report = RptParser.Parse(path).Report!;
        string[] tables = ["region", "country", "province", "city", "facility", "carrier", "service_level", "customer"];

        Assert.That(report.Sections.SelectMany(s => s.Objects).OfType<FieldObject>().Where(f => f.FieldName == "name").Select(f => f.TableName),
            Is.SupersetOf(tables));
        var values = Values(Convert(report));
        Assert.That(values, Is.SupersetOf(tables.Select(t => $"=Fields!{t}_name.Value")));
    }
}
