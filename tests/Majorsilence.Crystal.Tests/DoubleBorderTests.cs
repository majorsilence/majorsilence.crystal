using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A double border edge is two of the object's lines, a line's width apart: the inner where a
/// single edge has its one, 30 twips outside the object for a 1pt line, and the outer 40
/// beyond it. RDL's Double is as wide as both and the gap, centred on the textbox's edge.
/// </summary>
[TestFixture]
public class DoubleBorderTests
{
    private static (XElement Textbox, XNamespace Ns) Total(ObjectFormat format)
    {
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }],
            Sections = [
                new Section { Type = SectionType.PageHeader, HeightTwips = 600, Objects = [
                    new TextObject { Name = "Total", Text = "Total", Bounds = new(1440, 200, 1440, 240), Format = format }] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "Amt", FieldName = "Amount", Bounds = new(0, 0, 1440, 240) }] }]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        return (doc.Descendants(ns + "Textbox").Single(t => (string?)t.Element(ns + "Value") == "Total"), ns);
    }

    private static double Twips(XElement? e) => e!.Value switch
    {
        var v when v.EndsWith("pt") => double.Parse(v[..^2], CultureInfo.InvariantCulture) * 20,
        var v when v.EndsWith("in") => double.Parse(v[..^2], CultureInfo.InvariantCulture) * 1440,
        var v => throw new FormatException(v),
    };

    [Test]
    public void ADoubleBottomEdge_IsThreeLinesWideAndALineFurtherOut()
    {
        var (box, ns) = Total(new ObjectFormat { BorderTop = 1, BorderBottom = 2, BorderWidthTwips = 20 });
        var width = box.Element(ns + "Style")!.Element(ns + "BorderWidth")!;

        Assert.Multiple(() =>
        {
            Assert.That(width.Element(ns + "Default")!.Value, Is.EqualTo("1pt"));
            Assert.That(width.Element(ns + "Bottom")!.Value, Is.EqualTo("3pt"));
            Assert.That(width.Element(ns + "Top"), Is.Null);
            Assert.That(Twips(box.Element(ns + "Top")), Is.EqualTo(200 - 30).Within(1));
            Assert.That(Twips(box.Element(ns + "Height")), Is.EqualTo(30 + 240 + 50).Within(1));
        });
    }

    [Test]
    public void ALineStyleFormula_GivesADoubleEdgeItsWidthRecordByRecord()
    {
        var (box, ns) = Total(new ObjectFormat { BorderBottom = 1, BorderBottomFormula = "if 1 = 1 then crDoubleLine else crSingleLine" });

        Assert.That(box.Element(ns + "Style")!.Element(ns + "BorderWidth")!.Element(ns + "Bottom")!.Value,
            Does.StartWith("=IIf((").And.EndsWith(") = \"Double\", \"3pt\", \"1pt\")"));
    }

    [Test]
    public void ASingleEdge_KeepsTheObjectsWidth()
    {
        var (box, ns) = Total(new ObjectFormat { BorderBottom = 1, BorderWidthTwips = 20 });

        Assert.That(box.Element(ns + "Style")!.Element(ns + "BorderWidth")!.Elements().Select(e => $"{e.Name.LocalName} {e.Value}"),
            Is.EqualTo(new[] { "Default 1pt" }));
    }
}
