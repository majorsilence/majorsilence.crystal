using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Tests;

// Crystal tells a formula, a running total and a column of one name apart by the marker
// ("@Owing", "#Owing", "T.Owing"), and two formulas by any character that differs ("Line
// Text", "line_text"). A DataSet holds one field per name, of letters, digits and underscores,
// so each has to be given a name of its own, and everything that reads it that name.
[TestFixture]
public class SharedFieldNameTests
{
    private static readonly ReportField[] Columns =
    [
        new DatabaseField { Name = "T.Kind", TableName = "T", ColumnName = "Kind", DataType = "String" },
        new DatabaseField { Name = "T.Amount", TableName = "T", ColumnName = "Amount", DataType = "Float64" },
        new DatabaseField { Name = "T.Fee", TableName = "T", ColumnName = "Fee", DataType = "Float64" },
    ];

    private static RunningTotalField Running(string name, string field = "Amount") => new()
    {
        Name = name, DataType = "Float64", SummarizedFieldName = field, Function = AggregateFunction.Sum,
    };

    private static FormulaField Formula(string name, string text, string type = "Float64") =>
        new() { Name = name, FormulaText = text, ResultType = type };

    private static FieldObject Place(string field, int left) =>
        new() { Name = "Show" + left, FieldName = field, Bounds = new(left, 0, 1400, 240) };

    private static ReportDefinition Report(ReportField[] fields, params ReportObject[] details) => new()
    {
        ReportTitle = "Shared Names",
        Fields = [.. Columns, .. fields],
        Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [.. details] }],
    };

    private static XDocument Convert(ReportDefinition report) => XDocument.Parse(new RdlConverter().Convert(report));

    private static Dictionary<string, string?> Declared(XDocument doc) => doc.Descendants(doc.Root!.Name.Namespace + "Field")
        .ToDictionary(f => (string)f.Attribute("Name")!, f => (string?)f.Element(doc.Root.Name.Namespace + "Value"));

    // What the details row prints; the row after it stands in where there are no records.
    private static List<string> Printed(XDocument doc) => doc.Descendants(doc.Root!.Name.Namespace + "TableRow").First()
        .Descendants(doc.Root.Name.Namespace + "Textbox")
        .Select(t => (string?)t.Element(doc.Root.Name.Namespace + "Value") ?? "").Where(v => v.Length > 0).ToList();

    [Test]
    public void AFormulaAndARunningTotalOfOneName_EachHasItsOwnField()
    {
        var doc = Convert(Report([Running("Owing"), Formula("Owing", "{#Owing} + {T.Fee}")],
            Place("@Owing", 0), Place("#Owing", 1440)));

        Assert.That(Declared(doc)["Owing"], Is.EqualTo("=(Fields!Owing_running.Value + Fields!Fee.Value)"));
        Assert.That(Declared(doc)["Owing_running"], Does.StartWith("=RunningValue(Fields!Amount.Value, Sum"));
        Assert.That(Printed(doc), Is.EqualTo(new[] { "=Fields!Owing.Value", "=Fields!Owing_running.Value" }));
    }

    // The names match whatever their case, as the DataSet's do.
    [Test]
    public void ATextAndAConditionReadTheOneTheyName()
    {
        var report = Report([Running("owing"), Formula("OWING", "{#owing} + {T.Fee}")],
            new TextObject { Name = "Text1", Text = "Due {@OWING} of {#owing}", Bounds = new(0, 0, 2880, 240) });
        report.Sections.Add(new Section { Type = SectionType.ReportFooter, HeightTwips = 240, SuppressFormula = "{#owing} = 0",
            Objects = [Place("T.Kind", 0)] });

        string rdl = new RdlConverter().Convert(report);

        Assert.That(rdl, Does.Match("\"Due \" &amp; [^<]*Fields!OWING\\.Value[^<]* of [^<]*Fields!owing_running\\.Value"));
        Assert.That(rdl, Does.Match("<Hidden>[^<]*Fields!owing_running\\.Value[^<]*</Hidden>"));
    }

    // The running total adds up the formula it is named after.
    [Test]
    public void ARunningTotalOfTheFormulaOfItsName_AddsTheFormula()
    {
        var doc = Convert(Report([Running("Net", "@Net"), Formula("Net", "{T.Amount} - {T.Fee}")],
            Place("@Net", 0), Place("#Net", 1440)));

        Assert.That(Declared(doc)["Net"], Is.EqualTo("=(Fields!Amount.Value - Fields!Fee.Value)"));
        Assert.That(Declared(doc)["Net_running"], Does.StartWith("=RunningValue(Fields!Net.Value, Sum"));
    }

    [Test]
    public void AColumnAndARunningTotalOfOneName_EachHasItsOwnField()
    {
        var doc = Convert(Report([Running("Amount")], Place("Amount", 0), Place("#Amount", 1440)));

        Assert.That(Declared(doc)["Amount_running"], Does.StartWith("=RunningValue(Fields!Amount.Value, Sum"));
        Assert.That(Printed(doc), Is.EqualTo(new[] { "=Fields!Amount.Value", "=Fields!Amount_running.Value" }));
    }

    [Test]
    public void AColumnAFormulaAndARunningTotalOfOneName_EachHasItsOwnField()
    {
        var doc = Convert(Report([Running("Amount"), Formula("Amount", "{T.Amount} * 2")],
            Place("Amount", 0), Place("@Amount", 1440), Place("#Amount", 2880)));

        Assert.That(Declared(doc)["Amount"], Is.EqualTo("=(Fields!Amount_column.Value * 2)"));
        Assert.That(Declared(doc)["Amount_running"], Does.StartWith("=RunningValue(Fields!Amount_column.Value, Sum"));
        Assert.That(Printed(doc), Is.EqualTo(new[]
        {
            "=Fields!Amount_column.Value", "=Fields!Amount.Value", "=Fields!Amount_running.Value"
        }));
    }

    // Names that differ only in a character an RDL name cannot hold, or in one against an
    // underscore. Of two formulas the first won, and the second printed its value.
    [Test]
    public void NamesThatMatchOnceWrittenForRdl_EachHasItsOwnField()
    {
        var doc = Convert(Report(
            [
                Formula("line_text", "'old'", "String"), Formula("Line Text", "{T.Kind} + '!'", "String"),
                Running("Sum 1"), Running("Sum_1", "Fee"),
            ],
            Place("@Line Text", 0), Place("@line_text", 1440), Place("#Sum 1", 2880), Place("#Sum_1", 4320)));

        var declared = Declared(doc);
        Assert.That(declared["line_text"], Is.EqualTo("=\"old\""));
        Assert.That(declared["Line_Text_2"], Does.Contain("Fields!Kind.Value"));
        Assert.That(declared["Sum_1"], Does.Contain("Fields!Amount.Value"));
        Assert.That(declared["Sum_1_running"], Does.Contain("Fields!Fee.Value"));
        Assert.That(Printed(doc), Is.EqualTo(new[]
        {
            "=Fields!Line_Text_2.Value", "=Fields!line_text.Value", "=Fields!Sum_1.Value", "=Fields!Sum_1_running.Value"
        }));
    }

    // A group, a sort and a subreport's link read the formula under its new name too.
    [Test]
    public void AGroupASortAndASubreportLinkReadTheirOwnFormula()
    {
        var report = Report([Formula("by_kind", "'x'", "String"), Formula("By Kind", "{T.Kind} + '!'", "String")], Place("Amount", 0));
        report.Groups.Add(new GroupDefinition { Level = 0, FieldName = "@By Kind" });
        report.SortFields.Add(new SortField { FieldName = "@By Kind" });
        report.Sections.Insert(0, new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects =
        [
            new SubreportObject { Name = "Sub1", SubreportName = "Sub1", Bounds = new(0, 0, 2880, 240), Report = new ReportDefinition
            {
                Fields = [new ParameterField { Name = "Pm-@By Kind", DataType = "String" }],
                Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Objects = [
                    new TextObject { Name = "T", Text = "Sub", Bounds = new(0, 0, 1440, 240) }] }],
            } },
        ] });

        var doc = Convert(report);
        var ns = doc.Root!.Name.Namespace;

        Assert.That(doc.Descendants(ns + "GroupExpression").First().Value, Does.Contain("Fields!By_Kind_2.Value"));
        Assert.That(doc.Descendants(ns + "SortExpression").Select(e => e.Value), Has.All.Contains("Fields!By_Kind_2.Value").And.Not.Empty);
        Assert.That(doc.Descendants(ns + "Parameter").First().Element(ns + "Value")!.Value, Is.EqualTo("=Fields!By_Kind_2.Value"));
    }

    // "T.Kind" links the column and "@Kind" the formula of its name. The column kept the name
    // wherever a subreport was linked on either, and the formula printed the column.
    [TestCase("T.Kind", "=Fields!Kind_column.Value")]
    [TestCase("@Kind", "=Fields!Kind.Value")]
    public void ASubreportLinkedOnAColumnOrTheFormulaOfItsName_ReadsTheOneItNames(string link, string passed)
    {
        var sub = new SubreportObject { Name = "Sub1", SubreportName = "Sub1", Bounds = new(2880, 0, 2880, 240), Report = new ReportDefinition
        {
            Fields = [new ParameterField { Name = "Pm-" + link, DataType = "String" }],
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Objects = [
                new TextObject { Name = "T", Text = "Sub", Bounds = new(0, 0, 1440, 240) }] }],
        } };
        var doc = Convert(Report([Formula("Kind", "{T.Kind} + '!'", "String")], Place("@Kind", 0), sub));
        var ns = doc.Root!.Name.Namespace;

        Assert.That(Declared(doc)["Kind"], Does.Contain("Fields!Kind_column.Value"));
        Assert.That(doc.Descendants(ns + "Parameter").First().Element(ns + "Value")!.Value, Is.EqualTo(passed));
    }

    // A formula can be named "@Share" itself, and a reference then calls it "@@Share".
    [Test]
    public void AFormulaWhoseOwnNameStartsWithTheMarker_IsStillFound()
    {
        var doc = Convert(Report([Formula("@Share", "{T.Amount} - {T.Fee}")], Place("@@Share", 0)));

        Assert.That(Declared(doc)["_Share"], Is.EqualTo("=(Fields!Amount.Value - Fields!Fee.Value)"));
        Assert.That(Printed(doc), Is.EqualTo(new[] { "=Fields!_Share.Value" }));
    }

    // A parameter is no DataSet field, so one of the same name is kept apart already.
    [Test]
    public void AParameterOfTheSameName_RenamesNothing()
    {
        var report = Report([new ParameterField { Name = "Owing", DataType = "Float64" }, Running("Owing"), Formula("Left", "{?Owing} - {#Owing}")],
            Place("@Left", 0), Place("#Owing", 1440));

        var doc = Convert(report);

        Assert.That(Declared(doc).Keys.Where(k => k.Contains("Owing")), Is.EqualTo(new[] { "Owing" }));
        Assert.That(Declared(doc)["Left"], Is.EqualTo("=(Parameters!Owing.Value - Fields!Owing.Value)"));
        Assert.That(Printed(doc), Is.EqualTo(new[] { "=Fields!Left.Value", "=Fields!Owing.Value" }));
    }
}
