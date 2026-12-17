namespace Majorsilence.Crystal.Converter;

/// <summary>
/// The fonts' pair kerning, as GDI gives it (GetKerningPairs, from the font's kern table):
/// Crystal moves each pair of neighbouring characters together or apart by it when it
/// measures a line, so where a line breaks and which characters a one-line text keeps
/// (RdlConverter.PrintedText) both depend on it. At 11 pixels to the em "To" and " A" each
/// close up by a pixel in Arial, and at a printer's 67 "AV" by five. GDI gives a pair's
/// amount at a whole number of pixels to the em as its design amount scaled to the em and
/// rounded half away from zero, at every size, so the table holds the design amounts. The
/// engine kerns from the same table when it measures and draws a line.
///
/// Each family has a string per style (Regular, Bold, Italic, Bold Italic) with every pair of
/// Windows-1252 characters GDI kerns: the two characters, the amount in units of the
/// 2048-unit em, then '|'. A style GDI kerns nothing in is empty (Verdana's bold and
/// italic). Any family not here is measured without kerning, Calibri among them, which kerns
/// over two thousand pairs in each style. Read from GDI with the Windows 11 versions of
/// these fonts; GdiKerningTests compares them against GDI wherever it runs on Windows.
/// </summary>
internal static class GdiKerning
{
    /// <summary>The amount GDI kerns the pair by at its design size, in 2048ths of the em.</summary>
    internal static int Units(string family, bool bold, bool italic, char first, char second) =>
        Table(family, bold, italic) is { } pairs && pairs.TryGetValue(Key(first, second), out short units) ? units : 0;

    /// <summary>The amount GDI kerns the pair by at ppem pixels to the em.</summary>
    internal static int Pixels(string family, bool bold, bool italic, int ppem, char first, char second) =>
        (int)Math.Round(Units(family, bold, italic, first, second) * ppem / 2048.0, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The amount Crystal closes the pair up by where it measures a line: GDI's, but nothing
    /// next to a full stop or a comma. A letter's line with "Y." in it is 767 pixels wide with
    /// that pair closed up by two, in a box 768 wide, and Crystal ends it a word earlier; a
    /// line like it a pixel narrower, so 768 with the pair left open, it keeps whole.
    /// </summary>
    internal static int MeasuredPixels(string family, bool bold, bool italic, int ppem, char first, char second) =>
        first is '.' or ',' || second is '.' or ',' ? 0 : Pixels(family, bold, italic, ppem, first, second);

    /// <summary>MeasuredPixels of every pair of neighbours in text.</summary>
    internal static int MeasuredPixels(string family, bool bold, bool italic, int ppem, string text)
    {
        if (Table(family, bold, italic) is not { Count: > 0 })
            return 0;
        int px = 0;
        for (int i = 1; i < text.Length; i++)
            px += MeasuredPixels(family, bold, italic, ppem, text[i - 1], text[i]);
        return px;
    }

    /// <summary>The kerning of every pair of neighbours in text, in 2048ths of the em.</summary>
    internal static int Units(string family, bool bold, bool italic, string text)
    {
        if (Table(family, bold, italic) is not { Count: > 0 })
            return 0;
        int units = 0;
        for (int i = 1; i < text.Length; i++)
            units += Units(family, bold, italic, text[i - 1], text[i]);
        return units;
    }

    /// <summary>The pairs GDI kerns in this font, each as its two characters.</summary>
    internal static IEnumerable<string> PairsOf(string family, bool bold, bool italic) =>
        Table(family, bold, italic) is { } pairs ? pairs.Keys.Select(k => string.Concat((char)(k >> 16), (char)(k & 0xFFFF))) : [];

    private static int Key(char first, char second) => first << 16 | second;

    private static readonly Dictionary<string, Dictionary<int, short>?[]> Parsed = new(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<int, short>? Table(string family, bool bold, bool italic)
    {
        if (!Pairs.TryGetValue(family, out var styles))
            return null;
        int style = (bold ? 1 : 0) + (italic ? 2 : 0);
        lock (Parsed)
        {
            if (!Parsed.TryGetValue(family, out var tables))
                Parsed[family] = tables = new Dictionary<int, short>?[4];
            return tables[style] ??= Parse(styles[style]);
        }
    }

    // Two characters, a signed amount, '|': the characters are taken as they stand, so a pair
    // may hold '|' or '-' itself.
    private static Dictionary<int, short> Parse(string row)
    {
        var pairs = new Dictionary<int, short>();
        for (int i = 0; i + 2 < row.Length;)
        {
            int key = Key(row[i], row[i + 1]);
            int end = row.IndexOf('|', i + 3);
            pairs[key] = short.Parse(row.AsSpan(i + 2, end - i - 2), System.Globalization.CultureInfo.InvariantCulture);
            i = end + 1;
        }
        return pairs;
    }

    private static readonly Dictionary<string, string[]> Pairs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Arial"] =
        [
            " A-113| T-37| Y-37|11-152|A -113|AT-152|AV-152|AW-76|AY-152|Av-37|Aw-37|Ay-37|A\u2019-152|F,-227|F.-227|FA-113|L -76|LT-152|LV-152|LW-152|LY-152|Ly-76|L\u2019-113|P -37|P,-264|P.-264|PA-152|RT-37|RV-37|RW-37|RY-37|T -37|T,-227|T--113|T.-227|T:-227|TA-152|TO-37|Ta-227|Tc-227|Te-227|Ti-76|To-227|Tr-76|Ts-227|Tu-76|Tw-113|Ty-113|V,-188|V--113|V.-188|V:-76|VA-152|Va-152|Ve-113|Vi-37|Vo-113|Vr-76|Vu-76|Vy-76|W,-113|W--37|W.-113|W:-37|WA-76|Wa-76|We-37|Wo-37|Wr-37|Wu-37|Wy-18|Y -37|Y,-264|Y--188|Y.-264|Y:-113|YA-152|Ya-152|Ye-188|Yi-76|Yo-188|Yp-152|Yq-188|Yu-113|Yv-113|ff-37|f\u201937|r,-113|r.-113|r\u201976|v,-152|v.-152|w,-113|w.-113|y,-152|y.-152|\u2018\u2018-37|\u2019 -76|\u2019s-37|\u2019\u2019-37|",
            " A-76| Y-37|11-113|A -76|AT-152|AV-152|AW-113|AY-188|Av-76|Aw-37|Ay-76|A\u2019-113|F,-227|F.-227|FA-113|L -37|LT-152|LV-152|LW-113|LY-188|Ly-76|L\u2019-113|P -37|P,-264|P.-264|PA-152|RV-37|RW-37|RY-76|T,-227|T--113|T.-227|T:-227|TA-152|TO-37|Ta-152|Tc-152|Te-152|Ti-37|To-152|Tr-113|Ts-152|Tu-152|Tw-152|Ty-152|V,-188|V--113|V.-188|V:-113|VA-152|Va-113|Ve-113|Vi-37|Vo-152|Vr-113|Vu-76|Vy-76|W,-113|W--41|W.-113|W:-37|WA-113|Wa-76|We-37|Wi-18|Wo-37|Wr-37|Wu-37|Wy-37|Y -37|Y,-227|Y--113|Y.-227|Y:-152|YA-188|Ya-113|Ye-113|Yi-76|Yo-152|Yp-113|Yq-152|Yu-113|Yv-113|f\u201937|r,-113|r.-113|r\u201976|v,-152|v.-152|w,-76|w.-76|y,-152|y.-152|\u2018\u2018-76|\u2019 -113|\u2019s-76|\u2019\u2019-76|",
            " A-76| Y-37|11-152|A -76|AT-152|AV-113|AW-37|AY-152|Av-37|Aw-37|Ay-18|A\u2019-76|F -37|F,-264|F.-264|FA-152|L -37|LT-152|LV-113|LW-76|LY-188|Ly-37|L\u2019-113|P -76|P,-264|P.-264|PA-152|RT-37|RV-37|RW-37|RY-76|T,-188|T--188|T.-188|T:-152|TA-152|TO-37|Ta-188|Tc-188|Te-188|Ti-18|To-188|Tr-152|Ts-188|Tu-152|Tw-152|Ty-152|V,-152|V--76|V.-152|V:-37|VA-113|Va-76|Ve-76|Vi-37|Vo-76|Vr-37|Vu-37|Vy-37|W,-76|W--37|W.-76|WA-37|Wa-37|We-37|Wi-18|Y -37|Y,-188|Y--152|Y.-188|Y:-76|YA-113|Ya-152|Ye-113|Yi-37|Yo-113|Yp-113|Yq-113|Yu-76|Yv-76|f\u201976|r,-113|r--37|r.-76|r\u201976|v,-152|v.-152|w,-113|w.-113|y,-152|y.-152|\u2018\u2018-76|\u2019 -113|\u2019s-37|\u2019\u2019-76|",
            " A-76| Y-37|11-152|A -76|AT-152|AV-152|AW-113|AY-152|A\u2019-113|F,-227|F.-227|FA-113|L -37|LT-152|LV-113|LW-113|LY-152|L\u2019-152|P -76|P,-264|P.-264|PA-152|RT-37|RW-37|RY-37|T,-152|T--113|T.-152|T:-152|TA-152|TO-37|Ta-76|Tc-76|Te-76|Ti-37|To-76|Tr-37|Ts-76|Tu-37|Tw-76|Ty-76|V,-188|V--76|V.-188|V:-76|VA-152|Va-76|Ve-76|Vi-76|Vo-76|Vr-37|Vu-37|Vy-37|W,-152|W--76|W.-152|W:-76|WA-113|Wa-37|We-37|Wi-18|Wo-37|Wr-37|Wu-37|Wy-37|Y -37|Y,-188|Y--152|Y.-188|Y:-113|YA-152|Ya-76|Ye-76|Yi-76|Yo-76|Yp-76|Yq-76|Yu-76|Yv-76|ff-37|f\u201937|r,-113|r.-113|r\u201976|v,-113|v.-113|w,-76|w.-76|y,-76|y.-76|\u2018\u2018-76|\u2019 -76|\u2019s-37|\u2019t37|\u2019\u2019-76|",
        ],
        ["Times New Roman"] =
        [
            " A-113| T-37| V-37| W-37| Y-76|11-76|A -113|AT-227|AV-264|AW-164|AY-188|Av-152|Aw-188|Ay-188|A\u2019-227|F,-164|F.-164|FA-152|L -76|LT-188|LV-188|LW-152|LY-205|Ly-113|L\u2019-188|P -76|P,-227|P.-227|PA-188|RT-123|RV-164|RW-113|RY-113|Ry-82|T -37|T,-152|T--188|T.-152|T:-102|TA-164|TO-37|Ta-143|Tc-143|Te-143|Ti-72|To-143|Tr-72|Ts-143|Tu-72|Tw-143|Ty-143|V -37|V,-264|V--188|V.-264|V:-152|VA-264|Va-227|Ve-227|Vi-123|Vo-264|Vr-123|Vu-123|Vy-227|W -37|W,-188|W--113|W.-188|W:-76|WA-227|Wa-164|We-164|Wi-82|Wo-164|Wr-82|Wu-82|Wy-123|Y -76|Y,-264|Y--227|Y.-264|Y:-188|YA-227|Ya-205|Ye-205|Yi-113|Yo-205|Yp-188|Yq-227|Yu-227|Yv-205|ff-37|f\u2019113|r,-82|r--41|r.-113|rg-37|r\u201976|v,-133|v.-133|w,-133|w.-133|y,-133|y.-133|\u2018\u2018-152|\u2019 -152|\u2019s-113|\u2019t-37|\u2019\u2019-152|",
            " A-113| T-37| V-37| W-37| Y-76|11-113|A -113|AT-152|AV-264|AW-227|AY-188|Av-152|Aw-152|Ay-152|A\u2019-152|F -76|F,-188|F.-188|FA-152|L -113|LT-188|LV-188|LW-188|LY-188|Ly-113|L\u2019-188|P -113|P,-188|P.-188|PA-152|RT-72|RV-72|RW-72|RY-72|Ry-72|T -37|T,-152|T--188|T.-152|T:-152|TA-152|TO-37|Ta-188|Tc-188|Te-188|Ti-37|To-188|Tr-152|Ts-188|Tu-188|Tw-152|Ty-152|V -37|V,-264|V--152|V.-264|V:-188|VA-264|VO-41|Va-188|Ve-188|Vi-76|Vo-188|Vr-152|Vu-188|Vy-188|W -37|W,-188|W--76|W.-188|W:-113|WA-227|Wa-113|We-113|Wi-37|Wo-113|Wr-37|Wu-37|Wy-76|Y -76|Y,-188|Y--188|Y.-188|Y:-188|YA-188|Ya-227|Ye-227|Yi-76|Yo-227|Yp-188|Yq-227|Yu-188|Yv-227|f\u2019113|r -37|r,-188|r--76|r.-188|rc-37|re-37|ro-37|rq-37|r\u201937|v,-113|v.-113|w,-113|w.-113|y,-113|y.-113|\u2018\u2018-152|\u2019 -152|\u2019s-76|\u2019\u2019-152|",
            " A-37|11-152|A -37|AT-76|AV-102|AW-76|AY-113|Av-113|Aw-113|Ay-113|A\u2019-76|F,-264|F.-264|FA-264|L -37|LT-41|LV-76|LW-76|LY-41|Ly-61|L\u2019-76|P -37|P,-264|P.-264|PA-264|RV-37|RW-37|RY-37|Ry-37|T -37|T,-152|T--152|T.-152|T:-113|TA-152|TO-37|Ta-188|Tc-188|Te-188|Ti-113|To-188|Tr-113|Ts-188|Tu-113|Tw-152|Ty-152|V -37|V,-264|V--113|V.-264|V:-133|VA-152|VO-61|Va-227|Ve-227|Vi-152|Vo-227|Vr-152|Vu-152|Vy-188|W,-188|W--76|W.-188|W:-133|WA-143|Wa-188|We-188|Wi-113|Wo-188|Wr-113|Wu-113|Wy-188|Y,-188|Y--152|Y.-188|Y:-133|YA-143|Ya-188|Ye-188|Yi-152|Yo-188|Yp-188|Yq-227|Yu-188|Yv-188|f\u2019188|r,-227|r--41|r.-227|rc-76|rd-76|re-76|rg-76|rh-37|ro-76|rq-76|r\u201976|v,-152|v.-152|w,-152|w.-152|y,-113|y.-113|\u2018\u2018-227|\u2019 -227|\u2019s-264|\u2019t-227|\u2019\u2019-227|",
            " A-76| W-37| Y-37|11-113|A -113|AT-113|AV-152|AW-188|AY-113|Av-152|Aw-152|Ay-152|A\u2019-152|F -37|F,-264|F.-264|FA-188|L -76|LT-37|LV-76|LW-76|LY-76|Ly-76|L\u2019-113|P -76|P,-264|P.-264|PA-152|RV-37|RW-37|RY-37|Ry-37|T,-188|T--188|T.-188|T:-152|TA-113|TO-37|Ta-188|Tc-188|Te-188|Ti-76|To-188|Tr-76|Ts-188|Tu-76|Tw-76|Ty-76|V -37|V,-264|V--113|V.-264|V:-152|VA-152|Va-227|Ve-227|Vi-113|Vo-227|Vr-113|Vu-113|Vy-152|W -37|W,-152|W--76|W.-152|W:-113|WA-152|Wa-152|We-152|Wi-76|Wo-152|Wr-152|Wu-113|Wy-113|Y -76|Y,-188|Y--188|Y.-152|Y:-188|YA-152|Ya-188|Ye-227|Yi-113|Yo-227|Yp-152|Yq-227|Yu-188|Yv-188|ff-37|f\u2019113|r,-113|r.-113|r\u201976|v,-76|v.-76|w,-76|w.-76|y,-76|y.-76|\u2018\u2018-152|\u2019 -152|\u2019s-152|\u2019t-76|\u2019\u2019-152|",
        ],
        ["Verdana"] =
        [
            "!\u2019-100|!\u201D-100|'A-100|'\u00C6-100|,\u2019-210|,\u201D-210|-A-50|-I-30|-J-100|-S-20|-T-150|-V-50|-W-50|-X-80|-Y-140|-Z-30|-a-20|-v-40|-w-20|-x-50|-y-40|-z-40|-\u00C6-50|-\u00E6-20|.,-130|.--160|.\u2013-120|.\u2014-120|.\u2019-210|.\u201D-210|:\u2014-140|A--50|AS-10|AT-120|AU-10|AV-60|AW-50|AY-80|At-20|Au-10|Av-50|Aw-30|Ay-50|A\u2013-50|A\u2014-50|A\u2018-50|A\u2019-120|A\u201C-50|A\u201D-120|B,-20|B-10|B.-20|BT-60|B\u201310|B\u201410|B\u2026-20|C--50|C\u0152-25|C\u2013-50|C\u2014-50|D,-50|D.-50|DT-50|DW-20|DX-10|DY-20|DZ-20|D\u2026-50|F,-300|F.-300|F:-60|F?60|FA-100|FT30|Fa-100|Fe-50|Fo-50|F\u00C6-110|F\u00E6-100|F\u00F8-50|F\u0153-50|F\u2026-300|I--30|I\u2013-30|I\u2014-30|J,-20|J.-20|JA-10|J\u00C6-10|J\u2026-20|K--110|KO-20|Ka-60|Ke-70|Ko-70|Ku-50|Kv-80|Kw-70|Ky-80|K\u00D8-20|K\u00E6-60|K\u00F8-70|K\u0152-20|K\u0153-70|K\u2013-110|K\u2014-110|L'-120|L--160|LC-20|LG-20|LJ100|LO-20|LT-170|LV-110|LW-100|LY-160|Lv-110|Ly-110|L\u00C7-20|L\u00D8-20|L\u0152-20|L\u2013-160|L\u2014-160|L\u2019-160|L\u201D-160|O,-30|O.-30|OT-50|OX-10|OY-20|OZ-20|O\u2026-30|P,-300|P.-300|PA-50|PY20|Pa-50|Pe-50|Po-50|P\u00C6-70|P\u00E6-50|P\u00F8-50|P\u0153-50|P\u2026-300|Q,-30|Q.-30|Q\u2026-30|R--100|RT-60|RY-20|Ra-40|Re-50|Ro-50|Ru-20|Ry-55|R\u00E6-50|R\u00F8-50|R\u0153-60|R\u2013-100|R\u2014-100|R\u2019-70|R\u201D-70|S,-20|S.-20|SA-20|SS-22|Sv-30|Sw-20|Sy-30|S\u00C6-20|S\u2026-20|T,-290|T--150|T.-290|T:-200|T?60|TA-120|TC-40|TG-40|TO-50|TS-12|TT-70|Ta-240|Tc-220|Te-220|Tg-210|To-220|Tr-200|Ts-180|Tu-200|Tv-200|Tw-200|Ty-200|Tz-170|T\u00C6-130|T\u00C7-40|T\u00D8-50|T\u00E6-240|T\u00F8-220|T\u0152-50|T\u0153-220|T\u2013-150|T\u2014-150|T\u2026-290|U,-20|U.-20|UA-10|U\u00C6-20|U\u2026-20|V,-290|V--50|V.-290|V:-80|VA-60|Va-100|Ve-100|Vo-100|Vu-60|Vy-65|V\u00C6-70|V\u00E6-100|V\u00F8-100|V\u0153-100|V\u2013-50|V\u2014-50|V\u2026-290|W,-290|W--50|W.-220|W:-80|WA-50|Wa-100|We-100|Wo-100|Wr-60|Wu-60|Wy-65|W\u00C6-60|W\u00E6-100|W\u00F8-100|W\u0153-100|W\u2013-50|W\u2014-50|W\u2026-220|X--80|XC-10|XG-10|XO-10|Xa-50|Xe-60|Xo-60|Xu-30|Xy-80|X\u00C7-10|X\u00D8-10|X\u00E6-50|X\u00F8-60|X\u0152-10|X\u0153-60|X\u2013-80|X\u2014-80|Y,-290|Y--140|Y.-290|Y:-200|YA-80|YO-20|Ya-140|Yd-120|Ye-130|Yg-130|Ym-100|Yn-100|Yo-130|Yp-100|Yq-130|Yr-100|Ys-110|Yu-110|Yv-100|Y\u00C6-80|Y\u00D8-20|Y\u00E6-140|Y\u00F8-130|Y\u0152-20|Y\u0153-130|Y\u2013-140|Y\u2014-140|Y\u2026-290|Z--60|ZC-20|ZG-20|ZO-20|ZZ-10|Za-50|Ze-60|Zo-60|Zw-40|Zy-65|Z\u00C7-20|Z\u00D8-20|Z\u00E6-50|Z\u00F8-60|Z\u0152-20|Z\u0153-60|Z\u2013-50|Z\u2014-50|av-16|aw-10|ay-16|b,-30|b.-20|by-5|b\u2026-20|c--20|cT-60|c\u2013-20|c\u2014-20|eT-140|f\"60|f'60|f)100|f*50|f,-130|f--50|f.-120|f?110|f\\100|f]100|fy-10|f}100|f\u2013-50|f\u2014-50|f\u201950|f\u201D50|f\u2026-120|hv-20|hw-10|hy-20|k--100|ke-20|ko-20|k\u00F8-20|k\u0153-20|k\u2013-100|k\u2014-100|mv-20|mw-10|my-20|nv-20|nw-10|ny-20|o,-30|o.-20|ov-15|ox-20|oy-15|o\u2026-20|p,-30|p.-20|py-5|p\u2026-20|r,-290|r--20|r.-290|ra-36|r\u00E6-40|r\u2013-20|r\u2014-20|r\u201930|r\u201D30|r\u2026-290|t--40|ty-10|t\u2013-40|t\u2014-40|t\u201920|t\u201D20|v,-180|v--40|v.-180|va-40|ve-18|vo-18|v\u00E6-40|v\u00F8-18|v\u0153-15|v\u2013-40|v\u2014-40|v\u2026-180|w,-70|w--20|w.-70|wa-20|w\u00E6-20|w\u2013-20|w\u2014-20|w\u2026-70|x--50|xc-20|xd-10|xe-24|xg-10|xo-24|x\u00E7-20|x\u00F8-24|x\u0153-20|x\u2013-50|x\u2014-50|y,-190|y--40|y.-190|ya-40|yc-18|yd-10|ye-18|yg-10|yo-18|yq-10|y\u00E6-40|y\u00E7-18|y\u00F8-18|y\u0153-15|y\u2013-40|y\u2014-40|y\u2026-180|z--20|zc-10|zd-10|ze-12|zg-10|zo-12|zq-10|z\u00E7-10|z\u00F8-12|z\u2013-20|z\u2014-20|\u00C7--50|\u00C7\u0152-25|\u00C7\u2013-50|\u00C7\u2014-50|\u00D8,-30|\u00D8.-30|\u00D8T-50|\u00D8X-10|\u00D8Y-20|\u00D8Z-20|\u00D8\u2026-30|\u00E7--20|\u00E7\u2013-20|\u00E7\u2014-20|\u00F8,-30|\u00F8.-20|\u00F8v-15|\u00F8x-20|\u00F8y-15|\u00F8\u2026-20|\u2013A-50|\u2013I-30|\u2013J-100|\u2013S-20|\u2013T-150|\u2013V-50|\u2013W-50|\u2013X-80|\u2013Y-140|\u2013Z-10|\u2013a-20|\u2013v-40|\u2013w-20|\u2013x-50|\u2013y-40|\u2013z-40|\u2013\u00C6-50|\u2013\u00E6-20|\u2014A-50|\u2014I-30|\u2014J-100|\u2014S-20|\u2014T-150|\u2014V-50|\u2014W-50|\u2014X-80|\u2014Y-140|\u2014Z-10|\u2014a-20|\u2014v-40|\u2014w-20|\u2014x-50|\u2014y-40|\u2014z-40|\u2014\u00C6-50|\u2014\u00E6-20|\u2018A-100|\u2018\u00C6-100|\u2019,-210|\u2019.-210|\u2019A-100|\u2019T110|\u2019V100|\u2019W60|\u2019Y110|\u2019s-70|\u2019t40|\u2019\u00C6-100|\u2019\u2026-210|\u201AT-210|\u201AV-210|\u201AW-100|\u201AY-210|\u201CA-100|\u201C\u00C6-100|\u201D,-210|\u201D.-210|\u201DA-100|\u201DT110|\u201DV100|\u201DW60|\u201DY110|\u201Ds-70|\u201Dt40|\u201D\u00C6-100|\u201D\u2026-210|\u201ET-210|\u201EV-210|\u201EW-100|\u201EY-210|\u2026\u2019-210|\u2026\u201D-210|",
            "",
            "",
            "",
        ],
    };
}
