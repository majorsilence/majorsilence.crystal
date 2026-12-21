using Majorsilence.Crystal.Model.Fields;

namespace Majorsilence.Crystal.Model.Objects;

/// <summary>A Crystal chart/graph, mapped to an RDL &lt;Chart&gt; data region.</summary>
public sealed class ChartObject : ReportObject
{
    public string Title { get; init; } = string.Empty;

    /// <summary>Chart type; defaults to Column when the underlying byte is unrecognized.</summary>
    public ChartKind Kind { get; init; } = ChartKind.Column;

    /// <summary>
    /// Category (X) axis fields, outermost first — usually one column name (e.g.
    /// "Customer Name"), but "on change of group" charts can have multiple levels
    /// (e.g. year then month).
    /// </summary>
    public List<string> CategoryFields { get; init; } = [];

    /// <summary>
    /// The table each of <see cref="CategoryFields"/> is a column of, parallel to it; empty,
    /// or an empty name, where the file names only the column. Two tables can each have a
    /// column of the name.
    /// </summary>
    public List<string> CategoryTables { get; init; } = [];

    /// <summary>
    /// The interval each of <see cref="CategoryFields"/> breaks on when the chart has its own
    /// "on change of" ("for each week"), parallel to it; empty when it has none of its own,
    /// and EachValue for a level that is not a date.
    /// </summary>
    public List<GroupCondition> CategoryConditions { get; init; } = [];

    /// <summary>
    /// The order each of <see cref="CategoryFields"/> is charted in when the chart has its
    /// own "on change of", parallel to it; empty when it has none of its own. In original
    /// order a level breaks wherever its value changes from one record to the next, so a
    /// value that comes back later is charted again.
    /// </summary>
    public List<GroupSortOrder> CategorySortOrders { get; init; } = [];

    /// <summary>
    /// Crystal's "Use a Formula as Group Sort Order" for each of <see cref="CategoryFields"/>,
    /// parallel to it: the formula that gives the level's order, null for a level without
    /// one. When it is one of the three constants, <see cref="CategorySortOrders"/> holds it.
    /// </summary>
    public List<string?> CategorySortOrderFormulas { get; init; } = [];

    /// <summary>Summarized value field, e.g. "Order Amount".</summary>
    public string SeriesField { get; init; } = string.Empty;

    /// <summary>The table <see cref="SeriesField"/> is a column of; empty where the file names only the column.</summary>
    public string SeriesTable { get; init; } = string.Empty;

    public AggregateFunction SeriesFunction { get; init; } = AggregateFunction.Sum;

    /// <summary>
    /// How the bars, lines or areas of one category relate to each other, from the chart's
    /// subtype: side by side, stacked, or stacked to 100%. Only bar, line and area charts
    /// have a stacking; everything else is <see cref="ChartStacking.None"/>.
    /// </summary>
    public ChartStacking Stacking { get; init; } = ChartStacking.None;

    /// <summary>The category (group) axis title, empty when Crystal shows none.</summary>
    public string CategoryAxisTitle { get; init; } = string.Empty;

    /// <summary>The value (data) axis title, empty when Crystal shows none.</summary>
    public string ValueAxisTitle { get; init; } = string.Empty;

    /// <summary>Whether Crystal draws a legend, and where.</summary>
    public bool ShowLegend { get; init; }

    public ChartLegendPosition LegendPosition { get; init; } = ChartLegendPosition.Right;

    /// <summary>Major gridlines across the value axis (horizontal lines on a column chart).</summary>
    public bool ValueAxisGridLines { get; init; }

    /// <summary>
    /// Where the plot area's frame sits in the chart: its left, top, right and bottom edges as
    /// fractions of the chart's width and height from the top left corner. Null when the
    /// chart's template does not place one. A pie is laid out in its frame.
    /// </summary>
    public (double Left, double Top, double Right, double Bottom)? PlotFrame { get; set; }

    /// <summary>
    /// How a pie or doughnut is drawn, from the chart's template: the disc's tilt in degrees
    /// (0 seen from above, a flat pie), where its first slice starts in degrees anticlockwise
    /// from three o'clock (90, the top, by default), and its thickness in the template's units.
    /// Null when the template does not say.
    /// </summary>
    public (int Tilt, int Rotation, int Depth)? PieView { get; set; }

    /// <summary>
    /// The area the legend is centred on, as fractions of the chart's width and height from
    /// the top left corner. Null when the chart's template does not place one.
    /// </summary>
    public (double Left, double Top, double Right, double Bottom)? LegendArea { get; set; }

    /// <summary>Major gridlines across the category axis.</summary>
    /// <summary>Whether the chart's template sets the group labels turned, as Crystal does where they do not fit level.</summary>
    public bool CategoryLabelsTurned { get; set; }

    public bool CategoryAxisGridLines { get; init; }

    public ChartFont TitleFont { get; init; } = new();
    public ChartFont CategoryAxisTitleFont { get; init; } = new();
    public ChartFont ValueAxisTitleFont { get; init; } = new();
    public ChartFont LegendFont { get; init; } = new();
    public ChartFont CategoryLabelFont { get; init; } = new();
    public ChartFont ValueLabelFont { get; init; } = new();

    /// <summary>What Crystal prints at each bar, point or slice: nothing, its label, its value or both.</summary>
    public ChartDataPoints DataPoints { get; init; }

    /// <summary>
    /// The number format of the values <see cref="DataPoints"/> prints, as a .NET format
    /// string; null when the file does not say.
    /// </summary>
    public string? DataPointFormat { get; init; }

    /// <summary>
    /// The chart's series colours in order, as "#RRGGBB". Empty when the file does not say
    /// which colours Crystal draws. Filled from the chart's own drawing-template stream
    /// after the object itself is parsed, so it is settable.
    /// </summary>
    public List<string> Palette { get; set; } = [];

    /// <summary>
    /// Whether Crystal gives every category of a single-series chart a colour of its own and
    /// lists the categories in the legend, rather than drawing every riser in one colour.
    /// Set together with <see cref="Palette"/>.
    /// </summary>
    public bool ColorByCategory { get; set; }

    /// <summary>
    /// Whether a bar chart is drawn in depth: its bars with a side and a top, standing in front
    /// of a back wall (Crystal's "use depth effect", the bar style's subtypes 3 to 5).
    /// </summary>
    public bool DepthEffect { get; init; }

    /// <summary>
    /// Whether a bar chart has two value axes: its last series is read on one of its own at the
    /// right, the others on the one at the left.
    /// </summary>
    public bool TwoValueAxes { get; init; }

    /// <summary>
    /// Whether the chart's colours go to its groups and not its series, so that a chart with a
    /// series draws all the bars of a group in one colour and lists the groups in its legend.
    /// From the chart's template.
    /// </summary>
    public bool ColorsByGroup { get; set; }

    /// <summary>
    /// Where the title is centred, as fractions of the chart's width and height from the top left
    /// corner. Null where the chart's template does not place it.
    /// </summary>
    public (double Left, double Top, double Right, double Bottom)? TitleArea { get; set; }

    /// <summary>Where the group axis's title is centred, as <see cref="TitleArea"/> is written.</summary>
    public (double Left, double Top, double Right, double Bottom)? CategoryAxisTitleArea { get; set; }

    /// <summary>Where the data axis's title is centred, as <see cref="TitleArea"/> is written.</summary>
    public (double Left, double Top, double Right, double Bottom)? ValueAxisTitleArea { get; set; }

    /// <summary>
    /// Which chart this is among the report's charts, in the order the report stores them
    /// (0 for the first). The chart's drawing template is a stream of its own, and the
    /// streams are numbered in this same order.
    /// </summary>
    public int ChartIndex { get; init; } = -1;
}

/// <summary>Mirrors the RDL Chart Type element's valid values (case-sensitive on emission).</summary>
public enum ChartKind
{
    Column, Bar, Line, Pie, Area, Doughnut
}

public enum ChartStacking
{
    None, Stacked, PercentStacked
}

public enum ChartDataPoints
{
    None, Label, Value, LabelAndValue
}

public enum ChartLegendPosition
{
    Right, Left, Bottom
}

/// <summary>
/// One of a chart's text styles. Crystal keeps the face, weight and slant with the chart's
/// definition and the size in the chart's drawing template, where it is a fraction of the
/// chart's height; <see cref="SizePt"/> is that fraction already applied to the chart as
/// placed. Null members mean the file did not say.
/// </summary>
public sealed class ChartFont
{
    public string? Name { get; set; }
    public double? SizePt { get; set; }
    public bool Bold { get; set; }
    public bool Italic { get; set; }
}
