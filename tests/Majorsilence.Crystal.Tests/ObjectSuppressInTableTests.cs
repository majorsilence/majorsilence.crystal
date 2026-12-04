using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// An object's own Suppress formula applies where the object is written as a table cell: in a
/// group header or footer laid out in the details' columns, and in the details. Crystal leaves
/// the object out where the formula is true and keeps its room, so a statement's header totals
/// suppressed by a level formula print only on the level they are meant for.
/// </summary>
[TestFixture]
public class ObjectSuppressInTableTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private const string Formula = "{Lines.Kind} = \"X\"";

    private static ReportDefinition Statement(string? headerTotal = null, string? footerTotal = null, string? detail = null) => new()
    {
        Fields =
        [
            new DatabaseField { Name = "Account", ColumnName = "Account", TableName = "Lines", DataType = "String" },
            new DatabaseField { Name = "Kind", ColumnName = "Kind", TableName = "Lines", DataType = "String" },
            new DatabaseField { Name = "Amount", ColumnName = "Amount", TableName = "Lines", DataType = "Float64" },
        ],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Account", TableName = "Lines" }],
        Sections =
        [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [
                new FieldObject { Name = "HeaderTotal", FieldName = "Amount", SummaryFunction = AggregateFunction.Sum,
                    Bounds = new(2880, 0, 1440, 240), SuppressFormula = headerTotal }] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "AccountField", FieldName = "Account", Bounds = new(0, 0, 2880, 240) },
                new FieldObject { Name = "AmountField", FieldName = "Amount", Bounds = new(2880, 0, 1440, 240),
                    SuppressFormula = detail }] },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, Objects = [
                new FieldObject { Name = "FooterTotal", FieldName = "Amount", SummaryFunction = AggregateFunction.Sum,
                    Bounds = new(2880, 0, 1440, 240), SuppressFormula = footerTotal }] },
        ]
    };

    // The Hidden of the table cell in the given part of the table that shows the amount.
    private static string? AmountCellHidden(ReportDefinition report, string part)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var scope = part == "Details"
            ? doc.Descendants(Rdl + "Details").First()
            : doc.Descendants(Rdl + "TableGroup").First().Element(Rdl + part)!;
        var box = scope.Descendants(Rdl + "Textbox")
            .First(t => ((string?)t.Element(Rdl + "Value"))?.Contains("Fields!Amount.Value") == true);
        return (string?)box.Element(Rdl + "Visibility")?.Element(Rdl + "Hidden");
    }

    [Test]
    public void AGroupHeaderTotalsSuppressFormula_HidesItsCell()
    {
        Assert.That(AmountCellHidden(Statement(headerTotal: Formula), "Header"), Does.Contain("Fields!Kind.Value"));
    }

    [Test]
    public void AGroupFooterTotalsSuppressFormula_HidesItsCell()
    {
        Assert.That(AmountCellHidden(Statement(footerTotal: Formula), "Footer"), Does.Contain("Fields!Kind.Value"));
    }

    [Test]
    public void ADetailFieldsSuppressFormula_HidesItsCell()
    {
        Assert.That(AmountCellHidden(Statement(detail: Formula), "Details"), Does.Contain("Fields!Kind.Value"));
    }

    // Without a formula the cell prints on every line, as before.
    [Test]
    public void WithoutASuppressFormula_TheCellIsNotHidden()
    {
        var report = Statement();
        Assert.Multiple(() =>
        {
            Assert.That(AmountCellHidden(report, "Header"), Is.Null);
            Assert.That(AmountCellHidden(report, "Details"), Is.Null);
            Assert.That(AmountCellHidden(report, "Footer"), Is.Null);
        });
    }
}
