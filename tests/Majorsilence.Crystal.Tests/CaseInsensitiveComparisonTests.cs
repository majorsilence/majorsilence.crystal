using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using System.Xml.Linq;

namespace Majorsilence.Crystal.Tests;

// With the report's "Database Server is Case-Insensitive" option on, Crystal compares strings
// without regard to case: if mid({T.Code}, 1, 1) <> 'I' leaves out a code "i1", and =, <, >,
// Like, In and Select Case do the same. With it off, case counts.
[TestFixture]
public class CaseInsensitiveComparisonTests
{
    private static string Converted(string formula, bool caseInsensitive = true)
    {
        var report = new ReportDefinition
        {
            CaseInsensitiveStrings = caseInsensitive,
            Fields =
            [
                new DatabaseField { Name = "T.Code", TableName = "T", ColumnName = "Code", DataType = "String" },
                new DatabaseField { Name = "T.Amount", TableName = "T", ColumnName = "Amount", DataType = "Float64" },
                new FormulaField { Name = "Test", Syntax = FormulaSyntax.Crystal, ResultType = "String", FormulaText = formula },
            ],
            Sections =
            [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "TestField", FieldName = "@Test", Bounds = new(0, 0, 1440, 240) }] },
            ]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        return string.Join("\n", doc.Descendants(ns + "Value").Select(v => v.Value));
    }

    [Test]
    public void AStringComparison_IgnoresCase()
    {
        string rdl = Converted("if mid({T.Code}, 1, 1) <> 'i' then 'other' else 'invoice'");

        Assert.That(rdl, Does.Contain("(UCase(RTrim(Mid(Fields!Code.Value, 1, 1))) <> \"I\")"));
    }

    [Test]
    public void WithTheOptionOff_CaseCounts()
    {
        string rdl = Converted("if mid({T.Code}, 1, 1) <> 'i' then 'other' else 'invoice'", caseInsensitive: false);

        Assert.That(rdl, Does.Contain("(RTrim(Mid(Fields!Code.Value, 1, 1)) <> \"i\")"));
        Assert.That(rdl, Does.Not.Contain("UCase"));
    }

    [Test]
    public void InLikeAndSelectCase_IgnoreCase()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Converted("if trim({T.Code}) in ['ab', 'Cd'] then 'y' else 'n'"),
                Does.Contain("((UCase(Trim(Fields!Code.Value)) = \"AB\") OrElse (UCase(Trim(Fields!Code.Value)) = \"CD\"))"));
            Assert.That(Converted("if 'b' in trim({T.Code}) then 'y' else 'n'"),
                Does.Contain("(InStr(UCase(Trim(Fields!Code.Value)), \"B\") > 0)"));
            Assert.That(Converted("if trim({T.Code}) in 'a' to 'm' then 'y' else 'n'"),
                Does.Contain("((UCase(Trim(Fields!Code.Value)) >= \"A\") And (UCase(Trim(Fields!Code.Value)) <= \"M\"))"));
            Assert.That(Converted("if {T.Code} like 'ab*' then 'y' else 'n'"),
                Does.Contain("(UCase(Fields!Code.Value) Like \"AB*\")"));
            Assert.That(Converted("select trim({T.Code}) case 'ab': 'y' default: 'n'"),
                Does.Contain("Switch((UCase(Trim(Fields!Code.Value)) = \"AB\"), \"y\""));
        });
    }

    // Numbers, and strings tested against a literal with no letters, are compared as they are,
    // and InStr keeps its own default, which heeds case.
    [Test]
    public void NumbersAndInStr_AreLeftAsTheyAre()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Converted("if {T.Amount} in [1, 2] then 'y' else 'n'"), Does.Not.Contain("UCase"));
            Assert.That(Converted("if trim({T.Code}) = '1' then 'y' else 'n'"), Does.Contain("(Trim(Fields!Code.Value) = \"1\")"));
            Assert.That(Converted("if trim({T.Code}) in ['1', '2'] then 'y' else 'n'"), Does.Not.Contain("UCase"));
            Assert.That(Converted("if instr({T.Code}, 'b') > 0 then 'y' else 'n'"), Does.Not.Contain("UCase"));
        });
    }

    // An upper-cased side is not put in upper case again.
    [Test]
    public void AnUpperCasedSide_IsNotFoldedTwice()
    {
        Assert.That(Converted("if uppercase({T.Code}) = 'y' then 'y' else 'n'"),
            Does.Contain("(RTrim(UCase(Fields!Code.Value)) = \"Y\")"));
    }

    [Test]
    public void TheOption_IsReadFromByte12OfTheReportOptions()
    {
        var on = new byte[43];
        var off = new byte[43];
        off[12] = 1;
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ReadCaseInsensitiveStrings(new TslvRecord { Tag = 352, Data = on }), Is.True);
            Assert.That(RptParser.ReadCaseInsensitiveStrings(new TslvRecord { Tag = 352, Data = off }), Is.False);
            Assert.That(RptParser.ReadCaseInsensitiveStrings(null), Is.True, "a file without the record");
        });
    }

    // Every report in the public corpus has the option on, as the Crystal runtime reports it.
    [Test]
    public void APublicReport_HasTheOptionOn()
    {
        string path = Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Formulas.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "run scripts/download-test-rpts.sh");

        Assert.That(RptParser.Parse(path).Report!.CaseInsensitiveStrings, Is.True);
    }
}
