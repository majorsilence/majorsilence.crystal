using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A number with a fixed currency symbol, rendered: Crystal fills the box between the symbol
/// and the number with as many whole spaces as fit. The counts are those of Crystal's renders
/// of numbers as long as these, in boxes as wide, in Arial on a 600 dpi printer.
/// </summary>
[TestFixture]
public class FixedCurrencySymbolTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private const string Minus = "\"$\"#,##0.00;\"$\"-#,##0.00", Bracketed = "\"$\"#,##0.00\" \";\"$\"(#,##0.00);\"-\"\" \"";

    private static ReportDefinition Report(string format, int widthTwips, double points, bool bold, int symbolType = 1) => new()
    {
        PrinterName = "Office Laser",
        Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", TableName = "T", DataType = "Float64" }],
        Sections = [
            new Section { Type = SectionType.Details, HeightTwips = 300, Objects = [
                new FieldObject { Name = "AmountField", FieldName = "Amount", Bounds = new(3600, 0, widthTwips, 240),
                    Format = new ObjectFormat { FontName = "Arial", FontSize = points, Bold = bold, FormatString = format,
                        CurrencySymbolType = symbolType, FixedSymbolBoxTwips = symbolType == 1 ? widthTwips : 0 } }] }]
    };

    private static async Task<string> Printed(ReportDefinition definition, double amount)
    {
        var data = new DataTable();
        data.Columns.Add("Amount", typeof(double));
        data.Rows.Add(amount);
        string dir = Path.Combine(Path.GetTempPath(), "fixed-symbol-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(definition, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await report.BuildPages();
            return pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>().OfType<PageText>())
                .Select(t => t.Text).Single(t => t.Trim().Length > 0);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestCase(1265, 8, true, 1209.75, 11, "1,209.75")]
    [TestCase(1123, 8, true, 1885.5, 8, "1,885.50")]
    [TestCase(1123, 8, true, 827.25, 11, "827.25")]
    [TestCase(915, 8, true, 1936.5, 3, "1,936.50")]
    public async Task AFixedSymbol_StandsApartByTheSpacesThatFit(int width, double points, bool bold, double amount,
        int spaces, string number)
    {
        Assert.That(await Printed(Report(Minus, width, points, bold), amount), Is.EqualTo("$" + new string(' ', spaces) + number));
    }

    // Both brackets of the negative are given their room, whichever the number's sign.
    [TestCase(994, "$", "994.00 ")]
    [TestCase(-994, "$", "(994.00)")]
    public async Task ABracketedFormat_LeavesRoomForItsBrackets(double amount, string symbol, string number)
    {
        Assert.That(await Printed(Report(Bracketed, 1174, 8, true), amount), Is.EqualTo(symbol + new string(' ', 10) + number));
    }

    [Test]
    public async Task ZerosOwnText_HasNoSymbol()
    {
        Assert.That(await Printed(Report(Bracketed, 1174, 8, true), 0), Is.EqualTo("- "));
    }

    // A number too long for its box still stands a space from its symbol.
    [Test]
    public async Task ANumberThatFillsItsBox_KeepsOneSpace()
    {
        Assert.That(await Printed(Report(Minus, 720, 8, true), 1234567.89), Does.StartWith("$ 1,234"));
    }

    [Test]
    public async Task AFloatingSymbol_StandsAgainstTheNumber()
    {
        Assert.That(await Printed(Report(Minus, 1265, 8, true, symbolType: 2), 1209.75), Is.EqualTo("$1,209.75"));
    }
}
