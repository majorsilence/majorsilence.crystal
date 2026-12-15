using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A text field that may not grow, in a detail row another field grows, is placed in its cell
/// at the height it was drawn, which is all Crystal prints of it.
/// </summary>
[TestFixture]
public class FixedBoxInGrownRowTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static ReportDefinition Report(bool noteGrows, string codeType = "String") => new()
    {
        ReportTitle = "Ledger",
        Fields = [
            new DatabaseField { Name = "Note", ColumnName = "Note", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Code", ColumnName = "Code", TableName = "T", DataType = codeType }],
        Sections = [
            new Section { Type = SectionType.Details, HeightTwips = 300, Objects = [
                new FieldObject { Name = "NoteField", FieldName = "Note", Bounds = new(0, 0, 2880, 240),
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 10, CanGrow = noteGrows } },
                new FieldObject { Name = "CodeField", FieldName = "Code", Bounds = new(3600, 30, 1440, 240),
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 10 } }] }]
    };

    private static XElement CodeTextbox(ReportDefinition report) =>
        XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Textbox")
            .Single(t => (string?)t.Element(Rdl + "Value") == "=Fields!Code.Value");

    [Test]
    public void AFixedTextField_InARowAnotherGrows_KeepsItsDrawnHeight()
    {
        var code = CodeTextbox(Report(noteGrows: true));

        Assert.Multiple(() =>
        {
            Assert.That(code.Parent?.Parent?.Name, Is.EqualTo(Rdl + "Rectangle"));
            Assert.That((string?)code.Element(Rdl + "Height"), Is.EqualTo("12pt"));
            Assert.That((string?)code.Element(Rdl + "Top"), Is.EqualTo("1.5pt"));
        });
    }

    // Details of more than one section are a row each, and the field keeps its height in the
    // row that grows alone.
    [Test]
    public void AFixedTextField_InDetailsOfTwoSections_KeepsItsDrawnHeightInTheRowThatGrows()
    {
        var report = Report(noteGrows: true);
        report.Sections.AddRange(Report(noteGrows: false).Sections);
        var codes = XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Textbox")
            .Where(t => (string?)t.Element(Rdl + "Value") == "=Fields!Code.Value").ToList();

        Assert.That(codes.Select(c => c.Parent?.Parent?.Name.LocalName), Is.EqualTo(new[] { "Rectangle", "TableCell" }));
        Assert.That((string?)codes[0].Element(Rdl + "Height"), Is.EqualTo("12pt"));
    }

    // In a row nothing grows the cell is as tall as the box, and stays a plain cell.
    [Test]
    public void AFixedTextField_InARowNothingGrows_FillsItsCell()
    {
        var code = CodeTextbox(Report(noteGrows: false));

        Assert.That(code.Parent?.Parent?.Name, Is.EqualTo(Rdl + "TableCell"));
    }

    // A number holds no line break, so its cell stays a plain one.
    [Test]
    public void AFixedNumber_InARowAnotherGrows_FillsItsCell()
    {
        var code = CodeTextbox(Report(noteGrows: true, codeType: "Float64"));

        Assert.That(code.Parent?.Parent?.Name, Is.EqualTo(Rdl + "TableCell"));
    }
}
