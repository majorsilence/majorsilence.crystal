using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Tests;

// A page footer suppressed by its box alone takes no room at the foot of the page, whatever it holds.
[TestFixture]
public class SuppressedPageFooterTests
{
    private static XElement? PageFooter(bool suppress, string? formula)
    {
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Lender.Code", TableName = "Lender", ColumnName = "Code", DataType = "String" }],
            Sections =
            [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { FieldName = "Lender.Code", Bounds = new(0, 0, 1440, 240) }] },
                new Section { Type = SectionType.PageFooter, HeightTwips = 660, Suppress = suppress, SuppressFormula = formula, Objects = [
                    new TextObject { Name = "Foot", Text = "Foot", Bounds = new(0, 440, 1440, 220) }] }
            ]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        return doc.Root!.Element(doc.Root.Name.Namespace + "PageFooter");
    }

    [TestCase(null)]
    [TestCase("// PageNumber = 1")]
    public void OneSuppressedByItsBox_IsNotWritten(string? formula)
    {
        Assert.That(PageFooter(suppress: true, formula), Is.Null);
    }

    [TestCase(false, null)]
    [TestCase(true, "PageNumber = 1")]
    public void AnyOther_TakesItsHeight(bool suppress, string? formula)
    {
        var footer = PageFooter(suppress, formula);

        Assert.That(footer?.Element(footer.Name.Namespace + "Height")?.Value, Is.EqualTo("33pt"));
    }
}
