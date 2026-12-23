using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Crystal draws a section's objects in the order they are listed in it, so a picture listed
/// first prints beneath an object listed after it that it crosses. The engine draws by top and
/// then left, so a picture placed lower than such an object is written at a ZIndex below it,
/// and above the section's boxes.
/// </summary>
[TestFixture]
public class PictureBeneathTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static ImageObject Picture(string name, ObjectBounds bounds) => new()
    {
        Name = name, Bounds = bounds, Source = ImageSourceKind.Embedded,
        ImageData = [1, 2, 3], MimeType = "image/png"
    };

    // A page header: a watermark listed first, crossing a shaded heading above it and a logo
    // listed last, and a filled box.
    private static ReportDefinition Letter(string? sectionColour = null, bool watermarkLast = false)
    {
        var watermark = Picture("Watermark", new(1000, 850, 8500, 2700));
        var others = new List<ReportObject>
        {
            new TextObject { Name = "Heading", Text = "A heading\nover three\nlines", Bounds = new(1900, 90, 9600, 1230),
                Format = new ObjectFormat { BackColor = "#C0C0C0" } },
            new BoxObject { Name = "Band", Bounds = new(0, 3700, 11000, 400),
                Format = new ObjectFormat { BackColor = "#E0E0E0", BorderTop = 1, BorderBottom = 1, BorderLeft = 1, BorderRight = 1 } },
            Picture("Logo", new(4100, 220, 3100, 1900)),
        };
        if (watermarkLast) others.Add(watermark); else others.Insert(0, watermark);
        return new ReportDefinition
        {
            Sections =
            [
                new Section { Type = SectionType.PageHeader, HeightTwips = 4500, BackColor = sectionColour, Objects = others },
                new Section { Type = SectionType.Details, HeightTwips = 240 }
            ]
        };
    }

    private static int ZIndex(XDocument doc, string name) =>
        int.Parse((string?)doc.Descendants().Single(e => (string?)e.Attribute("Name") == name).Element(Rdl + "ZIndex") ?? "0");

    [Test]
    public void APictureListedFirst_IsDrawnBeneathWhatItCrossesAboveIt()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(Letter()));

        Assert.Multiple(() =>
        {
            Assert.That(ZIndex(doc, "Watermark"), Is.LessThan(ZIndex(doc, "Heading")), "the shaded heading");
            Assert.That(ZIndex(doc, "Watermark"), Is.LessThan(ZIndex(doc, "Logo")), "the logo");
            Assert.That(ZIndex(doc, "Watermark"), Is.GreaterThan(ZIndex(doc, "Band")), "still over the box");
        });
    }

    [Test]
    public void APictureListedLast_KeepsTheOrdinaryZIndex()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(Letter(watermarkLast: true)));

        Assert.That(ZIndex(doc, "Watermark"), Is.EqualTo(ZIndex(doc, "Heading")));
    }

    // A letter's picture over its page, listed before two rules: one it crosses, one below it.
    // Crystal draws the rules first, and the picture covers the one.
    [Test]
    public void ARuleAPictureCrosses_IsDrawnBeneathIt()
    {
        var letter = Letter();
        LineObject Rule(string name, int top) => new() { Name = name, Bounds = new(1500, top, 3000, 0), Format = new ObjectFormat { BorderTop = 1 } };
        letter.Sections[0].Objects.AddRange([Rule("Covered", 2000), Rule("Clear", 4300)]);
        var doc = XDocument.Parse(new RdlConverter().Convert(letter));

        Assert.Multiple(() =>
        {
            Assert.That(ZIndex(doc, "Covered"), Is.LessThan(ZIndex(doc, "Watermark")));
            Assert.That(ZIndex(doc, "Clear"), Is.Zero);
        });
    }

    // A watermark kept as a metafile paints its letters only, and the rule shows between them.
    [Test]
    public void ARuleAPictureWithAClearGroundCrosses_StaysOverIt()
    {
        var letter = Letter();
        foreach (var picture in letter.Sections[0].Objects.OfType<ImageObject>()) picture.HasClearGround = true;
        letter.Sections[0].Objects.Add(new LineObject { Name = "Rule", Bounds = new(1500, 2000, 3000, 0),
            Format = new ObjectFormat { BorderTop = 1 } });
        var doc = XDocument.Parse(new RdlConverter().Convert(letter));

        Assert.That(ZIndex(doc, "Rule"), Is.GreaterThan(ZIndex(doc, "Watermark")));
    }

    // A section's colour is an item at the ordinary ZIndex, which would cover the picture.
    [Test]
    public void APicture_IsNotPutBeneathASectionsColour()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(Letter(sectionColour: "#FFFFE0")));

        Assert.That(ZIndex(doc, "Watermark"), Is.EqualTo(ZIndex(doc, "Heading")));
    }
}
