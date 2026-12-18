using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

// A report placed as a subreport (#37): its frame, where it sits, how wide it is, and its
// stacked report headers.
[TestFixture]
public class SubreportLayoutTests
{
    private static string CrystalCmdSample(string name) =>
        Path.GetFullPath($"../../../../../../CrystalCmd/dotnet/Majorsilence.CrystalCmd.NetFrameworkServer/Majorsilence.CrystalCmd.Tests/{name}", AppContext.BaseDirectory);

    // The Crystal runtime reports a single-line border on all four sides of this sample's
    // subreport, and none on the public Top5USAsubCanada's.
    [Test]
    public void ASubreportObjectsBorder_IsRead()
    {
        string framed = CrystalCmdSample("thereport_with_subreport_with_dotnet_dataset.rpt");
        string unframed = Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Top5USAsubCanada.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(framed) && File.Exists(unframed), Is.True, "needs a CrystalCmd checkout beside this one and the corpus");

        var withBorder = RptParser.Parse(framed).Report!.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single().Format;
        var without = RptParser.Parse(unframed).Report!.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single().Format;

        Assert.Multiple(() =>
        {
            Assert.That((withBorder.BorderLeft, withBorder.BorderTop, withBorder.BorderRight, withBorder.BorderBottom), Is.EqualTo(((byte)1, (byte)1, (byte)1, (byte)1)));
            Assert.That((without.BorderLeft, without.BorderTop, without.BorderRight, without.BorderBottom), Is.EqualTo(((byte)0, (byte)0, (byte)0, (byte)0)));
        });
    }

    private static ReportDefinition Child() => new()
    {
        ReportTitle = "Child",
        Sections = [
            new Section { Type = SectionType.ReportHeader, HeightTwips = 600, BackColor = "#808080", Objects = [
                new TextObject { Name = "Title", Text = "Title", Bounds = new(120, 120, 2880, 360) }] },
            new Section { Type = SectionType.ReportHeader, HeightTwips = 600, Objects = [
                new TextObject { Name = "Label", Text = "Label", Bounds = new(0, 376, 1440, 224) }] },
            new Section { Type = SectionType.Details, HeightTwips = 240 }]
    };

    private static ReportDefinition Parent(ObjectFormat subFormat) => new()
    {
        ReportTitle = "Parent",
        Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 5000, Objects = [
            new TextObject { Name = "Above", Text = "Above", Bounds = new(240, 240, 2250, 225) },
            new SubreportObject { Name = "Sub1", SubreportName = "Sub1", Bounds = new(320, 680, 8000, 4000), Report = Child(), Format = subFormat }] }]
    };

    private static XElement Element(XDocument doc, string local, string name) =>
        doc.Descendants(doc.Root!.Name.Namespace + local).Single(e => (string?)e.Attribute("Name") == name);

    // A subreport goes in a Rectangle placed where the object is, which carries the frame,
    // and sits in it by as much as the frame is outside the object. The engine adds the Rectangle's offset to
    // the subreport's own, so a subreport repeating the Rectangle's Left would print 16pt
    // further right again. The frame is held in a Rectangle of its own that is placed where
    // the object is (see ASubreport_IsHeldToItsBandsBottom).
    [Test]
    public void AFreeFormSubreport_IsWrittenInAFrame_PlacedByItsTop()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(Parent(new ObjectFormat { BorderLeft = 1, BorderTop = 1, BorderRight = 1, BorderBottom = 1 })));
        var ns = doc.Root!.Name.Namespace;
        var frame = Element(doc, "Rectangle", "Sub1_Frame");
        var room = Element(doc, "Rectangle", "Sub1_Room");
        var sub = frame.Descendants(ns + "Subreport").Single();

        Assert.Multiple(() =>
        {
            Assert.That(room.Element(ns + "Top")!.Value, Is.EqualTo("32.5pt"));
            Assert.That(room.Element(ns + "Left")!.Value, Is.EqualTo("14.5pt"));
            Assert.That(frame.Element(ns + "Top")!.Value, Is.EqualTo("0pt"));
            Assert.That(frame.Element(ns + "Left")!.Value, Is.EqualTo("0pt"));
            Assert.That(sub.Element(ns + "Top")!.Value, Is.EqualTo("1.5pt"));
            Assert.That(sub.Element(ns + "Left")!.Value, Is.EqualTo("1.5pt"), "the frame already places it across");
            Assert.That(frame.Element(ns + "Style")?.Element(ns + "BorderStyle")?.Element(ns + "Top")?.Value, Is.EqualTo("Solid"));
        });
    }

    // A subreport grows to hold what it prints and, like any growing object, moves nothing
    // else in its section: a bill's usage graph, run as a subreport, prints beside the charges
    // listed below its top. Its frame goes in a frameless Rectangle down to the band's bottom,
    // which is above nothing for the engine to move, and keeps its own height inside it.
    [Test]
    public void ASubreport_IsHeldToItsBandsBottom()
    {
        var report = new ReportDefinition
        {
            ReportTitle = "Parent",
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 2400, Objects = [
                new SubreportObject { Name = "Graph", SubreportName = "Graph", Bounds = new(240, 120, 4320, 300), Report = Child() },
                new TextObject { Name = "Charge", Text = "Charge", Bounds = new(5040, 600, 1440, 240) }] }]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        var room = Element(doc, "Rectangle", "Graph_Room");
        var frame = Element(doc, "Rectangle", "Graph_Frame");

        Assert.Multiple(() =>
        {
            Assert.That(frame.Parent!.Parent, Is.SameAs(room));
            Assert.That(room.Element(ns + "Top")!.Value, Is.EqualTo("6pt"));
            Assert.That(room.Element(ns + "Height")!.Value, Is.EqualTo("114pt"), "to the band's bottom");
            Assert.That(room.Element(ns + "Style"), Is.Null, "the Rectangle draws no frame of its own");
            Assert.That(frame.Element(ns + "Height")!.Value, Is.EqualTo("15pt"), "the frame keeps its own height");
        });
    }

    // A second subreport placed under a first keeps its place too: the Crystal runtime prints
    // it over the first's rows once they reach it. So the first is held to the band's bottom.
    [Test]
    public void ASubreportOverAnother_IsHeldToTheBandsBottom()
    {
        var report = new ReportDefinition
        {
            ReportTitle = "Parent",
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 3000, Objects = [
                new SubreportObject { Name = "Lower", SubreportName = "Lower", Bounds = new(0, 1800, 8000, 300), Report = Child() },
                new SubreportObject { Name = "Upper", SubreportName = "Upper", Bounds = new(0, 600, 8000, 300), Report = Child() }] }]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        var room = Element(doc, "Rectangle", "Upper_Room");

        Assert.Multiple(() =>
        {
            Assert.That(room.Element(ns + "Top")!.Value, Is.EqualTo("30pt"));
            Assert.That(room.Element(ns + "Height")!.Value, Is.EqualTo("120pt"), "to the band's bottom, 3000 twips");
            Assert.That(Element(doc, "Rectangle", "Lower_Room").Element(ns + "Height")!.Value, Is.EqualTo("60pt"), "the lower to the band's bottom");
        });
    }

    // A group footer's subreport is written in a frame at its own place, as wide as its
    // object, not straight in one of the band's cells, where the engine counted the page's
    // left margin twice and sized it to the column.
    [Test]
    public void AGroupFootersSubreport_IsWrittenInAFrameAtItsPlace()
    {
        var report = new ReportDefinition
        {
            ReportTitle = "Parent",
            Fields = [
                new Majorsilence.Crystal.Model.Fields.DatabaseField { Name = "Item", ColumnName = "Item", TableName = "Orders", DataType = "String" },
                new Majorsilence.Crystal.Model.Fields.DatabaseField { Name = "Qty", ColumnName = "Qty", TableName = "Orders", DataType = "String" }],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Item", TableName = "Orders" }],
            Sections = [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 2880, 240) },
                    new FieldObject { Name = "QtyField", FieldName = "Qty", Bounds = new(2880, 0, 2880, 240) }] },
                new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 400, Objects = [
                    new SubreportObject { Name = "Sub1", SubreportName = "Sub1", Bounds = new(0, 40, 2000, 300), Report = Child() }] }]
        };

        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        var sub = Element(doc, "Subreport", "Sub1");
        var frame = sub.Parent!.Parent!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)frame.Attribute("Name"), Is.EqualTo("Sub1_Frame"));
            Assert.That(frame.AncestorsAndSelf(ns + "Rectangle").Select(r => (string?)r.Element(ns + "Top")).Where(t => t is not null and not "0pt"),
                Is.EqualTo(new[] { "2pt" }), "at its depth in the band");
            Assert.That(frame.Element(ns + "Width")!.Value, Is.EqualTo("100pt"), "as wide as its 2000-twip object");
            Assert.That(sub.Element(ns + "Left")!.Value, Is.EqualTo("0pt"));
        });
    }

    [Test]
    public void ASubreportWithNoBorder_HasAFrameWithNoStyle()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(Parent(new ObjectFormat())));
        var frame = Element(doc, "Rectangle", "Sub1_Frame");

        Assert.That(frame.Element(doc.Root!.Name.Namespace + "Style"), Is.Null);
    }

    // Object positions are relative to their own section, so Report Header b starts where
    // Report Header a ends, objects and backdrop alike.
    [Test]
    public void ASecondReportHeader_StartsBelowTheFirst()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(Child()));
        var ns = doc.Root!.Name.Namespace;

        Assert.Multiple(() =>
        {
            Assert.That(Element(doc, "Textbox", "Title").Element(ns + "Top")!.Value, Is.EqualTo("6pt"));
            Assert.That(Element(doc, "Textbox", "Label").Element(ns + "Top")!.Value, Is.EqualTo("48.8pt"), "600 twips of the first header, then its own 376");
            Assert.That(doc.Descendants(ns + "Rectangle").Single(r => ((string?)r.Attribute("Name"))!.StartsWith("Backdrop_")).Element(ns + "Top")!.Value, Is.EqualTo("0pt"));
        });
    }

    [Test]
    public void ASecondReportHeadersBackdrop_StartsBelowTheFirst()
    {
        var report = new ReportDefinition
        {
            ReportTitle = "Two bands",
            Sections = [
                new Section { Type = SectionType.ReportHeader, HeightTwips = 600, BackColor = "#808080" },
                new Section { Type = SectionType.ReportHeader, HeightTwips = 400, BackColor = "#C0C0C0", Objects = [
                    new TextObject { Name = "Label", Text = "Label", Bounds = new(0, 0, 1440, 224) }] },
                new Section { Type = SectionType.Details, HeightTwips = 240 }]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;

        var tops = doc.Descendants(ns + "Rectangle").Where(r => ((string?)r.Attribute("Name"))!.StartsWith("Backdrop_"))
            .Select(r => r.Element(ns + "Top")!.Value).ToList();

        Assert.That(tops, Is.EqualTo(new[] { "0pt", "30pt" }));
    }

    private static ReportDefinition Usage(params Section[] reportFooters) => new()
    {
        ReportTitle = "Usage",
        Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }],
        Sections = [
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "Amt", FieldName = "Amount", Bounds = new(0, 0, 1440, 240) }] },
            .. reportFooters]
    };

    private static List<string> RoomRows(RdlConverter converter, ReportDefinition report)
    {
        var doc = XDocument.Parse(converter.Convert(report));
        var ns = doc.Root!.Name.Namespace;
        return doc.Descendants(ns + "TableRow")
            .Where(r => r.Descendants(ns + "Textbox").Any(t => ((string?)t.Attribute("Name"))?.EndsWith("_Room") == true))
            .Select(r => r.Element(ns + "Height")!.Value).ToList();
    }

    // Crystal prints a section that holds nothing at its height unless it is suppressed, and a
    // subreport's object grows to hold all it prints: the Crystal runtime draws a bill's usage
    // chart, in a 115.2pt group footer followed by an empty 30pt report footer, in a frame
    // 145.2pt tall. The empty report footers a subreport ends with are its last row; the 2pt
    // Crystal holds under a subreport with a bottom border is added to them.
    [Test]
    public void ASubreportsEmptyLastReportFooters_TakeTheirRoom()
    {
        static Section Footer(int height, bool suppress = false, bool suppressBlank = false, string? formula = null,
            params ReportObject[] objects) => new()
        {
            Type = SectionType.ReportFooter, HeightTwips = height, Suppress = suppress, SuppressBlank = suppressBlank,
            SuppressFormula = formula, Objects = [.. objects]
        };
        var parent = new ReportDefinition();

        Assert.Multiple(() =>
        {
            Assert.That(RoomRows(new RdlConverter { Root = parent }, Usage(Footer(220, suppress: true), Footer(600))),
                Is.EqualTo(new[] { "30pt" }), "the empty footer after a suppressed one");
            Assert.That(RoomRows(new RdlConverter { Root = parent }, Usage(Footer(100), Footer(675, suppress: true))),
                Is.EqualTo(new[] { "5pt" }), "the empty footer before a suppressed one");
            Assert.That(RoomRows(new RdlConverter { Root = parent }, Usage(Footer(100), Footer(675, suppress: true, objects:
                new TextObject { Name = "Hidden", Text = "Hidden", Bounds = new(0, 0, 1440, 240) }))),
                Is.EqualTo(new[] { "5pt" }), "before a suppressed one that holds objects");
            Assert.That(RoomRows(new RdlConverter { Root = parent }, Usage(Footer(100), Footer(675, suppress: true, formula: "{?Show}"))),
                Is.Empty, "before one whose formula may print it");
            Assert.That(RoomRows(new RdlConverter { Root = parent }, Usage(Footer(200), Footer(600))),
                Is.EqualTo(new[] { "40pt" }), "both");
            Assert.That(RoomRows(new RdlConverter { Root = parent, TrailingRoomTwips = 40 }, Usage(Footer(600))),
                Is.EqualTo(new[] { "32pt" }), "with the room under a bottom border");
            Assert.That(RoomRows(new RdlConverter { Root = parent }, Usage(Footer(600, suppress: true))), Is.Empty, "suppressed");
            Assert.That(RoomRows(new RdlConverter { Root = parent }, Usage(Footer(600, suppressBlank: true))),
                Is.EqualTo(new[] { "30pt" }), "set to suppress when blank, with nothing to be blank");
            Assert.That(RoomRows(new RdlConverter { Root = parent }, Usage(Footer(600, formula: "{?Hide}"))), Is.Empty, "a suppress formula");
            Assert.That(RoomRows(new RdlConverter { Root = parent }, Usage(Footer(600), Footer(300, objects:
                new TextObject { Name = "End", Text = "End", Bounds = new(0, 0, 1440, 240) }))), Is.Empty, "not the last");
            Assert.That(RoomRows(new RdlConverter(), Usage(Footer(600))), Is.Empty, "a report of its own ends where it ends");
        });
    }

    // Crystal prints a subreport's Details for every record though it holds nothing, and the
    // subreport's object, with any border it has, grows to hold them. Its row was hidden, or
    // not written at all where the report header needed no table of its own.
    [TestCase(true)]
    [TestCase(false)]
    public void ASubreportsEmptyDetails_TakesItsHeightForEachRecord(bool headerReadsAField)
    {
        ReportDefinition Address(bool suppress) => new()
        {
            ReportTitle = "Address",
            Fields = [new DatabaseField { Name = "City", ColumnName = "City", DataType = "String" }],
            Sections = [
                new Section { Type = SectionType.ReportHeader, HeightTwips = 600, Objects = [headerReadsAField
                    ? new FieldObject { Name = "Head", FieldName = "City", Bounds = new(0, 0, 1440, 240) }
                    : new TextObject { Name = "Head", Text = "Head", Bounds = new(0, 0, 1440, 240) }] },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 220, Suppress = true },
                new Section { Type = SectionType.Details, HeightTwips = 220, Suppress = suppress }]
        };
        List<string> DetailRows(bool subreport, bool suppress = false)
        {
            var doc = XDocument.Parse(new RdlConverter { Root = subreport ? new ReportDefinition() : null }.Convert(Address(suppress)));
            var ns = doc.Root!.Name.Namespace;
            return doc.Descendants(ns + "Details").Elements(ns + "TableRows").Elements(ns + "TableRow")
                .Where(r => r.Element(ns + "Visibility") is null).Select(r => r.Element(ns + "Height")!.Value).ToList();
        }

        Assert.Multiple(() =>
        {
            Assert.That(DetailRows(subreport: true), Is.EqualTo(new[] { "11pt" }));
            Assert.That(DetailRows(subreport: true, suppress: true), Is.Empty, "suppressed, it takes none");
            Assert.That(DetailRows(subreport: false), Is.Empty, "a report of its own is left as it was");
        });
    }

    // A subreport that reads no table makes one pass over its sections, and Crystal prints each
    // at its height though it holds nothing: the Crystal runtime draws a framed summary
    // subreport whose report headers, Details and report footers hold nothing as tall as all
    // of them, the Details once, and one whose second report header prints the date as tall as
    // that too. The first printed no taller than its object, and the second left out the
    // Details.
    [TestCase(false)]
    [TestCase(true)]
    public void ASubreportThatReadsNoTable_TakesTheHeightOfItsSectionsAndItsDetailsOnce(bool headerPrintsTheDate)
    {
        var summary = new ReportDefinition
        {
            ReportTitle = "Summary",
            Sections = [
                new Section { Type = SectionType.ReportHeader, HeightTwips = 220 },
                new Section { Type = SectionType.ReportHeader, HeightTwips = 360, Objects = headerPrintsTheDate
                    ? [new FieldObject { Name = "Printed", FieldName = "PrintDate", Bounds = new(0, 180, 624, 180) }]
                    : [] },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 200 },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 600 },
                new Section { Type = SectionType.Details, HeightTwips = 240 }]
        };
        var doc = XDocument.Parse(new RdlConverter { Root = new ReportDefinition() }.Convert(summary));
        var ns = doc.Root!.Name.Namespace;
        static double Points(XElement? e) => e is null ? 0 : double.Parse(e.Value.Replace("pt", ""), System.Globalization.CultureInfo.InvariantCulture);
        double Bottom(XElement table) => Points(table.Element(ns + "Top")) + new[] { "Header", "Details", "Footer" }
            .SelectMany(band => table.Elements(ns + band).Elements(ns + "TableRows").Elements(ns + "TableRow"))
            .Where(r => r.Element(ns + "Visibility") is null).Sum(r => Points(r.Element(ns + "Height")));

        // 220 + 360 + 240 + 200 + 600 twips: the subreport ends where its lowest table does.
        Assert.That(doc.Descendants(ns + "Table").Max(Bottom), Is.EqualTo(81).Within(0.01));
    }
}
