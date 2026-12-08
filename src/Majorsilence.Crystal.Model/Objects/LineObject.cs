namespace Majorsilence.Crystal.Model.Objects;

/// <summary>
/// A line or box. Crystal can draw one from its own section down into a later one: a frame
/// around two report headers, or from a group header to its footer.
/// </summary>
public abstract class ShapeObject : ReportObject
{
    /// <summary>The section the shape ends in, when it is a later one than its own; null when it ends in its own.</summary>
    public Section? EndSection { get; set; }

    /// <summary>How far down <see cref="EndSection"/> the shape ends, in twips.</summary>
    public int EndBottomTwips { get; set; }

    /// <summary>Crystal's Extend to Bottom of Section When Printing.</summary>
    public bool ExtendToBottomOfSection { get; set; }
}

/// <summary>A drawn line; maps to an RDL &lt;Line&gt; report item.</summary>
public sealed class LineObject : ShapeObject;

/// <summary>A drawn box/frame; maps to an RDL &lt;Rectangle&gt; report item.</summary>
public sealed class BoxObject : ShapeObject
{
    /// <summary>
    /// Crystal's Rounding: the width, in twips, of the ellipse each corner is a quarter of; 0 for
    /// square corners. The corner's radius along the top and bottom edges is half of it.
    /// </summary>
    public int CornerEllipseWidthTwips { get; set; }

    /// <summary>The height of that ellipse, in twips; the corner's radius down the sides is half of it.</summary>
    public int CornerEllipseHeightTwips { get; set; }
}
