using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Crystal draws a box beneath everything else on the page: text listed before a filled box
/// in its section prints over it, a field that grows down into a box prints its last lines
/// over it, and a picture in a section that underlays the next one covers that section's
/// boxes. The engine draws items in order of their top and then of their ZIndex, so a box is
/// written at a ZIndex below every other item's, an underlaying section's included.
/// </summary>
[TestFixture]
public class BoxBeneathTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static BoxObject Box(string name, ObjectBounds bounds) => new()
    {
        Name = name, Bounds = bounds,
        Format = new ObjectFormat { BackColor = "#C0C0C0", BorderTop = 1, BorderBottom = 1, BorderLeft = 1, BorderRight = 1 }
    };

    // A bill: a watermark footer underlaying the bill's footer, which has a filled box with
    // a caption listed before it and an address that grows down into it.
    private static ReportDefinition Bill(string? sectionColour = null) => new()
    {
        Fields =
        [
            new DatabaseField { Name = "Account", ColumnName = "Account", DataType = "String" },
            new DatabaseField { Name = "Address", ColumnName = "Address", DataType = "String" }
        ],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Account" }],
        Sections =
        [
            new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 6000, Underlay = true,
                Objects = [new TextObject { Name = "Watermark", Text = "COPY", Bounds = new(300, 300, 8000, 5000) }] },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 6000, BackColor = sectionColour,
                Objects =
                [
                    new TextObject { Name = "Caption", Text = "Description:", Bounds = new(500, 3900, 1500, 240) },
                    Box("Band", new(200, 3800, 11000, 600)),
                    new FieldObject { Name = "AddressField", FieldName = "Address", Bounds = new(500, 2800, 5000, 240),
                        Format = new ObjectFormat { CanGrow = true } }
                ] }
        ]
    };

    private static XElement Item(XDocument doc, string name) =>
        doc.Descendants().Single(e => (string?)e.Attribute("Name") == name);

    private static string? ZIndex(XDocument doc, string name) => (string?)Item(doc, name).Element(Rdl + "ZIndex");

    [Test]
    public void ABox_IsDrawnBeneathTheTextAndFieldsOfItsSection()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(Bill()));
        var box = int.Parse(ZIndex(doc, "Band")!);

        Assert.Multiple(() =>
        {
            Assert.That(box, Is.LessThan(int.Parse(ZIndex(doc, "Caption") ?? "0")));
            Assert.That(box, Is.LessThan(int.Parse(ZIndex(doc, "AddressField") ?? "0")));
        });
    }

    [Test]
    public void ABox_IsDrawnBeneathASectionThatUnderlaysItsOwn()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(Bill()));

        Assert.That(int.Parse(ZIndex(doc, "Band")!), Is.LessThan(int.Parse(ZIndex(doc, "Watermark")!)));
    }

    // A section's background colour is a filled band or cell drawn at the ordinary ZIndex:
    // a box beneath it would vanish where Crystal draws it over the colour, so it keeps its place.
    [Test]
    public void WhereASectionHasABackgroundColour_ABoxKeepsTheOrdinaryZIndex()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(Bill("#FFFFE0")));

        Assert.That(ZIndex(doc, "Band"), Is.Null);
    }
}
