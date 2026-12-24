using System.Data;
using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A number a formula turns into text prints as Crystal's ToText prints it: grouped
/// thousands whether or not the decimals are given, "1,045.00 * 1,147.00 * (15/30) =", and
/// two decimals for a number formula or parameter. A Date parameter prints its date and no
/// time, in a formula and on the page.
/// </summary>
[TestFixture]
public class NumberTextTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static ReportDefinition Report() => new()
    {
        ReportTitle = "Demand",
        Fields = [
            new DatabaseField { Name = "Step", ColumnName = "Step", TableName = "T", DataType = "Float64" },
            new DatabaseField { Name = "Rate", ColumnName = "Rate", TableName = "T", DataType = "Float64" },
            new DatabaseField { Name = "Days", ColumnName = "Days", TableName = "T", DataType = "Int32" },
            new ParameterField { Name = "Period", DataType = "Float64" },
            new ParameterField { Name = "Bill Date", DataType = "DateTime", DateOnly = true },
            new FormulaField { Name = "Charge", FormulaText = "{T.Step} * {T.Rate}", ResultType = "Float64" },
            new FormulaField { Name = "Header", ResultType = "String", FormulaText =
                "ToText({T.Step}, 2) + ' * ' + ToText({T.Rate}, 2) + ' * (' + ToText({T.Days}, 0) + '/' + ToText({?Period}, 0) + ') ='" },
            new FormulaField { Name = "Total", ResultType = "String", FormulaText = "'Total ' + ToText({@Charge}) + ' for ' + ToText({?Period})" },
            new FormulaField { Name = "Dated", ResultType = "String", FormulaText = "'Billed ' + ToText({?Bill Date})" }],
        Sections = [
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "HeaderField", FieldName = "@Header", Bounds = new(0, 0, 4320, 240) },
                new FieldObject { Name = "TotalField", FieldName = "@Total", Bounds = new(4320, 0, 4320, 240) }] },
            new Section { Type = SectionType.ReportFooter, HeightTwips = 240, Objects = [
                new FieldObject { Name = "DatedField", FieldName = "@Dated", Bounds = new(0, 0, 4320, 240) },
                new TextObject { Name = "Due", Text = "Due {?Bill Date}", Bounds = new(4320, 0, 4320, 240) }] }]
    };

    [Test]
    public async Task ANumberTurnedIntoText_PrintsAsCrystalsToText()
    {
        var t = new DataTable();
        t.Columns.Add("Step", typeof(double));
        t.Columns.Add("Rate", typeof(double));
        t.Columns.Add("Days", typeof(int));
        t.Rows.Add(1045.0, 1147.0, 15);

        string dir = Path.Combine(Path.GetTempPath(), "numbertext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        List<string> printed;
        try
        {
            var overrides = new RuntimeOverrides
            {
                Data = t,
                Parameters = { ["Period"] = 30.0, ["Bill Date"] = new DateTime(2024, 1, 1) },
            };
            using var report = await ReportEngine.LoadAsync(Report(), overrides, dir, []);
            using var pages = await report.BuildPages();
            printed = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>().Select(x => x.Text).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        string all = string.Join(" | ", printed);
        string date = new DateTime(2024, 1, 1).ToString("d");
        Assert.Multiple(() =>
        {
            Assert.That(printed, Does.Contain("1,045.00 * 1,147.00 * (15/30) ="), all);
            Assert.That(printed, Does.Contain("Total 1,198,615.00 for 30.00"), all);
            Assert.That(printed, Does.Contain("Billed " + date), all);
            Assert.That(printed, Does.Contain("Due " + date), all);
        });
    }

    // A variable the formula declares as a number is a number to ToText, in either syntax: two
    // decimals and grouped thousands. A string variable's text is left alone.
    [Test]
    public async Task ANumberVariableTurnedIntoText_PrintsAsCrystalsToText()
    {
        FormulaField Formula(string name, string text, FormulaSyntax syntax) =>
            new() { Name = name, ResultType = "String", FormulaText = text, Syntax = syntax };
        FieldObject Shown(string name, int top) => new() { Name = name + "Field", FieldName = "@" + name, Bounds = new(0, top, 4320, 240) };
        var report = new ReportDefinition
        {
            Fields = [
                new DatabaseField { Name = "Rate", ColumnName = "Rate", TableName = "T", DataType = "Float64" },
                Formula("InCrystal", "NumberVar owed := {T.Rate} * 2; 'Owed ' + ToText(owed)", FormulaSyntax.Crystal),
                Formula("InBasic", "Dim owed As Number\r\nowed = {T.Rate} * 2\r\nformula = \"Due \" + ToText(owed + 1)", FormulaSyntax.Basic),
                Formula("OfText", "StringVar note := 'as billed'; 'Paid ' + ToText(note)", FormulaSyntax.Crystal)],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 720, Objects = [
                Shown("InCrystal", 0), Shown("InBasic", 240), Shown("OfText", 480)] }]
        };
        var t = new DataTable();
        t.Columns.Add("Rate", typeof(double));
        t.Rows.Add(1147.0);

        string dir = Path.Combine(Path.GetTempPath(), "numbervariable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        List<string> printed;
        try
        {
            using var loaded = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = t }, dir, []);
            using var pages = await loaded.BuildPages();
            printed = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>().Select(x => x.Text).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        Assert.That(printed, Is.EqualTo(new[] { "Owed 2,294.00", "Due 2,295.00", "Paid as billed" }), string.Join(" | ", printed));
    }

    // Crystal's ToText with a picture of '#' and '0' prints the whole part, cut toward zero,
    // against the right of the picture, spaces for '#' and zeros for '0' where the digits do
    // not reach, the units always a digit and a minus sign first, as the runtime prints them:
    // -1 "-   1", 0 "   0", 1.6 "   1", -0.4 "-   0", 2023 "2023", 123456 "123456", and 5 in
    // "#0#" " 05", 0 " 00". The engine's .NET formatting printed "-1", "", "2", "-0" and "5".
    [Test]
    public async Task ANumberInAPicture_PrintsAsCrystalsToText()
    {
        var report = new ReportDefinition
        {
            Fields = [
                new DatabaseField { Name = "Year", ColumnName = "Year", TableName = "T", DataType = "Float64" },
                new FormulaField { Name = "Label", ResultType = "String",
                    FormulaText = "'[' + ToText({T.Year}, '####') + '|' + ToText({T.Year}, \"#0#\") + ']'" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "LabelField", FieldName = "@Label", Bounds = new(0, 0, 4320, 240) }] }]
        };
        var t = new DataTable();
        t.Columns.Add("Year", typeof(double));
        foreach (double year in new[] { -1, 0, 1.6, -0.4, 2023, 123456, 5 })
            t.Rows.Add(year);

        string dir = Path.Combine(Path.GetTempPath(), "numberpicture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        List<string> printed;
        try
        {
            using var loaded = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = t }, dir, []);
            using var pages = await loaded.BuildPages();
            printed = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>().Select(x => x.Text).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        Assert.That(printed, Is.EqualTo(new[]
        {
            "[-   1|- 01]", "[   0| 00]", "[   1| 01]", "[-   0|- 00]", "[2023|2023]", "[123456|123456]", "[   5| 05]",
        }), string.Join(" | ", printed));
    }

    // A tax bill's dates gathered into one string for its footer: slashes as the picture has
    // them, on a machine whose own dates have dots.
    [Test]
    public async Task ADateTurnedIntoTextWithAPicture_KeepsItsSlashes()
    {
        var definition = new ReportDefinition
        {
            Fields = [
                new DatabaseField { Name = "Billed", ColumnName = "Billed", TableName = "T", DataType = "DateTime" },
                new FormulaField { Name = "Gather", ResultType = "String",
                    FormulaText = "whileprintingrecords; stringvar d := d + ToText({T.Billed}, \"MM/dd/yyyy\") + chr(10)" },
                new FormulaField { Name = "Show", ResultType = "String", FormulaText = "whileprintingrecords; stringvar d; trim(d)" }],
            Sections = [
                new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true, Objects = [
                    new FieldObject { Name = "GatherField", FieldName = "@Gather", Bounds = new(0, 0, 4320, 240) }] },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 720, Objects = [
                    new FieldObject { Name = "ShowField", FieldName = "@Show", Bounds = new(0, 0, 4320, 720) }] }]
        };
        var t = new DataTable();
        t.Columns.Add("Billed", typeof(DateTime));
        t.Rows.Add(new DateTime(2024, 3, 11));
        t.Rows.Add(new DateTime(2024, 6, 11));

        string dir = Path.Combine(Path.GetTempPath(), "datetext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var was = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            using var report = await ReportEngine.LoadAsync(definition, new RuntimeOverrides { Data = t }, dir, []);
            using var pages = await report.BuildPages();
            string all = string.Join("\n", pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>().Select(x => x.Text));

            Assert.That(all, Does.Contain("03/11/2024").And.Contain("06/11/2024"));
        }
        finally
        {
            CultureInfo.CurrentCulture = was;
            Directory.Delete(dir, recursive: true);
        }
    }
}
