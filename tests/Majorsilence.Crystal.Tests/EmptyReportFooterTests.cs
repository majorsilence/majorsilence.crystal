using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Tests;

// A report footer with nothing in it above one that prints is a blank row of its height.
[TestFixture]
public class EmptyReportFooterTests
{
    private static List<string> FooterRowHeights(params Section[] footers)
    {
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Bill.Amount", TableName = "Bill", ColumnName = "Amount", DataType = "Float64" }],
            Sections =
            [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "Amount", FieldName = "Bill.Amount", Bounds = new(0, 0, 1440, 240) }] },
                .. footers
            ]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        return doc.Descendants(ns + "Table").Elements(ns + "Footer").Descendants(ns + "TableRow")
            // Without those a table hides while it has rows, or always.
            .Where(r => r.Element(ns + "Visibility") is null)
            .Select(r => r.Element(ns + "Height")!.Value).ToList();
    }

    private static Section Empty(bool suppress = false) =>
        new() { Type = SectionType.ReportFooter, HeightTwips = 280, Suppress = suppress };

    private static Section Total() => new()
    {
        Type = SectionType.ReportFooter, HeightTwips = 360, Objects = [
            new FieldObject { Name = "Total", FieldName = "Bill.Amount", SummaryFunction = AggregateFunction.Sum, Bounds = new(0, 0, 1440, 240) }]
    };

    [Test]
    public void AboveATotal_ItTakesItsHeight()
    {
        Assert.That(FooterRowHeights(Empty(), Total()), Is.EqualTo(new[] { "14pt", "18pt" }));
    }

    [Test]
    public void Suppressed_ItTakesNone()
    {
        Assert.That(FooterRowHeights(Empty(suppress: true), Total()), Is.EqualTo(new[] { "18pt" }));
    }

    [Test]
    public void BelowTheLastThatPrints_ItIsNotWritten()
    {
        Assert.That(FooterRowHeights(Total(), Empty()), Is.EqualTo(new[] { "18pt" }));
    }
}
