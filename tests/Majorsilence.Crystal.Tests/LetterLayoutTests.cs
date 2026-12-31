using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// What a certificate laid out as a letter prints as Crystal prints it: a letterhead in two
/// sizes of type, a column label typed with a final Enter, a number inside its text, an
/// owner's address read from the second of two tables with the same column, a report
/// header suppressed outright, and the footer of a report that reads no table.
/// </summary>
[TestFixture]
public class LetterLayoutTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static XDocument Converted(ReportDefinition report) => XDocument.Parse(new RdlConverter().Convert(report));

    private static XElement Textbox(XDocument rdl, string name) =>
        rdl.Descendants(Rdl + "Textbox").Single(t => (string?)t.Attribute("Name") == name);

    private static double Points(XElement item, string element) =>
        double.Parse(((string)item.Element(Rdl + element)!).Replace("pt", ""), System.Globalization.CultureInfo.InvariantCulture);

    private static double FontSize(XElement textbox) =>
        double.Parse(((string)textbox.Element(Rdl + "Style")!.Element(Rdl + "FontSize")!).Replace("pt", ""),
            System.Globalization.CultureInfo.InvariantCulture);

    // ── A text object's records ────────────────────────────────────────────────────────

    private static TslvRecord Record(int tag, params byte[] data) => new() { Tag = tag, Data = data };

    private static byte[] Mutf8(string s)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s + "\0");
        return [0, 0, (byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes];
    }

    // A tag-8 font record: the family, then flags, the size in points, no style, a weight of
    // 400 and the size in twentieths.
    private static TslvRecord Font(string family, int points) =>
        Record(8, [.. Mutf8(family), 0x20, 0x02, 0x01, 0x00, (byte)points, 0, 0, 0, 0, 0, 0, 0x01, 0x90,
            0, 0, (byte)(points * 20 >> 8), (byte)(points * 20)]);

    // A tag-249 number format: its tag-248 child, two decimals, a leading minus and grouped
    // thousands, as Crystal's default for a number is.
    private static TslvRecord NumberFormat()
    {
        var d = new List<byte> { 0, 0, 1, 0, 1, 0, 1, 0, 2, 0, 0, 0, 0, 0 };
        d.AddRange(Mutf8(",")); d.AddRange(Mutf8(".")); d.AddRange(Mutf8("$"));
        d.AddRange(new byte[6]);
        d.AddRange(Mutf8("<Default Format>"));
        var child = new List<byte> { 0xE0, 0xF8, 0, 0, 0, 0, (byte)(d.Count >> 8), (byte)d.Count };
        child.AddRange(d.Select(b => (byte)(b ^ 0xF8)));
        return Record(249, [.. child]);
    }

    private static List<TslvRecord> Paragraphs(params (string Text, int Points)[] paragraphs)
    {
        var records = new List<TslvRecord> { Record(165) };
        foreach (var (text, points) in paragraphs)
        {
            records.Add(Record(192, new byte[23]));
            records.Add(Record(194, Mutf8(text)));
            records.Add(Font("Arial", points));
            records.Add(Record(195));
            records.Add(Record(193));
        }
        records.Add(Record(166));
        return records;
    }

    [Test]
    public void ALabelTypedWithAFinalEnter_PrintsInTheFontOfItsText()
    {
        // "Year" in 12pt, then an empty paragraph in 8pt: Crystal prints the label in 12pt,
        // and taken from the last font record it printed in 8pt.
        var text = RptParser.TextObjectFrom(Paragraphs(("Year", 12), ("", 8)))!;

        Assert.Multiple(() =>
        {
            Assert.That(text.Text, Is.EqualTo("Year"));
            Assert.That(text.Format.FontSize, Is.EqualTo(12));
        });
    }

    // A tag-257 font colour record: its tag-256 child, a flag and then blue, green and red.
    private static TslvRecord Color(byte grey) => Record(257, 0xF9, 0, 7, 0, 0, 0, 0, 4, 0, grey, grey, grey);

    private static List<TslvRecord> Colored(params (string Text, byte Grey)[] paragraphs)
    {
        var records = new List<TslvRecord> { Record(165) };
        foreach (var (text, grey) in paragraphs)
            records.AddRange([Record(192, new byte[23]), Record(194, Mutf8(text)), Color(grey), Font("Arial", 9), Record(195), Record(193)]);
        records.Add(Record(166));
        return records;
    }

    [Test]
    public void TextTypedWithAFinalEnter_PrintsInTheColorOfItsText()
    {
        // A grey address, then an empty paragraph in black: Crystal prints the address in grey,
        // and in the last record's colour it printed black.
        var text = RptParser.TextObjectFrom(Colored(("1 Main Street", 0x4D), ("Riverside", 0x4D), ("", 0)))!;

        Assert.That(text.Format.ForeColor, Is.EqualTo("#4D4D4D"));
    }

    [Test]
    public void TextInTwoColorsWithAFinalEnter_KeepsTheLastRecords()
    {
        var text = RptParser.TextObjectFrom(Colored(("1 Main Street", 0x4D), ("Riverside", 0x80), ("", 0x20)))!;

        Assert.That(text.Format.ForeColor, Is.EqualTo("#202020"));
    }

    [Test]
    public void TextEndingInALineOfTabs_PrintsInTheFontOfItsText()
    {
        // The tabs print nothing; taken from their font, the paragraph above printed in 12pt.
        var text = RptParser.TextObjectFrom(Paragraphs(("We certify the taxes are paid.", 10), ("\t\t\t", 12)))!;

        Assert.That(text.Format.FontSize, Is.EqualTo(10));
    }

    // A tag-8 font record in bold: a weight of 700.
    private static TslvRecord BoldFont(string family, int points) =>
        Record(8, [.. Mutf8(family), 0x20, 0x02, 0x01, 0x00, (byte)points, 0, 0, 0, 0, 0, 0, 0x02, 0xBC,
            0, 0, (byte)(points * 20 >> 8), (byte)(points * 20)]);

    [Test]
    public void TextInOneSizeWithBoldRunsAndAFinalEnter_PrintsInTheSizeOfItsText()
    {
        // A notice's paragraph in 14pt with its service in bold, then an empty paragraph in
        // 10pt: Crystal prints the paragraph in 14pt, its plain runs plain; taken from the last
        // font record it printed in 10pt.
        var records = new List<TslvRecord>
        {
            Record(165), Record(192, new byte[23]),
            Record(194, Mutf8("This is to advise that the ")), Font("Arial", 14), Record(195),
            Record(194, Mutf8("WATER SERVICE")), BoldFont("Arial", 14), Record(195),
            Record(194, Mutf8(" to this property has been disconnected.")), Font("Arial", 14), Record(195),
            Record(193), Record(192, new byte[23]), Record(194, Mutf8("")), Font("Arial", 10), Record(195), Record(193),
            Record(166),
        };
        var text = RptParser.TextObjectFrom(records)!;

        Assert.Multiple(() =>
        {
            Assert.That(text.Format.FontSize, Is.EqualTo(14));
            Assert.That(text.Format.FontName, Is.EqualTo("Arial"));
            Assert.That(text.Format.Bold, Is.False, "the longest run is plain");
        });
    }

    [Test]
    public void TextInTwoFontsWithAFinalEnter_KeepsTheLastFontRecord()
    {
        // Text in several fonts is drawn in the last run's; the empty line does not change that.
        var text = RptParser.TextObjectFrom(Paragraphs(("Number", 14), ("Code", 16), ("", 10)))!;

        Assert.That(text.Format.FontSize, Is.EqualTo(10));
    }

    // A tag-192 paragraph record whose byte 12 is its alignment: 1 left, 2 centre.
    private static TslvRecord Paragraph(byte align)
    {
        var data = new byte[23];
        data[12] = align;
        return Record(192, data);
    }

    [Test]
    public void TextAfterAnEmptyParagraph_PrintsInItsOwnParagraphsAlignment()
    {
        // An invoice's closing message, centred, typed after an empty paragraph set at the left:
        // Crystal centres it, and taken from the first paragraph it printed at the left.
        var records = new List<TslvRecord>
        {
            Record(165),
            Paragraph(1), Record(194, Mutf8("")), Font("Arial", 7), Record(195), Record(193),
            Paragraph(2), Record(194, Mutf8("Please read the back of this invoice.")), Font("Arial", 10), Record(195), Record(193),
            Paragraph(2), Record(194, Mutf8("Thank you.")), Font("Arial", 10), Record(195), Record(193),
            Record(166),
        };

        var text = RptParser.TextObjectFrom(records)!;

        Assert.That(text.Format.HAlign, Is.EqualTo(HorizontalAlignment.Center));
    }

    [Test]
    public void AFieldEmbeddedInText_KeepsItsNumberFormat()
    {
        var records = new List<TslvRecord> { Record(165), Record(192, new byte[23]),
            Record(194, Mutf8("Owing $")), Font("Arial", 10),
            Record(196, Mutf8("@Total")), Font("Arial", 10), NumberFormat(), NumberFormat(), Record(197),
            Record(195), Record(193), Record(166) };

        var text = RptParser.TextObjectFrom(records)!;

        Assert.That(text.FieldNumberFormats["@Total"], Is.EqualTo(("#,##0.00", "#,##0.00")));
    }

    // "{@Pay By}" typed into a letter is those characters, and Crystal prints them, though the
    // report has a formula of that name; only a field put into the text prints its value.
    [Test]
    public void BracesTypedIntoText_PrintAsTyped()
    {
        var records = new List<TslvRecord> { Record(165), Record(192, new byte[23]),
            Record(194, Mutf8("Pay by {@Pay By}, not later than ")), Font("Arial", 10),
            Record(196, Mutf8("@Last Day")), Font("Arial", 10), Record(197),
            Record(195), Record(193), Record(166) };
        var text = RptParser.TextObjectFrom(records)!;
        text.Bounds = new(0, 0, 8640, 240);
        var report = new ReportDefinition
        {
            Fields = [
                new FormulaField { Name = "Pay By", ResultType = "String", FormulaText = "\"May\"" },
                new FormulaField { Name = "Last Day", ResultType = "String", FormulaText = "\"June\"" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [text] }]
        };

        string rdl = new RdlConverter().Convert(report);

        Assert.That(text.TypedBraces, Is.EqualTo(new[] { "@Pay By" }));
        Assert.That(rdl, Does.Contain("=\"Pay by \" &amp; \"{@Pay By}\" &amp; \", not later than \" &amp; IIf("));
    }

    // A record holding one child, its payload as Crystal keeps it.
    private static TslvRecord Holding(int childTag, params byte[] payload) =>
        Record(childTag + 1, [0xE0, (byte)childTag, 0, 0, 0, 0, (byte)(payload.Length >> 8), (byte)payload.Length,
            .. payload.Select(b => (byte)(b ^ childTag))]);

    // "at {?Sale Date}" set to print the time alone, on a 12-hour clock with no leading zero, no
    // seconds and " am" and " pm": its time and its date and time records are read as a placed
    // field's are. On the machine's formats it is the machine's clock.
    [Test]
    public void AFieldsTimeInAText_IsRead()
    {
        byte[] clock = [0, 1, 1, 0, 2, .. Mutf8(" am"), .. Mutf8(" pm"), .. Mutf8(":"), .. Mutf8("")];
        List<TslvRecord> Records(byte machine) => [Record(165), Record(192, new byte[23]), Record(194, Mutf8("at ")), Font("Arial", 10),
            Record(196, Mutf8("?Sale Date")), Font("Arial", 10), Holding(240, 0, 0, 0, machine), Holding(246, clock),
            Holding(244, [3, .. Mutf8("  ")]), Record(197), Record(196, Mutf8("?Town")), Font("Arial", 10), Record(197),
            Record(195), Record(193), Record(166)];

        Assert.Multiple(() =>
        {
            Assert.That(RptParser.TextObjectFrom(Records(0))!.FieldTimes, Is.EqualTo(new Dictionary<string, EmbeddedTime>
                { ["?Sale Date"] = new("h':'mmtt", " am", " pm", 3, "  ", false) }));
            Assert.That(RptParser.TextObjectFrom(Records(1))!.FieldTimes, Is.EqualTo(new Dictionary<string, EmbeddedTime>
                { ["?Sale Date"] = new("h':'mm':'sstt", "AM", "PM", 3, "  ", true) }));
        });
    }

    // The same field twice in a text, "for the year 0" and "by June 30, 0.00": each prints in
    // the format it was given there. Both printed in the last one's.
    [Test]
    public void AFieldTwiceInAText_PrintsInEachPlacesFormat()
    {
        var records = new List<TslvRecord> { Record(165), Record(192, new byte[23]),
            Record(196, Mutf8("?Year")), Font("Arial", 10), NumberFormat(), NumberFormat(), Record(197),
            Record(194, Mutf8(" and ")), Font("Arial", 10),
            Record(196, Mutf8("?Year")), Font("Arial", 10), Record(197),
            Record(195), Record(193), Record(166) };
        Assert.That(RptParser.TextObjectFrom(records)!.FieldNumberFormats.Keys, Is.EqualTo(new[] { "?Year" }));
        records.InsertRange(11, [NumberFormat(), NumberFormat()]);
        Assert.That(RptParser.TextObjectFrom(records)!.FieldNumberFormats.Keys,
            Is.EqualTo(new[] { "?Year", TextObject.FormatKey("?Year", 2) }));

        var report = new ReportDefinition
        {
            Fields = [new ParameterField { Name = "Year", DataType = "Float64" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [new TextObject
            {
                Name = "Letter", Text = "For {?Year}, by {?Year}, {?Year}", Bounds = new(0, 0, 8640, 240),
                FieldNumberFormats = new()
                {
                    ["?Year"] = ("0", "0"), [TextObject.FormatKey("?Year", 2)] = ("#,##0.00", "#,##0.00"),
                },
            }] }]
        };

        string rdl = new RdlConverter().Convert(report);

        Assert.That(System.Text.RegularExpressions.Regex.Matches(rdl, @"Format\(Parameters!Year\.Value, ""([^""]+)""\)").Take(3).Select(m => m.Groups[1].Value),
            Is.EqualTo(new[] { "0", "#,##0.00", "0" }));
    }

    [Test]
    public void ANumberInsideText_PrintsInItsNumberFormat()
    {
        // "${@Total}" printed "$5096" for Crystal's "$5,096.00".
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", TableName = "Bills", DataType = "Float64" },
                      new FormulaField { Name = "Total", FormulaText = "{Bills.Amount}", ResultType = "Float64" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [new TextObject
            {
                Name = "Owing", Text = "Owing ${@Total}", Bounds = new(0, 0, 5760, 240),
                FieldNumberFormats = new() { ["@Total"] = ("\"$\"#,##0.00", "#,##0.00") },
            }] }],
        };

        string value = Textbox(Converted(report), "Owing").Element(Rdl + "Value")!.Value;

        Assert.That(value, Does.Contain("Format(Fields!Total.Value, \"#,##0.00\")"));
    }

    [Test]
    public void ANumberColumnInsideText_PrintsInItsNumberFormat()
    {
        // A Number column - which the field dictionary's type reads as "Currency" - whose
        // records are (no symbol, floating "$"): Crystal prints "$305.50", the second record's.
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Due", ColumnName = "Due", TableName = "Bills", DataType = "Currency" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [new TextObject
            {
                Name = "AmountDue", Text = "Amount due {Bills.Due}", Bounds = new(0, 0, 5760, 240),
                FieldNumberFormats = new() { ["Bills.Due"] = ("#,##0.00", "\"$\"#,##0.00") },
            }] }],
        };

        string value = Textbox(Converted(report), "AmountDue").Element(Rdl + "Value")!.Value;

        Assert.That(value, Does.Contain("$"));
    }

    [Test]
    public void ACurrencyColumnInsideText_PrintsInItsCurrencyFormat()
    {
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Price", ColumnName = "Price", TableName = "Items", DataType = "Float64", Currency = true }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [new TextObject
            {
                Name = "Cost", Text = "It costs {Items.Price}", Bounds = new(0, 0, 5760, 240),
                FieldNumberFormats = new() { ["Items.Price"] = ("\"$\"#,##0.00", "#,##0.00") },
            }] }],
        };

        string value = Textbox(Converted(report), "Cost").Element(Rdl + "Value")!.Value;

        Assert.That(value, Does.Contain("$"));
    }

    [Test]
    public void ACurrencyParameterInsideText_PrintsInItsCurrencyFormat()
    {
        // A Currency parameter whose records are (floating "$", no symbol): Crystal prints
        // "Fees are $0.00", the first record's; a Number parameter takes the second.
        TextObject Fee(string name, int top) => new()
        {
            Name = name, Text = "Fees are {?" + name + "}", Bounds = new(0, top, 5760, 240),
            FieldNumberFormats = new() { ["?" + name] = ("\"$\"#,##0.00", "#,##0.00") },
        };
        var report = new ReportDefinition
        {
            Fields = [new ParameterField { Name = "CurrencyFee", DataType = "Float64", Currency = true },
                      new ParameterField { Name = "NumberFee", DataType = "Float64" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 480,
                Objects = [Fee("CurrencyFee", 0), Fee("NumberFee", 240)] }],
        };

        var rdl = Converted(report);

        Assert.Multiple(() =>
        {
            Assert.That(Textbox(rdl, "CurrencyFee").Element(Rdl + "Value")!.Value, Does.Contain("$"));
            Assert.That(Textbox(rdl, "NumberFee").Element(Rdl + "Value")!.Value, Does.Not.Contain("$"));
        });
    }

    [Test]
    public void ALetterheadInTwoSizes_PrintsEachLineInItsOwnSize()
    {
        // The name in 18pt over the address in 10pt; one textbox has one font, and the whole
        // letterhead printed in 10pt.
        var letterhead = new TextObject
        {
            Name = "Letterhead", Text = "Town Office\nMain Street\nPhone", Bounds = new(0, 0, 7200, 1300),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("Town Office", "Arial", 18, false, false, false),
                    new TextRun("\nMain Street\nPhone", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1300, Objects = [letterhead] }],
        };

        var rdl = Converted(report);
        var name = Textbox(rdl, "Letterhead");
        var address = Textbox(rdl, "Letterhead_Line1");

        Assert.Multiple(() =>
        {
            Assert.That(name.Element(Rdl + "Value")!.Value, Is.EqualTo("Town Office"));
            Assert.That(FontSize(name), Is.GreaterThan(FontSize(address) * 1.5));
            Assert.That(Points(address, "Top"), Is.EqualTo(Points(name, "Top") + Points(name, "Height")).Within(0.01));
            Assert.That(Points(name, "Height"), Is.GreaterThan(18).And.LessThan(24));
            Assert.That(Points(address, "Top") + Points(address, "Height"), Is.EqualTo(65).Within(0.01));
        });
    }

    [Test]
    public void AnEmptyFirstParagraph_IsALineInItsOwnFont()
    {
        // A closing message typed after an empty paragraph in 8pt: Crystal sets the empty line
        // in 8pt. The line break that ends it carries its font; it was dropped, and the empty
        // line taken in the text's 12pt set the message lower in its box.
        var text = RptParser.TextObjectFrom(Paragraphs(("", 8), ("Please read the back.", 12)))!;

        Assert.Multiple(() =>
        {
            Assert.That(text.Text, Is.EqualTo("\nPlease read the back."));
            Assert.That(text.Runs.Select(r => (r.Text, r.FontSize)),
                Is.EqualTo(new[] { ("\n", (double?)8), ("Please read the back.", 12) }));
        });
    }

    [Test]
    public void AnEmptyFirstLineInItsOwnSize_IsOneLineOfThatSize()
    {
        // A signature block after an empty paragraph in 12pt, its lines in 10pt: the empty line
        // is one 12pt line above them, where it was counted as two.
        var signature = new TextObject
        {
            Name = "Signature", Text = "\nYours truly,\nThe Clerk", Bounds = new(0, 0, 7200, 1300),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("\n", "Arial", 12, false, false, false),
                    new TextRun("Yours truly,\nThe Clerk", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1300, Objects = [signature] }],
        };

        var rdl = Converted(report);
        var empty = Textbox(rdl, "Signature");
        var lines = Textbox(rdl, "Signature_Line1");

        Assert.Multiple(() =>
        {
            Assert.That(empty.Element(Rdl + "Value")!.Value, Is.Empty);
            Assert.That(Points(empty, "Height"), Is.GreaterThan(12).And.LessThan(16), "one 12pt line");
            Assert.That(lines.Element(Rdl + "Value")!.Value, Does.StartWith("=\"Yours truly,\""));
            Assert.That(Points(lines, "Top"), Is.EqualTo(Points(empty, "Top") + Points(empty, "Height")).Within(0.01));
        });
    }

    [Test]
    public void AHeadingOverParagraphsWithBoldWords_PrintsEachInItsOwnSizeAndStyles()
    {
        // A notice's 12pt underlined heading over 11pt paragraphs with bold words in them.
        // The size changes only where a line ends, but the bold words begin inside a line;
        // the whole notice printed plain in the object's own 10pt.
        var notice = new TextObject
        {
            Name = "Notice", Text = "Outstanding Taxes\n\nPlease note, payment is due now.", Bounds = new(0, 0, 7200, 1300),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("Outstanding Taxes\n", "Arial", 12, true, false, true),
                    new TextRun("\nPlease note", "Arial", 11, true, false, false),
                    new TextRun(", payment is due now.", "Arial", 11, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1300, Objects = [notice] }],
        };

        var rdl = Converted(report);
        var heading = Textbox(rdl, "Notice");
        var body = Textbox(rdl, "Notice_Line1");
        var bodyStyle = body.Element(Rdl + "Style")!;

        Assert.Multiple(() =>
        {
            Assert.That(heading.Element(Rdl + "Value")!.Value, Is.EqualTo("=\"Outstanding Taxes\" & Chr(10) & \"\""));
            Assert.That((string?)heading.Element(Rdl + "Style")!.Element(Rdl + "FontWeight"), Is.EqualTo("Bold"));
            Assert.That(FontSize(heading), Is.GreaterThan(FontSize(body)));
            Assert.That((string?)bodyStyle.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That(body.Element(Rdl + "Value")!.Value, Does.StartWith("<span style=\"line-break-font:Arial 15 Bold\"><span style=\"line-height:13.5pt\"><span style=\"font-size:9.65pt\"><b>Please note</b></span></span></span>, payment"));
            Assert.That(Points(body, "Top"), Is.EqualTo(Points(heading, "Top") + Points(heading, "Height")).Within(0.01));
            Assert.That(Points(body, "Top") + Points(body, "Height"), Is.EqualTo(65).Within(0.01));
        });
    }

    // A size that changes inside a line has no line to split the text at, and the object
    // stays whole.
    [Test]
    public void ASizeThatChangesInsideALine_KeepsTheObjectWhole()
    {
        var notice = new TextObject
        {
            Name = "Notice", Text = "Amount Due: 12.00", Bounds = new(0, 0, 7200, 600),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("Amount Due: ", "Arial", 10, true, false, false),
                    new TextRun("12.00", "Arial", 14, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 600, Objects = [notice] }],
        };

        var rdl = Converted(report);

        Assert.That(rdl.Descendants(Rdl + "Textbox").Select(t => (string?)t.Attribute("Name")), Is.EqualTo(new[] { "Notice" }));
    }

    [Test]
    public void ASizeThatChangesInsideALine_PrintsEachRunInItsOwnFontAndSize()
    {
        // A notice's paragraph in Arial 10 that goes on in Calibri 11 mid-line, with a bullet
        // in Symbol printed all in the object's one font, and the bullet came out a middle dot.
        var notice = new TextObject
        {
            Name = "Notice", Text = "Amount due now. Interest is added monthly.\n·\tPay by cheque.", Bounds = new(0, 0, 7200, 900),
            Format = new ObjectFormat { FontName = "Calibri", FontSize = 11, IsTextObject = true },
            Runs = [new TextRun("Amount due now. ", "Arial", 10, false, false, false),
                    new TextRun("Interest is added monthly.", "Calibri", 11, false, false, false),
                    new TextRun("\n·\t", "Symbol", 11, false, false, false),
                    new TextRun("Pay by cheque.", "Calibri", 11, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 900, Objects = [notice] }],
        };

        var rdl = Converted(report);

        var box = rdl.Descendants(Rdl + "Textbox").Single();
        var style = box.Element(Rdl + "Style")!;
        string value = box.Element(Rdl + "Value")!.Value;
        Assert.Multiple(() =>
        {
            Assert.That((string?)style.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That((string?)style.Element(Rdl + "FontFamily"), Is.EqualTo("Arial"), "the first line's font");
            Assert.That(value, Does.StartWith("<span style=\"line-break-font:Arial 13\">Amount due now. </span><span style=\"font-family:Calibri;font-size:"));
            Assert.That(value, Does.Contain(";line-height:"));
            Assert.That(value, Does.Contain("<span style=\"font-family:Symbol;font-size:"));
            Assert.That(value, Does.Contain("\">Pay by cheque.</span>"));
        });
    }

    [Test]
    public void ARunInGabriola_IsDrawnAtTheEmCrystalDrawsItAt()
    {
        // Crystal draws a font at the em GDI makes of its point size, the cell its usWinAscent
        // and usWinDescent span: Gabriola's are 2440 and 1330 to an em of 2048, so a 36pt run
        // is drawn at an em of 19.56pt, about half the 36pt it was drawn at. A letterhead's
        // motto in Gabriola printed twice as wide as Crystal's.
        var motto = new TextObject
        {
            Name = "Motto", Text = "Since 1900 A Place to Grow", Bounds = new(0, 0, 8640, 1080),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 12, HAlign = HorizontalAlignment.Center, IsTextObject = true },
            Runs = [new TextRun("Since 1900 ", "Arial", 12, false, false, false),
                    new TextRun("A Place to Grow", "Gabriola", 36, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1080, Objects = [motto] }],
        };

        string value = Textbox(Converted(report), "Motto").Element(Rdl + "Value")!.Value;
        var size = System.Text.RegularExpressions.Regex.Match(value, @"font-family:Gabriola;font-size:([0-9.]+)pt");

        Assert.That(size.Success, value);
        Assert.That(double.Parse(size.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
            Is.EqualTo(36.0 * 2048 / (2440 + 1330)).Within(0.01));
    }

    [Test]
    public void ALetterWhoseParagraphsWrap_StaysOneTextbox()
    {
        // Split, each piece was as tall as its hard lines and lost the lines its paragraph
        // wrapped onto.
        var text = new TextObject
        {
            Name = "Letter", Text = "Notice\nThe amount shown above includes interest to the date of this letter and must be paid in full.\nYours truly",
            Bounds = new(0, 0, 4320, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 11, IsTextObject = true },
            Runs = [new TextRun("Notice", "Arial", 12, true, false, false),
                    new TextRun("\nThe amount shown above includes interest to the date of this letter and must be paid in full.", "Arial", 10, false, false, false),
                    new TextRun("\nYours truly", "Arial", 11, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [text] }],
        };

        var rdl = Converted(report);

        Assert.That(rdl.Descendants(Rdl + "Textbox").Count(t => ((string?)t.Attribute("Name"))?.StartsWith("Letter") == true),
            Is.EqualTo(1));
    }

    [Test]
    public void BoldAndUnderlinedWordsInAParagraph_PrintInTheirOwnStyle()
    {
        // A notice's paragraph in 10pt with its service in bold and its contact underlined:
        // Crystal prints each run in its own style; one textbox printed it all plain.
        var text = new TextObject
        {
            Name = "Notice", Text = "The WATER SERVICE ends on  {Notices.Contact} & after.\nThank you",
            Bounds = new(0, 0, 7200, 720),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("The ", "Arial", 10, false, false, false),
                    new TextRun("WATER SERVICE", "Arial", 10, true, false, false),
                    new TextRun(" ends on  ", "Arial", 10, false, false, false),
                    new TextRun("{Notices.Contact}", "Arial", 10, false, false, true),
                    new TextRun(" & after.\nThank you", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Contact", ColumnName = "Contact", TableName = "Notices", DataType = "String" }],
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 720, Objects = [text] }],
        };

        var notice = Textbox(Converted(report), "Notice");

        Assert.Multiple(() =>
        {
            Assert.That((string?)notice.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That(notice.Element(Rdl + "Value")!.Value, Does.Contain(
                "The <span style=\"\"line-break-font:Arial 13 Bold\"\"><span style=\"\"font-size:8.75pt\"\"><b>WATER SERVICE</b></span></span> ends on&nbsp; <span style=\"\"text-decoration:underline\"\">"));
            Assert.That(notice.Element(Rdl + "Value")!.Value, Does.Contain("</span> &amp; after.<br>Thank you"));
            Assert.That(notice.Element(Rdl + "Value")!.Value, Does.Contain("Replace(Replace(Replace(Replace(Replace(Replace(CStr("),
                "a field's value has its own line breaks and tags made html");
        });
    }

    [Test]
    public void AFormulaNamedWithTwoSpacesInARow_PrintsItsValueInRichText()
    {
        // The spaces inside the reference were written as html's &nbsp;, the formula was not
        // found under that name, and the reference printed as written.
        var text = new TextObject
        {
            Name = "Deed", Text = "Did on the {@day of  sale} day of the month, purchase",
            Bounds = new(0, 0, 7200, 720),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("Did on the {@day of  sale} day of the month, ", "Arial", 10, false, false, false),
                    new TextRun("purchase", "Arial", 10, true, false, false)],
        };
        var report = new ReportDefinition
        {
            Fields = [new FormulaField { Name = "day of  sale", FormulaText = "\"1st\"" }],
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 720, Objects = [text] }],
        };

        string value = Textbox(Converted(report), "Deed").Element(Rdl + "Value")!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(value, Does.Not.Contain("{@"));
            Assert.That(value, Does.Contain("<b>purchase</b>"));
        });
    }

    // Paragraphs, each a tag-192 record whose byte 12 is its alignment (1 left, 2 centre, 4
    // justified), with its text in 10pt Arial.
    private static List<TslvRecord> AlignedParagraphs(params (string Text, byte Align)[] paragraphs)
    {
        var records = new List<TslvRecord> { Record(165) };
        foreach (var (text, align) in paragraphs)
        {
            var paragraph = new byte[23];
            paragraph[12] = align;
            records.AddRange([Record(192, paragraph), Record(194, Mutf8(text)), Font("Arial", 10), Record(195), Record(193)]);
        }
        records.Add(Record(166));
        return records;
    }

    [Test]
    public void ParagraphsAlignedApart_AreReadWithWhereEachStarts()
    {
        var text = RptParser.TextObjectFrom(AlignedParagraphs(("", 1), ("TITLE", 2), ("Name:", 1), ("", 2), ("Signed", 4)))!;
        var alike = RptParser.TextObjectFrom(AlignedParagraphs(("Name:", 1), ("", 2), ("Address:", 1)))!;

        Assert.Multiple(() =>
        {
            Assert.That(text.Text, Is.EqualTo("\nTITLE\nName:\n\nSigned"), "the empty paragraph before the text is a line");
            Assert.That(text.Paragraphs, Is.EqualTo(new[]
            {
                new TextParagraph(0, HorizontalAlignment.Left),
                new TextParagraph(1, HorizontalAlignment.Center), new TextParagraph(7, HorizontalAlignment.Left),
                new TextParagraph(13, HorizontalAlignment.Center), new TextParagraph(14, HorizontalAlignment.Justify),
            }));
            Assert.That(alike.Paragraphs, Is.Empty, "an empty paragraph's alignment does not print");
        });
    }

    [Test]
    public void ParagraphsAlignedApart_PrintEachInItsOwnAlignment()
    {
        // A form's centred heading over its lines at the left, and a centred note after an
        // empty line: Crystal aligns each paragraph on its own; one textbox centred them all.
        var form = new TextObject
        {
            Name = "Form", Text = "PLEASE ATTACH A CHEQUE\nAccount Type:  Savings\n\nThank you",
            Bounds = new(0, 0, 9000, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, HAlign = HorizontalAlignment.Center, IsTextObject = true },
            Paragraphs = [new(0, HorizontalAlignment.Center), new(23, HorizontalAlignment.Left),
                          new(46, HorizontalAlignment.Left), new(47, HorizontalAlignment.Center)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [form] }],
        };

        var box = Textbox(Converted(report), "Form");

        Assert.Multiple(() =>
        {
            Assert.That((string?)box.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That(box.Element(Rdl + "Value")!.Value, Is.EqualTo(
                "<div style=\"text-align:center\">PLEASE ATTACH A CHEQUE</div><div style=\"text-align:left\">Account Type:&nbsp; Savings</div>"
                + "<div style=\"text-align:left\">&nbsp;</div><div style=\"text-align:center\">Thank you</div>"));
            Assert.That((string?)box.Element(Rdl + "Custom")?.Element(Rdl + "WrapInset"), Does.EndWith("pt"),
                "the lines break short of the right edge, and are aligned against the object's own");
            Assert.That((string?)box.Element(Rdl + "Style")!.Element(Rdl + "PaddingLeft"), Is.Null.Or.EqualTo("0pt"));
        });
    }

    [Test]
    public void AParagraphsIndents_AreRead()
    {
        // data[0..3] the left indent, data[4..7] the right and data[8..11] the first line's,
        // from the left one: a bullet's paragraph, its first line hanging left of the rest.
        var bullet = new byte[23];
        bullet[12] = 1;
        (bullet[2], bullet[3]) = (0x02, 0x2B);                                              // 555
        (bullet[6], bullet[7]) = (0x01, 0x68);                                              // 360
        (bullet[8], bullet[9], bullet[10], bullet[11]) = (0xFF, 0xFF, 0xFD, 0xD9);          // -551
        var plain = new byte[23];
        plain[12] = 1;
        List<TslvRecord> Records(byte[] second) =>
        [
            Record(165),
            Record(192, plain), Record(194, Mutf8("Please note:")), Font("Arial", 10), Record(195), Record(193),
            Record(192, second), Record(194, Mutf8("Pay by cheque.")), Font("Arial", 10), Record(195), Record(193),
            Record(166),
        ];

        var text = RptParser.TextObjectFrom(Records(bullet))!;
        var unindented = RptParser.TextObjectFrom(Records(plain))!;

        Assert.Multiple(() =>
        {
            Assert.That(text.Paragraphs, Is.EqualTo(new[]
            {
                new TextParagraph(0, HorizontalAlignment.Left),
                new TextParagraph(13, HorizontalAlignment.Left) { LeftIndentTwips = 555, RightIndentTwips = 360, FirstLineIndentTwips = -551 },
            }));
            Assert.That(unindented.Paragraphs, Is.Empty, "paragraphs aligned alike with no indent need not be told apart");
        });
    }

    [Test]
    public void EachParagraphsLineSpacing_IsRead()
    {
        // data[16] is 1 and data[19..22] the multiple, in 8.24 fixed point: a heading at single
        // spacing over a paragraph at 1.1.
        static byte[] Spaced(byte b19, byte b20, byte b21)
        {
            var data = new byte[23];
            (data[12], data[16], data[19], data[20], data[21]) = (1, 1, b19, b20, b21);
            return data;
        }
        List<TslvRecord> records =
        [
            Record(165),
            Record(192, Spaced(0x01, 0x00, 0x00)), Record(194, Mutf8("Notice")), Font("Arial", 12), Record(195), Record(193),
            Record(192, Spaced(0x01, 0x19, 0x99)), Record(194, Mutf8("Tenders close at noon.")), Font("Arial", 12), Record(195), Record(193),
            Record(166),
        ];

        var text = RptParser.TextObjectFrom(records)!;

        Assert.Multiple(() =>
        {
            Assert.That(text.Paragraphs.Select(p => p.LineSpacing), Is.EqualTo(new[] { 1.0, 0x01199900 / 16777216.0 }));
            Assert.That(text.Format.LineSpacing, Is.EqualTo(1.0), "the text is set at its first paragraph's");
        });
    }

    [Test]
    public void AParagraphWhoseSpacingIsNotRead_IsSpacedAsTheText()
    {
        // A double-spaced text whose first paragraph's record is too short to hold a spacing: the
        // paragraph is spaced as the rest, not taken as single and set apart.
        var unspaced = new byte[20];
        unspaced[12] = 1;
        var spaced = new byte[23];
        (spaced[12], spaced[16], spaced[19]) = (1, 1, 0x02);
        List<TslvRecord> records =
        [
            Record(165),
            Record(192, unspaced), Record(194, Mutf8("This is to certify")), Font("Arial", 10), Record(195), Record(193),
            Record(192, spaced), Record(194, Mutf8("that the amount was paid.")), Font("Arial", 10), Record(195), Record(193),
            Record(166),
        ];

        var text = RptParser.TextObjectFrom(records)!;

        Assert.Multiple(() =>
        {
            Assert.That(text.Format.LineSpacing, Is.EqualTo(2.0));
            Assert.That(text.Paragraphs, Is.Empty, "paragraphs spaced alike need not be told apart");
        });
    }

    [Test]
    public void AParagraphsSpacing_IsReadWhateverItsSixteenthByte()
    {
        // A tender notice's paragraph at 1.1 with 3 in data[16], under a title at single spacing:
        // its spacing was not read, and it was set at the title's.
        static byte[] Spaced(byte b16, byte b20, byte b21)
        {
            var data = new byte[23];
            (data[12], data[16], data[19], data[20], data[21]) = (1, b16, 0x01, b20, b21);
            return data;
        }
        List<TslvRecord> records =
        [
            Record(165),
            Record(192, Spaced(1, 0x00, 0x00)), Record(194, Mutf8("Notice")), Font("Arial", 12), Record(195), Record(193),
            Record(192, Spaced(3, 0x19, 0x99)), Record(194, Mutf8("Tenders close at noon.")), Font("Arial", 12), Record(195), Record(193),
            Record(166),
        ];

        var text = RptParser.TextObjectFrom(records)!;

        Assert.That(text.Paragraphs.Select(p => p.LineSpacing), Is.EqualTo(new[] { 1.0, 0x01199900 / 16777216.0 }));
    }

    [Test]
    public void AParagraphSpacedApart_HasItsOwnLineHeight()
    {
        // A tender notice's paragraphs at 1.1 under a title at single spacing: the box is set at
        // the title's, and the paragraph's lines ran closer than Crystal's.
        var notice = new TextObject
        {
            Name = "Notice", Text = "Notice\nTenders close at noon.",
            Bounds = new(0, 0, 9000, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 12, IsTextObject = true },
            Paragraphs = [new(0, HorizontalAlignment.Left), new(7, HorizontalAlignment.Left) { LineSpacing = 1.1 }],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [notice] }],
        };

        var box = Textbox(Converted(report), "Notice");
        string value = box.Element(Rdl + "Value")!.Value;
        double boxPitch = double.Parse(((string)box.Element(Rdl + "Style")!.Element(Rdl + "LineHeight")!).TrimEnd('p', 't'),
            System.Globalization.CultureInfo.InvariantCulture);
        var paragraphPitch = System.Text.RegularExpressions.Regex.Match(value, @"line-height:([0-9.]+)pt");

        Assert.Multiple(() =>
        {
            Assert.That((string?)box.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That(value, Does.Contain("<div style=\"text-align:left\">Notice</div>"));
            Assert.That(paragraphPitch.Success, Is.True, "the paragraph has a line height of its own");
            Assert.That(double.Parse(paragraphPitch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                Is.EqualTo(boxPitch * 1.1).Within(0.01));
        });
    }

    [Test]
    public void AnEmptyParagraph_IsALineInTheFontOfTheBreakThatOpensIt()
    {
        // A notice's empty line typed in 8pt between paragraphs in 12pt: Crystal sets it at 8pt's
        // pitch, and it was a 12pt line.
        var notice = new TextObject
        {
            Name = "Notice", Text = "Notice to all\n\nPay now.",
            Bounds = new(0, 0, 9000, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 12, IsTextObject = true },
            Runs =
            [
                new TextRun("Notice", "Arial", 12, false, false, false),
                new TextRun(" to all", "Arial", 10, false, false, false),
                new TextRun("\n", "Arial", 8, false, false, false),
                new TextRun("\nPay now.", "Arial", 12, false, false, false),
            ],
            Paragraphs = [new(0, HorizontalAlignment.Center), new(14, HorizontalAlignment.Left), new(15, HorizontalAlignment.Left)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [notice] }],
        };

        string value = Textbox(Converted(report), "Notice").Element(Rdl + "Value")!.Value;

        Assert.That(value, Does.Contain("<div style=\"text-align:left\"><span style=\"font-family:Arial;font-size:")
            .And.Contain(";line-height:10.5pt\"><span style=\"line-height:10.2pt\">&nbsp;</span></span></div>"),
            "its own pitch, less what the 12pt line after it stands lower by than an 8pt one");
    }

    [Test]
    public void AnEmptyParagraphOpenedByABoldBreak_IsABoldLine()
    {
        // A heading in bold, an empty line, and plain text: the empty line opens with the
        // heading's bold line break, and Crystal sets it at bold's taller pitch.
        var notice = new TextObject
        {
            Name = "Notice", Text = "Heading\n\nPay now.",
            Bounds = new(0, 0, 9000, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 11, IsTextObject = true },
            Runs =
            [
                new TextRun("Heading\n", "Arial", 11, true, false, false),
                new TextRun("\nPay ", "Arial", 11, false, false, false),
                new TextRun("now.", "Arial", 11, true, false, false),
            ],
            Paragraphs = [new(0, HorizontalAlignment.Center), new(8, HorizontalAlignment.Left), new(9, HorizontalAlignment.Left)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [notice] }],
        };

        string value = Textbox(Converted(report), "Notice").Element(Rdl + "Value")!.Value;

        Assert.That(value, Does.Contain("<div style=\"text-align:left\"><span style=\"line-height:13.5pt\">&nbsp;</span></div>"));
    }

    private static XElement Notice(string text, double size, int height, TextRun[] runs, params TextParagraph[] paragraphs) =>
        Textbox(Converted(new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 4000, Objects = [new TextObject
            {
                Name = "Notice", Text = text, Bounds = new(0, 0, 6000, height),
                Format = new ObjectFormat { FontName = "Calibri", FontSize = size, IsTextObject = true,
                    MainRun = runs.MaxBy(r => r.Text.Length) },
                Runs = [.. runs], Paragraphs = [.. paragraphs],
            }] }],
        }), "Notice");

    // How much lower than the engine Crystal sets a line in this size, and its pitch.
    private static (double Drop, double Pitch) CalibriLine(double size)
    {
        var style = Notice("One line", size, 1440, []).Element(Rdl + "Style")!;
        return (Points(style, "PaddingTop"), Points(style, "LineHeight"));
    }

    // A 14pt title, an empty line and an 11pt paragraph that wraps. Crystal draws each line's
    // baseline its own font's ascent below the line's top, which the engine sets higher by an
    // amount that goes with the font: the box's top padding makes up the title's, and the height
    // of the one-line paragraphs the difference where the font changes. The padding was the
    // paragraph's, so both were set high.
    [Test]
    public void ATitleOverALetterInASmallerFont_StandsWhereCrystalSetsIt_AndSoDoesTheLetter()
    {
        const string body = "Your payments are set to come out of your account on the fifteenth day of each month, "
            + "and the amount shown above was worked out by dividing the year's amount by twelve";
        // The full stop in a size of its own keeps the text one box.
        var notice = Notice("Notice\n\n" + body + ".", 10, 1440,
            [new("Notice", "Calibri", 14, true, false, false), new("\n", "Calibri", 10, false, false, false),
                new("\n" + body, "Calibri", 11, false, false, false), new(".", "Calibri", 10, false, false, false)],
            new(0, HorizontalAlignment.Center), new(7, HorizontalAlignment.Justify), new(8, HorizontalAlignment.Justify));
        var (title, empty, letter) = (CalibriLine(14), CalibriLine(10), CalibriLine(11));
        double?[] heights = [.. notice.Element(Rdl + "Value")!.Value.Split("<div ").Skip(1)
            .Select(div => System.Text.RegularExpressions.Regex.Matches(div, "line-height:([0-9.]+)pt").LastOrDefault())
            .Select(m => m is null ? (double?)null : double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))];

        Assert.Multiple(() =>
        {
            Assert.That(title.Drop, Is.GreaterThan(letter.Drop + 0.5), "a larger font stands lower");
            Assert.That(Points(notice.Element(Rdl + "Style")!, "PaddingTop"), Is.EqualTo(title.Drop).Within(0.06), "the title's own");
            Assert.That(heights, Has.Length.EqualTo(3));
            Assert.That(heights[0], Is.EqualTo(title.Pitch + empty.Drop - title.Drop).Within(0.06), "the title's line gives up the difference");
            Assert.That(heights[1], Is.EqualTo(empty.Pitch + letter.Drop - empty.Drop).Within(0.06), "and the empty one makes up its own");
        });
    }

    // A title in Arial Black over lines in Arial, for the screen. Crystal sets the title's line at
    // Arial Black's own pitch there, 33 pixels at 18pt, and its baseline at Arial Black's ascent;
    // with no pitch held for the family the converter set the box by the Arial lines' drop
    // against Arial Black's ascent, and the title and every line under it printed 10pt and more
    // too high.
    [Test]
    public void AnArialBlackTitleOverArialLines_StandsWhereCrystalSetsIt()
    {
        XElement Box(string text, TextRun[] runs, string family = "Arial", double size = 10) => Textbox(Converted(new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 4000, Objects = [new TextObject
            {
                Name = "Heading", Text = text, Bounds = new(0, 0, 9000, 1500),
                Format = new ObjectFormat { FontName = family, FontSize = size, IsTextObject = true, CanGrow = true,
                    HAlign = HorizontalAlignment.Center, MainRun = runs.MaxBy(r => r.Text.Length) },
                Runs = [.. runs],
            }] }],
        }), "Heading");
        const string under = "\nIssued by the clerk of the district\n\n\nUnder the assessment act";
        var heading = Box("Certificate" + under,
            [new("Certificate", "Arial Black", 18, false, false, false), new(under, "Arial", 10, false, false, false)]);
        var title = Box("Certificate", [new("Certificate", "Arial Black", 18, false, false, false)], "Arial Black", 18)
            .Element(Rdl + "Style")!;
        var line = Box("Issued by the clerk of the district", [new("Issued by the clerk of the district", "Arial", 10, false, false, false)])
            .Element(Rdl + "Style")!;
        double titleDrop = Points(title, "PaddingTop"), lineDrop = Points(line, "PaddingTop");
        var titleLine = System.Text.RegularExpressions.Regex.Match(heading.Element(Rdl + "Value")!.Value, "line-height:([0-9.]+)pt");

        Assert.Multiple(() =>
        {
            Assert.That(Points(heading.Element(Rdl + "Style")!, "PaddingTop"), Is.EqualTo(titleDrop).Within(0.06), "the title's own drop");
            Assert.That(titleLine.Success, Is.True, "the title's line has its own height");
            Assert.That(double.Parse(titleLine.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                Is.EqualTo(24.75 + lineDrop - titleDrop).Within(0.06), "Arial Black's 33 pixels, less the drop the next line makes up");
        });
    }

    // A box that may not grow is padded at the bottom to fit Crystal's count of lines. Counted at
    // a 14pt title's pitch, a box with room for the title and nine lines in 10pt lost the last.
    [Test]
    public void AFixedBoxUnderALargerTitle_LeavesRoomForTheLettersLines()
    {
        var (title, letter) = (CalibriLine(14), CalibriLine(10));
        string body = string.Join("\n", Enumerable.Range(1, 9).Select(i => $"Line {i}"));
        double height = title.Pitch + 9 * letter.Pitch + 0.5;
        var notice = Notice("Notice\n" + body, 10, (int)(height * 20),
            [new("Notice\n", "Calibri", 14, true, false, false), new(body[..^1], "Calibri", 10, false, false, false),
                new(body[^1..], "Calibri", 9, false, false, false)],
            [new(0, HorizontalAlignment.Center), .. Enumerable.Range(0, 9).Select(i => new TextParagraph(7 + i * 7, HorizontalAlignment.Left))]);
        var style = notice.Element(Rdl + "Style")!;

        // The engine prints a line whose letters, an em tall in Calibri, end above the padding.
        double lettersEnd = title.Drop + title.Pitch + (letter.Drop - title.Drop) + 8 * letter.Pitch + 8.2;
        Assert.That((int)(height * 20) / 20.0 - Points(style, "PaddingBottom"), Is.GreaterThanOrEqualTo(lettersEnd));
    }

    [Test]
    public void ABoldRunTallerThanItsText_SetsItsLineAtItsOwnPitch()
    {
        // 11pt Arial for the screen is 17 pixels a line upright and 18 bold: Crystal sets a line
        // holding bold words at the taller pitch. At 10pt both are 16 pixels, and nothing changes.
        string Written(double size)
        {
            var text = new TextObject
            {
                Name = "Terms", Text = "Tenders close at noon.",
                Bounds = new(0, 0, 9000, 1440),
                Format = new ObjectFormat { FontName = "Arial", FontSize = size, IsTextObject = true },
                Runs =
                [
                    new TextRun("Tenders close ", "Arial", size, false, false, false),
                    new TextRun("at noon.", "Arial", size, true, false, false),
                ],
            };
            var report = new ReportDefinition
            {
                Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [text] }],
            };
            var box = Textbox(Converted(report), "Terms");
            return (string)box.Element(Rdl + "Style")!.Element(Rdl + "LineHeight")! + " " + box.Element(Rdl + "Value")!.Value;
        }

        Assert.Multiple(() =>
        {
            Assert.That(Written(11), Is.EqualTo("12.75pt Tenders close <span style=\"line-break-font:Arial 15 Bold\"><span style=\"line-height:13.5pt\"><span style=\"font-size:9.65pt\"><b>at noon.</b></span></span></span>"));
            Assert.That(Written(10), Is.EqualTo("12pt Tenders close <span style=\"line-break-font:Arial 13 Bold\"><span style=\"font-size:8.75pt\"><b>at noon.</b></span></span>"));
        });
    }

    [Test]
    public void AFixedBoxWithBoldWords_LeavesRoomForTheirTallerLines()
    {
        // A box that may not grow is padded at the bottom to fit Crystal's count of lines; lines
        // with bold words in 11pt Arial are 0.75pt further apart, and the last lost its room.
        double BottomPadding(bool bold)
        {
            var text = new TextObject
            {
                Name = "Terms", Text = "Pay by cheque\nor at the office.\nThank you.",
                Bounds = new(0, 0, 9000, 900),
                Format = new ObjectFormat { FontName = "Arial", FontSize = 11, IsTextObject = true },
                Runs =
                [
                    new TextRun("Pay by ", "Arial", 11, false, false, false),
                    new TextRun("cheque", "Arial", 11, bold, false, !bold),
                    new TextRun("\nor at the office.\nThank you.", "Arial", 11, false, false, false),
                ],
            };
            var report = new ReportDefinition
            {
                Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 900, Objects = [text] }],
            };
            var style = Textbox(Converted(report), "Terms").Element(Rdl + "Style")!;
            return double.Parse(((string)style.Element(Rdl + "PaddingBottom")!).TrimEnd('p', 't'),
                System.Globalization.CultureInfo.InvariantCulture);
        }

        Assert.That(BottomPadding(bold: true), Is.EqualTo(BottomPadding(bold: false) - 2 * 0.75).Within(0.3),
            "the room for the lines above the last is left at the bold pitch");
    }

    [Test]
    public void IndentedParagraphs_PrintInsideTheirIndents()
    {
        // A notice's bullets, each hanging left of its text, under a paragraph indented at both
        // sides: a textbox has no indent, so every line started at its left edge and ran to its right.
        var notice = new TextObject
        {
            Name = "Notice", Text = "Amounts are due on receipt.\n*\tPay by cheque.\n{Notices.Contact}\nThank you",
            Bounds = new(0, 0, 9000, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Paragraphs = [new(0, HorizontalAlignment.Justify) { LeftIndentTwips = 283, RightIndentTwips = 283 },
                          new(28, HorizontalAlignment.Left) { LeftIndentTwips = 555, FirstLineIndentTwips = -551 },
                          new(45, HorizontalAlignment.Left),
                          new(63, HorizontalAlignment.Left)],
        };
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Contact", ColumnName = "Contact", TableName = "Notices", DataType = "String" }],
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [notice] }],
        };

        var box = Textbox(Converted(report), "Notice");
        string value = box.Element(Rdl + "Value")!.Value;

        Assert.Multiple(() =>
        {
            Assert.That((string?)box.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That(value, Does.Contain("<div style=\"\"text-align:justify;margin-left:14.15pt;margin-right:14.15pt\"\">Amounts are due on receipt.</div>"));
            Assert.That(value, Does.Contain("<div style=\"\"text-align:left;margin-left:27.75pt;text-indent:-27.55pt\"\">*<tab>Pay by cheque.</div>"));
            Assert.That(value, Does.Contain("<br></div><div style=\"\"text-align:left\"\">Thank you</div>"),
                "a paragraph of nothing but a field keeps its line when the field is empty");
        });
    }

    [Test]
    public void JustifiedWordsInBold_PrintInTheirOwnStyle()
    {
        // A justified notice with its amount in bold: the engine spreads justified html lines,
        // so the runs are written as html as in text at the left, breaking short by WrapInset.
        var notice = new TextObject
        {
            Name = "Notice", Text = "The amount of $10.00 is due on receipt of this notice, and must be paid in full by the date shown.",
            Bounds = new(0, 0, 4320, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, HAlign = HorizontalAlignment.Justify, IsTextObject = true },
            Runs = [new TextRun("The amount of ", "Arial", 10, false, false, false),
                    new TextRun("$10.00", "Arial", 10, true, false, false),
                    new TextRun(" is due on receipt of this notice, and must be paid in full by the date shown.", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [notice] }],
        };

        var box = Textbox(Converted(report), "Notice");

        Assert.Multiple(() =>
        {
            Assert.That((string?)box.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That((string?)box.Element(Rdl + "Style")!.Element(Rdl + "TextAlign"), Is.EqualTo("Justified"));
            Assert.That(box.Element(Rdl + "Value")!.Value, Does.StartWith("The amount of <span style=\"line-break-font:Arial 13 Bold\"><span style=\"font-size:8.75pt\"><b>$10.00</b></span></span> is due"));
            Assert.That((string?)box.Element(Rdl + "Custom")?.Element(Rdl + "WrapInset"), Does.EndWith("pt"));
        });
    }

    [Test]
    public void BoldWordsInAParagraph_AreDrawnAtTheBoldEm()
    {
        // Crystal draws a bold run at the em GDI gives the bold face, as it does a bold field:
        // Arial Bold 12 at 10.5pt, its upright face at 10.75pt. A notice's bold line was drawn at
        // the upright em and printed 2.4% wider than Crystal's.
        var notice = new TextObject
        {
            Name = "Notice", Text = "Please note: TAKE NOTICE THAT THE AMOUNT IS DUE.",
            Bounds = new(0, 0, 8640, 720),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 12, IsTextObject = true },
            Runs = [new TextRun("Please note: ", "Arial", 12, false, false, false),
                    new TextRun("TAKE NOTICE THAT THE AMOUNT IS DUE.", "Arial", 12, true, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 720, Objects = [notice] }],
        };

        var box = Textbox(Converted(report), "Notice");

        Assert.Multiple(() =>
        {
            Assert.That(FontSize(box), Is.EqualTo(10.75).Within(0.001), "the upright em");
            Assert.That(box.Element(Rdl + "Value")!.Value, Does.Contain(
                "<span style=\"font-size:10.5pt\"><b>TAKE NOTICE THAT THE AMOUNT IS DUE.</b></span>"));
        });
    }

    [Test]
    public void BoldWordsInABoldTextObject_AreDrawnAtTheBoldEmToo()
    {
        // A text object whose own format says bold, with plain and bold runs: the box is set at the
        // upright em, so a bold run says the bold one. It was taken for the box's own and drawn at
        // the upright em, 2.3% wide, with what followed on the line pushed to the right.
        var notice = new TextObject
        {
            Name = "Notice", Text = "Assessed to A. Person and sold.",
            Bounds = new(0, 0, 8640, 720),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, Bold = true, IsTextObject = true },
            Runs = [new TextRun("Assessed to ", "Arial", 10, false, false, false),
                    new TextRun("A. Person", "Arial", 10, true, false, false),
                    new TextRun(" and sold.", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 720, Objects = [notice] }],
        };

        var box = Textbox(Converted(report), "Notice");

        Assert.Multiple(() =>
        {
            Assert.That(FontSize(box), Is.EqualTo(8.95).Within(0.001), "the upright em");
            Assert.That(box.Element(Rdl + "Value")!.Value, Does.EndWith(
                "<span style=\"font-size:8.75pt\"><b>A. Person</b></span></span> and sold."));
        });
    }

    [Test]
    public void RichText_BreaksItsLinesInTheStyleItsRunsPrintIn()
    {
        // A justified notice whose object format says bold while every run in it is plain:
        // Crystal measures the lines in the plain font they print in, so the lines break where
        // a plain object's do. Measured as bold, they broke a word short on every line.
        TextObject Notice(string name, bool objectBold) => new()
        {
            Name = name, Text = "Please note that the taxes on this property are now in arrears. The property will be listed for sale.",
            Bounds = new(0, 0, 7200, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, Bold = objectBold, HAlign = HorizontalAlignment.Justify, IsTextObject = true },
            Runs = [new TextRun("Please note that the taxes on this property are now in arrears.", "Arial", 10, false, false, false),
                    new TextRun(" The property will be listed for sale.", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [Notice("BoldObject", true), Notice("PlainObject", false)] }],
        };

        var rdl = Converted(report);
        string? Inset(string name) => (string?)Textbox(rdl, name).Element(Rdl + "Custom")?.Element(Rdl + "WrapInset");

        Assert.Multiple(() =>
        {
            Assert.That(Inset("PlainObject"), Does.EndWith("pt"));
            Assert.That(Inset("BoldObject"), Is.EqualTo(Inset("PlainObject")));
        });
    }

    [Test]
    public void TabsInRichText_GoToCrystalsTabStops()
    {
        // A label in bold, a tab, then its value: the tab is the engine's <tab>, at Crystal's
        // quarter-inch stops; written plain, the label printed plain.
        var line = new TextObject
        {
            Name = "Line", Text = "Account:\t1234\nOwner:\tA. Person",
            Bounds = new(0, 0, 4320, 720),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("Account:", "Arial", 10, true, false, false),
                    new TextRun("\t1234\n", "Arial", 10, false, false, false),
                    new TextRun("Owner:", "Arial", 10, true, false, false),
                    new TextRun("\tA. Person", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 720, Objects = [line] }],
        };

        var box = Textbox(Converted(report), "Line");

        Assert.Multiple(() =>
        {
            Assert.That((string?)box.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That(box.Element(Rdl + "Value")!.Value, Is.EqualTo("<span style=\"line-break-font:Arial 13 Bold\"><span style=\"font-size:8.75pt\"><b>Account:</b></span></span><tab>1234<br><span style=\"line-break-font:Arial 13 Bold\"><span style=\"font-size:8.75pt\"><b>Owner:</b></span></span><tab>A. Person"));
            Assert.That((string?)box.Element(Rdl + "Custom")?.Element(Rdl + "TabStopInterval"), Is.EqualTo("18pt"));
        });
    }

    [Test]
    public void GrowingRichText_IsWrittenAsHtml_AndKeepsAFieldsSpaces()
    {
        // A text that may grow, with a field: the engine grows html text by the lines it draws,
        // as it grows plain text. The field's spaces in a row are kept, as plain text keeps them.
        var note = new TextObject
        {
            Name = "Note", Text = "Owner:\n{Owners.Address}\n",
            Bounds = new(0, 0, 4320, 240),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, CanGrow = true, IsTextObject = true },
            Runs = [new TextRun("Owner:", "Arial", 10, true, false, false),
                    new TextRun("\n{Owners.Address}\n", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Address", ColumnName = "Address", TableName = "Owners", DataType = "String" }],
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Objects = [note] }],
        };

        var box = Textbox(Converted(report), "Note");

        Assert.Multiple(() =>
        {
            Assert.That((string?)box.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That((string?)box.Element(Rdl + "CanGrow"), Is.EqualTo("true"));
            Assert.That(box.Element(Rdl + "Value")!.Value, Does.StartWith("=\"<span style=\"\"line-break-font:Arial 13 Bold\"\"><span style=\"\"font-size:8.75pt\"\"><b>Owner:</b></span></span><br>\""));
            Assert.That(box.Element(Rdl + "Value")!.Value, Does.Contain(", \"  \", \" &nbsp;\")"));
        });
    }

    [Test]
    public void ParagraphsOnlyJustifiedOrLeft_StayPlainText()
    {
        // A justified box justifies these as Crystal does, the line at the left being one line.
        var letter = new TextObject
        {
            Name = "Letter", Text = "Please pay the amount owing.\nYours truly",
            Bounds = new(0, 0, 9000, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, HAlign = HorizontalAlignment.Justify, IsTextObject = true },
            Paragraphs = [new(0, HorizontalAlignment.Justify), new(29, HorizontalAlignment.Left)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [letter] }],
        };

        var box = Textbox(Converted(report), "Letter");

        Assert.That((string?)box.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.Null);
    }

    [Test]
    public void LinesInTheirOwnFonts_KeepTheirParagraphsAlignment()
    {
        // A centred 12pt title over a line at the left in 10pt is printed as one textbox for
        // each font; the line took the title's alignment.
        var form = new TextObject
        {
            Name = "Form", Text = "TENDER FORM\nName:",
            Bounds = new(0, 0, 9000, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 12, HAlign = HorizontalAlignment.Center, IsTextObject = true },
            Runs = [new TextRun("TENDER FORM", "Arial", 12, false, false, false), new TextRun("\nName:", "Arial", 10, false, false, false)],
            Paragraphs = [new(0, HorizontalAlignment.Center), new(12, HorizontalAlignment.Left)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [form] }],
        };

        var rdl = Converted(report);

        Assert.Multiple(() =>
        {
            Assert.That((string?)Textbox(rdl, "Form").Element(Rdl + "Style")!.Element(Rdl + "TextAlign"), Is.EqualTo("Center"));
            Assert.That((string?)Textbox(rdl, "Form_Line1").Element(Rdl + "Style")!.Element(Rdl + "TextAlign"), Is.EqualTo("Left"));
        });
    }

    [Test]
    public void ALetterWhoseLastParagraphWraps_PrintsItInItsOwnSize()
    {
        // The last piece keeps the rest of the box, so the paragraph wraps as the whole
        // object's would; kept whole, the 12pt heading printed in the paragraph's 10pt.
        var text = new TextObject
        {
            Name = "Letter", Text = "Notice\nThe amount shown above includes interest to the date of this letter and must be paid in full.",
            Bounds = new(0, 0, 4320, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("Notice", "Arial", 12, true, false, false),
                    new TextRun("\nThe amount shown above includes interest to the date of this letter and must be paid in full.", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [text] }],
        };

        var rdl = Converted(report);
        var heading = Textbox(rdl, "Letter");
        var body = Textbox(rdl, "Letter_Line1");

        Assert.Multiple(() =>
        {
            Assert.That(FontSize(heading), Is.GreaterThan(FontSize(body)));
            Assert.That(Points(body, "Top") + Points(body, "Height"), Is.EqualTo(72).Within(0.01));
        });
    }

    [Test]
    public void TextEndingInTabsInAnotherSize_IsBrokenWhereCrystalBreaksIt()
    {
        // The tabs print nothing. Counted as a second size, they kept the text whole, in a
        // textbox not padded to break its lines where Crystal's break.
        var text = new TextObject
        {
            Name = "Certify", Text = "We certify that the taxes on the property described above are paid in full.\n\t\t\t",
            Bounds = new(0, 0, 4320, 1440),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("We certify that the taxes on the property described above are paid in full.", "Arial", 10, false, false, false),
                    new TextRun("\n\t\t\t", "Arial", 12, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 1440, Objects = [text] }],
        };

        var rdl = Converted(report);
        var certify = Textbox(rdl, "Certify");

        Assert.Multiple(() =>
        {
            Assert.That(rdl.Descendants(Rdl + "Textbox").Count(t => ((string?)t.Attribute("Name"))?.StartsWith("Certify") == true),
                Is.EqualTo(1));
            Assert.That(Points(certify, "Height"), Is.EqualTo(72).Within(0.01));
            Assert.That(certify.Element(Rdl + "Style")!.Element(Rdl + "PaddingRight"), Is.Not.Null);
        });
    }

    [Test]
    public void ALinesWidth_IsTheSumOfItsAdvancesAtTheSize()
    {
        Assert.Multiple(() =>
        {
            // Arial's "A" is 1366 units of its 2048-unit em, its "i" 455.
            Assert.That(TextWidths.Points("Arial", 10, false, false, "Ai"), Is.EqualTo((1366 + 455) * 10 / 2048.0).Within(1e-9));
            Assert.That(TextWidths.Points("arial", 10, false, false, "\u2019"), Is.Not.Null);
            Assert.That(TextWidths.Points("Tahoma", 10, true, true, "A"), Is.EqualTo(TextWidths.Points("Tahoma", 10, true, false, "A")));
            Assert.That(TextWidths.Points("No Such Font", 10, false, false, "A"), Is.Null);
            Assert.That(TextWidths.Points("Arial", 10, false, false, "\u4E00"), Is.Null);
        });
    }

    [Test]
    public void ALetterheadNameThatFitsInItsFont_PrintsInItsOwnSize()
    {
        // A name in 11pt bold capitals that fits its box in Arial's widths, wider than the
        // box by the generous estimate used for a font without them.
        var letterhead = new TextObject
        {
            Name = "Letterhead", Text = "MUNICIPAL OFFICE\n12 Main Street", Bounds = new(0, 0, 2400, 720),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("MUNICIPAL OFFICE", "Arial", 11, true, false, false),
                    new TextRun("\n12 Main Street", "Arial", 10, false, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 720, Objects = [letterhead] }],
        };

        var rdl = Converted(report);

        Assert.Multiple(() =>
        {
            Assert.That(Textbox(rdl, "Letterhead").Element(Rdl + "Value")!.Value, Is.EqualTo("MUNICIPAL OFFICE"));
            Assert.That(Textbox(rdl, "Letterhead_Line1").Element(Rdl + "Value")!.Value, Is.EqualTo("12 Main Street"));
        });
    }

    [Test]
    public void TextInTwoFontsOnOneLine_StaysOneTextbox()
    {
        var text = new TextObject
        {
            Name = "Mixed", Text = "Total due now", Bounds = new(0, 0, 7200, 240),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 10, IsTextObject = true },
            Runs = [new TextRun("Total ", "Arial", 10, false, false, false),
                    new TextRun("due now", "Arial", 12, true, false, false)],
        };
        var report = new ReportDefinition
        {
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Objects = [text] }],
        };

        var rdl = Converted(report);

        Assert.That(rdl.Descendants(Rdl + "Textbox").Count(t => ((string?)t.Attribute("Name"))?.StartsWith("Mixed") == true),
            Is.EqualTo(1));
    }

    [Test]
    public void AFormulaReadingTheSecondTablesColumn_ReadsThatTablesColumn()
    {
        // A property table and an owner table both have Address1; the owner's address formula
        // printed the property's.
        var report = new ReportDefinition
        {
            ConvertDatabaseNulls = true,
            Fields =
            [
                new DatabaseField { Name = "ADDRESS1", ColumnName = "ADDRESS1", TableName = "Property", DataType = "String" },
                new DatabaseField { Name = "Address1", ColumnName = "Address1", TableName = "Owner", DataType = "String" },
                new FormulaField { Name = "OwnerAddress", FormulaText = "Trim({Owner.Address1})", ResultType = "String" },
            ],
            Sections =
            [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "Legal", FieldName = "ADDRESS1", Bounds = new(0, 0, 2880, 240) },
                    new FieldObject { Name = "Owner", FieldName = "@OwnerAddress", Bounds = new(2880, 0, 2880, 240) }] },
            ],
        };

        var rdl = Converted(report);
        var fields = rdl.Descendants(Rdl + "Field").ToList();
        string? formula = (string?)fields.Single(f => (string?)f.Attribute("Name") == "OwnerAddress").Element(Rdl + "Value");

        Assert.Multiple(() =>
        {
            Assert.That(formula, Does.Contain("Fields!Owner_Address1.Value").And.Not.Contain("Fields!Address1.Value"));
            Assert.That(rdl.Descendants(Rdl + "DataField").Select(d => d.Value),
                Is.SupersetOf(new[] { "Property.ADDRESS1", "Owner.Address1" }));
        });
    }

    [Test]
    public void AReportHeaderSuppressedOutright_TakesNoRoomFromWhatFollows()
    {
        // Written as a hidden table, its height was closed up and the rows below rose into
        // the blank page header above them.
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Code", ColumnName = "Code", TableName = "Loans", DataType = "String" }],
            Sections =
            [
                new Section { Type = SectionType.PageHeader, HeightTwips = 600 },
                new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Objects = [
                    new TextObject { Name = "Heading", Text = "Loan", Bounds = new(0, 0, 1440, 240) }] },
                new Section { Type = SectionType.ReportHeader, HeightTwips = 440, Suppress = true, Objects = [
                    new FieldObject { Name = "HiddenCode", FieldName = "Code", Bounds = new(0, 220, 1440, 220) }] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "CodeField", FieldName = "Code", Bounds = new(0, 0, 1440, 240) }] },
            ],
        };

        var rdl = Converted(report);

        Assert.Multiple(() =>
        {
            Assert.That(rdl.Descendants(Rdl + "Table").Select(t => (string?)t.Attribute("Name")),
                Does.Not.Contain("TableReportHeader"));
            Assert.That(rdl.Descendants(Rdl + "Textbox").Select(t => (string?)t.Attribute("Name")),
                Does.Not.Contain("HiddenCode"));
        });
    }

    // A letter that reads no table: a report header, a blank page header, the letter in the
    // Details and the signature in the report footer.
    private static ReportDefinition Letter(string signature) => new()
    {
        Fields = [new ParameterField { Name = "Number", DataType = "String" }],
        Sections =
        [
            new Section { Type = SectionType.ReportHeader, HeightTwips = 600 },
            new Section { Type = SectionType.PageHeader, HeightTwips = 600 },
            new Section { Type = SectionType.Details, HeightTwips = 2000, Objects = [
                new TextObject { Name = "Body", Text = "Please note.", Bounds = new(0, 0, 7200, 1900) }] },
            new Section { Type = SectionType.ReportFooter, HeightTwips = 1000, Objects = [
                new TextObject { Name = "Signature", Text = signature, Bounds = new(4320, 240, 2880, 240) }] },
        ],
    };

    [TestCase("Yours truly,")]
    [TestCase("Receipt {?Number}")]
    public void TheFooterOfAReportThatReadsNoTable_PrintsBelowItsDetails(string signature)
    {
        // It was set under the report header, over the letter.
        var rdl = Converted(Letter(signature));
        var footer = Textbox(rdl, "Signature");
        double top = Points(footer, "Top") + footer.Ancestors().Where(a => a.Name == Rdl + "Table" || a.Name == Rdl + "Rectangle")
            .Sum(a => a.Element(Rdl + "Top") is { } t ? Points(a, "Top") : 0);

        Assert.That(top, Is.EqualTo((600 + 600 + 2000 + 240) / 20.0).Within(0.01));
    }
}
