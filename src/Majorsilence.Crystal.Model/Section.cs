using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Model;

public sealed class Section
{
    public SectionType Type { get; init; }
    public int GroupLevel { get; init; }
    // Settable for the same reason the field data types are: a later pass refines it.
    // Free-form objects carry no position of their own, so the converter flows them
    // across the printable width and grows the band to fit the rows that produces.
    public int HeightTwips { get; set; }
    public bool Suppress { get; init; }
    public bool NewPageBefore { get; init; }
    public bool NewPageAfter { get; init; }
    public bool ResetPageNumber { get; init; }

    /// <summary>
    /// Crystal's "Print at Bottom of Page": the section prints at the foot of the page it
    /// falls on, above the page footer, and not straight under what came before it. The
    /// sections after it in its area follow it there.
    /// </summary>
    public bool PrintAtBottomOfPage { get; init; }

    /// <summary>
    /// Crystal's "Underlay Following Sections": the sections after this one print from its
    /// top rather than below it, over it, so it takes no space of its own.
    /// </summary>
    public bool Underlay { get; init; }

    /// <summary>
    /// Crystal's "Keep Together": a section that does not fit in the space left on the page
    /// starts on the next one, rather than printing what fits and the rest overleaf. On for
    /// a new section, and for all but about one section in a hundred.
    /// </summary>
    public bool KeepTogether { get; init; } = true;

    /// <summary>
    /// The Keep Together of the section's area: all of the area's sections print on one page,
    /// and start the next one together where they do not fit. Off for a new area.
    /// </summary>
    public bool AreaKeepTogether { get; init; }

    /// <summary>
    /// Crystal's "Suppress Blank Section": the section prints only when something in it does,
    /// so one with nothing in it takes no space.
    /// </summary>
    public bool SuppressBlank { get; init; }
    public bool RepeatGroupHeader { get; init; }

    /// <summary>Crystal formula text driving conditional suppression; null when suppression is static.</summary>
    public string? SuppressFormula { get; init; }

    /// <summary>Crystal formula text gating a page break before this section; null when none is attached.</summary>
    public string? NewPageBeforeFormula { get; init; }

    /// <summary>Crystal formula text gating a page break after this section; null when none is attached.</summary>
    public string? NewPageAfterFormula { get; init; }

    /// <summary>
    /// Crystal's "New Page After N Visible Records", set on the Details area: a new page
    /// after every N records that print, 0 for none.
    /// </summary>
    public int NewPageAfterRecords { get; init; }

    /// <summary>Crystal formula text giving N for <see cref="NewPageAfterRecords"/> in its place; null when none is attached.</summary>
    public string? NewPageAfterRecordsFormula { get; init; }

    /// <summary>Crystal formula text driving the section's background colour; null when none is attached.</summary>
    public string? BackColorFormula { get; init; }

    /// <summary>
    /// The section's own background colour as "#RRGGBB", or null when it has none. Drawn
    /// across the whole band, behind every object; an object's own background colour is
    /// drawn over it.
    /// </summary>
    public string? BackColor { get; init; }
    public List<ReportObject> Objects { get; init; } = [];

    /// <summary>
    /// The part of the section between two heights, as a section of its own: the objects that
    /// start there, at their distance from its top. What the section does before it prints goes
    /// with the first part and what it does after with the last.
    /// </summary>
    public Section Part(int topTwips, int bottomTwips) => new()
    {
        Type = Type,
        GroupLevel = GroupLevel,
        HeightTwips = bottomTwips - topTwips,
        Suppress = Suppress,
        SuppressFormula = SuppressFormula,
        SuppressBlank = SuppressBlank,
        NewPageBefore = NewPageBefore && topTwips == 0,
        NewPageBeforeFormula = topTwips == 0 ? NewPageBeforeFormula : null,
        NewPageAfter = NewPageAfter && bottomTwips == HeightTwips,
        NewPageAfterFormula = bottomTwips == HeightTwips ? NewPageAfterFormula : null,
        ResetPageNumber = ResetPageNumber && bottomTwips == HeightTwips,
        PrintAtBottomOfPage = PrintAtBottomOfPage,
        Underlay = Underlay,
        KeepTogether = KeepTogether,
        AreaKeepTogether = AreaKeepTogether,
        RepeatGroupHeader = RepeatGroupHeader,
        NewPageAfterRecords = NewPageAfterRecords,
        NewPageAfterRecordsFormula = NewPageAfterRecordsFormula,
        BackColor = BackColor,
        BackColorFormula = BackColorFormula,
        Objects = [.. Objects.Where(o => o.Bounds.Top >= topTwips && o.Bounds.Top < bottomTwips).Select(o => o.MovedUp(topTwips))],
    };
}
