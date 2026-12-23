using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Tests;

// A formula with no RDL equivalent, as one over a table the report no longer reads, is written as
// an empty string, or as 0 where the report does arithmetic on it. Its name after the slashes of
// a comment is no division.
[TestFixture]
public class FormulaNamedInACommentTests
{
    private static string Value(string readerText)
    {
        var report = new ReportDefinition
        {
            Fields =
            [
                new DatabaseField { Name = "Item.Serial", TableName = "Item", ColumnName = "Serial", DataType = "String" },
                new FormulaField { Name = "Show", ResultType = "String",
                    FormulaText = "//{@Show} to be placed in the group footer:\n{Removed.Label}" },
                new FormulaField { Name = "Reader", ResultType = "String", FormulaText = readerText }
            ],
            Sections =
            [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { FieldName = "Item.Serial", Bounds = new(0, 0, 1440, 240) },
                    new FieldObject { FieldName = "@Show", Bounds = new(1440, 0, 1440, 240) }] }
            ]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        return doc.Descendants(ns + "Field").Single(f => f.Attribute("Name")?.Value == "Show").Element(ns + "Value")!.Value;
    }

    [TestCase("{Item.Serial}")]
    [TestCase("{Item.Serial} // not {@Show} * 2")]
    public void ItIsAnEmptyString(string reader)
    {
        Assert.That(Value(reader), Is.EqualTo("=\"\""));
    }

    [Test]
    public void OneArithmeticIsDoneOn_IsStillZero()
    {
        Assert.That(Value("{@Show} * 2"), Is.EqualTo("=0"));
    }
}
