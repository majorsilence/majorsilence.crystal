using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A box's drop shadow: the box moved 60 twips right and down, in the colour of its line.
/// </summary>
[TestFixture]
public class BoxShadowTests
{
    private static readonly ObjectFormat Blue = new() { BorderTop = 1, BorderColor = "#336699", DropShadow = true };

    private static List<string[]> Shadows(BoxObject box, params Section[] more)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }],
            Sections =
            [
                new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [box] },
                .. more,
                new Section { Type = SectionType.Details, HeightTwips = 240,
                    Objects = [new FieldObject { FieldName = "Amount", Bounds = new(0, 0, 1440, 240) }] }
            ]
        }));
        return [.. doc.Descendants().Where(e => ((string?)e.Attribute("Name"))?.StartsWith("shadow_") == true)
            .Select(e => new[] { "Left", "Top", "Width", "Height", "BackgroundColor" }
                .Select(n => e.Descendants().First(c => c.Name.LocalName == n).Value).ToArray())];
    }

    [Test]
    public void ABoxsShadow_IsTheBoxMoved_InItsLinesColour()
    {
        // 720,240 to 3600,960, so the shadow is 780,300 to 3660,1020 less what the box covers.
        var shadows = Shadows(new BoxObject { Name = "Panel", Bounds = new(720, 240, 2880, 720), Format = Blue });

        Assert.That(shadows, Is.EquivalentTo(new[]
        {
            new[] { "180pt", "15pt", "3pt", "33pt", "#336699" },
            new[] { "39pt", "48pt", "144pt", "3pt", "#336699" }
        }));
    }

    [Test]
    public void ABoxAcrossSections_HasItsShadowBesideEachPiece_AndBelowTheLast()
    {
        var next = new Section { Type = SectionType.ReportHeader, HeightTwips = 1000 };
        var shadows = Shadows(new BoxObject { Name = "Panel", Bounds = new(720, 240, 2880, 2000),
            EndSection = next, EndBottomTwips = 800, Format = Blue }, next);

        Assert.That(shadows, Is.EquivalentTo(new[]
        {
            new[] { "180pt", "15pt", "3pt", "57pt", "#336699" },  // from 3pt below its top to the section's end
            new[] { "180pt", "72pt", "3pt", "40pt", "#336699" },  // the second section, 72pt down the body
            new[] { "39pt", "112pt", "144pt", "3pt", "#336699" }
        }));
    }

    // Each section of a page footer starts below the one before it, and a label's shadow with
    // the label: its frame is 30 twips outside the label and the shadow 62 further on.
    [Test]
    public void ALabelsShadow_StaysWithIt_InTheSecondPageFooter()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }],
            Sections =
            [
                new Section { Type = SectionType.PageFooter, HeightTwips = 1000,
                    Objects = [new TextObject { Name = "Title", Text = "Amounts", Bounds = new(720, 240, 1440, 240) }] },
                new Section { Type = SectionType.PageFooter, HeightTwips = 1000,
                    Objects = [new TextObject { Name = "Label", Text = "Amount", Bounds = new(720, 240, 1440, 240),
                        Format = new ObjectFormat { BorderLeft = 1, BorderRight = 1, BorderTop = 1, BorderBottom = 1,
                            BorderWidthTwips = 20, DropShadow = true } }] },
                new Section { Type = SectionType.Details, HeightTwips = 240,
                    Objects = [new FieldObject { FieldName = "Amount", Bounds = new(0, 0, 1440, 240) }] }
            ]
        }));
        var tops = doc.Descendants().Where(e => ((string?)e.Attribute("Name"))?.StartsWith("shadow_") == true)
            .Select(e => e.Elements().First(c => c.Name.LocalName == "Top").Value);

        Assert.That(tops, Is.EquivalentTo(new[] { "75.5pt", "63.6pt" })); // 1510 and 1272 twips
    }

    [Test]
    public void ABoxWithoutAShadow_HasNone() =>
        Assert.That(Shadows(new BoxObject { Name = "Panel", Bounds = new(720, 240, 2880, 720),
            Format = new ObjectFormat { BorderTop = 1, BorderColor = "#336699" } }), Is.Empty);
}
