namespace Majorsilence.Crystal.Model.Objects;

// A record so a runtime override can copy it with one property changed (RenderPrep).
public sealed record ObjectFormat
{
    public string? FontName { get; init; }
    /// <summary>
    /// Font size in points, as Crystal means it: the height of the character cell, not the
    /// em square. The two are not the same number, and the converter turns one into the
    /// other - see RdlConverter.EmPointsFor. Fractional because the file records the size in
    /// twips and half-point sizes are common.
    /// </summary>
    public double? FontSize { get; init; }
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public bool Underline { get; init; }
    public string? ForeColor { get; init; }
    public string? BackColor { get; init; }
    public HorizontalAlignment HAlign { get; init; } = HorizontalAlignment.Default;
    /// <summary>Where the object's lines stand in a box taller than they are.</summary>
    public VerticalAlignment VAlign { get; init; } = VerticalAlignment.Top;
    /// <summary>Text Rotation in degrees anticlockwise: 90 reads up the page, 270 down it, 0 across.</summary>
    public int TextRotation { get; init; }
    /// <summary>Per-edge border style codes (0 = none, 1 = single, 2 = double, 3 = dashed,
    /// 4 = dotted). A report's "underline" beneath a column label and the box around a
    /// title are these, not drawn line objects.</summary>
    public byte BorderLeft { get; init; }
    public byte BorderRight { get; init; }
    public byte BorderTop { get; init; }
    public byte BorderBottom { get; init; }
    /// <summary>Border line width in twips; 20 (1pt) is Crystal's default.</summary>
    public int BorderWidthTwips { get; init; }
    /// <summary>Border (or a line's) colour as "#RRGGBB"; null for black, the default.</summary>
    public string? BorderColor { get; init; }
    public bool DropShadow { get; init; }
    /// <summary>
    /// Crystal's "Can Grow": the object may take as many lines as its value needs instead
    /// of clipping to the height its bounds give it. Off for almost everything - 118 of the
    /// 3,191 objects in the 88 public reports - and the default of false is the one that
    /// matters, because growing an object that should not grow throws away the row height
    /// taken from its bounds. Read from the tag-253 → tag-252 object-properties record;
    /// see RptParser.ExtractObjectProps for the byte and for what the evidence does and
    /// does not cover.
    /// </summary>
    public bool CanGrow { get; init; }

    /// <summary>
    /// Crystal's "Keep Object Together": the object does not print across the end of a page.
    /// On for a new object, and for nearly every one. Read from the tag-253 → tag-252
    /// object-properties record; see RptParser.ExtractObjectProps.
    /// </summary>
    public bool KeepTogether { get; init; } = true;

    /// <summary>
    /// Crystal's "maximum number of lines" for a growing object: it grows to that many lines
    /// and no further, and the rest of its value is not printed. 0 for no limit, which is
    /// nearly every object. Read from the string format record of a field (tag-251 →
    /// tag-250 data[13..14]) and from the wrapper of a text object; see RptParser.
    /// </summary>
    public int MaxLines { get; init; }

    /// <summary>
    /// A field whose text Crystal interprets as HTML: its tags set bold, italic, fonts and line
    /// breaks, and are not printed.
    /// </summary>
    public bool InterpretsHtml { get; init; }
    public bool SuppressIfBlank { get; init; }

    /// <summary>
    /// Crystal's "Suppress If Duplicated": a field prints only when its value differs from
    /// the value it had on the record printed before. Read from the common format record;
    /// see RptParser.ExtractSuppressIfDuplicated.
    /// </summary>
    public bool SuppressIfDuplicated { get; init; }

    /// <summary>The spacing of the object's lines, as a multiple of its font's own: 1 for single.</summary>
    public double LineSpacing { get; init; } = 1.0;

    /// <summary>
    /// The format is a text object's. Crystal lays a text object's lines out on the device the
    /// report is formatted for, and a field's in twips, so the two set their first line at
    /// different depths in the same font; see RdlConverter.BaselineDropTwips.
    /// </summary>
    public bool IsTextObject { get; init; }

    /// <summary>
    /// The run that holds most of a text object's text, when it is in more than one font. The
    /// format's own font is the last run's.
    /// </summary>
    public TextRun? MainRun { get; init; }
    public string? FormatString { get; init; }

    /// <summary>
    /// How a date and time on the machine's own formats goes on after the machine's short date:
    /// the format of its separator and time. Null for any other field, and for one that prints
    /// only its date or its time.
    /// </summary>
    public string? FormatAfterMachineDate { get; init; }

    /// <summary>
    /// What a time's "tt" in <see cref="FormatString"/> prints before noon and after it, with
    /// any spaces around it, where its record holds designators other than "AM" and "PM": " am"
    /// and " pm". Null when the format has no such designators, and "tt" prints "AM" or "PM".
    /// </summary>
    public string? AmDesignator { get; init; }

    /// <inheritdoc cref="AmDesignator"/>
    public string? PmDesignator { get; init; }

    /// <summary>
    /// A date field's Date Order formula, in Crystal syntax, returning one of Crystal's date
    /// order constants: 0 year-month-day, 1 day-month-year, 2 month-day-year. Null when the
    /// field has none and its order is the one in <see cref="FormatString"/>.
    /// </summary>
    public string? DateOrderFormula { get; init; }

    /// <summary>The date's format in each of the three orders, indexed by the constant
    /// <see cref="DateOrderFormula"/> returns. Null when the field has no such formula.</summary>
    public IReadOnlyList<string>? DateFormatsByOrder { get; init; }

    /// <summary>
    /// A number's Currency Symbol formula, in Crystal syntax, giving the symbol it prints in
    /// place of the one its format holds. Null when the field has none.
    /// </summary>
    public string? CurrencySymbolFormula { get; init; }

    /// <summary>
    /// A number's Currency Symbol Type formula, in Crystal syntax, returning one of Crystal's
    /// constants: 0 no symbol, 1 fixed, 2 floating. Null when the field has none.
    /// </summary>
    public string? CurrencySymbolTypeFormula { get; init; }

    /// <summary>
    /// A field's Font Size formula, in Crystal syntax, giving the point size it prints in on
    /// each record in place of <see cref="FontSize"/>. Null when the field has none.
    /// </summary>
    public string? FontSizeFormula { get; init; }

    /// <summary>
    /// A field's Font Style formula, in Crystal syntax, returning one of Crystal's font style
    /// constants: 0 regular, 1 bold, 2 italic, 3 bold italic. Null when the field has none.
    /// </summary>
    public string? FontStyleFormula { get; init; }

    /// <summary>
    /// A field's Top and Bottom Line Style formulas, in Crystal syntax, returning one of
    /// Crystal's line style constants, the codes of <see cref="BorderTop"/>: 0 none, 1 single,
    /// 2 double, 3 dashed, 4 dotted. Null when the field has none.
    /// </summary>
    public string? BorderTopFormula { get; init; }

    /// <inheritdoc cref="BorderTopFormula"/>
    public string? BorderBottomFormula { get; init; }

    /// <summary>The symbol type the number's own format holds: 0 none, 1 fixed, 2 floating.</summary>
    public int CurrencySymbolType { get; init; }

    /// <summary>
    /// The width in twips of the box of a number whose symbol is fixed
    /// (<see cref="CurrencySymbolType"/> 1), which Crystal fills with spaces between the
    /// symbol and the number. Zero for any other field.
    /// </summary>
    public int FixedSymbolBoxTwips { get; init; }

    /// <summary>
    /// The number's format with no symbol, where its fixed symbol is set to print once on a
    /// page: Crystal's One Currency Symbol Per Page, the symbol on the first of a column's
    /// amounts alone. Null where every amount has its symbol.
    /// </summary>
    public string? FormatAfterFirstSymbol { get; init; }

    /// <summary>
    /// The number's format for each symbol type, indexed as <see cref="CurrencySymbolType"/>,
    /// with <see cref="CurrencySymbolStandIn"/> where the symbol goes when
    /// <see cref="CurrencySymbolFormula"/> gives it. Null when the field has neither formula.
    /// </summary>
    public IReadOnlyList<string>? FormatsBySymbolType { get; init; }

    /// <summary>What stands for the symbol in <see cref="FormatsBySymbolType"/>.</summary>
    public const string CurrencySymbolStandIn = "\u0001";

    /// <summary>
    /// Crystal's Highlighting Expert rules, in the order the file records them, which is the
    /// order they are tested in: the first one that matches decides the colours. Empty for
    /// almost every object - 7 of the 88 public reports carry any.
    /// </summary>
    public IReadOnlyList<ConditionalFormat> Conditions { get; init; } = [];
}

/// <summary>
/// One Highlighting Expert rule: compare the object's own value against a threshold, and if
/// it matches, use these colours instead of the object's own.
/// </summary>
/// <param name="Operator">The comparison to apply.</param>
/// <param name="Threshold">The value compared against, as the file records it.</param>
/// <param name="FontColor">Font colour when the rule matches, or null to leave it alone.</param>
/// <param name="BackColor">Background colour when it matches, or null to leave it alone.</param>
public sealed record ConditionalFormat(
    ConditionalOperator Operator, double Threshold, string? FontColor, string? BackColor);

/// <summary>
/// The two comparisons seen in either corpus. Crystal's expert offers more, and a record
/// naming one this does not recognise is dropped rather than guessed at - a rule applied
/// with the wrong comparison highlights the wrong rows, which is worse than not
/// highlighting at all.
/// </summary>
public enum ConditionalOperator { LessThan, GreaterThan }

// Crystal's horizontal alignments. Default is none set: text to the left, numbers and dates
// to the right, which is RDL's General. Justify has no RDL equivalent - the schema's
// TextAlign is General/Left/Center/Right - so the converter emits the name the target
// engine understands, and a consumer that does not know it falls back to its default.
public enum HorizontalAlignment { Default, Left, Center, Right, Justify }

/// <summary>Crystal's vertical alignments. Almost every object's is Top.</summary>
public enum VerticalAlignment { Top, Middle, Bottom }
