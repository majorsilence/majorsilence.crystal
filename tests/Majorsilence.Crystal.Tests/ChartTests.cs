using System.Buffers.Binary;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.OleStorage;
using Majorsilence.Reporting.Rdl;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Charts: what the parser reads of a chart's style, text, legend, gridlines, text sizes and
/// colours, and how the converter draws them. The expected values are the Crystal runtime's
/// own (ISCRChartObject.ChartStyle and its text options), and the sizes and colours those
/// of Crystal's PDF export of the same reports.
/// </summary>
[TestFixture]
public class ChartTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static string Corpus(string name) =>
        Path.GetFullPath($"../../../../rpt-corpus/{name}", AppContext.BaseDirectory);

    private static string External(string name) =>
        Path.GetFullPath($"../../../../rpt-corpus-external/{name}", AppContext.BaseDirectory);

    private static List<ChartObject> Charts(string path)
    {
        Assume.That(File.Exists(path), Is.True, $"{Path.GetFileName(path)} not found — run scripts/download-test-rpts.sh");
        var result = RptParser.Parse(path);
        Assert.That(result.Success, Is.True);
        return result.Report!.Sections.SelectMany(s => s.Objects).OfType<ChartObject>().ToList();
    }

    private static ChartObject Chart(string path, string name) => Charts(path).Single(c => c.Name == name);

    // ---------------------------------------------------------------------------------
    // Parser: style and subtype (tag-289 bytes 0 and 1)
    // ---------------------------------------------------------------------------------

    // The runtime's ChartStyle.Type and subtype for each: Bar/1 (stacked) and Pie/31,
    // Bar/0 (side by side), Bar/2 (percent), Area, Doughnut, Line.
    [TestCase("benbrahim777__Top5USA-piechart.rpt", false, "Chart1", ChartKind.Column, ChartStacking.Stacked)]
    [TestCase("benbrahim777__Top5USA-piechart.rpt", false, "Graph1", ChartKind.Pie, ChartStacking.None)]
    [TestCase("benbrahim777__Canada-CrossTab.rpt", false, "Graph1", ChartKind.Column, ChartStacking.None)]
    [TestCase("parking__orders_bar_percentage.rpt", true, "Graph1", ChartKind.Column, ChartStacking.PercentStacked)]
    [TestCase("parking__orders_area.rpt", true, "Graph1", ChartKind.Area, ChartStacking.None)]
    [TestCase("parking__orders_doughnut.rpt", true, "Graph1", ChartKind.Doughnut, ChartStacking.None)]
    public void ChartStyle_IsTheRuntimes(string file, bool external, string name, ChartKind kind, ChartStacking stacking)
    {
        var chart = Chart(external ? External(file) : Corpus(file), name);
        Assert.That(chart.Kind, Is.EqualTo(kind));
        Assert.That(chart.Stacking, Is.EqualTo(stacking));
    }

    // CrChartStyleTypeEnum and its subtypes, as tag-289 bytes 0 and 1 carry them. The
    // line, 3D riser and faked-3D bar values are each the runtime's for a corpus chart.
    [TestCase(1, 10, ChartKind.Line, ChartStacking.None)]
    [TestCase(5, 50, ChartKind.Column, ChartStacking.None)]
    [TestCase(0, 4, ChartKind.Column, ChartStacking.Stacked)]
    [TestCase(4, 40, ChartKind.Doughnut, ChartStacking.None)]
    [TestCase(13, 128, ChartKind.Column, ChartStacking.None)]
    public void ChartStyle_Mapping(int styleType, int subtype, ChartKind kind, ChartStacking stacking)
    {
        Assert.That(ChartDefinitionDecoder.MapStyle(styleType, subtype), Is.EqualTo((kind, stacking)));
    }

    // A tag-289 record laid out as Crystal writes it: style, subtype, eight strings, eight
    // face names, the settings block (legend shown, below the chart) and room after it.
    private static Majorsilence.Crystal.Parser.Chunks.TslvRecord DefinitionRecord(byte[] styleAndSubtype)
    {
        var bytes = new List<byte>(styleAndSubtype);
        void Text(string s)
        {
            var b = System.Text.Encoding.ASCII.GetBytes(s);
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, b.Length + 1);
            bytes.AddRange(length);
            bytes.AddRange(b);
            bytes.Add(0);
        }
        Text("Usage by Month");
        for (int i = 0; i < 7; i++) Text("");
        for (int i = 0; i < 8; i++) Text("Arial");
        bytes.AddRange(new byte[] { 0, 1, 2, 0, 1, 3, 2, 1, 0, 0, 2, 0 });
        bytes.AddRange(new byte[64]);
        return new Majorsilence.Crystal.Parser.Chunks.TslvRecord { Tag = 289, Data = [.. bytes] };
    }

    // A subtype of 128 or more takes two bytes, the first with its high bit set: a dual-axis
    // bar chart's 1000 is 0x83 0xE8, a Gantt chart's 130 is 0x80 0x82. The strings start after
    // it. Read as one byte, the title was looked for a byte early and the whole definition
    // was dropped: the chart lost its legend, gridlines, axis titles and bold title.
    [TestCase(new byte[] { 0, 0x83, 0xE8 }, 1000)]
    [TestCase(new byte[] { 13, 0x80, 0x82 }, 130)]
    [TestCase(new byte[] { 0, 3 }, 3)]
    public void ASubtypeOfTwoBytes_IsReadAndTheDefinitionAfterIt(byte[] head, int subtype)
    {
        var definition = ChartDefinitionDecoder.Decode(DefinitionRecord(head));
        Assert.That(definition, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(definition!.Subtype, Is.EqualTo(subtype));
            Assert.That(definition.Title, Is.EqualTo("Usage by Month"));
            Assert.That(definition.ShowLegend, Is.True);
            Assert.That(definition.LegendPosition, Is.EqualTo(ChartLegendPosition.Bottom));
        });
    }

    // A dual-axis bar chart's subtypes are the single-axis ones plus 1000: 1000 is side by side.
    [TestCase(1000, ChartStacking.None)]
    [TestCase(1001, ChartStacking.Stacked)]
    [TestCase(1002, ChartStacking.PercentStacked)]
    public void ADualAxisBarChart_StacksAsItsSingleAxisSubtype(int subtype, ChartStacking stacking)
    {
        Assert.That(ChartDefinitionDecoder.MapStyle(0, subtype), Is.EqualTo((ChartKind.Column, stacking)));
    }

    // ---------------------------------------------------------------------------------
    // Parser: text, legend and gridlines
    // ---------------------------------------------------------------------------------

    [Test]
    public void CrossTabChart_HasItsTitleAxisTitlesLegendAndGridlines()
    {
        var chart = Chart(Corpus("benbrahim777__Canada-CrossTab.rpt"), "Graph1");
        Assert.Multiple(() =>
        {
            Assert.That(chart.Title, Is.EqualTo("Sales by Product Type and Province"));
            Assert.That(chart.CategoryAxisTitle, Is.EqualTo("Product Type Name"));
            Assert.That(chart.ValueAxisTitle, Is.EqualTo("Sum of Order Amount"));
            Assert.That(chart.ShowLegend, Is.True);
            Assert.That(chart.LegendPosition, Is.EqualTo(ChartLegendPosition.Right));
            // The runtime: AxisYGridLine major, GroupAxisXGridLine none.
            Assert.That(chart.ValueAxisGridLines, Is.True);
            Assert.That(chart.CategoryAxisGridLines, Is.False);
        });
    }

    [Test]
    public void ChartWithItsLegendTurnedOff_HasNone()
    {
        Assert.That(Chart(Corpus("benbrahim777__Top5USA-piechart.rpt"), "Chart1").ShowLegend, Is.False);
        Assert.That(Chart(External("parking__orders_legend_off.rpt"), "Graph1").ShowLegend, Is.False);
    }

    [Test]
    public void LegendPosition_IsRead()
    {
        Assert.That(Chart(External("parking__orders_legend_left.rpt"), "Graph1").LegendPosition,
            Is.EqualTo(ChartLegendPosition.Left));
        Assert.That(Chart(External("parking__orders_legend_right.rpt"), "Graph1").LegendPosition,
            Is.EqualTo(ChartLegendPosition.Right));
    }

    [Test]
    public void GroupAxisGridlines_AreRead()
    {
        // The runtime: GroupAxisXGridLine both, AxisYGridLine both.
        var chart = Chart(External("parking__orders_legend_left.rpt"), "Graph1");
        Assert.That(chart.CategoryAxisGridLines, Is.True);
        Assert.That(chart.ValueAxisGridLines, Is.True);
    }

    // A chart over the report's groups with its axis titles turned off carries no
    // group-by string of its own; it charts the report's group, which is what the
    // runtime's ConditionFields reports ({region.name}). It used to be dropped.
    [Test]
    public void GroupChartWithoutAxisTitles_ChartsTheReportsGroup()
    {
        var chart = Chart(External("meridian_sales__03_sales_by_region_rep.rpt"), "RegionRevenueChart");
        Assert.That(chart.CategoryFields, Is.EqualTo(new[] { "name" }));
        Assert.That(chart.SeriesField, Is.EqualTo("line_amount"));
        Assert.That(chart.CategoryAxisTitle, Is.Empty);
    }

    // ---------------------------------------------------------------------------------
    // Parser: text faces, weights and sizes
    // ---------------------------------------------------------------------------------

    // Crystal's own PDF export of Canada-CrossTab draws the title in Arial Bold at 13.4pt,
    // the axis titles in Arial Bold at 7.4pt and the labels and legend in Arial at 6.8pt.
    [Test]
    public void CrossTabChart_TextIsCrystalsSizeAndWeight()
    {
        var chart = Chart(Corpus("benbrahim777__Canada-CrossTab.rpt"), "Graph1");
        Assert.Multiple(() =>
        {
            Assert.That(chart.TitleFont.Name, Is.EqualTo("Arial"));
            Assert.That(chart.TitleFont.SizePt, Is.EqualTo(13.5).Within(0.2));
            Assert.That(chart.TitleFont.Bold, Is.True);
            Assert.That(chart.CategoryAxisTitleFont.SizePt, Is.EqualTo(7.5).Within(0.2));
            Assert.That(chart.CategoryAxisTitleFont.Bold, Is.True);
            Assert.That(chart.ValueAxisTitleFont.Bold, Is.True);
            Assert.That(chart.CategoryLabelFont.SizePt, Is.EqualTo(6.8).Within(0.2));
            Assert.That(chart.CategoryLabelFont.Bold, Is.False);
            Assert.That(chart.ValueLabelFont.SizePt, Is.EqualTo(6.8).Within(0.2));
            Assert.That(chart.LegendFont.SizePt, Is.EqualTo(6.8).Within(0.2));
            Assert.That(chart.LegendFont.Bold, Is.False);
        });
    }

    // The older template's chart, as Crystal draws it in Top5-Canadian-Customers: a bold
    // 16.3pt title and plain axis titles and labels at 11.6pt, on a chart 252pt tall.
    [Test]
    public void OlderTemplateChart_TextScalesWithItsHeight()
    {
        var chart = Chart(Corpus("benbrahim777__Top5-Canadian-Customers.rpt"), "Chart1");
        Assert.Multiple(() =>
        {
            Assert.That(chart.TitleFont.SizePt, Is.EqualTo(16.5).Within(0.5));
            Assert.That(chart.TitleFont.Bold, Is.True);
            Assert.That(chart.CategoryAxisTitleFont.Bold, Is.False);
            Assert.That(chart.ValueAxisTitleFont.Bold, Is.False);
            Assert.That(chart.CategoryLabelFont.SizePt, Is.EqualTo(11.5).Within(0.3));
        });
    }

    // ---------------------------------------------------------------------------------
    // Parser: template streams and colours
    // ---------------------------------------------------------------------------------

    [Test]
    public void ChartIndex_CountsChartObjectsInOrder()
    {
        var charts = Charts(Corpus("benbrahim777__Top5USA-piechart.rpt"));
        Assert.That(charts.Single(c => c.Name == "Chart1").ChartIndex, Is.EqualTo(0));
        Assert.That(charts.Single(c => c.Name == "Graph1").ChartIndex, Is.EqualTo(1));
    }

    // Each storage has one template stream per tag-180 chart object; that is what pairs
    // them by order. A file where the two counts differ would pair charts with the wrong
    // templates.
    [Test]
    public void EveryChartObject_HasATemplateStream()
    {
        var dir = Path.GetDirectoryName(Corpus("x"))!;
        Assume.That(Directory.Exists(dir), Is.True, "run scripts/download-test-rpts.sh");
        int checkedFiles = 0;
        foreach (var path in Directory.EnumerateFiles(dir, "*.rpt"))
        {
            var result = RptParser.Parse(path);
            if (!result.Success) continue;
            int objects = result.RawChunks.Count(r => r.Tag == 180);
            using var ole = OleReader.Open(path);
            int streams = ole.ListStreamNames().Count(n => n.StartsWith("CHART ", StringComparison.Ordinal));
            Assert.That(streams, Is.EqualTo(objects), Path.GetFileName(path));
            if (objects > 0) checkedFiles++;
        }
        Assert.That(checkedFiles, Is.GreaterThan(0));
    }

    // The fills Crystal's PDF export draws for Canada-CrossTab's eight bars, in order.
    [Test]
    public void CurrentTemplate_PaletteIsTheColoursCrystalDraws()
    {
        var chart = Chart(Corpus("benbrahim777__Canada-CrossTab.rpt"), "Graph1");
        Assert.That(chart.ColorByCategory, Is.True);
        Assert.That(chart.Palette.Take(8), Is.EqualTo(new[]
        {
            "#3A6598", "#EFA252", "#009470", "#DD581F", "#A22D62", "#FECE60", "#27758B", "#DA7062"
        }));
    }

    // The chart is drawn in those colours, in order: the engine's Custom palette, listed.
    // Without a palette to go on, the engine's own is left to draw it.
    [Test]
    public void TheTemplatesColours_AreTheChartsPalette()
    {
        var doc = Convert(Corpus("benbrahim777__Canada-CrossTab.rpt"));
        var chart = RdlChart(doc, "Graph1");
        var older = RdlChart(Convert(Corpus("benbrahim777__Top5USA-piechart.rpt")), "Chart1");
        Assert.Multiple(() =>
        {
            Assert.That(chart.Element(Rdl + "Palette")?.Value, Is.EqualTo("Custom"));
            Assert.That(chart.Element(Rdl + "CustomPaletteColors")?.Elements(Rdl + "CustomPaletteColor").Select(e => e.Value).Take(3),
                Is.EqualTo(new[] { "#3A6598", "#EFA252", "#009470" }));
            Assert.That(older.Element(Rdl + "Palette"), Is.Null);
        });
    }

    // The older template draws every bar in one shaded blue (Top5-Canadian-Customers'
    // Chart1), while its colour list starts with maroon: the list is not what it draws.
    [Test]
    public void OlderTemplate_PaletteIsNotUsed()
    {
        var chart = Chart(Corpus("benbrahim777__Top5USA-piechart.rpt"), "Chart1");
        Assert.That(chart.ColorByCategory, Is.False);
        Assert.That(chart.Palette, Is.Empty);
    }

    // A fill with a pattern (record 0x232C) is not drawn in its colour alone: a white entry
    // with pattern 24 is drawn as a grey hatch. The palette stops before the first such fill,
    // and a chart whose first fill has one is left to the engine's palette.
    [Test]
    public void APatternedFill_EndsThePalette()
    {
        List<string> PaletteWith(params int[] patterned)
        {
            var chart = new ChartObject { Bounds = new(0, 0, 7200, 4320) };
            ChartTemplateReader.ApplyTemplate(chart, new ChartTemplateReader.Template([], ["#FFFFFF", "#303030", "#D0D0D0"], PaletteDescribesFills: true)
            {
                PatternedFills = patterned.ToHashSet()
            });
            Assert.That(chart.ColorByCategory, Is.True);
            return chart.Palette;
        }
        Assert.Multiple(() =>
        {
            Assert.That(PaletteWith(), Is.EqualTo(new[] { "#FFFFFF", "#303030", "#D0D0D0" }));
            Assert.That(PaletteWith(2), Is.EqualTo(new[] { "#FFFFFF", "#303030" }));
            Assert.That(PaletteWith(0), Is.Empty);
        });
    }

    // Setting a chart's title to 12pt through the runtime's object model stored 1820 in the
    // template on a 216pt-tall chart: the size is a fraction of the chart's height.
    [Test]
    public void TemplateTextHeight_IsAFractionOfTheChartsHeight()
    {
        var chart = new ChartObject { Bounds = new(0, 0, 7200, 4320) };
        var template = new ChartTemplateReader.Template(
            new Dictionary<int, int> { [ChartTemplateReader.TitleText] = 1820 }, [], PaletteDescribesFills: false);
        ChartTemplateReader.ApplyTemplate(chart, template);
        Assert.That(chart.TitleFont.SizePt, Is.EqualTo(12.0).Within(0.05));
    }

    // A template's position record (0x232E) for the plot frame (object 0x07EC): left, top,
    // right and bottom on a square of -16383 to 16383 about the chart's centre, y upwards.
    // -12944, 10097, 10222, -4832 is the frame Crystal draws from 10.5% to 81.2% of a line
    // chart's width and 19.2% to 64.7% of its height.
    [Test]
    public void TemplatePlotFrame_IsReadAsFractionsOfTheChart()
    {
        var data = new byte[0x100 + 4 + 12];
        "TIFFGRAPH"u8.CopyTo(data);
        var record = data.AsSpan(0x100);
        BinaryPrimitives.WriteUInt16LittleEndian(record, 0x232E);
        BinaryPrimitives.WriteUInt16LittleEndian(record[2..], 12);
        short[] payload = [-1, 0x07EC, -12944, 10097, 10222, -4832];
        for (int i = 0; i < payload.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(record[(4 + 2 * i)..], payload[i]);

        var frame = ChartTemplateReader.Parse(data)!.PlotFrame!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(frame.Left, Is.EqualTo(0.105).Within(0.001));
            Assert.That(frame.Top, Is.EqualTo(0.192).Within(0.001));
            Assert.That(frame.Right, Is.EqualTo(0.812).Within(0.001));
            Assert.That(frame.Bottom, Is.EqualTo(0.647).Within(0.001));
        });
    }

    // The cross-tab chart's template places its frame at -12777, 10097, 9090, -9386. The chart
    // is set for a printer, so its frame starts below its title; its group labels are turned,
    // so the frame keeps the template's bottom.
    [Test]
    public void AChartsPlotFrame_IsRead_AndWrittenAsThePlotAreasBounds()
    {
        var chart = Chart(Corpus("benbrahim777__Canada-CrossTab.rpt"), "Graph1");
        Assert.That(chart.PlotFrame, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(chart.PlotFrame!.Value.Left, Is.EqualTo(0.110).Within(0.001));
            Assert.That(chart.PlotFrame!.Value.Top, Is.EqualTo(0.192).Within(0.001));
            Assert.That(chart.PlotFrame!.Value.Right, Is.EqualTo(0.777).Within(0.001));
            Assert.That(chart.PlotFrame!.Value.Bottom, Is.EqualTo(0.786).Within(0.001));
        });

        var rdl = RdlChart(Convert(Corpus("benbrahim777__Canada-CrossTab.rpt")), "Graph1");
        Assert.Multiple(() =>
        {
            Assert.That(chart.CategoryLabelsTurned, Is.True);
            Assert.That(rdl.Element(Rdl + "PlotArea")!.Element(Rdl + "Bounds")?.Value, Is.EqualTo("11.01% 12.81% 77.74% 78.64%"));
        });
    }

    // A template's record 0x17AE for object 0x0816 says how a pie's disc is seen: tilt,
    // where the first slice starts and thickness, after its index and object id.
    [Test]
    public void TemplatePieView_IsRead()
    {
        var data = new byte[0x100 + 4 + 28];
        "TIFFGRAPH"u8.CopyTo(data);
        var record = data.AsSpan(0x100);
        BinaryPrimitives.WriteUInt16LittleEndian(record, 0x17AE);
        BinaryPrimitives.WriteUInt16LittleEndian(record[2..], 28);
        short[] payload = [-1, 0x0816, 45, 100, 700, 1, 1, 1, 70, 0, 1, 1, 5, 5];
        for (int i = 0; i < payload.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(record[(4 + 2 * i)..], payload[i]);

        Assert.That(ChartTemplateReader.Parse(data)!.PieView, Is.EqualTo((45, 100, 700)));
    }

    // Crystal lays a pie out in its template's plot frame, 84.5% of the frame's lesser side,
    // and the sales pie's template tilts it 30 degrees, 300 units thick, its first slice at
    // the top. The side is 7.84pt deep on its 360 by 216 point chart, 2.179% of its width,
    // and raises the pie by an eighth of that.
    [Test]
    public void APiesFrameAndView_AreWrittenAsItsBoundsPointWidthAndThreeDProperties()
    {
        var chart = Chart(Corpus("benbrahim777__Top5USA-piechart.rpt"), "Graph1");
        Assert.That(chart.PieView, Is.EqualTo((30, 90, 300)));

        var pie = RdlChart(Convert(Corpus("benbrahim777__Top5USA-piechart.rpt")), "Graph1");
        var view = pie.Element(Rdl + "ThreeDProperties");
        Assert.Multiple(() =>
        {
            Assert.That(pie.Element(Rdl + "PlotArea")?.Element(Rdl + "Bounds")?.Value, Is.EqualTo("1.78% 10.75% 64.51% 96.85%"));
            Assert.That(pie.Element(Rdl + "PointWidth")?.Value, Is.EqualTo("85"));
            Assert.That(view?.Element(Rdl + "Enabled")?.Value, Is.EqualTo("true"));
            Assert.That(view?.Element(Rdl + "Inclination")?.Value, Is.EqualTo("30"));
            Assert.That(view?.Element(Rdl + "Rotation")?.Value, Is.EqualTo("90"));
            Assert.That(view?.Element(Rdl + "DepthRatio")?.Value, Is.EqualTo("2.179"));
        });
    }

    // A flat pie's template (the mode split's) carries no tilt and no thickness.
    [Test]
    public void AFlatPie_IsSeenFromAbove()
    {
        var pie = Convert(External("meridian_freight__12_mode_split.rpt")).Descendants(Rdl + "Chart")
            .First(c => c.Element(Rdl + "Type")?.Value == "Pie");
        var view = pie.Element(Rdl + "ThreeDProperties");
        Assert.Multiple(() =>
        {
            Assert.That(view?.Element(Rdl + "Inclination")?.Value, Is.EqualTo("0"));
            Assert.That(view?.Element(Rdl + "DepthRatio")?.Value, Is.EqualTo("0"));
        });
    }

    // A template's position record for the legend's area (object 0x07F1), on the same square
    // as the plot frame's: -7121, -12830, 4398, -16000 is the area a line chart's legend is
    // centred on, below its plot area and to the left of the chart's middle.
    [Test]
    public void TemplateLegendArea_IsReadAsFractionsOfTheChart()
    {
        var data = new byte[0x100 + 4 + 12];
        "TIFFGRAPH"u8.CopyTo(data);
        var record = data.AsSpan(0x100);
        BinaryPrimitives.WriteUInt16LittleEndian(record, 0x232E);
        BinaryPrimitives.WriteUInt16LittleEndian(record[2..], 12);
        short[] payload = [-1, 0x07F1, -7121, -12830, 4398, -16000];
        for (int i = 0; i < payload.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(record[(4 + 2 * i)..], payload[i]);

        var template = ChartTemplateReader.Parse(data)!;
        var area = template.LegendArea!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(template.PlotFrame, Is.Null);
            Assert.That(area.Left, Is.EqualTo(0.283).Within(0.001));
            Assert.That(area.Top, Is.EqualTo(0.892).Within(0.001));
            Assert.That(area.Right, Is.EqualTo(0.634).Within(0.001));
            Assert.That(area.Bottom, Is.EqualTo(0.988).Within(0.001));
        });
    }

    // The cross-tab chart's template gives its legend the area at the chart's right edge;
    // Crystal centres the legend on it.
    [Test]
    public void AChartsLegendArea_IsRead_AndWrittenAsTheLegendsBounds()
    {
        var chart = Chart(Corpus("benbrahim777__Canada-CrossTab.rpt"), "Graph1");
        Assert.That(chart.LegendArea, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(chart.LegendArea!.Value.Left, Is.EqualTo(0.857).Within(0.001));
            Assert.That(chart.LegendArea!.Value.Top, Is.EqualTo(0.379).Within(0.001));
            Assert.That(chart.LegendArea!.Value.Right, Is.EqualTo(0.988).Within(0.001));
            Assert.That(chart.LegendArea!.Value.Bottom, Is.EqualTo(0.599).Within(0.001));
        });

        var rdl = RdlChart(Convert(Corpus("benbrahim777__Canada-CrossTab.rpt")), "Graph1");
        Assert.That(rdl.Element(Rdl + "Legend")!.Element(Rdl + "Bounds")?.Value, Is.EqualTo("85.72% 37.9% 98.83% 59.92%"));

        // Crystal's frame stands clear of the entries: 3 points at either end, 1.5 above and below.
        var style = rdl.Element(Rdl + "Legend")!.Element(Rdl + "Style")!;
        Assert.Multiple(() =>
        {
            Assert.That(style.Element(Rdl + "PaddingLeft")?.Value, Is.EqualTo("3pt"));
            Assert.That(style.Element(Rdl + "PaddingRight")?.Value, Is.EqualTo("3pt"));
            Assert.That(style.Element(Rdl + "PaddingTop")?.Value, Is.EqualTo("1.5pt"));
            Assert.That(style.Element(Rdl + "PaddingBottom")?.Value, Is.EqualTo("1.5pt"));
        });
    }

    // Crystal prints a group on a whole-number column with thousands separators and no
    // decimals, along the category axis and in the legend (2,018 for a year); a group on a
    // text column prints as it is.
    [TestCase("Int32", "Int16", true)]
    [TestCase("Int16", "Int32", true)]
    [TestCase("String", "String", false)]
    [TestCase("Float64", "Currency", false)]
    public void AWholeNumberGroupsLabels_AreGroupedInThousands(string categoryType, string seriesType, bool grouped)
    {
        var report = new ReportDefinition
        {
            Fields = [
                new DatabaseField { Name = "Period", ColumnName = "Period", DataType = categoryType },
                new DatabaseField { Name = "Year", ColumnName = "Year", DataType = seriesType },
                new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }
            ],
            Sections =
            [
                new Section { Type = SectionType.ReportHeader, HeightTwips = 4400,
                    Objects =
                    [
                        new ChartObject
                        {
                            Name = "Lines", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Line,
                            CategoryFields = ["Period", "Year"], SeriesField = "Amount", ShowLegend = true
                        }
                    ] }
            ]
        };

        var chart = RdlChart(XDocument.Parse(new RdlConverter().Convert(report)), "Lines");
        string? category = chart.Descendants(Rdl + "DynamicCategories").First().Element(Rdl + "Label")?.Value;
        string? series = chart.Descendants(Rdl + "DynamicSeries").First().Element(Rdl + "Label")?.Value;
        Assert.Multiple(() =>
        {
            Assert.That(category, Is.EqualTo(grouped ? "=Format(Fields!Period.Value, \"#,##0.##\")" : "=Fields!Period.Value"));
            Assert.That(series, Is.EqualTo(grouped ? "=Format(Fields!Year.Value, \"#,##0.##\")" : "=Fields!Year.Value"));
        });
    }

    private static ReportDefinition OrderedChartReport(GroupSortOrder category, GroupSortOrder series,
        params GroupDefinition[] groups) => new()
    {
        Fields = [
            new DatabaseField { Name = "Period", ColumnName = "Period", DataType = "String" },
            new DatabaseField { Name = "Year", ColumnName = "Year", DataType = "String" },
            new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }
        ],
        Groups = [.. groups],
        Sections =
        [
            new Section { Type = SectionType.ReportHeader, HeightTwips = 4400,
                Objects =
                [
                    new ChartObject
                    {
                        Name = "Lines", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Line, ChartIndex = 0,
                        CategoryFields = ["Period", "Year"], SeriesField = "Amount", ShowLegend = true,
                        CategoryConditions = [GroupCondition.EachValue, GroupCondition.EachValue],
                        CategorySortOrders = [category, series]
                    }
                ] }
        ]
    };

    // Crystal charts a level in original order as the records come: a category wherever its
    // value changes from one record to the next, the series in the order they first appear.
    // The chart breaks the category on the place the renderer numbers before its value, and
    // sorts both on their places.
    [Test]
    public void AChartLevelInOriginalOrder_BreaksAndSortsOnItsPlaceAmongTheRecords()
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(
            OrderedChartReport(GroupSortOrder.OriginalOrder, GroupSortOrder.OriginalOrder)));
        var chart = RdlChart(doc, "Lines");
        var category = chart.Descendants(Rdl + "DynamicCategories").First();
        var series = chart.Descendants(Rdl + "DynamicSeries").First();
        string categoryOrder = $"=Fields!{RdlConverter.ChartOrderField(0, 0)}.Value";
        string seriesOrder = $"=Fields!{RdlConverter.ChartOrderField(0, 1)}.Value";
        Assert.Multiple(() =>
        {
            Assert.That(category.Descendants(Rdl + "GroupExpression").Select(e => e.Value),
                Is.EqualTo(new[] { categoryOrder, "=Fields!Period.Value" }));
            Assert.That(category.Descendants(Rdl + "SortExpression").Select(e => e.Value), Is.EqualTo(new[] { categoryOrder }));
            Assert.That(series.Descendants(Rdl + "GroupExpression").Select(e => e.Value), Is.EqualTo(new[] { "=Fields!Year.Value" }));
            Assert.That(series.Descendants(Rdl + "SortExpression").Select(e => e.Value), Is.EqualTo(new[] { seriesOrder }));
            Assert.That(doc.Descendants(Rdl + "Field").Select(f => f.Attribute("Name")?.Value),
                Is.SupersetOf(new[] { RdlConverter.ChartOrderField(0, 0), RdlConverter.ChartOrderField(0, 1) }));
        });
    }

    // A sorted level breaks on its values, and so does one in original order where a group
    // of the report's own is in original order too: the order that leaves the records in is
    // not worked out for the chart.
    [Test]
    public void AChartLevelThatIsSorted_OrUnderAGroupInOriginalOrder_BreaksOnItsValues()
    {
        var sorted = XDocument.Parse(new RdlConverter().Convert(
            OrderedChartReport(GroupSortOrder.Ascending, GroupSortOrder.Ascending)));
        var grouped = XDocument.Parse(new RdlConverter().Convert(
            OrderedChartReport(GroupSortOrder.OriginalOrder, GroupSortOrder.OriginalOrder,
                new GroupDefinition { Level = 0, FieldName = "Year", SortOrder = GroupSortOrder.OriginalOrder })));
        Assert.Multiple(() =>
        {
            foreach (var doc in new[] { sorted, grouped })
            {
                var chart = RdlChart(doc, "Lines");
                Assert.That(chart.Descendants(Rdl + "DynamicCategories").First().Descendants(Rdl + "GroupExpression").Select(e => e.Value),
                    Is.EqualTo(new[] { "=Fields!Period.Value" }));
                Assert.That(doc.Descendants(Rdl + "Field").Select(f => f.Attribute("Name")?.Value),
                    Has.None.StartsWith("CrystalChartOrder"));
            }
            Assert.That(RdlChart(grouped, "Lines").Descendants(Rdl + "SortExpression"), Is.Empty);
        });
    }

    // Crystal charts a level in ascending or descending order in the order of its values,
    // numbers as numbers (months 3, 11, 15). Left to itself the engine ordered the categories
    // by their text (11, 15, 3) and the series as the records came.
    [TestCase(GroupSortOrder.Ascending, null)]
    [TestCase(GroupSortOrder.Descending, "Descending")]
    public void AChartLevelThatIsSorted_IsSortedOnItsValues(GroupSortOrder order, string? direction)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(OrderedChartReport(order, order)));
        var chart = RdlChart(doc, "Lines");
        Assert.Multiple(() =>
        {
            foreach (var (level, field) in new[] { ("DynamicCategories", "Period"), ("DynamicSeries", "Year") })
            {
                var sortBy = chart.Descendants(Rdl + level).Single().Descendants(Rdl + "SortBy").Single();
                Assert.That(sortBy.Element(Rdl + "SortExpression")?.Value, Is.EqualTo($"=Fields!{field}.Value"));
                Assert.That(sortBy.Element(Rdl + "Direction")?.Value, Is.EqualTo(direction));
            }
        });
    }

    // Crystal sets a legend below the chart out in a row, and one beside it in a column.
    [TestCase(ChartLegendPosition.Bottom, "Row")]
    [TestCase(ChartLegendPosition.Right, "Column")]
    [TestCase(ChartLegendPosition.Left, "Column")]
    public void ALegendBelowTheChart_IsARow(ChartLegendPosition position, string layout)
    {
        var report = new ReportDefinition
        {
            Fields = [
                new DatabaseField { Name = "Region", ColumnName = "Region", DataType = "String" },
                new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }
            ],
            Sections =
            [
                new Section { Type = SectionType.ReportHeader, HeightTwips = 4400,
                    Objects =
                    [
                        new ChartObject
                        {
                            Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
                            CategoryFields = ["Region"], SeriesField = "Amount",
                            ShowLegend = true, LegendPosition = position, ColorByCategory = true
                        }
                    ] }
            ]
        };

        var legend = RdlChart(XDocument.Parse(new RdlConverter().Convert(report)), "Bars").Element(Rdl + "Legend")!;
        Assert.Multiple(() =>
        {
            Assert.That(legend.Element(Rdl + "Layout")?.Value, Is.EqualTo(layout));
            // A row's entries are set out with Crystal's measures, which the engine has for a row.
            Assert.That(legend.Element(Rdl + "Metrics")?.Value, Is.EqualTo(layout == "Row" ? "Crystal" : null));
            Assert.That(legend.Element(Rdl + "Style")!.Element(Rdl + "PaddingLeft"), Is.Null, "no area, no room inside the frame");
            Assert.That(legend.Element(Rdl + "Bounds"), Is.Null, "no template, no area");
        });
    }

    // A report with one chart in its header, converted.
    private static XElement Converted(ChartObject chart, string? printer = null)
    {
        var report = new ReportDefinition
        {
            ReportTitle = "Charts",
            PrinterName = printer,
            Fields = [
                new DatabaseField { Name = "Region", ColumnName = "Region", DataType = "String" },
                new DatabaseField { Name = "Product", ColumnName = "Product", DataType = "String" },
                new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }
            ],
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 4400, Objects = [chart] }]
        };
        return RdlChart(XDocument.Parse(new RdlConverter().Convert(report)), chart.Name);
    }

    // A 360 by 216 point bar chart with a title, Arial 7.5pt bold group axis title and 6.8pt
    // group labels, whose template places its frame 13.5% to 86.14% of the way down.
    private static ChartObject TitledBars(bool turned = false, ChartLegendPosition legend = ChartLegendPosition.Right) => new()
    {
        Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column, CategoryFields = ["Region"], SeriesField = "Amount",
        Title = "Amount by region", CategoryAxisTitle = "Region", ShowLegend = true, LegendPosition = legend,
        TitleFont = new ChartFont { Name = "Arial", SizePt = 13.5, Bold = true },
        CategoryAxisTitleFont = new ChartFont { Name = "Arial", SizePt = 7.5, Bold = true },
        CategoryLabelFont = new ChartFont { Name = "Arial", SizePt = 6.8 },
        PlotFrame = (0.06, 0.135, 0.8175, 0.8614), TitleArea = (0.3, 0.027, 0.7, 0.0999),
        CategoryAxisTitleArea = (0.4, 0.9314, 0.47, 0.9731),
        LegendArea = legend == ChartLegendPosition.Bottom ? (0.37, 0.9064, 0.72, 0.9883) : (0.87, 0.41, 0.9883, 0.58),
        CategoryLabelsTurned = turned
    };

    // Set for a printer, Crystal lays a bar chart out again from its text: the frame starts 6.1pt
    // below the title's place; the group axis title's text ends 3.04% of the chart's height above
    // its foot, the labels 2.8pt above that, and the frame 0.91% of the chart's width above the
    // labels. With No Printer the template's frame stands.
    [TestCase("Some Printer", "6% 12.81% 81.75% 86.75%")]
    [TestCase(null, "6% 13.5% 81.75% 86.14%")]
    public void ABarChartsFrame_IsLaidOutAgainForAPrinter(string? printer, string bounds)
    {
        var chart = Converted(TitledBars(), printer);
        Assert.That(chart.Element(Rdl + "PlotArea")?.Element(Rdl + "Bounds")?.Value, Is.EqualTo(bounds));
    }

    // The group axis title is set at the chart's foot on a printer, in a place as tall as its text.
    [TestCase("Some Printer", "40% 93.08% 47% 96.96%")]
    [TestCase(null, "40% 93.14% 47% 97.31%")]
    public void ABarChartsGroupTitle_IsSetAtTheFootForAPrinter(string? printer, string bounds)
    {
        var chart = Converted(TitledBars(), printer);
        Assert.That(chart.Element(Rdl + "CategoryAxis")?.Descendants(Rdl + "Title").Single().Element(Rdl + "Bounds")?.Value,
            Is.EqualTo(bounds));
    }

    // With the legend below the chart, the group axis title ends 3.4pt above the legend's place;
    // with turned group labels the frame keeps the template's bottom.
    [Test]
    public void ABarChartsFrame_FollowsALegendBelow_AndTurnedLabelsKeepTheTemplatesBottom()
    {
        var below = Converted(TitledBars(legend: ChartLegendPosition.Bottom), "Some Printer");
        var turned = Converted(TitledBars(turned: true), "Some Printer");
        Assert.Multiple(() =>
        {
            Assert.That(below.Element(Rdl + "PlotArea")?.Element(Rdl + "Bounds")?.Value, Is.EqualTo("6% 12.81% 81.75% 78.86%"));
            Assert.That(turned.Element(Rdl + "PlotArea")?.Element(Rdl + "Bounds")?.Value, Is.EqualTo("6% 12.81% 81.75% 86.14%"));
        });
    }

    // A group label text style (record 0x2339 for object 0x07E2) with 0x40 at payload byte 24
    // is set turned: the three charts in the corpora's references whose style carries it print
    // their group labels turned, and those without it level.
    [TestCase(0x40, true)]
    [TestCase(0x00, false)]
    public void TurnedGroupLabels_AreRead(int flag, bool turned)
    {
        var data = new byte[0x100 + 4 + 48];
        "TIFFGRAPH"u8.CopyTo(data);
        var record = data.AsSpan(0x100);
        BinaryPrimitives.WriteUInt16LittleEndian(record, 0x2339);
        BinaryPrimitives.WriteUInt16LittleEndian(record[2..], 48);
        BinaryPrimitives.WriteInt16LittleEndian(record[4..], -1);
        BinaryPrimitives.WriteUInt16LittleEndian(record[6..], 0x07E2);
        BinaryPrimitives.WriteUInt16LittleEndian(record[12..], 1031);
        record[4 + 24] = (byte)flag;
        Assert.That(ChartTemplateReader.Parse(data)!.GroupLabelsTurned, Is.EqualTo(turned));
    }

    // The bars of a group share 88% of its width, each with a gap of 7.5% of its share, and
    // have no outline in the current template.
    [Test]
    public void AColumnChartsBars_AreAsWideAsCrystals_WithNoOutline()
    {
        var chart = Converted(new ChartObject { Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
            CategoryFields = ["Region"], SeriesField = "Amount", ColorByCategory = true });
        var line = Converted(new ChartObject { Name = "Line", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Line,
            CategoryFields = ["Region"], SeriesField = "Amount", ColorByCategory = true });
        Assert.Multiple(() =>
        {
            Assert.That(chart.Element(Rdl + "PointWidth")?.Value, Is.EqualTo("88"));
            Assert.That(chart.Element(Rdl + "PointGap")?.Value, Is.EqualTo("7.5"));
            Assert.That(chart.Descendants(Rdl + "DataPoint").Single().Element(Rdl + "Style")?
                .Element(Rdl + "BorderStyle")?.Element(Rdl + "Default")?.Value, Is.EqualTo("None"));
            Assert.That(chart.Element(Rdl + "ThreeDProperties"), Is.Null, "a flat chart");
            Assert.That(line.Element(Rdl + "PointWidth"), Is.Null);
        });
    }

    // A bar chart with the depth effect has a side, a top and a back wall.
    [Test]
    public void ABarChartWithTheDepthEffect_IsDrawnInDepth()
    {
        var depth = Converted(new ChartObject { Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
            CategoryFields = ["Region"], SeriesField = "Amount", DepthEffect = true }).Element(Rdl + "ThreeDProperties");
        Assert.Multiple(() =>
        {
            Assert.That(depth?.Element(Rdl + "Enabled")?.Value, Is.EqualTo("true"));
            Assert.That(depth?.Element(Rdl + "DepthRatio")?.Value, Is.EqualTo("2.25"));
        });
    }

    [TestCase(0, 0, false)]
    [TestCase(0, 2, false)]
    [TestCase(0, 3, true)]
    [TestCase(0, 5, true)]
    [TestCase(0, 1000, false)]
    [TestCase(1, 13, false)]
    public void ABarChartsDepthEffect_IsInItsSubtype(int styleType, int subtype, bool depth)
    {
        Assert.That(ChartDefinitionDecoder.IsInDepth(styleType, subtype), Is.EqualTo(depth));
    }

    // Set for a printer, a chart's frames and grid lines are about half a screen pixel wide;
    // with No Printer they are a whole one.
    [TestCase("Some Printer", "0.36pt")]
    [TestCase(null, "1pt")]
    public void AChartsLines_AreThinnerForAPrinter(string? printer, string width)
    {
        var chart = Converted(new ChartObject { Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
            CategoryFields = ["Region"], SeriesField = "Amount", ColorByCategory = true, ShowLegend = true, ValueAxisGridLines = true }, printer);
        var widths = chart.Descendants(Rdl + "BorderWidth").Select(b => b.Element(Rdl + "Default")?.Value).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(widths, Has.Count.GreaterThan(2));
            Assert.That(widths, Is.All.EqualTo(width));
        });
    }

    // A chart of a series within its groups draws a group's bars in one colour where its
    // template gives the colours to the groups; with no series there is nothing to say.
    [TestCase(true, 2, "Category")]
    [TestCase(false, 2, null)]
    [TestCase(true, 1, null)]
    public void ColoursOfTheGroups_AreWrittenAsColorBy(bool byGroup, int levels, string? colorBy)
    {
        var chart = Converted(new ChartObject { Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
            CategoryFields = levels == 2 ? ["Region", "Product"] : ["Region"], SeriesField = "Amount",
            ColorByCategory = true, ColorsByGroup = byGroup });
        Assert.That(chart.Element(Rdl + "ColorBy")?.Value, Is.EqualTo(colorBy));
    }

    [TestCase(0, true)]
    [TestCase(1, false)]
    public void WhoseTheTemplatesColoursAre_IsRead(short value, bool groups)
    {
        Assert.That(ChartTemplateReader.Parse(OneRecord(0x07F4, value))!.ColoursAreGroups, Is.EqualTo(groups));
    }

    // A template stream that holds one record.
    private static byte[] OneRecord(ushort id, params short[] payload)
    {
        var data = new byte[0x100 + 4 + (2 * payload.Length)];
        "TIFFGRAPH"u8.CopyTo(data);
        var record = data.AsSpan(0x100);
        BinaryPrimitives.WriteUInt16LittleEndian(record, id);
        BinaryPrimitives.WriteUInt16LittleEndian(record[2..], (ushort)(2 * payload.Length));
        for (int i = 0; i < payload.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(record[(4 + (2 * i))..], payload[i]);
        return data;
    }

    // A bar chart with two value axes reads its last series on the one at the right.
    [TestCase(true, 2, "LastRight")]
    [TestCase(false, 2, null)]
    [TestCase(true, 1, null)]
    public void AChartWithTwoValueAxes_ReadsItsLastSeriesAtTheRight(bool two, int levels, string? axis)
    {
        var chart = Converted(new ChartObject { Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
            CategoryFields = levels == 2 ? ["Region", "Product"] : ["Region"], SeriesField = "Amount", TwoValueAxes = two });
        Assert.That(chart.Descendants(Rdl + "ChartSeries").Single().Element(Rdl + "YAxis")?.Value, Is.EqualTo(axis));
    }

    // Crystal sets the value axis's labels flush right against the axis. A chart with a second
    // value axis keeps them centred: the engine draws that axis's labels in the same style.
    [TestCase(false, "Right")]
    [TestCase(true, null)]
    public void AValueAxissLabels_AreFlushRight(bool two, string? align)
    {
        var chart = Converted(new ChartObject { Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
            CategoryFields = ["Region", "Product"], SeriesField = "Amount", TwoValueAxes = two });
        Assert.Multiple(() =>
        {
            Assert.That(chart.Element(Rdl + "ValueAxis")!.Element(Rdl + "Axis")!.Element(Rdl + "Style")!
                .Element(Rdl + "TextAlign")?.Value, Is.EqualTo(align));
            Assert.That(chart.Element(Rdl + "CategoryAxis")!.Element(Rdl + "Axis")!.Element(Rdl + "Style")!
                .Element(Rdl + "TextAlign"), Is.Null, "the group labels stay centred under their groups");
        });
    }

    // Crystal centres the group labels between the plot area's frame and the group axis title.
    [Test]
    public void AGroupAxissLabels_AreCentredAboveItsTitle()
    {
        var chart = Converted(new ChartObject { Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
            CategoryFields = ["Region"], SeriesField = "Amount", CategoryAxisTitle = "Region" });
        Assert.Multiple(() =>
        {
            Assert.That(chart.Element(Rdl + "CategoryAxis")!.Element(Rdl + "Axis")!.Element(Rdl + "Style")!
                .Element(Rdl + "VerticalAlign")?.Value, Is.EqualTo("Middle"));
            Assert.That(chart.Element(Rdl + "ValueAxis")!.Element(Rdl + "Axis")!.Element(Rdl + "Style")!
                .Element(Rdl + "VerticalAlign"), Is.Null);
        });
    }

    [TestCase(0, 0, false)]
    [TestCase(0, 1000, true)]
    [TestCase(1, 1000, false)]
    public void ABarChartsSecondValueAxis_IsInItsSubtype(int styleType, int subtype, bool two)
    {
        Assert.That(ChartDefinitionDecoder.HasTwoValueAxes(styleType, subtype), Is.EqualTo(two));
    }

    // The template's places for the titles: the cross-tab chart's is -15500, 15500, 15500, 13111.
    // The chart is set for a printer, where Crystal sets the group axis title at its foot and
    // starts the frame below the title.
    [Test]
    public void AChartsTitles_AreWrittenWithTheirPlaces()
    {
        var chart = RdlChart(Convert(Corpus("benbrahim777__Canada-CrossTab.rpt")), "Graph1");
        Assert.Multiple(() =>
        {
            Assert.That(chart.Element(Rdl + "Title")!.Element(Rdl + "Bounds")?.Value, Is.EqualTo("2.7% 2.7% 97.3% 9.99%"));
            Assert.That(chart.Element(Rdl + "CategoryAxis")!.Descendants(Rdl + "Title").Single().Element(Rdl + "Bounds")?.Value,
                Is.EqualTo("34.58% 93.08% 61.58% 96.96%"));
            Assert.That(chart.Element(Rdl + "PlotArea")!.Element(Rdl + "Bounds")?.Value, Is.EqualTo("11.01% 12.81% 77.74% 78.64%"));
        });
    }

    // Where Crystal's template places no title, the RDL does not either.
    [Test]
    public void ATitleTheTemplateDoesNotPlace_HasNoBounds()
    {
        var chart = Converted(new ChartObject { Name = "Bars", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
            Title = "By region", CategoryFields = ["Region"], SeriesField = "Amount" });
        Assert.That(chart.Element(Rdl + "Title")!.Element(Rdl + "Bounds"), Is.Null);
    }

    // Crystal marks every series of a line chart with a small square in the series' colour;
    // a bar chart has no points to mark.
    [Test]
    public void ALineChartsPoints_AreSmallSquares()
    {
        var doc = Convert(External("meridian_executive__15_executive_dashboard.rpt"));
        var marker = RdlChart(doc, "MonthRevenueLine").Descendants(Rdl + "DataPoint").Single().Element(Rdl + "Marker");
        Assert.Multiple(() =>
        {
            Assert.That(marker?.Element(Rdl + "Type")?.Value, Is.EqualTo("Square"));
            Assert.That(marker?.Element(Rdl + "Size")?.Value, Is.EqualTo("3.75pt"));
            Assert.That(RdlChart(doc, "RegionRevenueBar").Descendants(Rdl + "Marker"), Is.Empty);
        });
    }

    // Crystal draws a line chart's lines 0.75 points wide, as heavy as its grid lines: one of
    // the engine's chart pixels, its Small line.
    [Test]
    public void ALineChartsLines_AreOnePixelWide()
    {
        var doc = Convert(External("meridian_executive__15_executive_dashboard.rpt"));
        Assert.Multiple(() =>
        {
            Assert.That(RdlChart(doc, "MonthRevenueLine").Descendants(Rdl + "ChartSeries").Single().Element(Rdl + "LineSize")?.Value,
                Is.EqualTo("Small"));
            Assert.That(RdlChart(doc, "RegionRevenueBar").Descendants(Rdl + "LineSize"), Is.Empty);
        });
    }

    // Crystal draws a chart's plot frame, grid lines and legend frame one screen pixel wide;
    // 1pt is the width the engine draws as one.
    [Test]
    public void AChartsFramesAndGridLines_AreOnePixelWide()
    {
        var doc = Convert(External("meridian_executive__15_executive_dashboard.rpt"));
        var chart = RdlChart(doc, "MonthRevenueLine");
        var widths = chart.Descendants(Rdl + "BorderWidth").Select(b => b.Element(Rdl + "Default")?.Value).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(chart.Element(Rdl + "PlotArea")?.Descendants(Rdl + "BorderWidth"), Is.Not.Empty);
            Assert.That(widths, Is.All.EqualTo("1pt"));
        });
    }

    // What a chart prints at each data point is the byte 28 before the definition's two
    // further face names, and its number format the next: a chart and its copy set to show
    // values differ only there, for a bar chart and a pie alike.
    [TestCase("synthetic__chart_datalabel_bar_control.rpt", ChartDataPoints.None)]
    [TestCase("synthetic__chart_datalabel_bar_showvalue.rpt", ChartDataPoints.Value)]
    [TestCase("synthetic__chart_pie_control.rpt", ChartDataPoints.None)]
    [TestCase("synthetic__chart_datalabel_pie_showvalue.rpt", ChartDataPoints.Value)]
    public void WhatAChartPrintsAtItsPoints_IsRead(string file, ChartDataPoints points)
    {
        var chart = Charts(External(file)).Single();
        Assert.That(chart.DataPoints, Is.EqualTo(points));
        Assert.That(chart.DataPointFormat, Is.EqualTo("#,##0"));
    }

    // Crystal prints the values of a bar chart set to show them centred in each bar, in the
    // chart's number format for them; a chart that shows none has no data label.
    [Test]
    public void AChartsValues_AreLabelsCentredInTheBars()
    {
        var shown = RdlChart(Convert(External("synthetic__chart_datalabel_bar_showvalue.rpt")), "Graph1");
        var hidden = RdlChart(Convert(External("synthetic__chart_datalabel_bar_control.rpt")), "Graph1");
        var label = shown.Descendants(Rdl + "DataPoint").Single().Element(Rdl + "DataLabel");
        Assert.Multiple(() =>
        {
            Assert.That(label?.Element(Rdl + "Visible")?.Value, Is.EqualTo("true"));
            Assert.That(label?.Element(Rdl + "Position")?.Value, Is.EqualTo("Center"));
            Assert.That(label?.Element(Rdl + "Style")?.Element(Rdl + "Format")?.Value, Is.EqualTo("#,##0"));
            Assert.That(label?.Element(Rdl + "Style")?.Element(Rdl + "VerticalAlign")?.Value, Is.EqualTo("Middle"));
            Assert.That(hidden.Descendants(Rdl + "DataLabel"), Is.Empty);
        });
    }

    // ---------------------------------------------------------------------------------
    // Converter
    // ---------------------------------------------------------------------------------

    private static XDocument Convert(string path)
    {
        Assume.That(File.Exists(path), Is.True, $"{Path.GetFileName(path)} not found — run scripts/download-test-rpts.sh");
        return XDocument.Parse(new RdlConverter().Convert(RptParser.Parse(path).Report!));
    }

    private static XElement RdlChart(XDocument doc, string name) =>
        doc.Descendants(Rdl + "Chart").Single(c => (string?)c.Attribute("Name") == name);

    // The report-footer pie was dropped outright: a report footer with a details table is
    // joined into the table's footer as text only, and only subreports were routed past it.
    [Test]
    public void ReportFooterChart_IsEmitted()
    {
        var doc = Convert(Corpus("benbrahim777__Top5USA-piechart.rpt"));
        var pie = RdlChart(doc, "Graph1");
        Assert.That(pie.Element(Rdl + "Type")?.Value, Is.EqualTo("Pie"));
        Assert.That(pie.Descendants(Rdl + "Caption").First().Value, Is.EqualTo("Top 5 Customers Percentage of Total Orders"));
    }

    // Two charts over the same field must not declare the same grouping name: the engine
    // rejects the report ("Duplicate Grouping name").
    [Test]
    public void TwoChartsOverOneField_HaveDistinctGroupingNames()
    {
        var doc = Convert(Corpus("benbrahim777__Top5USA-piechart.rpt"));
        var names = doc.Descendants(Rdl + "Grouping").Select(g => (string?)g.Attribute("Name")).ToList();
        Assert.That(names, Is.Unique);
    }

    // The engine draws a pie per category with the series as slices; Crystal's one pie of
    // groups is therefore the group field as the series, with no categories.
    [Test]
    public void Pie_SlicesAreTheSeries()
    {
        var pie = RdlChart(Convert(Corpus("benbrahim777__Top5USA-piechart.rpt")), "Graph1");
        Assert.That(pie.Element(Rdl + "CategoryGroupings"), Is.Null);
        Assert.That(pie.Descendants(Rdl + "DynamicSeries").Single()
            .Descendants(Rdl + "GroupExpression").Single().Value, Is.EqualTo("=Fields!Customer_Name.Value"));
        Assert.That(pie.Element(Rdl + "Legend")?.Element(Rdl + "Visible")?.Value, Is.EqualTo("true"));
        Assert.That(pie.Element(Rdl + "CategoryAxis"), Is.Null, "a pie has no axes");
    }

    // The engine draws a doughnut's hole in the plot area's style and skips it without one,
    // so the slices met in the middle. A pie has no hole: its plot area only says where it goes.
    [Test]
    public void Doughnut_HasAPlotAreaForItsHole()
    {
        var ring = RdlChart(Convert(External("parking__orders_doughnut.rpt")), "Graph1");
        Assert.That(ring.Element(Rdl + "PlotArea")?.Element(Rdl + "Style")?.Element(Rdl + "BackgroundColor")?.Value,
            Is.EqualTo("White"));

        var pie = RdlChart(Convert(Corpus("benbrahim777__Top5USA-piechart.rpt")), "Graph1");
        Assert.That(pie.Element(Rdl + "PlotArea")?.Element(Rdl + "Style"), Is.Null);
    }

    // A chart over a top-N group charts the report's N groups in rank order.
    [Test]
    public void ChartOverTopNGroup_IsFilteredAndSortedByRank()
    {
        var pie = RdlChart(Convert(Corpus("benbrahim777__Top5USA-piechart.rpt")), "Graph1");
        var filter = pie.Element(Rdl + "Filters")?.Element(Rdl + "Filter");
        Assert.That(filter, Is.Not.Null);
        Assert.That(filter!.Element(Rdl + "FilterExpression")!.Value, Does.Contain("CrystalTopNRank"));
        Assert.That(filter.Descendants(Rdl + "FilterValue").Single().Value, Is.EqualTo("=5"));
        Assert.That(pie.Descendants(Rdl + "SortExpression").Single().Value, Does.Match(@"^=Fields!CrystalTopNRank\d+\.Value$"));
    }

    // Crystal colours each bar of Canada-CrossTab's one-series chart differently and lists
    // the bars in its legend. The engine colours and lists series, so the category is the
    // series too, stacked so each bar keeps its full width.
    [Test]
    public void ColourByCategoryBars_AreSeriesAndStacked()
    {
        var chart = RdlChart(Convert(Corpus("benbrahim777__Canada-CrossTab.rpt")), "Graph1");
        Assert.Multiple(() =>
        {
            Assert.That(chart.Element(Rdl + "Type")?.Value, Is.EqualTo("Column"));
            Assert.That(chart.Element(Rdl + "Subtype")?.Value, Is.EqualTo("Stacked"));
            Assert.That(chart.Descendants(Rdl + "DynamicCategories").Single()
                .Descendants(Rdl + "GroupExpression").Single().Value, Is.EqualTo("=Fields!Product_Type_Name.Value"));
            Assert.That(chart.Descendants(Rdl + "DynamicSeries").Single()
                .Descendants(Rdl + "GroupExpression").Single().Value, Is.EqualTo("=Fields!Product_Type_Name.Value"));
            Assert.That(chart.Element(Rdl + "Legend")?.Element(Rdl + "Position")?.Value, Is.EqualTo("RightCenter"));
        });
    }

    [Test]
    public void AxisChart_HasAxesWithCrystalsTitlesAndText()
    {
        var chart = RdlChart(Convert(Corpus("benbrahim777__Canada-CrossTab.rpt")), "Graph1");
        var title = chart.Element(Rdl + "Title")!;
        var category = chart.Element(Rdl + "CategoryAxis")!.Element(Rdl + "Axis")!;
        var value = chart.Element(Rdl + "ValueAxis")!.Element(Rdl + "Axis")!;
        Assert.Multiple(() =>
        {
            Assert.That(title.Element(Rdl + "Style")!.Element(Rdl + "FontSize")!.Value, Is.EqualTo("13.5pt"));
            Assert.That(title.Element(Rdl + "Style")!.Element(Rdl + "FontWeight")!.Value, Is.EqualTo("Bold"));
            Assert.That(category.Element(Rdl + "Title")!.Element(Rdl + "Caption")!.Value, Is.EqualTo("Product Type Name"));
            Assert.That(value.Element(Rdl + "Title")!.Element(Rdl + "Caption")!.Value, Is.EqualTo("Sum of Order Amount"));
            Assert.That(value.Element(Rdl + "Title")!.Element(Rdl + "Style")!.Element(Rdl + "WritingMode")!.Value, Is.EqualTo("tb-rl"));
            Assert.That(value.Element(Rdl + "MajorGridLines")!.Element(Rdl + "ShowGridLines")!.Value, Is.EqualTo("true"));
            Assert.That(category.Element(Rdl + "MajorGridLines"), Is.Null);
            Assert.That(category.Element(Rdl + "Style")!.Element(Rdl + "FontSize")!.Value, Is.EqualTo("6.8pt"));
        });
    }

    // Crystal picks a value axis's ends and interval from the data (241 runs 0 to 280 by 40);
    // the value axis asks the engine for that scale, the category axis has none to ask for.
    [Test]
    public void AChartsValueAxis_AsksForCrystalsScale()
    {
        var chart = RdlChart(Convert(Corpus("benbrahim777__Canada-CrossTab.rpt")), "Graph1");
        Assert.Multiple(() =>
        {
            Assert.That(chart.Element(Rdl + "ValueAxis")!.Element(Rdl + "Axis")!.Element(Rdl + "Scale")?.Value, Is.EqualTo("Crystal"));
            Assert.That(chart.Element(Rdl + "CategoryAxis")!.Element(Rdl + "Axis")!.Element(Rdl + "Scale"), Is.Null);
        });
    }

    // A one-series chart in the older template stays one series: Crystal draws all its bars
    // in one colour and no legend.
    [Test]
    public void OlderTemplateChart_StaysOneSeries()
    {
        var chart = RdlChart(Convert(Corpus("benbrahim777__Top5USA-piechart.rpt")), "Chart1");
        Assert.That(chart.Element(Rdl + "SeriesGroupings"), Is.Null);
        Assert.That(chart.Element(Rdl + "Legend"), Is.Null);
    }

    // A chart's second group-by is Crystal's "subdivided by": a bar for each of its values
    // within each value of the first, listed in the legend. Written as a second category,
    // the engine drew no bars at all.
    [Test]
    public void AChartsSecondGroupBy_IsItsSeries()
    {
        var report = new ReportDefinition
        {
            ReportTitle = "Usage",
            Fields = [
                new DatabaseField { Name = "Month", ColumnName = "Month", DataType = "Int32" },
                new DatabaseField { Name = "Year", ColumnName = "Year", DataType = "Int32" },
                new DatabaseField { Name = "Used", ColumnName = "Used", DataType = "Float64" }
            ],
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 4400, Objects = [
                new ChartObject
                {
                    Name = "Usage", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Column,
                    CategoryFields = ["Month", "Year"], SeriesField = "Used", ShowLegend = true
                }] }]
        };

        var chart = RdlChart(XDocument.Parse(new RdlConverter().Convert(report)), "Usage");
        var categories = chart.Element(Rdl + "CategoryGroupings")!.Elements(Rdl + "CategoryGrouping").ToList();
        var series = chart.Element(Rdl + "SeriesGroupings")?.Descendants(Rdl + "GroupExpression").Single().Value;

        Assert.Multiple(() =>
        {
            Assert.That(categories, Has.Count.EqualTo(1));
            Assert.That(categories[0].Descendants(Rdl + "GroupExpression").Single().Value, Is.EqualTo("=Fields!Month.Value"));
            Assert.That(series, Is.EqualTo("=Fields!Year.Value"));
            Assert.That(chart.Element(Rdl + "Legend"), Is.Not.Null);
        });
    }

    // Everything above is written in elements the engine knows: it loads both reports with
    // nothing it reports at warning level or above.
    [TestCase("benbrahim777__Top5USA-piechart.rpt")]
    [TestCase("benbrahim777__Canada-CrossTab.rpt")]
    public async Task ConvertedCharts_LoadInTheEngine(string file)
    {
        var doc = Convert(Corpus(file));
        var parser = new RDLParser(doc.ToString()) { SkipDatabaseSchemaValidation = true };
        Report report = await parser.Parse();
        var errors = (report.ErrorItems?.Cast<string>() ?? [])
            .Where(m => !System.Text.RegularExpressions.Regex.IsMatch(m, @"^[^:\r\n]{1,40}:\s*[0-3]\s*-\s"))
            .ToList();
        Assert.That(errors, Is.Empty, string.Join(" | ", errors));
    }

    [Test]
    public void SyntheticChart_WithEveryPartSet_LoadsInTheEngine()
    {
        var report = new ReportDefinition
        {
            ReportTitle = "Charts",
            Fields = [
                new DatabaseField { Name = "Region", ColumnName = "Region", DataType = "String" },
                new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }
            ],
            Sections =
            [
                new Section { Type = SectionType.ReportHeader, HeightTwips = 4400,
                    Objects =
                    [
                        new ChartObject
                        {
                            Name = "Bars", Bounds = new(0, 0, 7200, 4320), Title = "By region",
                            Kind = ChartKind.Column, Stacking = ChartStacking.None,
                            CategoryFields = ["Region"], SeriesField = "Amount",
                            CategoryAxisTitle = "Region", ValueAxisTitle = "Sum of Amount",
                            ShowLegend = true, LegendPosition = ChartLegendPosition.Bottom,
                            ValueAxisGridLines = true, CategoryAxisGridLines = true,
                            TitleFont = new ChartFont { Name = "Arial", SizePt = 13.5, Bold = true, Italic = true },
                            Palette = ["#3A6598"], ColorByCategory = true
                        },
                        new ChartObject
                        {
                            Name = "Ring", Bounds = new(7200, 0, 4320, 4320), Title = "Share",
                            Kind = ChartKind.Doughnut, CategoryFields = ["Region"], SeriesField = "Amount",
                            ShowLegend = true
                        }
                    ] }
            ]
        };

        string rdl = new RdlConverter().Convert(report);
        var parser = new RDLParser(rdl) { SkipDatabaseSchemaValidation = true };
        Report engineReport = parser.Parse().GetAwaiter().GetResult();
        var errors = (engineReport.ErrorItems?.Cast<string>() ?? [])
            .Where(m => !System.Text.RegularExpressions.Regex.IsMatch(m, @"^[^:\r\n]{1,40}:\s*[0-3]\s*-\s"))
            .ToList();
        Assert.That(errors, Is.Empty, string.Join(" | ", errors));
    }
}
