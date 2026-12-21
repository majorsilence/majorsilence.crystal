namespace Majorsilence.Crystal.Converter;

/// <summary>
/// The pitch Crystal sets the lines of a text object at - from the top of one line to the
/// top of the next - in a report set for a printer. GdiLinePitches holds the pitch of a
/// report set for no printer, which Crystal formats for the screen; one set for a printer it
/// formats against the printer, at the printer's own font metrics, and its lines come out
/// closer together: Arial 8, 9 and 10 at 9.25, 10.2 and 11.4pt where the screen gives 10.5,
/// 11.25 and 12. A three-line 9pt Times New Roman address needs 31.65pt, not 36.
///
/// The pitch is the font's ascent, descent and external leading as GDI gives them on a
/// 600-dpi printer, for the font asked for by its em (lfHeight -size x 600/72), each turned
/// to whole twips on its own and added up. The runtime formats on whatever printer it has,
/// and every laser printer it is likely to have is 600 dpi, as is the one the references
/// are rendered with; a report whose printer settings ask for 300 or 1200 dpi is set at the
/// font's metrics at that: Arial 10 at 11.5pt where 600 dpi gives 11.4. Every pitch
/// measured through the runtime at 600 dpi - four-line text objects and multi-line fields in Arial (5 to 36 points, all four styles), Times New Roman, Courier
/// New, Tahoma, Verdana and Calibri (6 to 18 points, Regular and Bold) - is that sum to the
/// twip.
///
/// The ascent, descent and external leading are the font's usWinAscent, usWinDescent and
/// leftover hhea line gap scaled to the em and rounded. Up to 254 pixels to the em GDI takes
/// the ascent and descent instead from the font's own per-size device metrics, which are
/// hinted and can differ by several pixels, by weight and slant: Arial Bold 8pt is 62 and
/// 16 pixels where the scaled metrics say 61 and 14, which is 0.35pt a line. Rows holds those
/// corrections for the families that have them, one letter a pixel to the em from
/// <see cref="FirstPpem"/>: 'J' none, each letter after it one pixel more, each before it
/// one fewer. Tahoma, Calibri, Cambria and Arial Black have none. Read from GDI's
/// GetTextMetrics with the Windows 11 versions of these fonts.
/// </summary>
internal static class PrinterLinePitches
{
    /// <summary>The resolution the pitch is taken at where a report asks for no other the
    /// printer offers, in dots per inch.</summary>
    internal const int Dpi = 600;

    internal const int FirstPpem = 30;
    internal const int RowLength = 225;

    /// <summary>The line pitch in points on a printer of <paramref name="dpi"/> dots per inch,
    /// or null for a family the table does not hold.</summary>
    internal static double? PitchPoints(string? family, double crystalPoints, bool bold, bool italic, int dpi = Dpi)
    {
        if (family is null || !Metrics.TryGetValue(family, out var m))
            return null;
        int ppem = (int)Math.Round(crystalPoints * dpi / 72, MidpointRounding.AwayFromZero);
        int ascent = AscentPixels(family, ppem, bold, italic)!.Value;
        int descent = Scale(m.WinDescent, ppem);
        int style = (bold ? 1 : 0) + (italic ? 2 : 0);
        int i = ppem - FirstPpem;
        if (Rows.TryGetValue(family, out var styles) && i >= 0 && i < RowLength)
            descent += styles[style].Descent[i] - 'J';
        int j = ppem - FirstSmallPpem;
        if (SmallDescentRows.TryGetValue(family, out var small) && j >= 0 && j < FirstPpem - FirstSmallPpem)
            descent += small[style][j] - 'J';
        int twips = Twips(ascent, dpi) + Twips(descent, dpi) + Twips(Scale(m.LineGap, ppem), dpi);
        return twips / 20.0;
    }

    /// <summary>
    /// GDI's ascent for the font asked for at <paramref name="ppem"/> pixels to the em, in
    /// pixels, or null for a family the table does not hold. It is the font's own at that many
    /// pixels, whatever the device: the screen and the printer give the same. Below
    /// <see cref="FirstPpem"/> the ascent comes from <see cref="SmallAscentRows"/>, which a
    /// text object set for the screen needs: Arial 10 there is 13 pixels to the em.
    /// </summary>
    internal static int? AscentPixels(string? family, int ppem, bool bold, bool italic)
    {
        if (family is null || !Metrics.TryGetValue(family, out var m))
            return null;
        int ascent = Scale(m.WinAscent, ppem);
        int style = (bold ? 1 : 0) + (italic ? 2 : 0);
        int i = ppem - FirstPpem;
        if (Rows.TryGetValue(family, out var styles) && i >= 0 && i < RowLength)
            ascent += styles[style].Ascent[i] - 'J';
        int j = ppem - FirstSmallPpem;
        if (SmallAscentRows.TryGetValue(family, out var small) && j >= 0 && j < FirstPpem - FirstSmallPpem)
            ascent += small[style][j] - 'J';
        return ascent;
    }

    private static int Scale(int units, int ppem) =>
        (int)Math.Round(units * ppem / 2048.0, MidpointRounding.AwayFromZero);

    private static int Twips(int pixels, int dpi) =>
        (int)Math.Round(pixels * 1440.0 / dpi, MidpointRounding.AwayFromZero);

    // OS/2 usWinAscent and usWinDescent, and the hhea line gap left over beyond them (GDI's
    // external leading), in a 2048-unit em, read from the font files themselves.
    private static readonly Dictionary<string, (int WinAscent, int WinDescent, int LineGap)> Metrics =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Arial"] = (1854, 434, 67),
            ["Arial Black"] = (2254, 634, 0),
            ["Times New Roman"] = (1825, 443, 87),
            ["Courier New"] = (1705, 615, 0),
            ["Verdana"] = (2059, 430, 0),
            ["Tahoma"] = (2049, 423, 0),
            ["Calibri"] = (1950, 550, 0),
            ["Impact"] = (2066, 432, 0),
            ["Cambria"] = (1946, 455, 0),
            ["Malgun Gothic"] = (2229, 495, 0),
            ["Gabriola"] = (2440, 1330, 0),
        };

    private static (string, string)[] AllStyles(string ascent, string descent) =>
        [(ascent, descent), (ascent, descent), (ascent, descent), (ascent, descent)];

    // Regular, Bold, Italic, Bold Italic: each the ascent row, then the descent row.
    internal static readonly Dictionary<string, (string Ascent, string Descent)[]> Rows = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Arial"] =
        [
            // Regular
            ("KJJKKJJKJJJKJJJIJJLKKKKJJKKJJJJJJJJJJIIJJJJJIIIJIIJJIIIJIIIIIIJJIIIIHIIJJII" +
             "IJIIIIIIIJIIIIHHIJIIIIHIIIIIIIIIIIIHHHJIIIIHHIIHHIIIHIIIHHHIIIIIHHHIHHIIHHH" +
             "IIHHHIHIIIHHHHHHIIHHHHHHHHIHHIIHHHHGHIIHHHHGHHHHHHHIHHHHGGIIHHHHGHHHGHHHGHH",
             "KJJJJKJJKKKJJKKJJJJKJJKKKJKKKJJJJKJJJKKJKKKKJJJKJJJKKJKKKKKKJKKJJKKJKKKKKKK" +
             "LKJJKKJKKKKKKKLLKKKKKKKKKKKKLLKKLLKKKKKKKKLLKKJKKKKKKKJJKKJJKLLKKKKKJJJJJJJ" +
             "KLKKKKKJKKKKJJJKJKKKLKKKKKJJJJJKKKLKKKKKJJKKLKKKKJJKKKKKKKLKKKKKJKKKKKKKKKK"),
            // Bold
            ("KKKKKJKLLKKKKKJKKKLKLLLKKKKKJLLLKKLLLKKLLKLLLLKKLLMLLLLKLLLLLLMMLLLLLKLMMLL" +
             "LMMLLLMMMMMMLLLMMMMMMLMMMMLMMNMMMMMLMMNNMMMNMMMMMMNNNMMMNNMNNNMNNNNMMMOONNN" +
             "NMNNNONNNONNNNNMOOONNNNONNOOOOOOONNNOPOOOONOOOOOOOPOOOOOOOPPPOOOPOOOOPPPPPO",
             "KJJJKLKKKKKJKLLKKKKKKKKLLKKKLKKKLLKLLLLKKKLMLLLLKKKMLKKKKKKKKKLKKKLKKKKKKKL" +
             "LLKKKKKKKLLKKKLLKKKLLKLLLKKKLLLLLLLKKLLKKLLLLLKKKJJJLLKKKJIJJJKKJJJKJJJJIJJ" +
             "KKJJJJKJJKKKJJJKJJJJKJJKKKJJJKJKKKKJJJKKJKKKKJKKKJJJKKKKKKKJJKKLKKKKJKKKKJK"),
            // Italic
            ("KKJJJJJKKKJJJKJJJJKKKKKJJJJIIJJIIIKJJJJJJJJIIIJJIIJJIIIIIIIIIIJJIIJJIIIJJII" +
             "IJIIIIIIIIHIIJIIIJIIIIIIIIIIIIIHIIIHHHIHIIJIIIHGHIIIHHIIHHHIHHIIHHHHGGIIHHH" +
             "IIHHHIHHHHHHHHGGHHHHHHHHHHIHHHHGGHHGGHHGHHHGGHHHHHHHGGGHGGHHGGHHGGGGGHHHGGG",
             "KJKKKKJKKKKKKKKKKKKKJJLLLKKKKKKKKKKKLKKJKKKLKKKKJJJKKKKKLLKKKKKJJLLKKLLLKKK" +
             "KKJJJKJKKKKJJJJKJJJJKJKKKJJJKKJJJKKJJKKJJKKKJJKKKJJJJKJJKKJKKKKJJJKKJJJJIKK" +
             "KKJJKKKJJJJKJJJKKKKKKJJJKKJJJKJJKKKJJKKKJJKKKJJJJJKKKKKKKKKJJJJKJJKLKKKKKJJ"),
            // Bold Italic
            ("JJJKJJJKJJKKJJJJJKLKKKJJJKKJJKKJKKKKJJJLKKKKKJKKKJKKKKKKKKJJKLLKKKKJKKKLKKK" +
             "LKKKKKKKLLKKKKKKKLLKKKLLKKKLKLLLMLLLLLMMMMLLMMLLLMMMMMMLLLMNMMMMLMMMMLMMNMM" +
             "MMMLMNNMMMMNMMMMMMNNNMMMMMNNNNMNNNMMMNONNNNMMNNONNNNNNNNNMNOONNNNNNNNONNNOO",
             "KJJJKKJJKKKJKKKJJJJKJKKKKJKKKJJJKKKKKKKJKKKKKKKKJKKKKJKKKLKKKKKJKKLKKKKKKKK" +
             "LKKKLLKKKKKKKKLLKKKLLKKKKKKLLLKKLLLKLLLKKKLLKKJKKKKKKKJJKJJJJJJKJJJJJJJJJJJ" +
             "JJJJJJKJJJJJJJJJJJJKKJJJJJJJJKJJJJKJJJJKJJKKKJJJJJJKKKJJJKKJJJKKKKKKJJJJKJK"),
        ],
        ["Times New Roman"] =
        [
            // Regular
            ("JJIJKKJJJIJJKKKKKJJJJJKKJJJJKJKJJJKJJJJJKKJJJJJJJKJJKJJJJIKKKJJJJJJKJJKKJJJ" +
             "IKKKJJJJJJKJJJKJJJJJKKJJJJJJJKJJKJJJJIKKKJJJJJJKJJKKJJJIKKKJJJKJJKKJKKJJJJJ" +
             "KKKJJKJJJKJKKKJJKJKLLKKKKKKLKKKLKKKKKLLKKKKKKKLKKLKKKKJLLLKKKKKKLKKLLKKKJLL",
             "KJKKKJKKKKKKKKKKKKLKKKLLKKLLKKKLLKKLLLKLLLKLLLLLLLLLLLLMLLLLMLLLMLLLMMLLMMM" +
             "LMMMLMMMMMMMMLMMMMMMMMNMMMNMMMNNMMNNNMNNNMMNNNKLLLKLLLLLLLLMLLLMLLKKLKKKLKK" +
             "KLLKKLLLKLLLKLLLLLLLLLLLLLLLLLMLLLMLLLMMLLMMMLMMMLLMMMLMMMMLLLLLLLLMLLLMLLL"),
            // Bold
            ("KKJKKKKKKJJKLLLLLKKKKLLLLKKLLKLLKLLKKKKLLLKLLLKKKMLLLKLLLKLLMLLLKLLMLLMMLLL" +
             "KMMMLLMMLLMLMMMLLMMMMMMMMMLLMNMMMMMMMLMNNMMMMMMNMNNNMMMMNNNMNNNMMNONNNMNNNM" +
             "NOONNNMNNONNOONNNMOOONNOONNOOOOONNOOOOOOOOONNOPOOOOOOONOPPOOOOOOPOPPPOOOOPP",
             "KJJJJJJJJKJJJJJJJJKJJJKKJJJJJJJJJJJJJKJJJKJJJJJJJKJJJJJJJJJJJJJJJJJJJJJJJJJ" +
             "JJJJJJJKJJJJKIJJJJJJJJJJJJJIJJJJJJJJKJJJKJKJJKJJJKIJJJJJJJJJJJJJIJJJKJJKJJJ" +
             "JJJJJJJKJJJJIJJJJJJJJJJJJJJJJKJJJJJIJJJJJJJJJJJJJIJJJJJJJJJJJJKIJJJJJJJJIJJ"),
            // Italic
            ("KKJKLLKKKJKKKKKKKJJIJKKKJJJJJJKJJJKJJJJJKKJJJJJJJKJJKJJJJIKKKJJJJJJKJJKKJJJ" +
             "IKKKJJJJJJKJJJKJJJJJKKJJJJJJJKJJKJJJJIKKKJJJJJJKJJKKJJJIKKKJJJKJJKKJKKJJJJJ" +
             "KKKJJKJJJKJKKKJJJJKKKJJKKJJKJKKKJJJJKKKJJJKJJJKJKKJJJJJKKKJJKJJJKJKKKJJJJKK",
             "KJKKKJKKKKKKKKKKKKLKKKLLKKLLKKKLLKKLLLKLLLKLLLLLLLLLLLLMLLLLMLLLMLLLMMLLMMM" +
             "LMMMLMMMMMMMMLMMMMMMMMNMMMNMMMNNMMNNNMNNNMMNNNKLLLKLLLLLLLLMLLLMLLKKLKKKLKK" +
             "KKKJJJJKJKJKIJJJJJKKKKKKKKKKKKLKKJKJJJKKJJKKKJKKKJJKKKKLLLLKKKJJJJJKJKJKJJJ"),
            // Bold Italic
            ("KKJLLLKLLKKKKLLLKJJIKLKLKKKKJJKJKKKJJKKKKKKKKKJJJLKKLKKKKJKKKKKKJJKLKKKLKKK" +
             "JKKKKKLLKKLKKKKKKKKKKLKKKLKKKLKKKKKLLKLLLKKKKKKLKKLLKLLKLLLKKKLKKMMLLLKKLLK" +
             "LLLKKLKLLMLLLLKKLKLMMLLLLKLMLLLLKKLLMMMLLLLKKLMLLMLLLLKMMMLLLKKLNMMMMLLLKLM",
             "JJJJJJJJJJJJJJJJJJKJJJJKJJJKJJJJJJJJJJJJJJJJJJJJJJJIJJJKJJKKJJJJJJJJJJJJJJJ" +
             "JJJJJJJKKJJJJJJJJJJJJJJJJJJIJJJJJJJJJJJJJJJJJJJJJJIJJJJJJJJJJJJJJJJJKJJJJJJ" +
             "JJJJJJJJJJJJIJJJJJJJJKJJJJIJJJJJJJJIJJJJJJJJKJJJJIJJJJJJJJJJJJJIJJKKJJJJIJJ"),
        ],
        ["Courier New"] =
        [
            // Regular
            ("JIJJJJIHHIHIHHHHHHGGGJJIIIHIHHIHHIHHHGGHHHGGGGGFGGFGGFFEGIHHHGGGGGGGGGGGFFE" +
             "GGFFFEFEEFEEFEEFFFGGGFFFFFEFFEFFEEDDEEEEDDDDDCDDDFEEEDEFEEEDEDDDDDEDDCCCCDD" +
             "CCBCCBBCDEEDDCCDDDDCCCCCBCDCCBBBBBCBBABBAACCDDCCBBCBBCBBBBBAAABBAAA@ACBBAAB",
             "IIIIIIIIIIIIIIIHIIIHIIHIIHHIIHHIHHIHHHIHHHHHHHHHHHHHGHHGHHHGHHGGHGGHHGGHGGG" +
             "GGGHGGGGGGGGGGGGGFGGFGGGFGGFFGFFGGFFGFFFFFFGFFFFFFEFFFFFFEFFEEFFEFFEEFEEEFE" +
             "EFEEEEEEFEEEEEEDEEEEEEDEEDDEEDEEDDEDDDEDDEDDDDDDDDDDDDDCDDDCDDCDDCCDDCCDCCD"),
            // Bold
            ("JIIJIJJIJLKKKJJKJJJIIJJJIIIIIJIIIKKKJJJJJJJJJJJJIIIIIHIJIJLKKKJKKKKKJKKJJJI" +
             "KKJJJIJJKKKKLKKKJJKJKKJJKJJJIIKJJLKKLKKKKKKKKJJJJJKJJJJJJIKKLLLKKKKKKJKKKKJ" +
             "JJIJJJJJKLLKKKJLLKKKJKKJJKKKKJJIJLKLLKLLKKKJKLKKLLMMLLLLMMMMMLMLLMLLMLLMLLM",
             "JJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJ" +
             "JJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJ" +
             "JJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJ"),
            // Italic
            ("KJJJJJIIKKKKKKJLKKKJJJJKJJJJJIIJILLKKKJLKKKJJKJKKJJJJJIJJJLLKKJKLKKKJKJJKJJ" +
             "KJJJIJJHHGGGGJJIIHIIHIIHIIHHGHIHHHGGHHHGGGGGGGIHIIHHHHIIHGFFGFFFEFGFFEEEEFF" +
             "EEEEEFFGFGGFFFEFFFFEEFEEFEFEEEDDEEEDDDFFFEFFFFEEEDFFEEEDEDDEDDEDDDCCDDDCEEE",
             "IIHIIHHIJIIJIIIHIIIHIIHHIHHHIHHHGIIHHIIHHIHHHGHHHGHHGGHGGGIHHHGHHGGHHGGHGGG" +
             "FGGGFGGFGHGGGGGGGFGGFFGGFFGFFFEFFGFGGFFGFFFFFFFEFFEEFFEEFEFFEFFFEFFEEFEEEEE" +
             "EEDEEDDEFEEEEEEDEEEDEEDDEDDDDDDDCEEDDEEDDDDDDCDDDCDDCCDCCCDDDDCDDCCDDCCCCCC"),
            // Bold Italic
            ("JIJKJJJIKLKKLKKLKKKJJKKKJJJJJJJJJJLLKKKLLLKKKKKKKKKKKJJJIKKLLLKLLKLLKLLKKKJ" +
             "KLKKKJKKJLLLMLLLKKLLLLKKLKKKKKLKKKLLMMMMLLLLLKLLLLLKKKKLLKKKMMMLLMMMMLLLLLL" +
             "LLKLLKKKKLNMMMLMMMMMLMMLLLMMMLLKLLKNNMNNMMMLNNMMMLMMLLMLMMLLNMNNNNMMNMMLKKL",
             "JJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJ" +
             "JJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJ" +
             "JJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJ"),
        ],
        ["Verdana"] = AllStyles(
            "JKJJJJKKJJJJKJJJJKKJJJJKJJJJKKKJJJKJJJJKKJJJJKKJJJKKJJJJKKJJJKKJIIIJIIIIJJI" +
            "IIIJIIIIJIIIIIJIIIIJIIIIJJIIIIJIIIIJJIIIIJIIIIJJIJIIJIJIIJJIJIIJIJIIJJJIIIJ" +
            "JJIIJJJIIIJJJIIJJIIIIJJJIIJJIIIIJIJIIJJJIIIJIJIIJJJIIIJIIIIJJJIIIJJIIIJJJJI",
            "JIIJJJIIJJJIIJJJIIJJJIIJJIIIJJIIIJJIIIJJIIIJIIIIJIIIJJIIIJJIIIKJJJJKJJJJKJJ" +
            "JJKJJJJJJJJJJJJJJJJJJJJJJJIJJJJIJJJJIJJJJIJJJJIJJJIIJJJIIJJJIIJJJIIJJIIIJJI" +
            "IIJJIIIJJIIIJIIIIJIIIIJIIIIJIIIIIIIIIIIIIIIIIIIIIIIHIIIIHIIIIHIIIIHIIIIIIII"),
        ["Impact"] = AllStyles(
            "KKJKKKJJJJJKKKKLKLLLLKKKKJJKKIKKIIKJJJJJIIILJKKIIJJJJJIIJJJKKKIKJJJJIJJIIHH" +
            "JKKKKKJJJJIIIIIILKKKKJJJJIJJIIJJKKKKJJKKJJJIIJJIIKKKKKKJJJIJJJIJJLJJJJIIIII" +
            "JJIIIIJJJJIIJJJJJIIIIHJJJJJKJJKKJJJJIIKKJKKJJKKJJJKJJJKKKKJJJKKKKKJJJKKKKJJ",
            "JJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJ" +
            "JJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJ" +
            "JJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJJ"),
    };

    internal const int FirstSmallPpem = 8;

    // The ascent's corrections from FirstSmallPpem up to FirstPpem, lettered as Rows' are, in
    // Regular, Bold, Italic and Bold Italic. Below FirstSmallPpem GDI gives the scaled ascent.
    private static string[] AllStyles(string ascent) => [ascent, ascent, ascent, ascent];

    private static readonly Dictionary<string, string[]> SmallAscentRows = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Arial"] = ["KKKKKKJJKJKKKJJJIJKLKK", "KKKKKKJJKJKKKJKKKKJKKK", "KKKKKKJJLKKKKJJKJJJKJK", "KKJKKKJJKJKKKJJJJJJLKK"],
        ["Times New Roman"] = ["KLKKKJKJKJJIIIJJJKJJKJ", "LLKKKJLKKJJJJJJJJLKKKJ", "JJKKKJKJKJJIIIJJJKJJKK", "KKJKKJKKKJJIIJJJKLKKKK"],
        ["Courier New"] = ["ILKLLKKKKKJJJJJJJKJKJJ", "KLLLLKJJJKKJJJJKJJJKJJ", "ILKLLLKKKKJJJKKJJKJKJK", "KLLLLKKKKKJJJJJKKKJKJJ"],
        ["Verdana"] = AllStyles("JKJJJJJJIJJJKJJJJKKJJJ"),
        ["Impact"] = AllStyles("KLLLKKKKKJJJKKJJJLLKKK"),
    };

    // The descent's, in the same letters. A printer's font is this small at 300 dpi from 7pt down.
    private static readonly Dictionary<string, string[]> SmallDescentRows = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Arial"] = ["JKKKJJJJJJJJJKJJKJJJJJ", "JJJKJJJKKJJJKKJJKKJKKK", "KKKKJJJJJJKKKKKKKKJJJK", "JJJJJJJJJJJKKKJJKJJJJK"],
        ["Times New Roman"] = ["JJJKJJJKKJJKKJJKKKJKKK", "JJJJJJJJKJJKKJJJJJJJJJ", "JJJKJJJKKJJKKJJKKKJKKK", "KJJKJKKKKKKLLJJKKKJJJJ"],
        ["Courier New"] = ["JJJJIJJIIJJIIJIIJIIIJI", "KJJJJJJJJJJJJJJJJJJJJJ", "JJJKJJJJJJJIJJIIJIIIJI", "KJJJJJJJJJJJJJJJJJJJJJ"],
        ["Verdana"] = AllStyles("JJJJIJJJJIJJJJIJJJJIJJ"),
    };
}
