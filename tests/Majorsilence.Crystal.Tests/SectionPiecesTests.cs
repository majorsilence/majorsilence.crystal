using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A section with Keep Together off is cut at the foot of the page: it is written as a row for
/// each piece between two heights no object crosses, which the engine moves one by one.
/// </summary>
[TestFixture]
public class SectionPiecesTests
{
    private static TextObject Text(string text, int top, int height = 240, int left = 0, bool grows = false, bool? suppressed = null) => new()
    {
        Name = text, Text = text, Bounds = new(left, top, 1440, height),
        Format = new ObjectFormat { CanGrow = grows, IsTextObject = true }, SuppressOverride = suppressed
    };

    private static XDocument Rdl(Section section)
    {
        bool details = section.Type == SectionType.Details;
        return XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Owner", ColumnName = "Owner", DataType = "String" }],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Owner" }],
            Sections = [
                .. details ? Array.Empty<Section>() : [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "OwnerField", FieldName = "Owner", Bounds = new(0, 0, 1440, 240) }] }],
                section]
        }));
    }

    // The heights of the footer's rows, in twips.
    private static List<int> FooterRows(bool keepTogether, int height, params ReportObject[] objects) =>
        Rows(Rdl(new Section { Type = SectionType.GroupFooter, HeightTwips = height, KeepTogether = keepTogether, Objects = [.. objects] }), "Footer");

    private static List<int> Rows(XDocument rdl, string band) =>
        rdl.Descendants().Single(e => e.Name.LocalName == band && e.Parent!.Name.LocalName == (band == "Footer" ? "TableGroup" : "Table"))
            .Elements().Single(e => e.Name.LocalName == "TableRows")
            .Elements().Select(r => Twips(r.Elements().Single(e => e.Name.LocalName == "Height").Value)).ToList();

    private static int Twips(string size) =>
        (int)Math.Round(double.Parse(size[..^2], System.Globalization.CultureInfo.InvariantCulture) * (size.EndsWith("in") ? 1440 : 20));

    [TestCase(true, new[] { 1500 })]
    [TestCase(false, new[] { 240, 660, 300, 300 })]
    public void AFooterWithoutKeepTogether_IsARowForEachPiece(bool keepTogether, int[] rows) =>
        Assert.That(FooterRows(keepTogether, 1500, Text("Note", 0), Text("Total", 960), Text("Due", 900, left: 2880)),
            Is.EqualTo(rows).Within(1), "the note, the space under it, the two on overlapping lines together, and the space under them");

    [Test]
    public void AnObjectBelowABlankPiece_IsAtTheTopOfItsOwn()
    {
        var rdl = Rdl(new Section { Type = SectionType.GroupFooter, HeightTwips = 1200, KeepTogether = false,
            Objects = [Text("Note", 0), Text("Total", 960)] });
        var total = rdl.Descendants().Single(e => e.Name.LocalName == "Textbox" && e.Attribute("Name")!.Value == "Total");
        Assert.That(Twips(total.Elements().Single(e => e.Name.LocalName == "Top").Value), Is.EqualTo(0).Within(1));
    }

    [Test]
    public void AnObjectSuppressedOutright_HoldsTheCutAboveIt() =>
        Assert.That(FooterRows(false, 1300, Text("Note", 0), Text("Total", 960), Text("Unused", 1060, left: 2880, suppressed: true)),
            Is.EqualTo(new[] { 240, 720, 340 }).Within(1));

    [Test]
    public void NoCutIsMadeBelowAGrowingObject_UnlessABoxClosesOverIt()
    {
        var box = new BoxObject { Name = "Frame", Bounds = new(0, 0, 2880, 900) };
        Assert.Multiple(() =>
        {
            Assert.That(FooterRows(false, 1200, Text("Note", 120, grows: true), Text("Total", 960)),
                Is.EqualTo(new[] { 1200 }).Within(1));
            Assert.That(FooterRows(false, 1200, box, Text("Note", 120, grows: true), Text("Total", 960)),
                Is.EqualTo(new[] { 900, 60, 240 }).Within(1));
        });
    }

    [Test]
    public void ARecordsPieces_AreNotKeptTogether()
    {
        var rdl = Rdl(new Section { Type = SectionType.Details, HeightTwips = 960, KeepTogether = false, Objects = [
            new FieldObject { Name = "OwnerField", FieldName = "Owner", Bounds = new(0, 0, 1440, 240) }, Text("Signed", 720)] });
        Assert.Multiple(() =>
        {
            Assert.That(Rows(rdl, "Details"), Is.EqualTo(new[] { 240, 480, 240 }).Within(1));
            Assert.That(rdl.Descendants().Single(e => e.Name.LocalName == "KeepDetailRowsTogether").Value, Is.EqualTo("false"));
        });
    }
}
