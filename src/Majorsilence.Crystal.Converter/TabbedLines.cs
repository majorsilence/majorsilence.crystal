namespace Majorsilence.Crystal.Converter;

/// <summary>
/// The lines Crystal breaks a paragraph into where a tab is typed inside it.
///
/// A line can end before a tab as well as after a space. A tab goes to the next stop, a quarter
/// inch apart, from where Crystal measures the text before it to end; one whose stop is past the
/// box's right edge starts the next line, and those after it follow it there. A notice's
/// numbered paragraphs are typed with three tabs where their lines were meant to end: in Crystal
/// the first fits on the line and the other two set the next line's first word half an inch in,
/// under the text above it. The engine drops the tabs at a line's end, and the word printed at
/// the left edge.
/// </summary>
internal static class TabbedLines
{
    /// <summary>
    /// Where each line of text[start..end] after the first starts, in a box of this many pixels
    /// with tab stops every stop pixels. Width gives the pixels a stretch of the text without a
    /// tab takes. Null where a width is not known and where a word is wider than the box.
    /// </summary>
    internal static List<int>? Starts(string text, int start, int end, int box, int stop, Func<int, int, int?> width)
    {
        var starts = new List<int>();
        // The line's start, the stretch being measured and where it starts across the box, and
        // where the line can last end.
        int line = start, stretch = start, across = 0, breakAt = -1;
        void NewLine(int at)
        {
            starts.Add(at);
            (line, stretch, across, breakAt) = (at, at, 0, -1);
        }
        for (int i = start; i < end;)
        {
            if (text[i] == '\t')
            {
                if (width(stretch, i) is not int before)
                    return null;
                int to = ((across + before) / stop + 1) * stop;
                if (to > box && i > line)
                {
                    NewLine(i);
                    continue;
                }
                (across, stretch, breakAt) = (to, i + 1, ++i);
            }
            else if (text[i] == ' ')
                breakAt = ++i;
            else
            {
                int word = i;
                while (i < end && text[i] is not (' ' or '\t'))
                    i++;
                if (width(stretch, i) is not int through)
                    return null;
                if (across + through <= box)
                    continue;
                if (breakAt <= line)
                    return null;
                NewLine(breakAt);
                i = word;
            }
        }
        return starts;
    }
}
