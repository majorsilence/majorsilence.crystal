using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Tests;

// A text column in a formula that does arithmetic is read as a number, since such columns are
// often amounts kept as text. One whose text is cut or measured is text all the same: the
// arithmetic says where to cut it.
[TestFixture]
public class CutTextColumnTests
{
    private static string Converted(string formula) => new RdlConverter().Convert(new ReportDefinition
    {
        ReportTitle = "Cut",
        Fields = [
            new DatabaseField { Name = "Name", ColumnName = "Name", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Size", ColumnName = "Size", TableName = "T", DataType = "String" },
            new FormulaField { Name = "Part", FormulaText = formula }],
        Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
            new FieldObject { Name = "Shown", FieldName = "@Part", Bounds = new(0, 0, 2880, 240) }] }]
    });

    [TestCase("Left({T.Name}, Len({T.Name}) - 1)", "Left(Fields!Name.Value, (Len(Fields!Name.Value) - 1))")]
    [TestCase("Mid({T.Name}, 2, Len({T.Name}) - 2)", "Mid(Fields!Name.Value, 2, (Len(Fields!Name.Value) - 2))")]
    public void AColumnThatIsCut_IsReadAsText(string formula, string expected)
    {
        Assert.That(Converted(formula), Does.Contain(expected));
    }

    [Test]
    public void AColumnThatIsReckonedWith_IsStillReadAsANumber()
    {
        Assert.That(Converted("Left({T.Name}, {T.Size} - 1)"), Does.Contain("Left(Fields!Name.Value, (Val(Fields!Size.Value) - 1))"));
    }
}
