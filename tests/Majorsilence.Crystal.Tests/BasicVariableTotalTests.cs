using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using System.Xml.Linq;

namespace Majorsilence.Crystal.Tests;

// A total kept in a Basic-syntax Shared variable: the group header sets it to 0, the details
// add each record's amount ("If {T.Kind} = "A" Then Total = Total + {T.Amount} End If",
// ending "formula = Total"), and the group footer shows it ("formula = Total"). It prints as
// the sum of what the group's records add.
[TestFixture]
public class BasicVariableTotalTests
{
    private static ReportDefinition Summary(string accumulate, string reset = "Shared Total As Number\r\nTotal = 0\r\nformula = Total") => new()
    {
        Fields =
        [
            new DatabaseField { Name = "Pay.Unit", TableName = "Pay", ColumnName = "Unit", DataType = "String" },
            new DatabaseField { Name = "Pay.Kind", TableName = "Pay", ColumnName = "Kind", DataType = "String" },
            new DatabaseField { Name = "Pay.Amount", TableName = "Pay", ColumnName = "Amount", DataType = "Float64" },
            new FormulaField { Name = "Kind Total 1", Syntax = FormulaSyntax.Crystal, ResultType = "Float64", FormulaText = reset },
            new FormulaField { Name = "Kind Total 2", Syntax = FormulaSyntax.Crystal, ResultType = "Float64", FormulaText = accumulate },
            new FormulaField { Name = "Kind Total 3", Syntax = FormulaSyntax.Crystal, ResultType = "Float64",
                FormulaText = "Shared Total As Number\r\nformula = Total\r\n" },
        ],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Unit", TableName = "Pay", SortOrder = GroupSortOrder.Ascending }],
        Sections =
        [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Suppress = true, Objects = [
                new FieldObject { Name = "Reset", FieldName = "@Kind Total 1", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true, Objects = [
                new FieldObject { Name = "Accum", FieldName = "@Kind Total 2", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, Objects = [
                new FieldObject { Name = "Shown", FieldName = "@Kind Total 3", Bounds = new(0, 0, 1440, 240) }] },
        ]
    };

    private static string? Shown(ReportDefinition report)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        // what the group footer's box shows: the total, or the formula's own empty field
        return doc.Descendants(ns + "Textbox").Select(t => (string?)t.Element(ns + "Value"))
            .FirstOrDefault(v => v is not null && (v.Contains("Sum(") || v == "=Fields!Kind_Total_3.Value"));
    }

    [Test]
    public void ATotalAddedToUnderAnIf_PrintsTheGroupsSum()
    {
        string? shown = Shown(Summary(
            "Shared Total As Number\r\nif trim({Pay.Kind}) = \"A\" then\r\n    Total = Total + {Pay.Amount}\r\nend if\r\nformula = Total\r\n"));

        Assert.That(shown, Does.Match(@"^=\(?\(?Sum\(IIf\(.*Fields!Kind\.Value.*""A"".*Fields!Amount\.Value.*, 0\)\)\)?\)?$"));
    }

    [Test]
    public void ATotalAddedToOnEveryRecord_PrintsTheGroupsSum()
    {
        string? shown = Shown(Summary("Shared Total As Number\r\nTotal = Total + {Pay.Amount}\r\nformula = Total"));

        Assert.That(shown, Does.Match(@"^=\(*Sum\(Fields!Amount\.Value\)\)*$"));
    }

    // A summary that totals the whole report: nothing resets the variable, the details add to
    // it and the report footer shows it. Crystal prints the sum of what every record added.
    [Test]
    public void AReportFooterTotalWithNoReset_PrintsTheReportsSum()
    {
        var report = Summary("Shared Total As Number\r\nif trim({Pay.Kind}) = \"A\" then\r\n    Total = Total + {Pay.Amount}\r\nend if\r\nformula = Total\r\n");
        report.Fields.RemoveAll(f => f.Name == "Kind Total 1");
        report.Groups.Clear();
        report.Sections.RemoveAll(s => s.Type is SectionType.GroupHeader or SectionType.GroupFooter);
        report.Sections.Add(new Section { Type = SectionType.ReportFooter, HeightTwips = 240, Objects = [
            new FieldObject { Name = "Shown", FieldName = "@Kind Total 3", Bounds = new(0, 0, 1440, 240) }] });

        Assert.That(Shown(report), Does.Match(@"^=\(?\(?Sum\(IIf\(.*Fields!Kind\.Value.*""A"".*Fields!Amount\.Value.*, 0\)\)\)?\)?$"));
    }

    // A Global variable in Basic syntax is not one that runs as the records print, and a
    // formula that sets its result before it is done is not one this follows.
    [Test]
    public void AGlobalTotalOrAResultSetEarly_IsLeftAlone()
    {
        string? global = Shown(Summary(
            "Global Total As Number\r\nTotal = Total + {Pay.Amount}\r\nformula = Total",
            "Global Total As Number\r\nTotal = 0\r\nformula = Total"));
        string? early = Shown(Summary("Shared Total As Number\r\nformula = Total\r\nTotal = Total + {Pay.Amount}"));

        Assert.That(global, Is.EqualTo("=Fields!Kind_Total_3.Value"));
        Assert.That(early, Is.EqualTo("=Fields!Kind_Total_3.Value"));
    }
    // Nothing resets the total, and each group's footer shows it: Crystal carries it from one
    // group into the next, so the footer prints the running sum of what the records so far
    // added. That holds in a subreport run once, from the main report's report footer; one
    // run from a group's footer runs again for each group and carries the total from one run
    // into the next, and is left alone.
    [TestCase(null, "RunningValue")]
    [TestCase(SectionType.ReportFooter, "RunningValue")]
    [TestCase(SectionType.GroupFooter, "=Fields!Kind_Total_3.Value")]
    public void AGroupTotalNothingResets_IsTheRunningSum(SectionType? placedIn, string expected)
    {
        var report = Summary("Shared Total As Number\r\nif trim({Pay.Kind}) = \"A\" then\r\n    Total = Total + {Pay.Amount}\r\nend if\r\nformula = Total\r\n");
        report.Fields.RemoveAll(f => f.Name == "Kind Total 1");
        report.Sections.First(s => s.Type == SectionType.GroupHeader).Objects.Clear();
        var converter = new RdlConverter();
        if (placedIn is SectionType section)
        {
            var root = new ReportDefinition
            {
                Groups = [new GroupDefinition { Level = 0, FieldName = "Unit", TableName = "Pay" }],
                Sections = [new Section { Type = section, GroupLevel = 0, HeightTwips = 240, Objects = [
                    new SubreportObject { Name = "Sub", SubreportName = "Sub", Report = report, Bounds = new(0, 0, 1440, 240) }] }]
            };
            converter = new RdlConverter { Root = root };
        }

        var doc = XDocument.Parse(converter.Convert(report));
        var ns = doc.Root!.Name.Namespace;
        string? shown = doc.Descendants(ns + "Textbox").Select(t => (string?)t.Element(ns + "Value"))
            .FirstOrDefault(v => v is not null && (v.Contains("RunningValue(") || v == "=Fields!Kind_Total_3.Value"));

        if (expected == "RunningValue")
            Assert.That(shown, Does.Match(@"^=\(*RunningValue\(IIf\(.*Fields!Kind\.Value.*""A"".*Fields!Amount\.Value.*, 0\), Sum, Nothing\)\)*$"));
        else
            Assert.That(shown, Is.EqualTo(expected));
    }
}
