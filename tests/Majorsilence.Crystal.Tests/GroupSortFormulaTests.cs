using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A group whose sort direction is a formula ("Use a Formula as Group Sort Order"). Crystal
/// sorts by what the formula returns, whatever direction the group stores: a group stored as
/// ascending whose formula is crOriginalOrder prints in the order the records come.
/// </summary>
[TestFixture]
public class GroupSortFormulaTests
{
    private static byte[] Mutf8(string s)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s + "\0");
        return [0, 0, (byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes];
    }

    // A group record: the field, the six option bytes (ascending), the hooks a group has,
    // and last the sort direction formula's hook with the formula's position after it.
    private static TslvRecord Group(int? formulaOrdinal)
    {
        byte[] data =
        [
            .. Mutf8("Orders.Region"), 0, 0, 2, 0, 0, 0,
            .. Mutf8("Others"), 0, 0, 0, 1,
            .. Mutf8("@Group #1 Order"), 1, 0, 15, 0xFF, 0xFF,
        ];
        if (formulaOrdinal is { } ordinal)
            data = [.. data, .. Mutf8("@Group Sort Order Formula"), 1, (byte)(ordinal >> 8), (byte)ordinal, 0x39, 0xD8];
        return new TslvRecord { Tag = 229, Data = data };
    }

    [Test]
    public void AGroupsSortDirectionFormula_IsFoundByItsPosition()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.GroupSortFormulaOrdinal(Group(69)), Is.EqualTo(69));
            Assert.That(RptParser.GroupSortFormulaOrdinal(Group(300)), Is.EqualTo(300));
            Assert.That(RptParser.GroupSortFormulaOrdinal(Group(null)), Is.Null, "a group without the formula");
        });
    }

    [Test]
    public void ASortDirectionFormulaThatIsAConstant_GivesTheDirection()
    {
        // What the formula editor leaves when only the constant is typed: its template, a
        // comment that lists all three, and then the one chosen.
        const string template = "// This conditional formatting formula must return one of the following Group Sort Order Constants:\r\n"
            + "// \r\n// crAscendingOrder\r\n// crDescendingOrder\r\n// crOriginalOrder\r\n// \r\n ";

        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ConstantSortOrder(template + "crOriginalOrder"), Is.EqualTo(GroupSortOrder.OriginalOrder));
            Assert.That(RptParser.ConstantSortOrder("crDescendingOrder;"), Is.EqualTo(GroupSortOrder.Descending));
            Assert.That(RptParser.ConstantSortOrder("CRASCENDINGORDER"), Is.EqualTo(GroupSortOrder.Ascending));
        });
    }

    [Test]
    public void AConstantTakenOutOfTheTemplatesComment_GivesTheDirection()
    {
        // The template's last constant carries a note on its line. Taking the comment marks
        // off the front of that line leaves the constant with the note still after it.
        const string uncommented = "// This conditional formatting formula must return one of the following Group Sort Order Constants:\r\n"
            + "// \r\n// crAscendingOrder\r\n// crDescendingOrder\r\n crOriginalOrder //(not a valid cross-tab group sort order)\r\n// \r\n";

        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ConstantSortOrder(uncommented), Is.EqualTo(GroupSortOrder.OriginalOrder));
            Assert.That(RptParser.ConstantSortOrder("crDescendingOrder // newest first"), Is.EqualTo(GroupSortOrder.Descending));
            Assert.That(RptParser.ConstantSortOrder("crAscendingOrder // or\r\ncrDescendingOrder"), Is.Null, "two constants");
        });
    }

    [Test]
    public void ASortDirectionFormulaThatWorksItOut_LeavesTheStoredDirection()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ConstantSortOrder("if {?ByName} then crAscendingOrder else crOriginalOrder"), Is.Null);
            Assert.That(RptParser.ConstantSortOrder("// crOriginalOrder"), Is.Null, "only a comment");
            Assert.That(RptParser.ConstantSortOrder(null), Is.Null);
        });
    }

    [TestCase("if {?As Entered} = true then crOriginalOrder else crDescendingOrder", true, GroupSortOrder.OriginalOrder)]
    [TestCase("if {?As Entered} = true then crOriginalOrder else crDescendingOrder", false, GroupSortOrder.Descending)]
    [TestCase("if not {?As Entered} then crDescendingOrder else crOriginalOrder", true, GroupSortOrder.OriginalOrder)]
    [TestCase("if {?As Entered} <> 'By Name' then crOriginalOrder", "By Name", GroupSortOrder.Ascending)]
    [TestCase("if {?As Entered} = 'By Name' then crDescendingOrder else if {?As Entered} = 'By Date' then crOriginalOrder", "by date", GroupSortOrder.OriginalOrder)]
    [TestCase("if {?As Entered} = 2 then crOriginalOrder else crAscendingOrder", 2.0, GroupSortOrder.OriginalOrder)]
    public void AnIfOnAParameter_GivesTheDirectionForItsValue(string formula, object value, GroupSortOrder expected)
    {
        // With no Else, a test that fails gives ascending order.
        Assert.That(GroupSortFormula.Direction(formula, name => name == "As Entered" ? value : null), Is.EqualTo(expected));
    }

    [Test]
    public void AnIfOnAParameterWithNoValue_OrOnAField_GivesNoDirection()
    {
        Assert.Multiple(() =>
        {
            Assert.That(GroupSortFormula.Direction("if {?As Entered} then crOriginalOrder else crDescendingOrder"), Is.Null);
            Assert.That(GroupSortFormula.Direction("if {Orders.Rush} then crOriginalOrder else crDescendingOrder", _ => true), Is.Null);
            Assert.That(GroupSortFormula.Direction("if {?As Entered} then crOriginalOrder else crOriginalOrder"),
                Is.EqualTo(GroupSortOrder.OriginalOrder), "both ways the same");
        });
    }
}
