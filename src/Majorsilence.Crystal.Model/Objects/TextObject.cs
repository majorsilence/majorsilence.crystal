namespace Majorsilence.Crystal.Model.Objects;

public sealed class TextObject : ReportObject
{
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// The date format of each field embedded in the text that sets one, by the reference as
    /// it is written in <see cref="Text"/> without its braces ("?Sale Date"). A field put in the
    /// text more than once has each one's own format, by <see cref="FormatKey"/>.
    /// </summary>
    public Dictionary<string, string> FieldFormats { get; init; } = [];

    /// <summary>
    /// How each field embedded in the text prints a time, by the reference as
    /// <see cref="FieldFormats"/> keys it. Any field's records may hold one, whatever it is.
    /// </summary>
    public Dictionary<string, EmbeddedTime> FieldTimes { get; init; } = [];

    /// <summary>
    /// The number formats of each field embedded in the text, by the reference as
    /// <see cref="FieldFormats"/> keys it: the one a currency value takes, then the one any
    /// other number takes, each null where it cannot be expressed.
    /// </summary>
    public Dictionary<string, (string? Currency, string? Number)> FieldNumberFormats { get; init; } = [];

    /// <summary>
    /// The key of a field's format where it is in the text the <paramref name="nth"/> time,
    /// counted from 1: the reference itself for the first.
    /// </summary>
    public static string FormatKey(string reference, int nth) => nth <= 1 ? reference : $"{reference}\n{nth}";

    /// <summary>
    /// What stands in braces in <see cref="Text"/> as typed text rather than as an embedded
    /// field, without its braces: "@Pay By" typed as {@Pay By} prints as it is typed.
    /// </summary>
    public IReadOnlyCollection<string> TypedBraces { get; init; } = [];

    /// <summary>
    /// The text in pieces, each in its own font, when they are not all in one: a letterhead's
    /// bold first line over a plain address, an italic word inside a sentence. Joined, the
    /// pieces' text is <see cref="Text"/>; empty when one font covers it all.
    /// </summary>
    public IReadOnlyList<TextRun> Runs { get; set; } = [];

    /// <summary>
    /// Each paragraph's alignment and indents, by where the paragraph starts in
    /// <see cref="Text"/>, when the paragraphs that print are not all aligned alike, a centred
    /// title over a body at the left, or one of them is indented. Empty otherwise, and the
    /// object's alignment is theirs.
    /// </summary>
    public IReadOnlyList<TextParagraph> Paragraphs { get; init; } = [];

    /// <summary>
    /// How many empty paragraphs end the text. <see cref="Text"/> leaves them out, but they are
    /// lines of the block Crystal centres in the box or stands at its foot.
    /// </summary>
    public int EmptyLinesAfter { get; init; }
}

/// <summary>
/// A paragraph of a text object: where it starts in the text, its alignment and its indents.
/// The left and right indents are from the object's edges; the first line's is from the left
/// indent, and negative for a line that hangs left of the rest, as a bullet does.
/// </summary>
public sealed record TextParagraph(int Start, HorizontalAlignment Alignment)
{
    public int LeftIndentTwips { get; init; }
    public int RightIndentTwips { get; init; }
    public int FirstLineIndentTwips { get; init; }

    /// <summary>Its line spacing, as a multiple of the font's pitch: 1.0 for single.</summary>
    public double LineSpacing { get; init; } = 1.0;

    /// <summary>Whether the paragraph has any indent.</summary>
    public bool Indented => LeftIndentTwips != 0 || RightIndentTwips != 0 || FirstLineIndentTwips != 0;
}

/// <summary>
/// The time of a field embedded in a text object: its clock as a .NET format, with "tt" where the
/// AM or PM designator goes, and the designators as Crystal stores them. For a date and time,
/// what prints and in which order (0 the date and then the time, 1 the time first, 2 the date
/// alone, 3 the time alone) and what stands between the two. On the machine's formats the date
/// is the machine's short date.
/// </summary>
public sealed record EmbeddedTime(string Clock, string Am, string Pm, int Order, string Separator, bool OnMachineFormats);

/// <summary>A piece of a text object's text and the font it is in.</summary>
public sealed record TextRun(string Text, string? FontName, double? FontSize, bool Bold, bool Italic, bool Underline);
