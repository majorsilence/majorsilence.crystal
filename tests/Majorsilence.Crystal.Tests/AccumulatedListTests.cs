using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using System.Xml.Linq;

namespace Majorsilence.Crystal.Tests;

// A list built in a variable as the records print: a formula in the details adds each record's
// piece ("list := list + {T.Code} + chr(10)"), one in the group header empties it and one in
// the group footer shows it. It prints as the pieces of the group's records joined.
[TestFixture]
public class AccumulatedListTests
{
    private static ReportDefinition Bill(string accumulate, bool suppressedHeader = true, bool comments = true) => new()
    {
        Fields =
        [
            new DatabaseField { Name = "Lines.Account", TableName = "Lines", ColumnName = "Account", DataType = "String" },
            new DatabaseField { Name = "Lines.Kind", TableName = "Lines", ColumnName = "Kind", DataType = "String" },
            new DatabaseField { Name = "Lines.Code", TableName = "Lines", ColumnName = "Code", DataType = "String" },
            new FormulaField { Name = "reset_code", Syntax = FormulaSyntax.Crystal, ResultType = "String",
                FormulaText = (comments ? "//{@reset_list} for the group header:\r\n" : "")
                    + "whileprintingrecords;\r\nstringvar c;\r\nif not inrepeatedgroupheader then c := \"\";\r\n" },
            new FormulaField { Name = "accum_code", Syntax = FormulaSyntax.Crystal, ResultType = "String", FormulaText = accumulate },
            new FormulaField { Name = "display_code", Syntax = FormulaSyntax.Crystal, ResultType = "String",
                FormulaText = (comments ? "//{@display_list} to be placed in the group footer:\r\n" : "")
                    + "whileprintingrecords;\r\nstringvar c;\r\ntrim(c);\r\n//Then suppress the group header and detail section.\r\n" },
        ],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Account", TableName = "Lines", SortOrder = GroupSortOrder.Ascending }],
        Sections =
        [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Suppress = suppressedHeader, Objects = [
                new FieldObject { Name = "Reset", FieldName = "@reset_code", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true, Objects = [
                new FieldObject { Name = "Accum", FieldName = "@accum_code", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 2400, Objects = [
                new FieldObject { Name = "Codes", FieldName = "@display_code", Bounds = new(0, 0, 1440, 240),
                    Format = new ObjectFormat { CanGrow = true } }] },
        ]
    };

    private static string? Shown(ReportDefinition report)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        // what the group footer's box shows: the list, or the formula's own empty field
        return doc.Descendants(ns + "Textbox").Select(t => (string?)t.Element(ns + "Value"))
            .First(v => v is not null && (v.Contains("Join(") || v == "=Fields!display_code.Value"));
    }

    [Test]
    public void AListAddedToOnEveryRecord_PrintsItsLines()
    {
        string? shown = Shown(Bill("whileprintingrecords; stringvar c; c := c + {Lines.Code}+chr(10);"));

        Assert.That(shown, Is.EqualTo("=Trim((Join(Aggregate(Fields!Code.Value), Chr(10))))"));
    }

    // The variable declared where it is first assigned, inside the branch, is the same variable.
    [Test]
    public void DeclaredInsideTheBranchThatAddsToIt_ItStillPrints()
    {
        string? shown = Shown(Bill("whileprintingrecords; if {Lines.Kind}<>'X' then stringvar c := c + {Lines.Code}+chr(10)+chr(10);"));

        Assert.That(shown, Does.StartWith("=Trim((Join(Aggregate(IIf("));
        Assert.That(shown, Does.Contain("Fields!Code.Value + Chr(10)"));
        Assert.That(shown, Does.EndWith(", \"\")), \"\")))"), "a record the condition leaves out adds nothing");
    }

    // "if a then list := list + p else if b then list := list + q": each record adds the piece of
    // the branch it takes.
    [Test]
    public void AddedToInEachBranchOfAnIf_EachRecordAddsItsBranchsPiece()
    {
        string? shown = Shown(Bill("whileprintingrecords; if mid({Lines.Kind},1,1)<>'E' and {Lines.Kind}<>'X' then"
            + " stringvar c := c + {Lines.Code}+chr(10) else if mid({Lines.Kind},1,1)='E' and {Lines.Kind}<>'X' then"
            + " stringvar c := c + chr(10)"));

        Assert.That(shown, Does.Match(@"^=Trim\(\(Join\(Aggregate\(IIf\(.+, \(Fields!Code\.Value \+ Chr\(10\)\), IIf\(.+, Chr\(10\), """"\)\)\), """"\)\)\)$"));
    }

    // Another formula reading the footer formula runs it there too, but it only reads the list,
    // so the footer still prints what it holds.
    [Test]
    public void AFooterListAnotherFormulaReads_StillPrints()
    {
        var report = Bill("whileprintingrecords; stringvar c; c := c + {Lines.Code}+chr(10);");
        report.Fields.Add(new FormulaField { Name = "codes_and_total", Syntax = FormulaSyntax.Crystal, ResultType = "String",
            FormulaText = "{@display_code} + \"Total\"" });

        Assert.That(Shown(report), Is.EqualTo("=Trim((Join(Aggregate(Fields!Code.Value), Chr(10))))"));
    }

    // A branch that does anything else with the variable is not a list this follows.
    [Test]
    public void ABranchThatSetsItToSomethingElse_IsLeftAlone()
    {
        string? shown = Shown(Bill("whileprintingrecords; if {Lines.Kind}<>'X' then stringvar c := c + {Lines.Code} else stringvar c := {Lines.Code}"));

        Assert.That(shown, Is.EqualTo("=Fields!display_code.Value"));
    }

    // The formulas that fill the variable are placed nowhere (their sections' objects deleted),
    // so nothing Crystal evaluates writes it, and a formula reading it reads "": a line joining
    // it to a label prints with it empty and the rest as written. Read as an earlier
    // evaluation's value, the formula printed nothing.
    [Test]
    public void AVariableNothingThatRunsWrites_IsReadAsEmpty()
    {
        var bill = Bill("whileprintingrecords; stringvar c; c := c + {Lines.Code}+chr(10);");
        var report = new ReportDefinition
        {
            Groups = bill.Groups,
            Fields = [.. bill.Fields, new FormulaField { Name = "final_line", Syntax = FormulaSyntax.Crystal, ResultType = "String",
                FormulaText = "whileprintingrecords;\r\nstringvar c;\r\ntrim(c)+'    = '+{Lines.Kind}+' TOTAL';" }],
            Sections =
            [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Suppress = true },
                new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true },
                new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 2400, Objects = [
                    new FieldObject { Name = "Final", FieldName = "@final_line", Bounds = new(0, 0, 1440, 240) }] },
            ],
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        string? value = doc.Descendants(ns + "Field").Where(f => (string?)f.Attribute("Name") == "final_line")
            .Select(f => (string?)f.Element(ns + "Value")).Single();

        Assert.That(value, Is.EqualTo("=(((Trim(\"\") + \"    = \") + Fields!Kind.Value) + \" TOTAL\")"));
    }
}
