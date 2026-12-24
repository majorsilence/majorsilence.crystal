using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Tests;

// Repeat Group Header is asked of the engine only for a header that fits on a page: a repeated
// one is printed whole, over the page footer when it does not.
[TestFixture]
public class RepeatedGroupHeaderTests
{
    // Letter with half-inch margins and an 1,800-twip page footer leaves 12,600 twips.
    [TestCase(2000, true)]
    [TestCase(12300, true, TestName = "AHeaderThatFillsThePageExactly_Repeats")]
    [TestCase(12400, false, TestName = "AHeaderWhoseLastSectionMayNotFit_DoesNot")]
    public void AGroupHeaderRepeats(int firstSection, bool repeats)
    {
        TextObject Text(string text) => new() { Name = text, Text = text, Bounds = new(0, 0, 2880, 240) };
        var report = new ReportDefinition
        {
            Page = new PageLayout { WidthTwips = 12240, HeightTwips = 15840, TopMarginTwips = 720, BottomMarginTwips = 720 },
            Fields =
            [
                new DatabaseField { Name = "Bill.Number", TableName = "Bill", ColumnName = "Number", DataType = "String" },
                new DatabaseField { Name = "Bill.Charge", TableName = "Bill", ColumnName = "Charge", DataType = "Float64" }
            ],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Bill.Number", RepeatGroupHeader = true }],
            Sections =
            [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = firstSection, RepeatGroupHeader = true, Objects = [Text("Bill")] },
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 300, RepeatGroupHeader = true,
                    SuppressFormula = "{Bill.Charge} = 0", Objects = [Text("Charge")] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "Amount", FieldName = "Bill.Charge", Bounds = new(0, 0, 1440, 240) }] },
                new Section { Type = SectionType.PageFooter, HeightTwips = 1800, Objects = [Text("Terms")] }
            ]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;

        Assert.That(doc.Descendants(ns + "TableGroup").Single().Element(ns + "Header")!.Element(ns + "RepeatOnNewPage")!.Value,
            Is.EqualTo(repeats ? "true" : "false"));
    }
}
