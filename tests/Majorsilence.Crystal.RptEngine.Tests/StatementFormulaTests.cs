using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A formula written as statements over variables of its own prints what Crystal computes
/// (#19): an address assembled from optional lines, the commonest such formula. It printed
/// nothing before, because an RDL expression has no variables.
/// </summary>
[TestFixture]
public class StatementFormulaTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private const string Address = """
        Local StringVar address := {T.Line1};
        if {T.Line2} <> "" then address := address + ", " + {T.Line2};
        if {T.City} <> "" then
        (
            address := address + ", " + {T.City};
            if {T.Code} <> "" then address := address + " " + {T.Code};
        );
        address
        """;

    private static ReportDefinition Report() => new()
    {
        ReportTitle = "Addresses",
        Fields = [
            new DatabaseField { Name = "Line1", ColumnName = "Line1", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Line2", ColumnName = "Line2", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "City", ColumnName = "City", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Code", ColumnName = "Code", TableName = "T", DataType = "String" },
            new FormulaField { Name = "Address", FormulaText = Address, ResultType = "String" }],
        Sections = [
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "AddressField", FieldName = "@Address", Bounds = new(0, 0, 8640, 240) }] }]
    };

    [Test]
    public async Task AnAddressBuiltLineByLine_Prints()
    {
        var t = new DataTable();
        foreach (var c in new[] { "Line1", "Line2", "City", "Code" }) t.Columns.Add(c, typeof(string));
        t.Rows.Add("1 Main St", "", "Springfield", "A1B 2C3");
        t.Rows.Add("2 Side Rd", "Unit 4", "", "Z9Z 9Z9");
        t.Rows.Add("3 Hill Ave", "Floor 2", "Shelbyville", "");

        string dir = Path.Combine(Path.GetTempPath(), "stmtformula-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(Report(), new RuntimeOverrides { Data = t }, dir, []);
            using var pages = await report.BuildPages();
            var printed = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>().Select(x => x.Text).ToList();

            Assert.That(printed, Is.SupersetOf(new[]
            {
                "1 Main St, Springfield A1B 2C3",
                // No city, so the postal code inside that branch is not added either.
                "2 Side Rd, Unit 4",
                "3 Hill Ave, Floor 2, Shelbyville",
            }), string.Join(" | ", printed));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // An address typed with "=" for ":=" in its declaration and with no ";" before its first
    // "if": the runtime prints each such letter's name over its address lines, the "if"
    // adding the value its branch assigns. The whole formula printed nothing before.
    private const string RunOnAddress = """
        Local StringVar address = "";
        address := {T.Line1} + ChrW(13) + if {T.Line2} <> "" then address := address + {T.Line2} + ChrW(13);
        if {T.City} <> "" then address := address + {T.City} + ChrW(13);
        address := address + {T.Code};
        """;

    // Two line breaks one after the other, a blank line between an address and a telephone
    // number: Crystal joins two characters as text.
    private const string BlankLine = """
        {T.Line1} + if {T.Line2} <> "" then Chr(10) + Chr(10) + {T.Line2} else ""
        """;

    [TestCase(RunOnAddress, "1 Main St|Unit 4|Springfield|A1B 2C3", "2 Side Rd|Z9Z 9Z9")]
    [TestCase(BlankLine, "1 Main St||Unit 4", "2 Side Rd")]
    public async Task AnAddressBlock_PrintsEveryLine(string formula, string first, string second)
    {
        var t = new DataTable();
        foreach (var c in new[] { "Line1", "Line2", "City", "Code" }) t.Columns.Add(c, typeof(string));
        t.Rows.Add("1 Main St", "Unit 4", "Springfield", "A1B 2C3");
        t.Rows.Add("2 Side Rd", "", "", "Z9Z 9Z9");
        var report = new ReportDefinition
        {
            ReportTitle = "Addresses",
            Fields = [.. Report().Fields.OfType<DatabaseField>(),
                new FormulaField { Name = "Address", FormulaText = formula, ResultType = "String" }],
            Sections = [
                new Section { Type = SectionType.Details, HeightTwips = 1440, Objects = [
                    new FieldObject { Name = "AddressField", FieldName = "@Address", Bounds = new(0, 0, 8640, 1440) }] }]
        };

        string dir = Path.Combine(Path.GetTempPath(), "stmtformula-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var loaded = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = t }, dir, []);
            using var pages = await loaded.BuildPages();
            var printed = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>()
                .Select(x => x.Text.Replace("\r\n", "|").Replace('\r', '|').Replace('\n', '|')).ToList();

            Assert.That(printed, Is.SupersetOf(new[] { first, second }), string.Join(" / ", printed));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // A time kept as a number of hours and minutes (930 for half past nine), padded to four
    // digits by a While loop and printed with a colon; the same inside a branch, its variable
    // declared there; and a string padded on the right. The Crystal runtime, given these
    // loops, pads 930 to "0930" ("09:30" with the colon), 5 to "0005", leaves 12345 as it is,
    // and pads "ab" to six with stars as "ab****". All three printed nothing before: a loop
    // gave up.
    private const string PaddedTime = """
        stringvar timeString := ToText({T.Time}, '#');
        while(Length(timeString) < 4) do timeString := '0'+timeString;
        timeString[1]+timeString[2]+':'+timeString[3]+timeString[4];
        """;

    private const string PaddedInABranch = """
        IF({T.Flag} = 'Y') THEN
        (
            stringvar timeString := ToText({T.Time}, '#');
            while(Length(timeString) < 4) do timeString := '0'+timeString;
            'at ' + timeString;
        )
        ELSE
        '--:--'
        """;

    private const string PaddedRight = """
        Local StringVar s := {T.Code};
        while Length(s) < 6 do s := s + '*';
        s
        """;

    [Test]
    public async Task AStringPaddedByAWhileLoop_Prints()
    {
        var report = new ReportDefinition
        {
            ReportTitle = "Padded",
            Fields = [
                new DatabaseField { Name = "Time", ColumnName = "Time", TableName = "T", DataType = "Int32" },
                new DatabaseField { Name = "Flag", ColumnName = "Flag", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "Code", ColumnName = "Code", TableName = "T", DataType = "String" },
                new FormulaField { Name = "Clock", FormulaText = PaddedTime, ResultType = "String" },
                new FormulaField { Name = "Branch", FormulaText = PaddedInABranch, ResultType = "String" },
                new FormulaField { Name = "Stars", FormulaText = PaddedRight, ResultType = "String" }],
            Sections = [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "ClockField", FieldName = "@Clock", Bounds = new(0, 0, 1440, 240) },
                    new FieldObject { Name = "BranchField", FieldName = "@Branch", Bounds = new(1440, 0, 1440, 240) },
                    new FieldObject { Name = "StarsField", FieldName = "@Stars", Bounds = new(2880, 0, 1440, 240) }] }]
        };
        var t = new DataTable();
        t.Columns.Add("Time", typeof(int));
        t.Columns.Add("Flag", typeof(string));
        t.Columns.Add("Code", typeof(string));
        t.Rows.Add(930, "Y", "ab");
        t.Rows.Add(5, "N", "abcdef");
        t.Rows.Add(12345, "Y", "abcdefgh");

        string dir = Path.Combine(Path.GetTempPath(), "stmtformula-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var engine = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = t }, dir, []);
            using var pages = await engine.BuildPages();
            var printed = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>().Select(x => x.Text).ToList();

            Assert.That(printed, Is.SupersetOf(new[]
            {
                "09:30", "00:05", "12:34",
                "at 0930", "--:--", "at 12345",
                "ab****", "abcdef", "abcdefgh",
            }), string.Join(" | ", printed));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
