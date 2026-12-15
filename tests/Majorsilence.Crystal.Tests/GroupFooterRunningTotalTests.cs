using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using System.Xml.Linq;

namespace Majorsilence.Crystal.Tests;

// A period total kept in a Shared variable: the outer group's header sets it to 0, the inner
// group's footer adds running totals that start again with the inner group
// ("Total = Total + {#Kind Amount} + {#Kind Fee}"), and the outer group's footer shows it in a
// formula that only reads it ("formula = Total"). By each inner footer the running totals hold
// what that group's records added, so the outer footer prints what all its records added.
[TestFixture]
public class GroupFooterRunningTotalTests
{
    private static RunningTotalField Running(string name, string field, int resetGroup, string? evaluate = "{Pay.Kind} = \"A\"") => new()
    {
        Name = name, DataType = "Float64", SummarizedFieldName = field, Function = AggregateFunction.Sum,
        EvaluateOn = evaluate is null ? RunningTotalCondition.None : RunningTotalCondition.OnFormula,
        EvaluateCondition = evaluate, ResetOn = RunningTotalCondition.OnChangeOfGroup, ResetGroup = resetGroup,
    };

    private static ReportDefinition Summary(int resetGroup = 2, string? evaluate = "{Pay.Kind} = \"A\"", bool repeatHeader = false) => new()
    {
        Fields =
        [
            new DatabaseField { Name = "Pay.Unit", TableName = "Pay", ColumnName = "Unit", DataType = "String" },
            new DatabaseField { Name = "Pay.Kind", TableName = "Pay", ColumnName = "Kind", DataType = "String" },
            new DatabaseField { Name = "Pay.Amount", TableName = "Pay", ColumnName = "Amount", DataType = "Float64" },
            new DatabaseField { Name = "Pay.Fee", TableName = "Pay", ColumnName = "Fee", DataType = "Float64" },
            Running("Kind Amount", "Pay.Amount", resetGroup, evaluate),
            Running("Kind Fee", "Fee", resetGroup, evaluate),   // named by its bare column, as files do
            new FormulaField { Name = "Period Total 1", Syntax = FormulaSyntax.Basic, ResultType = "Float64",
                FormulaText = "Shared Total As Number\r\nTotal = 0\r\nformula = Total" },
            new FormulaField { Name = "Period Total 2", Syntax = FormulaSyntax.Basic, ResultType = "Float64",
                FormulaText = "Shared Total As Number\r\nTotal = Total + {#Kind Amount} + {#Kind Fee}\r\nformula = Total" },
            new FormulaField { Name = "Period Total 3", Syntax = FormulaSyntax.Basic, ResultType = "Float64",
                FormulaText = "Shared Total As Number\r\nformula = Total" },
        ],
        Groups =
        [
            new GroupDefinition { Level = 0, FieldName = "Unit", TableName = "Pay", SortOrder = GroupSortOrder.Ascending, RepeatGroupHeader = repeatHeader },
            new GroupDefinition { Level = 1, FieldName = "Kind", TableName = "Pay", SortOrder = GroupSortOrder.Ascending },
        ],
        Sections =
        [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [
                new FieldObject { Name = "Reset", FieldName = "@Period Total 1", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 1, HeightTwips = 240, Suppress = true, Objects = [
                new FieldObject { Name = "Accum", FieldName = "@Period Total 2", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, Objects = [
                new FieldObject { Name = "Shown", FieldName = "@Period Total 3", Bounds = new(0, 0, 1440, 240) }] },
        ]
    };

    private static string? FieldValue(ReportDefinition report, string field)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        return doc.Descendants(ns + "Field").Where(f => (string?)f.Attribute("Name") == field)
            .Select(f => (string?)f.Element(ns + "Value")).FirstOrDefault();
    }

    [Test]
    public void APeriodTotalAddedUpFromInnerFootersRunningTotals_PrintsWhatItsRecordsAdded()
    {
        string? shown = FieldValue(Summary(), "Period_Total_3");

        Assert.That(shown, Does.Match(
            @"^=\(0\) \+ RunningValue\(.*IIf\(.*Fields!Kind\.Value.*""A"".*Fields!Amount\.Value, 0\).*IIf\(.*Fields!Fee\.Value, 0\).*, Sum, ""Group1""\)$"));
    }

    [Test]
    public void ARunningTotalTakingEveryRecord_AddsEachRecordsField()
    {
        string? shown = FieldValue(Summary(evaluate: null), "Period_Total_3");

        Assert.That(shown, Does.Match(@"^=\(0\) \+ RunningValue\(.*Fields!Amount\.Value.*Fields!Fee\.Value.*, Sum, ""Group1""\)$"));
    }

    // A period header repeated on each page sets the total to 0 again there; a period
    // on one page prints its total all the same.
    [Test]
    public void APeriodHeaderRepeatedOnEachPage_KeepsTheTotal()
    {
        string? shown = FieldValue(Summary(repeatHeader: true), "Period_Total_3");

        Assert.That(shown, Does.Contain("RunningValue").And.Contain(@"""Group1"""));
    }

    // A running total that starts again with the outer group holds, at each inner footer, every
    // record of the outer group so far: adding it there counts the early records again. That is
    // not a sum of the records and is left alone.
    [Test]
    public void ARunningTotalStartingAgainWithAnotherGroup_IsLeftAlone()
    {
        string? shown = FieldValue(Summary(resetGroup: 1), "Period_Total_3");

        Assert.That(shown, Does.Not.Contain("RunningValue"));
    }
}
