using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using System.Xml.Linq;

namespace Majorsilence.Crystal.Tests;

// A group footer's label and the group's name, drawn down the band beside its totals, print
// level with the totals in Crystal: an object the band's own cells do not hold keeps its depth.
[TestFixture]
public class QueuedBandObjectTests
{
    [Test]
    public void ALabelDrawnDownAGroupFooter_PrintsAtItsDepth()
    {
        var report = new ReportDefinition
        {
            Fields =
            [
                new DatabaseField { Name = "Account", TableName = "T", ColumnName = "Account", DataType = "String" },
                new DatabaseField { Name = "Amount", TableName = "T", ColumnName = "Amount", DataType = "Float64" },
            ],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Account", TableName = "T", SortOrder = GroupSortOrder.Ascending }],
            Sections =
            [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Suppress = true },
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "Account1", FieldName = "Account", Bounds = new(0, 0, 2400, 240) },
                    new FieldObject { Name = "Amount1", FieldName = "Amount", Bounds = new(7080, 0, 1395, 240) }] },
                new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 389, Objects = [
                    new TextObject { Name = "Label1", Text = "Total", Bounds = new(2760, 120, 480, 189),
                        Format = new ObjectFormat { FontName = "Arial", FontSize = 8, IsTextObject = true } },
                    new FieldObject { Name = "SumAmount1", FieldName = "Amount", SummaryFunction = AggregateFunction.Sum,
                        Bounds = new(7080, 120, 1395, 189), Format = new ObjectFormat { FontName = "Arial", FontSize = 8 } }] },
            ]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        var labels = doc.Descendants(ns + "Textbox").Where(t => (string?)t.Element(ns + "Value") == "Total").ToList();
        Assert.That(labels, Is.Not.Empty, doc.ToString());
        foreach (var label in labels)
        {
            string? top = label.Element(ns + "Style")?.Element(ns + "PaddingTop")?.Value;
            // 120 twips down, plus the drop of a text object's first baseline (Arial 8, no printer).
            Assert.That(top, Is.Not.Null, label.ToString());
            Assert.That(double.Parse(top!.Replace("pt", ""), System.Globalization.CultureInfo.InvariantCulture),
                Is.GreaterThanOrEqualTo(6.0), label.ToString());
        }
    }
}
