using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using System.Xml.Linq;

namespace Majorsilence.Crystal.Tests;

// A date plus or minus a number is the date that many days on or back: Crystal prints a date
// of 19 November 2024 plus 60 as January 18, 2025. The engine cannot add a number to a date,
// so the field printed blank; it is written as DateAdd.
[TestFixture]
public class DateArithmeticTests
{
    private static string Converted(string formula, string resultType = "DateTime")
    {
        var report = new ReportDefinition
        {
            Fields =
            [
                new DatabaseField { Name = "T.Issued", TableName = "T", ColumnName = "Issued", DataType = "DateTime" },
                new DatabaseField { Name = "T.Days", TableName = "T", ColumnName = "Days", DataType = "Float64" },
                new ParameterField { Name = "?Due", DataType = "DateTime" },
                new FormulaField { Name = "Test", Syntax = FormulaSyntax.Crystal, ResultType = resultType, FormulaText = formula },
            ],
            Sections =
            [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "TestField", FieldName = "@Test", Bounds = new(0, 0, 1440, 240) }] },
            ]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        return doc.Descendants(ns + "Field").Single(f => (string?)f.Attribute("Name") == "Test")
            .Element(ns + "Value")!.Value;
    }

    [Test]
    public void ADatePlusANumber_IsThatManyDaysOn() =>
        Assert.That(Converted("{T.Issued} + 60"), Is.EqualTo("=DateAdd(\"d\", 60, Fields!Issued.Value)"));

    [Test]
    public void ADateMinusANumber_IsThatManyDaysBack() =>
        Assert.That(Converted("{T.Issued} - {T.Days}"), Is.EqualTo("=DateAdd(\"d\", -(Fields!Days.Value), Fields!Issued.Value)"));

    [Test]
    public void ANumberPlusADateParameter_IsThatManyDaysOn() =>
        Assert.That(Converted("30 + {?Due}"), Does.Contain("DateAdd(\"d\", 30, "));

    // Two dates apart are a number of days, and two numbers are added as they are.
    [Test]
    public void DatesApartAndNumbers_AreLeftAsTheyAre() =>
        Assert.Multiple(() =>
        {
            Assert.That(Converted("{?Due} - {T.Issued}", "Float64"), Does.Not.Contain("DateAdd"));
            Assert.That(Converted("{T.Days} + 60", "Float64"), Does.Not.Contain("DateAdd"));
        });
}
