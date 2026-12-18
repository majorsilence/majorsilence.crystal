using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// Crystal's three-formula idiom for listing or totalling a group's records (#19): reset a
/// variable in the group header, add each record's piece to it in the details, show it in
/// the group footer. Written as the aggregate it amounts to, the footer prints what
/// Crystal's does; before, all three formulas were empty.
/// </summary>
[TestFixture]
public class PrintTimeVariableTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static FormulaField Formula(string name, string text, string? type = null) =>
        new() { Name = name, FormulaText = text, ResultType = type };

    private static FieldObject Placed(string formula, int left = 0, int top = 0, int width = 4320) =>
        new() { Name = "o_" + formula, FieldName = "@" + formula, Bounds = new(left, top, width, 240), Format = new ObjectFormat { CanGrow = true } };

    // Regions, each with its items listed in the footer, one per line, and their amounts
    // totalled. The details section is suppressed, as it usually is in this idiom: Crystal
    // still evaluates the formulas in it.
    private static ReportDefinition Report(
        string reset = "whileprintingrecords; stringvar list; if not inrepeatedgroupheader then list := \"\";",
        string accumulate = "whileprintingrecords; stringvar list := list + {T.Item} + chr(10);",
        string show = "whileprintingrecords; stringvar list; trim(list)",
        SectionType showIn = SectionType.GroupFooter, bool detailsSuppressed = true) => new()
    {
        ReportTitle = "Listed",
        Fields = [
            new DatabaseField { Name = "Region", ColumnName = "Region", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Item", ColumnName = "Item", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Amount", ColumnName = "Amount", TableName = "T", DataType = "Float64" },
            Formula("ResetList", reset, "String"),
            Formula("AddItem", accumulate, "String"),
            Formula("ShowList", show, "String"),
            Formula("ResetTotal", "whileprintingrecords; numbervar total := 0;", "Float64"),
            Formula("AddAmount", "whileprintingrecords; numbervar total; if {T.Amount} > 0 then total := total + {T.Amount};", "Float64"),
            Formula("ShowTotal", "whileprintingrecords; numbervar total; \"TOTAL=\" + totext(total, 2)", "String"),
        ],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" }],
        Sections = [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [
                new FieldObject { Name = "RegionName", FieldName = "Region", Bounds = new(0, 0, 2880, 240) },
                Placed("ResetList", left: 3000, width: 100),
                Placed("ResetTotal", left: 3200, width: 100)] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = detailsSuppressed, Objects = [
                new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 1440, 240) },
                Placed("AddItem", left: 1500, width: 100),
                Placed("AddAmount", left: 1700, width: 100)] },
            new Section { Type = showIn, GroupLevel = 0, HeightTwips = 1200, Objects = [
                Placed("ShowList"),
                Placed("ShowTotal", top: 600)] }]
    };

    private static DataTable Data()
    {
        var t = new DataTable();
        t.Columns.Add("Region", typeof(string));
        t.Columns.Add("Item", typeof(string));
        t.Columns.Add("Amount", typeof(double));
        t.Rows.Add("East", "Apple", 2.5);
        t.Rows.Add("East", "Pear", -1.0);
        t.Rows.Add("West", "Fig", 4.0);
        t.Rows.Add("West", "Kiwi", 1.0);
        t.Rows.Add("West", "Lime", 0.5);
        return t;
    }

    private static async Task<List<string>> Printed(ReportDefinition report)
    {
        string dir = Path.Combine(Path.GetTempPath(), "printvars-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var engineReport = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = Data() }, dir, []);
            using var pages = await engineReport.BuildPages();
            return pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>()
                .Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task AGroupFooter_ListsItsGroupsRecords_AndTotalsThem()
    {
        var printed = await Printed(Report());
        string all = string.Join("|", printed);

        Assert.Multiple(() =>
        {
            // Each group's items, one per line, in one textbox, each group starting from its
            // header's reset. Crystal's Trim removes spaces only, as its runtime confirms
            // (Length(Trim("ab" + chr(10))) is 3), but it prints a string's last line break as
            // no line at all, which this engine would print as an empty one.
            Assert.That(printed, Does.Contain("Apple\nPear"), all);
            Assert.That(printed, Does.Contain("Fig\nKiwi\nLime"), all);
            // Only the positive amounts are added: East 2.50, West 5.50.
            Assert.That(printed, Does.Contain("TOTAL=2.50"), all);
            Assert.That(printed, Does.Contain("TOTAL=5.50"), all);
        });
    }

    // These formulas often open with a note naming their partner. A reference in a comment
    // runs nothing, so the reset and the footer are still used nowhere else.
    [Test]
    public async Task APartnerNamedInAComment_IsNotAUseOfIt()
    {
        var report = Report(
            reset: "//{@ShowList} goes in the group footer\r\nwhileprintingrecords; stringvar list; if not inrepeatedgroupheader then list := \"\";",
            show: "//{@ResetList} goes in the group header\r\nwhileprintingrecords; stringvar list; trim(list)");
        var printed = await Printed(report);

        Assert.That(printed, Does.Contain("Apple\nPear"), string.Join("|", printed));
    }

    // An address built line by line in a Shared variable, in Basic syntax: a formula in the
    // suppressed page header empties it, and the one in the group header adds each line that
    // is not blank and shows it, in a section suppressed when the address is empty. Each
    // address starts from what the reset left, where before it printed nothing and the
    // section never printed.
    private static ReportDefinition Addressed(SectionType readIn = SectionType.GroupHeader) => new()
    {
        ReportTitle = "Addressed",
        Fields = [
            new DatabaseField { Name = "Region", ColumnName = "Region", TableName = "T", DataType = "String" },
            new DatabaseField { Name = "Item", ColumnName = "Item", TableName = "T", DataType = "String" },
            Formula("ResetAddr", "Shared Addr As String\r\nAddr = \"\"\r\nformula = Addr", "String"),
            Formula("Addr", "Shared Addr As String\r\nIf Trim({T.Item}) <> \"\" Then\r\n    Addr = Addr + {T.Item} + Chr(10)\r\n"
                + "End If\r\nAddr = Addr + {T.Region}\r\nformula = Addr", "String"),
        ],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" }],
        Sections = [
            new Section { Type = SectionType.PageHeader, HeightTwips = 240, Suppress = true, Objects = [Placed("ResetAddr", width: 100)] },
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 600, Objects = [
                new FieldObject { Name = "RegionName", FieldName = "Region", Bounds = new(0, 0, 2880, 240) }] },
            new Section { Type = readIn, GroupLevel = 0, HeightTwips = 600, SuppressFormula = "{@Addr} = ''", Objects = [
                new TextObject { Name = "AddrLabel", Text = "ADDRESS", Bounds = new(0, 0, 1440, 240) },
                Placed("Addr", left: 1500)] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 1440, 240) }] }]
    };

    [Test]
    public async Task AnAddressInASharedVariable_StartsFromWhatItsResetLeft()
    {
        var printed = await Printed(Addressed());
        string all = string.Join("|", printed);

        Assert.Multiple(() =>
        {
            Assert.That(printed, Does.Contain("Apple\nEast"), all);
            Assert.That(printed, Does.Contain("Fig\nWest"), all);
            Assert.That(printed.Count(t => t == "ADDRESS"), Is.EqualTo(2), all);
        });
    }

    // Read in the details, the variable would carry each record's lines into the next one,
    // which no expression here can say, and the formula is left as it was.
    [Test]
    public void AnAddressAddedToInTheDetails_IsNotTakenFromTheReset()
    {
        string rdl = new Majorsilence.Crystal.Converter.RdlConverter().Convert(Addressed(SectionType.Details));
        var field = System.Xml.Linq.XDocument.Parse(rdl).Descendants()
            .Single(e => e.Name.LocalName == "Field" && (string?)e.Attribute("Name") == "Addr");

        Assert.That(field.Elements().Single(e => e.Name.LocalName == "Value").Value, Is.EqualTo("=\"\""));
    }

    // The address in the details of an invoice whose header takes most of the page: no two
    // groups' records share a page, so the variable is empty where each group's first record
    // reads it, and Crystal prints that record's own lines. A later record of the group prints
    // the earlier ones' lines too when they are on its page, which is not known here, and
    // keeps the empty value.
    private static ReportDefinition Invoiced(int header = 9000, bool headerSuppressesBlank = false, bool onPrintersPaper = false,
        bool eachOnItsPage = false)
    {
        var report = Addressed(SectionType.Details);
        return new ReportDefinition
        {
            ReportTitle = "Invoiced",
            Page = new PageLayout { WidthTwips = 12240, HeightTwips = 15840, PaperFromPrinter = onPrintersPaper },
            Fields = report.Fields, Groups = report.Groups,
            Sections = [
                report.Sections[0],
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = header, SuppressBlank = headerSuppressesBlank, Objects = [
                    new FieldObject { Name = "RegionName", FieldName = "Region", Bounds = new(0, 0, 2880, 240) }] },
                new Section { Type = SectionType.Details, HeightTwips = 3000, NewPageAfter = eachOnItsPage, Objects = [
                    new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 1440, 240) },
                    Placed("Addr", left: 1500)] }]
        };
    }

    [Test]
    public async Task AnAddressInTheDetails_PrintsForTheFirstRecordOfAGroupNoOtherSharesAPageWith()
    {
        var printed = await Printed(Invoiced());
        string all = string.Join("|", printed);

        Assert.Multiple(() =>
        {
            Assert.That(printed, Does.Contain("Apple\nEast"), all);
            Assert.That(printed, Does.Contain("Fig\nWest"), all);
            Assert.That(printed.Where(t => t.Contains("Pear") || t.Contains("Kiwi") || t.Contains("Lime")),
                Is.EqualTo(new[] { "Pear", "Kiwi", "Lime" }), all);
        });
    }

    // Where each record starts a page, each finds the variable empty.
    [Test]
    public async Task AnAddressInTheDetails_PrintsForEveryRecordThatHasAPageOfItsOwn()
    {
        var printed = await Printed(Invoiced(header: 600, eachOnItsPage: true));

        Assert.That(printed, Is.SupersetOf(new[] { "Apple\nEast", "Pear\nEast", "Fig\nWest", "Kiwi\nWest", "Lime\nWest" }),
            string.Join("|", printed));
    }

    // Two groups may share a page where the header is short, where it may be left out when
    // blank, and where the page is the printer's and its height not known. The address then
    // prints nothing rather than one that may be wrong.
    [TestCase(2000, false, false)]
    [TestCase(9000, true, false)]
    [TestCase(9000, false, true)]
    public void AnAddressInTheDetails_OfRecordsThatMayShareAPage_IsLeftEmpty(int header, bool suppressesBlank, bool printersPaper)
    {
        string rdl = new Majorsilence.Crystal.Converter.RdlConverter().Convert(Invoiced(header, suppressesBlank, printersPaper));
        var field = System.Xml.Linq.XDocument.Parse(rdl).Descendants()
            .Single(e => e.Name.LocalName == "Field" && (string?)e.Attribute("Name") == "Addr");

        Assert.That(field.Elements().Single(e => e.Name.LocalName == "Value").Value, Is.EqualTo("=\"\""));
    }

    // A header that is left out when blank is never blank with a date or a label in it.
    [TestCase("formula = CurrentDate")]
    [TestCase("'Due: ' + totext({?Due})")]
    public void AnAddressInTheDetails_CountsAHeaderThatIsNeverBlank(string text)
    {
        var report = Invoiced(headerSuppressesBlank: true);
        report.Fields.Add(Formula("Dated", text, "String"));
        report.Sections[1].Objects.Add(Placed("Dated", left: 3000));
        string rdl = new Majorsilence.Crystal.Converter.RdlConverter().Convert(report);

        Assert.That(rdl, Does.Contain("RowNumber(\"Group1\") = 1"));
    }

    // With no formula emptying it, the address's own formula is all that writes the variable,
    // and the first time it runs the variable holds "": Crystal prints the first group's own
    // lines. (It never empties it, so each later group prints the earlier groups' lines too,
    // which is not expressed; before, every address printed nothing.)
    [Test]
    public async Task AnAddressNothingResets_PrintsTheFirstGroupsOwnLines()
    {
        var report = Addressed();
        report.Fields.RemoveAll(f => f.Name == "ResetAddr");
        report.Sections.RemoveAll(s => s.Type == SectionType.PageHeader);

        var printed = await Printed(report);
        string all = string.Join("|", printed);

        Assert.Multiple(() =>
        {
            Assert.That(printed, Does.Contain("Apple\nEast"), all);
            Assert.That(printed.Count(t => t == "ADDRESS"), Is.EqualTo(2), all);
        });
    }

    // A reset formula placed nowhere and used by nothing never runs in Crystal, so it empties
    // nothing: the address's own formula is in effect the only writer, and Crystal prints the
    // first group's own lines. Before, the unplaced reset counted as a second writer that
    // could not be followed, and every address printed nothing.
    [Test]
    public void AnAddressWhoseResetIsPlacedNowhere_StartsFromNothing()
    {
        var report = Addressed();
        report.Sections.RemoveAll(s => s.Type == SectionType.PageHeader);
        string rdl = new Majorsilence.Crystal.Converter.RdlConverter().Convert(report);
        var field = System.Xml.Linq.XDocument.Parse(rdl).Descendants()
            .Single(e => e.Name.LocalName == "Field" && (string?)e.Attribute("Name") == "Addr");
        string value = field.Elements().Single(e => e.Name.LocalName == "Value").Value;

        Assert.Multiple(() =>
        {
            Assert.That(value, Is.Not.EqualTo("=\"\""));
            Assert.That(value, Does.Contain("Fields!Item.Value").And.Contain("Fields!Region.Value"));
        });
    }

    // Added to in the details, with its reset placed nowhere, it would still carry each
    // record's lines into the next, and is left as it was.
    [Test]
    public void AnAddressWhoseResetIsPlacedNowhere_AddedToInTheDetails_IsLeftEmpty()
    {
        var report = Addressed(SectionType.Details);
        report.Sections.RemoveAll(s => s.Type == SectionType.PageHeader);
        string rdl = new Majorsilence.Crystal.Converter.RdlConverter().Convert(report);
        var field = System.Xml.Linq.XDocument.Parse(rdl).Descendants()
            .Single(e => e.Name.LocalName == "Field" && (string?)e.Attribute("Name") == "Addr");

        Assert.That(field.Elements().Single(e => e.Name.LocalName == "Value").Value, Is.EqualTo("=\"\""));
    }

    // Added to in the details, it would carry each record's lines into the next, and is
    // left as it was.
    [Test]
    public void AnAddressNothingResets_AddedToInTheDetails_IsLeftEmpty()
    {
        var report = Addressed(SectionType.Details);
        report.Fields.RemoveAll(f => f.Name == "ResetAddr");
        report.Sections.RemoveAll(s => s.Type == SectionType.PageHeader);
        string rdl = new Majorsilence.Crystal.Converter.RdlConverter().Convert(report);
        var field = System.Xml.Linq.XDocument.Parse(rdl).Descendants()
            .Single(e => e.Name.LocalName == "Field" && (string?)e.Attribute("Name") == "Addr");

        Assert.That(field.Elements().Single(e => e.Name.LocalName == "Value").Value, Is.EqualTo("=\"\""));
    }

    // Shown in the report footer instead, with nothing resetting it in a group header, the
    // variable runs over the whole report.
    [Test]
    public async Task AReportFooter_ListsEveryRecord()
    {
        var report = Report(reset: "whileprintingrecords; stringvar list := \"\";", showIn: SectionType.ReportFooter);
        // The resets sit in the group header; for a report-footer display that is a reset per
        // group, which is not the whole-report list, so it must not be rewritten as one.
        var printed = await Printed(report);
        string all = string.Join("|", printed);

        Assert.That(all, Does.Not.Contain("Apple"), "a reset in a group header makes the report footer a running value, which this does not rewrite");
    }

    // A Basic-syntax formula writing the same variable is one this does not follow. The file
    // does not say which dialect a formula is in, so it is found by its declarations.
    [Test]
    public async Task ABasicSyntaxWriterOfTheVariable_LeavesTheFooterEmpty()
    {
        var report = Report();
        report.Fields.Add(Formula("BasicAdd", "Global list As String\r\nlist = list & \"!\"\r\nformula = list", "String"));
        report.Sections.Single(s => s.Type == SectionType.Details).Objects.Add(Placed("BasicAdd", left: 1900, width: 100));

        var printed = await Printed(report);

        Assert.That(string.Join("|", printed), Does.Not.Contain("Apple"));
    }

    // boyum__BOM's line number: a formula that counts the records as they print, shown in the
    // details and read by the details' colour formula.
    private static ReportDefinition Numbered(string? reset = null)
    {
        var report = new ReportDefinition
        {
            ReportTitle = "Numbered",
            Fields = [
                new DatabaseField { Name = "Region", ColumnName = "Region", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "Item", ColumnName = "Item", TableName = "T", DataType = "String" },
                Formula("Line_#", "whileprintingrecords;\r\nglobal numberVar Number;\r\nNumber := Number+1", "Float64"),
            ],
            Sections = [
                new Section { Type = SectionType.Details, HeightTwips = 240,
                    BackColorFormula = "whileprintingrecords;\r\nif({@Line_#} MOD 2 <> 0) then\r\ncrNoColor\r\nelse\r\ncrSilver",
                    Objects = [
                        Placed("Line_#", width: 480),
                        new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(600, 0, 1440, 240) }] }]
        };
        if (reset is not null)
        {
            report.Fields.Add(Formula("Reset", reset, "Float64"));
            report.Groups.Add(new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" });
            report.Sections.Insert(0, new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240,
                Objects = [Placed("Reset", width: 100)] });
        }
        return report;
    }

    [Test]
    public async Task ARecordCounter_NumbersTheRecords_AndItsColourFormulaReadsTheNumbers()
    {
        string dir = Path.Combine(Path.GetTempPath(), "printvars-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var engineReport = await ReportEngine.LoadAsync(Numbered(), new RuntimeOverrides { Data = Data() }, dir, []);
            using var pages = await engineReport.BuildPages();
            var texts = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>().ToList();
            var numbers = texts.Where(t => t.Text.Length > 0 && t.Text.All(char.IsDigit)).OrderBy(t => t.Y).ToList();

            // Before, the counter was "", and the colour formula's CDec("") stopped the report.
            Assert.That(numbers.Select(t => t.Text), Is.EqualTo(new[] { "1", "2", "3", "4", "5" }));
            Assert.That(numbers.Select(t => t.SI.BackgroundColor.Name),
                Is.EqualTo(new[] { "Transparent", "Silver", "Transparent", "Silver", "Transparent" }));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Reset in a group header, the count restarts in each group; that is not RowNumber over
    // the report, and is left as it was.
    [Test]
    public void ARecordCounterResetElsewhere_IsNotTakenForARowNumber()
    {
        var report = Numbered(reset: "whileprintingrecords; global numberVar Number := 0;");
        string rdl = new Majorsilence.Crystal.Converter.RdlConverter().Convert(report);

        Assert.That(rdl, Does.Not.Contain("RowNumber(Nothing)"));
        Assert.That(new Majorsilence.Crystal.Converter.RdlConverter().Convert(Numbered()), Does.Contain("RowNumber(Nothing)"));
    }

    // A footer whose variable is also written in a way this does not follow keeps the empty
    // value it had, rather than a wrong one.
    [Test]
    public async Task AnAccumulationItCannotFollow_LeavesTheFooterEmpty()
    {
        var report = Report(accumulate: "whileprintingrecords; stringvar list := {T.Item} + list;");
        var printed = await Printed(report);

        Assert.That(string.Join("|", printed), Does.Not.Contain("Apple"));
    }

    // A statement's running balance, in Basic syntax: the region header sets a shared variable
    // to the region's balance forward (here its largest amount), and the details add each
    // record's amount and show the balance. Crystal prints the opening figure plus the
    // amounts so far, starting again with each region; before, the column printed nothing.
    [Test]
    public async Task ARunningBalance_StartsAtEachGroupsOpeningFigure()
    {
        var number = new ObjectFormat { FormatString = "0.00" };
        var report = new ReportDefinition
        {
            ReportTitle = "Balances",
            Fields = [
                new DatabaseField { Name = "Region", ColumnName = "Region", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "Item", ColumnName = "Item", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "Amount", ColumnName = "Amount", TableName = "T", DataType = "Float64" },
                Formula("Opening", "NthLargest (1, {T.Amount}, {T.Region})", "Float64"),
                Formula("Start", "Shared Balance As Number\r\nBalance = {@Opening}\r\nformula = Balance", "Float64"),
                Formula("Running", "Shared Balance As Number\r\nBalance = Balance + {T.Amount}\r\nformula = Balance", "Float64"),
            ],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" }],
            Sections = [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "StartField", FieldName = "@Start", Bounds = new(0, 0, 1440, 240), Format = number }] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 1440, 240) },
                    new FieldObject { Name = "RunningField", FieldName = "@Running", Bounds = new(1500, 0, 1440, 240), Format = number }] }]
        };

        var printed = await Printed(report);

        // East opens at 2.50 and runs 5.00, 4.00; West opens at 4.00 and runs 8.00, 9.00, 9.50.
        Assert.That(printed.Where(t => t.Contains('.')), Is.EqualTo(new[] { "2.50", "5.00", "4.00", "4.00", "8.00", "9.00", "9.50" }),
            string.Join("|", printed));
    }

    // The same statement showing each region's closing balance in its footer, through a third
    // formula that adds an amount less itself, and a summary formula, placed nowhere, that reads
    // the running balance. Crystal prints the balance after the region's last record; before,
    // the third writer left every balance printing nothing.
    [Test]
    public async Task ARunningBalance_ShownAgainInTheFooter_PrintsTheClosingBalance()
    {
        var number = new ObjectFormat { FormatString = "0.00" };
        var report = new ReportDefinition
        {
            ReportTitle = "Balances",
            Fields = [
                new DatabaseField { Name = "Region", ColumnName = "Region", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "Item", ColumnName = "Item", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "Amount", ColumnName = "Amount", TableName = "T", DataType = "Float64" },
                Formula("Opening", "NthLargest (1, {T.Amount}, {T.Region})", "Float64"),
                Formula("Start", "Shared Balance As Number\r\nBalance = {@Opening}\r\nformula = Balance", "Float64"),
                Formula("Running", "Shared Balance As Number\r\nBalance = Balance + {T.Amount}\r\nformula = Balance", "Float64"),
                Formula("Closing", "Shared Balance As Number\r\nBalance = Balance + {T.Amount} - {T.Amount}\r\nformula = Balance", "Float64"),
                Formula("Unused", "{@Running} + {T.Amount}", "Float64"),
            ],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" }],
            Sections = [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "StartField", FieldName = "@Start", Bounds = new(0, 0, 1440, 240), Format = number }] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 1440, 240) },
                    new FieldObject { Name = "RunningField", FieldName = "@Running", Bounds = new(1500, 0, 1440, 240), Format = number }] },
                new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "ClosingField", FieldName = "@Closing", Bounds = new(3000, 0, 1440, 240), Format = number }] }]
        };

        var printed = await Printed(report);

        // East opens at 2.50, runs 5.00, 4.00 and closes at 4.00; West opens at 4.00 and closes at 9.50.
        Assert.That(printed.Where(t => t.Contains('.')),
            Is.EqualTo(new[] { "2.50", "5.00", "4.00", "4.00", "4.00", "8.00", "9.00", "9.50", "9.50" }),
            string.Join("|", printed));
    }
    // A total in a Basic-syntax Shared variable that nothing resets: the details add each
    // positive amount and every region's footer shows the variable. Crystal starts it at 0 and
    // carries it from one region into the next, so each footer prints the total of the
    // records so far, and a formula in the footer that reads it ("{@Show} * 2") reads that;
    // before, with no reset to start each region, the footers printed nothing.
    [Test]
    public async Task ATotalNothingResets_RunsOnFromGroupToGroup()
    {
        var number = new ObjectFormat { FormatString = "0.00" };
        var report = new ReportDefinition
        {
            ReportTitle = "Totals",
            Fields = [
                new DatabaseField { Name = "Region", ColumnName = "Region", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "Item", ColumnName = "Item", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "Amount", ColumnName = "Amount", TableName = "T", DataType = "Float64" },
                Formula("Add", "Shared Total As Number\r\nif {T.Amount} > 0 then\r\n    Total = Total + {T.Amount}\r\nend if\r\nformula = Total", "Float64"),
                Formula("Show", "Shared Total As Number\r\nformula = Total", "Float64"),
                Formula("Twice", "{@Show} * 2", "Float64"),
            ],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" }],
            Sections = [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "RegionName", FieldName = "Region", Bounds = new(0, 0, 1440, 240) }] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true, Objects = [
                    new FieldObject { Name = "AddField", FieldName = "@Add", Bounds = new(1500, 0, 1440, 240), Format = number }] },
                new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, Objects = [
                    new FieldObject { Name = "ShowField", FieldName = "@Show", Bounds = new(1500, 0, 1440, 240), Format = number },
                    new FieldObject { Name = "TwiceField", FieldName = "@Twice", Bounds = new(3000, 0, 1440, 240), Format = number }] }]
        };

        var printed = await Printed(report);

        // East adds 2.50; West adds 4.00, 1.00 and 0.50 on top of it.
        Assert.That(printed, Is.EqualTo(new[] { "East", "2.50", "5.00", "West", "8.00", "16.00" }), string.Join("|", printed));
    }

    // The list's accumulation placed in a details section that prints. Crystal prints what the
    // variable holds on each record: the region's items so far, one more line on each record,
    // starting again after each region header's reset. Before, each record printed nothing.
    [Test]
    public async Task AListPrintedInTheDetails_GrowsRecordByRecord()
    {
        var report = Report(detailsSuppressed: false);
        report.Sections[1].Objects.RemoveAll(o => o.Name is "ItemField" or "o_AddItem" or "o_AddAmount");
        report.Sections[1].Objects.Add(Placed("AddItem", width: 2880));
        var printed = await Printed(report);

        Assert.That(printed.Where(t => !t.StartsWith("TOTAL") && t is not ("East" or "West" or "0")),
            Is.EqualTo(new[] { "Apple", "Apple\nPear", "Apple\nPear", "Fig", "Fig\nKiwi", "Fig\nKiwi\nLime", "Fig\nKiwi\nLime" }),
            string.Join("|", printed));
    }

    // With no reset, the list runs on through the report: Crystal never empties it.
    [Test]
    public async Task AListNothingResets_PrintedInTheDetails_RunsOnFromGroupToGroup()
    {
        var report = Report(detailsSuppressed: false);
        report.Fields.RemoveAll(f => f.Name == "ResetList");
        report.Sections[0].Objects.RemoveAll(o => o.Name == "o_ResetList");
        report.Sections[1].Objects.RemoveAll(o => o.Name is "ItemField" or "o_AddItem" or "o_AddAmount");
        report.Sections[1].Objects.Add(Placed("AddItem", width: 2880));
        var printed = await Printed(report);

        Assert.That(printed.Where(t => !t.StartsWith("TOTAL") && t is not ("East" or "West" or "0")).Take(5),
            Is.EqualTo(new[] { "Apple", "Apple\nPear", "Apple\nPear\nFig", "Apple\nPear\nFig\nKiwi", "Apple\nPear\nFig\nKiwi\nLime" }),
            string.Join("|", printed));
    }
}
