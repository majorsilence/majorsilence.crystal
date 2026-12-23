using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// Data pushed to a subreport (<see cref="RuntimeOverrides.SubreportData"/>): the engine asks
/// for each subreport's data as it loads it, and the table given for that subreport is what
/// it prints. Checked on the laid-out pages, not on a PDF's text.
/// </summary>
[TestFixture]
public class SubreportDataTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static ReportDefinition Orders(string title) => new()
    {
        ReportTitle = title,
        Fields = [new DatabaseField { Name = "Item", ColumnName = "Item", TableName = "Orders", DataType = "String" }],
        Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
            new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 2880, 240) }] }]
    };

    private static SubreportObject Placed(string name, ReportDefinition report, int top) =>
        new() { Name = name, SubreportName = name, Bounds = new(0, top, 5760, 1200), Report = report };

    private static ReportDefinition Main(params SubreportObject[] subreports) => new()
    {
        ReportTitle = "Main",
        Sections = [
            new Section { Type = SectionType.ReportHeader, HeightTwips = 600, Objects = [
                new TextObject { Name = "Title", Text = "Main title", Bounds = new(0, 0, 2880, 240) }] },
            new Section { Type = SectionType.Details, HeightTwips = 4000, Objects = [.. subreports] }]
    };

    private static DataTable Items(params string[] items)
    {
        var table = new DataTable();
        table.Columns.Add("Item", typeof(string));
        foreach (var item in items) table.Rows.Add(item);
        return table;
    }

    private static async Task<(List<string> Printed, List<string> Warnings)> Render(ReportDefinition report, RuntimeOverrides overrides)
    {
        string dir = Path.Combine(Path.GetTempPath(), "subreportdata-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var warnings = new List<string>();
            using var engineReport = await ReportEngine.LoadAsync(report, overrides, dir, warnings);
            using var pages = await engineReport.BuildPages();
            Assert.That(engineReport.ErrorMaxSeverity, Is.LessThan(8), string.Join(" | ", engineReport.ErrorItems?.Cast<string>() ?? []));
            var printed = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>().Select(t => t.Text).ToList();
            return (printed, warnings);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task PushedRows_PrintInTheSubreport()
    {
        var overrides = new RuntimeOverrides { SubreportData = { ["Orders"] = Items("PUSHED-ONE", "PUSHED-TWO") } };

        var (printed, warnings) = await Render(Main(Placed("Orders", Orders("Orders"), 0)), overrides);

        Assert.That(printed, Is.SupersetOf(new[] { "Main title", "PUSHED-ONE", "PUSHED-TWO" }));
        Assert.That(warnings, Is.Empty);
    }

    // A subreport with no detail rows to print, such as one showing the parameters its parent
    // passed, prints with no data, as Crystal prints it.
    private static ReportDefinition Notes() => new()
    {
        ReportTitle = "Notes",
        Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 300, Objects = [
            new TextObject { Name = "NotesTitle", Text = "NOTES-TITLE", Bounds = new(0, 0, 2880, 240) }] }]
    };

    [Test]
    public async Task ASubreportWithNoDetails_PrintsWithNoData()
    {
        var (printed, _) = await Render(Main(Placed("Notes", Notes(), 0)), new RuntimeOverrides());

        Assert.That(printed, Is.SupersetOf(new[] { "Main title", "NOTES-TITLE" }));
    }

    // Titles can repeat, so each subreport is told apart by its companion's stem, not its title.
    [Test]
    public async Task TwoSubreportsWithTheSameTitle_EachPrintsItsOwnRows()
    {
        var overrides = new RuntimeOverrides
        {
            SubreportData = { ["OrdersA"] = Items("ONLY-IN-A"), ["OrdersB"] = Items("ONLY-IN-B") }
        };

        var (printed, _) = await Render(Main(Placed("OrdersA", Orders("Orders"), 0), Placed("OrdersB", Orders("Orders"), 1440)), overrides);

        Assert.That(printed.Count(t => t == "ONLY-IN-A"), Is.EqualTo(1));
        Assert.That(printed.Count(t => t == "ONLY-IN-B"), Is.EqualTo(1));
    }

    [Test]
    public async Task TheSubreportName_MatchesCaseInsensitively()
    {
        var overrides = new RuntimeOverrides { SubreportData = { ["orders"] = Items("PUSHED-ONE") } };

        var (printed, warnings) = await Render(Main(Placed("Orders", Orders("Orders"), 0)), overrides);

        Assert.That(printed, Does.Contain("PUSHED-ONE"));
        Assert.That(warnings, Is.Empty);
    }

    [Test]
    public async Task ANameThatMatchesNoSubreport_IsReported_AndTheOthersStillPrint()
    {
        var overrides = new RuntimeOverrides
        {
            SubreportData = { ["Orders"] = Items("PUSHED-ONE"), ["NoSuchSubreport"] = Items("NEVER") }
        };

        var (printed, warnings) = await Render(Main(Placed("Orders", Orders("Orders"), 0)), overrides);

        Assert.That(printed, Does.Contain("PUSHED-ONE"));
        Assert.That(printed, Does.Not.Contain("NEVER"));
        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("NoSuchSubreport"));
    }

    private static DataTable Rows(string columns, params object[][] rows)
    {
        var table = new DataTable();
        foreach (var name in columns.Split(',')) table.Columns.Add(name, typeof(object));
        foreach (var row in rows) table.Rows.Add(row);
        return table;
    }

    // A card slip: the payment and the wording, each linked to the copies to print.
    private static ReportDefinition CardSlip(bool linked = true)
    {
        static TableDefinition Table(string name) => new() { Name = name, Alias = name };
        static TableLink Link(string table, string column, string copyColumn) => new()
        {
            SourceTable = table, SourceColumn = column, TargetTable = "SlipCopy", TargetColumn = copyColumn,
            JoinType = TableJoinType.Inner, Operator = LinkOperator.Equal
        };
        static FieldObject Field(string table, string column, int left) =>
            new() { Name = column + "1", FieldName = column, TableName = table, Bounds = new(left, 0, 1800, 240) };

        var report = new ReportDefinition
        {
            ReportTitle = "Card slip",
            DataSources = [new Majorsilence.Crystal.Model.DataSource { Name = "DS", Tables = [Table("CardPayment"), Table("SlipText"), Table("SlipCopy")] }],
            Fields = [
                new DatabaseField { Name = "CardType", ColumnName = "CardType", TableName = "CardPayment", DataType = "String" },
                new DatabaseField { Name = "Thanks", ColumnName = "Thanks", TableName = "SlipText", DataType = "String" },
                new DatabaseField { Name = "CopyFor", ColumnName = "CopyFor", TableName = "SlipCopy", DataType = "String" }],
            Sections = [
                new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Objects = [
                    new TextObject { Name = "Heading", Text = "CARD-HEADING", Bounds = new(0, 0, 2880, 240) }] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    Field("CardPayment", "CardType", 0), Field("SlipCopy", "CopyFor", 1900), Field("SlipText", "Thanks", 3800)] }]
        };
        if (linked)
            report.TableLinks.AddRange([Link("CardPayment", "Id", "PaymentId"), Link("SlipText", "Lang", "Lang")]);
        return report;
    }

    private static Dictionary<string, DataTable> CardTables(bool rows) => new()
    {
        ["CardPayment"] = rows ? Rows("Id,CardType", [1, "VISA"], [2, "UNCOPIED"]) : Rows("Id,CardType"),
        ["SlipText"] = rows ? Rows("Lang,Thanks", ["en", "Thank you"], ["fr", "Merci"]) : Rows("Lang,Thanks"),
        ["SlipCopy"] = rows ? Rows("PaymentId,Lang,CopyFor", [1, "en", "Merchant"], [1, "fr", "Client"]) : Rows("PaymentId,Lang,CopyFor")
    };

    // One table per Crystal table, as the main report takes them, joined with the
    // subreport's own links.
    [Test]
    public async Task ASubreportOnSeveralTables_PrintsTheirJoinedRows()
    {
        var overrides = new RuntimeOverrides { SubreportTableData = { ["Card"] = CardTables(rows: true) } };

        var (printed, warnings) = await Render(Main(Placed("Card", CardSlip(), 0)), overrides);

        Assert.That(warnings, Is.Empty);
        Assert.That(printed.Where(t => t is not "Main title"), Is.EquivalentTo(new[]
        {
            "CARD-HEADING", "VISA", "Merchant", "Thank you", "VISA", "Client", "Merci"
        }));
    }

    [Test]
    public async Task ASubreportOnSeveralTables_WithNoRows_PrintsItsHeadingAlone()
    {
        var overrides = new RuntimeOverrides { SubreportTableData = { ["Card"] = CardTables(rows: false) } };

        var (printed, warnings) = await Render(Main(Placed("Card", CardSlip(), 0)), overrides);

        Assert.That(warnings, Is.Empty);
        Assert.That(printed.Where(t => t.Trim().Length > 0), Is.EquivalentTo(new[] { "Main title", "CARD-HEADING" }));
    }

    // Crystal combines unlinked tables row by row, so one with no rows leaves none.
    [TestCase(true, 0)]
    [TestCase(false, 8)]
    public async Task ASubreportOnUnlinkedTables_HasNoRowsWhenOneOfThemIsEmpty(bool oneEmpty, int rows)
    {
        var tables = CardTables(rows: true);
        if (oneEmpty) tables["SlipText"].Rows.Clear();
        var overrides = new RuntimeOverrides { SubreportTableData = { ["Card"] = tables } };

        var (printed, _) = await Render(Main(Placed("Card", CardSlip(linked: false), 0)), overrides);

        Assert.That(printed.Count(t => t is "Merchant" or "Client"), Is.EqualTo(rows));
    }

    [Test]
    public async Task SubreportTableData_IsReportedAsTableDataIs_AndComesBeforeSubreportData()
    {
        var tables = CardTables(rows: true);
        tables.Remove("SlipText");
        tables["Spare"] = Rows("x", [1]);
        var overrides = new RuntimeOverrides
        {
            SubreportData = { ["Card"] = Rows("CardType", ["FLATTENED"]) },
            SubreportTableData = { ["Card.rpt"] = tables, ["Nowhere"] = CardTables(rows: true) }
        };

        var (printed, warnings) = await Render(Main(Placed("Card", CardSlip(), 0)), overrides);

        Assert.That(printed, Does.Contain("VISA").And.Not.Contain("FLATTENED"));
        Assert.That(warnings, Is.EqualTo(new[]
        {
            "SubreportData: ignored for subreport 'Card.rpt', since SubreportTableData was given.",
            "SubreportTableData (Card.rpt): the subreport has no table named 'Spare'; it is not used.",
            "SubreportTableData (Card.rpt): no data was pushed for table 'SlipText'; it renders empty.",
            "SubreportTableData: no subreport named 'Nowhere'"
        }));
    }

    [Test]
    public void Analysis_GivesBothNamesOfASubreport()
    {
        var placed = Placed("Subreport1", CardSlip(), 0);
        placed.ReportName = "cardslip.rpt";

        var sub = RenderPrep.Analyze(Main(placed)).Subreports.Single();

        Assert.That((sub.SubreportName, sub.ObjectName), Is.EqualTo(("cardslip.rpt", "Subreport1")));
    }

    // A public report whose report footer holds a subreport reading its own copy of the
    // customer and order tables, parsed from the file as a host would render it.
    [Test]
    public async Task APublicReportsSubreport_PrintsTheRowsPushedToIt()
    {
        string path = Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Top5USAsubCanada.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "run scripts/download-test-rpts.sh");
        var report = RptParser.Parse(path).Report!;

        var orders = new DataTable();
        orders.Columns.Add("Customer Name", typeof(string));
        orders.Columns.Add("Country", typeof(string));
        orders.Columns.Add("Order Amount", typeof(decimal));
        orders.Rows.Add("ZZZ-SUBREPORT-CUSTOMER", "Canada", 123m);
        var main = new DataTable();
        main.Columns.Add("Customer Name", typeof(string));
        main.Columns.Add("Country", typeof(string));
        main.Columns.Add("Region", typeof(string));
        main.Columns.Add("Order Amount", typeof(decimal));
        main.Rows.Add("ZZZ-MAIN-CUSTOMER", "USA", "West", 999m);
        var overrides = new RuntimeOverrides { Data = main, SubreportData = { ["Subreport1"] = orders } };

        var (printed, warnings) = await Render(report, overrides);

        Assert.That(printed, Does.Contain("ZZZ-MAIN-CUSTOMER"), "the main report's own rows");
        Assert.That(printed, Does.Contain("ZZZ-SUBREPORT-CUSTOMER"), "the subreport's rows");
        Assert.That(warnings, Is.Empty);
    }

    // The Crystal runtime calls that subreport "CanadaOrders.rpt", its report's own name, and
    // a host's request names it so; the placed object is "Subreport1". Either name reaches it.
    [TestCase("CanadaOrders.rpt")]
    [TestCase("canadaorders")]
    [TestCase("Subreport1")]
    public async Task ASubreport_IsReachedByTheNameCrystalGivesIt(string name)
    {
        string path = Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Top5USAsubCanada.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "run scripts/download-test-rpts.sh");
        var report = RptParser.Parse(path).Report!;
        var sub = report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single();
        Assert.That((sub.SubreportName, sub.ReportName), Is.EqualTo(("Subreport1", "CanadaOrders.rpt")));

        var orders = new DataTable();
        orders.Columns.Add("Customer Name", typeof(string));
        orders.Columns.Add("Country", typeof(string));
        orders.Columns.Add("Order Amount", typeof(decimal));
        orders.Rows.Add("ZZZ-SUBREPORT-CUSTOMER", "Canada", 123m);
        // The subreport sits in a section that prints with the main report's rows.
        var main = new DataTable();
        main.Columns.Add("Customer Name", typeof(string));
        main.Columns.Add("Country", typeof(string));
        main.Columns.Add("Region", typeof(string));
        main.Columns.Add("Order Amount", typeof(decimal));
        main.Rows.Add("ZZZ-MAIN-CUSTOMER", "USA", "West", 999m);

        var (printed, warnings) = await Render(report, new RuntimeOverrides { Data = main, SubreportData = { [name] = orders } });

        Assert.That(printed, Does.Contain("ZZZ-SUBREPORT-CUSTOMER"));
        Assert.That(warnings, Is.Empty);
    }
}
