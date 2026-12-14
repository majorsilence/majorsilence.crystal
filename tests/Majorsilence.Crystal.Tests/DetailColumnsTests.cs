using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Details formatted with multiple columns, as on a sheet of mailing labels: record 108 holds
/// the layout, and the details fill the body's columns, Down then Across or Across then Down.
/// </summary>
[TestFixture]
public class DetailColumnsTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static void Int32BE(List<byte> data, int value) =>
        data.AddRange([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);

    private static void Text(List<byte> data, string text)
    {
        Int32BE(data, text.Length + 1);
        data.AddRange(System.Text.Encoding.Latin1.GetBytes(text));
        data.Add(0);
    }

    private static TslvRecord Layout(string category, string stock, int width, int height, int horizontalGap,
        int verticalGap, bool downThenAcross)
    {
        var data = new List<byte>();
        Text(data, category);
        Text(data, stock);
        Int32BE(data, width);
        Int32BE(data, height);
        Int32BE(data, horizontalGap);
        Int32BE(data, verticalGap);
        data.AddRange([downThenAcross ? (byte)1 : (byte)0, 0, 0]);
        return new TslvRecord { Tag = 108, Data = data.ToArray() };
    }

    [Test]
    public void TheLayout_IsReadAfterTheStockNames()
    {
        var layout = RptParser.ReadDetailColumns(Layout("Address", "Sheet 30", 3780, 1440, 180, 0, downThenAcross: true));

        Assert.That(layout, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(layout!.WidthTwips, Is.EqualTo(3780));
            Assert.That(layout.HeightTwips, Is.EqualTo(1440));
            Assert.That(layout.HorizontalGapTwips, Is.EqualTo(180));
            Assert.That(layout.VerticalGapTwips, Is.EqualTo(0));
            Assert.That(layout.DownThenAcross, Is.True);
        });
    }

    [Test]
    public void OneDetailToThePageWidth_StoresNoWidth()
    {
        Assert.That(RptParser.ReadDetailColumns(Layout("", "", 0, 0, 0, 0, downThenAcross: true)), Is.Null);
        Assert.That(RptParser.ReadDetailColumns(Layout("", "", 5760, 2880, 270, 0, downThenAcross: false))!.DownThenAcross,
            Is.False);
    }

    private static ReportDefinition Labels(bool downThenAcross, int heightTwips = 2880) => new()
    {
        Page = new PageLayout { WidthTwips = 12240, HeightTwips = 15840, LeftMarginTwips = 225, RightMarginTwips = 225 },
        DetailColumns = new DetailColumns
        {
            WidthTwips = 5760, HeightTwips = heightTwips, HorizontalGapTwips = 270, DownThenAcross = downThenAcross
        },
        Fields = [new DatabaseField { Name = "Address", ColumnName = "Address", TableName = "Owners", DataType = "String" }],
        Sections =
        [
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "AddressField", FieldName = "Address", Bounds = new(60, 0, 5600, 240),
                    Format = new ObjectFormat { CanGrow = true } }] },
        ]
    };

    private static XDocument Converted(ReportDefinition report) => XDocument.Parse(new RdlConverter().Convert(report));

    [Test]
    public void DownThenAcross_FillsTheBodysColumnsWithCellsOfTheDetailSize()
    {
        var rdl = Converted(Labels(downThenAcross: true));
        var report = rdl.Root!;
        var body = report.Element(Rdl + "Body")!;
        var row = body.Descendants(Rdl + "Details").Single().Descendants(Rdl + "TableRow").Single();

        Assert.Multiple(() =>
        {
            // 8.1875in between the margins: two 4in labels and the 0.1875in gap between them.
            Assert.That(body.Element(Rdl + "Columns")?.Value, Is.EqualTo("2"));
            Assert.That(body.Element(Rdl + "ColumnSpacing")?.Value, Is.EqualTo("13.5pt"));
            Assert.That(report.Element(Rdl + "Width")?.Value, Is.EqualTo("288pt"));
            Assert.That(row.Element(Rdl + "Height")?.Value, Is.EqualTo("144pt"));
        });
    }

    // Crystal starts each column of details level with the first, below the report header
    // and anything else above the details on the page, not at the top of the page.
    [Test]
    public void DownThenAcross_StartsEveryColumnLevelWithTheFirst()
    {
        var custom = Converted(Labels(downThenAcross: true)).Root!.Element(Rdl + "Custom")!;

        Assert.That(custom.Element(Rdl + "ColumnsStartLevel")?.Value, Is.EqualTo("true"));
    }

    [Test]
    public void AcrossThenDown_AsksForNoColumnStart()
    {
        var custom = Converted(Labels(downThenAcross: false)).Root!.Element(Rdl + "Custom")!;

        Assert.That(custom.Element(Rdl + "ColumnsStartLevel"), Is.Null);
    }

    // Crystal prints a detail in its cell, a growing address running on to the foot of the
    // cell and cut there, rather than growing the cell.
    [Test]
    public void AGrowingFieldInACell_RunsToTheFootOfTheCellAndNoFurther()
    {
        var textbox = Converted(Labels(downThenAcross: true)).Descendants(Rdl + "Details").Single()
            .Descendants(Rdl + "Textbox").Single();

        Assert.Multiple(() =>
        {
            Assert.That(textbox.Element(Rdl + "CanGrow")?.Value, Is.EqualTo("false"));
            // padded to the cell's foot it would have room for its first line alone
            Assert.That(double.Parse((textbox.Element(Rdl + "Style")?.Element(Rdl + "PaddingBottom")?.Value ?? "0pt")
                .Replace("pt", ""), System.Globalization.CultureInfo.InvariantCulture), Is.LessThan(12));
        });
    }

    // Printed Across then Down, the details fill a line of the body's columns before stepping
    // down, which the report asks of the engine as its column direction.
    [Test]
    public void AcrossThenDown_FillsTheBodysColumnsALineAtATime()
    {
        var rdl = Converted(Labels(downThenAcross: false));
        var report = rdl.Root!;
        var body = report.Element(Rdl + "Body")!;

        Assert.Multiple(() =>
        {
            Assert.That(body.Element(Rdl + "Columns")?.Value, Is.EqualTo("2"));
            Assert.That(body.Element(Rdl + "ColumnSpacing")?.Value, Is.EqualTo("13.5pt"));
            Assert.That(report.Element(Rdl + "Width")?.Value, Is.EqualTo("288pt"));
            Assert.That(report.Element(Rdl + "Custom")?.Element(Rdl + "ColumnDirection")?.Value,
                Is.EqualTo("AcrossThenDown"));
        });
    }

    // Across then Down with no cell height has no step down the page: Crystal prints the
    // details one to a line across the page.
    [Test]
    public void AcrossThenDown_WithNoCellHeight_IsLeftOneToALine()
    {
        var rdl = Converted(Labels(downThenAcross: false, heightTwips: 0)).Root!;

        Assert.Multiple(() =>
        {
            Assert.That(rdl.Element(Rdl + "Body")!.Element(Rdl + "Columns"), Is.Null);
            Assert.That(rdl.Element(Rdl + "Width")?.Value, Is.EqualTo("589.5pt"));
            Assert.That(rdl.Element(Rdl + "Custom")?.Element(Rdl + "ColumnDirection"), Is.Null);
        });
    }

    [Test]
    public void DownThenAcross_NamesNoColumnDirection()
    {
        var custom = Converted(Labels(downThenAcross: true)).Root!.Element(Rdl + "Custom");

        Assert.That(custom?.Element(Rdl + "ColumnDirection"), Is.Null);
    }

    // Details printed Across then Down step down by the cell's height, so each lands on its
    // label rather than drifting up the sheet by what the section is short of the label.
    [Test]
    public void AcrossThenDown_TakesACellsHeightARow()
    {
        var row = Converted(Labels(downThenAcross: false)).Descendants(Rdl + "Details").Single()
            .Descendants(Rdl + "TableRow").Single();

        Assert.That(row.Element(Rdl + "Height")?.Value, Is.EqualTo("144pt"));
    }
}
