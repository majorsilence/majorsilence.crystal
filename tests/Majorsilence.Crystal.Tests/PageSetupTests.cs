using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

// Which page a report prints on. Record 398 holds the page it was last laid out on, with
// byte 41 set when that page is the template's own; clear, the report follows a printer,
// and the paper its printer settings (record 7) name is the one Crystal prints on.
[TestFixture]
public class PageSetupTests
{
    private const int Letter = 1, Legal = 5, A4 = 9;

    private static TslvRecord PageSetup(int widthTwips, int heightTwips, bool ownPage)
    {
        var data = new byte[48];
        data[0] = (byte)(widthTwips >> 24); data[1] = (byte)(widthTwips >> 16);
        data[2] = (byte)(widthTwips >> 8); data[3] = (byte)widthTwips;
        data[4] = (byte)(heightTwips >> 24); data[5] = (byte)(heightTwips >> 16);
        data[6] = (byte)(heightTwips >> 8); data[7] = (byte)heightTwips;
        data[41] = ownPage ? (byte)1 : (byte)0;
        return new TslvRecord { Tag = 398, Data = data };
    }

    // Two leading bytes, the mask, then one big-endian 16-bit value per set bit in bit order.
    private static TslvRecord PrinterSettings(int mask, params int[] values)
    {
        var data = new List<byte> { 0, 0, (byte)(mask >> 8), (byte)mask };
        foreach (int v in values) { data.Add((byte)(v >> 8)); data.Add((byte)v); }
        return new TslvRecord { Tag = 7, Data = data.ToArray() };
    }

    private const int Orientation = 0x1, PaperCode = 0x2, Length = 0x4, Width = 0x8;
    private const int Portrait = 1, Landscape = 2;

    // The print quality follows the paper, copies and source in the mask's order; a named
    // quality (Windows' high is -4) is no resolution, and neither is a setting not given.
    [Test]
    public void PrinterResolution_IsThePrintQualityInDotsAnInch()
    {
        const int Copies = 0x100, Source = 0x200, Quality = 0x400, Duplex = 0x1000;
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ReadPrinterResolution(
                PrinterSettings(Orientation | PaperCode | Copies | Source | Quality, Portrait, 1, 1, 7, 300)), Is.EqualTo(300));
            Assert.That(RptParser.ReadPrinterResolution(PrinterSettings(Orientation | Quality, Portrait, -4)), Is.Null);
            Assert.That(RptParser.ReadPrinterResolution(PrinterSettings(Orientation | Duplex, Portrait, 300)), Is.Null);
            Assert.That(RptParser.ReadPrinterResolution(null), Is.Null);
        });
    }

    // A real template's settings: the mask also carries scale, copies, source and quality,
    // which follow the paper and must not shift it.
    [Test]
    public void PrinterSettings_FromATemplate_NameLetterPortrait()
    {
        string path = Path.GetFullPath("../../../../rpt-corpus/souvikduttachoudhury__CustomFunctions.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "run scripts/download-test-rpts.sh");

        var settings = RptParser.Parse(path).RawChunks.First(c => c.Tag == 7);

        Assert.That(RptParser.ReadPrinterPaper(settings), Is.EqualTo((((int, int)?)(12240, 15840), (bool?)false)));
    }

    [Test]
    public void FollowingAPrinter_TheSettingsPaperReplacesTheStoredPage()
    {
        var page = RptParser.ResolvePage(PageSetup(12240, 15840, ownPage: false),
                                         PrinterSettings(Orientation | PaperCode, Portrait, A4));

        Assert.That(page, Is.EqualTo((11906, 16834, false)), "A4 in the printer's dots: 7,014 of them at 600 an inch");
    }

    // With No Printer there are no printer's dots, and the page is as long as the paper; a page
    // the template keeps as its own is the size it stores.
    [Test]
    public void A4WithoutAPrinter_IsThePapersOwnLength()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ResolvePage(PageSetup(12240, 15840, ownPage: false),
                    PrinterSettings(Orientation | PaperCode, Portrait, A4), noPrinter: true),
                Is.EqualTo((11906, 16838, false)));
            Assert.That(RptParser.ResolvePage(PageSetup(11906, 16838, ownPage: true),
                    PrinterSettings(Orientation | PaperCode, Portrait, A4)),
                Is.EqualTo((11906, 16838, false)));
        });
    }

    [Test]
    public void ItsOwnPage_IsKeptWhateverThePrinterSettingsSay()
    {
        var page = RptParser.ResolvePage(PageSetup(12240, 15840, ownPage: true),
                                         PrinterSettings(Orientation | PaperCode, Portrait, A4));

        Assert.That(page, Is.EqualTo((12240, 15840, false)));
    }

    [Test]
    public void ALandscapeSetting_TurnsThePaper()
    {
        var page = RptParser.ResolvePage(PageSetup(12240, 15840, ownPage: false),
                                         PrinterSettings(Orientation | PaperCode, Landscape, Legal));

        Assert.That(page, Is.EqualTo((20160, 12240, false)));
    }

    // Ledger is 17 inches across and 11 down in portrait, Tabloid's sheet the other way: a
    // portrait Ledger report prints 17 by 11, and turned it prints 11 by 17.
    [TestCase(Portrait, 24480, 15840, TestName = "Ledger_InPortrait_IsWide")]
    [TestCase(Landscape, 15840, 24480, TestName = "Ledger_InLandscape_IsTall")]
    public void Ledger_IsWideInPortrait(int orientation, int width, int height)
    {
        const int Ledger = 4;
        var page = RptParser.ResolvePage(PageSetup(27360, 12240, ownPage: false),
                                         PrinterSettings(Orientation | PaperCode, orientation, Ledger));

        Assert.That(page, Is.EqualTo((width, height, false)));
    }

    [Test]
    public void WithNoOrientationSetting_TheStoredPageKeepsItsShape()
    {
        var page = RptParser.ResolvePage(PageSetup(15840, 12240, ownPage: false),
                                         PrinterSettings(PaperCode, A4));

        Assert.That(page, Is.EqualTo((16834, 11906, false)));
    }

    // A custom size is stored as a length and width in tenths of a millimetre, and wins
    // over the paper code beside it: 100 x 150 mm here, beside a Letter code.
    [Test]
    public void ALengthAndWidth_WinOverThePaperCode()
    {
        var page = RptParser.ResolvePage(PageSetup(12240, 15840, ownPage: false),
                                         PrinterSettings(Orientation | PaperCode | Length | Width, Portrait, Letter, 1500, 1000));

        Assert.That(page, Is.EqualTo((5669, 8504, false)));
    }

    // A custom size is asked of the printer, which feeds nothing larger than Legal: a report
    // asking for a 19 by 8.5 inch landscape sheet prints on Legal landscape, 14 by 8.5.
    // A named paper larger than Legal is not held to it.
    [Test]
    public void ACustomSizeLargerThanLegal_PrintsOnLegal()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ResolvePage(PageSetup(15840, 12240, ownPage: false),
                    PrinterSettings(Orientation | PaperCode | Length | Width, Landscape, 0, 4826, 2159)),
                Is.EqualTo((20160, 12240, false)));
            Assert.That(RptParser.ResolvePage(PageSetup(15840, 12240, ownPage: false),
                    PrinterSettings(Orientation | PaperCode, Landscape, 8)),
                Is.EqualTo((23811, 16838, false)), "A3 landscape");
        });
    }

    // Settings that name no paper this can size leave the report on its printer's paper,
    // the stored page kept as the best guess; an orientation still turns it, as Crystal
    // turns the printer's paper.
    [TestCase(Orientation, new[] { Landscape }, 20160, 12240, TestName = "PrinterSettings_WithOnlyAnOrientation_TurnTheStoredPage")]
    [TestCase(Orientation | PaperCode, new[] { Landscape, 149 }, 20160, 12240, TestName = "PrinterSettings_WithAnUnknownPaperCode_TurnTheStoredPage")]
    [TestCase(PaperCode, new[] { 256 }, 12240, 20160, TestName = "PrinterSettings_WithOnlyAnUnknownPaperCode_LeaveTheStoredPage")]
    public void PrinterSettingsNamingNoPaper_LeaveTheReportOnItsPrintersPaper(int mask, int[] values, int width, int height)
    {
        var page = RptParser.ResolvePage(PageSetup(12240, 20160, ownPage: false), PrinterSettings(mask, values));

        Assert.That(page, Is.EqualTo((width, height, true)), "the printer's paper, so marked as such");
    }

    // With no paper of its own, the report prints on the printer's default paper: the
    // stored page is kept as the best guess and marked as the printer's.
    [Test]
    public void WithoutPrinterSettings_TheStoredPageIsKept_AsThePrintersPaper()
    {
        Assert.That(RptParser.ResolvePage(PageSetup(12240, 20160, ownPage: false), null), Is.EqualTo((12240, 20160, true)));
    }

    // An older template carries no record 398, only its printer settings, and prints on
    // the paper and the way round that they name.
    [Test]
    public void WithoutAStoredPage_ThePrinterSettingsGiveThePage()
    {
        Assert.That(RptParser.ResolvePage(null, PrinterSettings(Orientation | PaperCode, Landscape, Letter)),
            Is.EqualTo((15840, 12240, false)));
        Assert.That(RptParser.ResolvePage(null, PrinterSettings(Orientation, Landscape)),
            Is.EqualTo((15840, 12240, true)), "Letter turned, as the printer's paper");
    }

    // A template with neither record stores no page and prints on its printer's paper: three
    // such letters in the larger set print on A4 against a printer that holds A4.
    [Test]
    public void WithNeitherAStoredPageNorPrinterSettings_ThePrintersPaperIsUsed()
    {
        Assert.That(RptParser.ResolvePage(null, null), Is.EqualTo((12240, 15840, true)));
    }

    // A template set for No Printer is formatted for the screen: its page is its own, not a
    // printer's, though the stored page follows a printer.
    [Test]
    public void ATemplateForNoPrinter_KeepsItsPage()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ResolvePage(PageSetup(12240, 20160, ownPage: false), null, noPrinter: true),
                Is.EqualTo((12240, 20160, false)));
            Assert.That(RptParser.ResolvePage(PageSetup(12240, 20160, ownPage: false), PrinterSettings(Orientation, Landscape), noPrinter: true),
                Is.EqualTo((20160, 12240, false)));
            Assert.That(RptParser.ResolvePage(null, null, noPrinter: true), Is.EqualTo((12240, 15840, false)));
        });
    }

    [Test]
    public void ItsOwnPage_IsNotThePrintersPaper()
    {
        Assert.That(RptParser.ResolvePage(PageSetup(12240, 20160, ownPage: true), null), Is.EqualTo((12240, 20160, false)));
    }

    // Record 102: the report's margins, or 0x80000000 in all four for the default ones. The
    // expected values are the runtime's own PrintOptions.PageMargins for each file.
    [TestCase("rpt-corpus-external/typography__font_styles.rpt", 720, 720, 720, 720, TestName = "Margins_TheReportsOwn_AreRead")]
    [TestCase("rpt-corpus/boyum__ServiceContract.rpt", 1008, 168, 168, 173, TestName = "Margins_TheReportsOwn_AreReadSideBySide")]
    [TestCase("rpt-corpus-external/parking__orders.rpt", 360, 360, 360, 360, TestName = "Margins_Default_ForNoPrinter_AreAQuarterInch")]
    [TestCase("rpt-corpus/boyum__iPaymentCreditCardStatement.rpt", 360, 360, 360, 360, TestName = "Margins_Default_ForNoPrinter_AreAQuarterInch_LandscapeToo")]
    [TestCase("rpt-corpus/benbrahim777__CustomerList.rpt", 240, 240, 240, 240, TestName = "Margins_Default_ForANamedPrinter_AreTheDefaultPrintersSixthOfAnInch")]
    [TestCase("rpt-corpus/benbrahim777__SalesByCustomer-Grouped.rpt", 240, 240, 240, 240, TestName = "Margins_Default_ForTheDefaultPrinter_AreASixthOfAnInch")]
    public void Margins_AreTheRuntimes(string file, int left, int right, int top, int bottom)
    {
        string path = Path.GetFullPath($"../../../../{file}", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "run scripts/download-test-rpts.sh");

        var page = RptParser.Parse(path).Report!.Page;

        Assert.That((page.LeftMarginTwips, page.RightMarginTwips, page.TopMarginTwips, page.BottomMarginTwips),
            Is.EqualTo((left, right, top, bottom)));
    }

    // The default margins are the screen driver's for a template set for No Printer, and the
    // printer's otherwise, whichever way the page is turned.
    [Test]
    public void Margins_DefaultSentinel_FollowWhatTheReportPrintsTo()
    {
        var sentinel = new byte[122];
        foreach (int at in new[] { 3, 7, 11, 15 }) sentinel[at] = 0x80;
        var margins = new TslvRecord { Tag = 102, Data = sentinel };

        Assert.That(RptParser.ResolveMargins(margins, noPrinter: true), Is.EqualTo((360, 360, 360, 360)));
        Assert.That(RptParser.ResolveMargins(margins, noPrinter: false), Is.EqualTo((240, 240, 240, 240)));
    }

    // Byte 46 of the same record is Suppress Printing If No Records: given no rows, the Crystal
    // runtime exports an empty document for a report that sets it.
    [Test]
    public void SuppressPrintingIfNoRecords_IsReadFromTheMarginsRecord()
    {
        var off = new byte[122];
        var on = new byte[122];
        on[46] = 1;

        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ReadSuppressIfNoRecords(new TslvRecord { Tag = 102, Data = on }), Is.True);
            Assert.That(RptParser.ReadSuppressIfNoRecords(new TslvRecord { Tag = 102, Data = off }), Is.False);
            Assert.That(RptParser.ReadSuppressIfNoRecords(null), Is.False, "a file without the record");
        });
    }

    [Test]
    public void Margins_TheReportsOwn_DoNotDependOnThePrinter()
    {
        var data = new byte[122];
        foreach (var (at, value) in new[] { (3, 500), (7, 400), (11, 300), (15, 200) })
        {
            data[at + 2] = (byte)(value >> 8);
            data[at + 3] = (byte)value;
        }
        var margins = new TslvRecord { Tag = 102, Data = data };

        Assert.That(RptParser.ResolveMargins(margins, noPrinter: true), Is.EqualTo((500, 400, 300, 200)));
        Assert.That(RptParser.ResolveMargins(margins, noPrinter: false), Is.EqualTo((500, 400, 300, 200)));
    }

    // CrystalCmd's dataset sample, which Crystal prints on A4 against an A4 printer and on
    // Letter against a Letter one, from the same file.
    [Test]
    public void ATemplateOnItsPrintersPaper_IsMarkedSo()
    {
        string path = Path.GetFullPath("../../../../../../CrystalCmd/dotnet/Majorsilence.CrystalCmd.NetFrameworkServer/Majorsilence.CrystalCmd.Tests/the_dotnet_dataset_report.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "needs a CrystalCmd checkout beside this one");

        var page = RptParser.Parse(path).Report!.Page;

        Assert.That((page.WidthTwips, page.HeightTwips, page.PaperFromPrinter), Is.EqualTo((12240, 15840, true)));
    }

    // Record 3 names the printer a template is set for; one set for No Printer has none, and
    // record 5 instead. One with neither is formatted against the default printer, which the
    // runtime binds it to when asked, where it leaves one set for No Printer on the screen.
    [TestCase("benbrahim777__CustomerList.rpt", "Microsoft XPS Document Writer")]
    [TestCase("souvikduttachoudhury__CustomFunctions.rpt", null)]
    [TestCase("benbrahim777__BeforeTV.rpt", "")]
    public void Printer_IsTheOneTheTemplateIsSetFor(string file, string? printer)
    {
        string path = Path.GetFullPath("../../../../rpt-corpus/" + file, AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "run scripts/download-test-rpts.sh");

        Assert.That(RptParser.Parse(path).Report!.PrinterName, Is.EqualTo(printer));
    }

    // Two leading bytes, then the driver, printer and port, each a big-endian length and text.
    private static TslvRecord Printer(params string[] names)
    {
        var data = new List<byte> { 0, 1 };
        foreach (var name in names)
        {
            int length = name.Length + 1;
            data.AddRange([(byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length]);
            data.AddRange(System.Text.Encoding.Latin1.GetBytes(name));
            data.Add(0);
        }
        return new TslvRecord { Tag = 3, Data = data.ToArray() };
    }

    [Test]
    public void Printer_ReadsTheNameAfterTheDriver_AndNoneForTheScreen()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.ReadPrinterName(Printer("winspool", "Office Laser", "Ne01:")), Is.EqualTo("Office Laser"));
            Assert.That(RptParser.ReadPrinterName(Printer("DISPLAY", "", "")), Is.Null);
            Assert.That(RptParser.ReadPrinterName(null), Is.Null);
        });
    }
}
