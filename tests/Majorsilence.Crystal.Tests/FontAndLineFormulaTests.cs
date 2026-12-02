using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Tests;

// A statement whose rows carry their own look prints each line in the size, weight and rules its
// data asks for: a field's Font Size, Font Style and Top and Bottom Line Style formulas decide
// them record by record. The runtime draws a field whose Font Size formula gives 17 at 15.2pt,
// 13 at 11.65pt, and evaluates crBold to 1 and crDoubleLine to 2.
[TestFixture]
public class FontAndLineFormulaTests
{
    private static XElement Textbox(ObjectFormat format, out XNamespace ns, string field = "Amount")
    {
        var report = new ReportDefinition
        {
            Fields =
            [
                new DatabaseField { Name = "Desc", TableName = "T", ColumnName = "Desc", DataType = "String" },
                new DatabaseField { Name = "Amount", TableName = "T", ColumnName = "Amount", DataType = "Float64" },
                new DatabaseField { Name = "Size", TableName = "T", ColumnName = "Size", DataType = "Float64" },
                new DatabaseField { Name = "Total", TableName = "T", ColumnName = "Total", DataType = "Boolean" },
            ],
            Sections =
            [
                new Section { Type = SectionType.Details, HeightTwips = 270, Objects = [
                    new FieldObject { Name = "Field1", FieldName = field, Bounds = new(105, 30, 4920, 240), Format = format }] },
            ]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        ns = doc.Root!.Name.Namespace;
        var n = ns;
        string column = field;
        var boxes = doc.Descendants(ns + "Textbox").Where(t => ((string?)t.Element(n + "Value"))?.Contains(column) == true).ToList();
        Assert.That(boxes, Has.Count.EqualTo(1), string.Join("\n", doc.Descendants(ns + "Value").Select(v => v.Value)));
        return boxes[0];
    }

    private static readonly ObjectFormat Arial8 = new() { FontName = "Arial", FontSize = 8 };

    [Test]
    public void AFontSizeFormula_SetsTheSizeRecordByRecord()
    {
        var box = Textbox(Arial8 with { FontSizeFormula = "if {T.Total} = true then {T.Size} else 8" }, out var ns);
        string size = box.Element(ns + "Style")!.Element(ns + "FontSize")!.Value;
        // The object's own size twice (no value, and its own or one out of range), then one for
        // every half point from 1 to 48.
        var sizes = Regex.Matches(size, "\"([0-9.]+pt)\"").Select(m => m.Groups[1].Value).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(size, Does.StartWith("=IIf(IsNothing(IIf((Fields!Total.Value = True), Fields!Size.Value, 8))"));
            Assert.That(sizes, Has.Count.EqualTo(2 + 95));
            Assert.That(sizes[0], Is.EqualTo("7.15pt"), "its own, 8");
            Assert.That(sizes[2 + 2 * 17 - 2], Is.EqualTo("15.2pt"), "17");
            Assert.That(sizes[2 + 2 * 13 - 2], Is.EqualTo("11.65pt"), "13");
            Assert.That(box.Element(ns + "Style")!.Element(ns + "LineHeight")!.Value, Does.StartWith("=IIf("));
        });
    }

    // A one-line description grows its row to a line of the size the formula gives: a 17pt line
    // makes Crystal's section 151 twips taller. Its line limit fits the box only at its own size.
    [Test]
    public void AOneLineFieldWithAFontSizeFormula_MayGrow()
    {
        var format = Arial8 with { CanGrow = true, MaxLines = 1 };
        var fixedBox = Textbox(format, out var ns, "Desc");
        var sizedBox = Textbox(format with { FontSizeFormula = "{T.Size}" }, out _, "Desc");

        Assert.Multiple(() =>
        {
            Assert.That(fixedBox.Element(ns + "CanGrow")!.Value, Is.EqualTo("false"));
            Assert.That(sizedBox.Element(ns + "CanGrow")!.Value, Is.EqualTo("true"));
        });
    }

    [Test]
    public void AFontStyleFormula_SetsTheWeightAndSlant()
    {
        var box = Textbox(Arial8 with { FontStyleFormula = "if {T.Total} = true then crBold else crRegular" }, out var ns);
        var style = box.Element(ns + "Style")!;
        const string value = "IIf((Fields!Total.Value = True), 1, 0)";

        Assert.Multiple(() =>
        {
            Assert.That(style.Element(ns + "FontWeight")!.Value, Is.EqualTo(
                $"=IIf(IsNothing({value}), \"Normal\", IIf(({value}) = 1 Or ({value}) = 3, \"Bold\", \"Normal\"))"));
            Assert.That(style.Element(ns + "FontStyle")!.Value, Is.EqualTo(
                $"=IIf(IsNothing({value}), \"Normal\", IIf(({value}) = 2 Or ({value}) = 3, \"Italic\", \"Normal\"))"));
        });
    }

    [Test]
    public void ALineStyleFormula_RulesTheEdgeRecordByRecord()
    {
        var box = Textbox(Arial8 with
        {
            BorderTopFormula = "if {T.Size} = 1 then crSingleLine else crNoLine",
            BorderBottomFormula = "if {T.Size} = 2 then crDoubleLine else crNoLine",
        }, out var ns);
        var style = box.Element(ns + "Style")!;
        var edges = style.Element(ns + "BorderStyle")!;
        const string top = "IIf((Fields!Size.Value = 1), 1, 0)";
        const string bottom = "IIf((Fields!Size.Value = 2), 2, 0)";
        const string choose = "\"None\", \"Solid\", \"Double\", \"Dashed\", \"Dotted\"";

        Assert.Multiple(() =>
        {
            Assert.That(edges.Element(ns + "Top")!.Value,
                Is.EqualTo($"=IIf(IsNothing({top}), \"None\", Choose(CInt({top}) + 1, {choose}))"));
            Assert.That(edges.Element(ns + "Bottom")!.Value,
                Is.EqualTo($"=IIf(IsNothing({bottom}), \"None\", Choose(CInt({bottom}) + 1, {choose}))"));
            Assert.That(edges.Element(ns + "Left"), Is.Null);
            Assert.That(style.Element(ns + "BorderWidth")?.Element(ns + "Default")?.Value, Is.EqualTo("1pt"));
        });
    }

    // The hooks follow the font colour record's tag-256 child and the border record's tag-236
    // child, laid out as a section's are: entry 1 @Font_Size, 4 @Font_Style; 2 @Top_Line_Style,
    // 3 @Bottom_Line_Style. Each names its formula's position among the formula records.
    [Test]
    public void TheHooks_AreReadFromTheFontAndBorderRecords()
    {
        var font = new TslvRecord
        {
            Tag = 257,
            Data = Convert.FromHexString("F90007000000000400000000000000010000FFFF0000000B40466F6E745F53697A650001000C"
                + "000000010000FFFF000000010000FFFF0000000C40466F6E745F5374796C650001000D000000010000FFFF"),
        };
        var border = new TslvRecord
        {
            Tag = 237,
            Data = Convert.FromHexString("F8EC070000000022ECECECECECECECECECECECECECEC13131313ECECECF8EDECEDECECECECECECECECEC"
                + "000000010000FFFF000000010000FFFF0000001040546F705F4C696E655F5374796C650001000E"
                + "0000001340426F74746F6D5F4C696E655F5374796C650001000F000000010000FFFF000000010000FFFF"),
        };

        Assert.Multiple(() =>
        {
            Assert.That(RptParser.NamedHook(font, 256, 1, "Font_Size"), Is.EqualTo(new RptParser.FormulaHook("Font_Size", 12)));
            Assert.That(RptParser.NamedHook(font, 256, 4, "Font_Style"), Is.EqualTo(new RptParser.FormulaHook("Font_Style", 13)));
            Assert.That(RptParser.NamedHook(font, 256, 0, "Font_Color"), Is.Null);
            Assert.That(RptParser.NamedHook(border, 236, 2, "Top_Line_Style"), Is.EqualTo(new RptParser.FormulaHook("Top_Line_Style", 14)));
            Assert.That(RptParser.NamedHook(border, 236, 3, "Bottom_Line_Style"), Is.EqualTo(new RptParser.FormulaHook("Bottom_Line_Style", 15)));
        });
    }
}
