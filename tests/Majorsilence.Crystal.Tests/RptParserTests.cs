using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Decryption;
using Majorsilence.Crystal.Parser.OleStorage;
using Majorsilence.Crystal.Parser.Sections;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

[TestFixture]
public class RptParserTests
{
    private static readonly string SampleReport1 =
        Path.GetFullPath("../../../../../../CrystalCmd/thereport.rpt",
            AppContext.BaseDirectory);

    private static readonly string SampleReport2 =
        Path.GetFullPath("../../../../../../CrystalCmd/the_java_dataset_report.rpt",
            AppContext.BaseDirectory);

    // A section's background colour is a set flag and then B, G, R in its properties
    // record. This report gives each of its seven sections a different one, and the Crystal
    // runtime reports exactly these for it.
    [Test]
    public void SectionBackColor_IsReadForEverySectionKind()
    {
        string path = Path.GetFullPath("../../../../rpt-corpus/benbrahim777__USA-Orders-Pct-colored.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "run scripts/download-test-rpts.sh");

        var report = RptParser.Parse(path).Report!;
        string? Color(SectionType type) => report.Sections.First(s => s.Type == type).BackColor;

        Assert.Multiple(() =>
        {
            Assert.That(Color(SectionType.PageHeader), Is.EqualTo("#FF8000"));
            Assert.That(Color(SectionType.PageFooter), Is.EqualTo("#FF00FF"));
            Assert.That(Color(SectionType.ReportHeader), Is.EqualTo("#FF0000"));
            Assert.That(Color(SectionType.ReportFooter), Is.EqualTo("#800080"));
            Assert.That(Color(SectionType.GroupHeader), Is.EqualTo("#FFFF00"));
            Assert.That(Color(SectionType.GroupFooter), Is.EqualTo("#0000FF"));
            Assert.That(Color(SectionType.Details), Is.EqualTo("#00FF00"));
        });
    }

    // A summary report keeps its details for drill-down but does not print them: the Details
    // and group-footer *areas* are "Hide (Drill-Down OK)", with neither the areas nor their
    // sections suppressed. The Crystal runtime reports exactly these two hidden
    // (AreaFormat.EnableHideForDrillDown), and Crystal prints one line per customer.
    [Test]
    public void AnAreaHiddenForDrillDown_DoesNotPrint()
    {
        string path = Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Top5USA-piechart.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "run scripts/download-test-rpts.sh");

        var report = RptParser.Parse(path).Report!;
        bool Suppressed(SectionType type) => report.Sections.Where(s => s.Type == type).All(s => s.Suppress);

        Assert.Multiple(() =>
        {
            Assert.That(Suppressed(SectionType.Details), Is.True);
            Assert.That(Suppressed(SectionType.GroupFooter), Is.True);
            Assert.That(Suppressed(SectionType.GroupHeader), Is.False);
            Assert.That(Suppressed(SectionType.ReportFooter), Is.False);
        });
    }

    [Test]
    public void SectionBackColor_IsNullWhereTheSectionHasNone()
    {
        Assume.That(File.Exists(SampleReport1), Is.True);
        var report = RptParser.Parse(SampleReport1).Report!;
        Assert.That(report.Sections.Select(s => s.BackColor), Is.All.Null);
    }

    [Test]
    [TestCase(nameof(SampleReport1))]
    [TestCase(nameof(SampleReport2))]
    public void OleReader_Opens_ValidRptFile(string reportKey)
    {
        string path = reportKey == nameof(SampleReport1) ? SampleReport1 : SampleReport2;
        Assume.That(File.Exists(path), Is.True, $"Sample file not found: {path}");

        using var reader = OleReader.Open(path);
        Assert.That(reader.HasStream("Contents"), Is.True);
    }

    [Test]
    [TestCase(nameof(SampleReport1))]
    [TestCase(nameof(SampleReport2))]
    public void OleReader_ReadsContentsStream(string reportKey)
    {
        string path = reportKey == nameof(SampleReport1) ? SampleReport1 : SampleReport2;
        Assume.That(File.Exists(path), Is.True);

        using var reader = OleReader.Open(path);
        byte[] contents = reader.ReadStream("Contents");
        Assert.That(contents.Length, Is.GreaterThan(0));
    }

    [Test]
    [TestCase(nameof(SampleReport1))]
    [TestCase(nameof(SampleReport2))]
    public void ContentDecryptor_DetectsEncryption(string reportKey)
    {
        string path = reportKey == nameof(SampleReport1) ? SampleReport1 : SampleReport2;
        Assume.That(File.Exists(path), Is.True);

        using var reader = OleReader.Open(path);
        byte[] contents = reader.ReadStream("Contents");
        bool encrypted = ContentDecryptor.IsEncrypted(contents);

        Assert.That(encrypted, Is.True, "Expected test RPT files to have encrypted Contents.");
    }

    [Test]
    [TestCase(nameof(SampleReport1))]
    [TestCase(nameof(SampleReport2))]
    public void ReportInfoParser_ParsesBothFiles(string reportKey)
    {
        string path = reportKey == nameof(SampleReport1) ? SampleReport1 : SampleReport2;
        Assume.That(File.Exists(path), Is.True);

        using var reader = OleReader.Open(path);
        byte[] riData = reader.ReadStream("ReportInfo");
        var parser = new ReportInfoParser();
        var record = parser.Parse(riData);

        Assert.That(record, Is.Not.Null);
        Console.WriteLine($"ReportInfo — FormatVersion: {record.FormatVersion}, Flag04F0: {record.Flag04F0}");
        Console.WriteLine($"Unknown tags: {string.Join(", ", record.UnknownTags.Keys.Select(k => $"0x{k:X4}"))}");
    }

    [Test]
    [TestCase(nameof(SampleReport1))]
    [TestCase(nameof(SampleReport2))]
    public void QeSessionParser_ParsesBothFiles(string reportKey)
    {
        string path = reportKey == nameof(SampleReport1) ? SampleReport1 : SampleReport2;
        Assume.That(File.Exists(path), Is.True);

        using var reader = OleReader.Open(path);
        byte[] qeData = reader.ReadStream("QESession");
        var parser = new QeSessionParser();
        var record = parser.Parse(qeData);

        Assert.That(record.IsValid, Is.True);
        Console.WriteLine($"QENG version: {record.Version}, flags: 0x{record.Flags:X8}");
        Console.WriteLine($"Payload size: {record.PayloadLength} bytes");
        if (record.ExtractedStrings.Count > 0)
        {
            Console.WriteLine("Extracted strings:");
            foreach (var s in record.ExtractedStrings.Take(20))
                Console.WriteLine($"  \"{s}\"");
        }
    }

    [Test]
    [TestCase("../../../../rpt-corpus/benbrahim777__Top5USA.rpt")]
    [TestCase("../../../../rpt-corpus/boyum__Activity.rpt")]
    public void QeSession_DecryptsToValidTslv(string relativePath)
    {
        string path = Path.GetFullPath(relativePath, AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(path);
        Assert.That(result.Success, Is.True);
        var qe = result.QeSession;
        Assert.That(qe, Is.Not.Null, "expected a QESession stream");
        Assert.That(qe!.IsValid, Is.True);
        Assert.That(qe.DecryptionSucceeded, Is.True,
            "QESession should decrypt with the fixed key (issue #36)");
        Assert.That(qe.DecryptedPayload, Is.Not.Null);
        Assert.That(qe.DecryptedPayload!.Length, Is.GreaterThan(1000),
            "decrypted QESession is the full QueryEngine dependency graph");
        Assert.That(qe.DecryptedPayload[0], Is.EqualTo(0xF8),
            "decrypted QESession inflates to a TSLV stream");
    }

    [Test]
    [TestCase(nameof(SampleReport1))]
    [TestCase(nameof(SampleReport2))]
    public void RptParser_ParsesWithoutThrowing(string reportKey)
    {
        string path = reportKey == nameof(SampleReport1) ? SampleReport1 : SampleReport2;
        Assume.That(File.Exists(path), Is.True);

        var result = RptParser.Parse(path);

        Assert.That(result, Is.Not.Null);
        Assert.That(result.Success, Is.True);
        Console.WriteLine($"CR version: {result.Report!.CrVersion}");
        Console.WriteLine($"Warnings ({result.Warnings.Count}):");
        foreach (var w in result.Warnings)
            Console.WriteLine($"  {w}");
        Console.WriteLine($"Raw chunks: {result.RawChunks.Count}");
        var sections = result.Report!.Sections;
        Console.WriteLine($"Sections ({sections.Count}):");
        foreach (var s in sections)
            Console.WriteLine($"  {s.Type}  height={s.HeightTwips}twips  objects={s.Objects.Count}");
        // Dump tag distribution for diagnostics
        var tagGroups = result.RawChunks.GroupBy(r => r.Tag).OrderBy(g => g.Key);
        Console.WriteLine($"Tag distribution: {string.Join(", ", tagGroups.Select(g => $"{g.Key}×{g.Count()}"))}");
    }

    // ---------------------------------------------------------------------------
    // Corpus test: runs against every .rpt file in tests/rpt-corpus/ (if present).
    // Populate the corpus by running: scripts/download-test-rpts.sh --download-only
    // ---------------------------------------------------------------------------

    private static readonly string CorpusDir =
        Path.GetFullPath("../../../../rpt-corpus", AppContext.BaseDirectory);

    private static IEnumerable<TestCaseData> CorpusFiles()
    {
        if (!Directory.Exists(CorpusDir))
            yield break;

        foreach (var f in Directory.EnumerateFiles(CorpusDir, "*.rpt", SearchOption.TopDirectoryOnly))
            yield return new TestCaseData(f).SetName(Path.GetFileName(f));
    }

    [Test]
    [TestCaseSource(nameof(CorpusFiles))]
    public void RptParser_CorpusFile_ParsesWithoutThrowing(string rptPath)
    {
        var result = RptParser.Parse(rptPath);

        Console.WriteLine($"  Success={result.Success}  sections={result.Report?.Sections.Count ?? 0}  chunks={result.RawChunks.Count}");
        foreach (var s in result.Report?.Sections ?? [])
            Console.WriteLine($"    {s.Type}  height={s.HeightTwips}  objects={s.Objects.Count}");
        foreach (var w in result.Warnings)
            Console.WriteLine($"    [WARN] {w}");

        Assert.That(result.Success, Is.True, $"Parse failed for {Path.GetFileName(rptPath)}");
        Assert.That(result.Report!.Sections, Is.Not.Empty, "Expected at least one section");
    }

    [Test]
    [TestCaseSource(nameof(CorpusFiles))]
    public void RptParser_CorpusFile_ExtractsDbFields(string rptPath)
    {
        var result = RptParser.Parse(rptPath);
        Assume.That(result.Success, Is.True);

        var dbFields = result.Report!.Fields.OfType<DatabaseField>().ToList();
        Console.WriteLine($"  DB fields ({dbFields.Count}):");
        foreach (var f in dbFields)
            Console.WriteLine($"    ColumnName='{f.ColumnName}' DataType={f.DataType}");

        // Every DB field should have a non-empty name and a known data type
        foreach (var f in dbFields)
        {
            Assert.That(f.ColumnName, Is.Not.Empty, "DB field should have a non-empty ColumnName");
            Assert.That(f.Name, Is.EqualTo(f.ColumnName), "Name and ColumnName should match for DB fields");
        }

        Console.WriteLine($"  RecordSelectionFormula: '{result.Report.RecordSelectionFormula}'");
    }

    [Test]
    [TestCaseSource(nameof(CorpusFiles))]
    public void RptParser_CorpusFile_FieldObjectsHaveNames(string rptPath)
    {
        var result = RptParser.Parse(rptPath);
        Assume.That(result.Success, Is.True);

        var detailSections = result.Report!.Sections
            .Where(s => s.Type == Majorsilence.Crystal.Model.SectionType.Details)
            .ToList();

        foreach (var sec in detailSections)
        {
            foreach (var obj in sec.Objects.OfType<Majorsilence.Crystal.Model.Objects.FieldObject>())
            {
                Console.WriteLine($"  FieldObject.FieldName='{obj.FieldName}' bounds={obj.Bounds}");
                Assert.That(obj.FieldName, Is.Not.Null, "FieldObject.FieldName should not be null");
            }
        }
    }

    [TestCaseSource(nameof(CorpusFiles))]
    public void RptParser_CorpusFile_TextObjectsHaveContent(string rptPath)
    {
        var result = RptParser.Parse(rptPath);
        Assume.That(result.Success, Is.True);

        var textObjects = result.Report!.Sections
            .SelectMany(s => s.Objects.OfType<Majorsilence.Crystal.Model.Objects.TextObject>())
            .ToList();

        // If the report has TextObjects, at least one should have non-trivial content
        // (not just a fallback internal name like "Text1")
        if (textObjects.Count > 0)
        {
            Console.WriteLine($"  TextObjects: {textObjects.Count}");
            foreach (var t in textObjects)
                Console.WriteLine($"    '{t.Text}' color={t.Format.ForeColor ?? "default"}");

            bool anyReal = textObjects.Any(t => t.Text.Length > 0 && !t.Text.StartsWith("Text", StringComparison.OrdinalIgnoreCase));
            Assert.That(anyReal, Is.True, "At least one TextObject should have real content (not internal name fallback)");
        }
    }

    [Test]
    [TestCaseSource(nameof(CorpusFiles))]
    public void RptParser_CorpusFile_FieldObjectsNoInternalNames(string rptPath)
    {
        var result = RptParser.Parse(rptPath);
        Assume.That(result.Success, Is.True);

        var allFields = result.Report!.Sections
            .SelectMany(s => s.Objects.OfType<Majorsilence.Crystal.Model.Objects.FieldObject>())
            .ToList();

        Console.WriteLine($"  FieldObjects ({allFields.Count}):");
        foreach (var f in allFields)
            Console.WriteLine($"    '{f.FieldName}' align={f.Format.HAlign}");

        // No FieldObject should have a Crystal internal name like "Field1", "Field2" etc.
        foreach (var f in allFields)
        {
            bool isInternalName = System.Text.RegularExpressions.Regex.IsMatch(f.FieldName, @"^Field\d+$");
            Assert.That(isInternalName, Is.False, $"FieldObject '{f.FieldName}' still uses Crystal internal name");
        }
    }

    [Test]
    [TestCaseSource(nameof(CorpusFiles))]
    public void RptParser_CorpusFile_GroupsExtracted(string rptPath)
    {
        var result = RptParser.Parse(rptPath);
        Assume.That(result.Success, Is.True);

        Console.WriteLine($"  Groups ({result.Report!.Groups.Count}):");
        foreach (var g in result.Report.Groups)
            Console.WriteLine($"    Level={g.Level} FieldName='{g.FieldName}' Sort={g.SortOrder}");

        // Groups may be empty for some files; when present, each must have a non-empty field name
        foreach (var g in result.Report.Groups)
            Assert.That(g.FieldName, Is.Not.Empty, "Group FieldName should not be empty");
    }

    [Test]
    [TestCaseSource(nameof(CorpusFiles))]
    public void RptParser_CorpusFile_ReportTitleExtracted(string rptPath)
    {
        var result = RptParser.Parse(rptPath);
        Assume.That(result.Success, Is.True);

        Console.WriteLine($"  ReportTitle='{result.Report!.ReportTitle}' Author='{result.Report.Author}'");

        // Title may legitimately be empty if the RPT author didn't fill in summary properties.
        // Assert only that it doesn't throw and is a valid (possibly empty) string.
        Assert.That(result.Report.ReportTitle, Is.Not.Null, "ReportTitle should not be null");
    }

    private static readonly string RunningTotalCorpusFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__ChinaOrders-RunningTotals.rpt",
            AppContext.BaseDirectory);

    [Test]
    public void RptParser_RunningTotalField_ParsesSummarizedFieldAndFunction()
    {
        Assume.That(File.Exists(RunningTotalCorpusFile), Is.True,
            "Running-total corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(RunningTotalCorpusFile);
        Assert.That(result.Success, Is.True);

        var rt = result.Report!.Fields.OfType<RunningTotalField>().FirstOrDefault();
        Assert.That(rt, Is.Not.Null, "Expected at least one RunningTotalField");
        Assert.That(rt!.SummarizedFieldName, Is.EqualTo("Order Amount"),
            "SummarizedFieldName should be the column name (table prefix stripped)");
        Assert.That(rt.Function, Is.EqualTo(AggregateFunction.Sum),
            "Function should be Sum (Crystal operation 0)");
    }

    // A running total's operation, as the Crystal runtime gives it: a count is a count. Every
    // running total was read as a sum, and a count of a text field printed blank.
    [TestCase("rpt-corpus/benbrahim777__ChinaOrders-RunningTotals.rpt", "Order Total", AggregateFunction.Sum)]
    [TestCase("rpt-corpus-external/worrall__MostRecentStructuringOfCanadianCities.rpt", "DateGroupTotal",
        AggregateFunction.Count)]
    public void ARunningTotal_HasItsOperation(string file, string name, AggregateFunction function)
    {
        string path = Path.GetFullPath("../../../../" + file, AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, file + " not found");

        var rt = RptParser.Parse(path).Report!.Fields.OfType<RunningTotalField>().Single(f => f.Name == name);

        Assert.That(rt.Function, Is.EqualTo(function));
    }

    // A running total's evaluate and reset conditions, as the Crystal runtime gives them: on a
    // change of a field, on a change of a group (numbered from 1), or never.
    [TestCase("rpt-corpus/benbrahim777__ChinaOrders-RunningTotals.rpt", "Order Total",
        RunningTotalCondition.OnChangeOfField, "Orders.Order ID", RunningTotalCondition.None, 0, null)]
    [TestCase("rpt-corpus-external/meridian_sales__01_customer_statement.rpt", "RTBalance",
        RunningTotalCondition.None, null, RunningTotalCondition.OnChangeOfGroup, 1, null)]
    [TestCase("rpt-corpus-external/meridian_freight__14_fuel_surcharge_revenue.rpt", "RTChargeRunning",
        RunningTotalCondition.None, null, RunningTotalCondition.OnChangeOfField, 0, "charge_type.name")]
    public void ARunningTotal_HasItsConditions(string file, string name, RunningTotalCondition evaluateOn,
        string? evaluateCondition, RunningTotalCondition resetOn, int resetGroup, string? resetCondition)
    {
        string path = Path.GetFullPath("../../../../" + file, AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, file + " not found");

        var rt = RptParser.Parse(path).Report!.Fields.OfType<RunningTotalField>().Single(f => f.Name == name);

        Assert.That((rt.EvaluateOn, rt.EvaluateCondition, rt.ResetOn, rt.ResetGroup, rt.ResetCondition),
            Is.EqualTo((evaluateOn, evaluateCondition, resetOn, resetGroup, resetCondition)));
    }

    // ---------------------------------------------------------------------------
    // Number separators -> report Language
    // ---------------------------------------------------------------------------

    private static readonly string DanishSeparatorFile = Path.GetFullPath(
        "../../../../rpt-corpus/boyum__InventoryTransfer_HANA.rpt", AppContext.BaseDirectory);

    // .NET fills "," and "." in a format string from the *rendering* culture, so a report
    // whose numbers use "." for thousands and "," for decimals can only come out right if
    // the report names a culture that spells them that way. The separators the file records
    // pick the tag; it carries separators rather than claiming a locale.
    [Test]
    public void RptParser_EuropeanSeparators_ChooseAMatchingLanguage()
    {
        Assume.That(File.Exists(DanishSeparatorFile), Is.True,
            "corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(DanishSeparatorFile);
        Assert.That(result.Success, Is.True);
        Assert.That(result.Report!.Language, Is.EqualTo("de-DE"),
            "this report records '.' thousands and ',' decimals");
    }

    [Test]
    public void RptParser_UsSeparators_ChooseEnUs()
    {
        Assume.That(File.Exists(GroupedSalesFile), Is.True,
            "corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(GroupedSalesFile);
        Assert.That(result.Report!.Language, Is.EqualTo("en-US"));
    }

    // ---------------------------------------------------------------------------
    // Chart category (tag 289)
    // ---------------------------------------------------------------------------

    private static readonly string ChartNoCategoryFile = Path.GetFullPath(
        "../../../../rpt-corpus-external/parking__chart_grantt.rpt", AppContext.BaseDirectory);

    private static readonly string ChartWithCategoryFile = Path.GetFullPath(
        "../../../../rpt-corpus/benbrahim777__Top5USA-piechart.rpt", AppContext.BaseDirectory);

    // A chart's definition record ends with its font block - eight or more names like
    // "Arial" or "MS Shell Dlg" - and ScanStrings brute-forces every string out of it. A
    // chart with no category string of its own leaves those fonts as the only strings after
    // the title, so the second one was taken as the category field: the converter emitted
    // Fields!MS_Shell_Dlg.Value and the engine lost the whole report with "Field
    // 'MS_Shell_Dlg' not found". A category must be a field the report actually has.
    //
    // This file is in the opt-in external corpus, so the case skips unless it was fetched
    // (scripts/download-test-rpts.sh --with-rpt-rs).
    [Test]
    public void RptParser_ChartWithNoCategoryOfItsOwn_DoesNotTakeAFontName()
    {
        Assume.That(File.Exists(ChartNoCategoryFile), Is.True,
            "external corpus not present — run scripts/download-test-rpts.sh --with-rpt-rs");

        var result = RptParser.Parse(ChartNoCategoryFile);
        Assert.That(result.Success, Is.True);

        var charts = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.ChartObject>()
            .ToList();

        // With no usable category the parser drops the chart rather than inventing one, so
        // there is nothing here at all — and crucially no category named after a typeface.
        Assert.That(charts.SelectMany(c => c.CategoryFields),
            Has.None.Matches<string>(f => f.Contains("Shell") || f == "Arial"),
            "a typeface is not a category field");
    }

    // The other side: a chart that does carry a real category must still get it.
    [Test]
    public void RptParser_ChartWithARealCategory_KeepsIt()
    {
        Assume.That(File.Exists(ChartWithCategoryFile), Is.True,
            "corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(ChartWithCategoryFile);
        var chart = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.ChartObject>()
            .FirstOrDefault();

        Assert.That(chart, Is.Not.Null, "this report has a pie chart");
        Assert.That(chart!.CategoryFields, Does.Contain("Customer Name"));
    }

    // ---------------------------------------------------------------------------
    // Numeric format (tag 249 -> 248)
    // ---------------------------------------------------------------------------

    private static readonly string PlainNumberFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Country-Region-Sort.rpt",
            AppContext.BaseDirectory);

    // An object carries two numeric-format records and the SECOND is effective. This is the
    // case that proves it: Customer ID's first record carries a "$" and its second does not,
    // and the real engine renders a bare "158". Taking the first would put a currency symbol
    // on every plain number in the corpus.
    [Test]
    public void RptParser_PlainNumericField_TakesTheSecondRecordAndGetsNoCurrency()
    {
        Assume.That(File.Exists(PlainNumberFile), Is.True,
            "Corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(PlainNumberFile);
        Assert.That(result.Success, Is.True);

        var id = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .First(f => f.FieldName == "Customer ID");

        Assert.That(id.Format?.FormatString, Is.EqualTo("#,##0"),
            "no currency symbol and no decimals, which is what the second record says");
    }

    // A date field that takes the machine's own formats must carry no format at all. This
    // was being emitted as MM/dd/yyyy, which is a fixed format that ignores the machine
    // entirely.
    //
    // Ground truth is Crystal's CSV export, which writes rendered values: these two reports
    // come back as "2000-12-02  12:00:00AM" against SalesByCustomer-Grouped's "05/26/2001"
    // from the same column of the same sample database. What separates them is the
    // common-format record, which is set on these two and clear on that one.
    //
    // The ISO look of that string is this machine, not the report - it runs en-CA, whose
    // short date is yyyy-MM-dd. Reading it as a format the report asked for would bake the
    // converting machine's locale into every report converted on it. See ExtractDateFormat.
    [TestCase("benbrahim777__Orders5-150")]
    [TestCase("benbrahim777__Orders10k")]
    public void RptParser_DateFieldOnTheMachinesFormats_GetsNoFormat(string stem)
    {
        string path = Path.GetFullPath($"../../../../rpt-corpus/{stem}.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True,
            "Corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(path);
        Assert.That(result.Success, Is.True);

        var date = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .First(f => f.FieldName == "Order Date");

        Assert.That(date.Format?.FormatString, Is.Null,
            "this field defers to the machine, so writing any format is wrong");
        Assert.That(date.Format?.FormatAfterMachineDate, Is.EqualTo("'  'h':'mm':'sstt"),
            "what follows the machine's short date is Crystal's");
    }

    // A date and time on the machine's formats whose date-time record says "date only" prints
    // the machine's short date and no time, as the runtime reports for this object. One
    // printing the time as well keeps no format, as above.
    [Test]
    public void RptParser_DateTimeOnTheMachinesFormats_PrintingTheDateAlone_GetsTheShortDate()
    {
        string path = Path.GetFullPath("../../../../rpt-corpus-external/synthetic__datetime_no_hour.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True,
            "Corpus file not found — run scripts/download-test-rpts.sh");

        var fields = RptParser.Parse(path).Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .ToDictionary(f => f.Name);

        Assert.That(fields["orderdate2"].Format?.FormatString, Is.EqualTo("d"));
        Assert.That(fields["orderdate1"].Format?.FormatString, Is.EqualTo("MM'/'dd'/'yyyy'  'mm"),
            "an object on its own formats keeps them");
    }

    private static readonly string HighlightedFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__SalesByCustomer-Grouped.rpt",
            AppContext.BaseDirectory);

    // Crystal's Highlighting Expert. This report's group subtotal carries two rules, and the
    // real engine renders it red on grey for the $53.90 subtotal on page 1 - which is what
    // pins down both the operator codes and the channel order. See ExtractConditionalFormat
    // for how the layout was read, and USA-Orders-RWB-colored for the 20 samples that
    // confirm the other operator.
    [Test]
    public void RptParser_HighlightingRules_ReadOperatorsAndColoursInOrder()
    {
        Assume.That(File.Exists(HighlightedFile), Is.True,
            "Corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(HighlightedFile);
        Assert.That(result.Success, Is.True);

        var rules = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .Select(o => o.Format?.Conditions)
            .Single(c => c is { Count: > 0 })!;

        Assert.That(rules, Has.Count.EqualTo(2));

        Assert.Multiple(() =>
        {
            Assert.That(rules[0].Operator, Is.EqualTo(ConditionalOperator.LessThan));
            Assert.That(rules[0].Threshold, Is.EqualTo(1000));
            Assert.That(rules[0].FontColor, Is.EqualTo("#FF0000"), "red, as the engine renders it");
            Assert.That(rules[0].BackColor, Is.EqualTo("#C0C0C0"), "on grey");

            Assert.That(rules[1].Operator, Is.EqualTo(ConditionalOperator.GreaterThan));
            Assert.That(rules[1].Threshold, Is.EqualTo(100000));
            Assert.That(rules[1].FontColor, Is.EqualTo("#008000"));
            Assert.That(rules[1].BackColor, Is.Null,
                "its background flag is 2, which leaves the object's own alone");
        });
    }

    private static readonly string TwoNumberStylesFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__ProductPriceList.rpt",
            AppContext.BaseDirectory);

    // Both numeric fields on this report store a "$" and a "," thousands separator, and the
    // real engine renders only one of them with either: "$14.50" for the price, a bare "1101"
    // for the product ID. The ID's record has its thousands separator off (data[4]) and no
    // symbol (data[10]); the price, a Currency field, prints with its first record, which
    // floats the "$" outside its brackets.
    //
    // Both are bracketed, so both end in a no-break space where the ")" would go: Crystal's
    // PDF has a space glyph after "1101" and after "$14.50" alike.
    [TestCase("Product_ID", "0\"\u00A0\";(0)", TestName =
        "RptParser_FormatFlagOff_DropsBothTheSymbolAndTheGrouping")]
    [TestCase("Price__SRP_", "\"$\"#,##0.00\"\u00A0\";(\"$\"#,##0.00)", TestName =
        "RptParser_FormatFlagOn_KeepsBothTheSymbolAndTheGrouping")]
    public void RptParser_NumericFormatFlag_DecidesSymbolAndGrouping(string field, string expected)
    {
        Assume.That(File.Exists(TwoNumberStylesFile), Is.True,
            "Corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(TwoNumberStylesFile);
        Assert.That(result.Success, Is.True);

        var obj = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .First(f => SanitizedName(f.FieldName) == field);

        Assert.That(obj.Format?.FormatString, Is.EqualTo(expected));
    }

    // The parser keeps Crystal's own field names, spaces and brackets included; the RDL side
    // is what sanitises them. Matching on the sanitised form keeps this test reading the way
    // the emitted report does.
    private static string SanitizedName(string name) =>
        new string(name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    // A string field carries the numeric record too, holding whatever the object was last
    // defaulted to - Customer Name's says two decimals. Formatting a string as a number
    // would corrupt it, so the field's declared type decides, not the record's presence.
    [Test]
    public void RptParser_StringField_GetsNoNumericFormat()
    {
        Assume.That(File.Exists(PlainNumberFile), Is.True,
            "Corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(PlainNumberFile);
        var name = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .First(f => f.FieldName == "Customer Name");

        Assert.That(name.Format?.FormatString, Is.Null);
    }

    // A value in a bracketed format ends in a space in Crystal's text, where its ")" would
    // go, and a right-aligned one stops a space short of its object's edge - missing it put
    // every such amount 2.6pt right. Each case below is the object that settled one
    // condition: Orders5-150's amount is bracketed; SalesByCustomer-Grouped's is on the
    // machine's formats, whose negative is "-$53.90"; CustomFunctions' ORDER_ID is on its
    // own formats with a leading minus, which leaves no room.
    [TestCase("benbrahim777__Orders5-150", "Order Amount", "\"$\"#,##0.00\"\u00A0\";(\"$\"#,##0.00)",
        TestName = "RptParser_OwnCurrencyFormat_EndsInASpace")]
    [TestCase("benbrahim777__SalesByCustomer-Grouped", "Order Amount", "\"$\"#,##0.00",
        TestName = "RptParser_MachineCurrencyFormat_EndsInNoSpace")]
    [TestCase("souvikduttachoudhury__CustomFunctions", "ORDER_ID", "0",
        TestName = "RptParser_NoCurrencySymbol_EndsInNoSpace")]
    public void RptParser_CurrencyTrailingSpace(string report, string field, string expected)
    {
        string path = Path.GetFullPath($"../../../../rpt-corpus/{report}.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "Corpus file not found — run scripts/download-test-rpts.sh");

        var detail = RptParser.Parse(path).Report!.Sections
            .Where(s => s.Type == Majorsilence.Crystal.Model.SectionType.Details)
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .First(f => f.FieldName == field);

        Assert.That(detail.Format?.FormatString, Is.EqualTo(expected));
    }

    // ---------------------------------------------------------------------------
    // Object borders (tag 237 -> 236)
    // ---------------------------------------------------------------------------

    private static readonly string BorderedReportFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__SalesByCustomer-Grouped.rpt",
            AppContext.BaseDirectory);

    // What this report draws as a box around its title, a rule under each column label and
    // a frame around its subtotal are border formatting on the objects, not line objects.
    // The real engine's render shows exactly these four: title boxed (with a drop shadow),
    // two labels with only a bottom rule, subtotal boxed.
    [Test]
    public void RptParser_ObjectBorders_AreReadFromTheBorderRecord()
    {
        Assume.That(File.Exists(BorderedReportFile), Is.True,
            "Corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(BorderedReportFile);
        Assert.That(result.Success, Is.True);

        var all = result.Report!.Sections.SelectMany(s => s.Objects).ToList();

        var boxed = all.Where(o => o.Format is
            { BorderLeft: not 0, BorderRight: not 0, BorderTop: not 0, BorderBottom: not 0 }).ToList();
        Assert.That(boxed, Has.Count.EqualTo(2), "the title and the subtotal are boxed");
        Assert.That(boxed.Count(o => o.Format!.DropShadow), Is.EqualTo(1),
            "and only the title carries the drop shadow");

        var underlined = all.Where(o => o.Format is
            { BorderLeft: 0, BorderRight: 0, BorderTop: 0, BorderBottom: not 0 }).ToList();
        Assert.That(underlined, Has.Count.EqualTo(2),
            "the two column labels have only the rule beneath them");
        Assert.That(underlined, Has.All.Matches<Majorsilence.Crystal.Model.Objects.ReportObject>(
            o => o is Majorsilence.Crystal.Model.Objects.TextObject));
    }

    // ---------------------------------------------------------------------------
    // Font style flags
    // ---------------------------------------------------------------------------

    private static readonly string UnderlinedHeadingsFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Country-Region-Sort.rpt",
            AppContext.BaseDirectory);

    private static readonly string ItalicTitleFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__SalesByCustomer-Grouped.rpt",
            AppContext.BaseDirectory);

    // The font record's style field was read as 0x02 = italic and 0x04 = underline. Neither
    // bit is set anywhere in either corpus, so both attributes were dead and no report ever
    // emitted an italic or an underline. The bits the files actually use are 0x1 and
    // 0x10000; this report's four column headings are underlined in the real engine's
    // output and are exactly the four objects carrying the first.
    [Test]
    public void RptParser_UnderlinedColumnHeadings_AreParsedAsUnderlined()
    {
        Assume.That(File.Exists(UnderlinedHeadingsFile), Is.True,
            "Corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(UnderlinedHeadingsFile);
        Assert.That(result.Success, Is.True);

        var underlined = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .Where(o => o.Format?.Underline == true)
            .ToList();

        Assert.That(underlined, Has.Count.EqualTo(4),
            "the four column headings, and nothing else, are underlined");
        Assert.That(result.Report.Sections.SelectMany(s => s.Objects).Any(o => o.Format?.Italic == true),
            Is.False, "and none of them is italic");
    }

    [Test]
    public void RptParser_ItalicTitle_IsParsedAsItalic()
    {
        Assume.That(File.Exists(ItalicTitleFile), Is.True,
            "Corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(ItalicTitleFile);
        Assert.That(result.Success, Is.True);

        var italics = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .Where(o => o.Format?.Italic == true)
            .ToList();

        Assert.That(italics, Has.Count.EqualTo(1), "this report's one italic object is its title");
        // Its rules are drawn objects rather than an underlined font, so nothing here is
        // underlined - which is what separates the two bits rather than conflating them.
        Assert.That(result.Report.Sections.SelectMany(s => s.Objects).Any(o => o.Format?.Underline == true),
            Is.False);
    }

    // ---------------------------------------------------------------------------
    // Parameter field tests
    // ---------------------------------------------------------------------------

    private static readonly string LanguagePickListFile =
        Path.GetFullPath("../../../../rpt-corpus/boyum__SolutionKnowledgeBase_HANA.rpt",
            AppContext.BaseDirectory);

    // Each parameter's type as the Crystal runtime gives it: Number, Currency, Date, DateTime
    // and String, read from the type code its declaration stores.
    [TestCase("rpt-corpus/boyum__SolutionKnowledgeBase_HANA.rpt", "$[CURRENT_LANGUAGE]", "Float64")]
    [TestCase("rpt-corpus/benbrahim777__Orders5-150.rpt", "Order_Amt_Range", "Float64")]
    [TestCase("rpt-corpus-external/meridian_sales__01_customer_statement.rpt", "StatementDate", "DateTime")]
    [TestCase("rpt-corpus-external/meridian_freight__11_monthly_volume_trend.rpt", "DateRange", "DateTime")]
    [TestCase("rpt-corpus-external/meridian_freight__11_monthly_volume_trend.rpt", "Mode", "String")]
    public void ADeclaredParameter_HasItsOwnType(string file, string name, string type)
    {
        string path = Path.GetFullPath("../../../../" + file, AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, file + " not found");

        var parameter = RptParser.Parse(path).Report!.Fields.OfType<ParameterField>().Single(p => p.Name == name);

        Assert.That(parameter.DataType, Is.EqualTo(type));
    }

    // Currency against Number, as the Crystal runtime gives each: both are Float64 to the engine.
    [TestCase("rpt-corpus/benbrahim777__Orders5-150.rpt", "Order_Amt_Range", true)]
    [TestCase("rpt-corpus/boyum__SolutionKnowledgeBase_HANA.rpt", "$[CURRENT_LANGUAGE]", false)]
    public void ACurrencyParameter_IsKnownFromANumberOne(string file, string name, bool currency)
    {
        string path = Path.GetFullPath("../../../../" + file, AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, file + " not found");

        var parameter = RptParser.Parse(path).Report!.Fields.OfType<ParameterField>().Single(p => p.Name == name);

        Assert.That(parameter.Currency, Is.EqualTo(currency));
    }

    private static readonly string AccountBalanceFile =
        Path.GetFullPath("../../../../rpt-corpus/boyum__AccountBalance_HANA.rpt",
            AppContext.BaseDirectory);

    private static readonly string PaymentsFile =
        Path.GetFullPath("../../../../rpt-corpus/boyum__Payments.rpt",
            AppContext.BaseDirectory);

    private static readonly string Orders5150File =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Orders5-150.rpt",
            AppContext.BaseDirectory);

    private static readonly string JournalEntryFile =
        Path.GetFullPath("../../../../rpt-corpus/boyum__JournalEntry.rpt",
            AppContext.BaseDirectory);

    // Crystal's Format Editor formulas ("Display String", a font size, a page break)
    // arrive through the same record tag as user formulas but are not fields - they
    // format an object rather than producing a row value, and a report carries one copy
    // per formatted object. Emitted as DataSet fields they collide, and the engine drops
    // all but the first, which is silent data loss rather than a cosmetic problem.
    [Test]
    public void RptParser_ObjectFormatHooks_AreNotFields()
    {
        Assume.That(File.Exists(JournalEntryFile), Is.True,
            "boyum JournalEntry corpus file not found - run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(JournalEntryFile);
        Assert.That(result.Success, Is.True);

        var formulaNames = result.Report!.Fields.OfType<FormulaField>()
            .Select(f => f.Name).ToList();

        Assert.That(formulaNames, Does.Not.Contain("Display_String"),
            "a format hook must not be surfaced as a formula field");
        // The file really does carry the hook, so the assertion above is not vacuous:
        // it appears more than once, which is only possible for a per-object formula
        // since Crystal requires user formula names to be unique within a report.
        Assert.That(result.Report.Fields.OfType<FormulaField>().Count(), Is.GreaterThan(0),
            "the report should still expose its genuine user formulas");
    }

    // The field dictionary stores a column's type in the Crystal runtime's own numbering, where
    // 2 is a 16-bit integer and 4 a 32-bit one. The runtime reports each of these columns as
    // the integer named here; code 4 was read as a 32-bit float.
    [TestCase("benbrahim777__InventoryStatus.rpt", "Units in Stock", "Int32")]
    [TestCase("benbrahim777__InventoryStatus.rpt", "Reorder Level", "Int32")]
    [TestCase("benbrahim777__CustomerList.rpt", "Customer ID", "Int32")]
    [TestCase("boyum__B1Budget_M.rpt", "SalesEmployeeCode", "Int32")]
    [TestCase("boyum__B1Budget_M.rpt", "BudgetYear", "Int16")]
    public void ADatabaseFieldsType_IsTheOneTheRuntimeReports(string file, string column, string type)
    {
        string path = Path.Combine(CorpusDir, file);
        Assume.That(File.Exists(path), Is.True, $"{file} not found — run scripts/download-test-rpts.sh");

        var field = RptParser.Parse(path).Report!.Fields.OfType<DatabaseField>()
            .FirstOrDefault(f => f.ColumnName == column);
        Assert.That(field?.DataType, Is.EqualTo(type));
    }

    [Test]
    public void RptParser_ParameterField_LargePickList_ParsedCorrectly()
    {
        Assume.That(File.Exists(LanguagePickListFile), Is.True,
            "Boyum SolutionKnowledgeBase_HANA corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(LanguagePickListFile);
        Assert.That(result.Success, Is.True);

        var lang = result.Report!.Fields.OfType<ParameterField>()
            .FirstOrDefault(p => p.Name == "$[CURRENT_LANGUAGE]");
        Assert.That(lang, Is.Not.Null, "Expected $[CURRENT_LANGUAGE] parameter");
        Assert.That(lang!.DataType, Is.EqualTo("Float64"), "Crystal declares it a Number: 3 is English");
        Assert.That(lang.PromptText, Is.EqualTo("Enter Language"));
        Assert.That(lang.PickListValues.Count, Is.GreaterThanOrEqualTo(10),
            "Language pick-list should have at least 10 entries");
        Assert.That(lang.PickListValues.Select(p => p.Value), Does.Contain("English"),
            "Pick-list should include 'English'");
        Assert.That(lang.PickListValues.Select(p => p.Label), Does.Contain("English"),
            "Pick-list label should include 'English'");
    }

    [Test]
    public void RptParser_ParameterField_AgeByPickList_ThreeCorrectValues()
    {
        Assume.That(File.Exists(AccountBalanceFile), Is.True,
            "Boyum AccountBalance_HANA corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(AccountBalanceFile);
        Assert.That(result.Success, Is.True);

        var ageBy = result.Report!.Fields.OfType<ParameterField>()
            .FirstOrDefault(p => p.Name == "$[BOY_AB_AGE_BY]");
        Assert.That(ageBy, Is.Not.Null, "Expected $[BOY_AB_AGE_BY] parameter");
        Assert.That(ageBy!.DataType, Is.EqualTo("String"));
        Assert.That(ageBy.PickListValues.Count, Is.EqualTo(3),
            "AgeBy should have exactly 3 pick-list values");

        var values = ageBy.PickListValues.Select(p => p.Value).ToList();
        Assert.That(values, Does.Contain("Document Date"));
        Assert.That(values, Does.Contain("Due Date"));
        Assert.That(values, Does.Contain("Posting Date"));
    }

    [Test]
    public void RptParser_ParameterField_IncludeRT_YesNoPickList()
    {
        Assume.That(File.Exists(AccountBalanceFile), Is.True,
            "Boyum AccountBalance_HANA corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(AccountBalanceFile);
        Assert.That(result.Success, Is.True);

        var includeRt = result.Report!.Fields.OfType<ParameterField>()
            .FirstOrDefault(p => p.Name == "$[BOY_AB_INCLUDE_RT]");
        Assert.That(includeRt, Is.Not.Null, "Expected $[BOY_AB_INCLUDE_RT] parameter");
        Assert.That(includeRt!.PickListValues.Count, Is.EqualTo(2));
        var values = includeRt.PickListValues.Select(p => p.Value).ToList();
        Assert.That(values, Does.Contain("No"));
        Assert.That(values, Does.Contain("Yes"));
    }

    [Test]
    public void RptParser_ParameterField_ObjectIdPickList_NoParamNameLeak()
    {
        Assume.That(File.Exists(PaymentsFile), Is.True,
            "Boyum Payments corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(PaymentsFile);
        Assert.That(result.Success, Is.True);

        var objId = result.Report!.Fields.OfType<ParameterField>()
            .FirstOrDefault(p => p.Name == "ObjectId@");
        Assert.That(objId, Is.Not.Null, "Expected ObjectId@ parameter");
        Assert.That(objId!.PickListValues.Count, Is.EqualTo(2));

        var values = objId.PickListValues.Select(p => p.Value).ToList();
        Assert.That(values, Does.Contain("Incoming Payment"));
        Assert.That(values, Does.Contain("Outgoing Payment"));
        Assert.That(values, Does.Not.Contain("ObjectId"),
            "Bare parameter name should not leak into pick-list");
    }

    [Test]
    public void RptParser_ParameterField_RangeParameter_NoFalsePickList()
    {
        Assume.That(File.Exists(Orders5150File), Is.True,
            "benbrahim777 Orders5-150 corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(Orders5150File);
        Assert.That(result.Success, Is.True);

        var rangeParam = result.Report!.Fields.OfType<ParameterField>()
            .FirstOrDefault(p => p.Name == "Order_Amt_Range");
        Assert.That(rangeParam, Is.Not.Null, "Expected Order_Amt_Range parameter");
        Assert.That(rangeParam!.DataType, Is.EqualTo("Float64"));
        Assert.That(rangeParam.PickListValues.Count, Is.EqualTo(0),
            "Range parameters must not produce a false pick-list from field references");
    }

    // ---------------------------------------------------------------------------
    // Image object tests
    // ---------------------------------------------------------------------------

    private static readonly string CustomerListFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__CustomerList.rpt",
            AppContext.BaseDirectory);

    [Test]
    public void RptParser_EmbeddedPicture_ResolvedFromOleEmbeddingStorage()
    {
        Assume.That(File.Exists(CustomerListFile), Is.True,
            "CustomerList corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(CustomerListFile);
        Assert.That(result.Success, Is.True);

        // tag-175 picture object whose tag-189 record points at "Embedding 1"
        var img = result.Report!.Sections.SelectMany(s => s.Objects)
            .OfType<ImageObject>()
            .FirstOrDefault(i => i.Source == ImageSourceKind.Embedded);
        Assert.That(img, Is.Not.Null, "Expected an embedded ImageObject");
        Assert.That(img!.EmbeddingIndex, Is.EqualTo(1));
        Assert.That(img.ImageData, Is.Not.Null, "Image bytes should resolve from Embedding 1/CONTENTS");
        Assert.That(img.MimeType, Is.EqualTo("image/bmp"));
        Assert.That(img.ImageData!.Length, Is.GreaterThan(1000));
    }

    // An object whose Suppress box is ticked: the runtime reports Top5USA-abs's group sum
    // suppressed, and the object beside it not.
    [Test]
    public void RptParser_ASuppressedObject_IsSuppressed()
    {
        var objects = ParseCorpus("benbrahim777__Top5USA-abs").Sections.SelectMany(s => s.Objects).ToList();

        Assert.That(objects.Single(o => o.Name == "SumofOrderAmount1").SuppressOverride, Is.True);
        Assert.That(objects.Count(o => o.SuppressOverride == true), Is.EqualTo(1));
    }

    // An object's own Suppress formula, which the runtime reports as its conditional Suppress
    // formula, decides whether it prints whatever the box says, so the box is left aside.
    [TestCase("boyum__JournalEntry", "LineDebit1", "currentfieldvalue = 0")]
    [TestCase("boyum__ServiceContract", "TitleContactPerson1", "{@ContactPerson}=''")]
    public void RptParser_AnObjectsSuppressFormula_IsRead(string stem, string objectName, string formula)
    {
        var obj = ParseCorpus(stem).Sections.SelectMany(s => s.Objects).Single(o => o.Name == objectName);

        Assert.Multiple(() =>
        {
            Assert.That(obj.SuppressFormula?.Trim(), Is.EqualTo(formula));
            Assert.That(obj.SuppressOverride, Is.Null);
        });
    }

    // A suppress formula that was commented out decides nothing, and the box does. The
    // runtime reports AccountBalance's credit title with "//SUM({@Line_Credit}) =0" as its
    // formula and the box clear, and it prints.
    [Test]
    public void RptParser_ACommentedOutSuppressFormula_LeavesTheBoxToDecide()
    {
        var obj = ParseCorpus("boyum__AccountBalance").Sections.SelectMany(s => s.Objects)
            .Single(o => o.Name == "LineCreditTitle1");

        Assert.Multiple(() =>
        {
            Assert.That(obj.SuppressFormula, Is.Null);
            Assert.That(obj.SuppressOverride, Is.Null);
        });
    }

    [TestCase("//{?Hide} = true", ExpectedResult = true)]
    [TestCase("// one\r\n\r\n   // two\r\n", ExpectedResult = true)]
    [TestCase("  ", ExpectedResult = true)]
    [TestCase("// why\r\n{?Hide} = true", ExpectedResult = false)]
    [TestCase("{T.Name} = \"//\"", ExpectedResult = false)]
    public bool RptParser_IsCommentsOnly(string formula) => RptParser.IsCommentsOnly(formula);

    // A paragraph's line spacing: the typography probe's single, one-and-a-half and double.
    [TestCase("Txt1", 1.0)]
    [TestCase("Txt2", 1.5)]
    [TestCase("Txt3", 2.0)]
    public void RptParser_AParagraphsLineSpacing_IsRead(string objectName, double spacing)
    {
        string path = Path.GetFullPath("../../../../rpt-corpus-external/typography__paragraph_typography.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "Corpus file not found - run scripts/download-test-rpts.sh");
        var text = RptParser.Parse(path).Report!.Sections.SelectMany(s => s.Objects).OfType<TextObject>()
            .Single(t => t.Name == objectName);

        Assert.That(text.Format.LineSpacing, Is.EqualTo(spacing));
    }

    // An empty text object is empty. It came out as its own name, and printed it.
    [Test]
    public void RptParser_AnEmptyTextObject_HasNoText()
    {
        var text7 = ParseCorpus("souvikduttachoudhury__CustomFunctions").Sections
            .SelectMany(s => s.Objects).OfType<TextObject>().Single(t => t.Name == "Text7");

        Assert.That(text7.Text, Is.Empty);
    }

    // A time format's record: the clock, where AM/PM goes, the hour, minute and second, then
    // the AM, PM and separators. The first is a work order's "04:00PM", read against the
    // runtime's TimeFormat for that field.
    [TestCase(new byte[] { 0, 1, 0, 0, 2 }, "AM", "PM", "hh':'mmtt")]
    [TestCase(new byte[] { 0, 1, 1, 0, 0 }, " AM", " PM", "h':'mm':'ss' 'tt")]
    [TestCase(new byte[] { 1, 1, 0, 0, 0 }, "AM", "PM", "HH':'mm':'ss")]
    [TestCase(new byte[] { 0, 1, 1, 0, 2 }, "a.m.", "p.m.", "h':'mmtt")]
    [TestCase(new byte[] { 0, 1, 1, 0, 2 }, " am", " pm", "h':'mmtt")]
    [TestCase(new byte[] { 0, 0, 1, 0, 2 }, "", "", null)]
    public void RptParser_ATimeFormat_IsReadFromItsRecord(byte[] head, string am, string pm, string? expected)
    {
        static byte[] Mutf8(string s)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(s);
            int n = bytes.Length + 1;
            return [(byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n, .. bytes, 0];
        }
        var data = head.Concat(Mutf8(am)).Concat(Mutf8(pm)).Concat(Mutf8(":")).Concat(Mutf8(":")).ToArray();

        Assert.That(RptParser.BuildTimeFormat(new Majorsilence.Crystal.Parser.Chunks.TslvRecord { Tag = 246, Data = data },
            out var designators), Is.EqualTo(expected));
        // Designators other than AM and PM are kept, as stored, for the converter to print.
        Assert.That(designators, Is.EqualTo(expected is null || am.Trim() == "AM" ? null : ((string, string)?)(am, pm)));
    }

    // A Print Time on the machine's formats prints the machine's 12-hour clock with AM or PM
    // straight after it, "3:12:12PM", whatever its record says: the Crystal runtime reports that
    // clock for one whose record asks for 24 hours. Off the machine's formats the record holds.
    [TestCase("Print Time", true, "HH':'mm':'ss", "h':'mm':'sstt")]
    [TestCase("Print Time", false, "HH':'mm':'ss", "HH':'mm':'ss")]
    [TestCase("Modification Time", true, null, "h':'mm':'sstt")]
    [TestCase("Print Date", true, "HH':'mm':'ss", null)]
    public void RptParser_ASpecialTimeOnTheMachinesFormats_PrintsTheMachinesClock(
        string field, bool machine, string? record, string? expected) =>
        Assert.That(RptParser.SpecialTimeFormat(field, machine, record), Is.EqualTo(expected));

    // A parameter is a number where arithmetic reaches it, and not where it is the argument
    // of a function only strings go into: an address joined with ChrW(13) is not a sum.
    [TestCase("trim({?Town}) + ChrW(13) + trim({?Prov})", false, TestName = "UsedNumerically_InsideTrim_IsAString")]
    [TestCase("UpperCase({?Town}) + ChrW(13)", false, TestName = "UsedNumerically_InsideUpperCase_IsAString")]
    [TestCase("({?Town}) + ({?Prov})", true, TestName = "UsedNumerically_ASumInBrackets_IsANumber")]
    [TestCase("{?Town} - 1", true, TestName = "UsedNumerically_Subtracted_IsANumber")]
    [TestCase("{?Town} + \" street\"", false, TestName = "UsedNumerically_BesideAString_IsAString")]
    public void RptParser_UsedNumerically(string formula, bool numeric)
    {
        Assert.That(RptParser.UsedNumericallyIn([formula], System.Text.RegularExpressions.Regex.Escape("{?Town}")), Is.EqualTo(numeric));
    }

    // A summary of a formula names no table, and its function prefix was left on the name:
    // JournalEntry's credit total printed "[Sum of @Line_Credit]".
    [Test]
    public void RptParser_ASummaryOfAFormula_IsASummary()
    {
        var total = ParseCorpus("boyum__JournalEntry").Sections.SelectMany(s => s.Objects)
            .OfType<FieldObject>().Single(f => f.Name == "SumofLineCredit1");

        Assert.Multiple(() =>
        {
            Assert.That(total.FieldName, Is.EqualTo("@Line_Credit"));
            Assert.That(total.SummaryFunction, Is.EqualTo(AggregateFunction.Sum));
        });
    }

    // Each piece of a text object carries its own font. Top5USA's header sets its labels bold
    // and the dates after them plain, in one object; a label in one font has no runs.
    [Test]
    public void RptParser_ATextObjectInSeveralFonts_HasItsRuns()
    {
        var texts = ParseCorpus("benbrahim777__Top5USA").Sections.SelectMany(s => s.Objects).OfType<TextObject>().ToList();
        var header = texts.Single(t => t.Name == "Text2");

        Assert.Multiple(() =>
        {
            Assert.That(header.Runs.Select(r => (r.Text, r.Bold)), Is.EqualTo(new[]
            {
                ("Printed Date:  ", true), ("{Print Date}\t\t", false),
                ("Last modified:  ", true), ("{Modification Date}", false),
            }));
            Assert.That(string.Concat(header.Runs.Select(r => r.Text)), Is.EqualTo(header.Text));
            Assert.That(texts.Where(t => t.Name != "Text2" && !t.Text.Contains('{')).Select(t => t.Runs.Count), Is.All.Zero);
        });
    }

    // Storages count from 0. ConsolidatedBalanceSheet's logo, in its first report header at
    // 7500 twips, is "Embedding 0", and was dropped as if it pointed nowhere.
    [Test]
    public void RptParser_PictureInEmbeddingZero_IsKept()
    {
        var logo = ParseCorpus("souvikduttachoudhury__ConsolidatedBalanceSheet").Sections
            .Where(s => s.Type == SectionType.ReportHeader)
            .SelectMany(s => s.Objects).OfType<ImageObject>().Single();

        Assert.Multiple(() =>
        {
            Assert.That(logo.EmbeddingIndex, Is.EqualTo(0));
            Assert.That(logo.Bounds.Left, Is.EqualTo(7500));
            Assert.That(logo.ImageData, Is.Not.Null.And.Not.Empty);
        });
    }

    // ---------------------------------------------------------------------------
    // Page setup tests
    // ---------------------------------------------------------------------------

    // Page size was assumed to be US Letter portrait for every report. It is recorded,
    // as width then height in twips with orientation already applied, so a landscape
    // report stores the wider value first and needs no separate flag.
    //
    // CustomerList is landscape Letter, which the real engine confirms: it renders the
    // report into a 792x612pt page.
    [Test]
    public void RptParser_PageSetup_ReadsALandscapePage()
    {
        Assume.That(File.Exists(CustomerListFile), Is.True,
            "CustomerList corpus file not found — run scripts/download-test-rpts.sh");

        var page = RptParser.Parse(CustomerListFile).Report!.Page;

        Assert.That(page.WidthTwips, Is.EqualTo(15840), "11in");
        Assert.That(page.HeightTwips, Is.EqualTo(12240), "8.5in");
        Assert.That(page.Orientation, Is.EqualTo(PageOrientation.Landscape));
    }

    // The same record on a portrait report, so the test above cannot pass by hardcoding
    // landscape the way the parser previously hardcoded portrait.
    [Test]
    public void RptParser_PageSetup_ReadsAPortraitPage()
    {
        Assume.That(File.Exists(GroupedSalesFile), Is.True,
            "SalesByCustomer-Grouped corpus file not found — run scripts/download-test-rpts.sh");

        var page = RptParser.Parse(GroupedSalesFile).Report!.Page;

        Assert.That(page.WidthTwips, Is.EqualTo(12240), "8.5in");
        Assert.That(page.HeightTwips, Is.EqualTo(15840), "11in");
        Assert.That(page.Orientation, Is.EqualTo(PageOrientation.Portrait));
    }

    // The margin default, pinned because it is a measured choice rather than a
    // convention: the page-setup record's margin block is identical in every corpus
    // file, a "use the printer's defaults" sentinel, and a sixth of an inch is the inset
    // the real engine renders these reports into. Half an inch was assumed before, and it
    // narrowed the body until content Crystal fits on the page no longer fitted on ours.
    [Test]
    public void RptParser_PageMargins_AreASixthOfAnInch()
    {
        Assume.That(File.Exists(CustomerListFile), Is.True,
            "CustomerList corpus file not found — run scripts/download-test-rpts.sh");

        var page = RptParser.Parse(CustomerListFile).Report!.Page;

        Assert.That(page.LeftMarginTwips, Is.EqualTo(240));
        Assert.That(page.RightMarginTwips, Is.EqualTo(240));
        Assert.That(page.TopMarginTwips, Is.EqualTo(240));
        Assert.That(page.BottomMarginTwips, Is.EqualTo(240));

        // The report's own columns reach 15000 twips; a body narrower than that clips it.
        Assert.That(page.WidthTwips - page.LeftMarginTwips - page.RightMarginTwips,
            Is.GreaterThanOrEqualTo(15000),
            "the body must be wide enough for the columns the report places in it");
    }

    // Neither Letter nor portrait: A4, to a twip. Page size is read rather than
    // recognised, so a size that is not in any table of paper names still comes through -
    // the corpus includes label stock an inch square.
    [Test]
    public void RptParser_PageSetup_ReadsAnA4Page()
    {
        string a4 = Path.GetFullPath("../../../../rpt-corpus/boyum__ServiceCall.rpt",
            AppContext.BaseDirectory);
        Assume.That(File.Exists(a4), Is.True,
            "ServiceCall corpus file not found — run scripts/download-test-rpts.sh");

        var page = RptParser.Parse(a4).Report!.Page;

        // 210mm x 297mm is 11906 x 16838 twips; the file rounds to 11899 x 16841.
        Assert.That(page.WidthTwips, Is.EqualTo(11899));
        Assert.That(page.HeightTwips, Is.EqualTo(16841));
        Assert.That(page.Orientation, Is.EqualTo(PageOrientation.Portrait));
    }

    // ---------------------------------------------------------------------------
    // Object placement tests
    // ---------------------------------------------------------------------------

    // Position is not in the object's own size record - both of that record's spare
    // slots are zero for every object in every corpus file - but in the tag-190 that
    // follows the object wrapper.
    //
    // The expected lefts are the ones the real Crystal engine renders this report at.
    // Its PDF puts the six page-header column labels at 84, 222, 348, 474 and 612
    // points from the page edge, over a body inset 12 points from it, and the first
    // column's underline ends exactly at the right edge of a 1123-twip object starting
    // at 120 - a right-aligned numeric column, which is what it is.
    [Test]
    public void RptParser_ObjectPlacement_MatchesTheRenderedColumnPositions()
    {
        Assume.That(File.Exists(CustomerListFile), Is.True,
            "CustomerList corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(CustomerListFile);
        Assert.That(result.Success, Is.True);

        int[] expectedLefts = [120, 1440, 4200, 6720, 9240, 12000];

        var header = result.Report!.Sections.First(s => s.Type == SectionType.PageHeader);
        Assert.That(header.Objects.Select(o => o.Bounds.Left), Is.EqualTo(expectedLefts));
        Assert.That(header.Objects.Select(o => o.Bounds.Top), Is.EqualTo(Enumerable.Repeat(495, 6)),
            "the column labels sit on one line, below the header's own title row");

        // The detail fields sit under their labels, at the top of their own band.
        var detail = result.Report.Sections.First(s => s.Type == SectionType.Details);
        Assert.That(detail.Objects.Select(o => o.Bounds.Left), Is.EqualTo(expectedLefts));
        Assert.That(detail.Objects.Select(o => o.Bounds.Top), Is.EqualTo(Enumerable.Repeat(0, 6)));
    }

    private static readonly string CustomFunctionsFile =
        Path.GetFullPath("../../../../rpt-corpus/souvikduttachoudhury__CustomFunctions.rpt",
            AppContext.BaseDirectory);

    // Crystal records a date field's order and separator, and this report asks for
    // month-day-year with slashes: it renders 05/26/2001 where an unformatted render gives
    // 2001-05-26. The separator is quoted because .NET reads a bare "/" as "this machine's
    // date separator", which is not what the file means.
    [Test]
    public void RptParser_DateField_TakesTheOrderAndSeparatorTheFileRecords()
    {
        Assume.That(File.Exists(GroupedSalesFile), Is.True,
            "SalesByCustomer-Grouped corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(GroupedSalesFile);
        Assert.That(result.Success, Is.True);

        var fields = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .ToList();

        var date = fields.First(f => f.FieldName == "Order Date");
        Assert.That(date.Format?.FormatString, Is.EqualTo("MM'/'dd'/'yyyy"));

        // The same record sits on every field object, holding whatever that object was
        // last defaulted to, so it must not reach a field that is not a date. This field
        // gets the *numeric* record's format instead, which is the point: the two must not
        // be confused for one another.
        var amount = fields.First(f => f.FieldName == "Order Amount");
        Assert.That(amount.Format?.FormatString, Is.EqualTo("\"$\"#,##0.00"),
            "a number takes its own format, never the date-format record every object carries");
    }

    // These two columns are on the machine's own formats, which the common-format record
    // says and the date-format record cannot: the date record holds a complete and plausible
    // day-month-year with slashes, and the field still renders 2000-12-09 - this machine's
    // short date. Reading the date record here would emit dd/MM/yyyy and be wrong on every
    // row. Both are dates without a time of day, so they get .NET's "d", the machine's own
    // short date, which is what Crystal prints; with no format at all the engine printed
    // the date followed by a midnight.
    [Test]
    public void RptParser_DateFieldDeferringToTheMachine_GetsTheMachinesShortDate()
    {
        Assume.That(File.Exists(CustomFunctionsFile), Is.True,
            "CustomFunctions corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(CustomFunctionsFile);
        Assert.That(result.Success, Is.True);

        var dates = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .Where(f => f.FieldName is "ORDER_DATE" or "REQUIRED_DATE")
            .ToList();

        Assert.That(dates, Is.Not.Empty, "the report's two date columns must be found");
        Assert.That(dates.Select(d => d.Format?.FormatString), Is.All.EqualTo("d"),
            "these render with the machine's own short date, so no pattern of the record's may be written");
    }

    private static readonly string StatementOfAccountFile =
        Path.GetFullPath("../../../../rpt-corpus/souvikduttachoudhury__StatementOfAccount.rpt",
            AppContext.BaseDirectory);

    // The other two orders, from the corpus rather than from constructed bytes. This report
    // asks for year-month-day with a two-digit month and a one-digit day, and the real engine
    // renders it 2002/04/3 — the same row that SalesByCustomer-Grouped renders 04/24/2001
    // from a month-day-year record.
    [Test]
    public void RptParser_DateFieldInYearMonthDayOrder_KeepsEachComponentsOwnWidth()
    {
        Assume.That(File.Exists(StatementOfAccountFile), Is.True,
            "StatementOfAccount corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(StatementOfAccountFile);
        Assert.That(result.Success, Is.True);

        var date = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.FieldObject>()
            .First(f => f.FieldName == "ORDER_DATE");

        Assert.That(date.Format?.FormatString, Is.EqualTo("yyyy'/'MM'/'d"));
    }

    /// <summary>
    /// A tag-242 date-format payload: the four component bytes, four day-of-week bytes that
    /// are not read, then the prefix, the two separators, the suffix and a fifth string, each
    /// a Crystal MUTF-8 string (int32 length including the terminator, bytes, terminator).
    /// </summary>
    private static Majorsilence.Crystal.Parser.Chunks.TslvRecord DateRecord(
        byte order, byte year, byte month, byte day,
        string first = "/", string second = "/", string prefix = "", string suffix = "",
        byte dayOfWeek = 2, string dayOfWeekSeparator = "", byte dayOfWeekPosition = 0)
    {
        var bytes = new List<byte> { order, year, month, day, dayOfWeek, 2, 2, 1 };
        foreach (string s in new[] { prefix, first, second, suffix, dayOfWeekSeparator })
        {
            int n = s.Length + 1;
            bytes.AddRange([(byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n]);
            bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(s));
            bytes.Add(0);
        }
        bytes.AddRange([dayOfWeekPosition, 0]);
        return new Majorsilence.Crystal.Parser.Chunks.TslvRecord { Tag = 242, Data = [.. bytes] };
    }

    // Each case is one setting of one component byte, and each expected format is what the
    // real engine rendered for exactly those bytes. The month, day and year cases come from
    // walking that byte through every value it takes on one report and reading the export
    // back each time, holding the other two fixed; the order cases come from reports.
    //
    //   order  year  month  day    rendered           what it fixes
    //     0      1     0     0     2002/4/3           month 0 = M
    //     0      1     1     0     2002/04/3          month 1 = MM
    //     0      1     2     0     2002/Apr/3         month 2 = MMM
    //     0      1     3     0     2002/April/3       month 3 = MMMM
    //     0      1     4     0     2002/3             month 4 = no month
    //     0      1     1     1     2002/04/03         day 1 = dd
    //     0      1     1     2     2002/04            day 2 = no day
    //     0      0     1     0     02/04/3            year 0 = yy
    //     0      2     1     0     04/3               year 2 = no year
    //     1      1     2     1     17-Sep-2026        order 1 = day-month-year
    //     2      1     1     1     04/24/2001         order 2 = month-day-year
    [TestCase(0, 1, 0, 0, "/", "/", ExpectedResult = "yyyy'/'M'/'d")]
    [TestCase(0, 1, 1, 0, "/", "/", ExpectedResult = "yyyy'/'MM'/'d")]
    [TestCase(0, 1, 2, 0, "/", "/", ExpectedResult = "yyyy'/'MMM'/'d")]
    [TestCase(0, 1, 3, 0, "/", "/", ExpectedResult = "yyyy'/'MMMM'/'d")]
    [TestCase(0, 1, 4, 0, "/", "/", ExpectedResult = "yyyy'/'d")]
    [TestCase(0, 1, 1, 1, "/", "/", ExpectedResult = "yyyy'/'MM'/'dd")]
    [TestCase(0, 1, 1, 2, "/", "/", ExpectedResult = "yyyy'/'MM")]
    [TestCase(0, 0, 1, 0, "/", "/", ExpectedResult = "yy'/'MM'/'d")]
    [TestCase(0, 2, 1, 0, "/", "/", ExpectedResult = "MM'/'d")]
    [TestCase(1, 1, 2, 1, "-", "-", ExpectedResult = "dd'-'MMM'-'yyyy")]
    [TestCase(2, 1, 1, 1, "/", "/", ExpectedResult = "MM'/'dd'/'yyyy")]
    public string? RptParser_DateRecord_DecodesEachComponentByte(
        int order, int year, int month, int day, string first, string second) =>
        RptParser.BuildDateFormat(DateRecord((byte)order, (byte)year, (byte)month, (byte)day, first, second));

    // A Date Order formula's constant stands in for the record's own order byte: one record,
    // month-day-year with " " and ", ", read as each of the three orders.
    [TestCase(0, ExpectedResult = "yyyy' 'MMM', 'dd")]
    [TestCase(1, ExpectedResult = "dd' 'MMM', 'yyyy")]
    [TestCase(2, ExpectedResult = "MMM' 'dd', 'yyyy")]
    public string? RptParser_DateRecord_TakesAnOrderInPlaceOfItsOwn(int order) =>
        RptParser.BuildDateFormat(DateRecord(2, 1, 2, 1, " ", ", "), (byte)order);

    // The two separators are positional: the first goes between the first and second
    // components of the order, the second between the second and third. One report proves it
    // twice over, placing two month-day-year fields side by side, one storing three spaces
    // and two and the other a single space for each, and rendering "03   10  2016" and
    // "03 10 2016".
    [Test]
    public void RptParser_DateRecord_PutsEachSeparatorInItsOwnPlace()
    {
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, "   ", "  ")),
            Is.EqualTo("MM'   'dd'  'yyyy"));
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 2, 1, " ", ", ")),
            Is.EqualTo("MMM' 'dd', 'yyyy"));
    }

    // A dropped component takes the separator after it with it, or the one before it when it
    // is the last. Measured by setting each through the Crystal runtime on a report that
    // renders 04/24/2001, with "/" first and "-" second, and reading its export back.
    //
    //   order  dropped  rendered
    //   MDY    day      04/2001       the middle one: "/" stays, "-" goes with it
    //   MDY    month    24-2001       the first one: "/" goes with it
    //   MDY    year     04/24         the last one: "-", before it, goes
    //   YMD    day      2001/04
    //   YMD    year     04-24
    //   DMY    month    24/2001
    [TestCase(2, 1, 1, 2, ExpectedResult = "MM'/'yyyy")]
    [TestCase(2, 1, 4, 1, ExpectedResult = "dd'-'yyyy")]
    [TestCase(2, 2, 1, 1, ExpectedResult = "MM'/'dd")]
    [TestCase(0, 1, 1, 2, ExpectedResult = "yyyy'/'MM")]
    [TestCase(0, 2, 1, 1, ExpectedResult = "MM'-'dd")]
    [TestCase(1, 1, 4, 1, ExpectedResult = "dd'/'yyyy")]
    public string? RptParser_DateRecordDroppingAComponent_KeepsTheSeparatorCrystalKeeps(int order, int year, int month, int day) =>
        RptParser.BuildDateFormat(DateRecord((byte)order, (byte)year, (byte)month, (byte)day, "/", "-"));

    // The prefix and suffix are literal text around the date; the day of week sits outside
    // them, before or after, with its own separator. Each expected format renders exactly
    // what the runtime printed for the same setting.
    [Test]
    public void RptParser_DateRecord_PrefixSuffixAndDayOfWeek()
    {
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, prefix: "<")), Is.EqualTo("'<'MM'/'dd'/'yyyy"));
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, suffix: ">")), Is.EqualTo("MM'/'dd'/'yyyy'>'"));
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, dayOfWeek: 0, dayOfWeekSeparator: ", ")),
            Is.EqualTo("ddd', 'MM'/'dd'/'yyyy"), "Tue, 04/24/2001");
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, dayOfWeek: 1, dayOfWeekSeparator: " ", dayOfWeekPosition: 1)),
            Is.EqualTo("MM'/'dd'/'yyyy' 'dddd"), "04/24/2001 Tuesday");
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, prefix: "<", dayOfWeek: 0, dayOfWeekSeparator: ", ")),
            Is.EqualTo("ddd', ''<'MM'/'dd'/'yyyy"), "Tue, <04/24/2001");
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, suffix: ">", dayOfWeek: 1, dayOfWeekSeparator: " ", dayOfWeekPosition: 1)),
            Is.EqualTo("MM'/'dd'/'yyyy'>'' 'dddd"), "04/24/2001> Tuesday");
    }

    // The common-format record's four bytes are two Int16 flags, not one Int32: the first is
    // "suppress if duplicated" and the second is the one that says to ignore the stored
    // formats. Reading all four as a single number makes an object that suppresses duplicates
    // while keeping its own formats look like one that has given them up — 25 objects in the
    // 2,324-file corpus, none of them in the public one, which is why only the larger corpus
    // could catch it.
    [TestCase(0, 0, ExpectedResult = false)]
    [TestCase(0, 1, ExpectedResult = true)]
    [TestCase(1, 0, ExpectedResult = false)]
    [TestCase(1, 1, ExpectedResult = true)]
    public bool RptParser_CommonFormatRecord_ReadsTwoFlagsAndNotOneNumber(int suppressIfDuplicated, int machineFormats) =>
        RptParser.UsesMachineFormats(new Majorsilence.Crystal.Parser.Chunks.TslvRecord
        {
            Tag = 240,
            Data = [0, (byte)suppressIfDuplicated, 0, (byte)machineFormats],
        });

    // The first of the common-format record's two flags is Suppress If Duplicated.
    [TestCase(0, 0, ExpectedResult = false)]
    [TestCase(0, 1, ExpectedResult = false)]
    [TestCase(1, 0, ExpectedResult = true)]
    [TestCase(1, 1, ExpectedResult = true)]
    public bool RptParser_CommonFormatRecord_FirstFlagIsSuppressIfDuplicated(int suppressIfDuplicated, int machineFormats) =>
        RptParser.SuppressIfDuplicated(new Majorsilence.Crystal.Parser.Chunks.TslvRecord
        {
            Tag = 240,
            Data = [0, (byte)suppressIfDuplicated, 0, (byte)machineFormats],
        });

    // A growing field's maximum number of lines is the Int16 at data[13..14] of its string
    // format record: 0 for no limit, and 300 across both bytes. A record too short to hold it
    // has no limit.
    [TestCase(new byte[] { 0, 0 }, ExpectedResult = 0)]
    [TestCase(new byte[] { 0, 5 }, ExpectedResult = 5)]
    [TestCase(new byte[] { 1, 0x2C }, ExpectedResult = 300)]
    public int RptParser_StringFormatRecord_GivesTheMaximumNumberOfLines(byte[] lines)
    {
        var data = new byte[26];
        data[0] = 1;
        data[13] = lines[0];
        data[14] = lines[1];
        data[18] = 1;
        return RptParser.MaxLines(new Majorsilence.Crystal.Parser.Chunks.TslvRecord { Tag = 250, Data = data });
    }

    [Test]
    public void RptParser_ShortStringFormatRecord_HasNoLineLimit() =>
        Assert.That(RptParser.MaxLines(new Majorsilence.Crystal.Parser.Chunks.TslvRecord { Tag = 250, Data = new byte[14] }), Is.EqualTo(0));

    // A field interprets its text as HTML when data[15] of its string format record is 2; 0
    // is standard text. A record too short to hold it is standard text.
    [TestCase(0, 26, ExpectedResult = false)]
    [TestCase(2, 26, ExpectedResult = true)]
    [TestCase(2, 15, ExpectedResult = false)]
    public bool RptParser_StringFormatRecord_SaysWhetherTheTextIsHtml(int interpretation, int length)
    {
        var data = new byte[length];
        data[0] = 1;
        if (length > 15) data[15] = (byte)interpretation;
        return RptParser.InterpretsHtml(new Majorsilence.Crystal.Parser.Chunks.TslvRecord { Tag = 250, Data = data });
    }

    // The on-demand flag of a placed subreport: USAvsFranceOnDemand's is on, and it has no
    // caption formula, so it prints its report's name; the subreports placed in full are off.
    [TestCase("benbrahim777__USAvsFranceOnDemand.rpt", true)]
    [TestCase("benbrahim777__USAvsFrance.rpt", false)]
    [TestCase("benbrahim777__Top5USAwithSub.rpt", false)]
    public void RptParser_Subreport_ReadsItsOnDemandFlag(string file, bool onDemand)
    {
        string path = Path.Combine(CorpusDir, file);
        if (!File.Exists(path)) Assert.Ignore($"{file} not present");
        var subs = RptParser.Parse(path).Report!.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(subs, Is.Not.Empty);
            Assert.That(subs.Select(s => s.OnDemand), Is.All.EqualTo(onDemand));
            Assert.That(subs.Select(s => s.OnDemandCaptionFormula), Is.All.Null);
        });
    }

    // A subreport's links are read from the file: the parameter each one feeds and the
    // parent's field that feeds it. This report links its parameters to subreport parameters
    // of other names, which no naming convention finds.
    [Test]
    public void RptParser_Subreport_ReadsItsLinks()
    {
        string path = Path.Combine(CorpusDir, "boyum__CustomerEquipmentCard.rpt");
        if (!File.Exists(path)) Assert.Ignore("boyum__CustomerEquipmentCard.rpt not present");
        var subs = RptParser.Parse(path).Report!.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
            .ToDictionary(s => s.Name);

        Assert.Multiple(() =>
        {
            Assert.That(subs["Subreport1"].Links, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["ServiceCallSubDocKey@"] = "?DocKey@",
                ["$[SERVICECALL_SUB_CURRENT_LANGUAGE]"] = "?$[CURRENT_LANGUAGE]",
            }));
            Assert.That(subs["Subreport2"].Links, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["ServiceContractSubDocKey@"] = "?DocKey@",
                ["$[SERVICECONTRACT_SUB_CURRENT_LANGUAGE]"] = "?$[CURRENT_LANGUAGE]",
            }));
        });
    }

    // Suppress Blank Subreport is the last Int16 of a placed subreport's record, and off in
    // every subreport of these reports.
    [TestCase("benbrahim777__USAvsFranceOnDemand.rpt")]
    [TestCase("benbrahim777__USAvsFrance.rpt")]
    [TestCase("benbrahim777__Top5USAwithSub.rpt")]
    public void RptParser_Subreport_ReadsSuppressBlankSubreportAsOff(string file)
    {
        string path = Path.Combine(CorpusDir, file);
        if (!File.Exists(path)) Assert.Ignore($"{file} not present");
        var subs = RptParser.Parse(path).Report!.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(subs, Is.Not.Empty);
            Assert.That(subs.Select(s => s.SuppressBlank), Is.All.False);
        });
    }

    // A byte holding a value this does not know is left to the machine rather than
    // half-honoured.
    [Test]
    public void RptParser_DateRecordThisCannotRead_GetsNoFormat()
    {
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 5, 1)), Is.Null, "no such month format");
        Assert.That(RptParser.BuildDateFormat(DateRecord(3, 1, 1, 1)), Is.Null, "no such order");
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, dayOfWeek: 3)), Is.Null, "no such day-of-week type");
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, dayOfWeek: 0, dayOfWeekPosition: 2)), Is.Null, "no such position");
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, first: "'")), Is.Null,
            "an apostrophe is what quotes a separator, so one inside cannot be written");
        Assert.That(RptParser.BuildDateFormat(DateRecord(2, 1, 1, 1, prefix: "it's")), Is.Null);
    }

    // A text object's alignment lives on its paragraph record, not on the object. In this
    // report the object-level record reads "unset" for every one of them, so reading only
    // that record renders the whole page flush left - which is wrong for three of the nine.
    [Test]
    public void RptParser_TextObjectAlignment_ComesFromTheParagraphNotTheObject()
    {
        Assume.That(File.Exists(CustomerListFile), Is.True,
            "CustomerList corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(CustomerListFile);
        Assert.That(result.Success, Is.True);

        var byText = result.Report!.Sections
            .SelectMany(s => s.Objects)
            .OfType<Majorsilence.Crystal.Model.Objects.TextObject>()
            .ToDictionary(o => o.Text, o => o.Format?.HAlign ?? HorizontalAlignment.Left);

        Assert.That(byText["Customer ID"], Is.EqualTo(HorizontalAlignment.Right),
            "the ID column's label is right-aligned over its right-aligned numbers");
        Assert.That(byText["Customer List"], Is.EqualTo(HorizontalAlignment.Center),
            "the report title is centred across the page, not flush left");
        Assert.That(byText["Customer Name"], Is.EqualTo(HorizontalAlignment.Left),
            "the other column labels really are left-aligned");
    }

    // ---------------------------------------------------------------------------
    // Summary field tests
    // ---------------------------------------------------------------------------

    private static readonly string GroupedSalesFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__SalesByCustomer-Grouped.rpt",
            AppContext.BaseDirectory);

    [Test]
    public void RptParser_SummaryFieldObject_ParsesAggregateFunctionFromReferencePrefix()
    {
        Assume.That(File.Exists(GroupedSalesFile), Is.True,
            "SalesByCustomer-Grouped corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(GroupedSalesFile);
        Assert.That(result.Success, Is.True);

        // The group footer places "Sum of Orders.Order Amount"
        var footer = result.Report!.Sections.First(s => s.Type == SectionType.GroupFooter);
        var summary = footer.Objects.OfType<FieldObject>()
            .FirstOrDefault(f => f.SummaryFunction is not null);
        Assert.That(summary, Is.Not.Null, "group footer should contain a summary FieldObject");
        Assert.That(summary!.SummaryFunction, Is.EqualTo(AggregateFunction.Sum));
        Assert.That(summary.FieldName, Is.EqualTo("Order Amount"),
            "the summarized column name should be extracted without the function prefix");

        // Plain detail fields must NOT get a summary function
        var detail = result.Report.Sections.First(s => s.Type == SectionType.Details);
        Assert.That(detail.Objects.OfType<FieldObject>()
            .All(f => f.SummaryFunction is null), Is.True);
    }

    private static readonly string CustomerProfileReportFile =
        Path.GetFullPath("../../../../rpt-corpus/souvikduttachoudhury__CustomerProfileReport.rpt",
            AppContext.BaseDirectory);

    [Test]
    public void RptParser_PercentageSummaryFieldObject_ParsesCompoundPrefix()
    {
        Assume.That(File.Exists(CustomerProfileReportFile), Is.True,
            "CustomerProfileReport corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(CustomerProfileReportFile);
        Assert.That(result.Success, Is.True);

        // The raw reference reads "Percentage of Sum of ORDERS.ORDER_AMOUNT" — a compound
        // prefix wrapping an inner Sum summary. The inner function is discarded; only the
        // outer Percentage and the bare column name should survive.
        var percentageFields = result.Report!.Sections.SelectMany(s => s.Objects)
            .OfType<FieldObject>().Where(f => f.SummaryFunction == AggregateFunction.Percentage).ToList();
        Assert.That(percentageFields, Is.Not.Empty, "expected at least one Percentage summary field");
        Assert.That(percentageFields, Has.All.Matches<FieldObject>(f => f.FieldName == "ORDER_AMOUNT"));

        // The same underlying column also has a plain Sum summary elsewhere — confirming
        // the compound prefix didn't get merged/confused with the inner function.
        var sumFields = result.Report.Sections.SelectMany(s => s.Objects)
            .OfType<FieldObject>().Where(f => f.SummaryFunction == AggregateFunction.Sum && f.FieldName == "ORDER_AMOUNT");
        Assert.That(sumFields, Is.Not.Empty, "expected a plain Sum summary of the same column alongside the Percentage one");
    }

    // ---------------------------------------------------------------------------
    // Section suppress formula tests
    // ---------------------------------------------------------------------------

    private static readonly string UsaVsFranceFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__USAvsFrance.rpt",
            AppContext.BaseDirectory);

    [Test]
    public void RptParser_SectionSuppressFormula_ResolvedFromFormulaHookEntry()
    {
        Assume.That(File.Exists(UsaVsFranceFile), Is.True,
            "USAvsFrance corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(UsaVsFranceFile);
        Assert.That(result.Success, Is.True);

        // Entry 0 of the tag-255 formula hooks references '@Section_Visibility'
        var conditional = result.Report!.Sections
            .FirstOrDefault(s => s.SuppressFormula is not null);
        Assert.That(conditional, Is.Not.Null,
            "a section should carry the suppress formula text resolved by name");
        Assert.That(conditional!.SuppressFormula, Is.Not.Empty);
    }

    // ---------------------------------------------------------------------------
    // Line / Box object tests
    // ---------------------------------------------------------------------------

    private static readonly string DunningFile =
        Path.GetFullPath("../../../../rpt-corpus/boyum__Dunning_HANA.rpt",
            AppContext.BaseDirectory);

    [Test]
    public void RptParser_LineObjects_ParsedWithBounds()
    {
        Assume.That(File.Exists(DunningFile), Is.True,
            "Dunning_HANA corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(DunningFile);
        Assert.That(result.Success, Is.True);

        var lines = result.Report!.Sections.SelectMany(s => s.Objects)
            .OfType<LineObject>().ToList();
        Assert.That(lines, Is.Not.Empty, "Dunning_HANA places line objects");
        Assert.That(lines.All(l => l.Bounds.Width > 0 || l.Bounds.Height > 0), Is.True,
            "zero-extent shape records must be dropped at parse time");
    }

    // ---------------------------------------------------------------------------
    // Cross-tab tests
    // ---------------------------------------------------------------------------

    private static readonly string CrossTabFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Canada-CrossTab.rpt",
            AppContext.BaseDirectory);

    [Test]
    public void RptParser_CrossTab_ParsesAxesAndSummaryCell()
    {
        Assume.That(File.Exists(CrossTabFile), Is.True,
            "Canada-CrossTab corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(CrossTabFile);
        Assert.That(result.Success, Is.True);

        var crossTab = result.Report!.Sections.SelectMany(s => s.Objects)
            .OfType<CrossTabObject>().FirstOrDefault();
        Assert.That(crossTab, Is.Not.Null, "expected a CrossTabObject from the tag-185 wrapper");
        Assert.That(crossTab!.RowGroupFields, Does.Contain("Region"));
        Assert.That(crossTab.ColumnGroupFields, Does.Contain("Product Type Name"));
        Assert.That(crossTab.Cells, Has.Count.EqualTo(1),
            "repeated total-cell references must be deduplicated");
        Assert.That(crossTab.Cells[0].FieldName, Is.EqualTo("Order Amount"));
        Assert.That(crossTab.Cells[0].Function, Is.EqualTo(AggregateFunction.Sum));
    }

    [Test]
    public void RptParser_CrossTabAxisFields_DoNotLeakIntoReportGroups()
    {
        // tag-229 is shared by real report groups ("@Group #N Order") and cross-tab/chart
        // axis definitions ("@Row #N Order" / "@Column #N Order" / "@Detail Value Grid
        // #N Order"). Canada-CrossTab.rpt has no real grouping — its row/column axis
        // fields must not appear as phantom GroupDefinition entries.
        Assume.That(File.Exists(CrossTabFile), Is.True,
            "Canada-CrossTab corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(CrossTabFile);
        Assert.That(result.Success, Is.True);
        Assert.That(result.Report!.Groups, Is.Empty);
    }

    // ---------------------------------------------------------------------------
    // Chart tests
    // ---------------------------------------------------------------------------

    private static readonly string PieChartFile =
        Path.GetFullPath("../../../../rpt-corpus/benbrahim777__Top5USA-piechart.rpt",
            AppContext.BaseDirectory);

    [Test]
    public void RptParser_Chart_ParsesTitleFieldsAndPieType()
    {
        Assume.That(File.Exists(PieChartFile), Is.True,
            "Top5USA-piechart corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(PieChartFile);
        Assert.That(result.Success, Is.True);

        var charts = result.Report!.Sections.SelectMany(s => s.Objects).OfType<ChartObject>().ToList();
        Assert.That(charts, Has.Count.EqualTo(2), "expected the two tag-180 chart objects in this file");
        // One of the two is a pie; the other, in the suppressed report header, is a stacked
        // bar - the runtime's ChartStyle.Type for it is crChartStyleTypeBar. Both were once
        // read as pies from a byte that turned out to mean "a chart over groups".
        Assert.That(charts.Select(c => c.Kind), Is.EquivalentTo(new[] { ChartKind.Column, ChartKind.Pie }));
        Assert.That(charts, Has.All.Matches<ChartObject>(c => c.CategoryFields is ["Customer Name"]));
        Assert.That(charts, Has.All.Matches<ChartObject>(c => c.SeriesField == "Order Amount"));
        Assert.That(charts, Has.All.Matches<ChartObject>(c => c.SeriesFunction == AggregateFunction.Sum));
        Assert.That(charts.Select(c => c.Title), Does.Contain("Top 5 Customers Percentage of Total Orders"),
            "the custom-titled chart's title must be captured verbatim");
    }

    private static readonly string CrossTabChartFile = CrossTabFile;

    [Test]
    public void RptParser_Chart_DrivenByCrossTabUsesDifferentTypeByte()
    {
        Assume.That(File.Exists(CrossTabChartFile), Is.True,
            "Canada-CrossTab corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(CrossTabChartFile);
        Assert.That(result.Success, Is.True);

        var chart = result.Report!.Sections.SelectMany(s => s.Objects).OfType<ChartObject>().FirstOrDefault();
        Assert.That(chart, Is.Not.Null, "expected a ChartObject from the tag-180 wrapper");
        Assert.That(chart!.CategoryFields, Is.EqualTo(new[] { "Product Type Name" }));
        Assert.That(chart.SeriesField, Is.EqualTo("Order Amount"));
        // tag-284 byte[2]=0x02 marks a chart over a cross-tab; its style (a vertical bar
        // chart, which RDL calls Column) is tag-289's first byte.
        Assert.That(chart.Kind, Is.EqualTo(ChartKind.Column));
    }

    // ---------------------------------------------------------------------------
    // WMF rasterization tests
    // ---------------------------------------------------------------------------

    [Test]
    public void WmfRasterizer_RoundTripsGdiMetafileToPng()
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI+ rasterization is Windows-only");

        // Build a small metafile in memory with GDI+ and feed its bytes through
        byte[] wmfBytes;
        using (var referenceBitmap = new System.Drawing.Bitmap(1, 1))
        using (var referenceGraphics = System.Drawing.Graphics.FromImage(referenceBitmap))
        {
            var stream = new MemoryStream();
            nint hdc = referenceGraphics.GetHdc();
            try
            {
                using var metafile = new System.Drawing.Imaging.Metafile(stream, hdc,
                    new System.Drawing.Rectangle(0, 0, 100, 50),
                    System.Drawing.Imaging.MetafileFrameUnit.Pixel);
                using var g = System.Drawing.Graphics.FromImage(metafile);
                g.FillRectangle(System.Drawing.Brushes.Navy, 10, 10, 80, 30);
            }
            finally
            {
                referenceGraphics.ReleaseHdc(hdc);
            }
            wmfBytes = stream.ToArray();
        }

        byte[]? png = WmfRasterizer.TryRasterizeToPng(wmfBytes);

        Assert.That(png, Is.Not.Null, "the metafile should rasterize");
        Assert.That(png![0], Is.EqualTo(0x89));   // PNG magic
        Assert.That(png[1], Is.EqualTo(0x50));
    }

    // A watermark's letters leave its ground clear; a photograph kept as a metafile fills it.
    [TestCase(80, true)]
    [TestCase(100, false)]
    public void WmfRasterizer_TellsWhetherAPictureLeavesItsGroundClear(int paintedWidth, bool clear)
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI+ rasterization is Windows-only");

        var stream = new MemoryStream();
        using (var referenceBitmap = new System.Drawing.Bitmap(1, 1))
        using (var referenceGraphics = System.Drawing.Graphics.FromImage(referenceBitmap))
        {
            nint hdc = referenceGraphics.GetHdc();
            try
            {
                using var metafile = new System.Drawing.Imaging.Metafile(stream, hdc,
                    new System.Drawing.Rectangle(0, 0, 100, 50), System.Drawing.Imaging.MetafileFrameUnit.Pixel);
                using var g = System.Drawing.Graphics.FromImage(metafile);
                // The frame is drawn on, so both pictures have the same bounds.
                g.FillRectangle(System.Drawing.Brushes.Navy, 0, 0, paintedWidth, 50);
                g.FillRectangle(System.Drawing.Brushes.Navy, 0, 49, 100, 1);
            }
            finally
            {
                referenceGraphics.ReleaseHdc(hdc);
            }
        }

        byte[]? png = WmfRasterizer.TryRasterizeToPng(stream.ToArray(), 0, false, out bool clearGround);

        Assert.Multiple(() =>
        {
            Assert.That(png, Is.Not.Null);
            Assert.That(clearGround, Is.EqualTo(clear));
        });
    }

    // A paragraph kept as a picture is far wider than the raster cap: the picture shrinks
    // to it whole, keeping its shape, rather than being cut down across alone.
    [Test]
    public void WmfRasterizer_AWidePicture_KeepsItsShape()
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI+ rasterization is Windows-only");

        byte[] wmfBytes;
        using (var referenceBitmap = new System.Drawing.Bitmap(1, 1))
        using (var referenceGraphics = System.Drawing.Graphics.FromImage(referenceBitmap))
        {
            var stream = new MemoryStream();
            nint hdc = referenceGraphics.GetHdc();
            try
            {
                using var metafile = new System.Drawing.Imaging.Metafile(stream, hdc,
                    new System.Drawing.Rectangle(0, 0, 8000, 1000),
                    System.Drawing.Imaging.MetafileFrameUnit.Pixel);
                using var g = System.Drawing.Graphics.FromImage(metafile);
                g.FillRectangle(System.Drawing.Brushes.Navy, 0, 0, 8000, 1000);
            }
            finally
            {
                referenceGraphics.ReleaseHdc(hdc);
            }
            wmfBytes = stream.ToArray();
        }

        byte[]? png = WmfRasterizer.TryRasterizeToPng(wmfBytes);

        Assert.That(png, Is.Not.Null, "the metafile should rasterize");
        using var image = System.Drawing.Image.FromStream(new MemoryStream(png!));
        Assert.That(image.Width, Is.LessThanOrEqualTo(2000));
        Assert.That((double)image.Width / image.Height, Is.EqualTo(8.0).Within(0.1));
    }

    // A WMF whose records fill the left half of a 100 x 50 window black and whose comment
    // records carry an enhanced-metafile copy that fills the right half red instead.
    private static byte[] WmfWithEnhancedCopy()
    {
        byte[] emf;
        using (var referenceBitmap = new System.Drawing.Bitmap(1, 1))
        using (var referenceGraphics = System.Drawing.Graphics.FromImage(referenceBitmap))
        {
            var stream = new MemoryStream();
            nint hdc = referenceGraphics.GetHdc();
            try
            {
                using var metafile = new System.Drawing.Imaging.Metafile(stream, hdc,
                    new System.Drawing.Rectangle(0, 0, 100, 50),
                    System.Drawing.Imaging.MetafileFrameUnit.Pixel,
                    System.Drawing.Imaging.EmfType.EmfOnly);
                using var g = System.Drawing.Graphics.FromImage(metafile);
                g.FillRectangle(System.Drawing.Brushes.Red, 50, 0, 50, 50);
            }
            finally
            {
                referenceGraphics.ReleaseHdc(hdc);
            }
            emf = stream.ToArray();
        }

        var records = new MemoryStream();
        var w = new BinaryWriter(records);
        void Record(ushort function, params short[] args)
        {
            w.Write((uint)(3 + args.Length));
            w.Write(function);
            foreach (short a in args) w.Write(a);
        }
        // META_ESCAPE MFCOMMENT "WMFC" with the whole copy in one chunk
        w.Write((uint)((6 + 4 + 34 + emf.Length) / 2));
        w.Write((ushort)0x0626);
        w.Write((ushort)15);
        w.Write((ushort)(34 + emf.Length));
        w.Write(0x43464D57u);
        w.Write(1u);
        w.Write(0x00010000u);
        w.Write((ushort)0);
        w.Write(0u);
        w.Write(1u);
        w.Write((uint)emf.Length);
        w.Write(0u);
        w.Write((uint)emf.Length);
        w.Write(emf);
        Record(0x0103, 8);                  // SETMAPMODE anisotropic
        Record(0x020B, 0, 0);               // SETWINDOWORG
        Record(0x020C, 50, 100);            // SETWINDOWEXT 100 x 50
        Record(0x02FC, 0, 0, 0, 0);         // CREATEBRUSHINDIRECT solid black
        Record(0x012D, 0);                  // SELECTOBJECT
        Record(0x041B, 50, 50, 0, 0);       // RECTANGLE (0,0)-(50,50)
        Record(0x0000);                     // end of file
        w.Flush();

        var wmf = new MemoryStream();
        var h = new BinaryWriter(wmf);
        h.Write((ushort)1);
        h.Write((ushort)9);
        h.Write((ushort)0x0300);
        h.Write((uint)((18 + records.Length) / 2));
        h.Write((ushort)1);
        h.Write((uint)((6 + 4 + 34 + emf.Length) / 2));
        h.Write((ushort)0);
        h.Write(records.ToArray());
        h.Flush();
        return wmf.ToArray();
    }

    // An OLE object's presentation prints from its WMF records, as GDI plays them: the copy
    // in their comments is not drawn, and the records' window spans the whole picture.
    [Test]
    public void WmfRasterizer_APresentation_PlaysItsRecordsAcrossItsWindow()
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI rasterization is Windows-only");

        byte[]? png = WmfRasterizer.TryRasterizeToPng(WmfWithEnhancedCopy(), presentation: true);

        Assert.That(png, Is.Not.Null, "the metafile should rasterize");
        using var image = new System.Drawing.Bitmap(new MemoryStream(png!));
        Assert.That(image.Width, Is.EqualTo(2000));
        Assert.That(image.Height, Is.EqualTo(1000));
        Assert.That(image.GetPixel(500, 500).GetBrightness(), Is.LessThan(0.2f), "the records' black half");
        Assert.That(image.GetPixel(970, 500).GetBrightness(), Is.LessThan(0.2f), "reaches the middle");
        Assert.That(image.GetPixel(1030, 500).ToArgb(), Is.EqualTo(System.Drawing.Color.White.ToArgb()));
        Assert.That(image.GetPixel(1500, 500).ToArgb(), Is.EqualTo(System.Drawing.Color.White.ToArgb()),
            "the enhanced copy is not drawn");
    }

    // A picture's own metafile prints from its enhanced-metafile copy where it has one.
    [Test]
    public void WmfRasterizer_APicture_PlaysItsEnhancedCopy()
    {
        Assume.That(OperatingSystem.IsWindows(), Is.True, "GDI rasterization is Windows-only");

        byte[]? png = WmfRasterizer.TryRasterizeToPng(WmfWithEnhancedCopy());

        Assert.That(png, Is.Not.Null, "the metafile should rasterize");
        using var image = new System.Drawing.Bitmap(new MemoryStream(png!));
        var right = image.GetPixel(image.Width * 3 / 4, image.Height / 2);
        var left = image.GetPixel(image.Width / 4, image.Height / 2);
        Assert.That((right.R, right.G, right.B), Is.EqualTo(((byte)255, (byte)0, (byte)0)), "the copy's red half");
        Assert.That(left.ToArgb(), Is.EqualTo(System.Drawing.Color.White.ToArgb()), "the records are not drawn");
    }

    [Test]
    public void WmfRasterizer_FindMetafileOffset_LocatesWmfAndEmfAfterPrefixes()
    {
        // OlePres000-style stream: a small header then the placeable WMF magic
        byte[] wmf = new byte[40];
        wmf[12] = 0xD7; wmf[13] = 0xCD; wmf[14] = 0xC6; wmf[15] = 0x9A;
        Assert.That(WmfRasterizer.FindMetafileOffset(wmf), Is.EqualTo(12));

        // EMF after a 4-byte prefix: EMR_HEADER iType=1 with " EMF" at header offset 40
        byte[] emf = new byte[64];
        emf[4] = 0x01;
        emf[44] = 0x20; emf[45] = 0x45; emf[46] = 0x4D; emf[47] = 0x46;
        Assert.That(WmfRasterizer.FindMetafileOffset(emf), Is.EqualTo(4));

        Assert.That(WmfRasterizer.FindMetafileOffset(new byte[40]), Is.EqualTo(-1),
            "no magic present → -1");
    }

    // ---------------------------------------------------------------------------
    // Subreport tests
    // ---------------------------------------------------------------------------

    [Test]
    public void RptParser_Subreports_ParsedRecursivelyFromSubdocumentStorages()
    {
        Assume.That(File.Exists(PaymentsFile), Is.True,
            "Boyum Payments corpus file not found — run scripts/download-test-rpts.sh");

        var result = RptParser.Parse(PaymentsFile);
        Assert.That(result.Success, Is.True);

        var subs = result.Report!.Sections.SelectMany(s => s.Objects)
            .OfType<SubreportObject>()
            .OrderBy(s => s.SubdocumentIndex)
            .ToList();
        Assert.That(subs, Has.Count.EqualTo(2), "Payments.rpt places two subreports");
        Assert.That(subs[0].SubdocumentIndex, Is.EqualTo(1));
        Assert.That(subs[1].SubdocumentIndex, Is.EqualTo(2));

        foreach (var sub in subs)
        {
            Assert.That(sub.Report, Is.Not.Null,
                $"subreport '{sub.SubreportName}' should parse from 'Subdocument {sub.SubdocumentIndex}/Contents'");
            Assert.That(sub.Report!.Sections, Is.Not.Empty,
                "inner report should contain sections");
        }
    }

    // ---------------------------------------------------------------------------
    // Can Grow - tag-253 (ReportObjectProperties) -> tag-252, data[9]
    // ---------------------------------------------------------------------------

    private static ReportDefinition ParseCorpus(string stem)
    {
        string path = Path.GetFullPath($"../../../../rpt-corpus/{stem}.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True,
            "Corpus file not found - run scripts/download-test-rpts.sh");
        var result = RptParser.Parse(path);
        Assert.That(result.Success, Is.True);
        return result.Report!;
    }

    // Crystal's "Percentage of" for the pct_base probes: the grand total, the outer group
    // (country, of country and city) and the middle one (country, of region, country and
    // city). The runtime's formula forms name the same: PercentOfSum ({amount}, {city}) and
    // PercentOfSum ({amount}, {city}, {country}).
    [TestCase("synthetic__pct_base_grandtotal", null)]
    [TestCase("synthetic__pct_base_outergroup", 0)]
    [TestCase("synthetic__pct_base_innergroup", 1)]
    public void APercentagesBaseGroup_IsRead(string stem, int? baseLevel)
    {
        string path = Path.GetFullPath($"../../../../rpt-corpus-external/{stem}.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, "Corpus file not found - run scripts/download-test-rpts.sh");
        var percentage = RptParser.Parse(path).Report!.Sections.SelectMany(s => s.Objects).OfType<FieldObject>()
            .Single(f => f.SummaryFunction == AggregateFunction.Percentage);

        Assert.That(percentage.PercentageOfGroupLevel, Is.EqualTo(baseLevel));
    }

    [Test]
    public void APercentageOfTheGrandTotal_HasNoBaseGroup()
    {
        var percentage = ParseCorpus("benbrahim777__Top5USA").Sections.SelectMany(s => s.Objects).OfType<FieldObject>()
            .Single(f => f.SummaryFunction == AggregateFunction.Percentage);

        Assert.That(percentage.PercentageOfGroupLevel, Is.Null);
    }

    // Top5-Items-GrossSales' Order Date is placed nowhere and named only in the record
    // selection, "{Orders.Order Date} in DateTime (2001, ...)". Purchases has an Order Date
    // too, so the column alone read the wrong table's, and the range kept no record.
    [Test]
    public void AColumnNamedOnlyInTheRecordSelection_TakesItsTableFromThere()
    {
        var report = ParseCorpus("benbrahim777__Top5-Items-GrossSales");
        var orderDate = report.Fields.OfType<DatabaseField>().Single(f => f.ColumnName == "Order Date");

        Assert.That(orderDate.TableName, Is.EqualTo("Orders"));
    }

    // The free-text columns of the Boyum SAP Business One layouts are the objects an author
    // ticks Can Grow for, and they are the ones carrying the bit. Remarks is left 900 twips
    // tall and Resolution 4500, both far more than one line, which is what a memo field
    // looks like when it is allowed to run on.
    [TestCase("boyum__ServiceCall", "Remarks1")]
    [TestCase("boyum__ServiceCall", "Resolution1")]
    [TestCase("boyum__ServiceContract", "Comments1")]
    [TestCase("boyum__SolutionKnowledgeBase", "Details1")]
    [TestCase("boyum__ProductionOrder", "OrderRemarks1")]
    [TestCase("boyum__Documents", "LineDescription2")]
    public void RptParser_MemoFields_AreMarkedCanGrow(string stem, string objectName)
    {
        var report = ParseCorpus(stem);

        var obj = report.Sections.SelectMany(s => s.Objects)
            .First(o => o.Name == objectName);
        Assert.That(obj.Format.CanGrow, Is.True,
            $"'{objectName}' has the Can Grow bit set in {stem}.rpt");
    }

    // Selectivity within one report, which is what makes it a per-object flag and not
    // something structural: Top5USA's report header holds the "Report Description:" label
    // next to the Report Comments field it labels, and only the field grows.
    [Test]
    public void RptParser_CanGrow_IsSetPerObject_NotPerReport()
    {
        var report = ParseCorpus("benbrahim777__Top5USA");
        var objects = report.Sections.SelectMany(s => s.Objects).ToList();

        var comments = objects.OfType<FieldObject>().First(f => f.Name == "Field4");
        Assert.That(comments.FieldName, Is.EqualTo("Report Comments"),
            "guard: Field4 is the Report Comments special field");
        Assert.That(comments.Format.CanGrow, Is.True,
            "the Report Comments field is set to grow");

        var label = objects.OfType<TextObject>().First(t => t.Name == "Text3");
        Assert.That(label.Text, Does.Contain("Report Description"),
            "guard: Text3 is the static label beside it");
        Assert.That(label.Format.CanGrow, Is.False,
            "the static label beside it is not");

        Assert.That(objects.Count(o => o.Format.CanGrow), Is.EqualTo(3),
            "three of this report's objects carry the bit, not all of them");
    }

    // The default matters more than the flag does. Writing CanGrow for everything throws
    // away the row height taken from the object's own bounds, so a report that sets it
    // nowhere must come out with it set nowhere.
    [TestCase("benbrahim777__Country-Region-Sort")]
    [TestCase("benbrahim777__CustomerList")]
    [TestCase("boyum__SampleReport")]
    public void RptParser_ReportsThatSetNoCanGrow_GetNone(string stem)
    {
        var report = ParseCorpus(stem);

        var grown = report.Sections.SelectMany(s => s.Objects)
            .Where(o => o.Format.CanGrow).Select(o => o.Name).ToList();
        Assert.That(grown, Is.Empty,
            $"{stem}.rpt ticks Can Grow on nothing; got [{string.Join(", ", grown)}]");
    }

    // Across the 88 public reports the bit lands on 96 of 3,090 parsed objects in 49
    // reports. The count is here so that a change in how the record is read shows up as a
    // number rather than as a quiet drift in every report's row heights.
    [Test]
    public void RptParser_CanGrow_IsRareAcrossTheCorpus()
    {
        Assume.That(Directory.Exists(CorpusDir), Is.True,
            "Corpus directory not found - run scripts/download-test-rpts.sh");
        var files = Directory.GetFiles(CorpusDir, "*.rpt");
        Assume.That(files, Is.Not.Empty, "Corpus is empty");
        // The counts below are of the whole public corpus. On part of it they say nothing
        // about the parser, so a short corpus is reported as what it is.
        Assert.That(files, Has.Length.EqualTo(88),
            "the public corpus is incomplete - run scripts/download-test-rpts.sh again");

        int total = 0, grown = 0, reportsWithAny = 0;
        foreach (var file in files)
        {
            var report = RptParser.Parse(file).Report;
            if (report is null) continue;
            var objects = report.Sections.SelectMany(s => s.Objects).ToList();
            total += objects.Count;
            int n = objects.Count(o => o.Format.CanGrow);
            grown += n;
            if (n > 0) reportsWithAny++;
        }

        Assert.Multiple(() =>
        {
            Assert.That(grown, Is.EqualTo(96), "objects with Can Grow set");
            Assert.That(reportsWithAny, Is.EqualTo(49), "reports setting it on at least one object");
            Assert.That(total, Is.EqualTo(3090), "guard: total objects parsed from the corpus");
        });
    }

    // A printer's device font has no outline elsewhere; Windows draws text set in one of the
    // fixed-pitch "Device Font Ncpi" faces in Courier New, and so does Crystal.
    [TestCase("Device Font 10cpi", "Courier New")]
    [TestCase("device font 12cpi", "Courier New")]
    [TestCase("Device Font 16.67cpi", "Courier New")]
    [TestCase("Arial", "Arial")]
    [TestCase("Courier New", "Courier New")]
    [TestCase(null, null)]
    public void ADeviceFont_PrintsInCourierNew(string? name, string? printed)
    {
        Assert.That(RptParser.PrintedFace(name), Is.EqualTo(printed));
    }
}
