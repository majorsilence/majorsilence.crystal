using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;

namespace Majorsilence.Crystal.Tests;

// Two tables with a column of the same name, where the field dictionary lists the name once:
// a formula that names the other table's column reads that table's.
[TestFixture]
public class FormulaTableColumnTests
{
    private static readonly List<TableDefinition> Tables =
    [
        new() { Name = "Office", Alias = "Office", Columns = [
            new ColumnDefinition { Name = "REGION", DataType = "String" },
            new ColumnDefinition { Name = "Title", DataType = "String" }] },
        new() { Name = "Customer", Alias = "Customer", Columns = [
            new ColumnDefinition { Name = "Region", DataType = "String" },
            new ColumnDefinition { Name = "Name", DataType = "String" }] },
    ];

    private static List<DatabaseField> Listed() =>
    [
        new DatabaseField { Name = "REGION", ColumnName = "REGION", TableName = "Office", DataType = "String" },
        new DatabaseField { Name = "Name", ColumnName = "Name", TableName = "Customer", DataType = "String" },
    ];

    [Test]
    public void AColumnAFormulaNamesInTheOtherTable_GetsAFieldOfItsOwn()
    {
        var added = RptParser.ColumnsFormulasNameInAnotherTable(Listed(),
            ["{Customer.Name} + \" \" + {Customer.Region}", "{Customer.region} + {Office.REGION}"], Tables);

        Assert.That(added.Select(f => (f.TableName, f.ColumnName, f.DataType)),
            Is.EqualTo(new[] { ("Customer", "Region", "String") }), "once, under the table's own spelling");
    }

    [Test]
    public void AColumnOfTheTableItIsListedFor_OrOfNoTableYet_IsLeftAlone()
    {
        var listed = Listed();
        listed.Add(new DatabaseField { Name = "Title", ColumnName = "Title", TableName = "", DataType = "String" });

        var added = RptParser.ColumnsFormulasNameInAnotherTable(listed,
            ["{Office.REGION}", "{Customer.Name}", "{Customer.Title}", "{Orders.Region}"], Tables);

        Assert.That(added, Is.Empty, "the fourth names a table the report does not have");
    }

    // A field can keep the name of a table the report no longer reads. The formula's column is
    // then that field's own, and no second field is made of it.
    [Test]
    public void AColumnListedForATableTheReportDoesNotRead_IsTheFormulasOwn()
    {
        List<DatabaseField> listed =
            [new DatabaseField { Name = "Region", ColumnName = "Region", TableName = "OldCustomer", DataType = "String" }];

        var added = RptParser.ColumnsFormulasNameInAnotherTable(listed, ["{Customer.Region}"], Tables);

        Assert.That(added, Is.Empty);
    }

    // With a field for each, the converter reads each formula's column from its own table.
    [Test]
    public void TheFormula_ReadsItsOwnTablesColumn()
    {
        var fields = Listed();
        fields.AddRange(RptParser.ColumnsFormulasNameInAnotherTable(fields, ["{Customer.Region}"], Tables));
        var report = new ReportDefinition
        {
            Fields = [.. fields,
                new FormulaField { Name = "Address", ResultType = "String", FormulaText = "{Customer.Name} + \" \" + {Customer.Region}" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "OfficeRegion", FieldName = "REGION", Bounds = new(0, 0, 1440, 240) },
                new FieldObject { Name = "AddressField", FieldName = "@Address", Bounds = new(1440, 0, 2880, 240) }] }]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        string? address = doc.Descendants(ns + "Field").Single(f => (string?)f.Attribute("Name") == "Address")
            .Element(ns + "Value")?.Value;

        Assert.Multiple(() =>
        {
            Assert.That(address, Does.Contain("Fields!Customer_Region.Value"));
            Assert.That(doc.Descendants(ns + "DataField").Select(d => d.Value),
                Is.SupersetOf(new[] { "Office.REGION", "Customer.Region" }));
        });
    }
}
