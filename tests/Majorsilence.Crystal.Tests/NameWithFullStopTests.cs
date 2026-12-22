using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

// A formula, running total or parameter is named by its marker and its name alone, so a full
// stop in "@No. of Units" is the name's own and not one between a table and a column.
[TestFixture]
public class NameWithFullStopTests
{
    [TestCase("Orders.Amount", "Orders", "Amount")]
    [TestCase("Proc;1.Amount", "Proc;1", "Amount")]
    [TestCase("Labels.Shop.Till.Greeting", "Labels", "Shop.Till.Greeting", Description = "a column with stops in its name")]
    [TestCase("Sum of Orders.Amount", "Sum of Orders", "Amount")]
    [TestCase("Amount", "", "Amount")]
    [TestCase("@No. of Units", "", "@No. of Units")]
    [TestCase("#Units No. 2", "", "#Units No. 2")]
    [TestCase("?Pm-Orders.Id", "", "?Pm-Orders.Id")]
    [TestCase("%Max. Price", "", "%Max. Price")]
    [TestCase("Sum of @No. of Units", "", "Sum of @No. of Units")]
    [TestCase("Percentage of Sum of @No. of Units", "", "Percentage of Sum of @No. of Units")]
    public void AStopAfterAMarker_NamesNoTable(string reference, string table, string field)
    {
        Assert.Multiple(() =>
        {
            Assert.That(FieldNaming.Table(reference), Is.EqualTo(table));
            Assert.That(FieldNaming.WithoutTable(reference), Is.EqualTo(field));
        });
    }

    // The record of a placed field, which names it after sixteen bytes of its own.
    private static TslvRecord Placed(string reference)
    {
        byte[] name = System.Text.Encoding.Latin1.GetBytes(reference);
        return new TslvRecord { Tag = 159, Data = [.. new byte[16], 0, 0, 0, (byte)(name.Length + 1), .. name, 0, .. new byte[12]] };
    }

    [Test]
    public void APlacedField_IsReadByItsWholeName()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ExtractFieldRefFull(Placed("@No. of Units")), Is.EqualTo(((string?)null, "@No. of Units")));
            Assert.That(RptParser.ExtractFieldRefFull(Placed("Sum of @No. of Units")), Is.EqualTo(((string?)null, "Sum of @No. of Units")));
            Assert.That(RptParser.ExtractFieldRefFull(Placed("Orders.Amount")), Is.EqualTo(("Orders", "Amount")));
        });
    }

    private static List<ReportField> Fields() =>
    [
        new DatabaseField { Name = "Orders.Id", TableName = "Orders", ColumnName = "Id", DataType = "String" },
        new DatabaseField { Name = "Orders.Units", TableName = "Orders", ColumnName = "Units", DataType = "Float64" },
        new DatabaseField { Name = "Orders.Shop.Greeting", TableName = "Orders", ColumnName = "Shop.Greeting", DataType = "String" },
        new FormulaField { Name = "No. of Units", FormulaText = "{Orders.Units} * {?Max. Units}", ResultType = "Float64" },
        new FormulaField { Name = "Twice", FormulaText = "{@No. of Units} * 2", ResultType = "Float64" },
        new FormulaField { Name = "Greeting", FormulaText = "{Orders.Shop.Greeting}", ResultType = "String" },
        new ParameterField { Name = "Max. Units", DataType = "Float64" },
    ];

    private static XDocument Convert(params ReportObject[] details) => XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
    {
        ReportTitle = "Full Stops",
        Fields = Fields(),
        Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [.. details] }],
    }));

    private static List<string> Printed(XDocument doc) => doc.Descendants(doc.Root!.Name.Namespace + "TableRow").First()
        .Descendants(doc.Root.Name.Namespace + "Textbox")
        .Select(t => (string?)t.Element(doc.Root.Name.Namespace + "Value") ?? "").Where(v => v.Length > 0).ToList();

    [Test]
    public void FormulasAndTexts_ReadEachByItsWholeName()
    {
        var doc = Convert(
            new FieldObject { Name = "F1", FieldName = "@No. of Units", Bounds = new(0, 0, 1400, 240) },
            new TextObject { Name = "T1", Text = "{?Max. Units}", Bounds = new(1440, 0, 1400, 240) });
        var declared = doc.Descendants(doc.Root!.Name.Namespace + "Field").ToDictionary(
            f => (string)f.Attribute("Name")!, f => (string?)f.Element(doc.Root.Name.Namespace + "Value"));

        Assert.Multiple(() =>
        {
            Assert.That(Printed(doc), Is.EqualTo(new[] { "=Fields!No__of_Units.Value", "=Parameters!Max__Units.Value" }));
            Assert.That(declared["No__of_Units"], Is.EqualTo("=(Fields!Units.Value * Parameters!Max__Units.Value)"));
            Assert.That(declared["Twice"], Is.EqualTo("=(Fields!No__of_Units.Value * 2)"));
            Assert.That(declared["Greeting"], Is.EqualTo("=Fields!Shop_Greeting.Value"));
        });
    }

    [Test]
    public void ASubreportLinkedToOne_TakesItsValue()
    {
        var sub = new SubreportObject
        {
            Name = "Sub", SubreportName = "Sub", Bounds = new(0, 0, 5000, 240),
            Report = new ReportDefinition
            {
                ReportTitle = "Sub",
                Fields = [new ParameterField { Name = "Pm-@No. of Units", DataType = "Float64" }],
            },
        };

        var doc = Convert(sub);
        var parameter = doc.Descendants(doc.Root!.Name.Namespace + "Subreport").First()
            .Descendants(doc.Root.Name.Namespace + "Parameter").Single();

        Assert.That((string?)parameter.Element(doc.Root.Name.Namespace + "Value"), Is.EqualTo("=Fields!No__of_Units.Value"));
    }
}
