using System.Buffers.Binary;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Decryption;
using Majorsilence.Crystal.Parser.OleStorage;

namespace Majorsilence.Crystal.Parser;

/// <summary>
/// Reads each chart's drawing template - the "CHART &lt;n&gt;l" streams of a report's
/// storage - for the two things the chart's definition record does not hold: the size of
/// each piece of text, and the colours the series are drawn in.
///
/// A template stream is enciphered and compressed like the Contents stream beside it (same
/// key, same per-file IV, no header of its own). Inflated, it starts "TIFFGRAPH", has a
/// 256-byte header, then little-endian records: a two-byte id, a two-byte length, the
/// payload. There is one stream per chart object, numbered in the order the report stores
/// its charts: in every corpus file the number of streams equals the number of tag-180
/// chart objects, and the graph kind each stream declares (record 0x07D1: 18 for bars, 38
/// for pies) follows the charts' own types in that order.
///
/// <para><b>Text sizes.</b> Record 0x2339 is a text style, keyed by an object id at payload
/// bytes 2-3, with its height at bytes 8-9 in 1/32767ths of the chart's height. Setting
/// a chart's title to 12pt and to 30pt through the runtime's object model stored 1820 and
/// 4550 on a 216pt-tall chart (12 x 32767 / 216 = 1820). The default 2047 is the 13.5pt
/// title Crystal's own PDF export draws, and the same 1031 is 6.8pt labels on a 216pt
/// chart and 8.1pt on a 258pt one, which is what the export draws for each. Changing one
/// text style at a time identified the ids: 0x07DF title, 0x07E2 group (category) labels,
/// 0x07E3 data (value) labels, 0x07E4 legend, 0x07E5 group title, 0x07E6 data title.</para>
///
/// <para><b>Colours.</b> Record 0x2329 for object 0x0854 is one series colour: its index at
/// payload bytes 0-1 and its red, green and blue at bytes 11, 13 and 15. In the current
/// template these are exactly the fills Crystal's export draws, in order (#3A6598, #EFA252,
/// #009470, ...), one per category of a one-series chart. In the older template every entry
/// carries a 1 at byte 4 and the list does not describe the drawing: that chart draws all
/// its bars in one shaded blue although its first entry is maroon. Such a list is not used.
/// Record 0x232C for the same object and index gives the fill's pattern at payload bytes
/// 4-5: 0 is a solid fill, and a fill with a pattern (24 is drawn as a grey diagonal hatch
/// over a white entry) is not drawn in its colour alone, so the palette stops before it.</para>
///
/// <para><b>Positions.</b> Record 0x232E places one part of the chart: an index (-1 for a
/// part there is one of) at payload bytes 0-1, the part's object id at bytes 2-3, then its
/// left, top, right and bottom as signed 16-bit values on a square of -16383 to 16383 with
/// its origin at the chart's centre and y upwards. Object 0x07EC is the frame of the plot
/// area: a line chart's -12944, 10097, 10222, -4832 is the frame Crystal's export draws from
/// 10.5% to 81.2% of the chart's width and 19.2% to 64.7% of its height. Object 0x07F1 is the
/// legend's area: Crystal draws the legend, however wide its entries make it, centred on it.
/// Objects 0x07DC, 0x07F8 and 0x07F9 are the places of the title and of the group and data axis
/// titles, which are centred on theirs.</para>
///
/// <para><b>Whose colours.</b> Record 0x07F4 is 1 where the colours are the series' and 0 where
/// they are the groups'. Of two charts of years within months, the one with a 0 is drawn with
/// every bar of a month in the month's colour and the months in its legend, and the one with a
/// 1 with the years'.</para>
///
/// <para><b>Pies.</b> Record 0x17AE for object 0x0816 says how a pie's disc is seen: its tilt in
/// degrees at payload bytes 4-5, where its first slice starts at bytes 6-7 (degrees anticlockwise
/// from three o'clock) and its thickness at bytes 8-9. A flat pie carries 0, 90, 0 and Crystal's
/// tilted pie 30, 90, 300. Changing one value at a time in a copy of a report and rendering it
/// through the runtime: the top of the disc is an ellipse whose height is its width times
/// (1 - tilt / 90), the slices run clockwise from the start, and the side below the top is
/// as deep for any tilt.</para>
/// </summary>
internal static class ChartTemplateReader
{
    private const int RecordFontStyle = 0x2339;
    private const int RecordFill = 0x2329;
    private const int RecordPosition = 0x232E;
    private const int RecordFillPattern = 0x232C;
    private const int RecordColoursAreSeries = 0x07F4;
    private const int ObjectPlotFrame = 0x07EC;
    private const int ObjectLegendArea = 0x07F1;
    private const int ObjectTitleArea = 0x07DC;
    private const int ObjectGroupTitleArea = 0x07F8;
    private const int ObjectDataTitleArea = 0x07F9;
    private const int RecordPieView = 0x17AE;
    private const int ObjectPieView = 0x0816;
    private const double PositionHalfRange = 16383.5;
    private const int ObjectSeriesFill = 0x0854;
    private const int HeightScale = 32767;
    private const int TextTurned = 0x40;

    internal const int TitleText = 0x07DF;
    internal const int GroupLabelText = 0x07E2;
    internal const int DataLabelText = 0x07E3;
    internal const int LegendText = 0x07E4;
    internal const int GroupTitleText = 0x07E5;
    internal const int DataTitleText = 0x07E6;

    internal sealed record Template(Dictionary<int, int> TextHeights, List<string> Palette, bool PaletteDescribesFills)
    {
        /// <summary>The plot area's frame as fractions of the chart from its top left corner, where the template places one.</summary>
        public (double Left, double Top, double Right, double Bottom)? PlotFrame { get; init; }

        /// <summary>The area the legend is centred on, as fractions of the chart from its top left corner.</summary>
        public (double Left, double Top, double Right, double Bottom)? LegendArea { get; init; }

        /// <summary>Whether the template gives its colours to the groups and not the series.</summary>
        public bool ColoursAreGroups { get; init; }

        /// <summary>The places of the title and of the group and data axis titles, by object, as fractions of the chart from its top left corner.</summary>
        public IReadOnlyDictionary<int, (double Left, double Top, double Right, double Bottom)> TitleAreas { get; init; }
            = new Dictionary<int, (double, double, double, double)>();

        /// <summary>A pie's tilt, start angle and thickness, where the template holds them.</summary>
        public (int Tilt, int Rotation, int Depth)? PieView { get; init; }

        /// <summary>The positions in the palette of the fills drawn with a pattern.</summary>
        public IReadOnlySet<int> PatternedFills { get; init; } = new HashSet<int>();

        /// <summary>Whether the group labels are set turned rather than level.</summary>
        public bool GroupLabelsTurned { get; init; }
    }

    /// <summary>
    /// Fills the template-held parts of each chart: its text sizes and, where the template
    /// describes them, its colours. <paramref name="storagePrefix"/> is "" for the main
    /// report and "Subdocument N/" for a subreport's own storage.
    /// </summary>
    internal static void Apply(OleReader ole, string storagePrefix, IEnumerable<ChartObject> charts,
        List<string> warnings)
    {
        var list = charts.Where(c => c.ChartIndex >= 0).ToList();
        if (list.Count == 0) return;

        List<Template?> templates;
        try
        {
            templates = ReadAll(ole, storagePrefix);
        }
        catch (Exception ex)
        {
            warnings.Add($"Chart templates could not be read ({ex.Message}); charts keep default text sizes and colours.");
            return;
        }

        foreach (var chart in list)
        {
            if (chart.ChartIndex >= templates.Count || templates[chart.ChartIndex] is not { } t)
                continue;
            ApplyTemplate(chart, t);
        }
    }

    internal static void ApplyTemplate(ChartObject chart, Template t)
    {
        chart.PlotFrame = t.PlotFrame;
        chart.LegendArea = t.LegendArea;
        chart.PieView = t.PieView;
        (double, double, double, double)? Place(int id) => t.TitleAreas.TryGetValue(id, out var area) ? area : null;
        chart.TitleArea = Place(ObjectTitleArea);
        chart.CategoryAxisTitleArea = Place(ObjectGroupTitleArea);
        chart.ValueAxisTitleArea = Place(ObjectDataTitleArea);
        chart.ColorsByGroup = t.ColoursAreGroups;
        chart.CategoryLabelsTurned = t.GroupLabelsTurned;
        double heightPt = chart.Bounds.Height / 20.0;
        void Size(ChartFont font, int id)
        {
            if (heightPt > 0 && t.TextHeights.TryGetValue(id, out int raw) && raw > 0)
                font.SizePt = Math.Round(raw * heightPt / HeightScale, 1);
        }
        Size(chart.TitleFont, TitleText);
        Size(chart.CategoryAxisTitleFont, GroupTitleText);
        Size(chart.ValueAxisTitleFont, DataTitleText);
        Size(chart.LegendFont, LegendText);
        Size(chart.CategoryLabelFont, GroupLabelText);
        Size(chart.ValueLabelFont, DataLabelText);

        if (t.PaletteDescribesFills && t.Palette.Count > 0)
        {
            chart.Palette = t.PatternedFills.Count == 0 ? t.Palette : t.Palette.Take(t.PatternedFills.Min()).ToList();
            chart.ColorByCategory = true;
        }
    }

    /// <summary>Every chart template in the storage, in chart order; null where one cannot be read.</summary>
    internal static List<Template?> ReadAll(OleReader ole, string storagePrefix)
    {
        var names = ole.EnumerateEntries(recursive: storagePrefix.Length > 0)
            .Where(e => !e.IsStorage && e.Path.StartsWith(storagePrefix, StringComparison.Ordinal))
            .Select(e => e.Path[storagePrefix.Length..])
            .Where(n => !n.Contains('/'))
            .Select(n => (Name: n, Number: StreamNumber(n)))
            .Where(x => x.Number >= 0)
            .OrderBy(x => x.Number)
            .ToList();
        if (names.Count == 0) return [];

        byte[] contents = ole.ReadStreamAt($"{storagePrefix}Contents");
        var result = new List<Template?>();
        foreach (var (name, _) in names)
        {
            try
            {
                byte[] inflated = ContentDecryptor.DecryptHeaderless(contents, ole.ReadStreamAt($"{storagePrefix}{name}"));
                result.Add(Parse(inflated));
            }
            catch
            {
                result.Add(null);
            }
        }
        return result;
    }

    // "CHART 24l" -> 24; anything else -> -1.
    private static int StreamNumber(string name)
    {
        if (!name.StartsWith("CHART ", StringComparison.Ordinal) || !name.EndsWith('l')) return -1;
        return int.TryParse(name.AsSpan(6, name.Length - 7), out int n) ? n : -1;
    }

    // A template position as a fraction of the chart from its left edge, and from its top.
    private static double Across(short x) => (x + PositionHalfRange) / (2 * PositionHalfRange);
    private static double Down(short y) => (PositionHalfRange - y) / (2 * PositionHalfRange);

    internal static Template? Parse(byte[] data)
    {
        if (data.Length < 0x104 || !data.AsSpan(0, 9).SequenceEqual("TIFFGRAPH"u8)) return null;

        var heights = new Dictionary<int, int>();
        var fills = new SortedDictionary<int, string>();
        (double Left, double Top, double Right, double Bottom)? plotFrame = null, legendArea = null;
        (int Tilt, int Rotation, int Depth)? pieView = null;
        bool flagged = false, coloursAreGroups = false, groupLabelsTurned = false;
        var titleAreas = new Dictionary<int, (double, double, double, double)>();
        var patterned = new HashSet<int>();
        int off = 0x100;
        while (off + 4 <= data.Length)
        {
            int id = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(off));
            int len = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(off + 2));
            if (off + 4 + len > data.Length) break;
            var p = data.AsSpan(off + 4, len);

            if (id == RecordFontStyle && len >= 10 && p[0] == 0xFF && p[1] == 0xFF)
            {
                int obj = BinaryPrimitives.ReadUInt16LittleEndian(p[2..]);
                heights.TryAdd(obj, BinaryPrimitives.ReadUInt16LittleEndian(p[8..]));
                if (obj == GroupLabelText && len >= 26 && (p[24] & TextTurned) != 0)
                    groupLabelsTurned = true;
            }
            else if (id == RecordFill && len == 16 && BinaryPrimitives.ReadUInt16LittleEndian(p[2..]) == ObjectSeriesFill)
            {
                int index = BinaryPrimitives.ReadUInt16LittleEndian(p);
                fills.TryAdd(index, $"#{p[11]:X2}{p[13]:X2}{p[15]:X2}");
                if (p[4] != 0) flagged = true;
            }
            else if (id == RecordFillPattern && len >= 6 && BinaryPrimitives.ReadUInt16LittleEndian(p[2..]) == ObjectSeriesFill
                && BinaryPrimitives.ReadUInt16LittleEndian(p[4..]) != 0)
            {
                patterned.Add(BinaryPrimitives.ReadUInt16LittleEndian(p));
            }
            else if (id == RecordPieView && len >= 10 && pieView is null
                && BinaryPrimitives.ReadUInt16LittleEndian(p[2..]) == ObjectPieView)
            {
                pieView = (BinaryPrimitives.ReadInt16LittleEndian(p[4..]), BinaryPrimitives.ReadInt16LittleEndian(p[6..]),
                    BinaryPrimitives.ReadInt16LittleEndian(p[8..]));
            }
            else if (id == RecordColoursAreSeries && len >= 2)
            {
                coloursAreGroups = BinaryPrimitives.ReadUInt16LittleEndian(p) == 0;
            }
            else if (id == RecordPosition && len >= 12)
            {
                int obj = BinaryPrimitives.ReadUInt16LittleEndian(p[2..]);
                double left = Across(BinaryPrimitives.ReadInt16LittleEndian(p[4..])), right = Across(BinaryPrimitives.ReadInt16LittleEndian(p[8..]));
                double top = Down(BinaryPrimitives.ReadInt16LittleEndian(p[6..])), bottom = Down(BinaryPrimitives.ReadInt16LittleEndian(p[10..]));
                bool inChart = left >= 0 && left < right && right <= 1 && top >= 0 && top < bottom && bottom <= 1;
                if (obj == ObjectPlotFrame && plotFrame is null && inChart)
                    plotFrame = (left, top, right, bottom);
                else if (obj == ObjectLegendArea && legendArea is null && inChart)
                    legendArea = (left, top, right, bottom);
                else if (obj is ObjectTitleArea or ObjectGroupTitleArea or ObjectDataTitleArea && inChart)
                    titleAreas.TryAdd(obj, (left, top, right, bottom));
            }
            off += 4 + len;
        }
        return new Template(heights, fills.Values.ToList(), PaletteDescribesFills: !flagged) { PlotFrame = plotFrame, LegendArea = legendArea, PieView = pieView, PatternedFills = patterned, ColoursAreGroups = coloursAreGroups, TitleAreas = titleAreas, GroupLabelsTurned = groupLabelsTurned };
    }
}
