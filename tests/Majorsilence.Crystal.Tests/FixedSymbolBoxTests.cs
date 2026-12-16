using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A number whose currency symbol is fixed carries the width of its box, and its Format sets
/// the symbol apart from the number by the spaces that fit. What each prints is in
/// Majorsilence.Crystal.RptEngine.Tests.FixedCurrencySymbolTests.
/// </summary>
[TestFixture]
public class FixedSymbolBoxTests
{
    [Test]
    public void AFixedSymbolsField_CarriesItsBoxsWidth()
    {
        string path = Path.GetFullPath("../../../../rpt-corpus/souvikduttachoudhury__CustomerProfileReport.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "corpus not found");
        var fields = RptParser.Parse(path).Report!.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
            .SelectMany(s => s.Report!.Sections).SelectMany(s => s.Objects).OfType<FieldObject>().ToList();

        Assert.Multiple(() =>
        {
            Assert.That(fields.Where(f => f.Format.CurrencySymbolType == 1).Select(f => f.Format.FixedSymbolBoxTwips), Is.EqualTo(new[] { 1049, 1049 }));
            Assert.That(fields.Where(f => f.Format.CurrencySymbolType != 1).Select(f => f.Format.FixedSymbolBoxTwips), Is.All.Zero);
        });
    }

    private static string? Format(string font, int box)
    {
        var report = new ReportDefinition
        {
            PrinterName = "Office Laser",
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "Amt", FieldName = "Amount", Bounds = new(0, 0, 1265, 240),
                    Format = new ObjectFormat { FontName = font, FontSize = 8, FormatString = "\"$\"#,##0.00;\"$\"-#,##0.00",
                        CurrencySymbolType = 1, FixedSymbolBoxTwips = box } }] }]
        };
        return XDocument.Parse(new RdlConverter().Convert(report)).Descendants()
            .First(e => e.Name.LocalName == "Format").Value;
    }

    [Test]
    public void AFixedSymbol_IsSetApartByTheNumbersLength()
    {
        Assert.That(Format("Arial", 1265), Does.StartWith("=").And.Contain("Space(Choose(").And.Contain("\"#,##0.00\")) - 3"));
    }

    // With no box recorded, or in a font whose widths are not held, the format is the number's own.
    [TestCase("Arial", 0)]
    [TestCase("No Such Font", 1265)]
    public void ASymbolThatCannotBeMeasured_KeepsTheFormat(string font, int box)
    {
        Assert.That(Format(font, box), Is.EqualTo("\"$\"#,##0.00;\"$\"-#,##0.00"));
    }
}
