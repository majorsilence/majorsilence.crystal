using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// New Page Before and After as Crystal applies them: set on an area as well as on a
/// section, on any section of a group's band, and on a report footer. The area values are
/// the Crystal runtime's own (AreaFormat.EnableNewPageBefore and EnableNewPageAfter).
/// </summary>
[TestFixture]
public class NewPageTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static string Corpus(string name) =>
        Path.GetFullPath($"../../../../rpt-corpus/{name}", AppContext.BaseDirectory);

    private static string External(string name) =>
        Path.GetFullPath($"../../../../rpt-corpus-external/{name}", AppContext.BaseDirectory);

    private static ReportDefinition Report(string path)
    {
        Assume.That(File.Exists(path), Is.True, $"{Path.GetFileName(path)} not found — run scripts/download-test-rpts.sh");
        var result = RptParser.Parse(path);
        Assert.That(result.Success, Is.True);
        return result.Report!;
    }

    private static XElement Grouping(ReportDefinition report) =>
        XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Grouping").First(g => (string?)g.Attribute("Name") == "Group1");

    [Test]
    public void AnAreasNewPageBefore_StartsAPageBeforeItsFirstSection()
    {
        // The customer statement's group header area sets New Page Before; none of its three
        // sections does. Each customer's statement starts a page, and ran on from the last.
        var report = Report(External("meridian_sales__01_customer_statement.rpt"));
        var headers = report.Sections.Where(s => s.Type == SectionType.GroupHeader && s.GroupLevel == 0).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(headers, Has.Count.EqualTo(3));
            Assert.That(headers.Select(s => s.NewPageBefore), Is.EqualTo(new[] { true, false, false }));
            Assert.That((string?)Grouping(report).Element(Rdl + "PageBreakAtEnd"), Is.EqualTo("true"));
        });
    }

    [Test]
    public void AnAreasNewPageAfter_StartsAPageAfterItsLastSection()
    {
        // CustomFunctions' country footer area: New Page After, gated by "not onlastrecord".
        var footers = Report(Corpus("souvikduttachoudhury__CustomFunctions.rpt")).Sections
            .Where(s => s.Type == SectionType.GroupFooter && s.GroupLevel == 0).ToList();

        Assert.That(footers.Select(s => s.NewPageAfter), Is.EqualTo(new[] { false, true }));
    }

    [Test]
    public void AnAreasResetPageNumberAfter_IsOnEachOfItsSections()
    {
        // SalesByCustomer-Grouped's customer header area sets Reset Page Number After; none of
        // its sections does, and no other area.
        var sections = Report(Corpus("benbrahim777__SalesByCustomer-Grouped.rpt")).Sections;
        var headers = sections.Where(s => s.Type == SectionType.GroupHeader && s.GroupLevel == 0).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(headers, Is.Not.Empty);
            Assert.That(headers.Select(s => s.ResetPageNumber), Is.All.True);
            Assert.That(sections.Except(headers).Select(s => s.ResetPageNumber), Is.All.False);
        });
    }

    private static ReportDefinition Statements(Section footer, bool detailColumns) => new()
    {
        Fields = [new DatabaseField { Name = "Account", ColumnName = "Account", TableName = "T", DataType = "String" },
                  new DatabaseField { Name = "Amount", ColumnName = "Amount", TableName = "T", DataType = "Float64" }],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Account", TableName = "T" }],
        Sections =
        [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [
                new FieldObject { Name = "AccountField", FieldName = "T.Account", Bounds = new(0, 0, 2880, 240) }] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = !detailColumns, Objects = [
                new FieldObject { Name = "AmountField", FieldName = "T.Amount", Bounds = new(0, 0, 1440, 240) }] },
            new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, Objects = [
                new TextObject { Name = "Total", Text = "Total", Bounds = new(0, 0, 1440, 240) }] },
            footer,
        ]
    };

    // A statement's footer is several sections; the break is on its last, and is a break
    // between statements however many sections come before it.
    [TestCase(true)]
    [TestCase(false)]
    public void NewPageAfterOnALaterFooterSection_BreaksBetweenGroups(bool detailColumns)
    {
        var footer = new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, NewPageAfter = true,
            Objects = [new TextObject { Name = "Remit", Text = "Please remit", Bounds = new(0, 0, 2880, 240) }] };

        Assert.That((string?)Grouping(Statements(footer, detailColumns)).Element(Rdl + "PageBreakAtEnd"), Is.EqualTo("true"));
    }

    // The footer's rows, each with whether a Rectangle in it breaks the page at its end and
    // what hides it.
    private static List<(string? Text, bool Breaks, string? Hidden)> FooterRows(ReportDefinition report) =>
        XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "TableGroup")
            .First().Element(Rdl + "Footer")!.Descendants(Rdl + "TableRow")
            .Select(r => (
                r.Descendants(Rdl + "Value").Select(v => v.Value).FirstOrDefault(v => v.Length > 0),
                r.Descendants(Rdl + "PageBreakAtEnd").Any(b => b.Value == "true"),
                (string?)r.Descendants(Rdl + "Rectangle").FirstOrDefault(x => x.Element(Rdl + "PageBreakAtEnd") is not null)
                    ?.Element(Rdl + "Visibility")?.Element(Rdl + "Hidden")))
            .ToList();

    // A statement whose footer is a total, a section with a break of its own, and a slip.
    private static ReportDefinition Invoices(Section breaking, bool detailColumns, string? slipBreakAfter = null,
        bool slipBreakBefore = false)
    {
        var report = Statements(new Section
        {
            Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240,
            NewPageAfterFormula = slipBreakAfter, NewPageBefore = slipBreakBefore,
            Objects = [new TextObject { Name = "Remit", Text = "Please remit", Bounds = new(0, 0, 2880, 240) }]
        }, detailColumns);
        report.Sections.Insert(report.Sections.Count - 1, breaking);
        return report;
    }

    private static Section Note(bool newPageAfter = false, string? formula = null, bool suppress = false,
        string? suppressFormula = null) => new()
    {
        Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240,
        NewPageAfter = newPageAfter, NewPageAfterFormula = formula, Suppress = suppress, SuppressFormula = suppressFormula,
        Objects = [new TextObject { Name = "Note", Text = "Thank you", Bounds = new(0, 0, 2880, 240) }]
    };

    // A copy of one of the report's sections, suppressed or with a New Page After formula.
    private static void Replace(ReportDefinition report, Func<Section, bool> which, bool suppress = false,
        string? newPageAfterFormula = null)
    {
        foreach (int i in Enumerable.Range(0, report.Sections.Count).Where(i => which(report.Sections[i])).ToList())
        {
            var s = report.Sections[i];
            report.Sections[i] = new Section { Type = s.Type, GroupLevel = s.GroupLevel, HeightTwips = s.HeightTwips,
                Objects = s.Objects, Suppress = suppress, NewPageAfterFormula = newPageAfterFormula };
        }
    }

    // New Page After on a footer section with another after it breaks between the two: an
    // invoice's remittance slip goes to the next page. Written as the group's break, the slip
    // printed under the invoice and the page broke after it.
    [TestCase(true)]
    [TestCase(false)]
    public void NewPageAfterOnAFooterSectionWithOneAfterIt_BreaksBeforeTheNext(bool detailColumns)
    {
        var report = Invoices(Note(newPageAfter: true), detailColumns);
        var rows = FooterRows(report);
        var grouping = Grouping(report);

        Assert.Multiple(() =>
        {
            Assert.That(rows.Select(r => (r.Text, r.Breaks)), Is.EqualTo(new (string?, bool)[]
                { ("Total", false), ("Thank you", false), (null, true), ("Please remit", false) }));
            Assert.That(rows[2].Hidden, Is.Null);
            Assert.That(grouping.Element(Rdl + "PageBreakAtEnd"), Is.Null);
            Assert.That(grouping.Element(Rdl + "PageBreakAtStart"), Is.Null);
        });
    }

    // A formula of that section's own breaks there where it is true, read on the group's last
    // record. One every footer section shares is the area's, the group's break after them all.
    [Test]
    public void ANewPageAfterFormulaOnAFooterSection_BreaksBeforeTheNextWhereItIsTrue()
    {
        var rows = FooterRows(Invoices(Note(formula: "{T.Amount} > 100"), detailColumns: false));

        Assert.That(rows.Select(r => r.Breaks), Is.EqualTo(new[] { false, false, true, false }));
        Assert.That(rows[2].Hidden, Is.EqualTo("=Not ((Fields!Amount.Value > 100))"));
    }

    [Test]
    public void ANewPageAfterFormulaEveryFooterSectionShares_BreaksOnlyAfterTheGroup()
    {
        var report = Invoices(Note(formula: "{T.Amount} > 100"), detailColumns: false, slipBreakAfter: "{T.Amount} > 100");
        report.Sections.Remove(report.Sections.Single(s => s.Objects.Any(o => o.Name == "Total")));

        Assert.That(FooterRows(report).Select(r => r.Breaks), Is.All.False);
        Assert.That((string?)Grouping(report).Element(Rdl + "PageBreakAtEnd"), Is.EqualTo("true"));
    }

    // New Page Before on a later footer section breaks before it: a list's summary section,
    // set to start a page, printed under the list.
    [Test]
    public void NewPageBeforeOnALaterFooterSection_BreaksBeforeIt()
    {
        var rows = FooterRows(Invoices(Note(), detailColumns: false, slipBreakBefore: true));

        Assert.That(rows.Select(r => (r.Text, r.Breaks)), Is.EqualTo(new (string?, bool)[]
            { ("Total", false), ("Thank you", false), (null, true), ("Please remit", false) }));
    }

    // Crystal breaks after a suppressed section with New Page After as after one that prints:
    // the section's suppression, its checkbox or its formula, does not hide the break.
    [Test]
    public void ASuppressedFooterSectionsNewPageAfter_StillBreaksBeforeTheNext()
    {
        var rows = FooterRows(Invoices(Note(newPageAfter: true, suppress: true), detailColumns: false));

        Assert.That(rows.Select(r => r.Breaks), Is.EqualTo(new[] { false, false, true, false }));
        Assert.That(rows[2].Hidden, Is.Null);
    }

    [Test]
    public void AFooterSectionsSuppressFormula_DoesNotHideItsNewPageAfter()
    {
        var rows = FooterRows(Invoices(Note(newPageAfter: true, suppressFormula: "{T.Amount} > 100"), detailColumns: false));

        Assert.That(rows.Select(r => r.Breaks), Is.EqualTo(new[] { false, false, true, false }));
        Assert.That(rows[2].Hidden, Is.Null);
    }

    // Crystal starts no page from an empty one. Where nothing but the page header can print
    // before a footer section's break, the first group's break would leave page 1 empty and
    // each later one falls right after the group before: a full-page form behind a suppressed
    // section with New Page After printed on page 2 with page 1 empty. That is the group's
    // break, between groups. A report header that prints is on the page, so the break stays.
    [TestCase(false)]
    [TestCase(true)]
    public void AFooterSectionsBreakWithNothingPrintedBeforeIt_IsTheGroupsBreak(bool reportHeaderPrints)
    {
        var report = Invoices(Note(newPageAfter: true, suppress: true, suppressFormula: "//{T.Amount} > 100"), detailColumns: false);
        Replace(report, s => s.Type == SectionType.GroupHeader || s.Objects.Any(o => o.Name == "Total"), suppress: true);
        report.Sections.Insert(0, new Section { Type = SectionType.ReportHeader, HeightTwips = 240, Suppress = !reportHeaderPrints,
            Objects = [new TextObject { Name = "Title", Text = "Invoices", Bounds = new(0, 0, 2880, 240) }] });
        var breaks = FooterRows(report).Count(r => r.Breaks);
        var groupBreak = (string?)Grouping(report).Element(Rdl + "PageBreakAtEnd");

        Assert.Multiple(() =>
        {
            Assert.That(breaks, Is.EqualTo(reportHeaderPrints ? 1 : 0));
            Assert.That(groupBreak, Is.EqualTo(reportHeaderPrints ? null : "true"));
        });
    }

    // A New Page After formula that is only a comment says nothing: the checkbox, off, holds,
    // and the formula the other sections share stays the footer area's, the group's break.
    [Test]
    public void ACommentedOutNewPageAfterFormula_BreaksNothing()
    {
        var report = Invoices(Note(formula: "// {T.Amount} > 100"), detailColumns: false, slipBreakAfter: "{T.Amount} > 100");
        Replace(report, s => s.Objects.Any(o => o.Name == "Total"), newPageAfterFormula: "{T.Amount} > 100");

        Assert.Multiple(() =>
        {
            Assert.That(FooterRows(report).Select(r => r.Breaks), Is.All.False);
            Assert.That((string?)Grouping(report).Element(Rdl + "PageBreakAtEnd"), Is.EqualTo("true"));
        });
    }

    // New Page After on one section and New Page Before on the next are one break in Crystal,
    // not a page between them left empty.
    [Test]
    public void NewPageAfterThenNewPageBeforeOnTheNext_BreakOnce()
    {
        var rows = FooterRows(Invoices(Note(newPageAfter: true), detailColumns: false, slipBreakBefore: true));

        Assert.That(rows.Select(r => (r.Text, r.Breaks)), Is.EqualTo(new (string?, bool)[]
            { ("Total", false), ("Thank you", false), (null, true), ("Please remit", false) }));
    }

    // The header's rows, as FooterRows gives the footer's.
    private static List<(string? Text, bool Breaks, string? Hidden)> HeaderRows(ReportDefinition report) =>
        XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "TableGroup")
            .First().Element(Rdl + "Header")!.Descendants(Rdl + "TableRow")
            .Select(r => (
                r.Descendants(Rdl + "Value").Select(v => v.Value).FirstOrDefault(v => v.Length > 0),
                r.Descendants(Rdl + "PageBreakAtEnd").Any(b => b.Value == "true"),
                (string?)r.Descendants(Rdl + "Rectangle").FirstOrDefault(x => x.Element(Rdl + "PageBreakAtEnd") is not null)
                    ?.Element(Rdl + "Visibility")?.Element(Rdl + "Hidden")))
            .ToList();

    // A statement whose header is the account and a second section, a cover note.
    private static ReportDefinition CoverNotes(bool detailColumns, bool noteBreakBefore = false, bool accountBreakAfter = false,
        bool accountSuppressed = false, string? noteBreakBeforeFormula = null)
    {
        var footer = new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 0 };
        var report = Statements(footer, detailColumns);
        report.Sections.Remove(footer);
        var account = report.Sections.First(s => s.Type == SectionType.GroupHeader);
        report.Sections[report.Sections.IndexOf(account)] = new Section
        {
            Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = account.Objects,
            NewPageAfter = accountBreakAfter, Suppress = accountSuppressed,
        };
        report.Sections.Insert(1, new Section
        {
            Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240,
            NewPageBefore = noteBreakBefore, NewPageBeforeFormula = noteBreakBeforeFormula,
            Objects = [new TextObject { Name = "Cover", Text = "Supporting details", Bounds = new(0, 0, 2880, 240) }]
        });
        return report;
    }

    // New Page Before on a later header section breaks before it, on every group, the first
    // included: an invoice's supporting details, set to start a page, ran on under the invoice
    // as a break between groups, which Crystal never makes before the first.
    [TestCase(true)]
    [TestCase(false)]
    public void NewPageBeforeOnALaterHeaderSection_BreaksBeforeIt(bool detailColumns)
    {
        var report = CoverNotes(detailColumns, noteBreakBefore: true);
        var rows = HeaderRows(report);
        var grouping = Grouping(report);

        Assert.Multiple(() =>
        {
            Assert.That(rows.Select(r => (r.Text, r.Breaks)), Is.EqualTo(new (string?, bool)[]
                { ("=Fields!Account.Value", false), (null, true), ("Supporting details", false) }));
            Assert.That(rows[1].Hidden, Is.Null);
            Assert.That(grouping.Element(Rdl + "PageBreakAtEnd"), Is.Null);
            Assert.That(grouping.Element(Rdl + "PageBreakAtStart"), Is.Null);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void NewPageAfterOnAHeaderSectionWithOneAfterIt_BreaksBeforeTheNext(bool detailColumns)
    {
        var rows = HeaderRows(CoverNotes(detailColumns, accountBreakAfter: true));

        Assert.That(rows.Select(r => (r.Text, r.Breaks)), Is.EqualTo(new (string?, bool)[]
            { ("=Fields!Account.Value", false), (null, true), ("Supporting details", false) }));
    }

    [Test]
    public void ANewPageBeforeFormulaOnALaterHeaderSection_BreaksBeforeItWhereItIsTrue()
    {
        var rows = HeaderRows(CoverNotes(detailColumns: false, noteBreakBeforeFormula: "{T.Amount} > 100"));

        Assert.That(rows.Select(r => r.Breaks), Is.EqualTo(new[] { false, true, false }));
        Assert.That(rows[1].Hidden, Is.EqualTo("=Not ((Fields!Amount.Value > 100))"));
    }

    // With nothing of the header printed before it, the break is the group's own, between groups.
    [Test]
    public void AHeaderSectionsBreakWithNothingOfTheHeaderBeforeIt_IsTheGroupsBreak()
    {
        var report = CoverNotes(detailColumns: false, noteBreakBefore: true, accountSuppressed: true);

        Assert.Multiple(() =>
        {
            Assert.That(HeaderRows(report).Select(r => r.Breaks), Is.All.False);
            Assert.That((string?)Grouping(report).Element(Rdl + "PageBreakAtEnd"), Is.EqualTo("true"));
        });
    }

    // A formula decides a band group's break as it does a details table's: "not OnLastRecord"
    // is a break after every group but the last, and was dropped for groups with no columns.
    // On the outermost group it is written as the next group's break before (see NextPreviousTests).
    [Test]
    public void ANewPageAfterFormula_BreaksABandGroup()
    {
        var footer = new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240,
            NewPageAfterFormula = "not OnLastRecord",
            Objects = [new TextObject { Name = "Remit", Text = "Please remit", Bounds = new(0, 0, 2880, 240) }] };
        var grouping = Grouping(Statements(footer, detailColumns: false));

        Assert.That((string?)grouping.Element(Rdl + "PageBreakAtStart"), Is.EqualTo("true"));
        Assert.That((string?)grouping.Element(Rdl + "PageBreakCondition"), Is.EqualTo("=Fields!CrystalNewPageGroup1.Value"));
    }

    // New Page After N Visible Records is the Details area's: the runtime reports 5 for
    // paging_records_per_page's (AreaFormat.VisibleRecordNumberPerPage) and 0 for BeforeTV's.
    [Test]
    public void AnAreasNewPageAfterNRecords_IsReadForItsSections()
    {
        var paged = Report(External("synthetic__paging_records_per_page.rpt")).Sections.Where(s => s.Type == SectionType.Details).ToList();
        var plain = Report(Corpus("benbrahim777__BeforeTV.rpt")).Sections.Where(s => s.Type == SectionType.Details).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(paged.Select(s => s.NewPageAfterRecords), Is.All.EqualTo(5));
            Assert.That(paged.Select(s => s.NewPageAfterRecordsFormula), Is.All.Null);
            Assert.That(plain.Select(s => s.NewPageAfterRecords), Is.All.EqualTo(0));
        });
    }

    private static ReportDefinition Lines(int count = 0, string? formula = null, bool suppressDetails = false,
        int groupHeaderHeight = 0) => new()
    {
        Fields = [new DatabaseField { Name = "Account", ColumnName = "Account", TableName = "T", DataType = "String" },
                  new DatabaseField { Name = "Line", ColumnName = "Line", TableName = "T", DataType = "String" },
                  new ParameterField { Name = "LinesPerPage", DataType = "Number" }],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Account", TableName = "T" }],
        Sections =
        [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = groupHeaderHeight, Objects = groupHeaderHeight == 0 ? [] : [
                new FieldObject { Name = "AccountField", FieldName = "T.Account", Bounds = new(0, 0, 2880, 240) }] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = suppressDetails,
                NewPageAfterRecords = count, NewPageAfterRecordsFormula = formula, Objects = [
                    new FieldObject { Name = "LineField", FieldName = "T.Line", Bounds = new(0, 0, 1440, 240) }] },
        ]
    };

    private static XElement? DetailRecordGrouping(ReportDefinition report) =>
        XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Grouping")
            .FirstOrDefault(g => (string?)g.Attribute("Name") == "CrystalDetailRecord");

    // The break goes before the record after every Nth, gated on the record's number.
    [TestCase(5, null, "=Fields!CrystalDetailRow.Value > 1 And (Fields!CrystalDetailRow.Value - 1) Mod 5 = 0")]
    [TestCase(0, "4", "=Fields!CrystalDetailRow.Value > 1 And (Fields!CrystalDetailRow.Value - 1) Mod 4 = 0")]
    [TestCase(3, "{?LinesPerPage}", "=(Parameters!LinesPerPage.Value) >= 1 And Fields!CrystalDetailRow.Value > 1 And (Fields!CrystalDetailRow.Value - 1) Mod IIf((Parameters!LinesPerPage.Value) >= 1, (Parameters!LinesPerPage.Value), 1) = 0")]
    public void NewPageAfterNRecords_BreaksBeforeTheRecordAfterEveryNth(int count, string? formula, string condition)
    {
        var grouping = DetailRecordGrouping(Lines(count, formula));

        Assert.Multiple(() =>
        {
            Assert.That(grouping, Is.Not.Null);
            Assert.That((string?)grouping!.Element(Rdl + "PageBreakAtStart"), Is.EqualTo("true"));
            Assert.That(grouping.Element(Rdl + "PageBreakAtEnd"), Is.Null);
            Assert.That((string?)grouping.Element(Rdl + "PageBreakCondition"), Is.EqualTo(condition));
        });
    }

    // N of 0 is no break, and details that never print count no records.
    [TestCase(0, null, false)]
    [TestCase(5, "0", false)]
    [TestCase(5, null, true)]
    public void NewPageAfterNRecords_IsNotWritten_WhereItBreaksNothing(int count, string? formula, bool suppressDetails)
    {
        var report = Lines(count, formula, suppressDetails);

        Assert.Multiple(() =>
        {
            Assert.That(DetailRecordGrouping(report), Is.Null);
            Assert.That(new RdlConverter().Convert(report), Does.Not.Contain("CrystalDetailRow"));
        });
    }

    private static XElement DataSetField(string rdl, string name) =>
        XDocument.Parse(rdl).Descendants(Rdl + "Field").Single(f => (string?)f.Attribute("Name") == name);

    // Where group headers print, the break every N records is before a record that opens no
    // group, and before the group a record opens: Crystal starts the new page with the
    // group's header. Both read the record's place in the table, and whether its account
    // differs from the record's before.
    [Test]
    public void NewPageAfterNRecords_WithGroupHeaders_BreaksBeforeTheGroupARecordOpens()
    {
        string rdl = new RdlConverter().Convert(Lines(count: 4, groupHeaderHeight: 240));
        var doc = XDocument.Parse(rdl);
        var details = doc.Descendants(Rdl + "Grouping").Single(g => (string?)g.Attribute("Name") == "CrystalDetailRecord");
        var group = doc.Descendants(Rdl + "Grouping").Single(g => (string?)g.Attribute("Name") == "Group1");
        string table = (string)doc.Descendants(Rdl + "Table").First().Attribute("Name")!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)details.Element(Rdl + "PageBreakAtStart"), Is.EqualTo("true"));
            Assert.That((string?)details.Element(Rdl + "PageBreakCondition"), Is.EqualTo("=Fields!CrystalNewPageRecord.Value"));
            Assert.That(DataSetField(rdl, "CrystalNewPageRecord").Value, Is.EqualTo(
                "=RowNumber(Nothing) > 1 And (RowNumber(Nothing) - 1) Mod 4 = 0"
                + $" And Not (Previous(Fields!Account.Value, \"{table}\") <> Fields!Account.Value)"));
            Assert.That((string?)group.Element(Rdl + "PageBreakAtStart"), Is.EqualTo("true"));
            Assert.That(group.Element(Rdl + "PageBreakAtEnd"), Is.Null);
            Assert.That((string?)group.Element(Rdl + "PageBreakCondition"), Is.EqualTo("=Fields!CrystalNewPageGroup1.Value"));
            Assert.That(DataSetField(rdl, "CrystalNewPageGroup1").Value, Is.EqualTo(
                "=RowNumber(Nothing) > 1 And (RowNumber(Nothing) - 1) Mod 4 = 0"));
        });
    }

    // Details suppressed by their checkbox, under a suppress formula that is only a comment,
    // are no visible records: a levy invoice's groups took a break every N records that
    // counted none.
    [Test]
    public void NewPageAfterNRecords_WithGroupHeaders_CountsNoSuppressedDetails()
    {
        var report = Lines(count: 2, groupHeaderHeight: 240);
        report.Sections[1] = new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true,
            SuppressFormula = "//not OnLastRecord", NewPageAfterRecords = 2 };

        Assert.Multiple(() =>
        {
            Assert.That(Grouping(report).Element(Rdl + "PageBreakAtStart"), Is.Null);
            Assert.That(DetailRecordGrouping(report), Is.Null);
        });
    }

    // A group whose every instance starts a page needs no break every N records before it;
    // a footer New Page After formula that reads the record cannot share the group's one
    // condition, and the details are then left without the break.
    [TestCase(true, null, true)]
    [TestCase(false, "{T.Line} = \"x\"", false)]
    public void NewPageAfterNRecords_WithGroupHeaders_LeavesTheGroupsOwnBreak(bool newPageAfter, string? formula, bool detailsBreak)
    {
        var report = Lines(count: 4, groupHeaderHeight: 240);
        report.Sections.Add(new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240,
            NewPageAfter = newPageAfter, NewPageAfterFormula = formula });
        var group = Grouping(report);

        Assert.Multiple(() =>
        {
            Assert.That((string?)group.Element(Rdl + "PageBreakAtEnd"), Is.EqualTo("true"));
            Assert.That(group.Element(Rdl + "PageBreakAtStart"), Is.Null);
            Assert.That(DetailRecordGrouping(report), detailsBreak ? Is.Not.Null : Is.Null);
        });
    }

    // A New Page After formula's summary that names no group is the whole report's: it goes in
    // a calculated field, scoped to the DataSet, and gates the break. It was left out, and
    // the group broke after every instance. One that names a group is not mapped yet.
    [TestCase("Count({T.Amount}) > 3", "=(Count(Fields!Amount.Value, \"DataSet1\") > 3)")]
    [TestCase("Length({?Note}) > 200 and Sum({T.Amount}) > 3",
        "=((Len(Parameters!Note.Value) > 200) And (Sum(Fields!Amount.Value, \"DataSet1\") > 3))")]
    [TestCase("Count({T.Amount}, {T.Account}) > 3", null)]
    public void ANewPageAfterFormulasReportWideSummary_GatesTheBreak(string formula, string? field)
    {
        var footer = new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240,
            NewPageAfterFormula = formula };
        var report = Statements(footer, detailColumns: true);
        report.Fields.Add(new ParameterField { Name = "Note", DataType = "String" });
        string rdl = new RdlConverter().Convert(report);
        var group = XDocument.Parse(rdl).Descendants(Rdl + "Grouping").First(g => (string?)g.Attribute("Name") == "Group1");

        Assert.Multiple(() =>
        {
            Assert.That((string?)group.Element(Rdl + "PageBreakAtEnd"), Is.EqualTo("true"));
            Assert.That((string?)group.Element(Rdl + "PageBreakCondition"),
                Is.EqualTo(field is null ? null : "=Fields!CrystalNewPageGroup1.Value"));
            if (field is not null)
                Assert.That(DataSetField(rdl, "CrystalNewPageGroup1").Value, Is.EqualTo(field));
        });
    }

    // Top5USAsubCanada's report footer, which holds its Canada subreport, starts a page of
    // its own: the area's New Page Before, on the band's row.
    [Test]
    public void AReportFootersNewPageBefore_BreaksTheTableAtItsRow()
    {
        var report = Report(Corpus("benbrahim777__Top5USAsubCanada.rpt"));
        var footer = report.Sections.Single(s => s.Type == SectionType.ReportFooter);
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var band = doc.Descendants(Rdl + "Rectangle").Where(r => r.Element(Rdl + "PageBreakAtStart") is not null).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(footer.NewPageBefore, Is.True);
            Assert.That(band, Has.Count.EqualTo(1));
            Assert.That(band[0].Descendants(Rdl + "Subreport"), Is.Not.Empty);
        });
    }

    // A report footer set to New Page After ends its page where another footer prints below it:
    // a listing's grand total ends the page, and the subreport in the next footer starts one.
    // The last footer's, on by default, ends nothing, nor does one with only suppressed footers
    // after it, or one before a footer that starts its own page.
    [TestCase(true, false, false, 1)]
    [TestCase(false, false, false, 0)]
    [TestCase(true, true, false, 0)]
    [TestCase(true, false, true, 0)]
    public void AReportFootersNewPageAfter_BreaksTheTableBeforeTheNextFooter(bool after, bool nextSuppressed,
        bool nextStartsPage, int breaks)
    {
        static List<ReportObject> Label(string text) =>
            [new TextObject { Name = text, Text = text + " {Lines.Amount}", Bounds = new(0, 0, 1440, 240) }];
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Lines.Amount", ColumnName = "Amount", TableName = "Lines", DataType = "Float64" }],
            Sections =
            [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects =
                    [new FieldObject { Name = "Amount1", FieldName = "Amount", Bounds = new(0, 0, 1440, 240) }] },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 240, NewPageAfter = after, Objects = Label("Total") },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 240, NewPageAfter = true, NewPageBefore = nextStartsPage,
                    Suppress = nextSuppressed, Objects = Label("Next") },
            ]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var bands = doc.Descendants(Rdl + "Rectangle").Where(r => r.Element(Rdl + "PageBreakAtEnd") is not null).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(bands, Has.Count.EqualTo(breaks));
            Assert.That(bands.All(b => b.Descendants(Rdl + "Value").Any(v => v.Value.Contains("Total"))));
        });
    }

    // Reset Page Number After on a statement's footer numbers each statement's pages from 1,
    // its total page count too, as Crystal prints "Page 1 of 1" on each one-page statement.
    // The reset goes on the group's break, the only place the engine starts numbering again.
    // A suppressed footer never prints, and Crystal resets nothing after it.
    [TestCase(true, false, "true")]
    [TestCase(false, false, null)]
    [TestCase(true, true, null)]
    public void ResetPageNumberAfter_IsOnTheGroupsBreak(bool reset, bool suppressed, string? expected)
    {
        var footer = new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240,
            NewPageAfter = true, ResetPageNumber = reset, Suppress = suppressed };
        var pageBreak = Grouping(Statements(footer, detailColumns: false)).Element(Rdl + "PageBreak");

        Assert.That((string?)pageBreak?.Element(Rdl + "ResetPageNumber"), Is.EqualTo(expected));
    }

    // The rectangles of a group's header or footer that ask the engine to start the page
    // numbering again after the page they print on, each with what hides it.
    private static List<string?> ResetAfterMarks(ReportDefinition report, string band) =>
        XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "TableGroup")
            .First().Element(Rdl + band)?.Descendants(Rdl + "Rectangle")
            .Where(r => (string?)r.Element(Rdl + "Custom")?.Element(Rdl + "ResetPageNumberAfter") == "true")
            .Select(r => (string?)r.Element(Rdl + "Visibility")?.Element(Rdl + "Hidden"))
            .ToList() ?? [];

    // Reset Page Number After on the group's header: Crystal starts the count again after the
    // page the header prints on, not on the group's break. A bill whose header resets prints
    // "Page 1 of 1" on page 1 however long it runs, and the next bill's first page counts the
    // pages since. So the header writes a mark for the engine and no reset on the break. A
    // suppressed header resets nothing; one suppressed by a formula is hidden by it.
    [TestCase(true, false, null, 1, null)]
    [TestCase(true, false, "{T.Amount} > 5", 1, "=(Fields!Amount.Value > 5)")]
    [TestCase(true, true, null, 0, null)]
    [TestCase(false, false, null, 0, null)]
    public void ResetPageNumberAfter_OnTheHeader_EndsTheNumberingOnItsPage(bool reset, bool suppressed,
        string? suppressFormula, int marks, string? hidden)
    {
        var report = Statements(new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240,
            NewPageAfter = true }, detailColumns: false);
        report.Sections.Insert(0, new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240,
            ResetPageNumber = reset, Suppress = suppressed, SuppressFormula = suppressFormula });

        Assert.Multiple(() =>
        {
            Assert.That(Grouping(report).Element(Rdl + "PageBreak"), Is.Null);
            var found = ResetAfterMarks(report, "Header");
            Assert.That(found, Has.Count.EqualTo(marks));
            if (marks > 0)
                Assert.That(found[0], hidden is null ? Is.Null : Does.Contain(hidden[2..^1]));
        });
    }

    // A footer that resets the numbering but starts no page has no break to reset on, and
    // writes none: the mark after it ends the count on the page it prints on, as Crystal's work
    // orders print "Page 1 of 1" on each order's first page, whose first footer section resets.
    [Test]
    public void ResetPageNumberAfter_WithoutANewPage_EndsTheNumberingWithoutABreak()
    {
        var footer = new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, ResetPageNumber = true };
        var report = Statements(footer, detailColumns: false);
        var grouping = Grouping(report);

        Assert.Multiple(() =>
        {
            Assert.That(grouping.Element(Rdl + "PageBreak"), Is.Null);
            Assert.That(grouping.Element(Rdl + "PageBreakAtEnd"), Is.Null);
            Assert.That(ResetAfterMarks(report, "Footer"), Is.EqualTo(new string?[] { null }));
        });
    }

    // A cover page whose report header resets the numbering ends the count on page 1, before
    // its own New Page After: Crystal prints "Page 1 of 1" on it, and the pages after it count
    // from 1.
    [Test]
    public void ResetPageNumberAfter_OnACoverPage_EndsTheNumberingOnIt()
    {
        var report = Statements(new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240 }, detailColumns: true);
        report.Sections.Insert(0, new Section { Type = SectionType.ReportHeader, HeightTwips = 480, NewPageAfter = true,
            ResetPageNumber = true, Objects = [new TextObject { Name = "Cover", Text = "Cover", Bounds = new(0, 0, 2880, 240) }] });
        var cover = XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Rectangle")
            .Single(r => r.Descendants(Rdl + "Value").Any(v => v.Value == "Cover"));

        Assert.Multiple(() =>
        {
            Assert.That((string?)cover.Element(Rdl + "PageBreakAtEnd"), Is.EqualTo("true"));
            Assert.That((string?)cover.Element(Rdl + "Custom")?.Element(Rdl + "ResetPageNumberAfter"), Is.EqualTo("true"));
        });
    }

    [TestCase(true, new[] { "Page 1 of 1", "Page 1 of 1" })]
    [TestCase(false, new[] { "Page 1 of 2", "Page 2 of 2" })]
    public async Task ResetPageNumberAfter_NumbersEachGroupsPagesFromOne(bool reset, string[] expected)
    {
        var footer = new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240,
            NewPageAfter = true, ResetPageNumber = reset };
        var report = Statements(footer, detailColumns: true);
        report.Sections.Add(new Section { Type = SectionType.PageFooter, HeightTwips = 240, Objects = [
            new FieldObject { Name = "PageNofM", FieldName = "Page N of M", Bounds = new(0, 0, 2880, 240) }] });
        string rdl = new RdlConverter().Convert(report);

        var engineReport = await new Majorsilence.Reporting.Rdl.RDLParser(rdl) { SkipDatabaseSchemaValidation = true }.Parse();
        Assert.That(engineReport.ErrorMaxSeverity, Is.LessThanOrEqualTo(4),
            string.Join(" | ", engineReport.ErrorItems?.Cast<string>() ?? []));
        var table = new System.Data.DataTable();
        table.Columns.Add("T.Account", typeof(string));
        table.Columns.Add("T.Amount", typeof(double));
        table.Rows.Add("A", 1.0);
        table.Rows.Add("A", 2.0);
        table.Rows.Add("B", 3.0);
        string dataSet = System.Text.RegularExpressions.Regex.Match(rdl, "<DataSet Name=\"([^\"]+)\"").Groups[1].Value;
        await engineReport.DataSets[dataSet].SetData(table);
        await engineReport.RunGetData(null);
        using var pages = await engineReport.BuildPages();
        var printed = pages.Cast<Majorsilence.Reporting.Rdl.Page>()
            .Select(p => p.Cast<Majorsilence.Reporting.Rdl.PageItem>().OfType<Majorsilence.Reporting.Rdl.PageText>()
                .Select(t => t.Text).Single(t => t.StartsWith("Page ")))
            .ToList();

        Assert.That(printed, Is.EqualTo(expected));
    }

    // A report header that ends its page is a cover page: Crystal prints it alone on page one
    // and starts the details on the next. Placed in the body above the table, it had no row to
    // break at, and the details printed under it.
    [Test]
    public async Task AReportHeaderWithNewPageAfter_IsACoverPage()
    {
        var report = Statements(new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240 }, detailColumns: true);
        report.Sections.Insert(0, new Section { Type = SectionType.ReportHeader, HeightTwips = 480, NewPageAfter = true,
            Objects = [new TextObject { Name = "Cover", Text = "Cover", Bounds = new(0, 0, 2880, 240) }] });
        string rdl = new RdlConverter().Convert(report);

        var engineReport = await new Majorsilence.Reporting.Rdl.RDLParser(rdl) { SkipDatabaseSchemaValidation = true }.Parse();
        Assert.That(engineReport.ErrorMaxSeverity, Is.LessThanOrEqualTo(4),
            string.Join(" | ", engineReport.ErrorItems?.Cast<string>() ?? []));
        var table = new System.Data.DataTable();
        table.Columns.Add("T.Account", typeof(string));
        table.Columns.Add("T.Amount", typeof(double));
        table.Rows.Add("A", 1.0);
        string dataSet = System.Text.RegularExpressions.Regex.Match(rdl, "<DataSet Name=\"([^\"]+)\"").Groups[1].Value;
        await engineReport.DataSets[dataSet].SetData(table);
        await engineReport.RunGetData(null);
        using var pages = await engineReport.BuildPages();
        var printed = pages.Cast<Majorsilence.Reporting.Rdl.Page>()
            .Select(p => string.Join(" ", p.Cast<Majorsilence.Reporting.Rdl.PageItem>().OfType<Majorsilence.Reporting.Rdl.PageText>()
                .Select(t => t.Text)))
            .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(printed, Has.Count.EqualTo(2));
            Assert.That(printed[0], Is.EqualTo("Cover"));
            Assert.That(printed[1], Does.StartWith("A").And.Contain("Total"));
        });
    }
}
