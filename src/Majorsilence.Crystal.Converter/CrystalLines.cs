namespace Majorsilence.Crystal.Converter;

/// <summary>
/// The lines Crystal breaks a text object into, and what has the engine break it into the same.
///
/// Crystal breaks a line where its width, in GDI's hinted whole-pixel advances at the
/// resolution it formats for (GdiAdvances) and with the font's pair kerning (GdiKerning),
/// would pass the object's width rounded to whole pixels: in Arial 10pt (13 pixels) a line
/// 576 pixels wide holds text of 576 hinted pixels and breaks before a word that takes it to
/// 582. On a printer, "Total Amount" in Arial 8pt stays on one line in a box 392 pixels wide:
/// 389 kerned, 400 without. Each run is measured in its own font, and a paragraph's lines in
/// what its indents leave of the width.
///
/// The engine measures the design widths at the smaller em it draws in, and a single ratio
/// cannot turn one into the other, as each glyph is hinted its own way and a line's hinted
/// width can be a percent off the average: a letter's paragraph kept the next word on a line
/// Crystal ends before it, and every line below moved down by one. So the text is broken here
/// as Crystal breaks it, and the engine given the room that makes the same breaks: at least
/// each line's width, less than each line with the next word. Where a line and the next word
/// still fit that room, because another line needs more, the next line's first words are
/// joined by no-break spaces until they no longer fit.
///
/// The text before a paragraph's first field is known in full, and so are the breaks there.
/// What follows a field starts wherever its value ends, so the room also has to suit the text
/// after it for values of several lengths; those breaks are as likely as the room allows, not
/// certain. A text object written as html has its lines broken by the engine instead, which has
/// the values (RdlConverter.HtmlLineBreaksOf); this is for the rest, and for html in a font
/// whose widths are not held.
/// </summary>
internal sealed class CrystalLines
{
    /// <summary>A font the text is in: Crystal's size in points, and the em the engine draws it at.</summary>
    internal sealed record Font(string Family, double Size, bool Bold, bool Italic, double EmPoints);

    /// <summary>
    /// A paragraph: where it starts and ends in the text, its indents in twips as
    /// TextParagraph has them, and whether its lines are spread to both edges.
    /// </summary>
    internal sealed record Paragraph(int Start, int End, int Left, int Right, int FirstLine, bool Justified);

    /// <summary>
    /// The room the engine breaks the text in, in twips; the spaces written as no-break
    /// spaces; and the spaces a line ends at that only a line break makes.
    /// </summary>
    internal sealed record Result(double RoomTwips, IReadOnlySet<int> Joined, IReadOnlySet<int> Broken);

    // Crystal's tab stops, a quarter inch apart from the object's left edge.
    private const int TabTwips = 360;

    // Values a field might print, for the text after it: each a start of this text, from a
    // day of the month to a full name or address, so that what follows begins at many places.
    private const string StandIn = "2024 Main Street Board of the Northern District";
    private static readonly int[] StandInLengths = [2, 5, 8, 11, 14, 20, 30, 40];

    // What the engine's widths and these can differ by.
    private const double MarginTwips = 8;

    private readonly string _text;
    private readonly IReadOnlyList<Font> _fonts;
    private readonly byte[] _fontAt;
    private readonly int _dpi;
    private readonly bool _html;

    private CrystalLines(string text, IReadOnlyList<Font> fonts, byte[] fontAt, int dpi, bool html) =>
        (_text, _fonts, _fontAt, _dpi, _html) = (text, fonts, fontAt, dpi, html);

    // A line that ends where Crystal breaks the text: where it starts and ends, where the next
    // one starts, where that ends (-1 where it runs into a field), and its paragraph.
    private readonly record struct Line(int Start, int End, int NextStart, int NextEnd, Paragraph Of);

    // The width the room has to reach to hold a line Crystal prints, and what Crystal measures
    // that line at, in twips.
    private readonly record struct Fit(double At, double Crystal, double Weight);

    // A width the room has to stay under for a line to end where Crystal ends it. From Reach
    // on, not even joining the next line's words ends it there (see EndLine).
    private readonly record struct Limit(double At, double Reach, double Weight);

    /// <summary>
    /// The room and joins for a text object widthTwips wide, formatted at dpi; null where
    /// nothing in it breaks or its widths are not known. html is whether the engine is given
    /// the text as html, which can hold tabs and runs.
    /// </summary>
    internal static Result? For(string text, IReadOnlyList<Font> fonts, byte[] fontAt, IReadOnlyList<Paragraph> paragraphs,
        int widthTwips, int dpi, bool html)
    {
        var known = new CrystalLines(text, fonts, fontAt, dpi, html);
        var lines = new List<Line>();
        var fits = new List<Fit>();
        var breaks = new List<Limit>();
        var guessedFits = new List<Fit>();
        var guessedBreaks = new List<Limit>();
        foreach (var paragraph in paragraphs)
        {
            // Plain text with a tab is set by tab stops, which these widths do not follow.
            if (!html && text.IndexOf('\t', paragraph.Start, paragraph.End - paragraph.Start) >= 0)
                continue;
            int field = text.IndexOf('{', paragraph.Start, paragraph.End - paragraph.Start);
            int before = lines.Count;
            if (!known.Break(paragraph, widthTwips, field < 0 ? paragraph.End : field, lines, fits, breaks, 1))
                return null;
            for (int i = before; i < lines.Count; i++)
                breaks[i] = breaks[i] with { Reach = known.Reach(lines[i]) };
            if (field < 0)
                continue;
            foreach (int length in StandInLengths)
            {
                var (filled, font) = known.Filled(paragraph, StandIn[..length]);
                var guess = new CrystalLines(filled, fonts, font, dpi, html);
                var after = new List<Line>();
                var whole = paragraph with { Start = 0, End = filled.Length };
                var guessFits = new List<Fit>();
                var guessBreaks = new List<Limit>();
                if (!guess.Break(whole, widthTwips, filled.Length, after, guessFits, guessBreaks, 1.0 / StandInLengths.Length))
                    return null;
                // The lines that end before the field are known already.
                // Neither kind of mistake can be mended there, so a fit counts as a break does.
                guessedFits.AddRange(guessFits.Skip(lines.Count - before).Select(f => f with { Weight = f.Weight / 2 }));
                guessedBreaks.AddRange(guessBreaks.Skip(lines.Count - before));
            }
        }
        fits.AddRange(guessedFits);
        breaks.AddRange(guessedBreaks);
        if (breaks.Count == 0)
            return null;

        double room = Room(fits, breaks, guessedFits.Count == 0 ? null
            : widthTwips * fits.Sum(f => f.At) / Math.Max(1, fits.Sum(f => f.Crystal)));
        var joined = new HashSet<int>();
        var broken = new HashSet<int>();
        foreach (var line in lines)
            known.EndLine(line, room, joined, broken);
        return new Result(room, joined, broken);
    }

    // The room that makes the most breaks. A known line that ends too late can still be ended
    // by joining the words after it (EndLine); one that ends too early cannot be mended. Where
    // two rooms are as good, the one further from any line's width, or the nearer to usual,
    // the one that has the engine's widths and Crystal's agree on average, where fields leave
    // the lines a guess.
    private static double Room(List<Fit> fits, List<Limit> breaks, double? usual)
    {
        double best = 0, fewest = double.MaxValue;
        var edges = fits.Select(f => f.At).Concat(breaks.Select(b => b.At)).Concat(breaks.Select(b => b.Reach).Where(double.IsFinite))
            .SelectMany(at => new[] { at - MarginTwips, at, at + MarginTwips }).Distinct().Order().ToList();
        edges.Add(edges[^1] + 400);
        for (int i = 1; i < edges.Count; i++)
        {
            double middle = (edges[i - 1] + edges[i]) / 2;
            double room = usual is double u ? Math.Clamp(u, edges[i - 1], edges[i]) : middle;
            // A width within the margin of the room may fall either side of it.
            double wrong = fits.Sum(f => f.At - MarginTwips > middle ? 2 * f.Weight : f.At + MarginTwips > middle ? f.Weight : 0)
                + breaks.Sum(b => (b.At + MarginTwips < middle ? b.Weight : b.At - MarginTwips < middle ? b.Weight / 2 : 0)
                    * (middle < b.Reach ? 0.1 : 1))
                + (usual is double v ? 5 * Math.Abs(room - v) / v : 0);
            if (wrong < fewest - 1e-9)
                (fewest, best) = (wrong, room);
        }
        return best;
    }

    // Breaks the paragraph's text up to end, which is the paragraph's own end or its first
    // field, as Crystal does; false where a width is not known.
    private bool Break(Paragraph p, int widthTwips, int end, List<Line> lines,
        List<Fit> fits, List<Limit> breaks, double weight)
    {
        bool whole = end == p.End;
        int box = Pixels(widthTwips - p.Right);
        int start = p.Start;
        while (start < end)
        {
            int lineEnd = -1, next = start;
            bool first = start == p.Start;
            while (next <= end)
            {
                int space = next < end ? _text.IndexOf(' ', next, end - next) : -1;
                if (space < 0)
                {
                    // The word the field is in ends past it.
                    if (!whole) { next = end + 1; break; }
                    space = end;
                }
                if (CrystalPixels(p, start, space, first) is not int px)
                    return false;
                if (px > box)
                    break;
                lineEnd = space;
                next = space + 1;
            }
            // The field's word starts the line; or a word wider than the line does, which is
            // broken between its letters and says nothing of the room.
            if (lineEnd < 0)
                return true;
            if (EngineTwips(p, start, lineEnd, first) is not double width)
                return false;
            if (next > end)
            {
                fits.Add(new Fit(width, CrystalPixels(p, start, lineEnd, first)!.Value * 1440.0 / _dpi + p.Right, weight));
                if (whole && lines.Count > 0 && lines[^1].NextStart == start)
                    lines[^1] = lines[^1] with { NextEnd = lineEnd };
                return true;
            }
            int wordEnd = _text.IndexOf(' ', next, end - next);
            if (wordEnd < 0) wordEnd = end;
            if (EngineTwips(p, start, wordEnd, first) is not double withNext)
                return false;
            fits.Add(new Fit(width, CrystalPixels(p, start, lineEnd, first)!.Value * 1440.0 / _dpi + p.Right, weight));
            breaks.Add(new Limit(withNext, withNext, weight));
            if (lines.Count > 0 && lines[^1].NextStart == start)
                lines[^1] = lines[^1] with { NextEnd = lineEnd };
            // The spaces a line breaks at do not start the next one.
            int from = next;
            while (from < end - 1 && _text[from] == ' ')
                from++;
            lines.Add(new Line(start, lineEnd, from, -1, p));
            start = from;
        }
        return true;
    }

    // The room up to which a known line can be made to end where Crystal ends it: any, where a
    // line break can end it; in a justified paragraph, whose line before one would not be
    // spread, as much as the line takes with all that is known of the next one joined to it.
    private double Reach(Line line) =>
        line.Of.Justified ? Joins(line).Select(j => j.Width).LastOrDefault() : double.PositiveInfinity;

    // The words of the line after a known one, joined one by one: the space before each but
    // the first, and the width of the line with the words up to there.
    private IEnumerable<(int Space, double Width)> Joins(Line line)
    {
        int limit = line.NextEnd < 0 ? line.Of.End : line.NextEnd;
        for (int join = -1, word = line.NextStart; word <= limit;)
        {
            int end = word < limit ? _text.IndexOf(' ', word, limit - word) : -1;
            if (end < 0) end = limit;
            if (line.NextEnd < 0 && _text.IndexOf('{', word, end - word) >= 0
                || EngineTwips(line.Of, line.Start, end, line.Start == line.Of.Start) is not double width)
                yield break;
            yield return (join, width);
            join = end;
            word = end + 1;
        }
    }

    // Ends a known line where Crystal ends it, where the room alone would let the next word on.
    private void EndLine(Line line, double room, HashSet<int> joined, HashSet<int> broken)
    {
        var joins = new List<int>();
        foreach (var (space, width) in Joins(line))
        {
            if (space >= 0)
                joins.Add(space);
            if (width > room + MarginTwips)
            {
                joined.UnionWith(joins);
                return;
            }
        }
        if (!line.Of.Justified)
            broken.Add(line.NextStart - 1);
    }

    private int Pixels(double twips) => (int)Math.Round(twips * _dpi / 1440.0, MidpointRounding.AwayFromZero);

    // Where a line ends as Crystal measures it, in pixels from the object's left edge, the
    // spaces at its end left out.
    private int? CrystalPixels(Paragraph p, int start, int end, bool first)
    {
        while (end > start && _text[end - 1] == ' ')
            end--;
        double? x = Walk(p, start, end, first, twips => Pixels(twips), (font, piece) =>
        {
            int ppem = (int)Math.Round(font.Size * _dpi / 72, MidpointRounding.AwayFromZero);
            return RdlConverter.LinePixels(font.Family, font.Bold, font.Italic, ppem, _dpi, piece);
        });
        return x is double px ? (int)px : null;
    }

    // The same as the engine measures it, in twips, with the right indent added: the room the
    // line needs. Html keeps the spaces before the one it breaks at, as no-break spaces.
    private double? EngineTwips(Paragraph p, int start, int end, bool first)
    {
        while (!_html && end > start && _text[end - 1] == ' ')
            end--;
        return Walk(p, start, end, first, twips => twips, (font, piece) =>
            TextWidths.Points(font.Family, font.EmPoints, font.Bold, font.Italic, piece) is double points
                ? 20 * (points + GdiKerning.Units(font.Family, font.Bold, font.Italic, piece) * font.EmPoints / 2048)
                : null) + p.Right;
    }

    // Measures a line piece by piece, each in one font, from where its paragraph's indents
    // start it. A tab goes to the next stop, or to the left indent for a first line that hangs
    // left of it; a bullet in a font the tables do not hold is taken to end before that.
    private double? Walk(Paragraph p, int start, int end, bool first, Func<double, double> unit, Func<Font, string, double?> width)
    {
        double? x = unit(Math.Max(0, p.Left + (first ? p.FirstLine : 0)));
        for (int i = start; i < end;)
        {
            if (_text[i] == '\t')
            {
                double left = unit(p.Left);
                if (x is null && p.FirstLine >= 0)
                    return null;
                double stop = 0;
                for (int n = 1; x is double at && stop <= at; n++)
                    stop = unit(n * TabTwips);
                x = x is null || x < left && left < stop ? left : stop;
                i++;
                continue;
            }
            int to = i + 1;
            while (to < end && _text[to] != '\t' && _fontAt[to] == _fontAt[i])
                to++;
            x += width(_fonts[_fontAt[i]], _text[i..to]);
            i = to;
        }
        return x;
    }

    // The paragraph's text with each field's reference replaced by a value.
    private (string Text, byte[] FontAt) Filled(Paragraph p, string value)
    {
        var text = new System.Text.StringBuilder();
        var font = new List<byte>();
        for (int i = p.Start; i < p.End; i++)
        {
            int close = _text[i] == '{' ? _text.IndexOf('}', i, p.End - i) : -1;
            string piece = close < 0 ? _text[i].ToString() : value;
            text.Append(piece);
            font.AddRange(Enumerable.Repeat(_fontAt[i], piece.Length));
            if (close >= 0)
                i = close;
        }
        return (text.ToString(), [.. font]);
    }
}
