using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Boxes and upright lines that start in a group's header and end in its footer. Crystal draws
/// them down every record of the group and closes them where they end, so each section they
/// cross has a piece.
/// </summary>
[TestFixture]
public class ShapeDownGroupTests
{
    // A group's header, details and footer, 480, 240 and 400 twips tall, with a shape from 200
    // twips down the header to 100 down the footer.
    private static XElement Table(ShapeObject shape, bool canGrow = false, int amountLeft = 4320, int endBottom = 100)
    {
        var footer = new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 400 };
        shape.EndSection = footer;
        shape.EndBottomTwips = endBottom;
        var doc = XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Fields =
            [
                new DatabaseField { Name = "Owner", ColumnName = "Owner", DataType = "String" },
                new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }
            ],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Owner" }],
            Sections =
            [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 480, Objects =
                    [new FieldObject { Name = "OwnerField", FieldName = "Owner", Bounds = new(1440, 240, 2880, 240) }, shape] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects =
                    [new FieldObject { Name = "AmountField", FieldName = "Amount", Bounds = new(amountLeft, 0, 1440, 240),
                        Format = new ObjectFormat { CanGrow = canGrow } }] },
                footer
            ]
        }));
        return doc.Descendants().First(e => e.Name.LocalName == "Table");
    }

    private static XElement Band(XElement table, string band) =>
        table.Descendants().First(e => e.Name.LocalName == band);

    private static string Value(XElement e, string name) => e.Elements().First(c => c.Name.LocalName == name).Value;

    private static XElement Named(XElement band, string name) =>
        band.Descendants().Single(e => (string?)e.Attribute("Name") == name);

    private static string Border(XElement item, string edge)
    {
        var style = item.Elements().Single(e => e.Name.LocalName == "Style").Elements().Single(e => e.Name.LocalName == "BorderStyle");
        return (style.Elements().FirstOrDefault(e => e.Name.LocalName == edge)
            ?? style.Elements().FirstOrDefault(e => e.Name.LocalName == "Default"))?.Value ?? "None";
    }

    private static BoxObject Frame() => new() { Name = "Frame", Bounds = new(720, 200, 7200, 5000),
        Format = new ObjectFormat { BorderTop = 1, BorderWidthTwips = 20 } };

    // A box that ends at the very top of the footer has its last piece in the details, which
    // print for every record: closed there, it drew a line under each.
    [Test]
    public void ABoxThatEndsAtTheFootersTop_DrawsNoLineUnderEachRecord()
    {
        var details = Named(Band(Table(Frame(), endBottom: 0), "Details"), "Frame");

        Assert.Multiple(() =>
        {
            Assert.That(Border(details, "Bottom"), Is.EqualTo("None"));
            Assert.That(Border(details, "Left"), Is.EqualTo("Solid"));
        });
    }

    [Test]
    public void ABoxFromAGroupsHeaderToItsFooter_HasAPieceInEachSection()
    {
        var table = Table(Frame());
        var pieces = new[] { "Header", "Details", "Footer" }.Select(b => Named(Band(table, b), "Frame")).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(pieces.Select(p => Border(p, "Top")), Is.EqualTo(new[] { "Solid", "None", "None" }));
            Assert.That(pieces.Select(p => Border(p, "Bottom")), Is.EqualTo(new[] { "None", "None", "Solid" }));
            Assert.That(pieces.Select(p => Border(p, "Left")), Has.All.EqualTo("Solid"));
            // 280 twips of the header less half its line, the record's 240, and 100 less half a line.
            Assert.That(pieces.Select(p => Value(p, "Height")), Is.EqualTo(new[] { "13.5pt", "12pt", "4.5pt" }));
        });
    }

    [Test]
    public void AnUprightLineFromAGroupsHeaderToItsFooter_HasAPieceInEachSection()
    {
        var table = Table(new LineObject { Name = "Rule", Bounds = new(3600, 200, 0, 5000) });

        Assert.That(new[] { "Header", "Details", "Footer" }.Select(b => Value(Named(Band(table, b), "Rule"), "Height")),
            Is.EqualTo(new[] { "14pt", "12pt", "5pt" }));
    }

    // A record that grows takes the box's sides with it: the piece holds the record's fields,
    // and the engine grows a Rectangle to what it holds.
    [Test]
    public void ABoxesPieceInARecordThatGrows_HoldsItsFields()
    {
        var details = Band(Table(Frame(), canGrow: true), "Details");
        var field = Named(details, "AmountField");
        var holder = field.Parent!.Parent!;

        Assert.Multiple(() =>
        {
            Assert.That(holder.Name.LocalName, Is.EqualTo("Rectangle"));
            Assert.That(Border(holder, "Left"), Is.EqualTo("Solid"));
            Assert.That(Border(holder, "Top"), Is.EqualTo("None"));
            // The table starts at the box, 720 twips across; its line is centred 10 further,
            // and the field is at 4,320.
            Assert.That(Value(holder, "Left"), Is.EqualTo("0.5pt"));
            Assert.That(Value(field, "Left"), Is.EqualTo("179.5pt"));
        });
    }

    [Test]
    public void AnUprightLinesPieceInARecordThatGrows_IsTheEdgeOfWhatHoldsItsFields()
    {
        var details = Band(Table(new LineObject { Name = "Rule", Bounds = new(3600, 200, 0, 5000) }, canGrow: true), "Details");
        var field = Named(details, "AmountField");
        var holder = field.Parent!.Parent!;

        Assert.Multiple(() =>
        {
            Assert.That(Border(holder, "Right"), Is.EqualTo("Solid"));
            Assert.That(Border(holder, "Left"), Is.EqualTo("None"));
            Assert.That(Value(holder, "Width"), Is.EqualTo("108.5pt"), "to the line's middle, from the table's 1,440 twips");
            Assert.That(Value(field, "Left"), Is.EqualTo("144pt"), "the field stays where it is");
        });
    }

    // A field left of the box cannot go inside it, so the piece is drawn beside it.
    [Test]
    public void ABoxRightOfARecordsField_DoesNotHoldIt()
    {
        var details = Band(Table(Frame(), canGrow: true, amountLeft: 0), "Details");

        Assert.That(Named(details, "AmountField").Ancestors().Any(a => ((string?)a.Attribute("Name"))?.StartsWith("box_") == true), Is.False);
        Assert.That(Value(Named(details, "Frame"), "Height"), Is.EqualTo("12pt"));
    }
}
