using System.Text;
using System.Xml;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Converter;

/// <summary>
/// Converts a <see cref="ReportDefinition"/> into an RDL XML string compatible
/// with Majorsilence Reporting (SSRS 2005 schema).
/// </summary>
/// <remarks>
/// Not safe for concurrent use on the same instance — create one per thread or per conversion.
/// </remarks>
public sealed class RdlConverter
{
    private const string RdlNs = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    // Monotonically increasing counter reset per Convert call — gives deterministic Textbox names
    private int _textboxCounter;

    // Every Matrix grouping name written so far in this report; see UniqueNames.
    private readonly HashSet<string> _matrixGroupingNames = new(StringComparer.OrdinalIgnoreCase);

    // Lines and boxes Crystal draws from one report header down into a later one, drawn as a
    // piece in each header they cross (see ShapePiecesAcrossReportHeaders) rather than whole.
    private Dictionary<Section, List<(ShapeObject Shape, ObjectBounds Bounds, bool OpenTop, bool OpenBottom)>> _shapePieces = [];
    private readonly HashSet<ShapeObject> _shapesInPieces = [];

    // The bottom of its section, as designed, for each line across the page set to extend to
    // the bottom of its section (see WriteShape).
    private readonly Dictionary<ShapeObject, int> _extendedLineTops = [];

    // The sections set to underlay the ones after them that something prints over, each
    // written as a row of no height drawn beneath the rows after it (see SectionsDrawnBeneath),
    // and whether such a section's objects are being written, each drawn beneath with it.
    private HashSet<Section> _drawnBeneath = new(ReferenceEqualityComparer.Instance);
    private bool _writingBeneath;

    // Crystal draws a box beneath everything else on the page, whatever its place in its
    // section's objects and whichever section it is in: text listed before a filled box prints
    // over it, and a picture in a section that underlays the next one covers that section's
    // boxes. The engine draws items in order of their top, so a box below the top of a field
    // that grows into it was drawn over the field's last lines. A box is written at a ZIndex
    // below the others' and below an underlaying section's (-1). Not where a section has a
    // background colour: that is drawn as a filled band or cell at the ordinary ZIndex, and a
    // box beneath it would vanish where Crystal draws it over the colour.
    private const string BoxZIndex = "-2";
    private bool _boxesBeneath;

    // The parts of a section longer than a page that start a page (CutToPages).
    private readonly HashSet<Section> _startsPage = new(ReferenceEqualityComparer.Instance);

    // Prefix prepended to subreport ReportName references so they match the
    // companion .rdl filenames a batch caller writes (e.g. "ParentStem_").
    private string _subreportNamePrefix = string.Empty;

    // The report is set for a printer, or for none in particular and so for the default one,
    // rather than for No Printer; so its text is set at the printer's line pitch rather than
    // the screen's (see LinePitchPoints). A subreport is formatted on its main report's
    // printer, so this is the root's setting.
    private bool _printerBound;

    // The resolution Crystal lays the report's text out at, its widths, its line pitch and a
    // text object's first baseline: the screen's 96 dpi for a report set for No Printer, the printer's otherwise. That is 600 unless the template's printer
    // settings ask for 300 or 1200: through the runtime, the same sentence in Arial 10pt needs
    // a box 9,748 twips wide in a report that asks for 300 dpi, 9,677 in one that asks for
    // 1200 and 9,581 at 600. One that asks for 200, which the printer does not offer, or for
    // one of Windows' named qualities, is measured at 600.
    private int _measureDpi = 96;

    /// <summary>
    /// The BCP 47 tag carrying this report's number separators, for the styles that need it.
    /// See <see cref="NeedsSeparatorCulture"/>; null when the file records no separators.
    /// </summary>
    private string? _separatorCulture;

    /// <summary>
    /// Each formula's calculated-field expression as WriteDataSets finally writes it, keyed by
    /// its field name, for <see cref="InlineFormulasOutsideDataRegions"/>.
    /// </summary>
    private readonly Dictionary<string, string> _formulaExpressions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A footer formula's value written as the aggregate its variables amount to, keyed by the
    /// formula's field name; see <see cref="PrintTimeVariables"/>. Used where the formula is
    /// placed, in place of its calculated field.
    /// </summary>
    private readonly Dictionary<string, string> _footerFormulaExpressions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The background colour of the section whose table row is being written, or null.
    /// Set by <see cref="StartTableRow"/> at the start of every row, so it never outlives
    /// the row it belongs to; read by <see cref="WriteTableCell"/> and the row Rectangles.
    /// </summary>
    private string? _bandBackColor;

    /// <summary>The section whose table row is being written, set and read as <see cref="_bandBackColor"/> is.</summary>
    private Section? _rowSection;

    // The groups each of whose instances starts a page, by level from 0, innermost first.
    private List<int> _pagedGroups = [];

    // Set while the details of a report whose details print in cells of a fixed height are
    // written: nothing in them grows past the cell (see BodyColumns).
    private bool _detailCellsFixed;

    // Starts a table row for a section: its height, and the section's background colour
    // for every cell written until the next row starts. Every row in the converter goes
    // through here, so a row of a section with no colour clears the previous one's.
    private void StartTableRow(XmlWriter w, string height, Section? section)
    {
        _bandBackColor = section is null ? null : RowBackColor(section);
        _rowSection = section;
        w.WriteStartElement("TableRow", RdlNs);
        w.WriteElementString("Height", RdlNs, height);
    }

    /// <summary>
    /// A table row's background: the section's colour formula when it has one the
    /// transpiler can read, otherwise its fixed colour. The formula was never applied, so a
    /// band coloured "IF RecordNumber MOD 2 &lt;&gt; 0 THEN crSilver ELSE crNoColor" -
    /// boyum__ServiceContract's item rows, and many a document template's - painted every
    /// row in the designer's silver. Crystal's colour constants are already colour names to
    /// the transpiler; Color(r, g, b) with literal arguments becomes "#RRGGBB" first, and
    /// DefaultAttribute the section's own colour. Only rows: a page band has no record for
    /// a formula like this to read.
    /// </summary>
    private static string? RowBackColor(Section section)
    {
        if (string.IsNullOrWhiteSpace(section.BackColorFormula)) return section.BackColor;
        string text = ColorCall.Replace(section.BackColorFormula, m =>
            int.TryParse(m.Groups[1].Value, out int r) && int.TryParse(m.Groups[2].Value, out int g)
            && int.TryParse(m.Groups[3].Value, out int b) && r is >= 0 and <= 255 && g is >= 0 and <= 255 && b is >= 0 and <= 255
                ? $"\"#{r:X2}{g:X2}{b:X2}\""
                : m.Value);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\bDefaultAttribute\b",
            $"\"{section.BackColor ?? "Transparent"}\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string? expr = TranspileBackColorFormula(text);
        // A colour formula that degraded to an empty string, or still names something the
        // transpiler did not read, keeps the fixed colour rather than painting nothing.
        return expr is null || expr.Contains("Color(", StringComparison.OrdinalIgnoreCase) ? section.BackColor : expr;
    }

    private static readonly System.Text.RegularExpressions.Regex ColorCall =
        new(@"\b(?:Color|RGB)\s*\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // A section's colour on a container that fills its band: a Rectangle, a page band.
    private static void WriteBackgroundStyle(XmlWriter w, string? color)
    {
        if (color is null) return;
        w.WriteStartElement("Style", RdlNs);
        w.WriteElementString("BackgroundColor", RdlNs, color);
        w.WriteEndElement();
    }

    /// <summary>
    /// Write every data source with an empty connection string. A template names its own
    /// server, DSN and database, and by default those are copied into the RDL so an authored
    /// report can run its query; a host that renders uploaded templates with pushed data must
    /// never open a connection a template asks for. The query text stays: with no connection
    /// it is inert, and it documents what the report expects.
    /// </summary>
    public bool OmitConnections { get; init; }

    /// <summary>
    /// What the RDL's report Description says; the report title when null. The engine exposes
    /// it while a subreport loads, so a renderer that must tell its subreports apart there
    /// writes a key of its own here. Nothing prints it.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// The report a subreport being converted belongs to, when it is one. A Shared variable
    /// is one variable across a report and its subreports, so whether a formula is the only
    /// one to assign it can only be told from the whole tree (see VariableWriters); without
    /// this, the report being converted is taken as the root.
    /// </summary>
    public ReportDefinition? Root { get; init; }

    /// <summary>
    /// Write a second dataset, <see cref="RowSentinelDataSetName"/>, that no data region reads.
    /// The engine draws a subreport's body only when one of its datasets returned a row, so
    /// a subreport given no rows printed nothing at all, where Crystal prints its headers and
    /// footers and its details zero times. A renderer that gives this dataset one row makes
    /// the body print whatever the subreport's own data holds. For subreport companions.
    /// </summary>
    public bool RowSentinel { get; init; }

    /// <summary>
    /// The subreport being converted is set to Suppress Blank Subreport (see
    /// <see cref="SubreportObject.SuppressBlank"/>): given no records, the pass
    /// Crystal makes over its group and detail sections prints nothing and takes its room. A
    /// register's subreport of 21pt of heading and two 14pt and 12pt detail sections left
    /// 47pt blank under each employee it had no records for, where ours printed the headings.
    /// What its report header and footer hold is not printed either, and their room is kept.
    /// For subreport companions.
    /// </summary>
    public bool BlankWithoutRows { get; init; }

    /// <summary>
    /// Room the subreport being converted ends with, below everything it prints, in twips.
    /// Crystal holds 2pt under a subreport object that has a bottom border, which it draws
    /// there: a section ends that far below such a subreport once it has outgrown the section,
    /// and Crystal accepts no section shorter than the object's bottom and that. A budget
    /// list's funding subreport, grown to 87pt, left the next heading 2pt lower for each
    /// project on the page than ours printed it. For subreport companions: the part of that room
    /// above the border's centre (SubreportTrailingRoomTwips).
    /// </summary>
    public int TrailingRoomTwips { get; init; }

    /// <summary>The name of the dataset <see cref="RowSentinel"/> writes.</summary>
    public const string RowSentinelDataSetName = "CrystalSubreportRow";

    /// <summary>
    /// The name a parameter is declared under in the RDL, and so the key a runtime value
    /// for it must be supplied by: the SAP "$[Id]" wrapper stripped, then sanitized.
    /// </summary>
    public static string ParameterRdlName(ParameterField p) =>
        SanitizeName(FormulaTranspiler.StripSapParamWrapper(p.Name));

    /// <summary>
    /// Builds the RDL ReportName / companion-filename stem for a placed subreport.
    /// </summary>
    public static string SubreportRdlName(string prefix, string subreportName) =>
        $"{prefix}{SanitizeName(subreportName)}";

    public string Convert(ReportDefinition report, string subreportNamePrefix = "")
    {
        _subreportNamePrefix = subreportNamePrefix;
        _startsPage.Clear();
        if (Root is null)
            report = CutToPages(report);
        _printerBound = (Root ?? report).PrinterName is not null;
        _measureDpi = !_printerBound ? 96 : (Root ?? report).PrinterResolution is (300 or 1200) and int dpi ? dpi : 600;
        _boxesBeneath = !HasSectionBackground(Root ?? report);
        var sb = new StringBuilder();
        var settings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = "  ",
            Encoding = Encoding.UTF8,
            OmitXmlDeclaration = false
        };

        _textboxCounter = 0;
        _matrixGroupingNames.Clear();
        _lineBreakFonts.Clear();
        _formulaExpressions.Clear();
        _footerFormulaExpressions.Clear();
        _recordPositionFields.Clear();
        _pagedGroups = PagedGroups(report);
        var outerMarkedNames = FormulaTranspiler.MarkedFieldNames;
        FormulaTranspiler.MarkedFieldNames = SharedNames(report) is { Count: > 0 } shared ? shared : null;
        _shadowedColumns = ShadowedColumns(report);
        var outerGroupedColumns = s_groupedColumns;
        s_groupedColumns = GroupedColumns(report);
        var outerTableColumnNames = FormulaTranspiler.TableColumnFieldNames;
        FormulaTranspiler.TableColumnFieldNames = s_groupedColumns.Count > 0 ? s_groupedColumns : null;
        var outerColumnNames = FormulaTranspiler.ColumnFieldNames;
        FormulaTranspiler.ColumnFieldNames = _shadowedColumns.Count > 0 ? _shadowedColumns : null;
        bool outerConvertNulls = FormulaTranspiler.ConvertDatabaseNulls;
        FormulaTranspiler.ConvertDatabaseNulls = report.ConvertDatabaseNulls;
        bool outerCaseInsensitive = FormulaTranspiler.CaseInsensitiveStrings;
        FormulaTranspiler.CaseInsensitiveStrings = report.CaseInsensitiveStrings;
        var outerNullKeeping = FormulaTranspiler.NullKeepingColumns;
        FormulaTranspiler.NullKeepingColumns = report.ConvertDatabaseNulls ? DatabaseImageFieldNames(report) : null;
        var outerGroupingOnField = FormulaTranspiler.GroupingOnField;
        FormulaTranspiler.GroupingOnField = field => GroupOnField(report, field) is int g ? $"Group{g}" : null;
        var outerDateReference = FormulaTranspiler.DateReference;
        FormulaTranspiler.DateReference = DateReferences(report).Contains;
        var outerFormulaTextOf = FormulaTranspiler.FormulaTextOf;
        FormulaTranspiler.FormulaTextOf = name => report.Fields.OfType<FormulaField>()
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))?.FormulaText;
        try
        {
            using var writer = XmlWriter.Create(sb, settings);
            WriteReport(writer, report);
            writer.Flush();
            AddLineBreakFonts(sb);
        }
        finally
        {
            FormulaTranspiler.MarkedFieldNames = outerMarkedNames;
            s_groupedColumns = outerGroupedColumns;
            FormulaTranspiler.TableColumnFieldNames = outerTableColumnNames;
            FormulaTranspiler.ColumnFieldNames = outerColumnNames;
            FormulaTranspiler.ConvertDatabaseNulls = outerConvertNulls;
            FormulaTranspiler.CaseInsensitiveStrings = outerCaseInsensitive;
            FormulaTranspiler.NullKeepingColumns = outerNullKeeping;
            FormulaTranspiler.GroupingOnField = outerGroupingOnField;
            FormulaTranspiler.DateReference = outerDateReference;
            FormulaTranspiler.FormulaTextOf = outerFormulaTextOf;
        }
        // A subreport set to Suppress Printing If No Records makes no pass when it has none:
        // the Crystal runtime prints a register's subreport so set, under employees it has no
        // records for, at the height of its object alone, where the same subreport without
        // the option keeps the 47pt room of its pass. A main report so set prints nothing at
        // all without records (see HiddenWithoutRecords).
        bool subreport = Root is not null && !ReferenceEquals(Root, report);
        string body = report.SuppressIfNoRecords
            ? sb.ToString() : AddNoRowsPass(sb.ToString(), report, subreport);
        if (!subreport && report.SuppressIfNoRecords && report.Fields.OfType<DatabaseField>().Any())
            body = HiddenWithoutRecords(body);
        string rdl = ScopeRecordFunctionsInTables(AddTrailingRoom(WriteGroupLines(body), report));
        rdl = report.Fields.OfType<DatabaseField>().Any() ? InlineFormulasInPageBands(rdl) : InlineFormulasOutsideDataRegions(rdl);
        return PrintsInAPageFooter(report) ? OwnPageNumbers(rdl) : rdl;
    }

    /// <summary>
    /// The report with every section longer than a page cut where Crystal ends the page. Crystal
    /// starts such a section at the top of a page and prints what ends in the room of the page.
    /// The first object that does not starts the next page whole, and everything placed from its
    /// top down goes with it, also what would have fitted: a form's signature line, whose words
    /// end a twentieth of an inch past the room, is on the second page with the rule beside it.
    /// Written as one row, such a section ran on over the page footer and the bottom margin and
    /// lost the rest.
    ///
    /// A section is left whole where a line or box, or an object without Keep Object Together,
    /// stands across the end of the page: Crystal prints a letter's text without the option up to
    /// the end of the page, which a row cannot. So is one that holds a subreport, whose length is
    /// known only once it has run, and one a line or box runs through to another section.
    /// </summary>
    private ReportDefinition CutToPages(ReportDefinition report)
    {
        int room = PageRoomTwips(report);
        var ends = report.Sections.SelectMany(s => s.Objects).OfType<ShapeObject>().Select(o => o.EndSection).OfType<Section>()
            .ToHashSet(ReferenceEqualityComparer.Instance);
        var sections = report.Sections.SelectMany(s =>
            s.HeightTwips <= room || !s.KeepTogether || s.Underlay || s.PrintAtBottomOfPage || AlwaysSuppressed(s)
            || s.Type is SectionType.PageHeader or SectionType.PageFooter || ends.Contains(s)
            || s.Objects.Any(o => o is SubreportObject or ShapeObject { EndSection: not null } or ShapeObject { ExtendToBottomOfSection: true })
                ? [s] : PagesOf(s, room)).ToList();
        return sections.Count == report.Sections.Count ? report : report.WithSections(sections);
    }

    // What the page headers and footers leave of a page.
    private int PageRoomTwips(ReportDefinition report)
    {
        var beneath = SectionsDrawnBeneath(report);
        return report.Page.HeightTwips - report.Page.TopMarginTwips - report.Page.BottomMarginTwips
            - report.Sections.Where(s => s.Type is SectionType.PageHeader or SectionType.PageFooter && !beneath.Contains(s)
                && (!AlwaysSuppressed(s) || SuppressedPageFooterKeepsItsRoom(s))).Sum(s => s.HeightTwips);
    }

    // Whether a group's header may not all fit on a page: the sections that always print and the
    // tallest of those a formula may suppress. Crystal prints such a header's sections where they
    // fit and the rest on the next page, Repeat Group Header on or not. A table's repeated header
    // is printed whole, so a bill's charges, a section each under a header that fills the page,
    // ran down over the page footer.
    private bool LongerThanAPage(ReportDefinition report, int groupLevel)
    {
        var headers = report.Sections.Where(s => s.Type == SectionType.GroupHeader && s.GroupLevel == groupLevel
            && !AlwaysSuppressed(s) && !s.Underlay).ToList();
        return headers.Where(s => s.SuppressFormula is null).Sum(s => s.HeightTwips)
            + headers.Where(s => s.SuppressFormula is not null).Select(s => s.HeightTwips).DefaultIfEmpty(0).Max() > PageRoomTwips(report);
    }

    private List<Section> PagesOf(Section section, int room)
    {
        var printed = section.Objects.Where(o => o.SuppressOverride != true).ToList();
        var parts = new List<Section>();
        int top = 0;
        while (section.HeightTwips - top > room)
        {
            int cut = top + room;
            while (printed.Where(o => o.Bounds.Top < cut && o.Bounds.Top + o.Bounds.Height > cut).ToList() is { Count: > 0 } across)
            {
                if (across.Any(o => o is ShapeObject || !o.Format.KeepTogether))
                    return [section];
                cut = across.Min(o => o.Bounds.Top);
            }
            // Nothing below it, only blank room is left.
            var below = printed.Where(o => o.Bounds.Top >= cut).ToList();
            if (below.Count == 0)
                break;
            if (printed.Any(o => o.Bounds.Top >= top && o.Bounds.Top < cut))
            {
                parts.Add(section.Part(top, cut));
                top = cut;
                continue;
            }
            // Nothing above it: a later page starts with the next object, and an object longer than
            // a page itself is left to run over.
            int next = below.Min(o => o.Bounds.Top);
            if (top == 0 || next == top)
                return [section];
            top = next;
        }
        if (parts.Count == 0)
            return [section];
        parts.Add(section.Part(top, section.HeightTwips));
        _startsPage.UnionWith(parts.Skip(1));
        return parts;
    }

    // A main report set to Suppress Printing If No Records prints nothing when it has no
    // records: the Crystal runtime exports such a report with no rows as one blank page, with
    // none of its report header, page header or page footer, where a report without the
    // option prints its headers and the pass over its sections. So everything in the body,
    // page header and page footer is hidden while the main dataset has no rows.
    private static string HiddenWithoutRecords(string rdl)
    {
        System.Xml.Linq.XNamespace ns = RdlNs;
        var doc = System.Xml.Linq.XDocument.Parse(rdl, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        var root = doc.Root;
        if (root?.Element(ns + "DataSets")?.Elements(ns + "DataSet")
                .Any(d => d.Attribute("Name")?.Value == "DataSet1") != true)
            return rdl;
        var items = new[]
            {
                root.Element(ns + "Body"), root.Element(ns + "PageHeader"), root.Element(ns + "PageFooter")
            }
            .Select(band => band?.Element(ns + "ReportItems")).OfType<System.Xml.Linq.XElement>()
            .SelectMany(ri => ri.Elements()).ToList();
        if (items.Count == 0) return rdl;
        foreach (var item in items)
        {
            var visibility = item.Element(ns + "Visibility");
            var hidden = visibility?.Element(ns + "Hidden");
            string? either = EitherHidden(hidden?.Value.Trim(), "=CountRows(\"DataSet1\") = 0");
            if (visibility is null)
                item.Add(visibility = new System.Xml.Linq.XElement(ns + "Visibility"));
            if (hidden is null)
                visibility.AddFirst(hidden = new System.Xml.Linq.XElement(ns + "Hidden"));
            hidden.Value = either!;
        }
        return doc.Declaration + doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
    }

    // Whether this report is a subreport placed in its parent's page footer.
    private bool PrintsInAPageFooter(ReportDefinition report) =>
        Root is not null && Root.Sections.Any(s => s.Type == SectionType.PageFooter
            && s.Objects.OfType<SubreportObject>().Any(o => ReferenceEquals(o.Report, report)));

    // A subreport's PageNumber and TotalPageCount are its own, not its parent's, and one in a
    // page footer prints its first page and no more (see FirstPageOnly): both are 1 there. On
    // the first of a receipt's two pages, the lines its footer subreport prints "on the last
    // page" (TotalPageCount = PageNumber) print, as they do on the second. The engine's page
    // globals are the whole document's, which hid them on every page but the last.
    private static string OwnPageNumbers(string rdl) =>
        rdl.Replace("Globals!PageNumber", "1").Replace("Globals!TotalPages", "1");

    /// <summary>
    /// Every Next and Previous an expression in a table reads, scoped to that table (see
    /// ScopeRecordFunctions), and the calculated fields a group's page break reads
    /// (see WriteGroupPageBreaks) added to the DataSet, scoped to the table the break is in.
    /// </summary>
    private string ScopeRecordFunctionsInTables(string rdl)
    {
        if (!ContainsRecordFunction(rdl) && _recordPositionFields.Count == 0) return rdl;
        var tags = new System.Text.RegularExpressions.Regex(@"<Table Name=""([^""]+)""|</Table>");
        var expressionText = new System.Text.RegularExpressions.Regex(@">=([^<]*)<");
        var fieldTables = new Dictionary<string, string>();
        var tables = new Stack<string>();
        var sb = new StringBuilder(rdl.Length + 256);
        int last = 0;
        void Segment(int end)
        {
            string text = rdl[last..end];
            if (tables.Count > 0)
            {
                text = expressionText.Replace(text, m => ">=" + ScopeRecordFunctions(m.Groups[1].Value, tables.Peek()) + "<");
                foreach (string field in _recordPositionFields.Keys)
                    if (text.Contains($"Fields!{field}.Value", StringComparison.Ordinal))
                        fieldTables.TryAdd(field, tables.Peek());
            }
            sb.Append(text);
            last = end;
        }
        foreach (System.Text.RegularExpressions.Match m in tags.Matches(rdl))
        {
            Segment(m.Index);
            if (m.Groups[1].Success) tables.Push(m.Groups[1].Value);
            else if (tables.Count > 0) tables.Pop();
        }
        Segment(rdl.Length);
        rdl = sb.ToString();

        int fieldsEnd = rdl.IndexOf("</Fields>", StringComparison.Ordinal);
        if (fieldTables.Count == 0 || fieldsEnd < 0) return rdl;
        var fields = new StringBuilder();
        foreach (var (field, table) in fieldTables)
            fields.Append($"<Field Name=\"{field}\"><Value>")
                .Append(System.Security.SecurityElement.Escape(ScopeRecordFunctions(_recordPositionFields[field], table)))
                .Append("</Value></Field>");
        return rdl.Insert(fieldsEnd, fields.ToString());
    }

    /// <summary>
    /// A report that reads no table is written with no data region (see WriteBody), and a
    /// Fields! reference resolves only inside one, so a formula placed in its body or page
    /// bands fails to compile ("Field not found"). Such a formula can only depend on
    /// parameters, constants and other formulas, so its own expression stands in for the
    /// reference, repeated until no formula reference is left (bounded, against a cycle).
    /// The DataSets block is left alone: the calculated fields there are still correct.
    /// </summary>
    private string InlineFormulasOutsideDataRegions(string rdl)
    {
        if (_formulaExpressions.Count == 0) return rdl;
        int dataSetsEnd = rdl.IndexOf("</DataSets>", StringComparison.Ordinal);
        if (dataSetsEnd < 0) return rdl;
        dataSetsEnd += "</DataSets>".Length;
        string head = rdl[..dataSetsEnd];
        string rest = rdl[dataSetsEnd..];

        var reference = new System.Text.RegularExpressions.Regex(@"Fields!([A-Za-z_][A-Za-z0-9_]*)\.Value");
        for (int pass = 0; pass < 8; pass++)
        {
            bool changed = false;
            rest = reference.Replace(rest, m =>
            {
                if (!_formulaExpressions.TryGetValue(m.Groups[1].Value, out string? expr)) return m.Value;
                changed = true;
                string inner = expr.StartsWith('=') ? expr[1..] : expr;
                // Value elements are XML text: the expression goes in escaped, as the writer would.
                return "(" + System.Security.SecurityElement.Escape(inner) + ")";
            });
            if (!changed) break;
        }
        return head + rest;
    }

    /// <summary>
    /// Whether a formula's expression reads no data: it refers to no field but formulas that
    /// read none either, and counts no rows. Parameters, the page numbers and constants are
    /// all it can use, and it means the same anywhere, a page band included.
    /// </summary>
    private bool IsDataFreeFormula(string name, HashSet<string> visiting)
    {
        if (!_formulaExpressions.TryGetValue(name, out string? expr) || !visiting.Add(name))
            return false;
        if (expr.Contains("RowNumber(", StringComparison.Ordinal) || expr.Contains("RunningValue(", StringComparison.Ordinal)
            || expr.Contains("CountRows(", StringComparison.Ordinal))
        {
            visiting.Remove(name);
            return false;
        }
        // visiting holds the formulas being looked through, against a cycle; one read twice
        // (PageXofY reads X_Language in every case) is looked through twice.
        bool dataFree = FieldReference.Matches(expr).All(m => IsDataFreeFormula(m.Groups[1].Value, visiting));
        visiting.Remove(name);
        return dataFree;
    }

    /// <summary>
    /// A page header or footer is outside every data region, where a Fields! reference does
    /// not resolve. The formulas left there are the ones that read no data (see
    /// IsScopeFreeSpecialField), so each one's own expression stands in for its reference,
    /// as in a report that reads no table (InlineFormulasOutsideDataRegions).
    /// </summary>
    private string InlineFormulasInPageBands(string rdl)
    {
        foreach (string band in new[] { "PageHeader", "PageFooter" })
        {
            int start = rdl.IndexOf($"<{band}>", StringComparison.Ordinal);
            int end = start < 0 ? -1 : rdl.IndexOf($"</{band}>", start, StringComparison.Ordinal);
            if (end < 0) continue;
            string part = rdl[start..end];
            for (int pass = 0; pass < 8; pass++)
            {
                bool changed = false;
                part = FieldReference.Replace(part, m =>
                {
                    if (!IsDataFreeFormula(m.Groups[1].Value, []) || !_formulaExpressions.TryGetValue(m.Groups[1].Value, out string? expr))
                        return m.Value;
                    changed = true;
                    string inner = expr.StartsWith('=') ? expr[1..] : expr;
                    return "(" + System.Security.SecurityElement.Escape(inner) + ")";
                });
                if (!changed) break;
            }
            rdl = rdl[..start] + part + rdl[end..];
        }
        return rdl;
    }

    private void WriteReport(XmlWriter w, ReportDefinition report)
    {
        w.WriteStartElement("Report", RdlNs);
        w.WriteElementString("Description", RdlNs, Description ?? report.ReportTitle);
        w.WriteElementString("Author", RdlNs, report.Author);
        w.WriteElementString("Name", RdlNs, SanitizeName(report.ReportTitle));
        // ReportDefinition.Language carries the number separators the file records, and it
        // used to go out here, as RDL's report-level <Language>. That is too broad a place
        // for it. RDL's report Language is the whole report's culture, and it takes dates
        // with it: a report whose numbers use "," and "." was declared en-US, and every date
        // in it that Crystal leaves to the rendering machine was then rendered US-style.
        //
        // Country-Region-Sort is the measured case. Its print date is Format(ExecutionTime,
        // "d") - the machine's own short date pattern, which is what Crystal prints there -
        // and the real engine renders "2026-08-28" on this box while we rendered "9/11/2026"
        // from the same run. Neither number nor separator was involved.
        //
        // So the separators now go on the styles that actually need them and nowhere else,
        // and the report names no culture at all. With none named the engine falls back to
        // CultureInfo.CurrentCulture - Report.EvalLanguage - which is the machine, which is
        // what Crystal defers to. The two agree by deferring rather than by both being told.
        _separatorCulture = string.IsNullOrEmpty(report.Language) ? null : report.Language;

        // Crystal sets text with the font's pair kerning: "Taxes" and "Total" close up by a
        // tenth of an em in Arial, and a space before "A" is shorter. Its words were each that
        // much to the left of ours, a line's drift growing with its pairs.
        w.WriteStartElement("Custom", RdlNs);
        w.WriteElementString("Kerning", RdlNs, "true");
        // But no pair beside a full stop or a comma: Crystal closes up "Te" and "To" on a line and
        // leaves "F." and "r," at their glyphs' own advances, and measures its lines so too
        // (GdiKerning.MeasuredPixels). The fax number after a letterhead's "F." printed a pair's
        // kerning left of Crystal's, and everything after it on the line.
        w.WriteElementString("UnkernedCharacters", RdlNs, ".,");
        // Crystal prints nothing in the page's margins: a rule, fill or text that reaches past
        // them is cut at their edge, on all four sides. A title rule laid out for a wider page
        // ended at the right margin where the engine ran it on to the edge of the paper, and a
        // border on an object at the left edge of its section loses the part outside it.
        w.WriteElementString("ClipToMargins", RdlNs, "true");
        // Crystal's dashes come every 16pt: 12pt long on the 1pt line it draws a border with, 11pt
        // on a hairline. The engine's own come every 9pt.
        if (MayDrawDashes(report))
        {
            w.WriteElementString("DashPattern", RdlNs, "12 4");
            w.WriteElementString("HairlineDashPattern", RdlNs, "11 5");
        }
        // Details printed Across then Down fill a line of the body's columns, one to a column,
        // before stepping down to the next line (see BodyColumns).
        if (BodyColumns(report) is ({ DownThenAcross: false }, _))
            w.WriteElementString("ColumnDirection", RdlNs, "AcrossThenDown");
        // Details in columns start every column level with the first, under the report header
        // and anything else above the details on the page. A column of the body starts at the
        // top of the page's body unless the report asks otherwise: a sheet of labels under empty
        // report and page headers printed its second column their height above its first.
        // Across then Down steps down a line at a time from where the details start, so only
        // the columns that fill down then across need it.
        if (BodyColumns(report) is ({ DownThenAcross: true }, _))
            w.WriteElementString("ColumnsStartLevel", RdlNs, "true");
        w.WriteEndElement();

        WritePage(w, report.Page, BodyColumns(report));
        WriteDataSources(w, report.DataSources);
        WriteDataSets(w, report);
        WriteEmbeddedImages(w, report);
        WriteReportParameters(w, report);
        var sectionsConsumedByTable = WriteBody(w, report);
        WritePageHeader(w, report, sectionsConsumedByTable);
        WritePageFooter(w, report, sectionsConsumedByTable);

        w.WriteEndElement(); // Report
    }

    /// <summary>
    /// How far Crystal draws a page above where its twips put it: the part of the page
    /// height that is not a whole number of points, in twips (0-19).
    ///
    /// Crystal lays a page out at its true height, anchors it from the bottom, and writes
    /// the page box truncated to whole points. On a page of whole points - Letter's 792 -
    /// that changes nothing. On A4's 841.8pt the box is 841 and everything, header to
    /// footer, lands 0.8pt higher than its twips say. That is boyum__SampleReport's
    /// constant offset, which a margin, a bound or a row pitch could not explain because
    /// the page number at the foot of the page was out by the same amount as the title at
    /// its head.
    ///
    /// Measured with Crystal's own PDFs against its own geometry, so it does not depend on
    /// this converter: the distance from a page-footer object's top to its text's top is
    /// +2.51pt on 26 whole-point pages, and SampleReport's (841.80) is +1.71, which is 2.51
    /// less its 0.80 to the hundredth. The Boyum footers of one design (Arial 8, a 240-twip
    /// box) sit 0.50pt apart between 595.20pt pages and 841.70pt ones - 0.50 being the
    /// difference in their fractions.
    ///
    /// This engine truncates the box the same way but places everything from the top, so
    /// the emulation is to lay the page out on the truncated height and lift the top margin
    /// by the fraction: every top-anchored position rises by it, the page footer rises with
    /// the shorter page, and the body keeps its height, so pagination does not change.
    /// </summary>
    private static int PageHeightFractionTwips(PageLayout page) => page.HeightTwips % 20;

    /// <summary>
    /// A whole number of points, written so that it survives the engine as that number.
    ///
    /// The engine holds a size as whole parts of 1/2540in (RSize) and takes the PDF page box
    /// from it with a truncating cast. Most whole-point heights are not a whole number of
    /// parts, and the nearest part can fall just short: 595pt becomes 20,990 parts, which is
    /// 594.992pt, and the box comes out 594. That is A4 landscape, 44 public reports, and it
    /// would put a page 1pt shorter than Crystal's. So the height is written as the first
    /// part at or above it - 20,991 parts, 595.0205pt - which truncates to the number meant
    /// and is 0.02pt of layout nothing can see. A height the engine's own rounding already
    /// keeps whole - Letter's 792 and 612, A4's 841 - is written exactly as before.
    /// </summary>
    private static string WholePointsForEngine(int points)
    {
        const double PartsPerPoint = 2540.0 / 72.0;
        if (Math.Round(points * PartsPerPoint) / PartsPerPoint >= points - 1e-9)
            return $"{points}pt";
        double parts = Math.Ceiling(points * PartsPerPoint);
        return $"{(parts / PartsPerPoint).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture)}pt";
    }

    /// <summary>
    /// The details' multiple-column layout as the body's columns, and how many fit across the
    /// page; null when the details print one to the page's width. Crystal puts as many
    /// details side by side as fit between the margins, each its detail width apart from the
    /// next by the horizontal gap. Printed Down then Across, it fills a column to the foot of
    /// the page before starting the next, which is how an RDL body's columns flow: a sheet of
    /// labels came out one label per row down the left edge, the second column's labels on
    /// the pages after. Printed Across then Down, it fills a line of cells left to right
    /// before stepping down, which the report asks of the engine with its ColumnDirection: a
    /// sheet of three-across labels printed one label to a line down the left edge. Across
    /// then Down steps down by the cell's height, and with none given (0) Crystal prints the
    /// details one to a line across the page, as before: two reports set for 4in cells Across
    /// then Down with no height print each record on a full-width line of its own. A
    /// subreport prints in its frame, not on pages of its own, so it is left as it was.
    /// </summary>
    private (DetailColumns Layout, int Count)? BodyColumns(ReportDefinition report) =>
        DetailCells(report) is var (layout, count) && (layout.DownThenAcross || layout.HeightTwips > 0)
            ? (layout, count) : null;

    /// <summary>
    /// The cell each detail prints in when the details are formatted with multiple columns,
    /// whichever way they are printed, and how many fit across the page; null when they print
    /// one to the page's width. Crystal steps from one row of cells to the next by the cell's
    /// height and the vertical gap, however much less the details' sections need: a sheet of
    /// one-inch labels from a section five sixths of an inch tall printed each label a sixth
    /// of an inch higher than the one before, the fourth one across the edge of its label.
    /// </summary>
    private (DetailColumns Layout, int Count)? DetailCells(ReportDefinition report)
    {
        if (report.DetailColumns is not { } layout || (Root is not null && !ReferenceEquals(Root, report)))
            return null;
        int printable = report.Page.WidthTwips - report.Page.LeftMarginTwips - report.Page.RightMarginTwips;
        int count = (printable + layout.HorizontalGapTwips) / (layout.WidthTwips + layout.HorizontalGapTwips);
        return count > 1 ? (layout, count) : null;
    }

    private void WritePage(XmlWriter w, PageLayout page, (DetailColumns Layout, int Count)? columns = null)
    {
        int fraction = PageHeightFractionTwips(page);
        w.WriteElementString("PageHeight", RdlNs, WholePointsForEngine((page.HeightTwips - fraction) / 20));
        w.WriteElementString("PageWidth", RdlNs, TwipsToRdl(page.WidthTwips));
        w.WriteElementString("TopMargin", RdlNs, TwipsToRdl(Math.Max(0, page.TopMarginTwips - fraction)));
        w.WriteElementString("BottomMargin", RdlNs, TwipsToRdl(page.BottomMarginTwips));
        w.WriteElementString("LeftMargin", RdlNs, TwipsToRdl(page.LeftMarginTwips));
        w.WriteElementString("RightMargin", RdlNs, TwipsToRdl(page.RightMarginTwips));
        // The body width. Without it the engine warns ("Width not specified for report,"
        // 3,058 times across the corpus) and assumes the full page, so body content is
        // allowed to run underneath the margins instead of being wrapped or paginated at
        // the printable edge. Crystal has no equivalent field - its sections are page
        // width less the margins by construction - so that is what is written here.
        // With the details in columns the body is one column wide: the engine starts each
        // column that width and the column spacing to the right of the one before.
        int bodyWidth = columns is { } c ? c.Layout.WidthTwips : page.WidthTwips - page.LeftMarginTwips - page.RightMarginTwips;
        w.WriteElementString("Width", RdlNs, TwipsToRdl(bodyWidth > 0 ? bodyWidth : page.WidthTwips));
    }

    private void WriteDataSources(XmlWriter w, List<DataSource> sources)
    {
        if (sources.Count == 0)
        {
            // Emit a placeholder DataSource that the report author can fill in
            w.WriteStartElement("DataSources", RdlNs);
            w.WriteStartElement("DataSource", RdlNs);
            w.WriteAttributeString("Name", "DataSource1");
            w.WriteStartElement("ConnectionProperties", RdlNs);
            w.WriteElementString("DataProvider", RdlNs, "SQL");
            w.WriteElementString("ConnectString", RdlNs, "");
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement();
            return;
        }

        w.WriteStartElement("DataSources", RdlNs);
        foreach (var ds in sources)
        {
            w.WriteStartElement("DataSource", RdlNs);
            w.WriteAttributeString("Name", SanitizeName(ds.Name));
            w.WriteStartElement("ConnectionProperties", RdlNs);
            w.WriteElementString("DataProvider", RdlNs, MapDataSourceKind(ds.Kind));
            // The element is required by the engine even when empty (ConnectionProperties).
            w.WriteElementString("ConnectString", RdlNs,
                OmitConnections ? "" :
                ds.OdbcDsn != null ? $"DSN={ds.OdbcDsn}" :
                ds.ServerName != null ? $"Data Source={ds.ServerName};Initial Catalog={ds.DatabaseName}" : "");
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    // The calculated field a per-record page break groups the details on.
    private const string DetailRowFieldName = "CrystalDetailRow";

    /// <summary>
    /// Whether the details break the page around every record, and the condition the break
    /// after a record waits on. Crystal puts "New Page Before/After" on the Details section;
    /// RDL puts page breaks on a Grouping, and a Details grouping prints one row per group, so
    /// a per-record break needs a key that differs on every record - a calculated row number
    /// (DetailRowFieldName) - or records sharing a value would fold into one. Crystal starts
    /// the new page straight after the record, before the footers of the groups it closes, and
    /// after the last record too, where PageBreakAtEnd breaks. A New Page After formula takes
    /// the place of the checkbox and becomes the break's PageBreakCondition, tested on the
    /// record: one that reads only a parameter breaks after every record or none, and a
    /// receipt's "RecordNumber = 18" reads the calculated row number, as the engine allows no
    /// RowNumber in a Grouping. A formula that does not translate, or needs another aggregate,
    /// leaves the details without the break: breaking on every record would be wrong for
    /// "every 18th record". A New Page Before formula is not expressed, and the one condition
    /// would gate both breaks, so it is left out with a break before. A suppressed section's
    /// own options do not apply.
    /// </summary>
    private static (bool Before, bool After, string? AfterCondition) DetailPageBreaks(ReportDefinition report)
    {
        var shown = report.Sections.Where(s => s.Type == SectionType.Details && !s.Suppress).ToList();
        bool before = shown.Any(s => s.NewPageBefore && s.NewPageBeforeFormula is null);
        if (shown.Any(s => s.NewPageAfter && s.NewPageAfterFormula is null))
            return (before, true, null);
        if (before)
            return (true, false, null);
        string? condition = shown
            .Select(s => TranspileNewPageAfterFormula(s.NewPageAfterFormula, report)?
                .Replace("RowNumber(Nothing)", $"Fields!{DetailRowFieldName}.Value"))
            .FirstOrDefault(e => e is not null && !ContainsAggregateCall(e));
        return (false, condition is not null, condition);
    }

    /// <summary>
    /// The condition for Crystal's "New Page After N Visible Records" on the Details area, to
    /// gate a page break at the start of each record, or null when the report has none. Crystal
    /// counts the records that print, across groups, and starts a new page before the one
    /// after every Nth; the footers that close the Nth record's groups stay on its page, and
    /// it starts no page after the last record. N is the area's formula when it has one - a
    /// receipt's is a parameter, the number of lines its page holds - and its count otherwise;
    /// 0 is no break. Records that a formula suppresses do not count, which a row number cannot
    /// follow, so such a report is left without the break, as is one whose details never print.
    /// The break comes before a record, so a group header opening there would be left at the
    /// foot of the old page, where Crystal starts the new page with it: a report whose group
    /// headers print takes RecordsPerPageDetailCondition instead. Crystal counts afresh on each
    /// page, which the record number does as long as a page holds N records, the case the
    /// setting is for.
    /// </summary>
    private static string? DetailRecordsPerPageCondition(ReportDefinition report)
    {
        if (GroupHeadersPrint(report) || RecordsPerPage(report) is not { } n)
            return null;
        return "=" + RecordsPerPageBoundary(n, $"Fields!{DetailRowFieldName}.Value");
    }

    private static bool GroupHeadersPrint(ReportDefinition report) =>
        report.Sections.Any(s => s.Type == SectionType.GroupHeader && !AlwaysSuppressed(s) && s.HeightTwips > 0);

    // Whether the record whose number is row comes after every Nth.
    private static string RecordsPerPageBoundary(string n, string row) => int.TryParse(n, out _)
        ? $"{row} > 1 And ({row} - 1) Mod {n} = 0"
        : $"({n}) >= 1 And {row} > 1 And ({row} - 1) Mod IIf(({n}) >= 1, ({n}), 1) = 0";

    /// <summary>
    /// The break for New Page After N Visible Records on the details where the report's group
    /// headers print, or null. Crystal counts the records across groups there too, and where
    /// the record after the Nth opens a group, the new page starts with that group's header:
    /// the header does not stay behind at the foot of the old page. The runtime prints two
    /// groups of three, three records a page, as "H 1 2 3 F / H 4 5 6 F", and four groups of
    /// four, four a page, a group to a page. The footers that close the Nth record's groups
    /// stay on its page. So the break is before the record where it opens no group, and before
    /// the outermost group it opens otherwise (RecordsPerPageGroupBreak), each read from the
    /// record's place in the table. Only where every level's own break can share the group's
    /// one condition (OwnBreakBeforeGroup); otherwise the details are left without the break.
    /// </summary>
    private string? RecordsPerPageDetailCondition(ReportDefinition report)
    {
        if (DetailRecordsPerPageCondition(report) is { } plain)
            return plain;
        if (!RecordsPerPageAcrossGroups(report, out string? n))
            return null;
        const string field = "CrystalNewPageRecord";
        _recordPositionFields[field] = $"={RecordsPerPageBoundary(n!, "RowNumber(Nothing)")} And Not ({OpensAGroup(report, report.Groups.Count)})";
        return $"=Fields!{field}.Value";
    }

    // The condition for New Page After N Visible Records on group level gi's break before, or
    // null (see RecordsPerPageDetailCondition): the record that opens the group comes after
    // every Nth, and opens no group outside this one, whose break comes first.
    private static string? RecordsPerPageGroupBreak(ReportDefinition report, int gi)
    {
        if (!RecordsPerPageAcrossGroups(report, out string? n))
            return null;
        string boundary = RecordsPerPageBoundary(n!, "RowNumber(Nothing)");
        return gi == 0 ? boundary : $"{boundary} And Not ({OpensAGroup(report, gi)})";
    }

    private static bool RecordsPerPageAcrossGroups(ReportDefinition report, out string? n)
    {
        n = null;
        // Records whose details never print are not visible records: no page is counted out.
        if (report.Groups.Count == 0 || !GroupHeadersPrint(report) || RecordsPerPage(report) is not { } count
            || report.Sections.Where(s => s.Type == SectionType.Details).All(s => NeverPrints(s, report)))
            return false;
        for (int gi = 0; gi < report.Groups.Count; gi++)
            if (OwnBreakBeforeGroup(report, gi) is null)
                return false;
        n = count;
        return true;
    }

    // Whether the current record opens an instance of any of the outermost levels groups: a
    // key differs from the record's before, in the table's order (Previous is scoped to it).
    private static string OpensAGroup(ReportDefinition report, int levels) =>
        string.Join(" Or ", Enumerable.Range(0, levels).SelectMany(gi =>
        {
            var grp = report.Groups[gi];
            var keys = new List<string>();
            if (GroupsByRun(report, grp))
                keys.Add($"Fields!{GroupRunField(grp.Level)}.Value");
            keys.Add(DatePartGroupExpression($"Fields!{GroupFieldName(grp)}.Value", grp.Condition).TrimStart('='));
            return keys.Select(k => $"Previous({k}) <> {k}");
        }));

    /// <summary>
    /// A group level's own break as a condition on a break before the group, for the records-
    /// per-page break to share it: (false, null) for none, (false, condition) for one, (true,
    /// null) where the level starts every group on a page anyway, and null where it cannot be
    /// shared. New Page After on the footer is the next group's break before where its formula
    /// reads nothing of the record (a parameter, a summary over the whole report): read on any
    /// record, it is the same.
    /// </summary>
    private static (bool Moot, string? Condition)? OwnBreakBeforeGroup(ReportDefinition report, int gi)
    {
        var (before, after, condition, source) = GroupPageBreaks(report, gi);
        if (!before && !after)
            return (false, null);
        string? usable = condition is null ? null
            : !ContainsAggregateCall(condition) || ReadsOnlyRecordPosition(condition) ? condition
            : ReportWideCondition(condition, source);
        if (usable is null)
            return (true, null);
        if (before)
            return (false, usable[1..]);
        string rest = ReportWideSummary.Replace(usable, "0");
        return rest.Contains("Fields!", StringComparison.Ordinal) || ContainsAggregateCall(rest)
            ? null
            : (false, $"RowNumber(Nothing) > 1 And ({usable[1..]})");
    }

    // An aggregate over the whole report's records, as ReportWideCondition writes one.
    private static readonly System.Text.RegularExpressions.Regex ReportWideSummary =
        new(@"\b(Sum|Avg|Min|Max|Count|CountDistinct|StDev|StDevP|Var|VarP)\([^()]*, ""DataSet1""\)");

    private static readonly System.Text.RegularExpressions.Regex CrystalSummaryCall =
        new(@"\b(Sum|Average|Maximum|Minimum|Count|DistinctCount|StdDev|PopulationStdDev|Variance|PopulationVariance)\s*\(",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex RdlSummaryCall =
        new(@"\b(Sum|Avg|Min|Max|Count|CountDistinct|StDev|StDevP|Var|VarP)\(");

    /// <summary>
    /// A page-break condition whose summaries are over the whole report, each scoped to the
    /// DataSet so a calculated field can hold it, or null. In a formula, a summary that names
    /// no group - Count({x}) - is the report's grand total, the same on every record: the
    /// runtime breaks after every group of a twelve-record report for "Count({x}) > 11" on
    /// the group footer, and after none for "= 3", three being a group's count. Only where
    /// every summary in the formula names no group (one with a group condition is that
    /// group's) and nothing else needs an aggregate.
    /// </summary>
    private static string? ReportWideCondition(string expr, string? crystalFormula)
    {
        if (crystalFormula is null || CrystalSummaryCall.Matches(crystalFormula).Count == 0
            || CrystalSummaryCall.Matches(crystalFormula).Any(m => HasSecondArgument(crystalFormula, m.Index + m.Length - 1)))
            return null;
        var sb = new StringBuilder(expr.Length + 32);
        int last = 0;
        foreach (System.Text.RegularExpressions.Match m in RdlSummaryCall.Matches(expr))
        {
            int open = m.Index + m.Length - 1;
            if (m.Index < last || InStringLiteral(expr, m.Index) || HasSecondArgument(expr, open)) return null;
            int close = ClosingParenthesis(expr, open);
            if (close < 0) return null;
            sb.Append(expr, last, close - last).Append(", \"DataSet1\"");
            last = close;
        }
        string scoped = sb.Append(expr, last, expr.Length - last).ToString();
        return ReadsOnlyRecordPosition(ReportWideSummary.Replace(scoped, "0")) ? scoped : null;
    }

    private static int ClosingParenthesis(string expr, int open)
    {
        bool quoted = false;
        for (int i = open, depth = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (c == '"') quoted = !quoted;
            else if (quoted) continue;
            else if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return i;
        }
        return -1;
    }

    // Whether the call whose parenthesis opens at open has a second argument.
    private static bool HasSecondArgument(string expr, int open)
    {
        bool quoted = false;
        for (int i = open, depth = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (c == '"') quoted = !quoted;
            else if (quoted) continue;
            else if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}' && --depth == 0) return false;
            else if (c == ',' && depth == 1) return true;
        }
        return false;
    }

    // N for New Page After N Visible Records on the details, or null for no break (see
    // DetailRecordsPerPageCondition).
    private static string? RecordsPerPage(ReportDefinition report)
    {
        var details = report.Sections.Where(s => s.Type == SectionType.Details).ToList();
        var shown = details.Where(s => !AlwaysSuppressed(s)).ToList();
        if (shown.Count == 0
            || shown.Any(s => TranspileSuppressFormula(s.SuppressFormula, report) is not null))
            return null;
        string? n;
        if (details[0].NewPageAfterRecordsFormula is { } formula)
        {
            string? expr = TranspileSectionFormula(formula, "SectionNewPageAfterRecords", report);
            if (expr is null || !expr.StartsWith('=') || ContainsAggregateCall(expr)) return null;
            n = expr[1..].Trim();
            if (int.TryParse(n, out int fixedN)) n = fixedN > 0 ? fixedN.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        }
        else
        {
            n = details[0].NewPageAfterRecords > 0
                ? details[0].NewPageAfterRecords.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }
        return n;
    }

    // A selection formula that is a Boolean column alone, or Not one ("{Region.Active}"):
    // Crystal keeps the records it is True for, as it does any other selection.
    private bool IsBooleanColumnTest(string expression, List<DatabaseField> dbFields)
    {
        var m = System.Text.RegularExpressions.Regex.Match(expression.Trim(),
            @"^\(*\s*(?:Not\s*\(*\s*)?Fields!(\w+)\.Value\s*\)*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success && dbFields.Any(f => f.DataType == "Boolean"
            && string.Equals(OwnColumn(f.TableName, f.ColumnName) ?? ColumnFieldName(f), m.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
    }

    private void WriteDataSets(XmlWriter w, ReportDefinition report)
    {
        var ds = report.DataSources.FirstOrDefault() ?? new DataSource { Name = "DataSource1" };
        string dsName = SanitizeName(ds.Name.Length > 0 ? ds.Name : "DataSource1");

        w.WriteStartElement("DataSets", RdlNs);
        w.WriteStartElement("DataSet", RdlNs);
        w.WriteAttributeString("Name", "DataSet1");

        w.WriteStartElement("Query", RdlNs);
        w.WriteElementString("DataSourceName", RdlNs, dsName);
        string commandText = ds.SqlQuery ?? BuildSelectFromTables(ds, report);
        // A file whose QESession did not decode has no table list; fall back to the fields.
        if (commandText == "SELECT * FROM <TableName>")
            commandText = BuildSelectFromFields(report.Fields.OfType<DatabaseField>().ToList());
        w.WriteElementString("CommandText", RdlNs, commandText);
        w.WriteEndElement(); // Query

        var dbFields = report.Fields.OfType<DatabaseField>().ToList();
        var formulaFields = report.Fields.OfType<FormulaField>().ToList();
        var runningTotals = report.Fields.OfType<RunningTotalField>().ToList();

        if (dbFields.Count > 0 || formulaFields.Count > 0 || runningTotals.Count > 0)
        {
            // Every <Field Name> written below, so no name is emitted twice.
            var emittedFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            w.WriteStartElement("Fields", RdlNs);
            var storedNames = report.ConvertDatabaseNulls
                ? StoredValueFieldNames(report, dbFields)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in dbFields)
            {
                // RDL has no duplicate <Field Name>, and the engine reports one as
                // "Field X has duplicates" and then drops all but the first - so a
                // duplicate is silent data loss rather than a cosmetic problem. Names
                // collide here for two reasons: real columns from different tables that
                // differ only in case (the engine matches names case-insensitively, so
                // it cannot tell them apart either), and Crystal format hooks, which the
                // parser filters. Neither can be represented twice; keep the first. A column a
                // group reads from the second table has a field of its own (GroupedColumns),
                // written as the first table's is.
                string name = ColumnFieldName(f);
                string? grouped = null;
                bool ownField = s_groupedColumns is not null
                    && s_groupedColumns.TryGetValue($"{f.TableName}.{f.ColumnName}", out grouped);
                if (ownField) name = grouped!;
                if (!emittedFieldNames.Add(name)) continue;
                if (storedNames.TryGetValue(ColumnFieldName(f), out string? stored)
                    && NullDefaultLiteral(f.DataType) is { } nullDefault)
                {
                    // Where the report converts database nulls, Crystal reads a null as its
                    // type's default wherever the field is read: in a formula, on the page and
                    // in a summary, so IsNull is False, a null number prints 0.00 and a count
                    // or average takes it as a value. A record with no match across an outer
                    // join reads the same way. The column is read under another name and the
                    // field the report uses gives the default in place of a null. A date
                    // converts to a date Crystal prints blank, as a null prints here, and is
                    // left alone. The engine reads a null number as NaN, which IsNothing does
                    // not take for a null but a comparison with Nothing does.
                    if (ownField) stored = name + "_Stored";
                    emittedFieldNames.Add(stored);
                    w.WriteStartElement("Field", RdlNs);
                    w.WriteAttributeString("Name", stored);
                    w.WriteElementString("DataField", RdlNs, QualifiedDataField(f));
                    if (RdlFieldTypeName(f.DataType) is string storedType)
                        w.WriteElementString("TypeName", RdlNs, storedType);
                    w.WriteEndElement();
                    w.WriteStartElement("Field", RdlNs);
                    w.WriteAttributeString("Name", name);
                    w.WriteElementString("Value", RdlNs,
                        $"=IIf(Fields!{stored}.Value <> Nothing, Fields!{stored}.Value, {nullDefault})");
                    w.WriteEndElement();
                    continue;
                }
                w.WriteStartElement("Field", RdlNs);
                w.WriteAttributeString("Name", name);
                // The DataField is the column the engine reads from the pushed table, and it
                // is qualified by table ("Orders.Customer ID") when the field's table is
                // known: a report joined in memory from per-table data names every column
                // that way, so two tables sharing a column name stay apart. A caller that
                // pushes one pre-joined table with bare column names still works: the
                // engine's RenderPrep adds the qualified columns before pushing.
                w.WriteElementString("DataField", RdlNs, QualifiedDataField(f));
                // Field.Type defaults to String when no TypeName is given (confirmed in
                // the engine's own Field.cs) — without this, a date/time column's real
                // runtime type never reaches the expression parser's per-argument type
                // inference (Parser.cs: GetTypeCode() on each arg), so a strongly-typed
                // function overload like Month(DateTime) never matches a call on that
                // field and fails with "Function Month is not known" even though the
                // method exists and the column genuinely is a date.
                if (RdlFieldTypeName(f.DataType) is string typeName)
                    w.WriteElementString("TypeName", RdlNs, typeName);
                w.WriteEndElement();
            }
            // A top or bottom N group's rank, a column the renderer adds to the data
            // (RptEngine's TableJoiner.AddTopNRanks); see TopNRankField.
            foreach (var g in report.Groups.Where(g => g.TopN is not null))
            {
                string rank = TopNRankField(g.Level);
                if (!emittedFieldNames.Add(rank)) continue;
                w.WriteStartElement("Field", RdlNs);
                w.WriteAttributeString("Name", rank);
                w.WriteElementString("DataField", RdlNs, rank);
                w.WriteElementString("TypeName", RdlNs, "Int32");
                w.WriteEndElement();
            }
            // A group in original order's run, also a column the renderer adds; see GroupRunField.
            foreach (var g in report.Groups.Where(g => GroupsByRun(report, g)))
            {
                string run = GroupRunField(g.Level);
                if (!emittedFieldNames.Add(run)) continue;
                w.WriteStartElement("Field", RdlNs);
                w.WriteAttributeString("Name", run);
                w.WriteElementString("DataField", RdlNs, run);
                w.WriteElementString("TypeName", RdlNs, "Int32");
                w.WriteEndElement();
            }
            // Whether a subreport is blank on a record, also a column the renderer adds; see
            // BlankSubreportField.
            foreach (var (sub, _) in Root is null || ReferenceEquals(Root, report) ? BlankSubreports(report) : [])
            {
                string blank = BlankSubreportField(sub);
                if (!emittedFieldNames.Add(blank)) continue;
                w.WriteStartElement("Field", RdlNs);
                w.WriteAttributeString("Name", blank);
                w.WriteElementString("DataField", RdlNs, blank);
                w.WriteElementString("TypeName", RdlNs, "Int32");
                w.WriteEndElement();
            }
            // A chart level in original order's place among the records, also a column the
            // renderer adds; see ChartOrderField.
            foreach (var chart in report.Sections.SelectMany(s => s.Objects).OfType<ChartObject>())
            {
                for (int level = 0; level < chart.CategoryFields.Count; level++)
                {
                    if (!ChartLevelInRecordOrder(report, chart, level)) continue;
                    string order = ChartOrderField(chart.ChartIndex, level);
                    if (!emittedFieldNames.Add(order)) continue;
                    w.WriteStartElement("Field", RdlNs);
                    w.WriteAttributeString("Name", order);
                    w.WriteElementString("DataField", RdlNs, order);
                    w.WriteElementString("TypeName", RdlNs, "Int32");
                    w.WriteEndElement();
                }
            }
            var dbFieldNames = dbFields.Select(ColumnFieldName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rtFieldNames = runningTotals.Select(f => SanitizeName(f.Name.Length > 0 ? FieldKey(f) : "RunTotal"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var numericFormulaNames = NumericallyUsedFormulaNames(report, formulaFields);
            // Every name this DataSet will actually declare a <Field> for — what a
            // Fields! reference in any of these expressions is allowed to resolve to.
            // Includes the formulas skipped by the collision guards above: those names
            // are still declared, by the database column or running total they collide with.
            var dataSetFieldNames = dbFieldNames
                .Concat(s_groupedColumns?.Values ?? Enumerable.Empty<string>())
                .Concat(rtFieldNames)
                .Concat(formulaFields.Select(f => SanitizeName(f.Name.Length > 0 ? FieldKey(f) : "Formula")))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Columns the engine will treat as text, for the arithmetic coercion below.
            // A column with no RDL TypeName defaults to String there (see the DataField
            // loop above), so "String" and "no type at all" are the same case.
            var stringFieldNames = dbFields
                .Where(f => RdlFieldTypeName(f.DataType) is null)
                .Select(f => OwnColumn(f.TableName, f.ColumnName) ?? ColumnFieldName(f))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Which formulas assign each variable, across the whole report tree.
            var variableWriters = Formula.VariableWriters.Collect(Root ?? report);
            var recordCounters = PrintTimeVariables.RecordCounters(report, variableWriters);
            var carriedStarts = PrintTimeVariables.CarriedStarts(report, variableWriters);
            var pageStarts = PrintTimeVariables.PageStarts(report, variableWriters);
            // What a formula's ToText is given, by the reference it is written as (see
            // FormulaTranspiler.NumericToText). A currency formula is left out: its ToText
            // prints a "$" that two decimals and a grouping do not give.
            var parameters = report.Fields.OfType<ParameterField>().ToList();
            var numericColumns = dbFields.Where(f => IsNumericType(f.DataType))
                .Select(f => $"{f.TableName}.{f.ColumnName}")
                .Concat(formulaFields.Where(f => f.ResultType == "Float64").Select(f => "@" + f.Name.TrimStart('@')))
                .Concat(parameters.Where(p => IsNumericType(p.DataType)).Select(p => "?" + p.Name.TrimStart('?')))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var dateOnlyValues = dbFields.Where(f => f.DateOnly).Select(f => $"{f.TableName}.{f.ColumnName}")
                .Concat(formulaFields.Where(f => f.DateOnly).Select(f => "@" + f.Name.TrimStart('@')))
                .Concat(parameters.Where(p => p.DateOnly).Select(p => "?" + p.Name.TrimStart('?')))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // What each formula reads every time it runs, where the report keeps database nulls
            // and the formula takes them as exceptions, Crystal's default (see NullGuard). The
            // values are written once every formula's reads are known.
            var formulaReads = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var formulaValues = new List<(FormulaField Formula, string Name, string Expr)>();
            Func<string, string?>? CarriedStart(string name)
            {
                var own = carriedStarts.GetValueOrDefault(name);
                var page = pageStarts.TryGetValue(name, out var p) ? p.Starts : null;
                return own is null && page is null ? null : v => own?.GetValueOrDefault(v) ?? page?.GetValueOrDefault(v);
            }
            foreach (var f in formulaFields)
            {
                string safeName = SanitizeName(f.Name.Length > 0 ? FieldKey(f) : "Formula");
                // Same collision rule for running totals as for DB columns below: Crystal
                // reports pair a running total "#X" with a display formula also named "X"
                // (body "{#X} + ...") — emitting both produces duplicate <Field Name="X">
                // entries, the engine drops the *second* (the running total), and the
                // surviving formula then references itself. That's not just wrong: a
                // self-reference inside a compound expression stack-overflows the
                // engine's IsConstant/ConstantOptimization recursion, killing the whole
                // process uncatchably. The RunningValue-bound entry is the real value
                // carrier — keep it, skip the formula.
                if (rtFieldNames.Contains(safeName)) continue;
                // A formula whose name collides with a real database column (common when
                // an author names a formula after the exact column it pulls, e.g. formula
                // "Status" with body "{Header.Status}") would emit a second <Field> with
                // the same Name — RDL doesn't support duplicate Field names, and this one
                // in particular is usually self-referential (its own transpiled Value
                // expression resolves back to "Fields!Status.Value", i.e. itself), so it
                // can never evaluate. The real DataField-bound entry above already covers
                // this name correctly; skip the redundant, broken duplicate.
                if (dbFieldNames.Contains(safeName)) continue;
                if (!emittedFieldNames.Add(safeName)) continue;
                var reads = report.ConvertDatabaseNulls || f.DefaultValuesForNulls ? null : formulaReads[safeName] = [];
                string expr = recordCounters.Contains(f.Name.TrimStart('@'))
                    ? "=RowNumber(Nothing)"
                    : FormulaTranspiler.ToRdlExpression(f,
                        name => variableWriters.TryGetValue(name, out var w) && w.Count == 1 && w.Contains(f),
                        numericColumns.Contains, reads, dateOnlyValues.Contains,
                        CarriedStart(f.Name.TrimStart('@')));
                // Known for a group's first record alone, the value is that record's and no other's.
                if (expr != "=\"\"" && pageStarts.TryGetValue(f.Name.TrimStart('@'), out var onPage) && onPage.Group is int firstOf)
                    expr = $"=IIf(RowNumber(\"Group{firstOf + 1}\") = 1, {expr[1..]}, \"\")";
                // Same self-reference shape as the dup-guard above, minus the DB column:
                // a formula named after the column it pulls ({SerialNumbers.SeriesName} in
                // a formula called "SeriesName") whose underlying column is NOT part of
                // this DataSet transpiles to exactly "=Fields!SeriesName.Value" — a field
                // whose Value is itself. That's not merely wrong, it's fatal: the engine's
                // Field.Type/FunctionField.GetTypeCode pair recurses A->A (or through any
                // longer cycle) with no guard, and the whole RDLParser.Parse call dies
                // with a StackOverflowException that can't even be caught. The column
                // isn't in the DataSet, so no faithful translation exists — emit an empty
                // string so the field and every reference to it stay valid.
                // ANY surviving self-reference — bare or buried inside a compound
                // expression — is the same uncatchable engine stack overflow; direct
                // A->A only (longer cycles would need a graph pass; none seen yet).
                if (System.Text.RegularExpressions.Regex.IsMatch(expr,
                        $@"Fields!{System.Text.RegularExpressions.Regex.Escape(safeName)}\.Value",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    expr = "=\"\"";
                // A transpiled formula can also reference a name that resolves to nothing
                // at all: a column from a table this DataSet doesn't include, or a
                // parameter the formula wrote as a plain field reference. The engine
                // reports "Field 'X' not found" and the report fails — and when the report
                // is a subreport, it takes its parent down with it ("Subreport
                // Report_Subreport1 failed to compile"). No faithful translation exists, so
                // degrade exactly as the self-reference guard above does.
                if (ReferencesUnknownField(expr, dataSetFieldNames))
                    expr = "=\"\"";
                // Every degrade above and inside FormulaTranspiler lands on the same empty
                // string, which is fine until another formula does arithmetic on this
                // field: the engine then rejects that whole expression ("'-' operator works
                // only on numbers") and the report fails to render. When the corpus shows
                // this field being used as a number, degrade to 0 instead — the value is
                // equally unknown either way, but the arithmetic stays well-typed.
                if (expr == "=\"\"" && numericFormulaNames.Contains(safeName))
                    expr = "=0";
                // A formula with no code in it, its body commented out, is null to Crystal, and
                // Convert Other NULL Values to Default makes a number formula's null 0: the
                // runtime prints 0.00 for it on every record, where the empty string printed
                // nothing. With the option off it prints nothing, as the empty string does.
                if (expr == "=\"\"" && report.ConvertOtherNulls && f.ResultType is ("Float64" or "Currency")
                    && HoldsNoCode(f.FormulaText))
                    expr = "=0";
                expr = CoerceStringFieldsForArithmetic(expr, stringFieldNames);
                expr = CoerceStringFieldsForBoolean(expr, stringFieldNames);
                formulaValues.Add((f, safeName, expr));
            }
            // A running balance carried in a variable, as the running sum it amounts to (see
            // PrintTimeVariables.RunningBalances), in place of the empty value a variable gets.
            var formulaValueByName = formulaValues.GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Expr, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, runningExpr) in PrintTimeVariables.RunningBalances(report, variableWriters, text =>
                     {
                         string e = FormulaTranspiler.ToRdlExpression(new FormulaField { Name = "_", FormulaText = text },
                             null, numericColumns.Contains, dateOnly: dateOnlyValues.Contains);
                         if (e is "=\"\"" || ReferencesUnknownField(e, dataSetFieldNames)) return null;
                         return CoerceStringFieldsForBoolean(CoerceStringFieldsForArithmetic(e, stringFieldNames), stringFieldNames);
                     },
                     (e, level) => SameThroughGroup(e, level, n => formulaValueByName.GetValueOrDefault(n), 0),
                     (name, group) => RunningTotalPerRecord(report, name, group)))
            {
                int i = formulaValues.FindIndex(v => v.Name.Equals(FormulaTranspiler.MarkedFieldName('@', name), StringComparison.OrdinalIgnoreCase));
                if (i >= 0 && !recordCounters.Contains(name))
                    formulaValues[i] = (formulaValues[i].Formula, formulaValues[i].Name, runningExpr);
            }
            // A running total that has added no record is null too (see WhereAny below), and so
            // is a formula that reads it: a notice's {#Taxes} + {#Interest}, for an owner with
            // nothing owing from the year they count, prints nothing in Crystal and printed 0.00.
            var nullableNames = new HashSet<string>(dbFieldNames, StringComparer.OrdinalIgnoreCase);
            if (!report.ConvertOtherNulls)
                nullableNames.UnionWith(runningTotals
                    .Where(t => t.Name.Length > 0 && t.EvaluateOn is RunningTotalCondition.OnFormula or RunningTotalCondition.OnChangeOfGroup
                        && t.Function is AggregateFunction.Sum or AggregateFunction.Average)
                    .Select(t => SanitizeName(FieldKey(t))));
            foreach (var (f, safeName, formulaExpr) in formulaValues)
            {
                string expr = formulaReads.ContainsKey(safeName)
                    ? NullGuard(formulaExpr, NullableFields(safeName, formulaReads, nullableNames, !report.ConvertOtherNulls, []).Distinct().ToList(),
                        report.ConvertOtherNulls ? f.ResultType : null)
                    : formulaExpr;
                _formulaExpressions[safeName] = expr;
                w.WriteStartElement("Field", RdlNs);
                w.WriteAttributeString("Name", safeName);
                w.WriteElementString("Value", RdlNs, expr);
                w.WriteEndElement();
            }
            foreach (var (name, footerExpr) in PrintTimeVariables.FooterExpressions(report, text =>
                     {
                         string e = FormulaTranspiler.ToRdlExpression(new FormulaField { Name = "_", FormulaText = text },
                             null, numericColumns.Contains, dateOnly: dateOnlyValues.Contains);
                         // The variables stand in as placeholder fields until they are replaced.
                         if (ReferencesUnknownField(PrintTimeVariables.WithoutPlaceholders(e), dataSetFieldNames)) return null;
                         return CoerceStringFieldsForBoolean(CoerceStringFieldsForArithmetic(e, stringFieldNames), stringFieldNames);
                     },
                     name => _formulaExpressions.GetValueOrDefault(FormulaTranspiler.MarkedFieldName('@', name)), Root))
                _footerFormulaExpressions[FormulaTranspiler.MarkedFieldName('@', name)] = footerExpr;
            foreach (var f in runningTotals)
            {
                // Running totals don't have formula text; emit as RunningValue over the summarized field.
                // SummarizedFieldName may be empty if not yet parsed — fall back to 0.
                string safeName = SanitizeName(f.Name.Length > 0 ? FieldKey(f) : "RunTotal");
                string innerExpr = string.IsNullOrEmpty(f.SummarizedFieldName)
                    ? "0"
                    // SummarizedFieldName can itself be a formula/running-total reference
                    // ("@Line_Credit") rather than a plain field — strip the marker like
                    // every other field reference does, or SanitizeName turns the leading
                    // "@" into a literal "_" that never matches a real DataSet field.
                    : $"Fields!{OwnColumn(f.SummarizedTableName, f.SummarizedFieldName) ?? ReadFieldName(f.SummarizedFieldName)}.Value";
                string aggFn = f.Function switch
                {
                    AggregateFunction.Count => "Count",
                    AggregateFunction.DistinctCount => "CountDistinct",
                    AggregateFunction.Average => "Avg",
                    AggregateFunction.Maximum => "Max",
                    AggregateFunction.Minimum => "Min",
                    _ => "Sum"
                };
                string counter = aggFn == "CountDistinct" ? aggFn : "Count";
                // A total that starts again on a change of group runs within that group, and so
                // does one that starts again when a field changes, where the report groups on
                // that field (see ResetGroupNumber).
                int? resetGroup = ResetGroupNumber(f, report);
                string scope = resetGroup is int reset ? $"\"Group{reset}\"" : "Nothing";
                string value = $"=RunningValue({innerExpr}, {aggFn}, {scope})";
                // A sum or average that has added no record yet is null, which prints nothing, where
                // Convert Other NULL Values to Default is off; with it on, it is 0.
                string WhereAny(string count, string total) =>
                    report.ConvertOtherNulls ? total : $"IIf({count} = 0, Nothing, {total})";
                // A record is added only where the evaluate formula is true: to a sum the others
                // add 0, and to the rest they are Nothing, which the engine's running count,
                // distinct count, maximum and minimum skip. Nothing comes first in that IIf, since
                // the engine's IIf converts its second branch to the first's type, and Nothing to
                // a number fails, so the total printed blank. An average is that sum over that
                // count, since the engine's running average takes a missing value as 0.
                if (f.EvaluateOn == RunningTotalCondition.OnFormula
                    && EvaluateConditionExpression(f.EvaluateCondition, dataSetFieldNames, stringFieldNames) is { } condition)
                {
                    string sum = $"RunningValue(IIf({condition}, {innerExpr}, 0), Sum, {scope})";
                    string others = $"IIf(Not ({condition}), Nothing, {innerExpr})";
                    string count = $"RunningValue({others}, {counter}, {scope})";
                    value = aggFn switch
                    {
                        "Sum" => "=" + WhereAny(count, sum),
                        "Avg" => "=" + WhereAny(count, $"{sum} / IIf({count} > 0, {count}, 1)"),
                        _ => $"=RunningValue({others}, {aggFn}, {scope})",
                    };
                }
                // A total evaluated on a change of group adds the first record of each instance of
                // the group and no other (see FirstRecordOfGroup): to a sum the others add 0, to a
                // count no record. Nothing comes first in the count's IIf, since the engine's IIf
                // converts its second branch to the first's type, and Nothing to a number fails.
                // An average is that sum over that count, since the engine's running average takes
                // a record left out as 0. The engine's running maximum and minimum keep only the
                // value at the row they were last read at, so they take every record, as they did.
                if (f.EvaluateOn == RunningTotalCondition.OnChangeOfGroup
                    && f.Function is AggregateFunction.Sum or AggregateFunction.Count or AggregateFunction.DistinctCount
                        or AggregateFunction.Average
                    && FirstRecordOfGroup(report, f.EvaluateGroup, resetGroup ?? 0, dataSetFieldNames) is { } first)
                {
                    if (emittedFieldNames.Add(first.Name))
                    {
                        w.WriteStartElement("Field", RdlNs);
                        w.WriteAttributeString("Name", first.Name);
                        w.WriteElementString("Value", RdlNs, first.Value);
                        w.WriteEndElement();
                    }
                    string sum = $"RunningValue(IIf(Fields!{first.Name}.Value, {innerExpr}, 0), Sum, {scope})";
                    string count = $"RunningValue(IIf(Not Fields!{first.Name}.Value, Nothing, {innerExpr}), {counter}, {scope})";
                    value = f.Function switch
                    {
                        AggregateFunction.Sum => "=" + WhereAny(count, sum),
                        AggregateFunction.Count or AggregateFunction.DistinctCount => "=" + count,
                        _ => "=" + WhereAny(count, $"{sum} / IIf({count} > 0, {count}, 1)"),
                    };
                }
                if (!emittedFieldNames.Add(safeName)) continue;
                w.WriteStartElement("Field", RdlNs);
                w.WriteAttributeString("Name", safeName);
                w.WriteElementString("Value", RdlNs, value);
                w.WriteEndElement();
            }
            var (breakBefore, breakAfter, _) = DetailPageBreaks(report);
            if ((breakBefore || breakAfter || DetailRecordsPerPageCondition(report) is not null
                 || RecordsPerPageAcrossGroups(report, out _))
                && emittedFieldNames.Add(DetailRowFieldName))
            {
                w.WriteStartElement("Field", RdlNs);
                w.WriteAttributeString("Name", DetailRowFieldName);
                w.WriteElementString("Value", RdlNs, "=RowNumber(Nothing)");
                w.WriteEndElement();
            }
            w.WriteEndElement();
        }

        // Emit DataSet-level Filters from the RecordSelectionFormula
        if (!string.IsNullOrWhiteSpace(report.RecordSelectionFormula))
        {
            // Transpile the Crystal selection formula to an RDL boolean expression
            var filterField = new Majorsilence.Crystal.Model.Fields.FormulaField
            {
                Name        = "_RecordFilter",
                Syntax      = Majorsilence.Crystal.Model.Fields.FormulaSyntax.Crystal,
                FormulaText = report.RecordSelectionFormula
            };
            string filterExpr = FormulaTranspiler.ToRdlExpression(filterField);
            // Only emit a filter when the expression contains an actual boolean comparison
            // (not just a bare field/parameter reference). Strip the leading "=" before checking.
            string innerExpr = filterExpr.StartsWith('=') ? filterExpr[1..] : filterExpr;
            bool isBooleanExpr = !string.IsNullOrWhiteSpace(innerExpr) &&
                (innerExpr.Contains('=') || innerExpr.Contains('<') || innerExpr.Contains('>') ||
                 innerExpr.Contains("Like", StringComparison.OrdinalIgnoreCase) ||
                 innerExpr.Contains(" And ", StringComparison.OrdinalIgnoreCase) ||
                 innerExpr.Contains(" Or ", StringComparison.OrdinalIgnoreCase)
                 || IsBooleanColumnTest(innerExpr, dbFields));
            // A selection formula that tests a report parameter cannot select anything when no
            // value for that parameter arrives, and none does unless a caller supplies one -
            // parameters are a render-time concern here, so the converter cannot know. Left
            // as a bare comparison the filter is false for every row and the report comes out
            // blank: three of this suite's fixture-backed reports rendered an empty page for
            // exactly this reason, their selection being Crystal's spelling of a range,
            // {Orders.Order Amount} = {?Order_Amt_Range}.
            //
            // So an unanswered parameter makes the filter inert rather than exclusive. This is
            // not "drop the filter": a caller that does supply a value still gets the
            // filtering, which is verified both ways - with no value all rows render, and with
            // one only the matching row does. If any referenced parameter is unanswered the
            // whole comparison is skipped, because a comparison against nothing has no
            // meaningful answer.
            if (!string.IsNullOrWhiteSpace(filterExpr) && filterExpr.Length > 1 && isBooleanExpr)
            {
                var paramRefs = System.Text.RegularExpressions.Regex
                    .Matches(innerExpr, @"Parameters!\w+\.Value")
                    .Select(m => m.Value)
                    .Distinct()
                    .ToList();
                if (paramRefs.Count > 0)
                    filterExpr = "=("
                        + string.Join(" OrElse ", paramRefs.Select(r => $"IsNothing({r})"))
                        + $" OrElse ({innerExpr}))";

                w.WriteStartElement("Filters", RdlNs);
                w.WriteStartElement("Filter", RdlNs);
                w.WriteElementString("FilterExpression", RdlNs, filterExpr);
                w.WriteElementString("Operator", RdlNs, "Equal");
                w.WriteStartElement("FilterValues", RdlNs);
                w.WriteElementString("FilterValue", RdlNs, "=true");
                w.WriteEndElement(); // FilterValues
                w.WriteEndElement(); // Filter
                w.WriteEndElement(); // Filters
            }
        }

        w.WriteEndElement(); // DataSet

        if (RowSentinel)
        {
            w.WriteStartElement("DataSet", RdlNs);
            w.WriteAttributeString("Name", RowSentinelDataSetName);
            w.WriteStartElement("Query", RdlNs);
            w.WriteElementString("DataSourceName", RdlNs, dsName);
            w.WriteElementString("CommandText", RdlNs, "SELECT 1 AS Row");
            w.WriteEndElement(); // Query
            w.WriteStartElement("Fields", RdlNs);
            w.WriteStartElement("Field", RdlNs);
            w.WriteAttributeString("Name", RowSentinelDataSetName);
            w.WriteElementString("DataField", RdlNs, "Row");
            w.WriteEndElement(); // Field
            w.WriteEndElement(); // Fields
            w.WriteEndElement(); // DataSet
        }

        w.WriteEndElement(); // DataSets
    }

    private void WriteReportParameters(XmlWriter w, ReportDefinition report)
    {
        var paramFields = report.Fields.OfType<ParameterField>().ToList();
        if (paramFields.Count == 0) return;

        w.WriteStartElement("ReportParameters", RdlNs);
        foreach (var p in paramFields)
        {
            w.WriteStartElement("ReportParameter", RdlNs);
            // SAP Business One parameters are named "$[InternalId]" rather than a plain
            // identifier — strip that wrapper so the declared Name here matches what
            // FormulaTranspiler/RdlEmitter produce at every reference site (?$[Id],
            // {?$[Id]}), or the parameter it declares never matches anything referencing it.
            w.WriteAttributeString("Name", ParameterRdlName(p));
            // Map Crystal data type to SSRS parameter type
            string rdlType = p.DataType switch
            {
                "Float64" or "Float32" or "Currency" or "Int16" or "Int32" => "Float",
                "Boolean" => "Boolean",
                "DateTime" => "DateTime",
                _ => "String"
            };
            w.WriteElementString("DataType", RdlNs, rdlType);
            // A converted report has no way to prompt, so every parameter has to be
            // renderable without a value. Declaring them nullable says so: the engine
            // then leaves an unsupplied parameter empty instead of failing the render
            // trying to convert nothing into the declared type - which took down whole
            // reports when the empty value was relayed on to a subreport.
            w.WriteElementString("Nullable", RdlNs, "true");
            // Same reasoning applies to an empty (non-null) string, a materially
            // different case the engine validates separately (ReportParameter.cs's
            // AllowBlank check, independent of Nullable): a String-typed parameter fed
            // by a degraded/unresolvable formula, or by a genuinely blank real field,
            // arrives as "" rather than null and AllowBlank defaults to false, so it
            // threw "Empty string isn't allowed for X" - the exact same class of
            // render-killing failure Nullable was already added to prevent, just for
            // "" instead of null. A converted report can't validate a value it never
            // prompted for either way.
            w.WriteElementString("AllowBlank", RdlNs, "true");
            // Crystal stores the value the report was last run with; it is the closest
            // thing to an intended default and beats rendering the parameter blank.
            if (!string.IsNullOrEmpty(p.DefaultValue))
            {
                w.WriteStartElement("DefaultValue", RdlNs);
                w.WriteStartElement("Values", RdlNs);
                w.WriteElementString("Value", RdlNs, p.DefaultValue);
                w.WriteEndElement(); // Values
                w.WriteEndElement(); // DefaultValue
            }
            if (!string.IsNullOrEmpty(p.PromptText))
                w.WriteElementString("Prompt", RdlNs, p.PromptText);
            else
                w.WriteElementString("Prompt", RdlNs, p.Name);
            // The pick list is read as the strings the file stores, which for a number or a
            // date are the descriptions alone ("English" for the value 3), not values of its type.
            if (p.PickListValues.Count > 0 && rdlType == "String")
            {
                // ValidValues recognizes exactly two direct children, DataSetReference or
                // ParameterValues (see the engine's own ValidValues.cs) — no NonQueried
                // wrapper (that's real SSRS 2008+ schema, not what this engine parses).
                // Wrapping it there means the switch never finds ParameterValues, leaves
                // both null, and the ctor logs a fatal (Severity 8) "neither specified"
                // error — which, like the empty-ReportItems case, cascades into null
                // reference exceptions on every later expression evaluation.
                w.WriteStartElement("ValidValues", RdlNs);
                w.WriteStartElement("ParameterValues", RdlNs);
                foreach (var (value, label) in p.PickListValues)
                {
                    w.WriteStartElement("ParameterValue", RdlNs);
                    w.WriteElementString("Value", RdlNs, value);
                    w.WriteElementString("Label", RdlNs, label);
                    w.WriteEndElement();
                }
                w.WriteEndElement(); // ParameterValues
                w.WriteEndElement(); // ValidValues
            }
            w.WriteEndElement(); // ReportParameter
        }
        w.WriteEndElement(); // ReportParameters
    }

    private static string EmbeddedImageName(int embeddingIndex) => $"EmbeddedImage{embeddingIndex}";

    private void WriteEmbeddedImages(XmlWriter w, ReportDefinition report)
    {
        var images = report.Sections
            .SelectMany(s => s.Objects)
            .OfType<ImageObject>()
            .Where(i => i.Source == ImageSourceKind.Embedded && i.ImageData is not null)
            .GroupBy(i => i.EmbeddingIndex)
            .OrderBy(g => g.Key)
            .ToList();
        if (images.Count == 0) return;

        w.WriteStartElement("EmbeddedImages", RdlNs);
        foreach (var group in images)
        {
            var img = group.First();
            w.WriteStartElement("EmbeddedImage", RdlNs);
            w.WriteAttributeString("Name", EmbeddedImageName(group.Key));
            w.WriteElementString("MIMEType", RdlNs, img.MimeType!);
            w.WriteElementString("ImageData", RdlNs, System.Convert.ToBase64String(img.ImageData!));
            w.WriteEndElement();
        }
        w.WriteEndElement(); // EmbeddedImages
    }

    // Returns the PageHeader/PageFooter section(s) consumed into the Details Table's own
    // Header/Footer bands, so the caller can skip re-emitting them as RDL's own
    // <PageHeader>/<PageFooter>.
    private List<Section> WriteBody(XmlWriter w, ReportDefinition report)
    {
        _shapePieces = ShapePiecesAcrossReportHeaders(report);
        _shapesInPieces.Clear();
        _shapesInPieces.UnionWith(_shapePieces.Values.SelectMany(p => p).Select(p => p.Shape));
        _extendedLineTops.Clear();
        foreach (var section in report.Sections)
            foreach (var line in section.Objects.OfType<LineObject>())
                if (line.ExtendToBottomOfSection && line.EndSection is null
                    && line.Bounds.Width >= line.Bounds.Height)
                    _extendedLineTops[line] = section.HeightTwips;
        _drawnBeneath = SectionsDrawnBeneath(report);

        var detailsSections = report.Sections
            .Where(s => s.Type == SectionType.Details)
            .ToList();

        var groupHeaders = report.Sections
            .Where(s => s.Type == SectionType.GroupHeader)
            .OrderBy(s => s.GroupLevel)
            .ToList();

        var groupFooters = report.Sections
            .Where(s => s.Type == SectionType.GroupFooter)
            .OrderBy(s => s.GroupLevel)
            .ToList();

        // Emit a Table if we have details and at least one column worth of objects
        var detailObjects = detailsSections.SelectMany(s => s.Objects).ToList();
        var consumedByTable = new List<ReportObject>();

        // Objects in Details alone aren't enough — the table also needs a column to build
        // from, or WriteDetailsTable writes nothing and the Body is left having promised a
        // table it never emits. Both sides ask DetailsTableHasColumns so they cannot drift.
        //
        // A report that reads no table at all has nothing for a details table to repeat
        // over: its dataset has no rows, so the details row would print zero times. Crystal
        // prints its Details section once, which is what the band below does instead.
        bool readsNoTable = !report.Fields.OfType<DatabaseField>().Any();
        bool hasTable = detailObjects.Count > 0 && !readsNoTable && DetailsTableHasColumns(detailsSections, report);

        // A free-standing section's FieldObjects need Fields! access that RDL can never
        // give them there. This isn't really a PageHeader/PageFooter-specific rule — it's
        // broader: Expression.cs's FinalPass only finds a `fields` collection by walking
        // up to an enclosing DataRegion/DataSetDefn, and NONE of the four "global" section
        // kinds (PageHeader, PageFooter, ReportHeader, ReportFooter) are ever inside one,
        // so a FieldObject placed directly in *any* of them hits the same "Field not
        // found" wall — confirmed the hard way: a subreport nested inside a PageHeader
        // (itself already routed below) turned out to have its own field-bound
        // ReportHeader, which fails identically. Route any of the four into a Table's own
        // Header/Footer band instead — the existing Details Table when there is one, or
        // (further below) a minimal synthetic Table created solely to host this content
        // when Details is empty. Crystal often splits one logical header into several
        // same-type sections (one per subreport strip) — collect every one that needs
        // Fields!, not just the first, or later field-bound sections still fail the exact
        // same way this fix is meant to close.
        // Subreports hit a related but distinct restriction: this engine explicitly
        // rejects one placed directly in PageHeader/PageFooter ("The Subreport 'X' is not
        // allowed in a PageHeader or PageFooter" — Subreport.cs's own FinalPass check),
        // regardless of whether that section also has FieldObjects. Route those the same
        // way — WriteFreeFormObjects (used by WriteTableFreeFormRow below) already knows
        // how to emit a Subreport correctly inside a TableCell. ReportHeader/ReportFooter
        // aren't covered by this particular restriction, only the Fields! one above.
        // Every name the DataSet or a formula already claims. A reference to one of these
        // resolves to Fields! whatever else it might look like, because the emitters check
        // them first — so a column genuinely called "Print Date" is not mistaken for
        // Crystal's special field of that name.
        var dataBoundNames = report.Fields
            .Select(f => f is DatabaseField ? NormalizeFieldName(f.Name) : FieldKey(f))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A Crystal special field becomes a Globals expression or a literal, and neither
        // needs an enclosing data region. RowNumber() is the exception in that list: it
        // counts the rows of one, so it does.
        bool IsScopeFreeSpecialField(string fieldName)
        {
            // A formula that reads no data - boyum__BOM's "Page: 1 of 1" in four languages,
            // from a parameter and the page numbers - is written in its place in a page band
            // (InlineFormulasInPageBands), so it needs no data scope either.
            if (fieldName.Trim().TrimStart('{').StartsWith('@')
                && IsDataFreeFormula(SanitizeName(NormalizeFieldName(fieldName.Trim().Trim('{', '}'))), []))
                return true;
            string norm = NormalizeFieldName(fieldName);
            if (dataBoundNames.Contains(norm)
                || dataBoundNames.Contains(NormalizeFieldName(FieldNaming.WithoutTable(fieldName))))
                return false;

            string? expr = SpecialFieldExpression(fieldName, report.ReportComments, report.ReportTitle);
            return expr is not null
                && !expr.Contains("Fields!", StringComparison.Ordinal)
                && !expr.Contains("RowNumber(", StringComparison.Ordinal);
        }

        // Deliberately positive-only: a brace reference counts as scope-free just when it
        // is identified as a special field. A group name, a formula, a column, something
        // this converter cannot place at all — anything else keeps the section in the
        // table, which is where it already works.
        bool AllBraceRefsAreScopeFree(string text)
        {
            int pos = 0;
            while (true)
            {
                int open = text.IndexOf('{', pos);
                if (open < 0) return true;
                int close = text.IndexOf('}', open + 1);
                if (close < 0) return true;   // unterminated — emitted as a literal
                if (!IsScopeFreeSpecialField(text[(open + 1)..close])) return false;
                pos = close + 1;
            }
        }

        // Only a PageFooter is let off. RDL's own <PageFooter> renders at the foot of every
        // page, which is where Crystal puts one; routed into the table's footer band it
        // renders where the table ends instead, which on a short report is immediately
        // under the last detail row. Every other section type this function routes has
        // nowhere better to be, and a ReportFooter in particular is picked up from the
        // table's own footer band by joining its TextObjects — exempting one would drop it.
        bool ScopeFree(Section s, Func<bool> test) => s.Type == SectionType.PageFooter && test();

        bool NeedsTableRouting(Section s) =>
            s.Objects.OfType<FieldObject>()
                .Any(f => !ScopeFree(s, () => IsScopeFreeSpecialField(f.FieldName)))
            // A TextObject with embedded {Field} references resolves to the same Fields!
            // expressions a FieldObject does (ResolveTextWithFieldRefs), so it needs the
            // same data scope — iPayment's PageHeader "Credit Card Transaction Details
            // for {BusinessPartner.CardName}" failed exactly like a placed FieldObject.
            || s.Objects.OfType<TextObject>()
                .Any(t => t.Text.Contains('{') && !ScopeFree(s, () => AllBraceRefsAreScopeFree(t.Text)))
            || ((s.Type == SectionType.PageHeader || s.Type == SectionType.PageFooter)
                && s.Objects.OfType<SubreportObject>().Any(sub => sub.Report is not null))
            // A subreport passing a parent *field* as a parameter needs the data scope for
            // the same reason a placed FieldObject does, in any section — the section may
            // hold nothing else, so neither clause above catches it.
            || s.Objects.OfType<SubreportObject>().Any(sub => SubreportBindsParentFields(sub, report))
            // A database-bound image is a field reference too: its Source is the column,
            // emitted as Fields!X.Value (WriteImageSourceElements). Barcode columns placed
            // in a PageFooter are the common shape, and they fail on scope exactly like a
            // placed FieldObject does, even though the column is in the DataSet.
            || s.Objects.OfType<ImageObject>().Any(i => i.Source == ImageSourceKind.Database)
            // A ReportFooter is skipped by the free-form pass whenever a Details table
            // exists — its content is expected to land in the table's own footer band. But
            // that band is built by joining the section's *TextObjects*, so a subreport
            // placed there is silently dropped: Top5USAsubCanada's whole second page (its
            // Canada subreport) never appeared in the output at all. Routing the section
            // puts it in the band through the free-form row writer, which knows every kind.
            // A chart there is lost the same way: Top5USA-piechart's report-footer pie never
            // printed. Charts were once held back here over a "Duplicate Grouping name
            // 'ChartCategory_...'" error, which was not the chart printing twice but two
            // charts (that file's bar and pie) over the same field declaring the same
            // grouping name; groupings are now named per chart (WriteChartGrouping).
            || (s.Type == SectionType.ReportFooter
                && s.Objects.Any(o => o is SubreportObject { Report: not null } or ChartObject))
            // A section-level suppress formula becomes the Hidden expression on every item
            // this section emits, so a field-dependent one ("suppress unless this work
            // order is billable") needs the data scope just as much as the content does —
            // and the section can hold only objects none of the clauses above match.
            // Requires content: routing an empty section produces a free-form row whose
            // Rectangle has nothing in it, which is itself fatal ("At least one item must
            // be in the ReportItems"), and a suppress formula hiding nothing is moot.
            || (HasRenderableContent(s)
                && TranspileSuppressFormula(s.SuppressFormula, report)?.Contains("Fields!", StringComparison.Ordinal) == true)
            // An object's own Suppress formula reading a field needs the scope as much.
            || s.Objects.Any(o => o.SuppressOverride is null
                && ObjectSuppressExpression(o, report)?.Contains("Fields!", StringComparison.Ordinal) == true)
            // A report header that ends its page (a cover page) breaks the page at its band's row
            // (the PageBreakAtEnd WriteTableFreeFormRow writes); placed in the body above the
            // table it had no row to break at, and what follows ran on under it.
            || (s.Type == SectionType.ReportHeader && s.NewPageAfter && s.NewPageAfterFormula is null
                && HasRenderableContent(s));

        // GroupHeader/GroupFooter normally need none of this: when a Details table exists
        // their content goes into TableGroup Header/Footer rows, which are already inside
        // the data region. But with an empty Details section (the cross-tab reports —
        // everything lives in a GroupHeader beside a Matrix) there are no TableGroup rows
        // to land in, so the section falls through to the same scope-less free-form Body
        // path, and a group-name FieldObject there fails identically. Route them too, but
        // only in that no-table case, so the normal tabular path is untouched.
        // Crystal prints the Report Header above the Page Header on page one, and the
        // Page Header again at the top of every page after it. RDL's PageHeader can only
        // do the second half of that: it is pinned to the very top of every page,
        // including page one, so a page header left there prints above the report header
        // instead of below it. On the one reference report that can be measured, that put
        // the column labels above the title and logo and left the whole header block
        // about half an inch out of place.
        //
        // The table's own Header band is the right home instead. It sits below whatever
        // the Body draws above the table - the report header - and RepeatOnNewPage gives
        // back the "every page" half. So a Page Header always routes here, not only when
        // it holds a field reference that needs a data scope, which is why this list is no
        // longer named for that.
        //
        // A Report Header that had to be routed does not go in that band: a header band is
        // only as wide as the table holding it and starts where that table starts. A
        // report header spans the page; a details table usually does not, and it is
        // indented to its first column. Left in there, the title and logo come out pushed
        // right and running off the end of a narrower table. Those get a full-width table
        // of their own where they belong among the report headers instead — see
        // WriteRoutedReportHeaders.
        // One suppressed outright, with no object that overrides it, prints nothing and takes
        // no room. Written as a hidden table, it took room from what follows: the engine
        // closes up the height a hidden table was laid out with, and a loan list's rows rose
        // into the blank page header above them.
        var unprintedReportHeaders = report.Sections
            .Where(s => s.Type == SectionType.ReportHeader && NeedsTableRouting(s) && AlwaysSuppressed(s)
                        && !s.Objects.Any(o => o.SuppressOverride == false))
            .ToList();
        var routedReportHeaders = report.Sections
            .Where(s => s.Type == SectionType.ReportHeader
                        && (NeedsTableRouting(s) || !readsNoTable && MovesToNextPageWhole(report, s))
                        && !unprintedReportHeaders.Contains(s))
            .ToList();

        // A grouped report with nothing in Details still prints each group's header and
        // footer once per group, as a summary report does. With no detail columns there is
        // no details table to hold table groups, and its group sections went into the
        // header-only table's own header and footer, printing once: parking__orders, grouped
        // by month, printed "2024-01" and none of the groups after it. They become that
        // table's groups instead (WriteHeaderOnlyTable).
        bool groupsWithoutTable = !hasTable && !readsNoTable && report.Groups.Count > 0;
        var groupBands = groupsWithoutTable
            ? report.Sections.Where(s => s.Type is SectionType.GroupHeader or SectionType.GroupFooter).ToList()
            : [];

        // A routed report header gets a table of its own in place (WriteRoutedReportHeaders),
        // with or without a details table: in the shared table's header below every report
        // header it printed under the free-form ones that follow it in Crystal.
        var tableHeaderSections = Enumerable.Empty<Section>()
            // An empty Page Header is common - a band the report never put anything in -
            // and routing one here would emit a Rectangle wrapping an empty ReportItems,
            // which the engine treats as fatal and loses the whole report over.
            // One that is only a band of colour is drawn, as a row of that colour: a permit
            // list's blue rule above its column headings went missing, and the table with it
            // sat that much higher. So is an empty one above a details table that a formula
            // suppresses: a gap where the formula is false, a row hidden where it is true. A
            // statement's spacer printed 0.95in above Crystal's without it. So is a plain empty
            // one beside a page header that is routed here, as a blank row of its height, the
            // room Crystal leaves for it on every page: a certificate's 1.6in spacer above its
            // heading went missing, and the whole letter sat that much higher. Suppress Blank
            // Section does not hide one with nothing in it: the Crystal runtime prints an empty
            // page header so set at its height, as it does with the option off.
            .Concat(report.Sections.Where(s => s.Type == SectionType.PageHeader && !readsNoTable
                                               && (HasRenderableContent(s)
                                                   || (s.BackColor is not null
                                                       || hasTable && TranspileSuppressFormula(s.SuppressFormula, report) is not null
                                                       || s.SuppressFormula is null && (!s.SuppressBlank || s.Objects.Count == 0)
                                                          && report.Sections.Any(o => o.Type == SectionType.PageHeader
                                                                                      && HasRenderableContent(o) && !o.Suppress))
                                                      && !AlwaysSuppressed(s) && s.HeightTwips > 0)))
            .Concat(report.Sections.Where(s => !hasTable && !groupsWithoutTable && s.Type == SectionType.GroupHeader
                                               && NeedsTableRouting(s)))
            .ToList();
        var fieldBoundPageFooters = report.Sections
            .Where(s => (s.Type == SectionType.PageFooter || s.Type == SectionType.ReportFooter
                         || (!hasTable && !groupsWithoutTable && s.Type == SectionType.GroupFooter))
                        && (NeedsTableRouting(s) || hasTable && PrintsAtBottomAsARow(report, s)
                            || hasTable && DrawsInReportFooter(s)))
            .ToList();
        // A report footer with nothing in it above one of these takes its height, as an empty
        // section does anywhere else in Crystal: it is a blank row. A listing's grand total printed
        // straight under the last group's total, the height of the empty footer above Crystal's.
        if (fieldBoundPageFooters.FindLast(s => s.Type == SectionType.ReportFooter) is { } lastFooter)
            fieldBoundPageFooters = report.Sections.Where(s => fieldBoundPageFooters.Contains(s)
                || s.Type == SectionType.ReportFooter && s.Objects.Count == 0 && s.HeightTwips > 0 && !AlwaysSuppressed(s)
                    && report.Sections.IndexOf(s) < report.Sections.IndexOf(lastFooter)).ToList();
        // So do a report's footers with nothing in any of them: where they do not fit under the last
        // record, Crystal prints them on a page of their own, under its page header. Below one that
        // prints they are left out still: the engine moves the table's footer to the next page
        // whole, and Crystal leaves what prints where it fits. (A subreport's are the room it ends
        // with, see AddTrailingRoom.)
        else if (hasTable && (Root is null || ReferenceEquals(Root, report)))
        {
            var footers = report.Sections.Where(s => s.Type == SectionType.ReportFooter && !AlwaysSuppressed(s)).ToList();
            if (footers.All(s => s.Objects.Count == 0 && s.SuppressFormula is null && !DrawsShape(s)))
                fieldBoundPageFooters.InsertRange(fieldBoundPageFooters.FindLastIndex(s => s.Type != SectionType.PageFooter) + 1,
                    footers.Where(s => s.HeightTwips > 0));
        }

        // Free-form text/field objects from non-detail body sections. When a Table was
        // emitted, GroupHeader/GroupFooter content is already inside the TableGroup
        // Header/Footer rows — exclude them to avoid duplication. ReportFooter likewise
        // moves into the Table's own top-level Footer (see WriteDetailsTable) so it prints
        // once after the last detail row instead of at this fixed Body position, which —
        // since Crystal's Report Footer is meant to print once at the very end of a
        // report that can span many pages — would otherwise land it on page 1, on top of
        // the Report Header. Sections already claimed by tableHeaderSections/Footers
        // above (a field-bound ReportHeader/ReportFooter, most commonly) are excluded here
        // too, for the same reason. When there is no table, include everything so
        // TextObjects still appear.
        var freeFormSections = report.Sections.Where(s =>
            s.Type != SectionType.Details &&
            s.Type != SectionType.PageHeader &&   // routed into the table's Header band
            s.Type != SectionType.PageFooter &&
            (s.Type != SectionType.GroupHeader || !hasTable) &&
            (s.Type != SectionType.GroupFooter || !hasTable) &&
            (s.Type != SectionType.ReportFooter || !hasTable) &&
            !tableHeaderSections.Contains(s) &&
            !routedReportHeaders.Contains(s) &&
            !unprintedReportHeaders.Contains(s) &&
            !fieldBoundPageFooters.Contains(s) &&
            !groupBands.Contains(s))
            .ToList();

        // A subreport's Details that holds nothing has no table of its own to take its height in
        // for each record, under the report header, so it gets one (see WriteHeaderOnlyTable).
        int emptyDetailsTwips = !readsNoTable && detailObjects.Count == 0
                                && (groupBands.Count > 0 || Root is not null && !ReferenceEquals(Root, report))
            ? EmptyDetailsTwips(detailsSections)
            : 0;
        // A subreport that reads no table is one pass over its sections, as a report that reads
        // none (see detailsPrintedOnce below), and the sections print at their heights though
        // they hold nothing: the subreport's object grows to hold its report header, its Details
        // once and its report footers. The header-only table, placed under the Details, holds that
        // room; without it, one with nothing to print outside a table printed no taller than its object.
        bool subreportReadsNoTable = readsNoTable && Root is not null && !ReferenceEquals(Root, report);
        bool needsHeaderOnlyTable = !hasTable && (tableHeaderSections.Count > 0 || fieldBoundPageFooters.Count > 0
                                                  || groupBands.Count > 0
                                                  || subreportReadsNoTable && !freeFormSections.Any(HasRenderableContent)
                                                  // Text written free-form below would not move down with it.
                                                  || emptyDetailsTwips > 0 && !freeFormSections.Any(s =>
                                                      s.Type != SectionType.ReportHeader && HasRenderableContent(s)));
        bool writesTable = hasTable || needsHeaderOnlyTable || routedReportHeaders.Count > 0;

        // A report that reads no table at all - text, parameters, special fields only -
        // has a Details section Crystal prints exactly once. With no columns there is no
        // details table to put it in, and it used to go nowhere: "Test Report" alone on a
        // page came out as a blank page. It is written once instead, as a band below the
        // report header. Only when nothing is read, because with a data source Crystal
        // prints Details once per record and once would be wrong.
        var detailsPrintedOnce = readsNoTable
            ? detailsSections.Where(s => !s.Suppress && HasRenderableContent(s)).ToList()
            : [];
        // Its Page Header cannot route into a table header either, for the same reason: a
        // table over a dataset with no rows prints nothing, header included. It goes in the
        // body as a band between the report header and Details, which is where Crystal
        // prints it on page one, and is handed back as consumed so it is not written again
        // as the RDL PageHeader.
        var pageHeadersInBody = readsNoTable
            ? report.Sections.Where(s => s.Type == SectionType.PageHeader && !s.Suppress && HasRenderableContent(s)).ToList()
            : [];
        // Every page header and Details section Crystal prints there takes its height, drawn
        // or not: an empty page header still pushes the Details below it down. Dropping the
        // empty ones put CrystalCmd's plain sample's text 0.42in above Crystal's. A section
        // suppressed outright is neither drawn nor spaced, as in Crystal.
        var bandsInBody = readsNoTable
            ? report.Sections.Where(s => s.Type == SectionType.PageHeader && !s.Suppress)
                .Concat(detailsSections.Where(s => !s.Suppress)).ToList()
            : [];
        // A subreport that reads no table prints the same way: its report footer under its
        // Details, not at the top of the subreport over its report header.
        bool footerBelowDetails = readsNoTable;

        w.WriteStartElement("Body", RdlNs);
        w.WriteElementString("Height", RdlNs, TwipsToRdl(
            detailsSections.Sum(s => s.HeightTwips) + 720));
        if (BodyColumns(report) is var (columnLayout, columnCount))
        {
            w.WriteElementString("Columns", RdlNs, columnCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
            w.WriteElementString("ColumnSpacing", RdlNs, TwipsToRdl(columnLayout.HorizontalGapTwips));
        }

        // A Table guarantees at least one item once emitted, but a Body with neither a
        // Table nor any free-form content with something real to show would otherwise
        // emit an empty <ReportItems> — fatal (Severity 8) to the engine, same class of
        // bug as the PageHeader/PageFooter case (see HasRenderableContent). ReportItems is
        // optional under Body too, so omit it entirely rather than write an empty shell.
        if (writesTable || freeFormSections.Any(HasRenderableContent) || detailsPrintedOnce.Count > 0
            || pageHeadersInBody.Count > 0)
        {
            w.WriteStartElement("ReportItems", RdlNs);

            WriteRoutedReportHeaders(w, report, routedReportHeaders);

            if (hasTable || needsHeaderOnlyTable)
            {
                // The Table is a normal absolutely-positioned Body item like everything
                // else — it doesn't auto-flow below whatever else is in the Body. Report
                // Header content (title/logo/tagline) is written elsewhere in this same
                // Body at Top=0 (correctly — it's meant to be the first thing on the
                // page), so without an explicit Top here the Table starts at that same
                // Top=0 and renders directly on top of it. Push it down by the Report
                // Header area's total height (0 when there isn't one).
                int reportHeaderHeightTwips = ReportHeaderSpaceTwips(report.Sections);

                if (hasTable)
                {
                    WriteDetailsTable(w, report, detailsSections, groupHeaders, groupFooters, consumedByTable,
                        reportHeaderHeightTwips + EmptyPageHeaderTwips(report, tableHeaderSections),
                        tableHeaderSections, fieldBoundPageFooters);
                }
                else
                    WriteHeaderOnlyTable(w, report, tableHeaderSections, fieldBoundPageFooters,
                        // A report that reads no table prints its page header and Details once,
                        // as bands below the report header (bandsInBody), and a report footer
                        // after them. Its footer, routed here for a parameter it prints, was set
                        // under the report header, over the Details: a certificate's signature
                        // printed across the first lines of its letter.
                        footerBelowDetails && tableHeaderSections.Count == 0 && groupBands.Count == 0
                            ? reportHeaderHeightTwips + bandsInBody.Sum(s => s.HeightTwips)
                            : reportHeaderHeightTwips + EmptyPageHeaderTwips(report, tableHeaderSections),
                        groupBands: groupBands, detailsSpaceTwips: emptyDetailsTwips,
                        // The report footer's text is written below, where it stands under the
                        // Details; a row of it here as well printed it twice.
                        reportFooterText: !(footerBelowDetails && freeFormSections.Any(s => s.Type == SectionType.ReportFooter)));
            }

            foreach (var section in freeFormSections)
            {
                // A report header below another (Report Header a, b, ...) starts where the ones
                // above it end; object positions are relative to their own section.
                int top = section.Type == SectionType.ReportHeader
                    ? ReportHeaderSpaceTwips(report.Sections.TakeWhile(s => s != section))
                    // and a report footer of a report that reads no table, below its Details
                    // (see the header-only table above)
                    : section.Type == SectionType.ReportFooter && footerBelowDetails
                        ? ReportHeaderSpaceTwips(report.Sections) + bandsInBody.Sum(s => s.HeightTwips)
                          + ReportFooterSpaceTwips(report.Sections.TakeWhile(s => s != section))
                        : 0;
                if (section.BackColor is not null && section.HeightTwips > 0)
                    WriteSectionBackdrop(w, report, section, top);
                // A group section written free-form prints once, so it cannot print per
                // group; with no rows at all Crystal prints it once too, in the pass it makes
                // over the group sections (see AddNoRowsPass).
                WriteFreeFormObjects(w, section, report, topOffsetTwips: top,
                    liftedToBody: section.Type is SectionType.GroupHeader or SectionType.GroupFooter);
            }

            // Below the report header, the page header and then each Details section in
            // turn, each in a Rectangle of its own so its objects keep their positions.
            int detailsTop = ReportHeaderSpaceTwips(report.Sections);
            foreach (var section in bandsInBody)
            {
                if (pageHeadersInBody.Contains(section) || detailsPrintedOnce.Contains(section))
                    WriteBandRectangle(w, section, report, detailsTop);
                detailsTop += section.HeightTwips;
            }

            // Non-field objects (subreports, images, charts) — and Percentage-of-total
            // FieldObjects, which collide with their base summary field's column slot —
            // placed in group sections that the table rows had no empty cell for: emit as
            // positioned body items so they are not silently dropped.
            if (hasTable)
            {
                foreach (var section in report.Sections.Where(s =>
                    s.Type is SectionType.GroupHeader or SectionType.GroupFooter))
                {
                    var leftovers = section.Objects
                        .Where(o => o is SubreportObject { Report: not null } or ImageObject or ChartObject
                                      or FieldObject { SummaryFunction: AggregateFunction.Percentage })
                        // A database-bound image's Source is a Fields! reference, which
                        // cannot resolve out here at Body level — no DataRegion ancestor —
                        // so emitting one here is a guaranteed fatal costing the whole
                        // report. Group-section images now get rows inside the band that
                        // owns them (WriteGroupBandFreeForm) and so never reach this list;
                        // this stays as a backstop for any that still would.
                        .Where(o => o is not ImageObject { Source: ImageSourceKind.Database })
                        .Where(o => !consumedByTable.Contains(o))
                        .ToList();
                    if (leftovers.Count == 0) continue;
                    WriteFreeFormObjects(w, new Section
                    {
                        Type = section.Type,
                        Suppress = section.Suppress,
                        SuppressFormula = section.SuppressFormula,
                        Objects = leftovers
                    }, report, liftedToBody: true);
                }
            }

            w.WriteEndElement(); // ReportItems
        }
        w.WriteEndElement(); // Body

        // Callers only ever filter this by SectionType (WritePageHeader/WritePageFooter
        // each look for their own kind), so one combined list is enough.
        return tableHeaderSections.Concat(fieldBoundPageFooters).Concat(pageHeadersInBody).ToList();
    }

    private void WriteDetailsTable(XmlWriter w, ReportDefinition report,
        List<Section> detailsSections, List<Section> groupHeaders, List<Section> groupFooters,
        List<ReportObject> consumedExtras, int topOffsetTwips = 0, List<Section>? tableHeaderSections = null,
        List<Section>? fieldBoundPageFooters = null)
    {
        var dbFields = report.Fields.OfType<DatabaseField>().ToList();
        var formulaFieldNames = report.Fields.OfType<FormulaField>()
            .Select(FieldKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Sorted left to right, because the order these are recorded in is the order the
        // report was authored in and has nothing to do with where the fields sit. Half the
        // public corpus and three quarters of the private one record at least one detail
        // field out of position - ProductPriceList-xs puts its rightmost column, Price, in
        // front of the one to its left - and everything below builds columns, widths and
        // cells from this list in the order it arrives in.
        //
        // Sorting within each section rather than across all of them: a report with stacked
        // detail bands has its objects grouped by band already, and flattening those into
        // one left-to-right sequence would interleave bands that are drawn on separate
        // lines. OrderBy is stable, so two objects sharing a Left keep the order they were
        // recorded in.
        var detailFieldObjects = detailsSections
            .SelectMany(s => s.Objects.OfType<FieldObject>().OrderBy(o => o.Bounds.Left))
            .ToList();

        // Image objects in detail sections become extra table columns after the field columns
        var detailImageObjects = detailsSections
            .SelectMany(s => s.Objects.OfType<ImageObject>())
            .Where(i => i.Source == ImageSourceKind.Database || i.ImageData is not null)
            .ToList();

        if (!DetailsTableHasColumns(detailsSections, report)) return;

        // Several Details sections print one line each under every record, so each gets a
        // row of its own over a column grid built from all of them - see BuildDetailBandGrid.
        // An image in one of them is placed where it is drawn, in its band's row, rather
        // than as a column after everything else.
        var bandGrid = BuildDetailBandGrid(detailsSections);
        bool gridColumns = bandGrid is { Starts.Count: > 0 };
        if (bandGrid is not null) detailImageObjects = [];

        // Maps a DataSet field's name (any casing) to its *actual* declared casing, used
        // to guard detail-row cell references — same reasoning as BuildKnownFieldsMap: a
        // detail FieldObject's own FieldName doesn't always match the DB column's stored
        // case exactly, and this engine's Fields lookup is case-sensitive, so emitting
        // Fields!X.Value with the FieldObject's casing instead of the declared <Field
        // Name>'s can fail even when the field is indisputably the right one.
        var runningTotalNames = report.Fields.OfType<RunningTotalField>()
            .Select(FieldKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A formula that shares a column's name keeps the name, in its own spelling, where the
        // column was given another (ShadowedColumns); ColumnRead takes the column's there.
        var dataSetFieldsByName = dbFields.Select(f => f.ColumnName)
            .Where(n => !_shadowedColumns.ContainsKey(SanitizeName(n)))
            .Concat(formulaFieldNames)
            .Concat(runningTotalNames)
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Build column list from detail FieldObjects (preserves visual order, includes formula fields).
        // @-prefixed formula field references (e.g. @Discount) strip the @ so they match the DataSet.
        // Fall back to DB field ColumnNames when there are no detail FieldObjects.
        var columns = gridColumns
            ? bandGrid!.Names
            : detailFieldObjects.Count > 0
            ? detailFieldObjects.Select(f => NormalizeFieldName(f.FieldName)).ToList()
            : dbFields.Select(f => f.ColumnName).ToList();

        // Where each detail column begins, in the coordinates the report itself uses. The
        // RDL table lays its columns out contiguously from the left edge, but objects in
        // the other bands carry their original positions, so sorting them into columns has
        // to be done against the detail objects they were drawn above or below.
        //
        // Only usable while the detail objects run left to right, which is now the order
        // the column list is built in - see the sort above. What still reaches this guard is
        // a report whose detail objects overlap or share a Left, and a report with stacked
        // detail bands, where each band is sorted but the concatenation of them need not
        // ascend. Those keep the old behaviour: the list is left empty and every band falls
        // back to filling cells in declaration order, as it did before positions could be
        // read at all.
        var columnStarts = gridColumns
            ? new List<int>(bandGrid!.Starts)
            : detailFieldObjects.Select(f => f.Bounds.Left).ToList();
        for (int ci = 1; ci < columnStarts.Count; ci++)
        {
            if (columnStarts[ci] > columnStarts[ci - 1]) continue;
            columnStarts.Clear();
            break;
        }

        int defaultColWidth = report.Page.WidthTwips > 0
            ? report.Page.WidthTwips / Math.Max(1, columns.Count + detailImageObjects.Count)
            : 1440;

        // Build column-width lookup from detail FieldObject bounds (normalized names, twips)
        var colWidthByName = detailFieldObjects
            .Where(fo => fo.Bounds.Width > 0)
            .GroupBy(fo => NormalizeFieldName(fo.FieldName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Bounds.Width, StringComparer.OrdinalIgnoreCase);

        // Precompute each column's width so we can sum them for the Table element.
        //
        // A column is as wide as the distance to the next one, not as wide as the object
        // in it. Crystal leaves gaps between columns; an RDL table's columns are
        // contiguous, so taking each object's own width closes every gap and drags
        // everything to its right leftwards, cumulatively. On the grouped reference report
        // that is a 968-twip gap before the last column, which lands two thirds of an inch
        // left of where Crystal puts it - the values are in the right cells, the cells are
        // in the wrong places.
        //
        // The last column keeps its own width, having nothing to its right to measure to.
        var colWidths = gridColumns
            ? new List<int>(bandGrid!.Widths)
            : columnStarts.Count == columns.Count && columnStarts.Count > 0
            ? columns.Select((col, ci) => ci + 1 < columnStarts.Count
                ? columnStarts[ci + 1] - columnStarts[ci]
                : colWidthByName.TryGetValue(col, out int lw) ? lw : defaultColWidth).ToList()
            : columns.Select(col =>
                colWidthByName.TryGetValue(col, out int bw) ? bw : defaultColWidth).ToList();
        colWidths.AddRange(detailImageObjects.Select(img =>
            img.Bounds.Width > 0 ? img.Bounds.Width : defaultColWidth));
        int totalTableWidthTwips = colWidths.Sum();
        int totalCols = columns.Count + detailImageObjects.Count;

        // The first column starts where its objects do. Without this the whole table is
        // pulled to the body's left edge, which shifts every row by that much.
        int firstColumnTwips = columnStarts.Count > 0 && columnStarts[0] > 0 ? columnStarts[0] : 0;

        // A band written into this table — a page header, a field-bound page footer —
        // carries absolute page positions and is re-based on the table's own left edge.
        // Anything further left than that edge cannot be expressed, because RDL has no
        // negative Left, so it used to be clamped to zero and land on top of whatever sits
        // at the table's first column. A print date at the page's left margin came out
        // printed over the first column's heading.
        //
        // So the table starts at the leftmost thing in it, not at its first data column,
        // and a leading spacer column carries the difference. It is a column rather than an
        // indent on the band because the data columns must stay where the report drew them:
        // moving the table left without it would drag every detail row left with it.
        //
        // A framed subreport starts at its border, outside its bounds, in a band placed by
        // position; a group band may place it in a cell instead, at the cell's own edge.
        static int LeftmostObjectTwips(IEnumerable<Section> sections, bool framed = true) => sections
            .SelectMany(s => s.Objects)
            .Select(o => framed && o is SubreportObject ? BorderFrame(o.Format, o.Bounds).Frame.Left : o.Bounds.Left)
            .DefaultIfEmpty(int.MaxValue)
            .Min();

        // A detail band written free-form is one of those bands too, and so is a group band
        // that prints. A bill whose details are suppressed prints everything from its group
        // footers, laid out across the whole page, while its hidden detail columns start
        // three inches in: re-based on those, the bill's left half was pushed over its right.
        int bandLeftTwips = Math.Min(Math.Min(LeftmostObjectTwips(tableHeaderSections ?? []),
                                              LeftmostObjectTwips(fieldBoundPageFooters ?? [])),
                                     Math.Min(LeftmostObjectTwips(bandGrid?.FreeFormBands ?? []),
                                              LeftmostObjectTwips(groupHeaders.Concat(groupFooters)
                                                  .Where(s => !AlwaysSuppressed(s)), framed: false)));
        // So is a row drawing its part of a box that starts left of the first column.
        foreach (var (band, pieces) in _shapePieces)
            if (band.Type is not (SectionType.ReportHeader or SectionType.PageHeader))
                bandLeftTwips = pieces.Select(p => p.Bounds.Left).Append(bandLeftTwips).Min();
        // Crystal colours a section from one margin to the other, whatever is in it: a list's
        // black heading band stopped where its last column's white heading began. So a table with
        // a coloured section reaches both, over an empty column at each side where it needs one.
        // Not in a subreport, which prints in its frame, nor where the details print in cells.
        bool fillsPage = (Root is null || ReferenceEquals(Root, report)) && DetailCells(report) is null
            && report.Sections.Where(s => s.Type is SectionType.Details or SectionType.GroupHeader or SectionType.GroupFooter)
                .Concat(tableHeaderSections ?? []).Concat(fieldBoundPageFooters ?? [])
                .Any(s => !AlwaysSuppressed(s) && RowBackColor(s) is string color && !color.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase));
        if (fillsPage)
            bandLeftTwips = Math.Min(bandLeftTwips, 0);
        int leadWidthTwips = bandLeftTwips == int.MaxValue
            ? 0
            : Math.Max(0, firstColumnTwips - Math.Max(0, bandLeftTwips));
        int leadCols = leadWidthTwips > 0 ? 1 : 0;
        int tableLeftTwips = firstColumnTwips - leadWidthTwips;
        int restWidthTwips = fillsPage
            ? Math.Max(0, report.Page.WidthTwips - report.Page.LeftMarginTwips - report.Page.RightMarginTwips
                - tableLeftTwips - leadWidthTwips - totalTableWidthTwips)
            : 0;
        int restCols = restWidthTwips > 0 ? 1 : 0;
        int tableCols = totalCols + leadCols + restCols;

        w.WriteStartElement("Table", RdlNs);
        w.WriteAttributeString("Name", "Table1");
        if (topOffsetTwips > 0)
            w.WriteElementString("Top", RdlNs, TwipsToRdl(topOffsetTwips));
        if (tableLeftTwips > 0)
            w.WriteElementString("Left", RdlNs, TwipsToRdl(tableLeftTwips));
        w.WriteElementString("DataSetName", RdlNs, "DataSet1");
        WriteTopNFilters(w, report);
        w.WriteElementString("Width", RdlNs, TwipsToRdl(totalTableWidthTwips + leadWidthTwips + restWidthTwips));

        // TableColumns — use measured widths when available, fall back to uniform split
        w.WriteStartElement("TableColumns", RdlNs);
        if (leadCols > 0)
        {
            w.WriteStartElement("TableColumn", RdlNs);
            w.WriteElementString("Width", RdlNs, TwipsToRdl(leadWidthTwips));
            w.WriteEndElement();
        }
        for (int ci = 0; ci < totalCols; ci++)
        {
            w.WriteStartElement("TableColumn", RdlNs);
            w.WriteElementString("Width", RdlNs, TwipsToRdl(colWidths[ci]));
            w.WriteEndElement();
        }
        if (restCols > 0)
        {
            w.WriteStartElement("TableColumn", RdlNs);
            w.WriteElementString("Width", RdlNs, TwipsToRdl(restWidthTwips));
            w.WriteEndElement();
        }
        w.WriteEndElement();

        // A row of the DataSet's column names used to be emitted here as the table's
        // header. Crystal has no such row: the labels above a column are ordinary text
        // objects in the page header or the group header, and they are already rendered
        // from there. Emitting one as well duplicated the labels on any report that has
        // them, invented a row of raw column names on any report that does not, and
        // pushed the whole table down the page either way.
        //
        // The Header element itself is only written when there is a real row to put in
        // it, because RDL has no empty Header.
        var headerRows = tableHeaderSections ?? [];
        if (headerRows.Count > 0)
        {
            w.WriteStartElement("Header", RdlNs);
            w.WriteElementString("RepeatOnNewPage", RdlNs, "true");
            w.WriteStartElement("TableRows", RdlNs);
            foreach (var headerSection in headerRows)
                WriteTableFreeFormRow(w, headerSection, report, tableCols, tableLeftTwips);
            w.WriteEndElement(); // TableRows
            w.WriteEndElement(); // Header
        }

        // Build helpers for TextObject field-ref resolution used in group rows.
        // Include both DB columns and formula field names so {@FormulaName} refs resolve.
        var knownFieldsForGroups = BuildKnownFieldsMap(report);
        var groupNameMapForTable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int gi2 = 0; gi2 < report.Groups.Count; gi2++)
            groupNameMapForTable[$"Group #{gi2 + 1} Name"] =
                GroupNameExpression(report.Groups[gi2]);

        // DB-field lookup shared by group header/footer cells.
        // Multiple tables can expose the same column name — first one wins for lookups.
        var dbFieldMap = report.Fields.OfType<DatabaseField>()
            .GroupBy(f => f.ColumnName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // TableGroups — one per group in the report
        if (report.Groups.Count > 0)
        {
            w.WriteStartElement("TableGroups", RdlNs);
            for (int gi = 0; gi < report.Groups.Count; gi++)
            {
                var grp = report.Groups[gi];
                // A level's band section is found by its group level, not by its place in the
                // list: a level can have several sections, and counting through them handed
                // every later level the section of the one before it.
                var ghSection = groupHeaders.FirstOrDefault(s => s.GroupLevel == gi);

                w.WriteStartElement("TableGroup", RdlNs);

                string fieldRef = $"Fields!{GroupFieldName(grp)}.Value";
                string groupExpr = DatePartGroupExpression(fieldRef, grp.Condition);

                w.WriteStartElement("Grouping", RdlNs);
                w.WriteAttributeString("Name", $"Group{gi + 1}");
                w.WriteStartElement("GroupExpressions", RdlNs);
                WriteGroupRunKey(w, report, grp, "GroupExpression");
                w.WriteElementString("GroupExpression", RdlNs, groupExpr);
                w.WriteEndElement(); // GroupExpressions
                WriteGroupPageBreaks(w, report, gi);
                w.WriteEndElement(); // Grouping

                // TableGroup's own sort key: <Sorting><SortBy><SortExpression>/<Direction></SortBy></Sorting>
                // (same shape as Details' <Sorting>, written by WriteDetailSortExpressions) — NOT
                // the schema-invalid <SortExpressions> directly under <TableGroup> this used to emit,
                // which the engine silently ignored (a Severity-4 "unknown element" warning, not an
                // Error/Fatal, so it was never caught by the Error/Fatal-only engine-compat checks).
                w.WriteStartElement("Sorting", RdlNs);
                // A top or bottom N group prints in rank order, best first; its own sort
                // order only breaks ties. With no rank column every rank is empty and the
                // group's own order is all that is left.
                if (grp.TopN is not null)
                {
                    w.WriteStartElement("SortBy", RdlNs);
                    w.WriteElementString("SortExpression", RdlNs, $"=Fields!{TopNRankField(grp.Level)}.Value");
                    w.WriteEndElement(); // SortBy
                }
                WriteGroupRunKey(w, report, grp, "SortBy");
                w.WriteStartElement("SortBy", RdlNs);
                w.WriteElementString("SortExpression", RdlNs, groupExpr);
                if (grp.SortOrder == GroupSortOrder.Descending)
                    w.WriteElementString("Direction", RdlNs, "Descending");
                w.WriteEndElement(); // SortBy
                w.WriteEndElement(); // Sorting
                WriteGroupKeepTogether(w, grp);

                if (ghSection is not null)
                {
                    // Use TextObject content from the GroupHeader section when available -
                    // but only a text object that actually sits in the first column. A group
                    // header commonly holds the group's own field at the left and column
                    // labels further across ("Order Amount", "Date"), and taking the first
                    // text object regardless of position put a label in the first cell and
                    // dropped the group name entirely, so every group rendered captioned
                    // with the wrong words and nameless.
                    var ghTextObj = ghSection.Objects.OfType<TextObject>()
                        .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Text) && t.SuppressOverride != true
                            && ColumnIndexForLeft(t.Bounds.Left, columnStarts) == 0);
                    var ghFieldObj = ghSection.Objects.OfType<FieldObject>()
                        .FirstOrDefault(f => f.SuppressOverride != true && ColumnIndexForLeft(f.Bounds.Left, columnStarts) == 0);
                    // Crystal's default caption is the group's name, which for a group on a
                    // date is the interval it covers ("2024-01"), not the first record's date.
                    // Any other field placed there instead prints its own value, a formula's
                    // included: printing the group's field in its place showed a statement's
                    // account code where Crystal prints the formula describing the account.
                    bool captionIsGroupName = ghFieldObj is null
                        || ghFieldObj.FieldName.StartsWith("Group #", StringComparison.OrdinalIgnoreCase);
                    string? captionFieldValue = captionIsGroupName ? null
                        : PlacedFieldValue(ghFieldObj!, report, knownFieldsForGroups, groupNameMapForTable, BuildParameterMap(report));
                    // The caption is an object of the section's own; Crystal makes none up. A
                    // header holding only a picture, a box, a subreport or objects suppressed
                    // whatever the data prints no group name.
                    bool hasCaptionObject = ghSection.Objects.Any(o => o is TextObject or FieldObject && o.SuppressOverride != true);
                    // Nor does it make one up for a header whose objects all sit further across,
                    // column labels above the details, say: the group's name prints only where
                    // a field object puts it.
                    string ghCellValue = ghTextObj is not null
                        ? ResolveTextWithFieldRefs(PrintedText(ghTextObj), knownFieldsForGroups, groupNameMapForTable, report.ReportComments, report.ReportTitle, BuildParameterMap(report), typed: ghTextObj.TypedBraces)
                        : !hasCaptionObject || ghFieldObj is null ? string.Empty
                        : captionIsGroupName ? "=" + GroupNameExpression(grp)
                        : captionFieldValue is not null && !captionFieldValue.StartsWith('[') ? captionFieldValue
                        : $"=Fields!{GroupFieldName(grp)}.Value";
                    // A group header's caption is as often a bound field as a text object -
                    // Crystal's default caption IS the group's own field - and only the text
                    // object case was read here. With no text object in the first column the
                    // value fell back to the group field expression, which is right, and the
                    // format fell back to a synthesized { Bold = true }, which throws away
                    // the object that expression came from: its font name, its size, its
                    // colour and its alignment all went to the engine's defaults. On
                    // SalesByCustomer-Grouped that rendered the customer name 14% narrower
                    // than the real engine draws it - not a metrics disagreement but a font
                    // this converter never asked for.
                    ObjectFormat? ghFormat = ghTextObj?.Format ?? ghFieldObj?.Format;

                    // The lead column is not always padding. It exists because something in
                    // this table reaches left of the first data column, and a group header's
                    // caption is very often the thing that does: Crystal's default puts the
                    // group's own field at the band's left edge - 60 twips in on
                    // SalesByCustomer-Grouped, where the first detail column starts at 532 -
                    // and writing an empty lead cell unconditionally pushed that caption a
                    // third of an inch to the right, indenting it past the very detail rows
                    // it captions instead of letting it sit out to their left.
                    //
                    // The cell spans the lead column and the first data column together,
                    // because a caption confined to the lead column would be clipped to the
                    // lead column's width - which is the gap between the band's left edge
                    // and the first data column, narrower than the caption by construction.
                    // Crystal's caption object is as wide as the whole band and overlaps
                    // whatever labels sit further across; a table row cannot overlap, so the
                    // faithful compromise is to give the caption the columns before the
                    // first one that holds something of its own, and the guard below is what
                    // establishes that the first data column is one of them.
                    // A header of no height and nothing to caption takes no space.
                    int ghRowHeightTwips = ghSection.HeightTwips > 0 ? ghSection.HeightTwips : hasCaptionObject ? 240 : 0;
                    int captionLeftTwips = ghTextObj?.Bounds.Left ?? ghFieldObj?.Bounds.Left ?? int.MaxValue;
                    // An object suppressed whatever the data holds nothing there: a customer's
                    // hidden address fields under the first column pushed the customer's name,
                    // drawn at the band's left, one column to the right.
                    bool firstDataColumnFree = !ghSection.Objects.Any(o =>
                        !ReferenceEquals(o, ghTextObj) && !ReferenceEquals(o, ghFieldObj)
                        && o.SuppressOverride != true
                        && ColumnIndexForLeft(o.Bounds.Left, columnStarts) == 0);
                    bool captionInLead = leadCols > 0 && firstDataColumnFree
                        && captionLeftTwips < firstColumnTwips;

                    // Which label belongs to which column, decided before the leftovers
                    // queue is built rather than inside the cell loop. A label placed in a
                    // cell is not a leftover, and the queue used to keep it anyway: the
                    // group header's labels were written into their columns and then
                    // written again underneath as an extra row, one column to the left.
                    var ghLabels = new Dictionary<int, TextObject>();
                    for (int ci = 1; ci < totalCols; ci++)
                    {
                        var label = ghSection.Objects.OfType<TextObject>()
                            .FirstOrDefault(lbl => !string.IsNullOrWhiteSpace(lbl.Text) && lbl.SuppressOverride != true
                                && !ReferenceEquals(lbl, ghTextObj)
                                && !ghLabels.ContainsValue(lbl)
                                && ColumnIndexForLeft(lbl.Bounds.Left, columnStarts) == ci);
                        if (label is not null) ghLabels[ci] = label;
                    }

                    // Everything in the group header the row's own cells do not write -
                    // subreports, images, and fields that are not a column's.
                    var ghWritten = ghLabels.Values.Cast<ReportObject>()
                        .Concat(Enumerable.Range(1, Math.Max(0, totalCols - 1)).Select(HeaderColumnField).OfType<FieldObject>())
                        .Concat(ghTextObj is null && ghFieldObj is not null ? [ghFieldObj] : [])
                        .ToList();
                    var ghExtras = QueueGroupRowExtras(ghSection, ghTextObj, ghWritten);
                    // Written here, so not left over for the body to lift out of the table.
                    consumedExtras.AddRange(ghWritten);

                    // A summary field matched to a column this band writes itself.
                    FieldObject? HeaderColumnField(int ci)
                    {
                        var ghFo = ci < columns.Count
                            ? ghSection.Objects.OfType<FieldObject>().FirstOrDefault(f => f.SuppressOverride != true
                                && string.Equals(NormalizeFieldName(f.FieldName), columns[ci], StringComparison.OrdinalIgnoreCase))
                            : null;
                        return ghFo is not null && dbFieldMap.ContainsKey(NormalizeFieldName(ghFo.FieldName)) ? ghFo : null;
                    }

                    // A summary field goes into the column of the detail field it summarises,
                    // whether or not Crystal draws it there. One drawn in another column -
                    // Top5USAunderlay's percentage, beside the group name where the details'
                    // Order Amount column is further right - is better placed free-form, where
                    // every object keeps its own position, as the group footer is.
                    bool ghFieldsOutOfPlace = Enumerable.Range(1, Math.Max(0, Math.Min(totalCols, columns.Count) - 1))
                        .Any(ci => HeaderColumnField(ci) is FieldObject f && ColumnIndexForLeft(f.Bounds.Left, columnStarts) != ci);
                    // A cell holds an object of its own column, from the column's left edge on. The
                    // rest - an object no column has, a caption drawn left of the column it would
                    // go into - stands where it is placed only in a free-form row.
                    bool ghOutsideCells = ghExtras.Count > 0
                        || !captionInLead && columnStarts.Count > 0 && captionLeftTwips < columnStarts[0];

                    w.WriteStartElement("Header", RdlNs);
                    w.WriteElementString("RepeatOnNewPage", RdlNs, ghSection.RepeatGroupHeader && !LongerThanAPage(report, ghSection.GroupLevel) ? "true" : "false");
                    w.WriteStartElement("TableRows", RdlNs);
                    // With no detail columns to place it by - details that print only a
                    // subreport, say - the caption has no cell of its own: the first column is
                    // an even share of the page, so a caption wider than that was cut to its
                    // first words and drawn at the table's edge rather than where it stands.
                    // Crystal prints the header's objects where they are placed.
                    bool ghNoColumnPositions = columnStarts.Count == 0 && hasCaptionObject;
                    if (ghOutsideCells || ghFieldsOutOfPlace || HoldsSeveralLines(ghSection)
                        || DrawnBeneath(ghSection) || DrawsShape(ghSection) || ghNoColumnPositions)
                    {
                        WriteGroupBandFreeForm(w, ghSection, report, tableCols, tableLeftTwips, consumedExtras);
                    }
                    else
                    {
                        StartTableRow(w, TwipsToRdl(ghRowHeightTwips), ghSection);
                        WriteRowVisibility(w, ghSection, report);
                        w.WriteStartElement("TableCells", RdlNs);
                        var captionObj = (ReportObject?)ghTextObj ?? ghFieldObj;
                        if (captionInLead)
                        {
                            // One cell over the lead column and the first data column together.
                            var frame = captionObj is null
                                ? null
                                : CellFrameTwips(captionObj, tableLeftTwips);
                            WriteTableCell(w, ghCellValue, ghFormat ?? new ObjectFormat { Bold = true },
                                colSpan: leadCols + 1, frame: frame,
                                lineBreak: frame is null ? default : TableCellLineBreak(captionObj, report),
                                oneLine: frame is not null && PrintsOnOneLine(captionObj, report));
                        }
                        else
                        {
                            for (int si = 0; si < leadCols; si++)
                                WriteTableCell(w, string.Empty);
                            var frame = captionObj is null || columnStarts.Count == 0
                                ? null
                                : CellFrameTwips(captionObj, columnStarts[0]);
                            WriteTableCell(w, ghCellValue, ghFormat ?? new ObjectFormat { Bold = true },
                                frame: frame,
                                lineBreak: frame is null ? default : TableCellLineBreak(captionObj, report),
                                oneLine: frame is not null && PrintsOnOneLine(captionObj, report));
                        }
                        // Fill remaining columns from matching GroupHeader FieldObjects —
                        // Crystal often places group summaries (e.g. "Count of X") here.
                        for (int ci = 1; ci < totalCols; ci++)
                        {
                            if (HeaderColumnField(ci) is FieldObject ghFo)
                            {
                                string ghField = ColumnRead(ghFo, SanitizeName(NormalizeFieldName(ghFo.FieldName)));
                                var ghFoFrame = BandCellFrame(ghFo, ci, columnStarts);
                                WriteTableCell(w, BuildSummaryExpression(ghFo.SummaryFunction, ghField, PercentageScope(ghFo, gi)), ghFo.Format,
                                    frame: ghFoFrame,
                                    lineBreak: TableCellLineBreak(ghFo, report, ghFoFrame is null ? colWidths[ci] : null),
                                    oneLine: PrintsOnOneLine(ghFo, report), hidden: CellSuppressed(ghFo, report));
                                continue;
                            }
                            // A label belonging to this column - the other half of the caption
                            // problem above. Without this the labels the group header carries
                            // are dropped rather than merely misplaced.
                            if (ghLabels.TryGetValue(ci, out var ghLabel))
                            {
                                var ghLabelFrame = BandCellFrame(ghLabel, ci, columnStarts);
                                WriteTableCell(w, ResolveTextWithFieldRefs(PrintedText(ghLabel), knownFieldsForGroups,
                                    groupNameMapForTable, report.ReportComments, report.ReportTitle,
                                    BuildParameterMap(report), typed: ghLabel.TypedBraces), ghLabel.Format,
                                    frame: ghLabelFrame,
                                    lineBreak: TableCellLineBreak(ghLabel, report, ghLabelFrame is null ? colWidths[ci] : null),
                                    oneLine: PrintsOnOneLine(ghLabel, report), hidden: CellSuppressed(ghLabel, report));
                            }
                            else
                            {
                                WriteTableCell(w, string.Empty);
                            }
                        }
                        if (restCols > 0)
                            WriteTableCell(w, string.Empty);
                        w.WriteEndElement(); // TableCells
                        w.WriteEndElement(); // TableRow
                    }
                    // Crystal splits one group level across several sections (a header strip
                    // per subreport, say), but only one of them maps to this band's row.
                    // The rest used to reach the free-form Body path, where a database-bound
                    // image or field-bound subreport cannot resolve its Fields! reference —
                    // give them rows in the band that owns them instead.
                    WriteSectionBreakRow(w, ghSection, report, tableCols, after: true);
                    foreach (var surplus in groupHeaders.Where(s =>
                                 s.GroupLevel == gi && !ReferenceEquals(s, ghSection)))
                    {
                        WriteSectionBreakRow(w, surplus, report, tableCols, after: false);
                        WriteSurplusGroupBand(w, surplus, report, consumedExtras, tableCols, tableLeftTwips);
                        WriteSectionBreakRow(w, surplus, report, tableCols, after: true);
                    }
                    w.WriteEndElement(); // TableRows
                    w.WriteEndElement(); // Header
                }

                // Group footer row with aggregate expressions for known DB fields
                var gfSection = groupFooters.FirstOrDefault(s => s.GroupLevel == gi);
                if (gfSection is not null)
                {
                    // FooterCell is a local function, declared below and usable here.
                    var gfWritten = Enumerable.Range(0, columns.Count).Select(FooterCell)
                        .Where(c => c.Value.Length > 0 && c.Field is not null).Select(c => (ReportObject)c.Field!).ToList();
                    var gfExtras = QueueGroupRowExtras(gfSection, usedTextObject: null, gfWritten);
                    consumedExtras.AddRange(gfWritten);

                    (string Value, FieldObject? Field) FooterCell(int ci)
                    {
                        // Find the matching FieldObject from the group footer section (normalize @ prefix)
                        var fo = gfSection.Objects.OfType<FieldObject>()
                            .FirstOrDefault(f => string.Equals(NormalizeFieldName(f.FieldName), columns[ci], StringComparison.OrdinalIgnoreCase));
                        string foNorm = fo is not null ? NormalizeFieldName(fo.FieldName) : columns[ci];
                        if (fo is not null && dbFieldMap.ContainsKey(foNorm))
                            // Group footer fields are assumed summarized even without an explicit
                            // SummaryFunction (unrecognised tags default to Sum) — BuildSummaryExpression's
                            // "null = plain field" rule doesn't apply here, so only route through it for
                            // Percentage, which needs its two-part expression regardless.
                            return (fo.SummaryFunction == AggregateFunction.Percentage
                                ? BuildSummaryExpression(fo.SummaryFunction, SanitizeName(OwnColumn(fo.TableName, fo.FieldName) ?? foNorm), PercentageScope(fo, gi))
                                : $"={RdlAggregateFunction(fo.SummaryFunction)}(Fields!{SanitizeName(OwnColumn(fo.TableName, fo.FieldName) ?? foNorm)}.Value)", fo);
                        if (fo is not null && SpecialFieldExpression(fo.FieldName, report.ReportComments, report.ReportTitle) is string sfe)
                            return (sfe, fo);
                        // Fallback: a summary field the parser could not name (e.g. SumofXYZ) sitting in
                        // a numeric column is taken as that column's Sum. Only where such a field is in
                        // the column: a Sum in every numeric column the footer leaves empty printed
                        // totals Crystal does not, USA-Orders-RWB's 223,506.47 under each state.
                        if (dbFieldMap.TryGetValue(columns[ci], out var dbf) && IsNumericType(dbf.DataType)
                            && gfSection.Objects.OfType<FieldObject>().Any(f =>
                                ColumnIndexForLeft(f.Bounds.Left, columnStarts) == ci
                                && !knownFieldsForGroups.ContainsKey(NormalizeFieldName(f.FieldName))
                                && !f.FieldName.StartsWith("Group #", StringComparison.OrdinalIgnoreCase)
                                && SpecialFieldExpression(f.FieldName, report.ReportComments, report.ReportTitle) is null))
                            return ($"=Sum(Fields!{SanitizeName(columns[ci])}.Value)", fo);
                        return (string.Empty, fo);
                    }

                    // A cell holds the total of its own column, from the column's left edge on. Crystal
                    // prints every object where it is placed: a subtotal drawn wider than the amounts
                    // above it, or a column's width to their left, went into their column with its
                    // border no wider than they are and at the top of the row, and a name beside it
                    // went to the edge of the first empty cell. A footer with anything the cells
                    // would move is a free-form row, where every object keeps its place.
                    bool gfOutsideCells = gfExtras.Count > 0
                        || Enumerable.Range(0, columns.Count).Select(ci => (Column: ci, FooterCell(ci).Field))
                            .Any(c => c.Field is { } f && (BandCellFrame(f, c.Column, columnStarts) is null
                                || f.Bounds.Left < columnStarts[c.Column]));

                    w.WriteStartElement("Footer", RdlNs);
                    w.WriteStartElement("TableRows", RdlNs);
                    WriteSectionBreakRow(w, gfSection, report, tableCols, after: false);
                    if (gfOutsideCells || HoldsSeveralLines(gfSection)
                        || DrawnBeneath(gfSection) || DrawsShape(gfSection) || PrintsAtBottomAsARow(report, gfSection))
                    {
                        WriteGroupBandFreeForm(w, gfSection, report, tableCols, tableLeftTwips, consumedExtras);
                    }
                    else
                    {
                        // A footer of no height with nothing in it takes no space, as a header's
                        // does: a group whose footer is closed up printed a blank line after
                        // each instance, doubling the pitch of a group that changes every record.
                        int gfRowHeightTwips = gfSection.HeightTwips > 0 ? gfSection.HeightTwips
                            : gfSection.Objects.Count > 0 ? 240 : 0;
                        StartTableRow(w, TwipsToRdl(gfRowHeightTwips), gfSection);
                        WriteRowVisibility(w, gfSection, report);
                        w.WriteStartElement("TableCells", RdlNs);
                        for (int si = 0; si < leadCols; si++)
                            WriteTableCell(w, string.Empty);
                        for (int ci = 0; ci < columns.Count; ci++)
                        {
                            var (cellValue, fo) = FooterCell(ci);
                            var gfFrame = BandCellFrame(fo, ci, columnStarts);
                            WriteTableCell(w, cellValue, fo?.Format,
                                frame: gfFrame,
                                lineBreak: TableCellLineBreak(fo, report, gfFrame is null ? colWidths[ci] : null),
                                oneLine: PrintsOnOneLine(fo, report), hidden: CellSuppressed(fo, report),
                                holdsText: fo is not null && IsStringField(fo, report));
                        }
                        for (int ci = columns.Count; ci < totalCols + restCols; ci++)
                            WriteTableCell(w, string.Empty);
                        w.WriteEndElement(); // TableCells
                        w.WriteEndElement(); // TableRow
                    }
                    WriteSectionBreakRow(w, gfSection, report, tableCols, after: true);
                    // Surplus footer sections at this level — see the header band above.
                    foreach (var surplus in groupFooters.Where(s =>
                                 s.GroupLevel == gi && !ReferenceEquals(s, gfSection)))
                    {
                        WriteSectionBreakRow(w, surplus, report, tableCols, after: false);
                        WriteSurplusGroupBand(w, surplus, report, consumedExtras, tableCols, tableLeftTwips);
                        WriteSectionBreakRow(w, surplus, report, tableCols, after: true);
                    }
                    w.WriteEndElement(); // TableRows
                    w.WriteEndElement(); // Footer
                }

                w.WriteEndElement(); // TableGroup
            }
            w.WriteEndElement(); // TableGroups
        }

        // Detail row
        bool detailSuppressed = detailsSections.Any(s => s.Suppress);
        string? detailSuppressExpr = detailsSections
            .Select(s => TranspileSuppressFormula(s.SuppressFormula, report))
            .FirstOrDefault(e => e is not null);
        var (detailNewPageBefore, detailNewPageAfter, detailNewPageAfterCondition) = DetailPageBreaks(report);
        // A break every N records, when no break on every record makes it moot: see
        // DetailRecordsPerPageCondition.
        string? recordsPerPageCondition = detailNewPageBefore || detailNewPageAfter
            ? null
            : RecordsPerPageDetailCondition(report);

        w.WriteStartElement("Details", RdlNs);
        if (detailNewPageBefore || detailNewPageAfter || recordsPerPageCondition is not null)
        {
            // A page break per record: see DetailPageBreaks.
            w.WriteStartElement("Grouping", RdlNs);
            w.WriteAttributeString("Name", "CrystalDetailRecord");
            w.WriteStartElement("GroupExpressions", RdlNs);
            w.WriteElementString("GroupExpression", RdlNs, $"=Fields!{DetailRowFieldName}.Value");
            w.WriteEndElement(); // GroupExpressions
            if (detailNewPageBefore || recordsPerPageCondition is not null)
                w.WriteElementString("PageBreakAtStart", RdlNs, "true");
            if (detailNewPageAfter)  w.WriteElementString("PageBreakAtEnd",   RdlNs, "true");
            if ((recordsPerPageCondition ?? detailNewPageAfterCondition) is { } pageBreakCondition)
                w.WriteElementString("PageBreakCondition", RdlNs, pageBreakCondition);
            w.WriteEndElement(); // Grouping
        }
        // Under a group nothing sorts inside, the records keep the order they came in, and the
        // record sort fields decide nothing (see GroupRunField).
        if (!KeepsRecordOrder(report, int.MaxValue))
            WriteDetailSortExpressions(w, report.SortFields);
        w.WriteStartElement("TableRows", RdlNs);
        // Crystal prints each detail in its cell and cuts what runs past it: a label sheet's
        // seven-line addresses print their first four lines, the next label below them.
        _detailCellsFixed = DetailCells(report) is ({ HeightTwips: > 0 }, _);
        if (bandGrid is not null)
        {
            WriteDetailBandRows(w, bandGrid, report, dataSetFieldsByName, gridColumns, leadCols, tableCols,
                tableLeftTwips);
        }
        else
        {
            int detailRowHeightTwips = detailsSections.FirstOrDefault()?.HeightTwips ?? 0;
            // Details in columns each take a cell of the detail height, and the vertical gap
            // below it, however much less their section needs: a label sheet's two-inch labels
            // from a section a sixth of an inch tall.
            if (DetailCells(report) is var (cell, _))
                detailRowHeightTwips = Math.Max(detailRowHeightTwips, cell.HeightTwips + cell.VerticalGapTwips);
            StartTableRow(w, TwipsToRdl(detailRowHeightTwips > 0 ? detailRowHeightTwips : 240),
                detailsSections.FirstOrDefault());
            if (detailSuppressed || detailSuppressExpr is not null)
            {
                w.WriteStartElement("Visibility", RdlNs);
                // A suppress formula supersedes the static checkbox in Crystal — files
                // with a formula often still carry the static bit set. Crystal's
                // "formula true = suppressed" matches RDL Hidden semantics directly.
                w.WriteElementString("Hidden", RdlNs, detailSuppressExpr ?? "true");
                w.WriteEndElement();
            }
            w.WriteStartElement("TableCells", RdlNs);
            for (int si = 0; si < leadCols; si++)
                WriteTableCell(w, string.Empty);
            bool rowGrows = detailFieldObjects.Any(f => DetailCellGrows(f, report));
            for (int ci = 0; ci < columns.Count; ci++)
            {
                // The column's own object first: a database field and a formula of the same
                // name ({T.Rate} and {@Rate}) are two columns, and the first found by name alone
                // gave both columns the formula's format, so the field lost its own decimals.
                var own = ci < detailFieldObjects.Count
                    && string.Equals(NormalizeFieldName(detailFieldObjects[ci].FieldName), columns[ci], StringComparison.OrdinalIgnoreCase)
                    ? detailFieldObjects[ci] : null;
                var fo = own ?? detailFieldObjects.FirstOrDefault(f =>
                    string.Equals(NormalizeFieldName(f.FieldName), columns[ci], StringComparison.OrdinalIgnoreCase))
                    ?? (ci < detailFieldObjects.Count ? detailFieldObjects[ci] : null);
                own ??= fo;
                if (dataSetFieldsByName.TryGetValue(columns[ci], out string? realColumnName) && own is not null
                    && string.Equals(NormalizeFieldName(own.FieldName), columns[ci], StringComparison.OrdinalIgnoreCase))
                    realColumnName = ColumnRead(own, realColumnName);
                string cellVal = realColumnName is not null
                    ? WritesLineBreak(columns[ci], report) ? WithoutFinalLineBreak($"Fields!{SanitizeName(realColumnName)}.Value",
                            WritesCarriageReturn(columns[ci], report))
                        : $"=Fields!{SanitizeName(realColumnName)}.Value"
                    : string.Empty;  // running total / unrecognised field — no DataSet entry yet
                // Only where the column really is wider than the field: a fallback column width
                // is not a measurement of anything, and padding by a made-up difference would
                // move text that is currently in the right place.
                int padRight = fo is not null && ci < colWidths.Count && colWidths[ci] > fo.Bounds.Width
                    ? colWidths[ci] - fo.Bounds.Width
                    : 0;
                // The vertical half of the same idea, and the same guard. A detail band is a row
                // as tall as the whole section and its objects sit at their own Top inside it -
                // SalesByCustomer-Grouped draws its fields 15 twips down a 289-twip band - so a
                // plain cell flushes every one of them to the top of the row. The row height has
                // to be a real measurement for the remainder to mean anything: where the section
                // reports no height the 240-twip fallback is a guess, and padding against a guess
                // would move text that is currently in the right place.
                bool measurable = fo is not null && detailRowHeightTwips > 0;
                int padTop = measurable ? Math.Max(0, fo!.Bounds.Top) : 0;
                int padBottom = measurable && !_detailCellsFixed
                    ? Math.Max(0, detailRowHeightTwips - padTop - fo!.Bounds.Height)
                    : 0;
                // A field set on one line is cut at the sides of its box, and a column can be
                // narrower than the field in it: the columns start at each field's left edge,
                // so one that starts just left of another has only the gap between the two.
                // Such a field is placed at its own width inside the cell, where Crystal cuts
                // its line; the cell's own sides cut a label's address to a dot.
                if (fo is not null && ci < colWidths.Count && ci < columnStarts.Count
                    && (fo.Bounds.Width > colWidths[ci] && PrintsOnOneLine(fo, report)
                        || KeepsDrawnHeight(fo, report, rowGrows)))
                {
                    WriteTableCell(w, cellVal, fo.Format, frame: CellFrameTwips(fo, columnStarts[ci]),
                        lineBreak: TableCellLineBreak(fo, report), oneLine: PrintsOnOneLine(fo, report),
                        hidden: EitherHidden(DetailDuplicateHidden(fo, cellVal, report), CellSuppressed(fo, report)),
                        holdsText: IsStringField(fo, report));
                    continue;
                }
                WriteTableCell(w, cellVal, fo?.Format,
                    inset: new CellInset(0, padRight, padTop, padBottom), boxHeightTwips: fo?.Bounds.Height,
                    lineBreak: ci < colWidths.Count ? TableCellLineBreak(fo, report, colWidths[ci] - padRight) : default,
                    oneLine: PrintsOnOneLine(fo, report),
                    hidden: EitherHidden(DetailDuplicateHidden(fo, cellVal, report), CellSuppressed(fo, report)),
                    holdsText: fo is not null && IsStringField(fo, report));
            }
            foreach (var img in detailImageObjects)
                WriteImageTableCell(w, img);
            if (restCols > 0)
                WriteTableCell(w, string.Empty);
            w.WriteEndElement(); // TableCells
            w.WriteEndElement(); // TableRow
        }
        _detailCellsFixed = false;
        w.WriteEndElement(); // TableRows
        w.WriteEndElement(); // Details

        int pageFooterRows = WriteTableReportFooter(w, report, tableCols, fieldBoundPageFooters ?? new List<Section>(),
            tableLeftTwips);
        var details = report.Sections.Where(s => s.Type == SectionType.Details).ToList();
        bool? detailRowsTogether = details.Count > 1 ? details.Any(s => s.AreaKeepTogether)
            : bandGrid is not null && details.Any(s => SectionPieces(s, report).Count > 1) ? false : null;
        WriteTableCustom(w, pageFooterRows, hasGroups: report.Groups.Count > 0,
            hasReportFooter: report.Sections.Any(s => s.Type == SectionType.ReportFooter && s.HeightTwips > 0 && !AlwaysSuppressed(s)),
            lastGroupWithFooter: report.Groups.Any(g => g.KeepTogether), detailRowsTogether: detailRowsTogether,
            headersRepeat: HasRepeatedGroupHeader(report));

        w.WriteEndElement(); // Table
    }

    /// <summary>
    /// The layout of a report with several Details sections: the bands that print, in
    /// order, and the column grid their objects sit on. <see cref="Starts"/> is every
    /// distinct Left among the grid bands' objects, so each object begins exactly on a
    /// column edge and runs, by ColSpan, to where the next object in its own band begins.
    /// <see cref="Names"/> gives each column the field that starts there, for the group
    /// bands, which match their summaries to detail columns by name.
    /// </summary>
    private sealed record DetailBandGrid(List<int> Starts, List<int> Widths, List<string> Names,
        List<Section> Bands, List<Section> FreeFormBands);

    /// <summary>
    /// Crystal prints each Details section as its own line under every record: Details a,
    /// then Details b, and so on, each at its own height and each suppressed on its own
    /// terms. This converter used to flatten them into one table row with a column per
    /// object across every band, so boyum__Documents' four bands and ten objects came out
    /// as ten columns of one line where Crystal prints four lines, and a band suppressed
    /// outright hid the whole row, because the row took its visibility from whichever band
    /// said so first.
    ///
    /// Now each band is a row. The columns are the union of every band's Lefts: on
    /// boyum__ServiceContract the item band's seven fields and the item-group band's four
    /// share three Lefts and make seven columns between them, and the item-group band's
    /// End Date spans two of them, from where it starts to where its own next field does.
    /// A band the grid cannot express - two objects sharing a Left, or anything that is
    /// not a field (a text, a line, a subreport, an image) - is written free-form instead,
    /// one cell across the table holding each object at its own position, which is how
    /// the header and footer bands of this table are written.
    ///
    /// A band suppressed outright, with no formula to say otherwise, is left out: Crystal
    /// neither draws it nor spaces it, and its objects would only add columns nothing
    /// prints in. So is a band with no height and nothing in it, or only a rule, which Crystal
    /// does not draw.
    ///
    /// Null for a report with one Details section, which keeps the single-row layout.
    /// </summary>
    private DetailBandGrid? BuildDetailBandGrid(List<Section> detailsSections)
    {
        // One band that columns can hold keeps the single-row layout. One they cannot - a
        // card of labels and values stacked down the band, a coloured box behind a record's
        // fields - is written free-form like any other such band: the single-row layout kept
        // only its fields, one column each, so worrall__CountriesAndCapitolCitiesOfTheWorld's
        // labels and box were dropped and its stacked values strung out across the page.
        if (detailsSections.Count < 2
            && (detailsSections.Count == 0 || FitsDetailBandGrid(detailsSections[0])
                || !HasRenderableContent(detailsSections[0])))
            return null;

        var bands = detailsSections
            .Where(s => !(s.Suppress && s.SuppressFormula is null))
            .Where(s => s.Objects.Any(o => o is not LineObject) || s.HeightTwips > 0)
            .ToList();
        var freeForm = bands.Where(b => !FitsDetailBandGrid(b)).ToList();
        var gridObjects = bands.Where(b => !freeForm.Contains(b))
            .SelectMany(b => b.Objects.OfType<FieldObject>())
            .ToList();

        var starts = gridObjects.Select(o => o.Bounds.Left).Distinct().Order().ToList();
        var widths = new List<int>(starts.Count);
        for (int ci = 0; ci < starts.Count; ci++)
        {
            // As in the single-band table, a column runs to the next one's start; the last
            // runs to the right edge of whatever reaches furthest.
            int right = ci + 1 < starts.Count
                ? starts[ci + 1]
                : gridObjects.Max(o => o.Bounds.Left + o.Bounds.Width);
            widths.Add(right > starts[ci] ? right - starts[ci] : 1440);
        }
        var names = starts.Select(left => gridObjects
                .Where(o => o.Bounds.Left == left)
                .Select(o => NormalizeFieldName(o.FieldName))
                .FirstOrDefault() ?? string.Empty)
            .ToList();

        return new DetailBandGrid(starts, widths, names, bands, freeForm);
    }

    // A band the grid can hold: fields only, no two starting at the same place, none
    // carrying a suppression of its own, which only a positioned item can express, and none
    // printed under another it reaches across. An invoice line's remarks under its number and
    // as wide as the line made a column of the few twips between their left edges, and the
    // remarks, held to it, broke after every word. Nor one drawn beneath the bands after it,
    // which is a row of no height.
    private bool FitsDetailBandGrid(Section band) =>
        !_drawnBeneath.Contains(band)
        && !_startsPage.Contains(band)
        && !_shapePieces.ContainsKey(band)
        && band.Objects.All(o => o is FieldObject { SuppressOverride: null })
        && band.Objects.Select(o => o.Bounds.Left).Distinct().Count() == band.Objects.Count
        && !band.Objects.Any(a => band.Objects.Any(b => a.Bounds.Top + a.Bounds.Height <= b.Bounds.Top
            && a.Bounds.Left < b.Bounds.Left + b.Bounds.Width && b.Bounds.Left < a.Bounds.Left + a.Bounds.Width));

    /// <summary>
    /// The Details rows of a report with several Details sections, one per band: see
    /// <see cref="BuildDetailBandGrid"/>. Each object's cell is inset to the object's own
    /// box within the span it was given, horizontally and vertically, exactly as the
    /// single-band row is.
    /// </summary>
    private void WriteDetailBandRows(XmlWriter w, DetailBandGrid grid, ReportDefinition report,
        Dictionary<string, string> dataSetFieldsByName, bool gridColumns, int leadCols, int tableCols,
        int tableLeftTwips)
    {
        if (grid.Bands.Count == 0)
        {
            // Every band is suppressed, and RDL's Details still needs a row.
            StartTableRow(w, TwipsToRdl(1), null);
            w.WriteStartElement("Visibility", RdlNs);
            w.WriteElementString("Hidden", RdlNs, "true");
            w.WriteEndElement();
            w.WriteStartElement("TableCells", RdlNs);
            WriteTableCell(w, string.Empty, colSpan: tableCols);
            w.WriteEndElement(); // TableCells
            w.WriteEndElement(); // TableRow
            return;
        }

        var knownFields = BuildKnownFieldsMap(report);
        var parameterMap = BuildParameterMap(report);
        var groupNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int gi = 0; gi < report.Groups.Count; gi++)
            groupNames[$"Group #{gi + 1} Name"] = GroupNameExpression(report.Groups[gi]);

        int gridRight = grid.Starts.Count > 0 ? grid.Starts[^1] + grid.Widths[^1] : 0;
        // Details in columns fill a cell of the detail height whatever their sections need:
        // the last section takes the rest of it (see BodyColumns).
        int cellRest = DetailCells(report) is var (cell, _)
            ? Math.Max(0, cell.HeightTwips + cell.VerticalGapTwips - grid.Bands.Sum(b => b.HeightTwips))
            : 0;

        foreach (var band in grid.Bands)
        {
            int bottom = band.Objects.Select(o => o.Bounds.Top + o.Bounds.Height).DefaultIfEmpty(0).Max();
            int height = Math.Max(band.HeightTwips, bottom) + (band == grid.Bands[^1] ? cellRest : 0);

            // Free-form needs something to put in its Rectangle: an empty one is fatal to
            // the engine. A band with nothing to show is a blank row of its own height.
            if (HasRenderableContent(band) && (!gridColumns || grid.FreeFormBands.Contains(band)))
            {
                WriteTableFreeFormRow(w, band, report, tableCols, tableLeftTwips);
                if (band == grid.Bands[^1] && cellRest > 0)
                {
                    StartTableRow(w, TwipsToRdl(cellRest), null);
                    w.WriteStartElement("TableCells", RdlNs);
                    WriteTableCell(w, string.Empty, colSpan: tableCols);
                    w.WriteEndElement(); // TableCells
                    w.WriteEndElement(); // TableRow
                }
                continue;
            }

            StartTableRow(w, TwipsToRdl(height > 0 ? height : 240), band);
            WriteRowVisibility(w, band, report);
            w.WriteStartElement("TableCells", RdlNs);
            for (int si = 0; si < leadCols; si++)
                WriteTableCell(w, string.Empty);

            var fields = gridColumns && !grid.FreeFormBands.Contains(band)
                ? band.Objects.OfType<FieldObject>().OrderBy(o => o.Bounds.Left).ToList()
                : [];
            int col = 0;
            bool rowGrows = fields.Any(f => DetailCellGrows(f, report));
            for (int k = 0; k < fields.Count; k++)
            {
                var fo = fields[k];
                int start = grid.Starts.IndexOf(fo.Bounds.Left);
                if (start > col)
                    WriteTableCell(w, string.Empty, colSpan: start - col);
                int end = k + 1 < fields.Count ? grid.Starts.IndexOf(fields[k + 1].Bounds.Left) : grid.Starts.Count;
                int spanWidth = (end < grid.Starts.Count ? grid.Starts[end] : gridRight) - grid.Starts[start];

                string norm = NormalizeFieldName(fo.FieldName);
                if (dataSetFieldsByName.TryGetValue(norm, out string? realColumnName))
                    realColumnName = ColumnRead(fo, realColumnName);
                string value = realColumnName is not null
                    ? WritesLineBreak(norm, report) ? WithoutFinalLineBreak($"Fields!{SanitizeName(realColumnName)}.Value",
                            WritesCarriageReturn(norm, report))
                        : $"=Fields!{SanitizeName(realColumnName)}.Value"
                    : PlacedFieldValue(fo, report, knownFields, groupNames, parameterMap);
                // A name nothing resolves prints blank in a detail cell, as it does in the
                // single-band row, rather than as its own bracketed name on every record.
                if (value.StartsWith('[')) value = string.Empty;

                int padRight = spanWidth > fo.Bounds.Width ? spanWidth - fo.Bounds.Width : 0;
                int padTop = height > 0 ? Math.Max(0, fo.Bounds.Top) : 0;
                // In a cell of fixed height a field's lines run on to the foot of the cell.
                int padBottom = height > 0 && !_detailCellsFixed ? Math.Max(0, height - padTop - fo.Bounds.Height) : 0;
                // A text field that may not grow keeps the height it was drawn at in a row another
                // field grows (see KeepsDrawnHeight).
                bool keepsHeight = KeepsDrawnHeight(fo, report, rowGrows);
                // A field's own suppress formula hides it here as in the single-band row: amounts
                // a parameter suppresses do not print on any line of the band.
                WriteTableCell(w, value, fo.Format, colSpan: end - start,
                    inset: keepsHeight ? default : new CellInset(0, padRight, padTop, padBottom),
                    frame: keepsHeight ? CellFrameTwips(fo, grid.Starts[start]) : null,
                    boxHeightTwips: fo.Bounds.Height,
                    lineBreak: TableCellLineBreak(fo, report, spanWidth - padRight),
                    oneLine: PrintsOnOneLine(fo, report),
                    hidden: EitherHidden(DetailDuplicateHidden(fo, value, report), CellSuppressed(fo, report)),
                    holdsText: IsStringField(fo, report));
                col = end;
            }
            int dataCols = tableCols - leadCols;
            if (col < dataCols)
                WriteTableCell(w, string.Empty, colSpan: dataCols - col);
            w.WriteEndElement(); // TableCells
            w.WriteEndElement(); // TableRow
        }
    }

    // The height an empty Details takes for each record: that of its sections that print.
    private static int EmptyDetailsTwips(List<Section> detailsSections) =>
        detailsSections.Where(s => !s.Suppress && s.SuppressFormula is null).Sum(s => s.HeightTwips);

    // Some Crystal "document card" templates (SAP Business One invoices, transfers, ...)
    // leave Details entirely empty — the whole per-record display lives in Page
    // Header/Footer FieldObjects instead (see tableHeaderSections/fieldBoundPageFooters
    // in WriteBody). There's no real Details Table to route that content into in that
    // case, so this builds the smallest one that can host it: a single full-width
    // column, a Header holding the field-bound Page Header content (RepeatOnNewPage,
    // matching Crystal's own "prints every page" semantics), and one blank Details row —
    // RDL requires at least one ("For TableRows at least one TableRow is required" — a
    // hard rule even though Crystal's own Details has nothing in it either).
    private void WriteHeaderOnlyTable(XmlWriter w, ReportDefinition report,
        List<Section> tableHeaderSections, List<Section> fieldBoundPageFooters, int topOffsetTwips,
        string tableName = "Table1", bool includeReportFooter = true,
        List<Section>? groupBands = null, int detailsSpaceTwips = 0, bool reportFooterText = true)
    {
        groupBands ??= [];
        int width = report.Page.WidthTwips - report.Page.LeftMarginTwips - report.Page.RightMarginTwips;
        if (width <= 0) width = 1440;

        w.WriteStartElement("Table", RdlNs);
        w.WriteAttributeString("Name", tableName);
        if (topOffsetTwips > 0)
            w.WriteElementString("Top", RdlNs, TwipsToRdl(topOffsetTwips));
        w.WriteElementString("DataSetName", RdlNs, "DataSet1");
        w.WriteElementString("Width", RdlNs, TwipsToRdl(width));

        w.WriteStartElement("TableColumns", RdlNs);
        w.WriteStartElement("TableColumn", RdlNs);
        w.WriteElementString("Width", RdlNs, TwipsToRdl(width));
        w.WriteEndElement();
        w.WriteEndElement();

        // Header is optional, and "at least one TableRow" binds here just as it does for
        // Details below — this table is also reached when only *footer* content needs a
        // host, leaving nothing to put in the header band.
        if (tableHeaderSections.Count > 0)
        {
            w.WriteStartElement("Header", RdlNs);
            // A page header prints on every page; a report header once, and a header that
            // repeats breaks no page, so a cover page's New Page After was lost.
            w.WriteElementString("RepeatOnNewPage", RdlNs,
                tableHeaderSections.All(s => s.Type == SectionType.ReportHeader) ? "false" : "true");
            w.WriteStartElement("TableRows", RdlNs);
            foreach (var section in tableHeaderSections)
                WriteTableFreeFormRow(w, section, report, tableCols: 1);
            w.WriteEndElement(); // TableRows
            w.WriteEndElement(); // Header
        }

        if (groupBands.Count > 0)
            WriteBandGroups(w, report, groupBands);

        // A grouped report's empty Details still takes its height for every record, as
        // Crystal lays it out: parking__orders' month headers stand apart by that blank space,
        // one Details height per order. So does a subreport's, under which its object's border is
        // drawn: an address printed as a receipt's cover, over twelve records of an empty 221-twip
        // Details, is underlined 2,652 twips below the address. A table that exists only to
        // give its header band a data scope keeps the row hidden (see below).
        w.WriteStartElement("Details", RdlNs);
        // Those blank records count towards New Page After N Visible Records, as printed ones
        // do: see DetailRecordsPerPageCondition.
        if (detailsSpaceTwips > 0 && RecordsPerPageDetailCondition(report) is { } recordsPerPageCondition)
        {
            w.WriteStartElement("Grouping", RdlNs);
            w.WriteAttributeString("Name", "CrystalDetailRecord");
            w.WriteStartElement("GroupExpressions", RdlNs);
            w.WriteElementString("GroupExpression", RdlNs, $"=Fields!{DetailRowFieldName}.Value");
            w.WriteEndElement(); // GroupExpressions
            w.WriteElementString("PageBreakAtStart", RdlNs, "true");
            w.WriteElementString("PageBreakCondition", RdlNs, recordsPerPageCondition);
            w.WriteEndElement(); // Grouping
        }
        w.WriteStartElement("TableRows", RdlNs);
        StartTableRow(w, detailsSpaceTwips > 0 ? TwipsToRdl(detailsSpaceTwips) : "0pt", null);
        // Hidden, because a Details row is emitted once per row of the DataSet. This table
        // exists only to give its Header band a data scope, so on a report with a couple of
        // thousand rows the placeholder would otherwise lay down a couple of thousand blank
        // rows and push everything below it down the page. It takes no height either: the
        // engine places what follows the table from the table's designed height, the sum of
        // its rows, and the band after this one starts where these rows end. At 1pt the table
        // overlapped that band, which then printed 1pt high, or stayed put when this one grew.
        if (detailsSpaceTwips == 0)
        {
            w.WriteStartElement("Visibility", RdlNs);
            w.WriteElementString("Hidden", RdlNs, "true");
            w.WriteEndElement(); // Visibility
        }
        w.WriteStartElement("TableCells", RdlNs);
        WriteTableCell(w, string.Empty);
        w.WriteEndElement(); // TableCells
        w.WriteEndElement(); // TableRow
        w.WriteEndElement(); // TableRows
        w.WriteEndElement(); // Details

        // The group bands page as a grouped table's do (see WriteTableCustom): a group whose
        // records print nothing still ended with a "last row", and the engine moved the group's
        // footer to the next page with it when the footers after it did not fit as well.
        int pageFooterRows = includeReportFooter
            ? WriteTableReportFooter(w, report, tableCols: 1, fieldBoundPageFooters, reportFooterText: reportFooterText)
            : 0;
        WriteTableCustom(w, pageFooterRows, hasGroups: groupBands.Count > 0, hasReportFooter: false,
            lastGroupWithFooter: report.Groups.Any(g => g.KeepTogether), detailRowsTogether: null,
            headersRepeat: HasRepeatedGroupHeader(report));

        w.WriteEndElement(); // Table
    }

    /// <summary>
    /// With no record to print, Crystal still makes one pass over the sections between the
    /// page header and the report footer: each group's headers, the Details and the group
    /// footers print once, their fields blank and their summaries empty. A collection letter
    /// laid out in group sections prints its text and an empty address, where a table with
    /// no rows prints none of its group or detail rows. So each table gets those rows again
    /// at the top of its footer, in Crystal's order, shown only when its dataset has no rows.
    /// An ungrouped report makes the same pass over its Details, and so does a subreport
    /// given no rows: the Crystal runtime prints its group sections and Details once between
    /// its report header and footer.
    ///
    /// Where the record selection turned away the records that were read and the report
    /// converts database nulls, the pass is over one record that holds every field's default
    /// instead, where that record passes the selection itself: the Crystal runtime prints a
    /// string field blank, a number 0, a formula what it makes of those ("0.0000"), a sum,
    /// average, maximum or minimum 0 and a count 1, and a section suppressed where a sum is 0
    /// does not print. With the option off, with a selection the defaults fail too, or with no
    /// record read at all, the fields stay null and print blank, and so do the summaries.
    /// </summary>
    private string AddNoRowsPass(string rdl, ReportDefinition report, bool subreport)
    {
        System.Xml.Linq.XNamespace ns = RdlNs;
        var doc = System.Xml.Linq.XDocument.Parse(rdl, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        var items = doc.Root?.Element(ns + "Body")?.Element(ns + "ReportItems");
        if (items is null) return rdl;
        var dataSets = doc.Root!.Element(ns + "DataSets")?.Elements(ns + "DataSet").ToList() ?? [];

        IEnumerable<System.Xml.Linq.XElement> RowsOf(System.Xml.Linq.XElement? band) =>
            band?.Element(ns + "TableRows")?.Elements(ns + "TableRow") ?? [];
        static bool AlwaysHidden(System.Xml.Linq.XElement row, System.Xml.Linq.XNamespace ns) =>
            row.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.Trim() is "true";

        bool changed = false;
        // Nor does such a subreport print its report header and footer, which keep their room: a
        // project's page of resources, its heading in the report header, is blank with none.
        if (BlankWithoutRows)
        {
            foreach (var item in items.Elements(ns + "Table")
                         .SelectMany(t => RowsOf(t.Element(ns + "Header")).Concat(RowsOf(t.Element(ns + "Footer"))))
                         .SelectMany(r => r.Element(ns + "TableCells")!.Elements(ns + "TableCell"))
                         .SelectMany(c => c.Element(ns + "ReportItems")?.Elements() ?? [])
                         .Concat(items.Elements().Where(e => e.Name != ns + "Table")).ToList())
            {
                string? hidden = EitherHidden(item.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.Trim(),
                    "=CountRows(\"DataSet1\") = 0");
                item.Element(ns + "Visibility")?.Remove();
                item.Add(new System.Xml.Linq.XElement(ns + "Visibility", new System.Xml.Linq.XElement(ns + "Hidden", hidden)));
                changed = true;
            }
        }
        foreach (var table in items.Elements(ns + "Table"))
        {
            var groups = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToList() ?? [];
            var source = groups.SelectMany(g => RowsOf(g.Element(ns + "Header")))
                .Concat(RowsOf(table.Element(ns + "Details")))
                .Concat(Enumerable.Reverse(groups).SelectMany(g => RowsOf(g.Element(ns + "Footer"))))
                .Where(r => !AlwaysHidden(r, ns))
                .ToList();
            if (source.Count == 0) continue;

            // A group's scope does not reach the table's footer, and over no rows a summary
            // has nothing to print.
            var scopes = groups.Select(g => g.Element(ns + "Grouping")?.Attribute("Name")?.Value)
                .OfType<string>().Select(n => $"\"{n}\"").ToList();
            string dataSet = table.Element(ns + "DataSetName")?.Value ?? "DataSet1";

            // Crystal's record of defaults, where the report converts database nulls and a record
            // selection (the DataSet's filter) turned away the records read. The runtime makes
            // its pass over that record only where the record passes the selection itself:
            // {Amount} = 0 does, {Years} = 1 does not, and then the fields are null as before.
            // So the pass is written twice, each shown on the selection's answer for defaults.
            Dictionary<string, string?>? dataSetFields = null;
            string? passesOnDefaults = null;
            if (report.ConvertDatabaseNulls && !BlankWithoutRows
                && dataSets.FirstOrDefault(d => d.Attribute("Name")?.Value == dataSet) is { } ds
                && ds.Element(ns + "Filters")?.Element(ns + "Filter")?.Element(ns + "FilterExpression")?.Value is { } filter
                && filter.StartsWith('='))
            {
                dataSetFields = ds.Element(ns + "Fields")?.Elements(ns + "Field")
                    .Where(f => f.Attribute("Name") is not null)
                    .GroupBy(f => f.Attribute("Name")!.Value, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Element(ns + "Value")?.Value, StringComparer.OrdinalIgnoreCase);
                passesOnDefaults = dataSetFields is null ? null : OnDefaultRecord(filter, dataSetFields);
                if (passesOnDefaults is null || ContainsAggregateCall(passesOnDefaults))
                    (dataSetFields, passesOnDefaults) = (null, null);
            }

            var rows = Pass(null, "_NoRows", passesOnDefaults is null ? null : $"({passesOnDefaults[1..]})");
            if (dataSetFields is not null)
                rows.AddRange(Pass(dataSetFields, "_Default_NoRows", $"Not ({passesOnDefaults![1..]})"));

            List<System.Xml.Linq.XElement> Pass(Dictionary<string, string?>? fields, string suffix, string? hiddenToo)
            {
                var rows = source.Select(r => new System.Xml.Linq.XElement(r)).ToList();
                // An item's name must be unique in the report, so each copied one is renamed, and
                // a reference to it among these rows with it. A subreport's parameter names the
                // subreport's own parameter and keeps its name.
                var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var e in rows.SelectMany(r => r.Descendants()))
                    if (e.Attribute("Name") is { } name && e.Name.LocalName != "Parameter")
                        name.Value = renamed[name.Value] = name.Value + suffix;
                foreach (var text in rows.SelectMany(r => r.DescendantNodes()).OfType<System.Xml.Linq.XText>().ToList())
                {
                    if (!text.Value.StartsWith('=')) continue;
                    // Over no record a formula that reads the data prints nothing, rather than what
                    // it makes of empty fields ("UNKNOWN TYPE"), and a colour formula on the record
                    // number colours nothing: the Crystal runtime prints a pick list's Details band
                    // with no rows blank and white. A formula of parameters and constants prints.
                    // Over the record of defaults each expression reads the defaults.
                    if (fields is not null && OnDefaultRecord(text.Value, fields) is { } onDefault)
                        text.Value = onDefault;
                    else if (text.Parent?.Parent?.Name.LocalName != "Visibility")
                        text.Value = FieldReference.Replace(text.Value, m =>
                            IsDataFreeFormula(m.Groups[1].Value, []) ? m.Value : "Nothing");
                    if (text.Parent?.Ancestors(ns + "Style").Any() == true && ContainsAggregateCall(text.Value))
                    {
                        text.Parent.Remove();
                        continue;
                    }
                    if (text.Parent?.Name.LocalName == "Value"
                        && (ContainsAggregateCall(text.Value) || scopes.Any(s => text.Value.Contains(s, StringComparison.Ordinal))))
                    {
                        text.Value = "";
                        continue;
                    }
                    if (scopes.Any(s => text.Value.Contains(s, StringComparison.Ordinal)))
                    {
                        text.Parent?.Remove();
                        continue;
                    }
                    text.Value = NoRowsReference.Replace(text.Value, m =>
                        renamed.TryGetValue(m.Groups[2].Value, out var to) ? m.Groups[1].Value + to + m.Groups[3].Value : m.Value);
                }

                // A subreport set to Suppress Blank Subreport prints none of the pass, and keeps the
                // room of it: each cell is left empty at its row's height.
                if (BlankWithoutRows)
                    foreach (var cellItems in rows.SelectMany(r => r.Element(ns + "TableCells")!.Elements(ns + "TableCell"))
                                 .Select(tc => tc.Element(ns + "ReportItems")).OfType<System.Xml.Linq.XElement>().ToList())
                        cellItems.ReplaceNodes(new System.Xml.Linq.XElement(ns + "Textbox",
                            new System.Xml.Linq.XAttribute("Name", $"Textbox_{++_textboxCounter}_NoRows"),
                            new System.Xml.Linq.XElement(ns + "Value", "")));
                foreach (var row in rows)
                {
                    var visibility = row.Element(ns + "Visibility");
                    string? own = visibility?.Element(ns + "Hidden")?.Value.Trim();
                    // A subreport's section suppressed by a formula on a field prints in the pass:
                    // over no record the field is null, the formula answers nothing, and null does
                    // not suppress. The Crystal runtime prints a register subreport's sub-code line,
                    // suppressed where the sub-code is empty, under each employee it has no records
                    // for; a subreport set to Suppress Blank Subreport keeps its room.
                    if (subreport && own is not null && FieldReference.IsMatch(own))
                        own = null;
                    string? hidden = EitherHidden(own,
                        $"=CountRows(\"{dataSet}\") > 0" + (hiddenToo is null ? "" : " OrElse " + hiddenToo));
                    visibility?.Remove();
                    row.Element(ns + "Height")!.AddAfterSelf(
                        new System.Xml.Linq.XElement(ns + "Visibility", new System.Xml.Linq.XElement(ns + "Hidden", hidden)));
                }
                return rows;
            }

            // The engine counts a footer's hidden rows at their height when it decides whether
            // the footer fits on the page, unless a row of it can shrink; then each row counts
            // as tall as it prints. Without this always-hidden row whose textbox can shrink,
            // a report with rows had its last group pushed onto a page of its own to make
            // room for rows that do not print.
            int columns = table.Element(ns + "TableColumns")?.Elements(ns + "TableColumn").Count() ?? 1;
            var cell = new System.Xml.Linq.XElement(ns + "TableCell");
            if (columns > 1)
                cell.Add(new System.Xml.Linq.XElement(ns + "ColSpan", columns));
            cell.Add(new System.Xml.Linq.XElement(ns + "ReportItems",
                new System.Xml.Linq.XElement(ns + "Textbox", new System.Xml.Linq.XAttribute("Name", $"Textbox_{++_textboxCounter}_NoRows"),
                    new System.Xml.Linq.XElement(ns + "Value", ""),
                    new System.Xml.Linq.XElement(ns + "CanShrink", "true"))));
            rows.Add(new System.Xml.Linq.XElement(ns + "TableRow",
                new System.Xml.Linq.XElement(ns + "Height", "1pt"),
                new System.Xml.Linq.XElement(ns + "Visibility", new System.Xml.Linq.XElement(ns + "Hidden", "true")),
                new System.Xml.Linq.XElement(ns + "TableCells", cell)));

            var footer = table.Element(ns + "Footer");
            if (footer is null)
                table.Add(footer = new System.Xml.Linq.XElement(ns + "Footer"));
            var footerRows = footer.Element(ns + "TableRows");
            if (footerRows is null)
                footer.AddFirst(footerRows = new System.Xml.Linq.XElement(ns + "TableRows"));
            footerRows.AddFirst(rows);
            changed = true;
        }
        return changed
            ? doc.Declaration + doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting)
            : rdl;
    }

    /// <summary>
    /// Writes each list with a line for each group (<see cref="PrintTimeVariables.GroupLinesMarker"/>)
    /// as a table in the report footer, over the footer's records, with a row for each of the
    /// report's outermost groups: a register's footer lists every business with its total. In a
    /// text box the report footer has no group to read, and an aggregate over one there is the
    /// last group's. The rows are the box's lines, a line high each, in the groups' order, and
    /// one that may not grow prints only those it has room for: often the first group's alone.
    /// </summary>
    private static string WriteGroupLines(string rdl)
    {
        if (!rdl.Contains(PrintTimeVariables.GroupLinesMarker, StringComparison.Ordinal)) return rdl;
        System.Xml.Linq.XNamespace ns = RdlNs;
        var doc = System.Xml.Linq.XDocument.Parse(rdl, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        static System.Xml.Linq.XElement Element(System.Xml.Linq.XName name, params object?[] content) => new(name, content);
        string start = $"={PrintTimeVariables.GroupLinesMarker}(";
        foreach (var value in doc.Descendants().Where(e => !e.HasElements
                     && e.Value.Contains(PrintTimeVariables.GroupLinesMarker, StringComparison.Ordinal)).ToList())
        {
            string line = value.Value;
            value.Value = "";
            if (value.Parent is not { } box || box.Name != ns + "Textbox" || value.Name != ns + "Value" || !line.StartsWith(start, StringComparison.Ordinal)
                || box.Ancestors(ns + "Table").FirstOrDefault()?.Element(ns + "TableGroups")?.Element(ns + "TableGroup") is not { } group)
                continue;
            value.Value = "=" + line[start.Length..^1];
            string name = box.Attribute("Name")!.Value;
            string height = box.Element(ns + "Style")?.Element(ns + "LineHeight")?.Value ?? "12pt";
            var grouping = group.Element(ns + "Grouping")!;
            System.Xml.Linq.XElement? visibility = null;
            if (box.Element(ns + "CanGrow")?.Value != "true")
            {
                static double Twips(string size) => 20 * double.Parse(size.Replace("pt", ""), System.Globalization.CultureInfo.InvariantCulture);
                int lines = CrystalLinesIn((int)Math.Round(Twips(box.Element(ns + "Height")!.Value)), Twips(height));
                string groupedBy = grouping.Descendants(ns + "GroupExpression").First().Value[1..];
                visibility = Element(ns + "Visibility", Element(ns + "Hidden",
                    $"=RunningValue({groupedBy}, CountDistinct, Nothing) > {lines}"));
            }
            var table = Element(ns + "Table", new System.Xml.Linq.XAttribute("Name", name + "_Lines"),
                box.Element(ns + "Top"), box.Element(ns + "Left"), box.Element(ns + "Width"), box.Element(ns + "ZIndex"), box.Element(ns + "Visibility"),
                Element(ns + "TableColumns", Element(ns + "TableColumn", Element(ns + "Width", box.Element(ns + "Width")!.Value))));
            foreach (string placed in new[] { "Top", "Left", "Width", "Height", "ZIndex", "Visibility", "CanGrow" })
                box.Element(ns + placed)?.Remove();
            box.ReplaceWith(table);
            table.Add(Element(ns + "TableGroups", Element(ns + "TableGroup",
                Element(ns + "Grouping", new System.Xml.Linq.XAttribute("Name", name + "_Group"),
                    grouping.Element(ns + "GroupExpressions"), grouping.Element(ns + "Filters")),
                group.Element(ns + "Sorting"),
                Element(ns + "Footer", Element(ns + "TableRows", Element(ns + "TableRow", Element(ns + "Height", height), visibility,
                    Element(ns + "TableCells", Element(ns + "TableCell", Element(ns + "ReportItems", box)))))))));
        }
        return doc.Declaration is { } declaration ? declaration + doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting)
            : doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
    }

    // TrailingRoomTwips as a last, empty row of the last table's footer: a subreport ends
    // where its last table does.
    //
    // So do the empty report footers a subreport ends with. Crystal prints a section that
    // holds nothing at its height unless it is suppressed, and the subreport's object, with
    // any frame it has, grows to hold it: a bill's usage chart, in a 115.2pt group footer
    // followed by an empty 30pt report footer, stands in a frame 145.2pt tall.
    private string AddTrailingRoom(string rdl, ReportDefinition report)
    {
        int room = TrailingRoomTwips + (Root is not null && !ReferenceEquals(Root, report)
            ? EmptyLastReportFootersTwips(report, _shapePieces.ContainsKey)
            : 0);
        if (room <= 0) return rdl;
        System.Xml.Linq.XNamespace ns = RdlNs;
        var doc = System.Xml.Linq.XDocument.Parse(rdl, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        var table = doc.Root?.Element(ns + "Body")?.Element(ns + "ReportItems")?.Elements(ns + "Table").LastOrDefault();
        if (table is null) return rdl;

        int columns = table.Element(ns + "TableColumns")?.Elements(ns + "TableColumn").Count() ?? 1;
        var cell = new System.Xml.Linq.XElement(ns + "TableCell");
        if (columns > 1)
            cell.Add(new System.Xml.Linq.XElement(ns + "ColSpan", columns));
        var blank = new System.Xml.Linq.XElement(ns + "Textbox", new System.Xml.Linq.XAttribute("Name", $"Textbox_{++_textboxCounter}_Room"),
            new System.Xml.Linq.XElement(ns + "Value", ""));
        cell.Add(new System.Xml.Linq.XElement(ns + "ReportItems", Root is null || ReferenceEquals(Root, report) || !StartsPageAtBlankFooter(report) ? blank
            : new System.Xml.Linq.XElement(ns + "Rectangle", new System.Xml.Linq.XAttribute("Name", $"Rectangle_{++_textboxCounter}"),
                new System.Xml.Linq.XElement(ns + "PageBreakAtStart", "true"),
                new System.Xml.Linq.XElement(ns + "ReportItems", blank))));
        var row = new System.Xml.Linq.XElement(ns + "TableRow",
            new System.Xml.Linq.XElement(ns + "Height", TwipsToRdl(room)),
            new System.Xml.Linq.XElement(ns + "TableCells", cell));

        var footer = table.Element(ns + "Footer");
        if (footer is null)
        {
            footer = new System.Xml.Linq.XElement(ns + "Footer");
            // A Footer follows the table's Details in the element order the engine reads.
            (table.Element(ns + "Details") ?? table.Element(ns + "TableGroups") ?? table.Elements().Last()).AddAfterSelf(footer);
        }
        var footerRows = footer.Element(ns + "TableRows");
        if (footerRows is null)
            footer.AddFirst(footerRows = new System.Xml.Linq.XElement(ns + "TableRows"));
        footerRows.Add(row);
        return doc.Declaration + doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
    }

    // Whether a subreport starts a new page at the empty footers it ends with
    // (EmptyLastReportFootersTwips): its report footer holds nothing, prints, and has New Page
    // Before on. Crystal prints an aged summary of two parts on three pages: the second part, a
    // subreport in the report footer whose own footer is such a one, does not fit with that
    // break on the page the first part ends on, so it prints whole on page 2, and page 3 holds
    // the blank footer. A like report whose subreport has that footer suppressed prints both
    // parts on one page, and five more have the pages this gives. A report header's New Page
    // Before is on by default and starts no page, in a subreport as in a report.
    private static bool StartsPageAtBlankFooter(ReportDefinition sub)
    {
        var footers = sub.Sections.Where(s => s.Type == SectionType.ReportFooter).ToList();
        return footers.FirstOrDefault() is { NewPageBefore: true, NewPageBeforeFormula: null }
            && footers.All(s => s.Objects.Count == 0 || s.Suppress && s.SuppressFormula is null)
            && footers[0] is { Suppress: false, SuppressFormula: null } && EmptyLastReportFootersTwips(sub) > 0;
    }

    // The height of the report footers a report ends with that hold nothing and print: not
    // suppressed, by their box or a formula. A footer whose box hides it and has no formula
    // never prints, so it ends nothing: Crystal still prints an empty footer above it at its
    // height, a subreport's 100-twip one above a suppressed last footer putting that much room
    // under the subreport. Suppress Blank Section does not hide a footer with nothing in it:
    // the Crystal runtime keeps that footer's room under the subreport with the option on.
    internal static int EmptyLastReportFootersTwips(ReportDefinition report, Func<Section, bool>? printed = null) =>
        report.Sections.Where(s => s.Type == SectionType.ReportFooter).Reverse()
            .SkipWhile(s => s.Suppress && s.SuppressFormula is null)
            .TakeWhile(s => s.Objects.Count == 0 && !s.Suppress && s.SuppressFormula is null && printed?.Invoke(s) != true)
            .Sum(s => Math.Max(0, s.HeightTwips));

    /// <summary>
    /// An expression of the no-records pass as it reads on Crystal's record of defaults (see
    /// AddNoRowsPass), or null when it grows too long to write. Each field reads its default:
    /// a column the report converts nulls of gives the default its DataSet field gives a null,
    /// a date or picture stays null, and a formula is its own expression read the same way. A
    /// summary over the one record is the record's value, and a count of it 1.
    /// </summary>
    private string? OnDefaultRecord(string expr, Dictionary<string, string?> fields)
    {
        string Read(string e, int depth) => FieldReference.Replace(e, m =>
        {
            string name = m.Groups[1].Value;
            if (IsDataFreeFormula(name, [])) return m.Value;
            if (depth >= 12 || !fields.TryGetValue(name, out string? value) || value is null || !value.StartsWith('='))
                return "Nothing";
            if (StoredValueDefault.Match(value) is { Success: true } stored)
                return stored.Groups[2].Value;
            return "(" + Read(value[1..], depth + 1) + ")";
        });
        string result = OneRecordSummaries(Read(expr, 0));
        return result.Length > 100_000 ? null : result;
    }

    // A converted-null column's DataSet field: its stored value, or the default for a null.
    private static readonly System.Text.RegularExpressions.Regex StoredValueDefault =
        new(@"^=IIf\(Fields!([A-Za-z0-9_]+)\.Value <> Nothing, Fields!\1\.Value, (.+)\)$");

    private static readonly System.Text.RegularExpressions.Regex OneRecordSummary =
        new(@"(?<![\w.!])(Sum|Avg|Min|Max|First|Last|CountDistinct|Count|RowNumber|Previous|Next)\s*\(");

    // Summaries over one record: a sum, average, maximum, minimum, first or last is the
    // record's value, a count and the record number 1, and the record before or after it null.
    // Another aggregate (a running value, a count of the DataSet's rows) is left as it is.
    private static string OneRecordSummaries(string expr)
    {
        for (int guard = 0; guard < 10_000; guard++)
        {
            var m = OneRecordSummary.Matches(expr).FirstOrDefault(x => expr[..x.Index].Count(c => c == '"') % 2 == 0);
            if (m is null) break;
            int open = m.Index + m.Length - 1, depth = 0, close = -1, argEnd = -1;
            bool quoted = false;
            for (int i = open; i < expr.Length && close < 0; i++)
            {
                char c = expr[i];
                if (c == '"') quoted = !quoted;
                else if (quoted) continue;
                else if (c == '(') depth++;
                else if (c == ')' && --depth == 0) close = i;
                else if (c == ',' && depth == 1 && argEnd < 0) argEnd = i;
            }
            if (close < 0) break;
            string first = expr[(open + 1)..(argEnd < 0 ? close : argEnd)];
            string with = m.Groups[1].Value switch
            {
                "Count" or "CountDistinct" or "RowNumber" => "1",
                "Previous" or "Next" => "Nothing",
                _ => "(" + first + ")",
            };
            expr = expr[..m.Index] + with + expr[(close + 1)..];
        }
        return expr;
    }

    // A name an expression refers to: a scope in quotes, or a report item.
    private static readonly System.Text.RegularExpressions.Regex NoRowsReference =
        new(@"(""|ReportItems!)([A-Za-z_][A-Za-z0-9_]*)(""|\b)");

    // Report headers that need a data scope, each as a full-width table of its own where it
    // starts, below the report headers above it, and carrying no report footer - the details
    // or header-only table owns that. ConsolidatedBalanceSheet's title block (a print date
    // beside it) is the first of four report headers; written after all four, it printed
    // below the liabilities instead of at the top of the page. Adjacent ones are not rows of
    // one table: the engine keeps a table's header rows together, and Crystal moves a report
    // header that does not fit to the next page alone, leaving the ones above it where they are.
    private void WriteRoutedReportHeaders(XmlWriter w, ReportDefinition report, List<Section> routed)
    {
        var headers = report.Sections.Where(s => s.Type == SectionType.ReportHeader).ToList();
        int run = 0;
        for (int i = 0; i < headers.Count; i++)
        {
            if (!routed.Contains(headers[i])) continue;
            run++;
            WriteHeaderOnlyTable(w, report, [headers[i]], [],
                topOffsetTwips: ReportHeaderSpaceTwips(headers.Take(i)),
                tableName: run == 1 ? "TableReportHeader" : $"TableReportHeader{run}",
                includeReportFooter: false);
        }
    }

    // A group level's New Page Before and After, on the Grouping being written: the details
    // table's groups and the band groups alike.
    private void WriteGroupPageBreaks(XmlWriter w, ReportDefinition report, int gi)
    {
        var (breakBefore, breakAfter, pageBreakExpr, source) = GroupPageBreaks(report, gi);
        // New Page After N Visible Records, where a record that opens this group comes after
        // every Nth: the page starts before the group's header (see RecordsPerPageAcrossGroups).
        if (RecordsPerPageGroupBreak(report, gi) is { } recordsBreak
            && OwnBreakBeforeGroup(report, gi) is var (moot, own) && !moot)
        {
            string field = $"CrystalNewPageGroup{gi + 1}";
            _recordPositionFields[field] = own is null ? $"={recordsBreak}" : $"=({own}) Or ({recordsBreak})";
            (breakBefore, breakAfter, pageBreakExpr) = (true, false, null);
            w.WriteElementString("PageBreakAtStart", RdlNs, "true");
            w.WriteElementString("PageBreakCondition", RdlNs, $"=Fields!{field}.Value");
        }
        else
        {
            if (breakBefore)
                w.WriteElementString("PageBreakAtStart", RdlNs, "true");
            if (breakAfter)
                w.WriteElementString("PageBreakAtEnd", RdlNs, "true");
        }
        // PageBreakCondition is parsed in Grouping context, where the engine bans
        // aggregate functions outright — and Crystal's page-break formulas reach
        // for them constantly: "Not OnLastRecord" ("break after each group but the
        // last") transpiles to RowNumber(), and "break when the next row starts a new
        // customer" to Next(). A calculated field may hold them, and the condition reads
        // the field: the engine tests it on the group's first row for a break before and
        // its last for one after, the records Crystal evaluates the header's and the
        // footer's formula on. Summaries over the whole report go in the field too (see
        // ReportWideCondition). Any other aggregate leaves the static break without the
        // condition, an approximation rather than a fatal parse error.
        if (pageBreakExpr is not null)
        {
            if (!ContainsAggregateCall(pageBreakExpr))
                w.WriteElementString("PageBreakCondition", RdlNs, pageBreakExpr);
            else if ((ReadsOnlyRecordPosition(pageBreakExpr) ? pageBreakExpr : ReportWideCondition(pageBreakExpr, source)) is { } held)
            {
                string field = $"CrystalNewPageGroup{gi + 1}";
                _recordPositionFields[field] = held;
                w.WriteElementString("PageBreakCondition", RdlNs, $"=Fields!{field}.Value");
            }
        }
        // Reset Page Number After on the level's footer starts the page numbering again on the
        // page after the group, its page number and its total page count both: Crystal prints
        // "Page 1 of 1" on each of five one-group pages that read "Page 1 of 5" to "5 of 5"
        // without it. Only after a footer that prints - a suppressed one resets nothing. The
        // engine resets the numbering on a page its group's break starts, which is where
        // Crystal's next page begins whether the break is written before or after. The page
        // the footer ends on also ends the numbering (WriteResetPageNumberAfterRow); the break
        // is kept for an engine that does not know that. A header's reset is not the group's
        // break: Crystal starts the count again after the page the header prints on.
        bool resets = (breakBefore || breakAfter) && report.Sections.Any(s =>
            s.Type == SectionType.GroupFooter && s.GroupLevel == gi && s.ResetPageNumber && !s.Suppress);
        // A header's new page written as a break after comes between groups, not after the last:
        // what the report ends with prints under that one. Only for the outermost group: an
        // inner group's last instance has the next outer group's first after it, on a new page.
        bool between = gi == 0 && breakAfter && !report.Sections.Any(s =>
            s.Type == SectionType.GroupFooter && s.GroupLevel == gi && (s.NewPageAfter || !string.IsNullOrWhiteSpace(s.NewPageAfterFormula)));
        if (resets || between)
        {
            w.WriteStartElement("PageBreak", RdlNs);
            if (between)
                w.WriteElementString("BreakLocation", RdlNs, "Between");
            if (resets)
                w.WriteElementString("ResetPageNumber", RdlNs, "true");
            w.WriteEndElement(); // PageBreak
        }
    }

    // A group level's own New Page Before and After: where the break goes, the condition that
    // gates it (null for none) and the Crystal formula that condition came from.
    private static (bool Before, bool After, string? Condition, string? Source) GroupPageBreaks(ReportDefinition report, int gi)
    {
        // A page-break formula supersedes the static checkbox (same precedence as
        // section suppression) and gates the break via PageBreakCondition —
        // PageBreakAtStart/AtEnd choose *where*, PageBreakCondition gates *whether*.
        // RDL's Grouping has only one PageBreakCondition shared by both directions;
        // when Crystal attaches formulas to both NewPageBefore and NewPageAfter,
        // the before-formula wins (rare — most reports use at most one direction).
        // Any section of the level can carry the break, not only its first: a statement's
        // footer is several sections, and New Page After sits on the last of them, or on
        // the area that holds them all (see RptParser.ParseArea).
        var ghBreaks = report.Sections.FirstOrDefault(s => s.Type == SectionType.GroupHeader && s.GroupLevel == gi
            && (s.NewPageBefore || TranspileNewPageBeforeFormula(s.NewPageBeforeFormula, report) is not null)
            && !BreaksWithinHeader(report, s, after: false));
        var gfBreaks = report.Sections.FirstOrDefault(s => s.Type == SectionType.GroupFooter && s.GroupLevel == gi
            && (s.NewPageAfter || TranspileNewPageAfterFormula(s.NewPageAfterFormula, report) is not null)
            && !BreaksWithinFooter(report, s, after: true));
        string? npbExpr = ghBreaks is not null ? TranspileNewPageBeforeFormula(ghBreaks.NewPageBeforeFormula, report) : null;
        string? npaExpr = gfBreaks is not null ? TranspileNewPageAfterFormula(gfBreaks.NewPageAfterFormula, report) : null;
        bool breakBefore = npbExpr is not null || ghBreaks?.NewPageBefore == true;
        bool breakAfter = npaExpr is not null || gfBreaks?.NewPageAfter == true;
        // New Page After on a group header that prints nothing is a new page between
        // groups: Crystal starts no page from an empty one, so the first group stays
        // on page 1 and each later one starts a page. A cheque register sets it, as
        // "Not OnLastRecord", on a suppressed header, and printed every cheque on a
        // page of its own where ours ran them on together.
        if (!breakBefore && !breakAfter && BreaksAfterAnEmptyHeader(report, gi))
        {
            if (EmptyHeaderBreakCondition(report, gi) is { } condition)
                (breakBefore, npbExpr) = (true, condition);
            else
                breakAfter = true;
        }
        // A footer's New Page After formula on the outermost group, read on the group's last
        // record, is the next group's break before, read on the record before its first.
        else if (gi == 0 && !breakBefore && npaExpr is not null && ContainsRecordPosition(npaExpr)
                 && ReadsOnlyRecordPosition(npaExpr) && ReadOnTheRecordBefore(npaExpr[1..]) is { } shifted)
            (breakBefore, breakAfter, npbExpr) = (true, false, $"=RowNumber(Nothing) > 1 And ({shifted})");
        // Crystal starts no new page before the first group: New Page Before means a
        // new page between groups. The engine breaks before the first instance too,
        // which left page 1 of USA-Orders-Pct-colored holding only its headers. Between
        // groups is also "after every group but the last", which is what PageBreakAtEnd
        // means, so an unconditional break before is written as one after. A condition
        // the engine can use keeps the break where Crystal put it.
        if (breakBefore && (npbExpr is null || ContainsAggregateCall(npbExpr) && !ReadsOnlyRecordPosition(npbExpr)))
            (breakBefore, breakAfter) = (false, true);
        string? source = npbExpr is null ? gfBreaks?.NewPageAfterFormula
            : ghBreaks?.NewPageBeforeFormula is { } before && TranspileNewPageBeforeFormula(before, report) == npbExpr ? before
            : npaExpr is not null ? gfBreaks?.NewPageAfterFormula
            : report.Sections.FirstOrDefault(s => s.Type == SectionType.GroupHeader && s.GroupLevel == gi
                && !string.IsNullOrWhiteSpace(s.NewPageAfterFormula))?.NewPageAfterFormula;
        return (breakBefore, breakAfter, npbExpr ?? npaExpr, source);
    }

    /// <summary>
    /// Whether a group footer section's own New Page Before or After starts a page within the
    /// footer. Crystal breaks right there: an invoice's footer of four sections breaks after
    /// its second when the next record is another customer's, and its remittance slip, printed
    /// at the foot of the page, goes to the foot of a page of its own, where a break at the
    /// group's end left the slip under the invoice; a daily list's last footer section, a
    /// summary set to start a new page, printed under the list. New Page After set on the
    /// footer's area is read onto its last section and New Page Before onto its first, and an
    /// area's formula onto every section, so a formula is the section's own only where
    /// another section of the footer does not share it, and one all share breaks before the
    /// first section (after the last is the group's own break, WriteGroupPageBreaks).
    /// Crystal starts no page from an empty one: where nothing but the page header can print
    /// before the break - every header, details and other footer section suppressed - the
    /// first group's break would start the report on an empty page, and each later one falls
    /// right after the group before. That is the group's own break, between groups.
    /// </summary>
    private static bool BreaksWithinFooter(ReportDefinition report, Section section, bool after)
    {
        if (section.Type != SectionType.GroupFooter)
            return false;
        var level = report.Sections.Where(s => s.Type == SectionType.GroupFooter && s.GroupLevel == section.GroupLevel).ToList();
        int index = level.IndexOf(section);
        // A formula that is only a comment says nothing: the checkbox decides, and it does not
        // make a formula the other sections share (the area's) one of their own.
        string? Formula(Section s)
        {
            string? f = after ? s.NewPageAfterFormula : s.NewPageBeforeFormula;
            return (after ? TranspileNewPageAfterFormula(f, report) : TranspileNewPageBeforeFormula(f, report)) is null ? null : f;
        }
        string? formula = Formula(section);
        bool own = formula is null
            ? (after ? section.NewPageAfter : section.NewPageBefore)
            : level.Any(s => Formula(s) != formula
                  && (Formula(s) is not null || string.IsNullOrWhiteSpace(after ? s.NewPageAfterFormula : s.NewPageBeforeFormula)))
              || (!after && index == 0);
        int position = after ? index + 1 : index;
        return own && (!after || level.Skip(position).Any(s => !NeverPrints(s, report)))
            && !report.Sections.Where(s => s.Type is SectionType.ReportHeader or SectionType.GroupHeader or SectionType.Details
                    || s.Type == SectionType.GroupFooter && s.GroupLevel != section.GroupLevel)
                .Concat(level.Take(position)).All(s => NeverPrints(s, report));
    }

    /// <summary>
    /// Whether a group header section's own New Page Before or After starts a page within the
    /// header, between two of its sections. Crystal breaks right there, on every instance of
    /// the group, the first included: an invoice whose header is a dozen sections, the last a
    /// set of supporting details set to start a new page, prints the details on a page of
    /// their own, where they ran on under the invoice. Only where a section of the header
    /// that can print comes before the break and one comes after it; a break before the
    /// header's first section, or before sections that print nothing, is the group's own,
    /// between groups (WriteGroupPageBreaks). A section's formula is its own as a footer's is
    /// (see BreaksWithinFooter).
    /// </summary>
    private static bool BreaksWithinHeader(ReportDefinition report, Section section, bool after)
    {
        if (section.Type != SectionType.GroupHeader)
            return false;
        var level = report.Sections.Where(s => s.Type == SectionType.GroupHeader && s.GroupLevel == section.GroupLevel).ToList();
        int index = level.IndexOf(section);
        string? Formula(Section s)
        {
            string? f = after ? s.NewPageAfterFormula : s.NewPageBeforeFormula;
            return (after ? TranspileNewPageAfterFormula(f, report) : TranspileNewPageBeforeFormula(f, report)) is null ? null : f;
        }
        string? formula = Formula(section);
        bool own = formula is null
            ? (after ? section.NewPageAfter : section.NewPageBefore)
            : level.Any(s => Formula(s) != formula
                  && (Formula(s) is not null || string.IsNullOrWhiteSpace(after ? s.NewPageAfterFormula : s.NewPageBeforeFormula)));
        int position = after ? index + 1 : index;
        return own && level.Take(position).Any(s => !NeverPrints(s, report))
            && level.Skip(position).Any(s => !NeverPrints(s, report));
    }

    private static bool BreaksWithinBand(ReportDefinition report, Section section, bool after) =>
        BreaksWithinFooter(report, section, after) || BreaksWithinHeader(report, section, after);

    // A section that prints nothing on any record: no height, or suppressed with no formula
    // that could show it.
    private static bool NeverPrints(Section section, ReportDefinition report) =>
        section.HeightTwips <= 0
        || (TranspileSuppressFormula(section.SuppressFormula, report) ?? (section.Suppress ? "true" : null)) == "true";

    // Whether a break row before or after a header or footer section comes right after another
    // that always breaks, with only sections that print nothing between them.
    private static bool FollowsAnUnconditionalBreak(ReportDefinition report, Section section, bool after)
    {
        var level = report.Sections.Where(s => s.Type == section.Type && s.GroupLevel == section.GroupLevel).ToList();
        bool Always(Section s, bool afterIt) => BreaksWithinBand(report, s, afterIt) && (afterIt
            ? TranspileNewPageAfterFormula(s.NewPageAfterFormula, report)
            : TranspileNewPageBeforeFormula(s.NewPageBeforeFormula, report)) is null;
        int i = level.IndexOf(section);
        if (!after && i > 0 && Always(level[i - 1], afterIt: true))
            return true;
        for (int j = after ? i : i - 1; j >= 0 && NeverPrints(level[j], report); j--)
            if (Always(level[j], afterIt: false) || j > 0 && Always(level[j - 1], afterIt: true))
                return true;
        return false;
    }

    // The page break BreaksWithinFooter or BreaksWithinHeader places before or after a section, as a row of
    // no height whose Rectangle breaks the page at its end. Crystal breaks there whether or
    // not the section itself prints: a suppressed section's New Page After still starts a
    // page. The Rectangle is hidden, and so breaks nothing, where the break's formula is false.
    // A break right after another that always breaks, with nothing printed between, is left
    // out: Crystal starts no page from an empty one.
    private void WriteSectionBreakRow(XmlWriter w, Section section, ReportDefinition report, int tableCols, bool after)
    {
        if (after)
            WriteResetPageNumberAfterRow(w, section, report, tableCols);
        if (!BreaksWithinBand(report, section, after) || FollowsAnUnconditionalBreak(report, section, after))
            return;
        string? condition = after
            ? TranspileNewPageAfterFormula(section.NewPageAfterFormula, report)
            : TranspileNewPageBeforeFormula(section.NewPageBeforeFormula, report);
        string? hidden = condition is null ? null : $"=Not ({condition[1..]})";
        StartTableRow(w, "0pt", section);
        w.WriteStartElement("TableCells", RdlNs);
        w.WriteStartElement("TableCell", RdlNs);
        if (tableCols > 1)
            w.WriteElementString("ColSpan", RdlNs, tableCols.ToString(System.Globalization.CultureInfo.InvariantCulture));
        w.WriteStartElement("ReportItems", RdlNs);
        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", $"Rectangle_{++_textboxCounter}");
        WriteItemVisibility(w, hidden);
        w.WriteElementString("PageBreakAtEnd", RdlNs, "true");
        w.WriteStartElement("ReportItems", RdlNs);
        w.WriteStartElement("Textbox", RdlNs);
        w.WriteAttributeString("Name", $"Textbox_{++_textboxCounter}");
        w.WriteElementString("Value", RdlNs, "");
        w.WriteEndElement(); // Textbox
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // Rectangle
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // TableCell
        w.WriteEndElement(); // TableCells
        w.WriteEndElement(); // TableRow
    }

    // Reset Page Number After on a group header or footer (set on the section, or on its area,
    // which sets it on each of the area's sections): Crystal starts the count again on the page
    // after the one the section ends on, with or without a page break there, and "Page N of M"
    // on that page and the ones before it counts to it. A bill whose header resets prints
    // "Page 1 of 1" on page 1 whatever its length, and the next bill's first page counts the
    // pages since; a work order whose first footer section resets prints "Page 1 of 1" on its
    // first page though its last footer sections go on to the next. A row of no height after
    // the section's, hidden where the section is suppressed, asks the engine for that
    // (ResetPageNumberAfter); it comes before a New Page After's break, on the section's page.
    private void WriteResetPageNumberAfterRow(XmlWriter w, Section section, ReportDefinition report, int tableCols)
    {
        if (!section.ResetPageNumber || section.Suppress
            || section.Type is not (SectionType.GroupHeader or SectionType.GroupFooter))
            return;
        string? hidden = SectionHidden(section, report);
        StartTableRow(w, "0pt", section);
        w.WriteStartElement("TableCells", RdlNs);
        w.WriteStartElement("TableCell", RdlNs);
        if (tableCols > 1)
            w.WriteElementString("ColSpan", RdlNs, tableCols.ToString(System.Globalization.CultureInfo.InvariantCulture));
        w.WriteStartElement("ReportItems", RdlNs);
        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", $"Rectangle_{++_textboxCounter}");
        WriteItemVisibility(w, hidden);
        w.WriteStartElement("Custom", RdlNs);
        w.WriteElementString("ResetPageNumberAfter", RdlNs, "true");
        w.WriteEndElement(); // Custom
        w.WriteStartElement("ReportItems", RdlNs);
        w.WriteStartElement("Textbox", RdlNs);
        w.WriteAttributeString("Name", $"Textbox_{++_textboxCounter}");
        w.WriteElementString("Value", RdlNs, "");
        w.WriteEndElement(); // Textbox
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // Rectangle
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // TableCell
        w.WriteEndElement(); // TableCells
        w.WriteEndElement(); // TableRow
    }

    // Calculated fields a page break's condition reads (see WriteGroupPageBreaks), by name.
    private readonly Dictionary<string, string> _recordPositionFields = [];

    private static readonly System.Text.RegularExpressions.Regex RecordPositionCall =
        new(@"\b(RowNumber|CountRows)\(Nothing\)|\b(Next|Previous)\(");

    // Whether an expression's aggregates are only the record's position and its neighbours.
    private static bool ReadsOnlyRecordPosition(string expr) =>
        !ContainsAggregateCall(RecordPositionCall.Replace(expr, "("));

    private static bool ContainsRecordPosition(string expr) => RecordPositionCall.IsMatch(expr);

    /// <summary>
    /// The condition on the break before a group for New Page After on a header that prints
    /// nothing, or null where the formula cannot be read there. Crystal evaluates the header's
    /// formula on the first record of the group the header opens, and starts the page before
    /// what follows the header, the group's records; no header follows the last group, so no
    /// page follows it. The engine tests a break before a group on its first record. The first
    /// group starts no page.
    /// </summary>
    private static string? EmptyHeaderBreakCondition(ReportDefinition report, int level)
    {
        var header = report.Sections.FirstOrDefault(s => s.Type == SectionType.GroupHeader && s.GroupLevel == level
            && !string.IsNullOrWhiteSpace(s.NewPageAfterFormula));
        if (header is null)
            return "=RowNumber(Nothing) > 1";
        if (TranspileNewPageAfterFormula(header.NewPageAfterFormula, report) is not { } expr
            || ContainsAggregateCall(expr) && !ReadsOnlyRecordPosition(expr))
            return null;
        return $"=RowNumber(Nothing) > 1 And ({expr[1..]})";
    }

    /// <summary>
    /// An expression read on the record before the current one, or null where it cannot be:
    /// a field is that record's (Previous), its Next is the current record's field, and its
    /// record number one less. A Previous would be two records back, which the engine cannot
    /// read.
    /// </summary>
    internal static string? ReadOnTheRecordBefore(string expr)
    {
        var sb = new StringBuilder(expr.Length + 32);
        var field = new System.Text.RegularExpressions.Regex(@"\GFields![A-Za-z_][A-Za-z0-9_]*\.Value");
        for (int i = 0; i < expr.Length;)
        {
            char c = expr[i];
            bool wordStart = i == 0 || !(char.IsLetterOrDigit(expr[i - 1]) || expr[i - 1] == '_');
            if (c == '"')
            {
                int end = i + 1;
                while (end < expr.Length && (expr[end] != '"' || end + 1 < expr.Length && expr[end + 1] == '"'))
                    end += expr[end] == '"' ? 2 : 1;
                sb.Append(expr, i, Math.Min(end + 1, expr.Length) - i);
                i = end + 1;
            }
            else if (wordStart && string.CompareOrdinal(expr, i, "Previous(", 0, 9) == 0)
                return null;
            else if (wordStart && string.CompareOrdinal(expr, i, "Next(", 0, 5) == 0)
            {
                int depth = 0, close = -1;
                for (int j = i + 4; j < expr.Length && close < 0; j++)
                    if (expr[j] == '(') depth++;
                    else if (expr[j] == ')' && --depth == 0) close = j;
                if (close < 0) return null;
                string inner = expr[(i + 5)..close];
                if (inner.Contains(',') || ContainsAggregateCall(inner)) return null;
                sb.Append('(').Append(inner).Append(')');
                i = close + 1;
            }
            else if (wordStart && string.CompareOrdinal(expr, i, "RowNumber(Nothing)", 0, 18) == 0)
            {
                sb.Append("(RowNumber(Nothing) - 1)");
                i += 18;
            }
            else if (wordStart && field.Match(expr, i) is { Success: true } m)
            {
                sb.Append("Previous(").Append(m.Value).Append(')');
                i += m.Length;
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }

    // Crystal's Keep Group Together: a group that does not fit in what is left of the page
    // starts on the next one, and one longer than a page runs on from the top of it. The
    // engine moves a TableGroup marked KeepTogether so, once it has run and its height is known.
    private static void WriteGroupKeepTogether(XmlWriter w, GroupDefinition grp)
    {
        if (grp.KeepTogether)
            w.WriteElementString("KeepTogether", RdlNs, "true");
    }

    // Whether a group level's headers print nothing and one of them starts a new page after
    // it, by its checkbox or a formula.
    private static bool BreaksAfterAnEmptyHeader(ReportDefinition report, int level)
    {
        var headers = report.Sections.Where(s => s.Type == SectionType.GroupHeader && s.GroupLevel == level).ToList();
        return headers.Count > 0
            && headers.Any(s => s.NewPageAfter || !string.IsNullOrWhiteSpace(s.NewPageAfterFormula))
            && headers.All(s => AlwaysSuppressed(s) || s.HeightTwips == 0 || s.Objects.Count == 0);
    }

    // The report's groups as table groups of a one-column table, each group's header and
    // footer sections as its header and footer rows, written free-form across the band. For
    // a grouped report with no detail columns (see groupsWithoutTable in WriteBody).
    private void WriteBandGroups(XmlWriter w, ReportDefinition report, List<Section> groupBands)
    {
        w.WriteStartElement("TableGroups", RdlNs);
        for (int gi = 0; gi < report.Groups.Count; gi++)
        {
            var grp = report.Groups[gi];
            var headers = groupBands.Where(s => s.Type == SectionType.GroupHeader && s.GroupLevel == gi).ToList();
            var footers = groupBands.Where(s => s.Type == SectionType.GroupFooter && s.GroupLevel == gi).ToList();
            string groupExpr = DatePartGroupExpression(
                $"Fields!{GroupFieldName(grp)}.Value", grp.Condition);

            w.WriteStartElement("TableGroup", RdlNs);
            w.WriteStartElement("Grouping", RdlNs);
            w.WriteAttributeString("Name", $"Group{gi + 1}");
            w.WriteStartElement("GroupExpressions", RdlNs);
            WriteGroupRunKey(w, report, grp, "GroupExpression");
            w.WriteElementString("GroupExpression", RdlNs, groupExpr);
            w.WriteEndElement(); // GroupExpressions
            WriteGroupPageBreaks(w, report, gi);
            w.WriteEndElement(); // Grouping

            w.WriteStartElement("Sorting", RdlNs);
            if (grp.TopN is not null)
            {
                w.WriteStartElement("SortBy", RdlNs);
                w.WriteElementString("SortExpression", RdlNs, $"=Fields!{TopNRankField(grp.Level)}.Value");
                w.WriteEndElement(); // SortBy
            }
            WriteGroupRunKey(w, report, grp, "SortBy");
            w.WriteStartElement("SortBy", RdlNs);
            w.WriteElementString("SortExpression", RdlNs, groupExpr);
            if (grp.SortOrder == GroupSortOrder.Descending)
                w.WriteElementString("Direction", RdlNs, "Descending");
            w.WriteEndElement(); // SortBy
            w.WriteEndElement(); // Sorting
            WriteGroupKeepTogether(w, grp);

            if (headers.Count > 0)
            {
                w.WriteStartElement("Header", RdlNs);
                w.WriteStartElement("TableRows", RdlNs);
                foreach (var section in headers)
                {
                    WriteSectionBreakRow(w, section, report, tableCols: 1, after: false);
                    WriteBandRow(w, section, report);
                    WriteSectionBreakRow(w, section, report, tableCols: 1, after: true);
                }
                w.WriteEndElement(); // TableRows
                w.WriteElementString("RepeatOnNewPage", RdlNs, headers.Any(s => s.RepeatGroupHeader) && !LongerThanAPage(report, headers[0].GroupLevel) ? "true" : "false");
                w.WriteEndElement(); // Header
            }
            if (footers.Count > 0)
            {
                w.WriteStartElement("Footer", RdlNs);
                w.WriteStartElement("TableRows", RdlNs);
                foreach (var section in footers)
                {
                    WriteSectionBreakRow(w, section, report, tableCols: 1, after: false);
                    WriteBandRow(w, section, report);
                    WriteSectionBreakRow(w, section, report, tableCols: 1, after: true);
                }
                w.WriteEndElement(); // TableRows
                w.WriteEndElement(); // Footer
            }
            w.WriteEndElement(); // TableGroup
        }
        w.WriteEndElement(); // TableGroups
    }

    // A band as one table row: its objects free-form, or, with nothing to draw, a blank row of
    // its height, since Crystal spaces by an empty band too and a Rectangle with nothing in it
    // is fatal to the engine. A band of no height, or suppressed outright, is hidden.
    private void WriteBandRow(XmlWriter w, Section section, ReportDefinition report)
    {
        if (HasRenderableContent(section) || DrawnBeneath(section))
        {
            WriteTableFreeFormRow(w, section, report, tableCols: 1);
            return;
        }
        string? hiddenExpr = section.Suppress || section.HeightTwips <= 0 ? "true"
            : TranspileSuppressFormula(section.SuppressFormula, report);
        StartTableRow(w, TwipsToRdl(Math.Max(section.HeightTwips, 20)), section);
        if (hiddenExpr is not null)
        {
            w.WriteStartElement("Visibility", RdlNs);
            w.WriteElementString("Hidden", RdlNs, hiddenExpr);
            w.WriteEndElement();
        }
        w.WriteStartElement("TableCells", RdlNs);
        WriteTableCell(w, string.Empty);
        w.WriteEndElement(); // TableCells
        w.WriteEndElement(); // TableRow
    }

    // Crystal's Report Footer prints once, after the very last detail row, however many
    // pages that turns out to be — the same "once, wherever the data ends" semantics as an
    // RDL Table's own top-level Footer (sibling to Header, not the per-TableGroup Footer
    // used for group summaries above). Content spans the full row via ColSpan since these
    // are normally free-form title/tagline-style objects, not one-value-per-column data.
    //
    // fieldBoundPageFooters piggybacks on this same band for the mirror-image reason
    // tableHeaderSections piggybacks on the Table's own Header (see WriteBody): a
    // PageFooter section with FieldObjects needs Fields! access RDL's own <PageFooter>
    // can never provide.
    //
    // Crystal prints a Page Footer at the foot of every page, under whatever the page holds,
    // the Report Footer included. So the page footer's rows come last, after the report
    // footer's, and the table's Custom FooterRowsAtBottomOfPage names how many there are: an
    // engine that knows it prints those rows at the foot of every page and keeps their room
    // free there; one that does not ignores it and prints them once, after the last row.
    // Returns how many page footer rows it wrote, for the table's Custom (WriteTableCustom).
    private int WriteTableReportFooter(XmlWriter w, ReportDefinition report, int tableCols,
        List<Section> fieldBoundPageFooters, int leftOffsetTwips = 0, bool reportFooterText = true)
    {
        // A ReportFooter with FieldObjects is already in fieldBoundPageFooters (handled by
        // the free-form-row loop below, which — unlike this plain TextObject-only join —
        // actually preserves field bindings) — skip it here so it isn't rendered twice.
        var section = !reportFooterText ? null : report.Sections.FirstOrDefault(s =>
            s.Type == SectionType.ReportFooter && !fieldBoundPageFooters.Contains(s));
        string text = section is not null
            ? string.Join(" ", section.Objects.OfType<TextObject>()
                .Select(t => t.Text)
                .Where(t => !string.IsNullOrWhiteSpace(t)))
            : "";
        var format = section?.Objects.OfType<TextObject>().FirstOrDefault()?.Format;
        if (text.Length == 0 && fieldBoundPageFooters.Count == 0) return 0;

        w.WriteStartElement("Footer", RdlNs);
        w.WriteStartElement("TableRows", RdlNs);

        foreach (var pfSection in fieldBoundPageFooters.Where(s => s.Type != SectionType.PageFooter))
            WriteTableFreeFormRow(w, pfSection, report, tableCols, leftOffsetTwips);
        if (text.Length > 0)
            WriteReportFooterTextRow(w, section!, report, tableCols, text, format);
        int pageFooterRows = 0;
        foreach (var pfSection in fieldBoundPageFooters.Where(s => s.Type == SectionType.PageFooter))
        {
            WriteTableFreeFormRow(w, pfSection, report, tableCols, leftOffsetTwips);
            pageFooterRows++;
        }

        w.WriteEndElement(); // TableRows
        w.WriteEndElement(); // Footer
        return pageFooterRows;
    }

    // The table's Custom element: what the engine is asked for that RDL has no element for.
    //
    // FooterRowsAtBottomOfPage is the page footer rows at the end of the Footer
    // (WriteTableReportFooter).
    //
    // KeepGroupFootersWithLastRow is false on a table with groups or a report footer. Crystal
    // prints a section where it fits and moves the next one to a new page when it does not: a
    // group's last record stays on the page whether or not the group's footers fit under it,
    // and a listing's last whether or not its report footer does. The engine keeps the last
    // detail row with the footers that follow, and moves the row with them; under six nested
    // groups that close together, a record and a page of footers left the page the group's
    // headers were on.
    //
    // KeepDetailRowsTogether is false where the details are more than one section, each a row
    // of the record. Crystal places them one by one as well: a record's first section prints
    // at the foot of a page that has no room for its second, which starts the next page. The
    // engine moves a record's rows to the next page together. It is true where their area is
    // set to Keep Together: Crystal then moves the whole record, however far its subreports
    // have grown, and with a group's first record the group's header.
    //
    // KeepFooterRowsTogether is false on every table. A footer of several sections is several
    // rows, and Crystal places those one by one too: an invoice's notes print under its last
    // line and the slip after them starts the next page when there is no room for it. The
    // engine moves a footer's rows to the next page together, and the notes went with the slip.
    //
    // KeepGroupHeaderRowsTogether is false on a table with groups, for the same reason: a
    // group header of several sections is several rows, and Crystal prints the first where
    // it fits and moves only the section that does not fit. A run of notices prints the next
    // notice's stub at the foot of the page and its body on the next; the engine moved the
    // whole header to the next page and left the foot of the page blank.
    //
    // KeepLastGroupWithFooter is true where a group is set to Keep Group Together. Crystal moves
    // the report's last group to the next page when it fits what is left of the page but the
    // report footers after it do not: a list of orders kept by vendor printed its last vendor
    // on page 2 with the grand total and the account summary under it, though the vendor and
    // the total alone fitted on page 1. With the option off, the vendor and the total stay on
    // page 1 and only the summary moves. Not every footer counts: a journal kept by vendor
    // keeps its last vendor on page 1 with its totals and account summary, and only a second
    // summary after them starts page 2; and a footer set to start a new page starts it
    // whatever the group does. The engine counts the footer's rows up to the first that holds
    // a subreport, at the height they grow to, and none from a row that starts a new page.
    //
    // RepeatGroupHeaderAboveFooter is false where a group's header repeats on each page. Crystal
    // does not repeat it on a page that the group's own footer starts: the total of a bill that
    // did not fit under its charges prints alone there. The engine printed the bill's whole
    // heading again above it.
    //
    // An engine that does not know an element ignores it.
    private static void WriteTableCustom(XmlWriter w, int pageFooterRows, bool hasGroups, bool hasReportFooter,
        bool lastGroupWithFooter, bool? detailRowsTogether, bool headersRepeat)
    {
        w.WriteStartElement("Custom", RdlNs);
        w.WriteElementString("KeepFooterRowsTogether", RdlNs, "false");
        if (pageFooterRows > 0)
            w.WriteElementString("FooterRowsAtBottomOfPage", RdlNs, pageFooterRows.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (hasGroups || hasReportFooter)
            w.WriteElementString("KeepGroupFootersWithLastRow", RdlNs, "false");
        if (hasGroups)
            w.WriteElementString("KeepGroupHeaderRowsTogether", RdlNs, "false");
        if (lastGroupWithFooter)
            w.WriteElementString("KeepLastGroupWithFooter", RdlNs, "true");
        if (detailRowsTogether is { } together)
            w.WriteElementString("KeepDetailRowsTogether", RdlNs, together ? "true" : "false");
        if (headersRepeat)
            w.WriteElementString("RepeatGroupHeaderAboveFooter", RdlNs, "false");
        w.WriteEndElement(); // Custom
    }

    private static bool HasRepeatedGroupHeader(ReportDefinition report) =>
        report.Sections.Any(s => s.Type == SectionType.GroupHeader && s.RepeatGroupHeader);

    private void WriteReportFooterTextRow(XmlWriter w, Section section, ReportDefinition report, int tableCols,
        string text, ObjectFormat? format)
    {
        string? hiddenExpr = TranspileSuppressFormula(section.SuppressFormula, report)
                             ?? (section.Suppress ? "true" : null);

        StartTableRow(w, TwipsToRdl(section.HeightTwips > 0 ? section.HeightTwips : 240), section);
        if (hiddenExpr is not null)
        {
            w.WriteStartElement("Visibility", RdlNs);
            w.WriteElementString("Hidden", RdlNs, hiddenExpr);
            w.WriteEndElement();
        }
        w.WriteStartElement("TableCells", RdlNs);
        w.WriteStartElement("TableCell", RdlNs);
        if (tableCols > 1)
            w.WriteElementString("ColSpan", RdlNs, tableCols.ToString());
        w.WriteStartElement("ReportItems", RdlNs);
        w.WriteStartElement("Textbox", RdlNs);
        w.WriteAttributeString("Name", $"Textbox_{++_textboxCounter}");
        w.WriteElementString("Value", RdlNs, text);
        w.WriteElementString("CanGrow", RdlNs, "true");
        WriteTextboxCustom(w, noWrap: false, HoldsTab(text));
        WriteObjectStyle(w, format);
        w.WriteEndElement(); // Textbox
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // TableCell
        w.WriteEndElement(); // TableCells
        w.WriteEndElement(); // TableRow
    }

    // Renders a whole section's free-form content (labels + field values together, at
    // their original relative positions) as one full-width row inside the Table's own
    // Header — used for a Crystal PageHeader section whose FieldObjects need Fields!
    // access that RDL's own <PageHeader> can never provide (see the fieldBoundPageHeader
    // comment in WriteBody). Unlike WriteTableReportFooter, this can't collapse to a
    // single joined-text Textbox — the field bindings themselves are the point — so it
    // reuses WriteFreeFormObjects' existing Left/Top layout. A TableCell's own
    // <ReportItems> only permits exactly one child element ("Only one element in
    // ReportItems element is allowed within a TableCell" — a hard engine/schema rule,
    // unlike Body/PageHeader/PageFooter's ReportItems, which allow any number), so the
    // section's (typically many) items are wrapped in a single containing Rectangle.
    // A band of a table is not at the page's left edge: it starts where the table does,
    // which is where the table's first column starts. Its contents carry absolute page
    // positions, so without translating them by that offset every object in a header,
    // footer or group band comes out that much too far right - and anything that ran to
    // the page's edge now runs past the end of the table and is clipped.
    //
    // A section the ones after it print over (see SectionsDrawnBeneath) is a row of no height
    // whose Rectangle is marked to be drawn beneath them and take no room (the engine's
    // <Custom><DrawBeneath>), with it and everything in it at a ZIndex of -1 so they are drawn
    // first. The Rectangle keeps the section's height, which its group header, record or
    // footer still ends below.
    //
    // A page footer that keeps its room though suppressed (SuppressedPageFooterKeepsItsRoom):
    // the records stop above that room either way. So the formula hides what the row holds
    // and not the row, which stays at the section's height.
    //
    // One without Keep Together is a row for each piece it can be cut into (SectionPieces). A
    // piece is a section of its own that ends where the piece does, topTwips being where it
    // starts: its objects keep their places in the section, and the row is what lies between.
    private void WriteTableFreeFormRow(XmlWriter w, Section section, ReportDefinition report, int tableCols,
        int leftOffsetTwips = 0, int topTwips = 0)
    {
        if (topTwips == 0 && SectionPieces(section, report) is { Count: > 1 } cut)
        {
            foreach (var (piece, top) in cut)
                WriteTableFreeFormRow(w, piece, report, tableCols, leftOffsetTwips, top);
            return;
        }

        string? hiddenExpr = SectionHidden(section, report);
        bool beneath = DrawnBeneath(section);
        bool keepsRoom = !beneath && SuppressedPageFooterKeepsItsRoom(section);

        StartTableRow(w, beneath ? TwipsToRdl(0) : TwipsToRdl(section.HeightTwips > 0 ? section.HeightTwips - topTwips : 240), section);
        if (hiddenExpr is not null && !keepsRoom)
        {
            w.WriteStartElement("Visibility", RdlNs);
            w.WriteElementString("Hidden", RdlNs, hiddenExpr);
            w.WriteEndElement();
        }
        w.WriteStartElement("TableCells", RdlNs);
        w.WriteStartElement("TableCell", RdlNs);
        if (tableCols > 1)
            w.WriteElementString("ColSpan", RdlNs, tableCols.ToString());
        w.WriteStartElement("ReportItems", RdlNs);
        if (!HasRenderableContent(section))
        {
            // A band of colour and nothing else: an empty Rectangle is fatal to the engine.
            w.WriteStartElement("Textbox", RdlNs);
            w.WriteAttributeString("Name", $"Textbox_{++_textboxCounter}");
            w.WriteElementString("Value", RdlNs, "");
            WriteBackgroundStyle(w, _bandBackColor);
            w.WriteEndElement(); // Textbox
            w.WriteEndElement(); // ReportItems
            w.WriteEndElement(); // TableCell
            w.WriteEndElement(); // TableCells
            w.WriteEndElement(); // TableRow
            return;
        }
        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", $"Rectangle_{++_textboxCounter}");
        bool customOpen = true;
        if (beneath)
        {
            w.WriteElementString("Height", RdlNs, TwipsToRdl(section.HeightTwips));
            w.WriteElementString("ZIndex", RdlNs, "-1");
            w.WriteStartElement("Custom", RdlNs);
            w.WriteElementString("DrawBeneath", RdlNs, "true");
        }
        else if (StartsAtBottomOfPage(report, section))
        {
            // Crystal's Print at Bottom of Page: the footer prints at the foot of the page it
            // falls on, above the page footer, with the sections after it in its area. The
            // engine moves a row whose Rectangle asks for it down to there; one that does not
            // know the element prints the row under what came before it, as before.
            w.WriteStartElement("Custom", RdlNs);
            w.WriteElementString("PrintAtBottomOfPage", RdlNs, "true");
        }
        else if (KeepsBandTogether(section) && HoldsSubreport(section))
        {
            // Where a section kept together fits the page at the height it is designed with, and a
            // subreport in it then grows past the foot of the page, Crystal moves the subreport and
            // not the section: an invoice's subtotal stays under its lines, and the taxes listed by
            // the subreport below it in the same footer print on page 2. An engine that does not
            // know the element moves the whole section, as before.
            w.WriteStartElement("Custom", RdlNs);
            w.WriteElementString("SubreportStartsPage", RdlNs, "true");
        }
        else
            customOpen = false;
        // A report header or footer that resets the page numbering ends it on the page it ends
        // on, before its own New Page After (see WriteResetPageNumberAfterRow): a cover whose
        // header resets prints "Page 1 of 1", and the receipts after it count from 1.
        if (section.Type is SectionType.ReportHeader or SectionType.ReportFooter && section.ResetPageNumber)
        {
            if (!customOpen)
                w.WriteStartElement("Custom", RdlNs);
            customOpen = true;
            w.WriteElementString("ResetPageNumberAfter", RdlNs, "true");
        }
        if (customOpen)
            w.WriteEndElement(); // Custom
        if (hiddenExpr is not null && keepsRoom)
        {
            w.WriteStartElement("Visibility", RdlNs);
            w.WriteElementString("Hidden", RdlNs, hiddenExpr);
            w.WriteEndElement();
        }
        WriteBackgroundStyle(w, _bandBackColor);
        // A report footer that starts a new page, and a report header that ends one (a cover
        // page), break the table at the band's row; a group's breaks are on its Grouping. A
        // report header's New Page Before and the last report footer's New Page After are set
        // by default and change nothing; a footer with another to print below it ends the page:
        // a listing's grand total ends its page, and the subreports in the footers after it
        // start the next.
        if (section.Type == SectionType.ReportFooter && section.NewPageBefore && section.NewPageBeforeFormula is null
            || _startsPage.Contains(section))
            w.WriteElementString("PageBreakAtStart", RdlNs, "true");
        if (section.NewPageAfter && section.NewPageAfterFormula is null
            && (section.Type == SectionType.ReportHeader || section.Type == SectionType.ReportFooter
                && report.Sections.SkipWhile(s => !ReferenceEquals(s, section)).Skip(1)
                    .FirstOrDefault(s => s.Type == SectionType.ReportFooter && !AlwaysSuppressed(s) && HasRenderableContent(s))
                    is { NewPageBefore: false }))
            w.WriteElementString("PageBreakAtEnd", RdlNs, "true");
        if (KeepsBandTogether(section) || MovesToNextPageWhole(report, section))
            w.WriteElementString("KeepTogether", RdlNs, "true");
        w.WriteStartElement("ReportItems", RdlNs);
        _writingBeneath = beneath;
        WriteFreeFormObjects(w, section, report, leftOffsetTwips, -topTwips);
        _writingBeneath = false;
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // Rectangle
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // TableCell
        w.WriteEndElement(); // TableCells
        w.WriteEndElement(); // TableRow
    }

    // A group band that holds a subreport is a free-form row, which is what can be kept
    // together and holds the subreport's room (KeepsBandTogether, WriteGrowthHolderStart). In a
    // cell of its own the subreport started wherever the page had got to: a receipt's duplicate
    // copy, a subreport longer than what is left of the page under the receipt, began under it
    // where Crystal starts the next page with it.
    private static bool HoldsSubreport(Section section) =>
        section.Objects.Any(o => o is SubreportObject { Report: not null, OnDemand: false });

    // Crystal's Keep Together, on by default: a section that does not fit in what is left of
    // the page prints whole on the next one, and one longer than a page runs on from the top
    // of it. A band of fixed height already moves whole; one that grows, through a subreport
    // or an object that may grow, is only measured once it has run, so its Rectangle is
    // marked for the engine to move it then. Page headers and footers keep their place.
    //
    // One with a subreport that starts a page at its end (StartsPageAtBlankFooter) never fits
    // where it is and moves whatever its own setting: a copy of such a report with Keep Together
    // off on that section prints as the report does.
    //
    // Without Keep Together it splits (SectionPieces), but not with a piece of a form's rules
    // drawn through it: such a record moves whole, as it did in cells.
    private bool KeepsBandTogether(Section section) =>
        (section.KeepTogether || section.Type == SectionType.Details && _shapePieces.ContainsKey(section)
            || section.Objects.Any(o => o is SubreportObject { Report: { } sub, OnDemand: false } && StartsPageAtBlankFooter(sub)))
        && section.Type is not (SectionType.PageHeader or SectionType.PageFooter)
        && section.Objects.Any(o => o is SubreportObject { Report: not null } || o.Format.CanGrow);

    /// <summary>
    /// A section with Keep Together off, cut at every height Crystal can cut it at, each piece
    /// with the height it starts at; one piece where it is not cut.
    ///
    /// Crystal cuts such a section at the foot of the page, at one height across its whole
    /// width, and moves the cut up past any object it would go through. What ends above the
    /// cut prints there and the rest starts the next page: an invoice's charges and the note
    /// under them print at the foot of its page, and the total line below, which the next page
    /// takes, does not bring them along. An object suppressed outright holds its place in this
    /// too, and so does an object that would have fitted beside one that did not. The heights no object
    /// crosses are known here, so each piece between two of them is a row, and the engine moves
    /// a row that does not fit.
    ///
    /// A piece ends where its last object does, so the blank space under it does not count
    /// against it. That space, down to the next object, is a piece of its own: the next page
    /// starts with the object that did not fit, at its top. A receipt's rules went on 120
    /// twips lower there than Crystal prints them. Crystal prints a growing object over what
    /// is below it in its section, where a row would push the rows after it down; so a
    /// section is not cut below one, unless a box drawn around it closes the piece. A
    /// subreport, chart or cross-tab, whose height is not known, a rule drawn on into another
    /// section or to the section's bottom, and a header that repeats leave the section whole.
    /// </summary>
    private List<(Section Piece, int TopTwips)> SectionPieces(Section section, ReportDefinition report)
    {
        List<(Section, int)> whole = [(section, 0)];
        var objects = section.Objects;
        if (section.KeepTogether || section.AreaKeepTogether || section.PrintAtBottomOfPage || section.SuppressBlank
            || AlwaysSuppressed(section) || section.RepeatGroupHeader || DrawnBeneath(section) || _shapePieces.ContainsKey(section)
            || section.Type is not (SectionType.GroupHeader or SectionType.GroupFooter or SectionType.Details)
            || StartsAtBottomOfPage(report, section)
            || section.Type == SectionType.Details && report.DetailColumns is not null
            || !HasRenderableContent(section)
            || objects.Any(o => o is SubreportObject or ChartObject or CrossTabObject
                or ShapeObject { EndSection: not null } or ShapeObject { ExtendToBottomOfSection: true }))
            return whole;

        static int Bottom(ReportObject o) => o.Bounds.Top + o.Bounds.Height;
        static bool Holds(ObjectBounds box, ObjectBounds held) =>
            box.Top <= held.Top && box.Left <= held.Left && box.Left + box.Width >= held.Left + held.Width
            && box.Top + box.Height > held.Top + held.Height;
        // How far down the section a growing object keeps it whole: to the bottom of the box
        // around it, or to the section's.
        int ClosedAt(ReportObject grower) => objects.OfType<BoxObject>()
            .Where(b => b.SuppressOverride is null && b.SuppressFormula is null && Holds(b.Bounds, grower.Bounds))
            .Select(Bottom).DefaultIfEmpty(int.MaxValue).Min();
        var spans = objects.Select(o => (o.Bounds.Top, Bottom: o.Format.CanGrow && o.SuppressOverride != true ? ClosedAt(o) : Bottom(o))).ToList();
        int height = Math.Max(section.HeightTwips, objects.Max(Bottom));
        int first = objects.Min(o => o.Bounds.Top);
        var cuts = objects.Select(Bottom).Concat(objects.Select(o => o.Bounds.Top).Where(t => t > first)).Distinct().Order()
            .Where(y => y > 0 && y < height && !spans.Any(s => s.Top < y && y < s.Bottom))
            .Append(height).ToList();
        if (cuts.Count < 2)
            return whole;

        var pieces = new List<(Section, int)>();
        int top = 0;
        foreach (int cut in cuts)
        {
            var held = objects.Where(o => Bottom(o) <= cut && (Bottom(o) > top || top == 0)).ToList();
            pieces.Add((new Section
            {
                Type = section.Type,
                GroupLevel = section.GroupLevel,
                HeightTwips = cut,
                Suppress = section.Suppress,
                SuppressFormula = section.SuppressFormula,
                BackColor = section.BackColor,
                BackColorFormula = section.BackColorFormula,
                KeepTogether = false,
                Objects = held
            }, top));
            top = cut;
        }
        return pieces;
    }

    // Detail-row sort order, distinct from group-level sorting (GroupDefinition.SortOrder,
    // emitted per-TableGroup elsewhere) — this is Crystal's plain "sort the detail records
    // by this field" setting, which RdlConverter never read until runtime overrides needed it.
    private static void WriteDetailSortExpressions(XmlWriter w, List<SortField> sortFields)
    {
        if (sortFields.Count == 0) return;

        w.WriteStartElement("Sorting", RdlNs);
        foreach (var sf in sortFields)
        {
            w.WriteStartElement("SortBy", RdlNs);
            w.WriteElementString("SortExpression", RdlNs, $"=Fields!{OwnColumn(sf.TableName, sf.FieldName) ?? ReadFieldName(sf.FieldName)}.Value");
            if (sf.Direction == SortDirection.Descending)
                w.WriteElementString("Direction", RdlNs, "Descending");
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    // padRightTwips is the difference between the column's width and the width of the field
    // the report actually drew there. A Textbox Width inside a TableCell is ignored - the
    // textbox fills the cell - and this converter makes each column as wide as the gap to
    // the next column's start, which is wider than the field whenever Crystal left a space
    // between them. Right-aligned text therefore ran to the column's right edge, which is
    // the next column's left edge, and a number ended flush against the following word:
    // "158Bicicletas Buenos Aires", where Crystal has an eighth of an inch between them.
    // Padding the cell on the right by the difference puts the text back inside the field.
    //
    // frame is the other way of putting content somewhere inside a cell, and it is the
    // one a band needs. Padding moves the text and nothing else: a border and a background
    // belong to the cell, so they fill the whole column whatever the padding says. Crystal
    // draws both on the object, so a column label's underline is that label's own width -
    // 305px under "Order Amount" on SalesByCustomer-Grouped - where a padded cell draws one
    // continuous 1,098px rule across the band, and a group footer's grey subtotal box comes
    // out as wide as the column instead of as wide as the summary. Given a frame, the cell
    // holds a Rectangle with the Textbox positioned inside it at the object's own bounds,
    // which is how the report header and page footer bands of this same table are written;
    // the border and the background then have the object's rectangle to draw on.
    //
    // lineBreak narrows the text's room to where Crystal breaks its lines, on top of either
    // padding - see TableCellLineBreak.
    //
    // oneLine sets the text on one line, cut at the cell's sides, for an object that may not
    // grow; see PrintsOnOneLine.
    private void WriteTableCell(XmlWriter w, string value, ObjectFormat? format = null, bool isBold = false,
        int colSpan = 1, CellInset inset = default, ObjectBounds? frame = null, int? boxHeightTwips = null,
        CellInset lineBreak = default, bool oneLine = false, string? hidden = null, bool holdsText = false)
    {
        boxHeightTwips ??= frame?.Height;
        value = HtmlParagraphsAsCrystal(value, format, holdsText);
        if (oneLine && format is { CanGrow: true })
            format = format with { CanGrow = false };
        w.WriteStartElement("TableCell", RdlNs);
        if (colSpan > 1)
            w.WriteElementString("ColSpan", RdlNs, colSpan.ToString());
        w.WriteStartElement("ReportItems", RdlNs);
        if (frame is not null)
        {
            // The Rectangle fills the cell, so it carries the band's colour; the textbox
            // inside it, at the object's own bounds, carries only the object's.
            w.WriteStartElement("Rectangle", RdlNs);
            w.WriteAttributeString("Name", $"Rectangle_{++_textboxCounter}");
            WriteBackgroundStyle(w, _bandBackColor);
            w.WriteStartElement("ReportItems", RdlNs);
        }
        // A plain cell's textbox is the cell, so with no colour of its own it takes the band's.
        if (frame is null && _bandBackColor is not null && format?.BackColor is null)
            format = (format ?? new ObjectFormat()) with { BackColor = _bandBackColor };
        w.WriteStartElement("Textbox", RdlNs);
        w.WriteAttributeString("Name", $"Textbox_{++_textboxCounter}");
        // A positioned object carries its own border, and that border sits outside its
        // bounds - see BorderFrame. A plain cell has no box of its own to move.
        var (borderFrame, borderPadding) = frame is not null
            ? BorderFrame(format, frame)
            : (null!, default(CellInset));
        if (frame is not null)
            WriteObjectPosition(w, borderFrame);
        w.WriteStartElement("Value", RdlNs);
        w.WriteString(value);
        w.WriteEndElement();
        WriteItemVisibility(w, hidden);
        // Crystal's Can Grow is a per-object flag and it is off by default: a detail field
        // occupies the height the report drew it at. Writing "true" here regardless made
        // every row in every table grow to whatever line box this engine gives the font,
        // which discards the row height derived from the object's own bounds - and being a
        // row, the error is not a one-off but a pitch, compounding down the page. On the
        // three list reports in the visual suite our rows came out 53.5px apart where
        // Crystal's are 46px, drifting a third of an inch by the thirteenth row.
        //
        // The flag is now decoded - tag-252 data[9], see RptParser.ExtractObjectProps - so
        // this is no longer the constant it was written as. 96 objects across 49 of the 88
        // public reports set it, and no report in the visual suite has a flagged object
        // whose value is long enough to wrap, which is why none of those numbers move.
        //
        // Note that WriteTableReportFooter writes an unconditional "true" on its own
        // spanning cell and has never consulted this property. That predates the flag being
        // decoded and is left alone here: changing it would alter that band's row height on
        // every report that has one, which is a measurement this change cannot make.
        // A cell whose line limit fits in its height may not grow; see GrowsPastLineLimit.
        bool cellGrows = (format?.CanGrow ?? false)
            && !(LineLimitTwips(format) is int limit && boxHeightTwips is int cellHeight && limit <= cellHeight);
        w.WriteElementString("CanGrow", RdlNs, cellGrows && !_detailCellsFixed ? "true" : "false");
        var (cellBreak, cellWrapInset) = JustifiedLineBreak(format, lineBreak);
        WriteTextboxCustom(w, oneLine, HoldsTab(value), cellWrapInset, oneLine ? null : cellBreak.LineBreaks);
        bool bold = format?.Bold ?? isBold;
        var effectiveFormat = format is not null
            ? format with { Bold = bold }
            : (bold ? new ObjectFormat { Bold = true } : null);
        WriteObjectStyle(w, effectiveFormat, value, (frame is null ? inset : borderPadding) + cellBreak, boxHeightTwips,
            cellRoomBelow: frame is null && cellGrows, onlyWithValue: format is { IsTextObject: false },
            behindColor: frame is null ? _bandBackColor : null, section: _rowSection, ownBox: frame is not null);
        w.WriteEndElement(); // Textbox
        if (frame is not null)
        {
            w.WriteEndElement(); // ReportItems
            w.WriteEndElement(); // Rectangle
        }
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // TableCell
    }

    // Objects placed in a group header/footer section that the row's own cells do not
    // write (alsoPlaced lists those that they do) and the tabular layout would otherwise
    // drop — filled into empty cells of the group row.
    private static Queue<ReportObject> QueueGroupRowExtras(Section section, TextObject? usedTextObject,
        IReadOnlyCollection<ReportObject>? alsoPlaced = null) =>
        new(section.Objects.Where(o => !(alsoPlaced?.Any(p => ReferenceEquals(p, o)) ?? false))
            // Suppressed whatever the data, it prints nothing, and has no cell to fill.
            .Where(o => o.SuppressOverride != true).Where(o => o switch
        {
            SubreportObject sub => sub.Report is not null,
            ImageObject img => img.Source == ImageSourceKind.Database || img.ImageData is not null,
            TextObject t => !ReferenceEquals(t, usedTextObject) && (!string.IsNullOrWhiteSpace(t.Text) || DrawsWithoutText(t.Format)),
            ChartObject => true,
            // Any field the band's own cells do not write, which the caller passes in
            // alsoPlaced. Only a field matching a detail column has a cell of its own, so a
            // formula, or a database field the details do not show, was dropped here: a
            // group footer showing a formula printed nothing. (A Percentage-of-total field
            // was the first case found, sharing its column name with the summary it is a
            // percentage of, where the column takes only the first.)
            FieldObject => true,
            _ => false
        }));

    // An object with no text still draws its border, fill and shadow: a payroll report's rule
    // under every detail line is an empty text object 89 twips tall with a bottom border.
    private static bool DrawsWithoutText(ObjectFormat f) =>
        f.BackColor is not null || f.DropShadow
        || f.BorderLeft != 0 || f.BorderRight != 0 || f.BorderTop != 0 || f.BorderBottom != 0;

    /// <summary>
    /// Whether a band's objects sit on more than one line: one starts at or below where the
    /// ones above it end. A row of cells holds one line, and a band laid out in several - a
    /// certificate's group header with the property, the requester, the owner and the
    /// address stacked down the page - came out as a single row, every object squeezed into a
    /// column of its own and its embedded fields left as "{table.column}". Lines and boxes
    /// are left out: a rule under a row of labels does not make it two lines.
    /// </summary>
    private static bool HoldsSeveralLines(Section section)
    {
        // Some object starting at or below where another ends. Taken as a run down the band,
        // one tall object - a client's address of six lines beside a column of four labels -
        // made the whole band one line, and it was laid out as a row of cells.
        var bounds = section.Objects.Where(o => o is not ShapeObject && o.Bounds.Height > 0)
            .Select(o => o.Bounds).ToList();
        if (bounds.Count < 2) return false;
        return bounds.Min(b => b.Top + b.Height) <= bounds.Max(b => b.Top);
    }

    /// <summary>
    /// Crystal's "Underlay Following Sections": the sections after one set so print from its
    /// top, over it, and what comes after them starts no lower than they end and no higher than
    /// its bottom. Which sections print over it the Crystal runtime shows by where it prints
    /// them: a group header's later sections, the groups within it and its details, but not its
    /// own footer; a group footer's later sections; a Details section's later sections in the
    /// same record, but not the next record; and the whole page a page header's. A receipt's
    /// header, drawn under the receipt, took a row of its own as tall as the receipt and pushed
    /// its lines below it, and a page header's picture down the page's side filled the page.
    ///
    /// These are the sections something prints over. One that nothing prints over is an
    /// ordinary section, as Crystal prints it: a lone Details section set to underlay prints
    /// each record below the last.
    /// </summary>
    private HashSet<Section> SectionsDrawnBeneath(ReportDefinition report)
    {
        var sections = report.Sections;
        static bool Prints(Section s) => !AlwaysSuppressed(s) && s.HeightTwips > 0;
        bool Later(Section s, Section u) => s.Type == u.Type && s.GroupLevel == u.GroupLevel
                                            && sections.IndexOf(s) > sections.IndexOf(u);
        bool PrintsOver(Section s, Section u) => u.Type switch
        {
            SectionType.PageHeader => Later(s, u) || s.Type is not (SectionType.PageHeader or SectionType.PageFooter),
            SectionType.GroupHeader => Later(s, u) || s.Type == SectionType.Details
                                       || s.Type is SectionType.GroupHeader or SectionType.GroupFooter && s.GroupLevel > u.GroupLevel,
            SectionType.GroupFooter or SectionType.Details => Later(s, u),
            _ => false
        };
        var beneath = new HashSet<Section>(ReferenceEqualityComparer.Instance);
        foreach (var u in sections.Where(s => s.Underlay && Prints(s) && HasRenderableContent(s)))
            if (sections.Any(s => !ReferenceEquals(s, u) && Prints(s) && PrintsOver(s, u)))
                beneath.Add(u);
        return beneath;
    }

    // Whether a line or box is drawn in a group section, which only a free-form row can draw:
    // a row of cells has nowhere to put one, and a list's rule under each group was dropped.
    private bool DrawsShape(Section section) =>
        section.Objects.Any(o => o is ShapeObject) || _shapePieces.ContainsKey(section);

    // Whether the section is a footer set to Print at Bottom of Page with something to print.
    // The engine moves a row down to the foot of the page where the row is one Rectangle that
    // asks for it (WriteTableFreeFormRow), so such a footer is written free-form whatever it
    // holds: as a row of cells, or as a report footer's joined text, it has no Rectangle to
    // ask with and printed straight under the row before it.
    private bool PrintsAtBottomAsARow(ReportDefinition report, Section section) =>
        StartsAtBottomOfPage(report, section) && !AlwaysSuppressed(section) && HasRenderableContent(section);

    // Whether a group or report footer goes to the foot of the page: one set to Print at Bottom
    // of Page, or the first to print after one that is and is suppressed. Crystal moves down to
    // the foot of the page for such a footer though it prints nothing itself, and the footers
    // after it in its area follow it there: an invoice's totals and remittance slip, under an
    // emptied first footer, print at the foot of the page.
    private static bool StartsAtBottomOfPage(ReportDefinition report, Section section)
    {
        if (section.Type is not (SectionType.GroupFooter or SectionType.ReportFooter)) return false;
        if (section.PrintAtBottomOfPage) return true;
        var area = report.Sections.Where(s => s.Type == section.Type
            && (s.Type == SectionType.ReportFooter || s.GroupLevel == section.GroupLevel)).ToList();
        for (int i = area.IndexOf(section) - 1; i >= 0 && AlwaysSuppressed(area[i]); i--)
            if (area[i].PrintAtBottomOfPage) return true;
        return false;
    }

    // A report footer that draws a line or a box: Crystal prints it once after the last record,
    // as it prints the footer's text. The table's own footer row joins only the footer's
    // text, so a rule closing a list under its last record went unprinted; it is written as a
    // free-form row, where every object keeps its place.
    private bool DrawsInReportFooter(Section section) =>
        section.Type == SectionType.ReportFooter && !AlwaysSuppressed(section) && DrawsShape(section);

    // Whether the section is drawn beneath the ones after it, as a free-form row of no height.
    private bool DrawnBeneath(Section section) => _drawnBeneath.Contains(section);

    /// <summary>
    /// Writes a whole group band as one free-form row: every object at its own position,
    /// the row as tall as the section. It stays inside the table, so a database-bound image or
    /// a field-bound subreport still has the DataRegion its Fields! references need.
    /// </summary>
    private void WriteGroupBandFreeForm(XmlWriter w, Section section, ReportDefinition report,
        int tableCols, int tableLeftTwips, List<ReportObject> consumedExtras)
    {
        WriteTableFreeFormRow(w, section, report, tableCols, tableLeftTwips);
        consumedExtras.AddRange(section.Objects);
    }

    /// <summary>
    /// A further section at a group level that already has its band row, every object at its
    /// own position.
    /// </summary>
    private void WriteSurplusGroupBand(XmlWriter w, Section surplus, ReportDefinition report,
        List<ReportObject> consumedExtras, int tableCols, int tableLeftTwips)
    {
        bool printsNothing = QueueGroupRowExtras(surplus, usedTextObject: null).Count == 0;
        if (printsNothing && surplus.HeightTwips <= 0 && !DrawsShape(surplus))
            return;
        // A section with nothing in it still takes its height in Crystal: a listing's blank
        // 5.75pt section between each account's address and its first line was gone. So does
        // one set to Suppress Blank Section: with no objects in it there is nothing to be
        // blank, and the Crystal runtime prints a work order's empty 2.8pt group header, set
        // so, at its height under every task.
        if (printsNothing && !HasRenderableContent(surplus))
        {
            StartTableRow(w, TwipsToRdl(surplus.HeightTwips), surplus);
            WriteRowVisibility(w, surplus, report);
            w.WriteStartElement("TableCells", RdlNs);
            WriteTableCell(w, string.Empty, colSpan: tableCols);
            w.WriteEndElement(); // TableCells
            w.WriteEndElement(); // TableRow
            return;
        }
        WriteGroupBandFreeForm(w, surplus, report, tableCols, tableLeftTwips, consumedExtras);
    }


    /// <summary>
    /// What a placed field object shows, resolved the way the free-form layout always has:
    /// a DataSet field by its declared name (summarized when the object summarizes), a
    /// group's name, a parameter, a special field, and otherwise the reference as literal
    /// text, so that a field the DataSet does not have prints its name rather than failing
    /// the report. A table cell holding a field that is not its column's resolves the same
    /// way.
    /// </summary>
    private string PlacedFieldValue(FieldObject field, ReportDefinition? report,
        Dictionary<string, string> knownFields, Dictionary<string, string> groupNameMap,
        Dictionary<string, string> parameterMap)
    {
        // Strip @/# prefix for Crystal formula/running-total field references
        string lookupName = NormalizeFieldName(field.FieldName);
        if (knownFields.TryGetValue(lookupName, out string? realFieldName))
        {
            realFieldName = ColumnRead(field, realFieldName);
            // Summary fields (grand totals in report header/footer) aggregate
            // over the whole DataSet scope; plain fields render the raw value.
            // Use the DataSet's own declared casing (realFieldName), not the
            // FieldObject's — this engine's Fields lookup is case-sensitive, and
            // Crystal's placed-object FieldName doesn't always match a DB column's
            // stored case exactly (e.g. FieldName "Personal" vs column "personal").
            string value = BuildSummaryExpression(field.SummaryFunction, SanitizeName(realFieldName),
                _freeFormGroupLevel is int level ? PercentageScope(field, level) : null);
            return value == $"=Fields!{SanitizeName(realFieldName)}.Value" && WritesLineBreak(lookupName, report)
                ? WithoutFinalLineBreak(value[1..], WritesCarriageReturn(lookupName, report))
                : value;
        }
        else if (groupNameMap.TryGetValue(GroupNameFieldKey(field.FieldName), out string? groupFieldExpr))
            return "=" + groupFieldExpr;
        // Checked ahead of the special fields below: when a report declares a
        // parameter by this name, that declaration is direct evidence of what
        // the author meant, whereas the special-field list is a fallback for
        // names nothing else resolves. Reports naming a parameter "Page Number"
        // do mean their own parameter, not Globals!PageNumber.
        //
        // A parameter dropped directly as its own report object (rather than
        // referenced inside a formula) carries Crystal's "?@Name" field-code -
        // the leading "?" marks it as a parameter reference. lookupName (via
        // NormalizeFieldName) never strips it, so the plain knownFields/
        // groupNameMap lookups above correctly miss. For the parameter lookup
        // specifically, only the "?" needs stripping - confirmed via
        // --dumpfields that BuildParameterMap's own keys are the *declared*
        // ParameterField.Name verbatim, which for these parameters already
        // includes the "@" (e.g. Name="@Driver", not "Driver") - so normalizing
        // it away here would make the lookup miss the very key it needs to hit.
        else if (parameterMap.TryGetValue(field.FieldName.TrimStart('?'), out string? paramExpr))
            return "=" + paramExpr;
        // A special date or time in a format of its own is left a date, for the style's Format to print.
        else if (field.Format.FormatString is not null
                 && field.FieldName.ToLowerInvariant() is "print date" or "data date" or "modification date"
                     or "print time" or "data time" or "modification time")
            return "=Globals!ExecutionTime";
        else if (SpecialFieldExpression(field.FieldName, report?.ReportComments ?? string.Empty, report?.ReportTitle ?? string.Empty) is string specialExpr)
            return specialExpr;
        else
            return $"[{field.FieldName}]";
    }

    // What an on-demand subreport prints in its place: its caption formula's value, or with
    // none its report's name, as Crystal prints it.
    private string OnDemandCaption(SubreportObject sub, ReportDefinition? report,
        Dictionary<string, string> knownFields, Dictionary<string, string> parameterMap,
        Dictionary<string, string>? groupNameMap = null)
    {
        if (sub.OnDemandCaptionFormula is { } formula)
            return ResolveTextWithFieldRefs("{" + formula + "}", knownFields,
                groupNameMap ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                report?.ReportComments ?? string.Empty, report?.ReportTitle ?? string.Empty, parameterMap);
        string name = sub.ReportName.Length > 0 ? sub.ReportName : sub.SubreportName;
        return name.StartsWith('=') ? $"={QuoteLiteral(name)}" : name;
    }

    // An on-demand subreport's caption is text, which Crystal's default alignment prints at the
    // left; RDL's General goes by the value, so an account number captioning a trial balance's
    // detail printed at the right of its column.
    private static ObjectFormat OnDemandCaptionFormat(ObjectFormat format) =>
        format.HAlign == HorizontalAlignment.Default ? format with { HAlign = HorizontalAlignment.Left } : format;

    // An on-demand subreport's place, at least one line of its caption tall. Crystal prints the
    // caption whole however short the object is drawn, and its section grows to hold it: a
    // caption in 12pt drawn 80 twips tall, 120 down a 245-twip detail, pushed every line after
    // it 151 twips down, the caption's line less the room left below its top.
    private ObjectBounds OnDemandCaptionBounds(SubreportObject sub)
    {
        if (sub.Format.FontSize is not double size || sub.Format.FontSizeFormula is not null)
            return sub.Bounds;
        double pitch = LinePitchPoints(sub.Format, size)
                       ?? EmPointsFor(sub.Format.FontName, size, sub.Format.Bold, sub.Format.Italic) * (1854 + 434 + 67) / 2048.0;
        int line = (int)Math.Ceiling(pitch * 20);
        return line > sub.Bounds.Height ? sub.Bounds with { Height = line } : sub.Bounds;
    }

    private void WriteImageTableCell(XmlWriter w, ImageObject image)
    {
        w.WriteStartElement("TableCell", RdlNs);
        w.WriteStartElement("ReportItems", RdlNs);
        w.WriteStartElement("Image", RdlNs);
        w.WriteAttributeString("Name", SanitizeName(image.Name.Length > 0 ? image.Name : $"image_{++_textboxCounter}"));
        WriteImageSourceElements(w, image);
        w.WriteEndElement(); // Image
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // TableCell
    }

    private void WriteImageSourceElements(XmlWriter w, ImageObject image)
    {
        if (image.Source == ImageSourceKind.Embedded)
        {
            w.WriteElementString("Source", RdlNs, "Embedded");
            w.WriteElementString("Value", RdlNs, EmbeddedImageName(image.EmbeddingIndex));
            // Crystal scales a picture to its object, across and down separately: a logo whose
            // object was drawn wider than the picture prints stretched, and an embedded
            // document's paragraphs span the width the object was given.
            w.WriteElementString("Sizing", RdlNs, "Fit");
        }
        else
        {
            w.WriteElementString("Source", RdlNs, "Database");
            w.WriteElementString("Value", RdlNs, $"=Fields!{SanitizeName(NormalizeFieldName(image.FieldName))}.Value");
            // Blob content type is unknowable at convert time; bmp matches
            // Crystal's typical DIB storage and is easy to adjust manually.
            w.WriteElementString("MIMEType", RdlNs, "image/bmp");
            w.WriteElementString("Sizing", RdlNs, "FitProportional");
        }
    }

    // padRightTwips keeps a table cell's text inside the field the report drew, rather than
    // letting it run to the edge of a column that is wider - see WriteTableCell.

    private readonly record struct CellInset(int Left, int Right, int Top, int Bottom)
    {
        // How the engine is to break the box's text into lines, where LineBreakInset knows it.
        public LineBreakRule? LineBreaks { get; init; }

        public static CellInset operator +(CellInset a, CellInset b) =>
            new(a.Left + b.Left, a.Right + b.Right, a.Top + b.Top, a.Bottom + b.Bottom)
            { LineBreaks = a.LineBreaks ?? b.LineBreaks };
    }

    // A font at a whole number of device pixels to the em, whose widths the report carries for
    // the boxes that break their lines by them.
    private sealed record LineBreakFont(string Family, bool Bold, bool Italic, int Ppem)
    {
        public string Name => $"{Family} {Ppem}{(Bold ? " Bold" : "")}{(Italic ? " Italic" : "")}";
    }

    // A box's lines in whole pixels of the device Crystal formats for: the font they are
    // measured in, how wide one may be, and how much lower they are drawn when the value prints
    // more than one. See LineBreaksOf.
    // Html text has indents too, so the engine is told how many of the pixels an inch has.
    private sealed record LineBreakRule(LineBreakFont Font, int WidthPixels, int DropTwips, int? UnitsPerInch = null);

    // The fonts of the boxes written with a LineBreakRule, whose widths the report gets once its
    // boxes are written (AddLineBreakFonts).
    private readonly SortedDictionary<string, LineBreakFont> _lineBreakFonts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How far outside an object's bounds Crystal puts the outer edge of its border: 2pt,
    /// on every side that has one. Measured at 300dpi on SalesByCustomer-Grouped, whose
    /// report title is framed on four sides and whose group total on four, and whose column
    /// labels are underlined: the title's frame runs x 50-2428, y 61-382 against bounds of
    /// 58.3-2420.8 and 69.4-375.0, the group total's x 942-1499 against 950-1491.7, and the
    /// underlines sit 6px below ours. A 1pt line, drawn inward from that edge.
    ///
    /// It is per edge, not per box. An underline moves down by the same 2pt but keeps its
    /// length - "Order Amount"'s spans x 1023-1327 against bounds of 1025-1325.8 - so only
    /// the sides that carry a border move out, and a full frame closes its corners at the
    /// enlarged rectangle.
    /// </summary>
    private const int BorderOutsetTwips = 40;

    /// <summary>
    /// The box a bordered object's textbox has to occupy for its border to land where
    /// Crystal draws it, and the padding that keeps its contents where they were.
    ///
    /// This engine draws a border line centred on the item's edge, so each bordered side is
    /// pushed out by the outset less half the line - 30 twips for a 1pt line - and padded by
    /// the same amount. A side is never pushed past the container's left or top edge, where
    /// RDL has no negative position to put it.
    ///
    /// A double edge is two such lines, a line's width apart: the inner where a single edge has
    /// its one, the outer beyond it. RDL's Double is as wide as the two and the gap between
    /// them, so the edge it is centred on is a line's width further out.
    /// </summary>
    private static int EdgeOutset(ObjectFormat fmt, byte code)
    {
        int line = fmt.BorderWidthTwips > 0 ? fmt.BorderWidthTwips : 20;
        return code == 0 ? 0 : Math.Max(0, BorderOutsetTwips - line / 2) + (code == DoubleLine ? line : 0);
    }

    /// <summary>
    /// The room Crystal holds under a subreport object that has a bottom border, in twips: its
    /// section ends that far below what the subreport prints, once the subreport has outgrown
    /// the section (see TrailingRoomTwips).
    /// </summary>
    private const int SubreportRoomBelowTwips = 40;

    /// <summary>
    /// The room a subreport's companion ends with, below everything it prints, in twips, for
    /// the subreport object's format: the part of the room Crystal holds under it
    /// (SubreportRoomBelowTwips) that lies above the centre of its bottom border, where the
    /// engine draws the frame's bottom edge (BorderFrame); the rest is held below the frame
    /// (WriteSubreportRoomBelowFrame). The frame grows to the companion's bottom, so a grown
    /// subreport's border is drawn where Crystal draws it: a 1pt line spanning 1pt to 2pt below
    /// its last section, not 1.5pt to 2.5pt.
    /// </summary>
    public static int SubreportTrailingRoomTwips(ObjectFormat? fmt) =>
        fmt is { BorderBottom: not 0 } ? Math.Min(SubreportRoomBelowTwips, EdgeOutset(fmt, fmt.BorderBottom)) : 0;

    private static (ObjectBounds Frame, CellInset Padding) BorderFrame(ObjectFormat? fmt, ObjectBounds b)
    {
        if (fmt is null) return (b, default);
        int Outset(byte code) => EdgeOutset(fmt, code);
        int left = Math.Min(Outset(fmt.BorderLeft), Math.Max(0, b.Left));
        int top = Math.Min(Outset(fmt.BorderTop), Math.Max(0, b.Top));
        int right = Outset(fmt.BorderRight);
        int bottom = Outset(fmt.BorderBottom);
        if (left + top + right + bottom == 0) return (b, default);
        return (new ObjectBounds(b.Left - left, b.Top - top, b.Width + left + right, b.Height + top + bottom),
            new CellInset(left, right, top, bottom));
    }

    /// <summary>
    /// The object's own box, expressed inside the cell that is going to hold it.
    ///
    /// A group band's objects do not define this table's columns - the detail band does -
    /// so an object here starts wherever the report drew it, which is generally somewhere
    /// inside the column that contains it rather than at that column's left edge. Crystal
    /// draws SalesByCustomer-Grouped's "Order Amount" label 1,122 twips into a column 3,522
    /// twips wide, and writing it as a plain cell put it at the column's start: three
    /// quarters of an inch left of where the real engine renders it, a clear label-width
    /// away from its own position. Vertically the same: a group band is one row as tall as
    /// the whole section, and its objects sit at their own Top inside it, so plain cells
    /// flushed every one of them to the top of the row.
    ///
    /// This was padding until it had to carry a border as well. Padding insets the text and
    /// leaves the frame alone, so an underline drawn on a label came out as wide as the
    /// column and a subtotal's background filled it - the object's box is what the border
    /// and the background need, and only a positioned item inside a Rectangle has one. The
    /// width is the object's, never the cell's: an object wider than its cell keeps its own
    /// width, which is what Crystal draws, and the Rectangle decides what that overflow
    /// looks like.
    ///
    /// Left clamps at zero. An object left of the cell it is placed in cannot be expressed
    /// inside it - RDL has no negative Left - and the cell's own edge is the nearest place
    /// there is, which is where such an object landed before any of this.
    /// </summary>
    private static ObjectBounds CellFrameTwips(ReportObject obj, int cellStartTwips) =>
        new(Math.Max(0, obj.Bounds.Left - cellStartTwips), obj.Bounds.Top,
            obj.Bounds.Width, obj.Bounds.Height);

    /// <summary>
    /// The frame for a group band's object, or none if it does not belong to this column.
    ///
    /// Cells in these bands are matched to columns by field name, not by position, and the
    /// two can disagree: a group footer's Sum of a field is placed in that field's column
    /// wherever the report happens to have drawn the summary. A frame measured from a
    /// column the object does not sit in is not a measurement of anything - it would push
    /// the object by an arbitrary distance, or clamp to zero and look like a coincidence -
    /// so the object has to be inside the column before its offset within it means
    /// something, and where it is not the cell stays the plain full-width one it was.
    /// </summary>
    private static ObjectBounds? BandCellFrame(ReportObject? obj, int columnIndex,
        List<int> columnStarts) =>
        obj is not null
        && columnIndex < columnStarts.Count
        && ColumnIndexForLeft(obj.Bounds.Left, columnStarts) == columnIndex
            ? CellFrameTwips(obj, columnStarts[columnIndex])
            : null;

    /// <summary>
    /// The inside of an RDL expression, or null when there is nothing to compare. A value
    /// is only usable here when it is an expression - "=Sum(Fields!X.Value)" becomes
    /// "Sum(Fields!X.Value)". Literal text and the "[Field]" placeholder emitted for a
    /// field nothing resolved are refused: comparing those would either fail at render time
    /// or silently never match.
    /// </summary>
    private static string? ComparableValue(string? value) =>
        value is not null && value.Length > 1 && value[0] == '='
            ? value[1..]
            : null;

    /// <summary>
    /// Crystal's highlighting rules as one nested IIf, with the object's own colour as the
    /// innermost else. The first rule is the outermost test because Crystal applies the
    /// first one that matches, and rules that do not set this particular colour are skipped
    /// rather than resolved to the default - a rule setting only a background must leave the
    /// font alone.
    /// </summary>
    private static string? ConditionalColor(IReadOnlyList<ConditionalFormat> rules,
        Func<ConditionalFormat, string?> pick, string? ownColor, string fallback, string test)
    {
        if (!rules.Any(r => pick(r) is not null)) return null;
        string expr = $"\"{ownColor ?? fallback}\"";
        for (int i = rules.Count - 1; i >= 0; i--)
        {
            if (pick(rules[i]) is not string c) continue;
            string op = rules[i].Operator == ConditionalOperator.LessThan ? "<" : ">";
            string threshold = rules[i].Threshold.ToString("0.################",
                System.Globalization.CultureInfo.InvariantCulture);
            expr = $"IIf({test} {op} {threshold}, \"{c}\", {expr})";
        }
        return "=" + expr;
    }

    /// <summary>
    /// Whether a format string is a numeric picture, and so needs the culture that spells
    /// this report's separators.
    ///
    /// "," and "." in a .NET numeric format string are placeholders the culture fills in, so
    /// "#,##0.00" only renders "1.234,56" under a culture that says so. A date format from
    /// this converter never needs that: its separators are quoted literals ("MM'/'dd'/'yyyy")
    /// and a date that defers to the machine carries no format string at all. A numeric
    /// picture is the only thing here with an unquoted separator in it, and '0' or '#' is
    /// what distinguishes one - no date pattern this converter writes contains either.
    /// </summary>
    private static bool NeedsSeparatorCulture(string? format) =>
        format is not null && (format.Contains('0') || format.Contains('#'));

    /// <summary>
    /// A date's format as an expression choosing among its three orders by the field's Date
    /// Order formula, or null when it has none that translates. A value outside Crystal's
    /// three constants keeps the order the record itself holds.
    /// </summary>
    private static string? DateOrderFormat(ObjectFormat fmt)
    {
        if (fmt.DateOrderFormula is null || fmt.DateFormatsByOrder is not { Count: 3 } formats
            || fmt.FormatString is null
            || TranspileSectionFormula(fmt.DateOrderFormula, "DateOrder") is not { } order
            || !order.StartsWith('='))
            return null;
        static string Literal(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        string choice = Literal(fmt.FormatString);
        for (int i = 2; i >= 0; i--)
            choice = $"IIF(({order[1..]}) = {i}, {Literal(formats[i])}, {choice})";
        return "=" + choice;
    }

    /// <summary>
    /// The format of a time on a 12-hour clock without a leading zero, as an expression that
    /// prints a space before an hour of one digit: Crystal sets " 3:00:00PM" and "10:00:00AM"
    /// so that their minutes line up. It shows only where the time is not set against its right
    /// edge. Null for any other format, and for a value that is not an expression.
    /// </summary>
    private static string? ClockFormat(ObjectFormat fmt, string? valueExpr)
    {
        if (fmt.HAlign is HorizontalAlignment.Default or HorizontalAlignment.Right
            || fmt.FormatString is not { } format || ComparableValue(valueExpr) is not { } value) return null;
        // The hour is an h on its own, outside quoted text.
        var hour = System.Text.RegularExpressions.Regex.Match(format, "^(?:'[^']*'|[^'h])*(?=h(?!h))");
        if (!hour.Success) return null;
        static string Literal(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        return $"={Literal(hour.Value)} & IIf(Format({value}, \"hh\") < \"10\", \" \", \"\") & {Literal(format[hour.Length..])}";
    }

    /// <summary>
    /// The format of a time whose record holds its own AM and PM designators, as an expression
    /// choosing by the hour: Crystal prints a timesheet's " am" and " pm" as they are stored,
    /// "11:00 am" and "4:00 pm", where .NET's "tt" has only "AM" and "PM". Each side is quoted
    /// in place of the "tt" and keeps the space ClockFormat gives a short hour. Null for a format
    /// without them, and for a value that is not an expression.
    /// </summary>
    private static string? DesignatorFormat(ObjectFormat fmt, string? valueExpr)
    {
        if (fmt.AmDesignator is not { } am || fmt.PmDesignator is not { } pm || fmt.FormatString is not { } format
            || ComparableValue(valueExpr) is not { } value) return null;
        // The "tt" outside quoted text.
        var tt = System.Text.RegularExpressions.Regex.Match(format, "^(?:'[^']*'|[^'t]|t(?!t))*(?=tt)");
        if (!tt.Success) return null;
        static string Literal(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        string Side(string designator)
        {
            string f = format[..tt.Length] + "'" + designator + "'" + format[(tt.Length + 2)..];
            return ClockFormat(fmt with { FormatString = f }, valueExpr)?[1..] ?? Literal(f);
        }
        return $"=IIf(Format({value}, \"HH\") < \"12\", {Side(am)}, {Side(pm)})";
    }

    /// <summary>
    /// The format of a date and time on the machine's formats, as an expression: the short date
    /// of the machine that renders it, quoted, then the separator and Crystal's clock. Null for
    /// any other field, and for a value that is not an expression.
    /// </summary>
    private static string? MachineDateTimeFormat(ObjectFormat fmt, string? valueExpr)
    {
        if (fmt.FormatAfterMachineDate is not { } clock || ComparableValue(valueExpr) is not { } value)
            return null;
        string time = ClockFormat(fmt with { FormatString = clock }, valueExpr)?[1..] ?? $"\"{clock}\"";
        return $"=\"'\" & Format({value}, \"d\") & \"'\" & {time}";
    }

    /// <summary>
    /// The format of a number with no currency symbol, aligned left or centred: Crystal prints a
    /// space before it, which shows only where the number is not set against its right edge.
    /// Null for any other format, one with a currency symbol too (see FixedSymbolFormat). What a
    /// negative number does is not known, so it keeps the format it has.
    /// </summary>
    private static string? PlainNumberFormat(ObjectFormat fmt)
    {
        if (fmt.HAlign is not (HorizontalAlignment.Left or HorizontalAlignment.Center)
            || fmt.FormatString is not { } format) return null;
        string[] parts = format.Split(';');
        if (!parts[0].Contains('0') || parts[0].Any(c => c is not ('#' or '0' or ',' or '.'))) return null;
        string negative = parts.Length > 1 ? string.Join(';', parts[1..]) : "-" + format;
        return $"\" \"{parts[0]};{negative}";
    }

    /// <summary>
    /// A number's format as an expression giving the symbol its Currency Symbol formula
    /// returns, of the type its Currency Symbol Type formula returns, or null when neither
    /// translates. A type formula reading Next or Previous keeps the format's own type: the
    /// engine reads every earlier row for each, which a format on every record cannot afford.
    /// A type outside Crystal's three constants prints as the format's own.
    /// </summary>
    private static string? CurrencySymbolFormat(ObjectFormat fmt)
    {
        if (fmt.FormatsBySymbolType is not { Count: 3 } formats || fmt.CurrencySymbolType is < 0 or > 2)
            return null;
        static string Literal(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        string? type = fmt.CurrencySymbolTypeFormula is { } typeFormula
            && TranspileSectionFormula(typeFormula, "CurrencySymbolType") is { } t && t.StartsWith('=')
            && !ContainsRecordFunction(t) ? t[1..] : null;
        string? symbol = fmt.CurrencySymbolFormula is { } symbolFormula
            && TranspileSectionFormula(symbolFormula, "CurrencySymbol") is { } sy && sy.StartsWith('=')
            ? sy[1..] : null;
        if (type is null && symbol is null) return null;

        // The symbol sits inside the format's quotes, so a quote it holds is dropped, as the
        // record's own symbol's is.
        string Format(string f)
        {
            string[] parts = f.Split(ObjectFormat.CurrencySymbolStandIn);
            if (parts.Length == 1) return Literal(f);
            string glue = symbol is null ? Literal(string.Empty)
                : $"Replace({symbol}, \"\"\"\", \"\")";
            return string.Join($" & {glue} & ", parts.Select(Literal));
        }
        string choice = Format(formats[fmt.CurrencySymbolType]);
        if (type is not null)
            for (int i = 2; i >= 0; i--)
                choice = $"IIF(({type}) = {i}, {Format(formats[i])}, {choice})";
        return "=" + choice;
    }

    /// <summary>
    /// A number's format as an expression that sets a fixed currency symbol apart from it, or
    /// null for a format with no fixed symbol or whose widths are not known. Crystal prints a
    /// fixed symbol, the spaces that fill the box and the number as one text, so the symbol
    /// stands near the box's left edge, a little over an eighth of an inch in for Arial 8, and
    /// moves by less than a space with the number beside it. In Crystal's renders of about 70
    /// reports it is as many whole spaces as fit, measured in the widths Crystal breaks lines
    /// by (LinePixels) in the box less a point, and one at the least; a format with a bracketed
    /// negative leaves room for both brackets, for a positive number too.
    /// </summary>
    private string? FixedSymbolFormat(ObjectFormat fmt, string? valueExpr)
    {
        if (fmt.FixedSymbolBoxTwips <= 0 || fmt.FontSize is not double size || fmt.FontName is not { } family
            || valueExpr is not ['=', .. var value] || fmt.FormatString is not { } format)
            return null;
        // The number as the positive section writes it, between the symbol and any room after it.
        var parts = System.Text.RegularExpressions.Regex.Match(format, "^(?<symbol>\"[^\"]+\")(?<number>[#,0]+(?<decimals>\\.0+)?)(\"\u00A0\")?(;|$)");
        if (!parts.Success)
            return null;
        string symbol = parts.Groups["symbol"].Value, number = parts.Groups["number"].Value;
        int decimals = parts.Groups["decimals"].Length;
        bool grouped = number.Contains(',');
        int ppem = (int)Math.Round(size * _measureDpi / 72, MidpointRounding.AwayFromZero);
        int? Width(string text) => LinePixels(family, fmt.Bold, fmt.Italic, ppem, _measureDpi, text);
        if (Width(" ") is not int space || Width("0") is not int digit || Width(",") is not int comma
            || Width(symbol.Trim('"') + (decimals > 0 ? "." : "")) is not int fixedPart || Width("()") is not int brackets
            || Width("-") is not int minus)
            return null;

        // The spaces for each length the number's whole part can print at, its separators with it.
        string Spaces(int sign)
        {
            double room = Math.Round(fmt.FixedSymbolBoxTwips * _measureDpi / 1440.0) - _measureDpi / 72.0
                - fixedPart - sign - Math.Max(0, decimals - 1) * digit;
            var counts = new List<int>();
            for (int length = 1; counts.Count == 0 || counts[^1] > 1; length++)
            {
                int commas = grouped ? length / 4 : 0;
                counts.Add(Math.Max(1, (int)Math.Floor((room - (length - commas) * digit - commas * comma) / space)));
            }
            string printed = $"Len(Format(Abs({value}), \"{number}\")) - {decimals}";
            return counts.Count == 1 ? "\" \""
                : $"Space(Choose(Math.Max(1, Math.Min({counts.Count}, {printed})), {string.Join(", ", counts)}))";
        }
        bool bracketed = format.Contains('(');
        string[] sections = format.Split(';');
        for (int i = 0; i < sections.Length; i++)
        {
            string section = "\"" + sections[i].Replace("\"", "\"\"") + "\"";
            int at = section.IndexOf(symbol.Replace("\"", "\"\""), StringComparison.Ordinal);
            if (at >= 0)
            {
                int end = at + symbol.Replace("\"", "\"\"").Length - 2;
                section = section[..end] + "\" & " + Spaces(bracketed ? brackets : i == 1 ? minus : 0) + " & \"" + section[end..];
            }
            sections[i] = section;
        }
        return "=" + string.Join(" & \";\" & ", sections);
    }

    /// <summary>
    /// A fixed symbol's format where the symbol is to print once on a page: with it on the
    /// first record, without it on the rest. RDL has no test for the first on a page, so it is
    /// the first of the report, or of the innermost group that starts a page for each of its
    /// instances; on the later pages of a list that runs on, the symbol does not print again.
    /// Only details and group headers print more than once on a page from one record each.
    /// </summary>
    private string OneSymbolPerPage(ObjectFormat fmt, string format, Section? section)
    {
        if (fmt.FormatAfterFirstSymbol is not { } after || section?.Type is not (SectionType.Details or SectionType.GroupHeader))
            return format;
        static string Literal(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        string scope = "Nothing";
        foreach (int group in _pagedGroups)
            if (section.Type == SectionType.Details || group <= section.GroupLevel)
            {
                scope = $"\"Group{group + 1}\"";
                break;
            }
        return $"=IIf(RowNumber({scope}) = 1, {(format.StartsWith('=') ? format[1..] : Literal(format))}, {Literal(after)})";
    }

    // The groups that start a page for each instance, by any header or footer section's New
    // Page Before or After.
    private static List<int> PagedGroups(ReportDefinition report) =>
        [.. Enumerable.Range(0, report.Groups.Count).Reverse().Where(level => report.Sections.Any(s => s.GroupLevel == level
            && (s.Type == SectionType.GroupHeader && (s.NewPageBefore || TranspileNewPageBeforeFormula(s.NewPageBeforeFormula, report) is not null)
                || s.Type == SectionType.GroupFooter && (s.NewPageAfter || TranspileNewPageAfterFormula(s.NewPageAfterFormula, report) is not null))))];

    // boxHeightTwips is the object's own height inside any padding, where it is known.
    // cellRoomBelow says inset.Bottom is the room a plain table cell has below its object.
    // onlyWithValue: the object is a field, which Crystal draws no border around, and no
    // background behind, where it prints nothing (see below); behindColor is then the colour
    // behind it, that of the band whose cell it fills.
    // ownBox: the textbox is the object's box, not a table cell that may be taller than it.
    // lineCount is how many lines the text prints on where that is known, and emptyLinesAfter
    // how many empty ones end it, and drawnHeightTwips the height the object was drawn at, where
    // the box is given room to grow in; the three are for the vertical alignment (AlignVertically).
    private void WriteObjectStyle(XmlWriter w, ObjectFormat? fmt,
        string? valueExpr = null, CellInset inset = default, int? boxHeightTwips = null,
        bool cellRoomBelow = false, bool onlyWithValue = false, double? tallestRunPitch = null, string? behindColor = null,
        Section? section = null, FontChanges? fontChanges = null, bool ownBox = false,
        int? lineCount = null, int emptyLinesAfter = 0, int? drawnHeightTwips = null, bool oneLineRuns = false)
    {
        if (fmt is null && inset == default) return;
        // Highlighting rules compare the object's own value, so they can only be emitted
        // where that value is an expression this can test. A cell holding literal text has
        // nothing to compare and its rules are dropped.
        var rules = fmt?.Conditions ?? [];
        string? test = rules.Count > 0 ? ComparableValue(valueExpr) : null;
        string? condFore = test is null ? null
            : ConditionalColor(rules, r => r.FontColor, fmt?.ForeColor, "#000000", test);
        string? condBack = test is null ? null
            : ConditionalColor(rules, r => r.BackColor, fmt?.BackColor, "Transparent", test);
        bool hasBorders = fmt is not null &&
            (fmt.BorderLeft != 0 || fmt.BorderRight != 0 || fmt.BorderTop != 0 || fmt.BorderBottom != 0
             || fmt.BorderTopFormula is not null || fmt.BorderBottomFormula is not null);
        bool needsCulture = _separatorCulture is not null
                         && NeedsSeparatorCulture(fmt?.FormatString);
        bool hasStyle = inset != default || needsCulture
                     || condFore is not null || condBack is not null
                     || (fmt is not null &&
                         (fmt.Bold || fmt.Italic || fmt.Underline
                          || fmt.FontName is not null || fmt.FontSize.HasValue
                          || fmt.ForeColor is not null
                          || fmt.BackColor is not null
                          || hasBorders
                          || fmt.FormatString is not null
                          || fmt.HAlign != HorizontalAlignment.Default));
        if (!hasStyle) return;

        // Crystal's first baseline sits at a different depth in its box than ours - see
        // BaselineDropTwips. The drop rides on top of whatever inset the object already has.
        // Where Crystal's is higher the padding is negative, and the engine moves the line up
        // by that much.
        //
        // The drop is inside Crystal's first line, not added to it, so the box holds no fewer
        // lines and grows no taller for it: the same amount comes off the bottom padding, which
        // the engine takes from the box with the top when it counts the lines that fit and adds
        // to the text when it grows the box. Without that, a form's two-line 6pt labels lost
        // their second line, and a list's growing 8pt field grew every row by its drop.
        //
        // A field Crystal interprets as HTML is laid out as a text object is, whatever it
        // holds: the runtime draws a no-printer report's Arial 8 field holding "a", set to
        // interpret HTML, 1.05pt lower than the plain field, level with a text object's line.
        bool engineAligns = false;
        var (drop, topPadding, bottomPadding, lineHeight) = Layout(fmt);
        (int Drop, int Top, int Bottom, string? LineHeight) Layout(ObjectFormat? fmt)
        {
            int drop = fontChanges?.FirstDropTwips ?? BaselineDropTwips(fmt is { InterpretsHtml: true, IsTextObject: false }
                ? fmt with { IsTextObject = true } : fmt);
            int topPadding = inset.Top + drop;
            int bottomPadding = Math.Max(inset.Bottom, 0) - drop - (fontChanges?.StepTwips ?? 0);

            // The pitch Crystal sets the lines at, which the engine otherwise takes from the font's
            // own ascent, descent and line gap; see LinePitchPoints.
            //
            // A growing box that holds any text is at least one line at the pitch tall in Crystal,
            // however short it was drawn: a field of Arial 8 drawn 180 twips tall, with its 210-twip
            // line, makes a section of 180 twips 210, and one drawn 187 twips tall 120 twips down
            // a section of 307 makes it 330, through the runtime for fields and text objects, set
            // for a printer and for none. A growing box of a height not known here keeps the
            // engine's own line height.
            string? lineHeight = null;
            if (fmt is { FontSize: double fontSize }
                && LinePitchPoints(fmt, fontSize) is { } pitch
                && (!fmt.CanGrow || boxHeightTwips is not null))
            {
                lineHeight = $"{pitch * fmt.LineSpacing:0.###}pt";
                // Crystal grows a section to the bottom of the object that grew, not by what it
                // grew: the room a plain cell has below its object is not kept under a grown one.
                // A list's three-line addresses, 9.25pt boxes in 11.05pt rows, made rows of three
                // lines, 27.75pt, where the room counted made them 29.05pt. So a plain cell's room
                // below is no padding at all. The engine measures a growing box as its lines at the
                // pitch, to the point, so nothing is allowed for its measure: a box of four 9.25pt
                // lines is 37pt, and a list of them keeps Crystal's pitch down the page.
                if (fmt.CanGrow && boxHeightTwips is not null && cellRoomBelow)
                    bottomPadding = -drop;
                // A box that may not grow prints as many lines in Crystal as CrystalLinesIn says,
                // where the engine prints every line whose letters, its ascent and descent, fit
                // below the line before: two lines of Arial 10 at a 12pt pitch need 22pt there and
                // 14.4pt in Crystal. The bottom padding leaves the engine room for Crystal's count
                // and no more; only the count of the lines a box may not grow past reads it. The
                // engine sets the lines at the pitch as it is written (WrittenPoints), which may be
                // a hair more than the one worked out here. Lines holding bold words may be set further apart
                // (TallerStyledPitch), and the room is left at their pitch, Crystal's count kept: a
                // notice's four lines, three of them with bold words, lost the fourth.
                if (!fmt.CanGrow && boxHeightTwips is int height && height > 0)
                {
                    //
                    // Text in more than one font is counted at the pitch most of it is set at, with
                    // what its title and empty lines take more or less than that: counted at the
                    // pitch of a 14pt title, a notice in 11pt lost its last line.
                    double pitchTwips = fontChanges is null ? pitch * fmt.LineSpacing * 20 : fontChanges.MainPitch * 20;
                    double extraTwips = fontChanges?.ExtraTwips ?? 0;
                    double roomPitch = Math.Max(pitchTwips / 20, (tallestRunPitch ?? 0) * fmt.LineSpacing);
                    double enginePitchTwips = Math.Max(roomPitch * 20, WrittenPoints(roomPitch) * 20);
                    int fit = (int)Math.Ceiling((CrystalLinesIn((int)(height - extraTwips), pitchTwips) - 1) * enginePitchTwips
                        + extraTwips + EngineLineTwips(fontChanges?.Main ?? fmt, fontChanges?.Main.FontSize ?? fontSize)) + 1;
                    bottomPadding += height - fit;
                }
                AlignVertically(fmt, pitch * fmt.LineSpacing * 20, fontSize);
            }
            if (WritingModeOf(fmt) is not null)
                topPadding = bottomPadding = 0;
            // Runs on one line in html (RunsFitOnOneLine): the engine starts a smaller one below
            // a larger, and leaves it out as a line of its own where it reaches the box's foot.
            // There is no other line to leave out, so the foot is put well below.
            if (oneLineRuns)
                bottomPadding = Math.Min(bottomPadding, -topPadding - (boxHeightTwips ?? 0));
            return (drop, topPadding, bottomPadding, lineHeight);

            // Crystal centres an object's lines in its box, or stands them at its foot, as a
            // block of the lines at their pitch, an empty one that ends the text included: a
            // one-line 185-twip heading in a box 465 twips tall prints 140 twips down it, one of
            // two lines 47, and a 189-twip line set at the foot of a 277-twip box 88. Lines
            // taller than their box start at its top. The room above them is padding, taken back
            // off the bottom as the drop is.
            //
            // How many lines a value makes is not always known here. The engine then centres or
            // drops them itself, by the letters of the lines, their ascent and descent, and the
            // padding makes up what a line's pitch and first baseline differ from that by.
            void AlignVertically(ObjectFormat fmt, double pitchTwips, double fontSize)
            {
                if (fmt.VAlign == VerticalAlignment.Top || (drawnHeightTwips ?? boxHeightTwips) is not int box)
                    return;
                bool middle = fmt.VAlign == VerticalAlignment.Middle;
                bool html = fmt.InterpretsHtml && fmt.IsTextObject;
                int? lines = lineCount ?? (!html && (!ownBox || fmt.CanGrow || fmt.InterpretsHtml
                    || CrystalLinesIn(box, pitchTwips) == 1) ? 1 : null);
                if (lines is int count)
                {
                    double room = box - (count + emptyLinesAfter) * pitchTwips - (fontChanges?.ExtraTwips ?? 0);
                    int above = (int)Math.Round(Math.Max(0, middle ? room / 2 : room));
                    topPadding += above;
                    bottomPadding -= above;
                }
                else if (!html)
                {
                    engineAligns = true;
                    int both = topPadding + bottomPadding;
                    double foot = pitchTwips * (1 + emptyLinesAfter) - EngineLineTwips(fmt, fontSize) - drop;
                    bottomPadding = (int)Math.Round(middle
                        ? (both + inset.Bottom - inset.Top + foot - drop) / 2.0
                        : inset.Bottom + foot);
                    topPadding = both - bottomPadding;
                }
            }
        }

        // A Font Size formula sets the size record by record, and with it everything this sets
        // by the size: the em, the pitch and the first baseline's padding. Each is written as a
        // choice among its values at every half point to 48, worked out here as for a fixed
        // size, and the object's own where the formula gives that size or one out of range.
        // A statement's rows print in the size their data asks for: the runtime draws a field
        // whose formula gives 17 at 15.2pt, 13 at 11.65pt and 5 at 4.45pt, and a growing one
        // makes its section as tall as a 17pt line.
        string? sizeExpr = fmt is { FontSize: double ownSize, FontSizeFormula: { } sizeFormula }
            && TranspileSectionFormula(sizeFormula, "FontSize") is ['=', .. var se] && !ContainsRecordFunction(se)
            ? se : null;
        string? BySize(Func<ObjectFormat, string?> value)
        {
            if (sizeExpr is null || value(fmt!) is not string own) return null;
            var sb = new System.Text.StringBuilder();
            sb.Append($"=IIf(IsNothing({sizeExpr}), \"{own}\", IIf(({sizeExpr}) = {fmt!.FontSize!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}")
              .Append($" Or ({sizeExpr}) < 1 Or ({sizeExpr}) > 48, \"{own}\", Choose(CInt(({sizeExpr}) * 2) - 1");
            for (int half = 2; half <= 96; half++)
                sb.Append($", \"{value(fmt with { FontSize = half / 2.0 }) ?? own}\"");
            return sb.Append(")))").ToString();
        }

        // A field that prints more than one line is laid out as a text object is, its first
        // baseline the ascent in whole pixels of the device rather than in twips: the Crystal
        // runtime draws a no-printer report's Arial 8 field holding "a" + Chr(10) + "b" 1.05pt
        // lower than the same field holding "a", level with a text object's first line. One
        // that prints a single line - its only break the last, or its box too short for a
        // second - keeps the field's baseline. Which it is depends on the value, so a field
        // whose string formula writes a line break chooses its padding by whether the value
        // it prints holds one. A value that runs to a second line by wrapping is seen only by
        // the engine, which lowers it itself where it breaks the lines (LineBreaksOf).
        string? lineBreakTest = null;
        int lineBreakDrop = 0;
        if (fmt is { IsTextObject: false } && sizeExpr is null && inset.LineBreaks is null && IsWithoutFinalLineBreak(valueExpr)
            && !(!fmt.CanGrow && boxHeightTwips is int oneLineHeight && fmt.FontSize is double size
                 && LinePitchPoints(fmt, size) is { } boxPitch
                 && CrystalLinesIn(oneLineHeight, boxPitch * fmt.LineSpacing * 20) < 2))
        {
            lineBreakDrop = BaselineDropTwips(fmt with { IsTextObject = true }) - drop;
            string v = valueExpr![1..];
            lineBreakTest = $"InStr({v}, Chr(10)) > 0 Or InStr({v}, Chr(13)) > 0";
        }
        string Padding(int twips, int multiLineTwips) => lineBreakDrop == 0 ? TwipsToRdl(twips)
            : $"=IIf({lineBreakTest}, \"{TwipsToRdl(multiLineTwips)}\", \"{TwipsToRdl(twips)}\")";

        // Turned text starts at the box's bottom edge, or its top, and its baseline is as far
        // from the edge its letters' tops face as an upright line's is from the top of its box.
        // The engine sets that eight tenths of the em from the edge, past the padding there; the
        // rest of the padding is an upright line's.
        string? writingMode = WritingModeOf(fmt);
        if (writingMode is not null)
        {
            int edge = FirstBaselineTwips(fmt!.FontName!, fmt.FontSize!.Value, fmt.Bold, fmt.Italic, fmt.IsTextObject, _measureDpi)!.Value
                - (int)Math.Round(EmPointsFor(fmt.FontName, fmt.FontSize.Value, fmt.Bold, fmt.Italic) * 20 * 0.8);
            inset = fmt.TextRotation == 90 ? new CellInset(edge, 0, 0, 0) : new CellInset(0, edge, 0, 0);
        }

        w.WriteStartElement("Style", RdlNs);
        if (inset.Left > 0)
            w.WriteElementString("PaddingLeft", RdlNs, TwipsToRdl(inset.Left));
        if (inset.Right > 0)
            w.WriteElementString("PaddingRight", RdlNs, TwipsToRdl(inset.Right));
        if (BySize(f => TwipsToRdl(Layout(f).Top)) is { } topBySize)
            w.WriteElementString("PaddingTop", RdlNs, topBySize);
        else if (topPadding != 0 || lineBreakDrop != 0)
            w.WriteElementString("PaddingTop", RdlNs, Padding(topPadding, topPadding + lineBreakDrop));
        if (BySize(f => TwipsToRdl(Layout(f).Bottom)) is { } bottomBySize)
            w.WriteElementString("PaddingBottom", RdlNs, bottomBySize);
        else if (bottomPadding != 0 || lineBreakDrop != 0)
            w.WriteElementString("PaddingBottom", RdlNs, Padding(bottomPadding, bottomPadding - lineBreakDrop));
        if (fmt is null)
        {
            w.WriteEndElement(); // Style
            return;
        }
        // What a report draws as an "underline" beneath a column label or a box around a
        // title is border formatting on the object, not a line object. The engine draws a
        // border edge only where both its style and its width are set, so both are written.
        // The drop-shadow flag has no RDL expression and is not emitted.
        if (hasBorders)
        {
            // A field whose value is empty text draws no border in Crystal, where one holding a
            // space does: the Crystal runtime exports a field with a top border, its formula
            // giving "", with no rule, and with the rule for " " or "x". A bill's comment line,
            // ruled above for when there is a comment, drew a rule across every bill without one.
            string BorderStyle(byte code) => onlyWithValue && valueExpr is ['=', ..]
                ? $"=IIf(Len({valueExpr[1..]}) = 0, \"None\", \"{RdlBorderStyle(code)}\")"
                : RdlBorderStyle(code);
            // A Line Style formula's constant, the same codes, decides an edge record by record;
            // one that gives nothing leaves the edge as the object has it. A statement rules
            // its total lines above and below by the row's data.
            string? ByFormula(string? formula, byte own) =>
                formula is not null && TranspileSectionFormula(formula, "LineStyle") is ['=', .. var e]
                && !ContainsRecordFunction(e)
                    ? $"=IIf(IsNothing({e}), \"{(own == 0 ? "None" : RdlBorderStyle(own))}\", "
                      + $"Choose(CInt({e}) + 1, \"None\", \"Solid\", \"Double\", \"Dashed\", \"Dotted\"))"
                    : null;
            w.WriteStartElement("BorderStyle", RdlNs);
            if (fmt.BorderLeft != 0) w.WriteElementString("Left", RdlNs, BorderStyle(fmt.BorderLeft));
            if (fmt.BorderRight != 0) w.WriteElementString("Right", RdlNs, BorderStyle(fmt.BorderRight));
            if (ByFormula(fmt.BorderTopFormula, fmt.BorderTop) is { } top) w.WriteElementString("Top", RdlNs, top);
            else if (fmt.BorderTop != 0) w.WriteElementString("Top", RdlNs, BorderStyle(fmt.BorderTop));
            if (ByFormula(fmt.BorderBottomFormula, fmt.BorderBottom) is { } bottom) w.WriteElementString("Bottom", RdlNs, bottom);
            else if (fmt.BorderBottom != 0) w.WriteElementString("Bottom", RdlNs, BorderStyle(fmt.BorderBottom));
            w.WriteEndElement();
            // In the border's own colour: Crystal draws a text object's white bottom border as
            // white, which shows nothing on the page. In the default black, an invoice's empty
            // white-ruled text object drew a second rule under its address block.
            if (fmt.BorderColor is { } color)
            {
                w.WriteStartElement("BorderColor", RdlNs);
                w.WriteElementString("Default", RdlNs, color);
                w.WriteEndElement();
            }
            WriteBorderWidth(w, fmt, ByFormula(fmt.BorderTopFormula, fmt.BorderTop), ByFormula(fmt.BorderBottomFormula, fmt.BorderBottom));
        }
        // A highlighting rule supersedes the object's own colour, and carries it as the
        // expression's else branch, so only one of the two is ever written.
        if (condBack is not null)
            w.WriteElementString("BackgroundColor", RdlNs, condBack);
        // Nor is a field's background painted where its value is empty text, though a text
        // object's is: a work order's grey boxes behind a parameter left empty printed here and
        // not in Crystal, and so for a formula giving "" in seven more reports.
        else if (fmt.BackColor is not null)
            w.WriteElementString("BackgroundColor", RdlNs, onlyWithValue && valueExpr is ['=', ..] && fmt.BackColor != behindColor
                ? $"=IIf(Len({valueExpr[1..]}) = 0, \"{behindColor ?? "Transparent"}\", \"{fmt.BackColor}\")"
                : fmt.BackColor);
        if (condFore is not null)
            w.WriteElementString("Color", RdlNs, condFore);
        else if (fmt.ForeColor is not null)
            w.WriteElementString("Color", RdlNs, fmt.ForeColor);
        if (fmt.FontName is not null)
            w.WriteElementString("FontFamily", RdlNs, fmt.FontName);
        if (fmt.FontSize.HasValue)
            w.WriteElementString("FontSize", RdlNs,
                BySize(f => $"{EmPointsFor(f.FontName, f.FontSize!.Value, f.Bold, f.Italic):0.###}pt")
                ?? $"{EmPointsFor(fmt.FontName, fmt.FontSize.Value, fmt.Bold, fmt.Italic):0.###}pt");
        if (lineHeight is not null)
            w.WriteElementString("LineHeight", RdlNs, BySize(f => Layout(f).LineHeight) ?? lineHeight);
        // A Font Style formula's constant decides the weight and slant record by record:
        // crBold is 1 and crBoldItalic 3, crItalic 2. One that gives nothing leaves the
        // object's own.
        string? style = fmt.FontStyleFormula is { } styleFormula
            && TranspileSectionFormula(styleFormula, "FontStyle") is ['=', .. var st] && !ContainsRecordFunction(st)
            ? st : null;
        if (style is not null)
        {
            string ownWeight = fmt.Bold ? "Bold" : "Normal", ownSlant = fmt.Italic ? "Italic" : "Normal";
            w.WriteElementString("FontWeight", RdlNs,
                $"=IIf(IsNothing({style}), \"{ownWeight}\", IIf(({style}) = 1 Or ({style}) = 3, \"Bold\", \"Normal\"))");
            w.WriteElementString("FontStyle", RdlNs,
                $"=IIf(IsNothing({style}), \"{ownSlant}\", IIf(({style}) = 2 Or ({style}) = 3, \"Italic\", \"Normal\"))");
        }
        else
        {
            if (fmt.Bold)
                w.WriteElementString("FontWeight", RdlNs, "Bold");
            if (fmt.Italic)
                w.WriteElementString("FontStyle", RdlNs, "Italic");
        }
        if (fmt.Underline)
            w.WriteElementString("TextDecoration", RdlNs, "Underline");
        if (fmt.FormatString is not null)
            w.WriteElementString("Format", RdlNs, DateOrderFormat(fmt) ?? DesignatorFormat(fmt, valueExpr) ?? CurrencySymbolFormat(fmt)
                ?? PlainNumberFormat(fmt) ?? ClockFormat(fmt, valueExpr)
                ?? OneSymbolPerPage(fmt, FixedSymbolFormat(fmt, valueExpr) ?? fmt.FormatString, section));
        else if (MachineDateTimeFormat(fmt, valueExpr) is { } machineFormat)
            w.WriteElementString("Format", RdlNs, machineFormat);
        // A field Crystal interprets as HTML draws its tags as styles, as the engine does a
        // value whose format is html; written as plain text, a pay listing's "<b>Pay Period:</b>"
        // printed its tags.
        else if (fmt.InterpretsHtml)
            w.WriteElementString("Format", RdlNs, "html");
        // The separators, on the one object that needs them and nowhere else. Style's
        // Language falls back to the report's, which falls back to the rendering machine,
        // so leaving it off everything else is what lets a date defer the way Crystal
        // defers it.
        if (needsCulture)
            w.WriteElementString("Language", RdlNs, _separatorCulture);
        // A time with AM or PM prints Crystal's designators, which are English (see
        // RptParser.BuildTimeFormat), where the machine's own may be "a.m." and "p.m.".
        else if ((fmt.FormatString ?? MachineDateTimeFormat(fmt, valueExpr)) is { } timeFormat && System.Text.RegularExpressions.Regex.IsMatch(System.Text.RegularExpressions.Regex.Replace(timeFormat, "'[^']*'", ""), "tt"))
            w.WriteElementString("Language", RdlNs, "en-US");
        if (fmt.HAlign != HorizontalAlignment.Default)
            w.WriteElementString("TextAlign", RdlNs, RdlTextAlign(fmt.HAlign));
        if (writingMode is not null)
            w.WriteElementString("WritingMode", RdlNs, writingMode);
        else if (engineAligns)
            w.WriteElementString("VerticalAlign", RdlNs, fmt.VAlign.ToString());
        w.WriteEndElement(); // Style
    }

    // Crystal's border style codes, mapped to RDL's BorderStyleEnum names. Only "single"
    // is corpus-verified; 2-4 follow Crystal's line-style list order.
    /// <summary>
    /// Crystal's point size converted to the em size RDL means by FontSize.
    ///
    /// The two are different measurements of the same font. Crystal hands the size to GDI as
    /// a *positive* lfHeight, which GDI reads as the character cell height - ascent plus
    /// descent - and it then picks whatever em size makes the cell that tall. RDL's FontSize
    /// is the em size directly. So a Crystal "10pt Arial" is an em of
    /// 10 x 2048/(1854+434) = 8.95pt, and emitting 10 renders every glyph about 11% too wide.
    ///
    /// That 11% had been recorded in this repo as an unfixable difference between the two
    /// renderers, on the grounds that ours matches Arial's published metrics. Ours does; it
    /// was measuring the wrong thing. Crystal's own PDF export gives the answer directly - it
    /// writes "8.95 Tf" for a 10pt Arial object, "14.3" for 16pt and "29.55" for 33pt, all of
    /// them the nominal size times 0.8951 - and the rendered glyph widths agree, ours coming
    /// out 1.10-1.13x the reference's across four independent measurements.
    ///
    /// The ratio is the font's own, upem/(usWinAscent + usWinDescent), read from the font
    /// files themselves - specifically OS/2's usWinAscent and usWinDescent, which are what
    /// GDI's tmHeight is built from. For every family here but one those match the hhea
    /// ascender and descender; Calibri is the exception, where hhea would give 1.0 and the
    /// OS/2 pair gives 0.8192. Verdana's 0.8228 predicts the 6.6 and 8.25 that Crystal writes for
    /// its 8pt and 10pt objects, which is the second family this was checked against. Weight
    /// does not enter into it: Arial and Arial Bold carry identical metrics.
    ///
    /// The ratio is not the whole answer. GDI hands back a font of a whole number of device
    /// units, and Crystal asks at one twip to the unit, so the em is a whole number of twips
    /// - every size its PDF export writes is a multiple of 0.05pt. Below about 15pt GDI
    /// also sizes from the font's own per-size metrics, which can move the em several twips
    /// off the ratio and differ by weight and slant: Arial Bold 11pt is 9.65 in Crystal's
    /// PDF where the ratio says 9.85, Verdana Bold 12pt 9.95 where it says 9.87. GdiEmSizes
    /// holds those corrections. With them, the em here is GDI's own, twip for twip.
    ///
    /// A family that is not listed is emitted unchanged. Its true ratio is its own font's and
    /// guessing one would mis-size text silently; leaving it alone keeps the behaviour this
    /// converter has always had. The list covers every family in the public corpus and all
    /// but a few hundred objects of the private one.
    /// </summary>
    internal static double EmPointsFor(string? family, double crystalPoints, bool bold = false, bool italic = false)
    {
        if (family is null || !WinMetrics.TryGetValue(family, out var m))
            return crystalPoints;
        int cellTwips = (int)Math.Round(crystalPoints * 20, MidpointRounding.AwayFromZero);
        int emTwips = (int)Math.Round(cellTwips * CellHeightRatio(m), MidpointRounding.AwayFromZero)
            + GdiEmSizes.CorrectionTwips(family, bold, italic, cellTwips);
        return emTwips / 20.0;
    }

    // upem / (usWinAscent + usWinDescent): the em as a fraction of the cell. Every family
    // here has a 2048-unit em but Gabriola, whose 4096-unit metrics are held halved.
    private static double CellHeightRatio((int WinAscent, int WinDescent) m) =>
        2048.0 / (m.WinAscent + m.WinDescent);

    // OS/2 usWinAscent and usWinDescent, read from the font files themselves.
    private static readonly Dictionary<string, (int WinAscent, int WinDescent)> WinMetrics =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Arial"] = (1854, 434),            // em 0.89510 of the cell
            ["Arial Black"] = (2254, 634),      // 0.70914
            ["Verdana"] = (2059, 430),          // 0.82282
            ["Times New Roman"] = (1825, 443),  // 0.90300
            ["Courier New"] = (1705, 615),      // 0.88276
            ["Tahoma"] = (2049, 423),           // 0.82848
            ["Calibri"] = (1950, 550),          // 0.81920
            ["Impact"] = (2066, 432),           // 0.81986
            ["Cambria"] = (1946, 455),          // 0.85298
            ["Malgun Gothic"] = (2229, 495),    // 0.75184
            ["Gabriola"] = (2440, 1330),        // 0.54324
        };

    // The hhea ascender and descender, where they are not usWinAscent and usWinDescent: the
    // engine sets a line's letters by them. Calibri's ascent is three quarters of its em, and
    // Gabriola's two thirds of it against a usWinAscent of more than an em.
    private static readonly Dictionary<string, (int Ascender, int Descender)> HheaMetrics =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Calibri"] = (1536, 512),
            ["Gabriola"] = (1400, 648),
        };

    /// <summary>
    /// How much lower Crystal puts an object's first baseline below its top than this engine
    /// does, in twips; negative where Crystal's is higher. Zero for a family whose metrics are
    /// not held.
    ///
    /// This engine draws the first baseline the font's ascent below the top of the box, past
    /// its top padding: the hhea ascender of the font file at the em this converter emits (see
    /// EmPointsFor). Crystal draws it at the font's ascent as GDI gives it for the font asked
    /// for by its point size as the em (lfHeight -size), on the device the object is laid out
    /// on (see FirstBaselineTwips), although the glyphs themselves are drawn at the cell-derived
    /// em. The drop is the difference: the ascent of a font about a tenth larger, in whole
    /// pixels of a device. A 10pt Arial field sits 0.85pt lower in Crystal than in ours, a
    /// Calibri one, whose hhea ascender is three quarters of its em where GDI's ascent is
    /// nearly all of it, 3.35pt lower.
    /// </summary>
    private int BaselineDropTwips(ObjectFormat? fmt)
    {
        if (fmt?.FontName is not string family || fmt.FontSize is not double points || points <= 0)
            return 0;
        // A text in more than one font is drawn here all in the format's, the last run's; its
        // lines are placed for the font most of it is in, so that most of them land where
        // Crystal's do. A notice's long first paragraph in Arial 10 under a last sentence in
        // Calibri 11 had every line 1.5pt low.
        var main = fmt.MainRun;
        if (FirstBaselineTwips(main?.FontName ?? family, main?.FontSize ?? points, main?.Bold ?? fmt.Bold,
                main?.Italic ?? fmt.Italic, fmt.IsTextObject, _measureDpi) is not int crystal)
            return 0;
        // Against the em actually emitted, which is GDI's rather than the bare ratio's.
        double em = EmPointsFor(family, points, fmt.Bold, fmt.Italic) * 20;
        int ours = (int)Math.Round(em * HheaAscender(family) / 2048.0, MidpointRounding.AwayFromZero);
        return crystal - ours;
    }

    // The writing mode of text turned on its side: up the page for 90 degrees, down it for 270.
    // Null for upright text, and for a family whose metrics are not held.
    private string? WritingModeOf(ObjectFormat? fmt) =>
        fmt is { FontName: string family, FontSize: double size, TextRotation: 90 or 270, InterpretsHtml: false }
        && FirstBaselineTwips(family, size, fmt.Bold, fmt.Italic, fmt.IsTextObject, _measureDpi) is not null
            ? fmt.TextRotation == 90 ? "tb-lr" : "tb-rl" : null;

    // The hhea ascender, in a 2048-unit em, that the engine places a first baseline by: the
    // usWinAscent of every family here but those in HheaMetrics.
    private static int HheaAscender(string family) =>
        HheaMetrics.TryGetValue(family, out var h) ? h.Ascender
        : WinMetrics.TryGetValue(family, out var m) ? m.WinAscent : 2048;

    // How many lines of the given pitch Crystal prints in a box of the given height that may
    // not grow, both in twips: the first, and each after it that starts no lower than the
    // height at a fifth more than the pitch or ends within it. Two lines of 12pt need 14.4pt,
    // four 43.2pt, and seven 84pt, measured through the runtime on text objects of Arial and
    // Tahoma from 8 to 16 points, set for a printer and for none.
    internal static int CrystalLinesIn(int heightTwips, double pitchTwips)
    {
        int n = 1;
        while (n < 10000 && heightTwips + 1e-6 >= Math.Min(1.2 * n * pitchTwips, (n + 1) * pitchTwips))
            n++;
        return n;
    }

    // The height the engine gives a line's letters, its hhea ascent and descent, at the em
    // this converter emits, in twips: usWinAscent and usWinDescent but for the families in
    // HheaMetrics. A family not held is taken at Arial's.
    private static double EngineLineTwips(ObjectFormat fmt, double points)
    {
        string family = fmt.FontName ?? "";
        int units = HheaMetrics.TryGetValue(family, out var h) ? h.Ascender + h.Descender
            : WinMetrics.TryGetValue(family, out var m) ? m.WinAscent + m.WinDescent : 1854 + 434;
        return EmPointsFor(fmt.FontName, points, fmt.Bold, fmt.Italic) * 20 * units / 2048.0;
    }

    // A size in points as it is written, to three places, which is the size the engine reads.
    internal static double WrittenPoints(double points) => Math.Round(points, 3);

    /// <summary>
    /// The depth of an object's first baseline below its top in Crystal, in twips, or null for
    /// a family whose metrics are not held.
    ///
    /// It is GDI's ascent for the font at its point size, in whole units of the device the
    /// object is laid out on. A field is laid out in twips, whatever the report is set for, so
    /// its baseline is the ascent at twenty pixels to the point: Arial 10's 179 twips, bound
    /// or not. A text object is laid out on the device, at <paramref name="deviceDpi"/> - the
    /// printer's 600 dpi in a report set for one, or the 300 or 1200 its printer settings ask
    /// for, and the screen's 96 in a report set for none - so its baseline is the ascent
    /// at that resolution, a whole number of the device's pixels: Arial 10's 74 printer pixels
    /// (178 twips) or 13 screen pixels (195 twips). Every first baseline measured through the
    /// runtime, text objects and fields in Arial, Times New Roman, Tahoma, Verdana, Courier New,
    /// Calibri and Cambria at 5 to 24 points, Regular and Bold and the Italics of the families
    /// that have them, bound and unbound, is that to the twip. A field whose value runs to a
    /// second line, or that interprets HTML, is laid out on the device, as a text object is;
    /// WriteObjectStyle chooses which.
    /// </summary>
    internal static int? FirstBaselineTwips(string family, double points, bool bold, bool italic,
        bool textObject, int deviceDpi)
    {
        int dpi = textObject ? deviceDpi : 1440;
        int ppem = (int)Math.Round(points * dpi / 72, MidpointRounding.AwayFromZero);
        if (PrinterLinePitches.AscentPixels(family, ppem, bold, italic) is not int ascent)
            return null;
        return (int)Math.Round(ascent * 1440.0 / dpi, MidpointRounding.AwayFromZero);
    }

    // Crystal's codes for a double line and a dashed one.
    private const byte DoubleLine = 2;
    private const byte DashedLine = 3;

    // An object's border widths: the width of its line, and for a double edge that of its two
    // lines and the gap between them (see BorderFrame). topStyle and bottomStyle are the edge's
    // style where a formula decides it record by record.
    private static void WriteBorderWidth(XmlWriter w, ObjectFormat fmt, string? topStyle = null, string? bottomStyle = null)
    {
        double line = (fmt.BorderWidthTwips > 0 ? fmt.BorderWidthTwips : 20) / 20.0;
        string one = $"{line:0.##}pt", two = $"{3 * line:0.##}pt";
        void Edge(string name, byte code, string? style = null)
        {
            if (style is ['=', .. var e])
                w.WriteElementString(name, RdlNs, $"=IIf(({e}) = \"Double\", \"{two}\", \"{one}\")");
            else if (code == DoubleLine)
                w.WriteElementString(name, RdlNs, two);
        }
        w.WriteStartElement("BorderWidth", RdlNs);
        w.WriteElementString("Default", RdlNs, one);
        Edge("Left", fmt.BorderLeft);
        Edge("Right", fmt.BorderRight);
        Edge("Top", fmt.BorderTop, topStyle);
        Edge("Bottom", fmt.BorderBottom, bottomStyle);
        w.WriteEndElement();
    }

    private static string RdlBorderStyle(byte code) => code switch
    {
        DoubleLine => "Double",
        DashedLine => "Dashed",
        4 => "Dotted",
        _ => "Solid",
    };

    // RDL's TextAlign has no justify, so the one Crystal alignment without a schema
    // equivalent is spelled the way the target engine spells it.
    private static string RdlTextAlign(HorizontalAlignment align) =>
        align == HorizontalAlignment.Justify ? "Justified" : align.ToString();

    // Offset of a drop shadow from the frame that casts it - the frame, not the object's
    // bounds, since the frame sits outside them (see BorderOutsetTwips). Measured off the real
    // engine's render of SalesByCustomer-Grouped's report header at 300dpi: the frame's line
    // runs x 50-2428, y 61-382, its centreline being the bounds grown by 30 twips; the shadow
    // fills x 65-2439, y 76-393, which is that centreline rectangle moved 12.8px right and
    // down. 12.8px at 300dpi is 62 twips. It had been measured from the bounds as 72, before
    // the frame was known not to sit on them.
    private const int DropShadowOffsetTwips = 62;
    private const int DropShadowFrameTwips = BorderOutsetTwips - 10;

    /// <summary>
    /// Crystal's drop shadow as the two strips that are visible: one below the object,
    /// shifted right, and one to its right, shifted down. Filled black, emitted before the
    /// object so it cannot paint over it.
    ///
    /// Two strips rather than one offset rectangle on purpose. A shadowed object normally
    /// sets no background of its own (every border record on the report this was measured
    /// from carries bg=FFFFFFFF), so a single rectangle behind a transparent box would show
    /// through the interior and fill it black instead of edging it.
    /// </summary>
    private void WriteDropShadow(XmlWriter w, ObjectBounds bounds, string? hiddenExpr, int leftOffsetTwips,
        int topOffsetTwips)
    {
        const int d = DropShadowOffsetTwips;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        // Cast from the frame's centreline rectangle. The one shadowed object measured is
        // framed on all four sides, so this does not decide what an unframed shadow does.
        const int f = DropShadowFrameTwips;
        var b = new ObjectBounds(Math.Max(0, bounds.Left - f), Math.Max(0, bounds.Top - f),
            bounds.Width + 2 * f, bounds.Height + 2 * f);

        WriteShadowStrip(w, new ObjectBounds(b.Left + d, b.Top + b.Height, b.Width, d),
            hiddenExpr, leftOffsetTwips, topOffsetTwips);
        WriteShadowStrip(w, new ObjectBounds(b.Left + b.Width, b.Top + d, d, b.Height),
            hiddenExpr, leftOffsetTwips, topOffsetTwips);
    }

    // A box's shadow is the box moved 60 twips right and down, in the colour of its line: a
    // blue-framed title panel casts a blue shadow. A box is drawn inside its bounds
    // (WriteShape), so the shadow starts at them. A piece of a box drawn across sections
    // casts the part beside it, and the last piece the part below.
    private const int BoxShadowOffsetTwips = 60;

    private void WriteBoxShadow(XmlWriter w, ObjectFormat fmt, ObjectBounds b, string? hiddenExpr,
        int leftOffsetTwips, int topOffsetTwips, bool openTop = false, bool openBottom = false)
    {
        const int d = BoxShadowOffsetTwips;
        if (b.Width <= 0 || b.Height <= 0) return;

        string color = fmt.BorderColor ?? "#000000";
        string? zIndex = _boxesBeneath ? BoxZIndex : null;
        int top = openTop ? b.Top : b.Top + d;
        int bottom = b.Top + b.Height;
        if (bottom > top)
            WriteShadowStrip(w, new ObjectBounds(b.Left + b.Width, top, d, bottom - top),
                hiddenExpr, leftOffsetTwips, topOffsetTwips, color, zIndex);
        if (!openBottom)
            WriteShadowStrip(w, new ObjectBounds(b.Left + d, bottom, b.Width, d),
                hiddenExpr, leftOffsetTwips, topOffsetTwips, color, zIndex);
    }

    private void WriteShadowStrip(XmlWriter w, ObjectBounds b, string? hiddenExpr, int leftOffsetTwips,
        int topOffsetTwips = 0, string color = "#000000", string? zIndex = null)
    {
        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", $"shadow_{++_textboxCounter}");
        WriteObjectPosition(w, b, leftOffsetTwips, topOffsetTwips, zIndex);
        WriteItemVisibility(w, hiddenExpr);
        w.WriteStartElement("Style", RdlNs);
        w.WriteElementString("BackgroundColor", RdlNs, color);
        w.WriteEndElement(); // Style
        w.WriteEndElement(); // Rectangle
    }

    // topOffsetTwips is where the section starts within its container: object bounds are
    // relative to their own section, so a section below another in the same container is
    // written that much lower.
    // The group level whose table group the free-form objects being written sit in, for a
    // percentage's scope (PercentageScope); null outside one. A group section lifted to the
    // Body (liftedToBody) is in no table group, so has none.
    private int? _freeFormGroupLevel;

    private void WriteFreeFormObjects(XmlWriter w, Section section, ReportDefinition? report = null,
        int leftOffsetTwips = 0, int topOffsetTwips = 0, bool liftedToBody = false)
    {
        int? outer = _freeFormGroupLevel;
        _freeFormGroupLevel = !liftedToBody && section.Type is SectionType.GroupHeader or SectionType.GroupFooter
            ? section.GroupLevel
            : null;
        try
        {
            WriteFreeFormObjectsCore(w, section, report, leftOffsetTwips, topOffsetTwips);
        }
        finally
        {
            _freeFormGroupLevel = outer;
        }
    }

    private void WriteFreeFormObjectsCore(XmlWriter w, Section section, ReportDefinition? report,
        int leftOffsetTwips, int topOffsetTwips)
    {
        // Free-form containers (PageHeader/PageFooter, Body items) have no row to
        // hide, so section-level suppression lands on each emitted item instead.
        string? hiddenExpr = TranspileSuppressFormula(section.SuppressFormula, report)
                             ?? (section.Suppress ? "true" : null);

        var knownFields = report is not null
            ? BuildKnownFieldsMap(report)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var parameterMap = report is not null
            ? BuildParameterMap(report)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Build "Group #N Name" → Fields!GroupField.Value lookup from report groups
        var groupNameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (report is not null)
        {
            for (int gi = 0; gi < report.Groups.Count; gi++)
                groupNameMap[$"Group #{gi + 1} Name"] = GroupNameExpression(report.Groups[gi]);
        }

        // Objects used to be flowed left-to-right here, because the format appeared to
        // carry no position: the size record's two spare slots read zero for every object
        // in every file. They are zero because position is not in that record - it is in
        // the tag-190 that follows the object wrapper, which the parser now reads. Nothing
        // needs synthesizing, and a section whose objects genuinely share a left edge is
        // a vertical stack rather than a row to be spread out.
        //
        // A section still has to be tall enough for what it holds. Crystal stores the
        // designed band height, which is usually enough, but an object placed against the
        // bottom edge can round past it once heights are converted; growing the band is
        // harmless where it is unnecessary and keeps the last row visible where it is not.
        //
        // A growing object's room still ends at the band's designed bottom (see GrowingRoom):
        // a purchase order's column rules, drawn from its header down into a later section,
        // took the band 54pt past its row, and the addresses given room to there made every
        // row that tall.
        _designedHeights.TryAdd(section, section.HeightTwips);
        foreach (var obj in section.Objects)
        {
            if (obj is ShapeObject inPieces && _shapesInPieces.Contains(inPieces))
                continue;
            int bottom = obj.Bounds.Top + obj.Bounds.Height;
            if (bottom > section.HeightTwips)
                section.HeightTwips = bottom;
        }

        int holders = 0;
        if (_shapePieces.TryGetValue(section, out var pieces))
        {
            bool grows = section.Objects.Any(o => o.SuppressOverride != true
                && (o.Format?.CanGrow == true || o is SubreportObject { Report: not null }))
                // A holder's edges are drawn before what it holds: under a panel's fill.
                && !section.Objects.Any(o => o is BoxObject { Format.BackColor: not null } && o.SuppressOverride != true);
            // Those that may hold the band's objects come last, lines before boxes and a box
            // before one further right, so that what each is written into starts left of it.
            foreach (var (shape, bounds, openTop, openBottom) in !grows ? pieces
                : pieces.OrderBy(p => !(p.OpenTop && p.OpenBottom) ? 0 : p.Shape is BoxObject ? 2 : 1).ThenBy(p => p.Bounds.Left).ToList())
            {
                string? pieceHidden = shape.SuppressOverride is { } suppressed ? (suppressed ? "true" : "false") : hiddenExpr;
                // A piece that runs through a band that grows holds what the band holds, so that
                // it grows with it: the engine grows a Rectangle to its contents.
                if (grows && openTop && openBottom && shape.SuppressOverride is null
                    && WriteShapeHolderStart(w, shape, bounds, section, pieceHidden, ref leftOffsetTwips, ref topOffsetTwips, ref holders))
                    continue;
                if (shape is BoxObject && shape.Format?.DropShadow == true)
                    WriteBoxShadow(w, shape.Format, bounds, pieceHidden, leftOffsetTwips, topOffsetTwips, openTop, openBottom);
                WriteShape(w, shape, bounds, pieceHidden, leftOffsetTwips, topOffsetTwips, openTop, openBottom);
            }
        }

        var picturesBeneath = PicturesBeneath(section);

        foreach (var obj in section.Objects.SelectMany(TurnedLines).SelectMany(LinesByFont).Select(WithTabbedLines))
        {
            if (obj is ShapeObject inPieces && _shapesInPieces.Contains(inPieces))
                continue;

            // A suppressed object keeps its space, as in Crystal. Written hidden alone, the
            // engine closed up the space it took and moved what was below it up: a ledger's
            // suppressed title put the whole page 0.3in too high. An empty box of its size,
            // which prints nothing, holds the space.
            //
            // One suppressed whatever the data is not written at all, which moves nothing
            // either, as every position is the band's own, and leaves the band holding only
            // what prints. It is kept as a box where the band would otherwise hold nothing,
            // as an empty band is fatal to the engine.
            if (obj.SuppressOverride == true && section.Objects.Any(o => o.SuppressOverride != true))
                continue;
            if (obj.SuppressOverride == true
                || (obj.SuppressOverride is null && ObjectSuppressExpression(obj, report) is not null)
                || SuppressedIfDuplicated(obj, section))
            {
                // The engine places each item below the lowest of those that end above it,
                // taking them in order of top and then left, and a hidden item marks a place
                // that leaves out where its container starts. An object of no height, a line or
                // an empty picture, ends where its box starts, so in that order the box could
                // come second and be placed below the hidden object, and everything below the
                // box with it: a statement's whole page printed a band's offset too high when
                // an unrelated object was left out. Started a twip higher, the box comes first
                // and still ends where the object does.
                var spacer = obj.Bounds.Height == 0
                    ? obj.Bounds with { Top = obj.Bounds.Top - 1, Height = 1 }
                    : obj.Bounds;
                w.WriteStartElement("Textbox", RdlNs);
                w.WriteAttributeString("Name", $"Textbox_{++_textboxCounter}");
                WriteObjectPosition(w, spacer, leftOffsetTwips, topOffsetTwips);
                w.WriteElementString("Value", RdlNs, "");
                w.WriteEndElement(); // Textbox
            }

            // A per-object suppress override (Crystal's ReportObjects[x].ObjectFormat.EnableSuppress)
            // wins over whatever the section itself would otherwise apply.
            string? itemHidden = obj.SuppressOverride switch
            {
                true => "true",
                false => "false",
                null => EitherHidden(hiddenExpr, ObjectSuppressExpression(obj, report))
            };

            // Crystal's drop shadow, which RDL has no property for. Emitted as the two
            // strips that are actually visible rather than one offset rectangle behind the
            // object: the object's own background is usually unset, so a rectangle behind a
            // transparent box would show through its interior and paint the whole thing
            // black. See WriteDropShadow.
            if (obj.Format?.DropShadow == true)
            {
                if (obj is BoxObject)
                    WriteBoxShadow(w, obj.Format, obj.Bounds, itemHidden, leftOffsetTwips, topOffsetTwips);
                else
                    WriteDropShadow(w, obj.Bounds, itemHidden, leftOffsetTwips, topOffsetTwips);
            }

            switch (obj)
            {
                case TextObject text:
                {
                    string textName = SanitizeName(text.Name.Length > 0 ? text.Name : $"text_{++_textboxCounter}");
                    var textRoom = GrowingRoom(section, text);
                    bool textGrows = GrowsPastLineLimit(text, ref textRoom);
                    var (textFrame, textPadding) = BorderFrame(text.Format, textRoom);
                    string? textHidden = SuppressedIfDuplicated(text, section)
                        ? EitherHidden(itemHidden, TextDuplicateHiddenExpression(report))
                        : itemHidden;
                    bool textHeld = WriteGrowthHolderStart(w, section, text, textFrame, textGrows, textName, textHidden, leftOffsetTwips, topOffsetTwips);
                    w.WriteStartElement("Textbox", RdlNs);
                    w.WriteAttributeString("Name", textName);
                    if (textHeld)
                        WriteObjectPosition(w, textFrame with { Left = 0, Top = 0 });
                    else
                    {
                        WriteObjectPosition(w, textFrame, leftOffsetTwips, topOffsetTwips);
                        WriteItemVisibility(w, textHidden);
                    }
                    // Runs in bold, italic or underline are written as html (see RunsAsHtml).
                    // Text turned on its side is one line along the box's height, and only one font.
                    bool turned = WritingModeOf(text.Format) is not null;
                    bool oneLine = PrintsOnOneLine(text, report);
                    string? runsHtml = turned || oneLine && !RunsFitOnOneLine(text) ? null
                        : RunsAsHtml(text, justified: !oneLine && JustifiesValues(text, textRoom.Width, report));
                    // Its lines as Crystal breaks them, where its widths are known (LinesOf).
                    bool ended = _linesEnded.Contains(text);
                    var lines = !ended && !oneLine && (runsHtml is not null || !turned && BreaksIntoLines(text, report))
                        ? LinesOf(text, textRoom.Width, runsHtml is not null) : null;
                    // As html the engine breaks them, by the widths of each run's own font: it
                    // has the fields' values.
                    var htmlBreaks = runsHtml is null || oneLine || ended ? null : HtmlLineBreaksOf(text, textRoom.Width);
                    if (htmlBreaks is not null || lines is { Joined.Count: > 0 } or { Broken.Count: > 0 })
                        runsHtml = runsHtml is null ? null : RunsAsHtml(text, htmlBreaks is null ? lines : null, htmlBreaks, justified: true);
                    var htmlFormat = runsHtml is null ? text.Format : HtmlBaseFormat(text);
                    string textValue = ResolveTextWithFieldRefs(runsHtml ?? (turned ? text.Text : WithLineEnds(PrintedText(text), lines)), knownFields, groupNameMap, report?.ReportComments ?? string.Empty, report?.ReportTitle ?? string.Empty, parameterMap,
                        EmbeddedFormats(text, report), runsHtml is null ? null : HtmlValue, text.TypedBraces);
                    w.WriteElementString("Value", RdlNs, textValue);
                    w.WriteElementString("CanGrow", RdlNs, textGrows && !_detailCellsFixed ? "true" : "false");
                    var (textBreak, textWrapInset) = JustifiedLineBreak(text.Format,
                        !ended && !oneLine && (!turned && BreaksIntoLines(text, report) || runsHtml is not null)
                            ? LineBreakInset(runsHtml is null ? text.Format : RunsFormat(text), textRoom.Width, crystalRoom: lines?.RoomTwips)
                            : default);
                    // Paragraphs aligned apart are each aligned against the object's own edges,
                    // where padding on the side away from one alignment would move the others:
                    // the room the lines break short by goes to the engine as WrapInset instead.
                    if (runsHtml is not null && AlignsParagraphsApart(text) && textBreak.Left + textBreak.Right > 0)
                    {
                        textWrapInset += textBreak.Left + textBreak.Right;
                        textBreak = default;
                    }
                    WriteTextboxCustom(w, oneLine && runsHtml is null, HoldsTab(textValue) || text.Text.Contains('\t'), textWrapInset, htmlBreaks);
                    var fontChanges = runsHtml is null ? null : FontChangesOf(text, htmlFormat!);
                    WriteObjectStyle(w, runsHtml is null ? text.Format
                            : htmlFormat! with { Bold = false, Italic = false, Underline = false, InterpretsHtml = true },
                        ResolveTextWithFieldRefs(text.Text, knownFields, groupNameMap,
                            report?.ReportComments ?? string.Empty,
                            report?.ReportTitle ?? string.Empty, parameterMap, typed: text.TypedBraces),
                        inset: textPadding + textBreak,
                        boxHeightTwips: textRoom.Height,
                        tallestRunPitch: runsHtml is null ? null
                            : text.Runs.Select(r => TallerStyledPitch(r, htmlFormat!)).Max(),
                        fontChanges: fontChanges, ownBox: true,
                        lineCount: LineCountOf(text), emptyLinesAfter: text.EmptyLinesAfter,
                        drawnHeightTwips: text.Bounds.Height, oneLineRuns: oneLine && runsHtml is not null);
                    w.WriteEndElement();
                    WriteGrowthHolderEnd(w, textHeld);
                    break;
                }

                case FieldObject field:
                {
                    string fieldName = SanitizeName(field.Name.Length > 0 ? field.Name : $"field_{++_textboxCounter}");
                    // On one line, a field does not grow either (see PrintsOnOneLine).
                    bool fieldOneLine = PrintsOnOneLine(field, report);
                    var fieldFormat = fieldOneLine ? field.Format with { CanGrow = false } : field.Format;
                    var fieldRoom = fieldOneLine ? field.Bounds : GrowingRoom(section, field);
                    bool fieldGrows = !fieldOneLine && GrowsPastLineLimit(field, ref fieldRoom);
                    var (fieldFrame, fieldPadding) = BorderFrame(field.Format, fieldRoom);
                    string fieldValue = HtmlParagraphsAsCrystal(PlacedFieldValue(field, report, knownFields, groupNameMap, parameterMap), field.Format,
                        IsStringField(field, report));
                    string? fieldHidden = SuppressedIfDuplicated(field, section)
                        ? EitherHidden(itemHidden, DuplicateHiddenExpression(fieldValue, report))
                        : itemHidden;
                    bool fieldHeld = WriteGrowthHolderStart(w, section, field, fieldFrame, fieldGrows, fieldName, fieldHidden, leftOffsetTwips, topOffsetTwips);
                    w.WriteStartElement("Textbox", RdlNs);
                    w.WriteAttributeString("Name", fieldName);
                    if (fieldHeld)
                        WriteObjectPosition(w, fieldFrame with { Left = 0, Top = 0 });
                    else
                    {
                        WriteObjectPosition(w, fieldFrame, leftOffsetTwips, topOffsetTwips);
                        WriteItemVisibility(w, fieldHidden);
                    }
                    w.WriteElementString("Value", RdlNs, fieldValue);
                    w.WriteElementString("CanGrow", RdlNs, fieldGrows && !_detailCellsFixed ? "true" : "false");
                    var (fieldBreak, fieldWrapInset) = JustifiedLineBreak(field.Format,
                        BreaksIntoLines(field, report) ? LineBreakInset(field.Format, fieldRoom.Width) : default);
                    WriteTextboxCustom(w, fieldOneLine,
                        HoldsTab(fieldValue) || WritesTab(NormalizeFieldName(field.FieldName), report), fieldWrapInset,
                        fieldBreak.LineBreaks);
                    fieldPadding += fieldBreak;
                    WriteObjectStyle(w, fieldFormat, fieldValue, inset: fieldPadding, boxHeightTwips: fieldRoom.Height,
                        onlyWithValue: true, section: section, ownBox: true, drawnHeightTwips: field.Bounds.Height);
                    w.WriteEndElement();
                    WriteGrowthHolderEnd(w, fieldHeld);
                    break;
                }

                case CrossTabObject crossTab:
                    WriteMatrix(w, crossTab, itemHidden, leftOffsetTwips, topOffsetTwips);
                    break;

                case ChartObject chart:
                    WriteChart(w, chart, itemHidden, report, leftOffsetTwips, topOffsetTwips);
                    break;

                case ShapeObject shape:
                    WriteShape(w, shape, shape.Bounds, itemHidden, leftOffsetTwips, topOffsetTwips,
                        beneath: UnderAPicture(shape, section));
                    break;

                // An on-demand subreport prints its caption, the value of its caption formula or
                // else its report's name, and none of its own content: Crystal runs it only
                // when a viewer clicks the caption. Run in place, a trial balance's per-account
                // detail made every account's row a dozen lines tall.
                case SubreportObject { OnDemand: true } onDemand:
                {
                    var captionBox = OnDemandCaptionBounds(onDemand);
                    w.WriteStartElement("Rectangle", RdlNs);
                    w.WriteAttributeString("Name", SanitizeName(onDemand.Name.Length > 0 ? onDemand.Name : $"subreport_{++_textboxCounter}") + "_Frame");
                    WriteObjectPosition(w, captionBox, leftOffsetTwips, topOffsetTwips);
                    WriteItemVisibility(w, itemHidden);
                    WriteFrameStyle(w, onDemand.Format);
                    w.WriteStartElement("ReportItems", RdlNs);
                    w.WriteStartElement("Textbox", RdlNs);
                    w.WriteAttributeString("Name", $"Textbox_{++_textboxCounter}");
                    w.WriteElementString("Top", RdlNs, TwipsToRdl(0));
                    w.WriteElementString("Left", RdlNs, TwipsToRdl(0));
                    w.WriteElementString("Width", RdlNs, TwipsToRdl(onDemand.Bounds.Width));
                    w.WriteElementString("Height", RdlNs, TwipsToRdl(captionBox.Height));
                    string caption = OnDemandCaption(onDemand, report, knownFields, parameterMap, groupNameMap);
                    w.WriteElementString("Value", RdlNs, caption);
                    w.WriteElementString("CanGrow", RdlNs, "false");
                    WriteObjectStyle(w, OnDemandCaptionFormat(onDemand.Format) with
                    {
                        BorderLeft = 0, BorderRight = 0, BorderTop = 0, BorderBottom = 0, BackColor = null, DropShadow = false,
                    }, caption, boxHeightTwips: captionBox.Height);
                    w.WriteEndElement(); // Textbox
                    w.WriteEndElement(); // ReportItems
                    w.WriteEndElement(); // Rectangle
                    break;
                }

                case SubreportObject sub when sub.Report is not null:
                {
                    // In a Rectangle of its own, placed where the object is, with the subreport at
                    // the Rectangle's top left corner. The Rectangle draws the subreport object's
                    // border, the frame Crystal draws around it. (Before Reporting 27 the engine
                    // dropped the gap above a subreport and ignored its container's Left, so the
                    // subreport repeated the Rectangle's Left. The engine now honours both, and a
                    // repeated Left would put the subreport there twice over.)
                    //
                    // A subreport grows to hold what it prints, and like any growing object it moves
                    // nothing else in its section: a bill's usage graph, run as a subreport, prints
                    // beside the charges listed below its top, and a second subreport placed under
                    // a first prints over the first's rows once they reach it, as the Crystal
                    // runtime prints them. So the frame is held as a framed growing object is
                    // (WriteGrowthHolderStart).
                    //
                    // Crystal's border is outside the object's bounds, as a field's is (see
                    // BorderFrame), and what the subreport prints stays where it was. RDL has
                    // no place left of the container's edge, which the offset makes 0 here.
                    string subName = SanitizeName(sub.Name.Length > 0 ? sub.Name : $"subreport_{++_textboxCounter}");
                    var (subFrame, subInset) = BorderFrame(sub.Format, sub.Bounds with { Left = sub.Bounds.Left - leftOffsetTwips });
                    subFrame = subFrame with { Left = subFrame.Left + leftOffsetTwips };
                    bool subHeld = WriteGrowthHolderStart(w, section, sub, subFrame, true, subName, itemHidden, leftOffsetTwips, topOffsetTwips);
                    w.WriteStartElement("Rectangle", RdlNs);
                    w.WriteAttributeString("Name", subName + "_Frame");
                    if (subHeld)
                        WriteObjectPosition(w, subFrame with { Left = 0, Top = 0 });
                    else
                    {
                        WriteObjectPosition(w, subFrame, leftOffsetTwips, topOffsetTwips);
                        WriteItemVisibility(w, itemHidden);
                    }
                    WriteFrameStyle(w, sub.Format);
                    w.WriteStartElement("ReportItems", RdlNs);
                    w.WriteStartElement("Subreport", RdlNs);
                    w.WriteAttributeString("Name", subName);
                    w.WriteElementString("Top", RdlNs, TwipsToRdl(subInset.Top));
                    w.WriteElementString("Left", RdlNs, TwipsToRdl(subInset.Left));
                    w.WriteElementString("Width", RdlNs, TwipsToRdl(sub.Bounds.Width));
                    w.WriteElementString("Height", RdlNs, TwipsToRdl(sub.Bounds.Height));
                    // Companion .rdl written by the batch caller under this name
                    w.WriteElementString("ReportName", RdlNs, SubreportRdlName(_subreportNamePrefix, sub.SubreportName));
                    if (report is not null)
                        WriteSubreportParameters(w, sub, report);
                    // A page footer has its room at the foot of the page and no more: Crystal
                    // prints as much of a subreport there as the footer holds and drops the rest,
                    // a receipt's totals after more lines than the footer takes. Written in the
                    // body, the subreport would carry its rows on to a page of their own.
                    if (section.Type == SectionType.PageFooter)
                    {
                        w.WriteStartElement("Custom", RdlNs);
                        w.WriteElementString("FirstPageOnly", RdlNs, "true");
                        w.WriteEndElement();
                    }
                    w.WriteEndElement(); // Subreport
                    w.WriteEndElement(); // ReportItems
                    w.WriteEndElement(); // Rectangle
                    if (subHeld)
                        WriteSubreportRoomBelowFrame(w, sub.Format, subFrame);
                    WriteGrowthHolderEnd(w, subHeld);
                    break;
                }

                case ImageObject image:
                    // Unresolved embedded images (missing storage / unknown format) are skipped
                    if (image.Source == ImageSourceKind.Embedded && image.ImageData is null)
                        break;
                    w.WriteStartElement("Image", RdlNs);
                    w.WriteAttributeString("Name", SanitizeName(image.Name.Length > 0 ? image.Name : $"image_{++_textboxCounter}"));
                    WriteObjectPosition(w, image.Bounds, leftOffsetTwips, topOffsetTwips,
                        picturesBeneath.Contains(image) ? PictureBeneathZIndex : null);
                    WriteItemVisibility(w, itemHidden);
                    WriteImageSourceElements(w, image);
                    w.WriteEndElement();
                    break;
            }
        }

        for (; holders > 0; holders--)
        {
            w.WriteEndElement(); // ReportItems
            w.WriteEndElement(); // Rectangle
        }
    }

    // Crystal draws a section's objects in the order they are listed in it, boxes first (see
    // BoxZIndex), so an object listed after a picture prints over it. The engine draws them by
    // their top and then their left: a watermark listed first but placed lower than a letterhead
    // band and a logo it crosses was drawn over them, and its white ground hid the band's last
    // lines and the logo. A picture listed before an object it overlaps that the engine would
    // draw first is written at a ZIndex below that object and above the boxes. Not where a
    // section has a background colour, which the engine draws as an item at the ordinary
    // ZIndex and would then cover the picture, nor in a section drawn beneath the others.
    private const string PictureBeneathZIndex = "-1";

    private HashSet<ReportObject> PicturesBeneath(Section section)
    {
        var beneath = new HashSet<ReportObject>();
        if (!_boxesBeneath || _writingBeneath)
            return beneath;
        var objects = section.Objects;
        for (int i = 0; i < objects.Count; i++)
        {
            if (objects[i] is not ImageObject picture || picture.SuppressOverride == true)
                continue;
            var p = picture.Bounds;
            for (int j = i + 1; j < objects.Count; j++)
            {
                var o = objects[j];
                if (o is ShapeObject || o.SuppressOverride == true)
                    continue;
                var b = o.Bounds;
                bool overlaps = b.Left < p.Left + p.Width && p.Left < b.Left + b.Width
                    && b.Top < p.Top + p.Height && p.Top < b.Top + b.Height;
                bool drawnFirst = b.Top < p.Top || (b.Top == p.Top && b.Left < p.Left);
                if (overlaps && drawnFirst)
                {
                    beneath.Add(picture);
                    break;
                }
            }
        }
        return beneath;
    }

    // Crystal draws a section's lines with its boxes, before its pictures and text: a letter's
    // picture as large as its page, listed before a thick red rule, covers it. The engine draws
    // the rule over the picture. A line a picture of its section crosses is written at the boxes'
    // ZIndex, where they have one. A metafile may leave its ground clear, and a line shows between
    // a watermark's letters; the engine is given it on a white ground, so the line stays over it.
    private bool UnderAPicture(ShapeObject shape, Section section) =>
        _boxesBeneath && shape is LineObject && section.Objects.OfType<ImageObject>().Any(p => p.SuppressOverride != true && !p.HasClearGround
            && (p.Source != ImageSourceKind.Embedded || p.ImageData is not null)
            && shape.Bounds.Left < p.Bounds.Left + p.Bounds.Width && p.Bounds.Left <= shape.Bounds.Left + shape.Bounds.Width
            && shape.Bounds.Top < p.Bounds.Top + p.Bounds.Height && p.Bounds.Top <= shape.Bounds.Top + shape.Bounds.Height);

    // Starts the Rectangle that draws a piece of a box or upright line and holds the rest of
    // the band's objects, with their offsets taken from its corner. An upright line, and a
    // box's shadow beside it, is the right edge of a Rectangle that starts at the container's
    // left, so it holds whatever the band does; a box starts at its own left edge, and holds
    // the band only where nothing stands left of it, the engine having no place left of a
    // container. Returns whether it was started.
    private bool WriteShapeHolderStart(XmlWriter w, ShapeObject shape, ObjectBounds bounds, Section section,
        string? hiddenExpr, ref int leftOffsetTwips, ref int topOffsetTwips, ref int holders)
    {
        bool isBox = shape is BoxObject;
        var held = InsideItsLines(shape.Format, bounds, openTop: true, openBottom: true);
        int line = LineWidthTwips(shape.Format);
        if (isBox ? held.Left < leftOffsetTwips || section.Objects.Any(o => o is not ShapeObject && o.Bounds.Left < held.Left)
                  : bounds.Left + line / 2 <= leftOffsetTwips)
            return false;

        if (isBox && shape.Format?.DropShadow == true)
            WriteEdgeHolderStart(w, bounds.Left + bounds.Width + BoxShadowOffsetTwips / 2, bounds.Height, BoxShadowOffsetTwips,
                "Solid", shape.Format.BorderColor, hiddenExpr, leftOffsetTwips, ref topOffsetTwips, ref holders);
        if (!isBox)
        {
            WriteEdgeHolderStart(w, bounds.Left + line / 2, bounds.Height, line,
                RdlBorderStyle(shape.Format.BorderTop), shape.Format.BorderColor, hiddenExpr, leftOffsetTwips, ref topOffsetTwips, ref holders);
            return true;
        }
        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", $"box_{++_textboxCounter}");
        WriteObjectPosition(w, held, leftOffsetTwips, topOffsetTwips, _boxesBeneath ? BoxZIndex : null);
        WriteItemVisibility(w, hiddenExpr);
        w.WriteStartElement("Style", RdlNs);
        if (shape.Format?.BackColor is { } fill)
            w.WriteElementString("BackgroundColor", RdlNs, fill);
        WriteShapeBorder(w, shape.Format!, shape.Format!.BorderTop, openTop: true, openBottom: true);
        w.WriteEndElement(); // Style
        w.WriteStartElement("ReportItems", RdlNs);
        leftOffsetTwips = held.Left;
        topOffsetTwips = 0;
        holders++;
        return true;
    }

    private void WriteEdgeHolderStart(XmlWriter w, int rightTwips, int heightTwips, int lineTwips, string style,
        string? color, string? hiddenExpr, int leftOffsetTwips, ref int topOffsetTwips, ref int holders)
    {
        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", $"edge_{++_textboxCounter}");
        WriteObjectPosition(w, new ObjectBounds(0, 0, rightTwips - leftOffsetTwips, heightTwips), 0, topOffsetTwips,
            _boxesBeneath ? BoxZIndex : null);
        WriteItemVisibility(w, hiddenExpr);
        w.WriteStartElement("Style", RdlNs);
        w.WriteStartElement("BorderStyle", RdlNs);
        w.WriteElementString("Right", RdlNs, style);
        w.WriteEndElement();
        if (color is not null)
        {
            w.WriteStartElement("BorderColor", RdlNs);
            w.WriteElementString("Right", RdlNs, color);
            w.WriteEndElement();
        }
        w.WriteStartElement("BorderWidth", RdlNs);
        w.WriteElementString("Right", RdlNs, $"{lineTwips / 20.0:0.##}pt");
        w.WriteEndElement();
        w.WriteEndElement(); // Style
        w.WriteStartElement("ReportItems", RdlNs);
        topOffsetTwips = 0;
        holders++;
    }

    // A growing object's box, taken down to whatever is next below it. Crystal moves an
    // object down only when one above grows into it; the engine moves everything below a
    // growing item down by all of its growth, so a six-line name and address 0.9in above
    // the next line of a letter pushed the rest of its band 0.8in down, into the rows after
    // it. A box with no frame or fill draws the same at any height, so given the gap to
    // begin with it pushes only by what it grows past that.
    //
    // In fact Crystal moves nothing within a section: a growing object prints over whatever is
    // below it there, and only the section grows to hold it, which is why reports put what
    // must move into a section of its own. A receipt's five-line address prints over the
    // "In Account with" line beneath it. So the gap is all the way to the band's bottom: the
    // box is then above nothing as the engine reckons it, pushes nothing, and makes the band
    // taller only when it outgrows the band, as Crystal's section does. An employee's
    // four-line address pushed the column of fields on its right two lines down.
    private ObjectBounds GrowingRoom(Section section, ReportObject obj)
    {
        var fmt = obj.Format;
        if (fmt is not { CanGrow: true } || fmt.BackColor is not null || fmt.DropShadow
            || fmt.BorderLeft != 0 || fmt.BorderRight != 0 || fmt.BorderTop != 0 || fmt.BorderBottom != 0)
            return obj.Bounds;
        int bottom = obj.Bounds.Top + obj.Bounds.Height;
        int bandBottom = _designedHeights.TryGetValue(section, out int designed) ? designed : section.HeightTwips;
        return bandBottom > bottom ? obj.Bounds with { Height = bandBottom - obj.Bounds.Top } : obj.Bounds;
    }

    // A framed growing object cannot be given the room GrowingRoom gives a plain one, as its
    // frame is drawn at the height of its box. It still moves nothing else in its section when
    // it grows - Crystal draws it over what is below it there - where the engine moved every
    // item below it down by its growth: a notice's framed account details, grown four lines,
    // pushed the paragraph beneath them 65pt down. So it goes in a frameless Rectangle that
    // runs from its top to the band's bottom, which grows only when the box outgrows the band
    // and is above nothing for the engine to move. Returns whether it was so held; the box is
    // then placed at the Rectangle's top left corner, and the Rectangle carries its visibility.
    private bool WriteGrowthHolderStart(XmlWriter w, Section section, ReportObject obj, ObjectBounds frame,
        bool grows, string name, string? hidden, int leftOffsetTwips, int topOffsetTwips)
    {
        var fmt = obj.Format;
        if (!grows || (obj is not SubreportObject && (fmt is null || !(fmt.BackColor is not null || fmt.DropShadow
            || fmt.BorderLeft != 0 || fmt.BorderRight != 0 || fmt.BorderTop != 0 || fmt.BorderBottom != 0))))
            return false;
        int bandBottom = _designedHeights.TryGetValue(section, out int designed) ? designed : section.HeightTwips;
        if (bandBottom <= frame.Top + frame.Height)
            return false;
        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", name + "_Room");
        WriteObjectPosition(w, frame with { Height = bandBottom - frame.Top }, leftOffsetTwips, topOffsetTwips);
        WriteItemVisibility(w, hidden);
        w.WriteStartElement("ReportItems", RdlNs);
        return true;
    }

    // The rest of the room Crystal holds under a subreport with a bottom border, below the
    // centre of the border its frame draws (SubreportTrailingRoomTwips): an empty box under the
    // frame, in the Rectangle that holds it, which the engine moves down as the frame grows. Its
    // section so ends as far below the subreport as Crystal's, 2pt, while the border is drawn
    // where Crystal draws it.
    private void WriteSubreportRoomBelowFrame(XmlWriter w, ObjectFormat? fmt, ObjectBounds frame)
    {
        int below = SubreportRoomBelowTwips - SubreportTrailingRoomTwips(fmt);
        if (fmt is not { BorderBottom: not 0 } || below <= 0)
            return;
        w.WriteStartElement("Textbox", RdlNs);
        w.WriteAttributeString("Name", $"Textbox_{++_textboxCounter}_RoomBelow");
        WriteObjectPosition(w, new ObjectBounds(0, frame.Height, frame.Width, below));
        w.WriteElementString("Value", RdlNs, "");
        w.WriteEndElement();
    }

    private static void WriteGrowthHolderEnd(XmlWriter w, bool held)
    {
        if (!held) return;
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // Rectangle
    }

    // Each free-form band's height as the report designs it, before WriteFreeFormObjectsCore
    // grows it to hold what is placed past its bottom.
    private readonly Dictionary<Section, int> _designedHeights = new(ReferenceEqualityComparer.Instance);

    // Crystal's maximum number of lines on a growing object (ObjectFormat.MaxLines): it grows to
    // that many lines and stops, and the rest of its value does not print. The engine has no
    // such limit and grew a notice's seven-line name and address, which Crystal cuts at five,
    // pushing the rest of its band down. Where the lines fit in the room the box already has,
    // the box is made that many lines tall and may not grow, and the engine draws the lines
    // that fit in it and no more. A framed box keeps its own height, as its frame is drawn at
    // that height. Where the lines do not fit, it grows as it did. Returns whether it grows.
    private bool GrowsPastLineLimit(ReportObject obj, ref ObjectBounds room)
    {
        var fmt = obj.Format;
        if (fmt is not { CanGrow: true })
            return false;
        if (LineLimitTwips(fmt) is not int lines)
            return true;
        bool framed = fmt.BackColor is not null || fmt.DropShadow
            || fmt.BorderLeft != 0 || fmt.BorderRight != 0 || fmt.BorderTop != 0 || fmt.BorderBottom != 0;
        if (framed)
            return lines > room.Height;
        if (lines > room.Height)
            return true;
        room = room with { Height = lines };
        return false;
    }

    // The height a growing object's line limit lets it reach, at the pitch WriteObjectStyle
    // sets its lines at, or the engine's own for a family without one (its ascent, descent and
    // line gap, taken at Arial's); null for no limit. The baseline drop that pads its top
    // comes off its bottom, so it takes no room.
    //
    // A size set by a Font Size formula leaves no one height for the limit: the box grows as it
    // did. A statement's one-line descriptions grow their rows to a 17pt line in Crystal.
    private int? LineLimitTwips(ObjectFormat? fmt)
    {
        if (fmt is not { MaxLines: > 0, FontSize: double size } || fmt.FontSizeFormula is not null)
            return null;
        double pitch = (LinePitchPoints(fmt, size)
                        ?? EmPointsFor(fmt.FontName, size, fmt.Bold, fmt.Italic) * (1854 + 434 + 67) / 2048.0)
                       * fmt.LineSpacing;
        return (int)Math.Ceiling(fmt.MaxLines * pitch * 20);
    }

    // The pitch Crystal sets an object's lines at, in points, at its font's size: the
    // printer's (PrinterLinePitches), at the resolution the report asks for, in one set for a
    // printer, the screen's (GdiLinePitches) in one set for none; null for a family neither holds. A family the
    // printer table does not hold keeps the screen's, as it always had.
    private double? LinePitchPoints(ObjectFormat fmt, double size) =>
        (_printerBound ? PrinterLinePitches.PitchPoints(fmt.FontName, size, fmt.Bold, fmt.Italic, _measureDpi) : null)
        ?? GdiLinePitches.PitchPoints(fmt.FontName, size, fmt.Bold, fmt.Italic);

    /// <summary>
    /// The padding that makes this engine break a line of an object's text where Crystal
    /// breaks it, for an object widthTwips wide whose text the engine is given roomTwips
    /// across (the object's own width unless a table cell says otherwise).
    ///
    /// Crystal decides where a line breaks by measuring it in a font whose em is the
    /// object's point size, at the resolution it formats for, and lets it run to the
    /// object's full width; it then draws the line in the font GDI gives for that size as
    /// a cell height, whose em is smaller (see EmPointsFor). So its lines break about a
    /// tenth short of the right edge: 8pt bold headings 58.5pt wide go onto two lines,
    /// where this engine, measuring the font it draws, kept them on one. A report set for
    /// no printer is measured at 96 dpi, where the em is a whole number of pixels and the
    /// widths are hinted (GdiWidthHints); one set for a printer at the printer's (_measureDpi).
    /// Crystal measures its lines with the font's pair kerning, as the engine does when the
    /// report asks for kerning (as every converted report does). Before the engine kerned,
    /// Crystal's breaks were matched best with this room taken half a percent wider, which
    /// stood in for the kerned pairs; with both kerning, the room as it is fits as many of
    /// Crystal's lines across the reports and more of its letters' paragraphs.
    ///
    /// The engine measures the font it draws against the textbox's width less its
    /// padding, so padding by the difference breaks its lines at Crystal's points.
    /// Crystal aligns the drawn line against the object's own edges, so the padding goes
    /// on the side away from the alignment: right of left-aligned and justified text,
    /// left of right-aligned, half on each side of centred.
    ///
    /// Only the families EmPointsFor knows are padded; the em of any other is drawn at
    /// the point size, as Crystal measures it.
    ///
    /// The ratio is the font's at that size, over text of capitals, lower case and figures
    /// together. GDI hints each glyph its own way - at 11 pixels Arial's capitals come out
    /// 7% narrower than their design widths and its lower case 1% wider - so a given line
    /// can still break a word away from where Crystal breaks it.
    /// </summary>
    private CellInset LineBreakInset(ObjectFormat? fmt, int widthTwips, int? roomTwips = null, double? crystalRoom = null)
    {
        if (fmt?.FontName is not string family || fmt.FontSize is not double size || size <= 0
            || widthTwips <= 0 || !WinMetrics.ContainsKey(family))
            return default;
        int ppem = (int)Math.Round(size * 96 / 72, MidpointRounding.AwayFromZero);
        double measured = _printerBound
            ? Math.Round(size * _measureDpi / 72, MidpointRounding.AwayFromZero) * 72 / _measureDpi
            : ppem * 0.75 * GdiWidthHints.Ratio(family, fmt.Bold, fmt.Italic, ppem);
        double room = crystalRoom ?? widthTwips * EmPointsFor(family, size, fmt.Bold, fmt.Italic) / measured;
        int pad = Math.Max(0, (int)Math.Round((roomTwips ?? widthTwips) - room));
        return fmt.HAlign switch
        {
            HorizontalAlignment.Right => new CellInset(pad, 0, 0, 0),
            HorizontalAlignment.Center => new CellInset(pad / 2, pad - pad / 2, 0, 0),
            _ => new CellInset(0, pad, 0, 0),
        } with { LineBreaks = LineBreaksOf(fmt, widthTwips) };
    }

    /// <summary>
    /// How the engine is to break the lines of an object's text, whatever it turns out to say:
    /// by the widths Crystal measures it with, against the object's width in whole pixels of the
    /// device it formats for. Null where the font's widths are not held, where the size is a
    /// formula's, and for justified or html text (HtmlLineBreaksOf has that of a text object).
    ///
    /// The padding LineBreakInset gives takes the font's average hinting, and a field's value is
    /// not known here: a bill list's name and address line in Arial 8pt, 663 pixels across,
    /// prints on one line in Crystal at 662 and 663 of GDI's kerned pixels and wraps its last
    /// word at 664, and the drawn font's widths of the four are within a pixel of each other.
    /// An engine that does not know the element breaks by the padding.
    ///
    /// A field whose value prints more than one line is placed as a text object is, a little
    /// lower than one that prints one (see FirstBaselineTwips): DropTwips is the difference,
    /// which the engine adds once it has the lines.
    /// </summary>
    private LineBreakRule? LineBreaksOf(ObjectFormat fmt, int widthTwips)
    {
        if (fmt is not { FontName: string family, FontSize: double size, FontSizeFormula: null, InterpretsHtml: false }
            || fmt.HAlign == HorizontalAlignment.Justify)
            return null;
        int ppem = (int)Math.Round(size * _measureDpi / 72, MidpointRounding.AwayFromZero);
        if (LinePixels(family, fmt.Bold, fmt.Italic, ppem, _measureDpi, "x") is null)
            return null;
        int drop = fmt.IsTextObject || fmt.MaxLines == 1 ? 0
            : BaselineDropTwips(fmt with { IsTextObject = true }) - BaselineDropTwips(fmt);
        return new LineBreakRule(new LineBreakFont(family, fmt.Bold, fmt.Italic, ppem),
            (int)Math.Round(widthTwips * _measureDpi / 1440.0, MidpointRounding.AwayFromZero), drop);
    }

    // The font Crystal measures a run in, for a text object written as html.
    private LineBreakFont? LineBreakFontOf(TextRun run, ObjectFormat fmt) =>
        (run.FontName ?? fmt.FontName) is string family && (run.FontSize ?? fmt.FontSize) is double size
        && (int)Math.Round(size * _measureDpi / 72, MidpointRounding.AwayFromZero) is var ppem
        && LinePixels(family, run.Bold, run.Italic, ppem, _measureDpi, "x") is not null
            ? new LineBreakFont(family, run.Bold, run.Italic, ppem) : null;

    /// <summary>
    /// How the engine is to break the lines of a text object written as html (RunsAsHtml): as
    /// LineBreaksOf has it, with the font most of the text is in for runs that name no other
    /// (RunsAsHtml names the others'). Null where that font's widths are not held.
    /// </summary>
    private LineBreakRule? HtmlLineBreaksOf(TextObject text, int widthTwips)
    {
        if (HtmlBaseFormat(text) is not { FontSizeFormula: null } fmt || widthTwips <= 0)
            return null;
        IReadOnlyList<TextRun> runs = text.Runs.Count > 0 ? text.Runs
            : [new TextRun(text.Text, fmt.FontName, fmt.FontSize, fmt.Bold, fmt.Italic, fmt.Underline)];
        var font = runs.GroupBy(r => LineBreakFontOf(r, fmt)).OrderByDescending(g => g.Sum(r => r.Text.Length)).First().Key;
        if (font is null)
            return null;
        foreach (var other in runs.Select(r => LineBreakFontOf(r, fmt)).OfType<LineBreakFont>())
            _lineBreakFonts[other.Name] = other;
        return new LineBreakRule(font, (int)Math.Round(widthTwips * _measureDpi / 1440.0, MidpointRounding.AwayFromZero), 0, _measureDpi);
    }

    // Whether a justified text in one font holds values, and so is written as html (RunsAsHtml)
    // for the engine to break where Crystal does: a line broken in plain text is a paragraph's
    // last, which is not spread.
    private bool JustifiesValues(TextObject text, int widthTwips, ReportDefinition? report) =>
        text.Format?.HAlign == HorizontalAlignment.Justify && text.Text.Contains('{')
        && BreaksIntoLines(text, report) && HtmlLineBreaksOf(text, widthTwips) is not null;

    // Writes the widths of each font the report's boxes break their lines by (LineBreaksOf) into
    // its Custom element, as the engine reads them: every character's width in whole pixels,
    // those of one width together, and what each pair of neighbours is moved by where Crystal
    // measures a line (GdiKerning.MeasuredPixels).
    private void AddLineBreakFonts(StringBuilder rdl)
    {
        const string after = "<Kerning>true</Kerning>";
        int at = rdl.ToString().IndexOf(after, StringComparison.Ordinal);
        if (_lineBreakFonts.Count == 0 || at < 0)
            return;
        var fonts = new StringBuilder();
        using (var w = XmlWriter.Create(fonts, new XmlWriterSettings
               { Indent = true, IndentChars = "  ", ConformanceLevel = ConformanceLevel.Fragment, OmitXmlDeclaration = true }))
        {
            foreach (var (name, font) in _lineBreakFonts)
            {
                w.WriteStartElement("LineBreakFont");
                w.WriteAttributeString("Name", name);
                foreach (var width in TextWidths.Characters
                    .Select(c => (Char: c, Pixels: LinePixels(font.Family, font.Bold, font.Italic, font.Ppem, _measureDpi, c.ToString())))
                    .Where(c => c.Pixels is not null).GroupBy(c => c.Pixels!.Value).OrderBy(g => g.Key))
                {
                    w.WriteStartElement("Width");
                    w.WriteAttributeString("Units", width.Key.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    w.WriteAttributeString("Characters", string.Concat(width.Select(c => c.Char)));
                    w.WriteEndElement();
                }
                foreach (var kern in GdiKerning.PairsOf(font.Family, font.Bold, font.Italic)
                    .Select(p => (Pair: p, Pixels: GdiKerning.MeasuredPixels(font.Family, font.Bold, font.Italic, font.Ppem, p[0], p[1])))
                    .Where(p => p.Pixels != 0).GroupBy(p => p.Pixels).OrderBy(g => g.Key))
                {
                    w.WriteStartElement("Kern");
                    w.WriteAttributeString("Units", kern.Key.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    w.WriteAttributeString("Pairs", string.Concat(kern.Select(p => p.Pair)));
                    w.WriteEndElement();
                }
                w.WriteEndElement();
            }
        }
        rdl.Insert(at + after.Length, Environment.NewLine + "    "
            + fonts.ToString().ReplaceLineEndings(Environment.NewLine + "    "));
    }

    /// <summary>
    /// The lines Crystal breaks a text object into, and the room that has the engine break it
    /// into the same (CrystalLines); null where nothing breaks or the text's widths are not
    /// known, and the room then comes from the font's average hinting. asHtml is whether the
    /// text is written as html (RunsAsHtml), each run in its own font.
    /// </summary>
    private CrystalLines.Result? LinesOf(TextObject text, int widthTwips, bool asHtml)
    {
        if (text.Format is not { FontSize: double size } fmt || widthTwips <= 0)
            return null;
        var baseFormat = asHtml ? HtmlBaseFormat(text)! : fmt;
        IReadOnlyList<TextRun> runs = asHtml && text.Runs.Count > 0 ? text.Runs
            : [new TextRun(text.Text, fmt.FontName, size, fmt.Bold, fmt.Italic, fmt.Underline)];
        var fonts = new List<CrystalLines.Font>();
        var fontAt = new List<byte>();
        foreach (var run in runs)
        {
            string? family = run.FontName ?? baseFormat.FontName;
            if (family is null || (run.FontSize ?? baseFormat.FontSize) is not double points)
                return null;
            var font = new CrystalLines.Font(family, points, run.Bold, run.Italic, EmPointsFor(family, points, run.Bold, run.Italic));
            int index = fonts.IndexOf(font);
            if (index < 0)
            {
                index = fonts.Count;
                fonts.Add(font);
            }
            fontAt.AddRange(Enumerable.Repeat((byte)Math.Min(index, 255), run.Text.Length));
        }
        if (fonts.Count > 255 || fontAt.Count != text.Text.Length)
            return null;

        bool apart = asHtml && AlignsParagraphsApart(text);
        var paragraphs = new List<CrystalLines.Paragraph>();
        for (int start = 0; start <= text.Text.Length;)
        {
            int end = text.Text.IndexOf('\n', start);
            if (end < 0) end = text.Text.Length;
            int last = end > start && text.Text[end - 1] == '\r' ? end - 1 : end;
            var own = apart ? text.Paragraphs.LastOrDefault(p => p.Start <= start) : null;
            paragraphs.Add(new(start, last, own?.LeftIndentTwips ?? 0, own?.RightIndentTwips ?? 0,
                own?.FirstLineIndentTwips ?? 0, (own?.Alignment ?? fmt.HAlign) == HorizontalAlignment.Justify));
            start = end + 1;
        }
        return CrystalLines.For(text.Text, fonts, [.. fontAt], paragraphs, widthTwips, _measureDpi, asHtml);
    }

    // Whether Crystal breaks an object's text into lines by its font: a text object in one
    // font and size, or a field of text that can grow. Text in more than one size of type
    // has no one font Crystal breaks it by, unless it is written as html, each run in its
    // own font (RunsAsHtml), where the room is that of most of its letters (RunsFormat); a
    // field that cannot grow prints its value on one line, cut off at its edge, and a number
    // or a date never breaks.
    private bool BreaksIntoLines(ReportObject obj, ReportDefinition? report) => obj switch
    {
        TextObject text => text.Runs.All(r => r.FontSize == text.Format?.FontSize
            && string.Equals(r.FontName, text.Format?.FontName, StringComparison.OrdinalIgnoreCase))
            && !HoldsOneLineOnly(text),
        FieldObject field => field.Format?.CanGrow == true && IsStringField(field, report),
        _ => false,
    };

    // Whether Crystal sets an object's text on one line, cut off at its box's edge, where the
    // engine would break it into lines below: a field that may not grow, a number or a date,
    // which never breaks even where it may grow, and a text that may not grow in a box one
    // line tall (HoldsOneLineOnly). A ledger's names, in boxes with room for two lines, print
    // on one with their last letters cut off, and a date and time that may grow prints
    // "2024-01-31 10:0", where the engine broke both onto a second line. Only the value's
    // own line breaks start a new line, as many as the box holds: a cheque's vendor name and
    // address, four lines joined in a formula, print in full in a box that may not grow. Such
    // a box is written with <Custom><NoWrap>, which has the engine draw each line whole and
    // cut it at the box's sides; it does so only for a box that may not grow, so a number or
    // a date never grows.
    private bool PrintsOnOneLine(ReportObject? obj, ReportDefinition? report) => obj switch
    {
        TextObject text => HoldsOneLineOnly(text),
        FieldObject field => field.Format?.CanGrow != true || NeverBreaks(field, report),
        _ => false,
    };

    // Whether a detail field's cell grows, as WriteTableCell decides it: a field that may grow
    // and is not set on one line, unless its line limit fits in its box, in a row whose cells
    // are not of fixed height.
    private bool DetailCellGrows(FieldObject? field, ReportDefinition? report) =>
        field is { Format.CanGrow: true } && !_detailCellsFixed && !PrintsOnOneLine(field, report)
        && !(LineLimitTwips(field.Format) is int limit && limit <= field.Bounds.Height);

    // Whether a detail field is placed in its cell at its own bounds, the cell holding it in a
    // Rectangle, rather than filling the cell: a text field that may not grow, in a row another
    // field can grow. Crystal keeps a box that may not grow at the height it was drawn, and
    // prints only the lines that fit there, when another object grows its section: a list's
    // fixed amount column, holding two lines, prints its first beside a description that grew
    // to three. A cell's textbox is as tall as its row, so in a grown row it printed every line.
    // A number or a date holds no line break, and is left as it was.
    private bool KeepsDrawnHeight(FieldObject? field, ReportDefinition? report, bool rowGrows) =>
        rowGrows && field is not null && field.Bounds.Height > 0 && !DetailCellGrows(field, report)
        && !NeverBreaks(field, report);

    // A field of a number, a date or any other type that is not text (see PrintsOnOneLine).
    private static bool NeverBreaks(FieldObject field, ReportDefinition? report) =>
        FieldDataType(field, report) is { Length: > 0 } type && type != "String";

    // A textbox's Custom element, which it may have only one of: NoWrap for a box set on one
    // line (see PrintsOnOneLine), Crystal's tab stops for one whose text can hold a tab, and
    // the inset a justified box's lines break short by (see JustifiedLineBreak), and the widths
    // any other's lines break by (see LineBreaksOf).
    // Crystal's tab stops are a quarter inch apart from the object's left edge, whatever its
    // font, and a tab takes the text to the next one; the engine's default is half an inch.
    private void WriteTextboxCustom(XmlWriter w, bool noWrap, bool tabs, int wrapInsetTwips = 0,
        LineBreakRule? lineBreaks = null)
    {
        if (!noWrap && !tabs && wrapInsetTwips <= 0 && lineBreaks is null)
            return;
        w.WriteStartElement("Custom", RdlNs);
        if (noWrap)
            w.WriteElementString("NoWrap", RdlNs, "true");
        if (tabs)
            w.WriteElementString("TabStopInterval", RdlNs, "18pt");
        if (wrapInsetTwips > 0)
            w.WriteElementString("WrapInset", RdlNs, TwipsToRdl(wrapInsetTwips));
        if (lineBreaks is not null)
        {
            w.WriteStartElement("LineBreaks", RdlNs);
            _lineBreakFonts[lineBreaks.Font.Name] = lineBreaks.Font;
            w.WriteAttributeString("Font", lineBreaks.Font.Name);
            w.WriteAttributeString("Width", lineBreaks.WidthPixels.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (lineBreaks.UnitsPerInch is int units)
                w.WriteAttributeString("UnitsPerInch", units.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (lineBreaks.DropTwips != 0)
                w.WriteAttributeString("Drop", TwipsToRdl(lineBreaks.DropTwips));
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    // The padding LineBreakInset gives, split for a justified object: Crystal breaks its lines
    // as short as any other's, but spreads each line but a paragraph's last to the object's
    // full width. Padded, a letter's justified paragraphs stopped 31pt short of their right
    // edge. So for justified text the inset goes to the engine as WrapInset, which breaks the
    // lines short and leaves them drawn to the full width, and the padding is none.
    private static (CellInset Padding, int WrapInset) JustifiedLineBreak(ObjectFormat? format, CellInset lineBreak) =>
        format?.HAlign == HorizontalAlignment.Justify ? (default, lineBreak.Right) : (lineBreak, 0);

    // A textbox value holds a tab as itself or as Chr(9), the way an expression writes one.
    private static bool HoldsTab(string value) =>
        value.Contains('\t') || value.Contains("Chr(9)", StringComparison.Ordinal);

    // A text object with its lines' ends written in where Crystal starts a line at a tab (see
    // TabbedLines); any other object as it is. Only a text with no field in it, whose lines are
    // then all known, not indented, and at the left: a justified line is spread. All its lines'
    // ends are written, and the engine given the box's whole width, as it would otherwise break
    // a line Crystal fills to its last word.
    private ReportObject WithTabbedLines(ReportObject obj)
    {
        if (obj is not TextObject { Format: { TextRotation: 0 } fmt } text || !text.Text.Contains('\t') || text.Text.Contains('{')
            || HoldsOneLineOnly(text) || !(text.Paragraphs.Count == 0 ? [fmt.HAlign] : PrintingParagraphs(text.Text, text.Paragraphs).Select(p => p.Alignment))
                .All(a => a is HorizontalAlignment.Default or HorizontalAlignment.Left)
            || text.Paragraphs.Any(p => p.LeftIndentTwips != 0 || p.RightIndentTwips != 0 || p.FirstLineIndentTwips != 0))
            return obj;
        IReadOnlyList<TextRun> runs = text.Runs.Count > 0 ? text.Runs
            : [new TextRun(text.Text, fmt.FontName, fmt.FontSize, fmt.Bold, fmt.Italic, fmt.Underline)];
        if (runs.Sum(r => r.Text.Length) != text.Text.Length)
            return obj;
        int Pixels(int twips) => (int)Math.Round(twips * _measureDpi / 1440.0, MidpointRounding.AwayFromZero);
        int? Width(int from, int to)
        {
            int total = 0, at = 0;
            foreach (var run in runs)
            {
                int first = Math.Max(from, at), last = Math.Min(to, at + run.Text.Length);
                if (first < last)
                {
                    if ((run.FontName ?? fmt.FontName) is not string family || (run.FontSize ?? fmt.FontSize) is not double size
                        || LinePixels(family, run.Bold, run.Italic, (int)Math.Round(size * _measureDpi / 72, MidpointRounding.AwayFromZero),
                            _measureDpi, text.Text[first..last]) is not int pixels)
                        return null;
                    total += pixels;
                }
                at += run.Text.Length;
            }
            return total;
        }
        var starts = new List<int>();
        for (int start = 0, end; start < text.Text.Length; start = end + 1)
        {
            end = text.Text.IndexOf('\n', start) is >= 0 and var br ? br : text.Text.Length;
            if (TabbedLines.Starts(text.Text, start, end, Pixels(text.Bounds.Width), Pixels(360), Width) is not { } known)
                return obj;
            starts.AddRange(known);
        }
        if (!starts.Any(at => text.Text[at] == '\t'))
            return obj;
        string Broken(string part, int at)
        {
            foreach (int start in starts.Where(s => s >= at && s < at + part.Length).Reverse())
                part = part.Insert(start - at, "\n");
            return part;
        }
        var broken = new List<TextRun>();
        int offset = 0;
        foreach (var run in text.Runs)
        {
            broken.Add(run with { Text = Broken(run.Text, offset) });
            offset += run.Text.Length;
        }
        var ended = new TextObject
        {
            Name = text.Name, Text = Broken(text.Text, 0), Bounds = text.Bounds, Format = fmt,
            FieldFormats = text.FieldFormats, FieldTimes = text.FieldTimes, FieldNumberFormats = text.FieldNumberFormats, Runs = broken,
            Paragraphs = [.. text.Paragraphs.Select(p => p with { Start = p.Start + starts.Count(s => s < p.Start) })],
            EmptyLinesAfter = text.EmptyLinesAfter,
            SuppressOverride = text.SuppressOverride, SuppressFormula = text.SuppressFormula,
        };
        _linesEnded.Add(ended);
        return ended;
    }

    // The text objects WithTabbedLines wrote the lines' ends in.
    private readonly HashSet<ReportObject> _linesEnded = [];

    // A text object turned on its side as one text object for each line typed in it, side by
    // side: up the page the first is leftmost, down it rightmost. Crystal sets them as it does
    // an upright text's, each a pitch past the one before and in its own font, a letterhead's
    // name set up the page's edge in 15pt with its motto beside it in 9pt. A turned textbox is
    // one line in one font. A line in more than one takes the one most of it is in. As in an
    // upright box, a line that starts past the box's edge does not print, but where it may grow.
    // The first line's textbox is the whole box, and draws its frame.
    private IEnumerable<ReportObject> TurnedLines(ReportObject obj)
    {
        if (obj is not TextObject { Format: { TextRotation: not 0 } fmt } text || WritingModeOf(fmt) is null
            || !text.Text.Contains('\n') && text.Runs.Count < 2)
            return [obj];
        var runAt = text.Runs.SelectMany(r => Enumerable.Repeat(r, r.Text.Length)).ToList();
        if (runAt.Count != text.Text.Length)
            runAt = [];
        var pieces = new List<ReportObject>();
        double across = 0;
        for (int start = 0, end, n = 0; start <= text.Text.Length; start = end + 1, n++)
        {
            end = text.Text.IndexOf('\n', start) is >= 0 and var br ? br : text.Text.Length;
            string line = text.Text[start..end];
            // An empty line is in the font of the line break that ends it.
            var run = runAt.Count == 0 ? null : (line.Length > 0 ? runAt.GetRange(start, line.Length) : [runAt[Math.Min(end, runAt.Count - 1)]])
                .GroupBy(r => r).MaxBy(g => g.Count(r => !string.IsNullOrWhiteSpace(r.Text)))!.Key;
            var paragraph = text.Paragraphs.LastOrDefault(p => p.Start <= start);
            var format = fmt with
            {
                FontName = run?.FontName ?? fmt.FontName, FontSize = run?.FontSize ?? fmt.FontSize,
                Bold = run?.Bold ?? fmt.Bold, Italic = run?.Italic ?? fmt.Italic, Underline = run?.Underline ?? fmt.Underline,
                MainRun = null, HAlign = paragraph?.Alignment ?? fmt.HAlign,
            };
            if (n > 0)
                format = format with
                {
                    BackColor = null, DropShadow = false, BorderLeft = 0, BorderRight = 0, BorderTop = 0, BorderBottom = 0,
                    BorderTopFormula = null, BorderBottomFormula = null,
                };
            if (WritingModeOf(format) is null || LinePitchPoints(format, format.FontSize!.Value) is not double pitch)
                return [obj];
            int offset = (int)Math.Round(across);
            if (offset >= text.Bounds.Width && !fmt.CanGrow)
                break;
            if (n == 0 || !string.IsNullOrWhiteSpace(line))
                pieces.Add(new TextObject
                {
                    Name = n == 0 ? text.Name : $"{text.Name}_Line{n}", Text = line, Format = format,
                    Bounds = text.Bounds with
                    {
                        Left = text.Bounds.Left + (fmt.TextRotation == 90 ? offset : 0),
                        Width = Math.Max(text.Bounds.Width - offset, 1),
                    },
                    FieldFormats = FormatsFrom(text.FieldFormats, text.Text, start),
                    FieldTimes = FormatsFrom(text.FieldTimes, text.Text, start),
                    FieldNumberFormats = FormatsFrom(text.FieldNumberFormats, text.Text, start),
                    TypedBraces = text.TypedBraces,
                    SuppressOverride = text.SuppressOverride, SuppressFormula = text.SuppressFormula,
                });
            across += pitch * (paragraph?.LineSpacing ?? fmt.LineSpacing) * 20;
        }
        return pieces;
    }

    // A text object whose lines are each in one font, in more than one font, as one text
    // object for each run of lines in the same font, stacked from the top of its box. Crystal
    // sets each line in its own font, a line as tall as its font's pitch: a letterhead's
    // name in 18pt over its address in 10pt. A textbox has one font, and the whole letterhead
    // printed in the address's 10pt. Only an object that may not grow and draws no frame: its
    // lines stay in its box, and each piece is placed where its first line starts. The last
    // piece keeps the rest of the box.
    //
    // A piece is every run up to the next change of font or size, which must come at a line
    // break; its runs may differ in bold, italic or underline, and it keeps them, to be written
    // as html (RunsAsHtml). A notice's 12pt underlined heading over 11pt paragraphs with bold
    // words in them printed whole in the object's own 10pt, plain, where every run had to
    // start a line.
    private IEnumerable<ReportObject> LinesByFont(ReportObject obj)
    {
        if (obj is not TextObject { Runs.Count: > 1 } text || text.Format is not { CanGrow: false, TextRotation: 0 } fmt
            || fmt.BackColor is not null || fmt.DropShadow || fmt.BorderLeft != 0 || fmt.BorderRight != 0
            || fmt.BorderTop != 0 || fmt.BorderBottom != 0 || fmt.Conditions.Count > 0)
            return [obj];
        // Runs after the last that prints anything, of tabs, spaces and line ends alone, are
        // left off: the last piece keeps the rest of the box, which is all they had. A
        // certificate's text typed with a final tab in another size, so in two sizes, was
        // kept whole and not broken where Crystal breaks its lines (see BreaksIntoLines).
        int last = text.Runs.Count - 1;
        while (last > 0 && string.IsNullOrWhiteSpace(text.Runs[last].Text) && !text.Runs[last].Underline)
            last--;
        static bool Blank(TextRun r) => string.IsNullOrWhiteSpace(r.Text) && !r.Underline;
        static bool SameFont(TextRun a, TextRun b) => a.FontSize == b.FontSize
            && string.Equals(a.FontName, b.FontName, StringComparison.OrdinalIgnoreCase);
        bool AtLineBreak(int i) => text.Runs[i].Text.StartsWith('\n') || text.Runs[i - 1].Text.EndsWith('\n');
        // Each piece's first run and one past its last. Where every run starts a line, each
        // is a piece of its own; otherwise a piece runs to the next change of font, which must
        // come at a line break, and a run of spaces in another font inside a line goes with it.
        var blocks = new List<(int First, int End)>();
        if (Enumerable.Range(1, last).All(AtLineBreak))
            blocks.AddRange(Enumerable.Range(0, last + 1).Select(i => (i, i + 1)));
        else
        {
            int blockStart = 0;
            for (int i = 1; i <= last; i++)
            {
                if (SameFont(text.Runs[blockStart], text.Runs[i]))
                    continue;
                if (!AtLineBreak(i))
                {
                    if (Blank(text.Runs[i]))
                        continue;
                    return [obj];
                }
                blocks.Add((blockStart, i));
                blockStart = i;
            }
            blocks.Add((blockStart, last + 1));
            if (blocks.Count < 2)
                return [obj];
        }
        var pieces = new List<ReportObject>();
        int top = text.Bounds.Top, bottom = text.Bounds.Top + text.Bounds.Height;
        int runStart = 0;
        double printed = 0;
        for (int b = 0; b < blocks.Count && top < bottom; b++)
        {
            var (first, end) = blocks[b];
            var font = text.Runs[first];
            var runs = text.Runs.Skip(first).Take(end - first)
                .Select((r, k) => (k == 0 && b > 0 && r.Text.StartsWith('\n') ? r with { Text = r.Text[1..] } : r)
                    with { FontName = font.FontName, FontSize = font.FontSize })
                .ToList();
            string lines = string.Concat(runs.Select(r => r.Text));
            // The line break that ends an empty first paragraph is in its font (see the parser's
            // TextRuns), and opens the next piece, which starts without one of its own.
            if (b == 0 && runs is [{ Text: "\n" }] && end < text.Runs.Count && !text.Runs[end].Text.StartsWith('\n'))
                lines = "";
            int length = text.Runs.Skip(first).Take(end - first).Sum(r => r.Text.Length);
            // Each piece keeps its own paragraphs' alignments: a form's centred title in 12pt
            // over its lines at the left in 10pt printed with the lines centred.
            var paragraphs = ParagraphsOf(text, runStart + length - lines.Length, lines.Length);
            runStart += length;
            var runFormat = fmt with
            {
                FontName = font.FontName ?? fmt.FontName, FontSize = font.FontSize ?? fmt.FontSize,
                Bold = font.Bold, Italic = font.Italic, Underline = font.Underline, MainRun = null,
                HAlign = PrintingParagraphs(lines, paragraphs).Concat(paragraphs).FirstOrDefault()?.Alignment ?? fmt.HAlign,
                VAlign = VerticalAlignment.Top,
            };
            bool lastPiece = b == blocks.Count - 1;
            // The last piece keeps the rest of the box, so its lines may break as the whole
            // object's would; every other piece is as tall as its lines.
            if (runFormat.FontSize is not double size || LinePitchPoints(runFormat, size) is not double pitch
                || !lastPiece && lines.Split('\n').Any(line => !FitsOnOneLine(line, runFormat, text.Bounds.Width)))
                return [obj];
            int height = lastPiece ? bottom - top
                : Math.Min(bottom - top, (int)Math.Round(lines.Split('\n').Length * pitch * fmt.LineSpacing * 20));
            pieces.Add(new TextObject
            {
                Name = b == 0 ? text.Name : $"{text.Name}_Line{first}", Text = lines,
                Bounds = text.Bounds with { Top = top, Height = height }, Format = runFormat,
                FieldFormats = FormatsFrom(text.FieldFormats, text.Text, runStart - lines.Length),
                FieldTimes = FormatsFrom(text.FieldTimes, text.Text, runStart - lines.Length),
                FieldNumberFormats = FormatsFrom(text.FieldNumberFormats, text.Text, runStart - lines.Length),
                SuppressOverride = text.SuppressOverride, SuppressFormula = text.SuppressFormula,
                Paragraphs = paragraphs,
                Runs = runs.Count > 1 ? runs : [], TypedBraces = text.TypedBraces,
            });
            printed += (lines.Split('\n').Length + (lastPiece ? text.EmptyLinesAfter : 0)) * pitch * fmt.LineSpacing * 20;
            top += height;
        }
        // The pieces stand in the box together, centred or at its foot (see AlignVertically), the
        // last taken for as many lines as were typed.
        if (fmt.VAlign != VerticalAlignment.Top && text.Bounds.Height - printed is > 0 and var room)
        {
            int above = (int)Math.Round(fmt.VAlign == VerticalAlignment.Middle ? room / 2 : room);
            foreach (var piece in pieces)
                piece.Bounds = piece.Bounds with { Top = piece.Bounds.Top + above };
        }
        return pieces;
    }

    // The formats of the fields in a text object's text from start on, where a field already in
    // the text before that is counted afresh (see TextObject.FormatKey).
    private static Dictionary<string, T> FormatsFrom<T>(Dictionary<string, T> formats, string text, int start)
    {
        var from = new Dictionary<string, T>(formats, StringComparer.OrdinalIgnoreCase);
        foreach (string reference in formats.Keys.Where(k => !k.Contains('\n')))
        {
            int before = text[..Math.Clamp(start, 0, text.Length)].Split($"{{{reference}}}").Length - 1;
            for (int nth = 1; before > 0 && nth <= formats.Count; nth++)
                if (formats.TryGetValue(TextObject.FormatKey(reference, nth + before), out var format))
                    from[TextObject.FormatKey(reference, nth)] = format;
        }
        return from;
    }

    // How many lines a text object prints on, where each line typed fits across its box and
    // none holds a field, whose value may break it, or its box holds one line. As many as fill
    // the box stand at its top whatever their values add.
    private int? LineCountOf(TextObject text)
    {
        string[] lines = text.Text.Split('\n');
        if (text.Format is not { FontSize: double size } fmt || LinePitchPoints(fmt, size) is not double pitch)
            return null;
        bool fills = (lines.Length + text.EmptyLinesAfter) * pitch * fmt.LineSpacing * 20 >= text.Bounds.Height;
        return fills || lines.All(line => !line.Contains('{') && FitsOnOneLine(line, fmt, text.Bounds.Width))
            ? lines.Length : null;
    }

    // The paragraphs of a text object's text from start, length long, from where that piece
    // starts; none for an object whose paragraphs are not aligned apart.
    private static List<TextParagraph> ParagraphsOf(TextObject text, int start, int length)
    {
        var paragraphs = text.Paragraphs.Where(p => p.Start > start && p.Start < start + length)
            .Select(p => p with { Start = p.Start - start }).ToList();
        if (text.Paragraphs.LastOrDefault(p => p.Start <= start) is { } first)
            paragraphs.Insert(0, first with { Start = 0 });
        return paragraphs;
    }

    // The paragraphs that print more than spaces and tabs.
    private static IEnumerable<TextParagraph> PrintingParagraphs(string text, IReadOnlyList<TextParagraph> paragraphs) =>
        paragraphs.Where((p, i) => !string.IsNullOrWhiteSpace(
            text[p.Start..(i + 1 < paragraphs.Count ? paragraphs[i + 1].Start : text.Length)]));

    // The object's format in the style most of its text prints in. Crystal measures where a
    // line breaks in the font each run is drawn in, and runs written as html are drawn in their
    // own styles, where the object's own format can say bold over runs that are mostly plain: a
    // notice's two plain paragraphs, measured as bold, broke a word short on every line. One
    // room for the whole box is the style of most of its letters, an approximation where the
    // runs differ.
    private static ObjectFormat? RunsFormat(TextObject text)
    {
        if (text.Format is not { } fmt || text.Runs.Count == 0)
            return text.Format;
        int total = text.Runs.Sum(r => r.Text.Length);
        bool Most(Func<TextRun, bool> style) => text.Runs.Where(style).Sum(r => r.Text.Length) * 2 > total;
        var font = text.Runs.Where(r => r.FontSize is not null && !string.IsNullOrWhiteSpace(r.Text))
            .GroupBy(r => (Name: r.FontName?.ToLowerInvariant(), Size: r.FontSize))
            .OrderByDescending(g => g.Sum(r => r.Text.Length)).Select(g => g.First()).FirstOrDefault();
        return fmt with
        {
            Bold = Most(r => r.Bold), Italic = Most(r => r.Italic),
            FontName = font?.FontName ?? fmt.FontName, FontSize = font?.FontSize ?? fmt.FontSize,
        };
    }

    // A text object whose runs differ in bold, italic or underline, or in font or size, as
    // html that sets each run in its own style; null for any other. Crystal prints each run in
    // its own style, and a textbox has one: a notice's service and contact, in bold inside a
    // plain paragraph, printed plain, and a paragraph in Arial that goes on in Calibri mid-line
    // printed all in one font. A run in another font or size carries its own (RunFontStyle).
    // Its lines break at <br>, and spaces that html would fold, a line's first and each but
    // the last of several in a row, are kept as &nbsp;: the last stays a space, where a line
    // may break and which a line does not start with. Spaces inside a field's reference stay
    // as they are: a formula named with two spaces in a row was not found, and its reference
    // printed as written. A tab is the engine's <tab>, which goes to the box's tab stops as a
    // tab in plain text does.
    //
    // A text whose paragraphs are aligned apart (AlignsParagraphsApart) is written so too, in
    // one font or in runs, each paragraph in a <div> of its own alignment: Crystal aligns each
    // paragraph on its own, and a textbox has one alignment, so a form's centred title and its
    // lines at the left all printed centred.
    private string? RunsAsHtml(TextObject text, CrystalLines.Result? lines = null, LineBreakRule? breaks = null, bool justified = false)
    {
        bool aligned = AlignsParagraphsApart(text);
        if (text.Runs.Count < 2 && !aligned && !justified || HtmlBaseFormat(text) is not { } fmt)
            return null;
        var html = new System.Text.StringBuilder();
        IReadOnlyList<TextRun> runs = text.Runs.Count > 0 ? text.Runs
            : [new TextRun(text.Text, fmt.FontName, fmt.FontSize, fmt.Bold, fmt.Italic, fmt.Underline)];
        string all = string.Concat(runs.Select(r => r.Text));
        var starts = aligned ? text.Paragraphs.ToDictionary(p => p.Start) : [];
        int at = 0, paragraphStart = 0;
        double spacing = fmt.LineSpacing;
        // The paragraph's line height where the font changes after it (see FontChangesOf).
        var heights = FontChangesOf(text, fmt)?.LineHeights;
        string stepped = "";
        TextRun? previousRun = null;
        foreach (var run in runs)
        {
            string? font = RunFontStyle(run, fmt);
            double? styledPitch = font is null ? TallerStyledPitch(run, fmt) : null;
            string? styledEm = font is null ? StyledEm(run, fmt) : null;
            // A run measured in another font than most of the text says which (HtmlLineBreaksOf). One
            // whose widths are not held names a font the report does not have.
            string? breakFont = breaks is null ? null : LineBreakFontOf(run, fmt)?.Name ?? "none";
            if (breakFont == breaks?.Font.Name)
                breakFont = null;
            string Open() => (breakFont is null ? "" : $"<span style=\"line-break-font:{breakFont}\">") + (font is null ? "" : $"<span style=\"{RunFontStyle(run, fmt, spacing)}\">")
                + (styledPitch is double pitch
                    ? $"<span style=\"line-height:{(pitch * spacing).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}pt\">" : "")
                + (styledEm is null ? "" : $"<span style=\"{styledEm}\">")
                + stepped
                + (run.Underline ? "<span style=\"text-decoration:underline\">" : "") + (run.Bold ? "<b>" : "") + (run.Italic ? "<i>" : "");
            string Close() => (run.Italic ? "</i>" : "") + (run.Bold ? "</b>" : "") + (run.Underline ? "</span>" : "")
                + (stepped.Length == 0 ? "" : "</span>") + (styledEm is null ? "" : "</span>") + (styledPitch is null ? "" : "</span>") + (font is null ? "" : "</span>")
                + (breakFont is null ? "" : "</span>");
            bool opened = false;
            bool inReference = false;
            foreach (char c in run.Text)
            {
                char previous = at > 0 ? all[at - 1] : '\n', next = at + 1 < all.Length ? all[at + 1] : '\n';
                // A paragraph's <div> ends its line, so the line break before it is not written,
                // and the run's own tags close before it and open again inside it, as the engine
                // keeps a style inside the block it was set in. An empty paragraph is a line of
                // one space, and one of nothing but fields ends in a line break of its own: with
                // every field empty its <div> held nothing and took no line, where Crystal keeps
                // the line, so the rest of a letter moved up under an address with a line unused.
                if (starts.TryGetValue(at, out var paragraph))
                {
                    html.Append(opened ? Close() : "")
                        .Append(at > 0 && HoldsOnlyFields(all[paragraphStart..at]) ? "<br>" : "")
                        .Append(at > 0 ? "</div>" : "")
                        .Append("<div style=\"text-align:").Append(HtmlTextAlign(paragraph.Alignment))
                        .Append(HtmlIndents(paragraph)).Append(ParagraphLineHeight(paragraph, fmt)).Append("\">");
                    opened = false;
                    paragraphStart = at;
                    spacing = paragraph.LineSpacing;
                    stepped = heights is not null && heights.TryGetValue(at, out double height)
                        ? LineHeightSpan(height) : "";
                }
                else if (!aligned && heights is { Count: > 0 } && previous == '\n'
                    && (heights.ContainsKey(at) ? LineHeightSpan(heights[at]) : "") is var lineHeight && lineHeight != stepped)
                {
                    html.Append(opened ? Close() : "");
                    opened = false;
                    stepped = lineHeight;
                }
                // An empty paragraph's line is in the font of the line break that opens it: a
                // notice's two empty lines in 8pt under paragraphs in 12pt were each a 12pt line,
                // and the heading after them 7pt lower than Crystal's. So is its style: one opened
                // by a bold line break is a bold line, which an 11pt tender form for the screen sets
                // 14.85pt tall against 14.03pt upright; its empty lines under bold headings were
                // set upright, and each pulled the rest of the form 0.8pt higher than Crystal's.
                // An empty first paragraph has no line break before it: the one that ends it
                // carries its font (see the parser's TextRuns).
                if (c == '\n' && starts.ContainsKey(at + 1))
                {
                    previousRun ??= run;
                    if (starts.ContainsKey(at))
                        html.Append(previousRun is { } opener && RunFontStyle(opener, fmt, spacing) is { } blankFont
                            ? $"<span style=\"{blankFont}\">{stepped}&nbsp;{(stepped.Length == 0 ? "" : "</span>")}</span>"
                            : stepped.Length > 0 ? $"{stepped}&nbsp;</span>"
                            : previousRun is { } styledOpener && TallerStyledPitch(styledOpener, fmt) is double blankPitch
                                ? $"<span style=\"line-height:{(blankPitch * spacing).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}pt\">&nbsp;</span>"
                                : "&nbsp;");
                    at++;
                    previousRun = run;
                    continue;
                }
                if (!opened)
                    html.Append(Open());
                opened = true;
                at++;
                previousRun = run;
                inReference = c == '{' || inReference && c != '}';
                html.Append(c switch
                {
                    ' ' when lines?.Joined.Contains(at - 1) == true => "&nbsp;",
                    ' ' when lines?.Broken.Contains(at - 1) == true => "<br>",
                    '\n' => "<br>",
                    '\t' => "<tab>",
                    ' ' when !inReference && (previous == '\n' || next == ' ') => "&nbsp;",
                    '&' when !inReference => "&amp;",
                    '<' when !inReference => "&lt;",
                    '>' when !inReference => "&gt;",
                    _ => c.ToString(),
                });
            }
            if (opened)
                html.Append(Close());
        }
        // Justified text in one font is html for its line breaks only (JustifiesValues). One that
        // ends in nothing but fields keeps the line they are on where they print nothing, as the
        // plain text did: a statement's empty message left the rule under it 1.3pt high.
        if (text.Runs.Count < 2 && !aligned && HoldsOnlyFields(all[(all.LastIndexOf('\n') + 1)..]))
            html.Append("&nbsp;");
        if (aligned)
            html.Append("</div>");
        return html.ToString();
    }

    private static string LineHeightSpan(double points) =>
        $"<span style=\"line-height:{points.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}pt\">";

    private sealed record FontChanges(Dictionary<int, double> LineHeights, int FirstDropTwips, int StepTwips,
        ObjectFormat Main, double MainPitch, double ExtraTwips);

    // What keeps the lines of a text in more than one font where Crystal sets them, for a text
    // written as html; null for a text in one font. Crystal draws each line's baseline its own
    // font's ascent below the line's top (see FirstBaselineTwips), lower than the engine by an
    // amount that goes with the font (BaselineDropTwips), and the box's top padding can make up
    // only the first line's, FirstDropTwips. Where the font changes, the difference goes into the
    // height of the line before it, if that paragraph is one line: an empty one, or one that
    // fits across the box. A notice's 14pt title over paragraphs in 11pt stands 4.7pt lower than
    // the engine sets it and they 3.8pt, so the title's line is 0.9pt less tall. LineHeights are
    // in points, by the paragraph's start, and StepTwips is what they add up to. The fonts of one
    // line stand on one baseline in Crystal, as far down as the deepest of their ascents, where
    // the engine takes the largest font's: a script's ascent is a third more than Arial's.
    //
    // Main is the format most of the text is in, MainPitch its pitch, and ExtraTwips what the
    // paragraphs known to be one line add to lines all set at it, for the count of the lines
    // that print (WriteObjectStyle).
    private FontChanges? FontChangesOf(TextObject text, ObjectFormat fmt)
    {
        if (fmt.FontSize is not double || text.Runs.Where(r => !string.IsNullOrWhiteSpace(r.Text))
                .Select(r => (r.FontName?.ToLowerInvariant(), r.FontSize)).Distinct().Count() < 2
            || string.Concat(text.Runs.Select(r => r.Text)) is var all && all != text.Text)
            return null;
        ObjectFormat FormatOf(TextRun run) => fmt with
        {
            FontName = run.FontName ?? fmt.FontName, FontSize = run.FontSize ?? fmt.FontSize,
            Bold = false, Italic = false, MainRun = null, IsTextObject = true,
        };
        var runAt = text.Runs.SelectMany(r => Enumerable.Repeat(r, r.Text.Length)).ToList();
        // A text whose paragraphs are all alike has them by its line breaks.
        var starts = text.Paragraphs.Count > 0 ? text.Paragraphs.Select(p => (p.Start, p.LineSpacing)).ToList()
            : [(0, fmt.LineSpacing), .. Enumerable.Range(1, all.Length - 1).Where(i => all[i - 1] == '\n').Select(i => (i, fmt.LineSpacing))];
        // One whose lines' ends are written (WithTabbedLines) has each line known to be one, and
        // counted so: a list of notes with two lines in a larger font lost its last line.
        bool ended = _linesEnded.Contains(text);
        if (ended)
            starts = [.. Enumerable.Range(0, all.Length).Where(i => i == 0 || all[i - 1] == '\n')
                .Select(i => (i, starts.LastOrDefault(s => s.Item1 <= i, starts[0]).Item2))];
        int? Baseline(ObjectFormat of) => FirstBaselineTwips(of.FontName!, of.FontSize!.Value, false, false, true, _measureDpi);
        var paragraphs = new List<(int Start, bool OneLine, int Letters, ObjectFormat Format, double Pitch, int Drop)>();
        for (int i = 0; i < starts.Count; i++)
        {
            int start = starts[i].Start;
            int end = i + 1 < starts.Count ? starts[i + 1].Start : all.Length;
            string line = all[start..end].TrimEnd('\n');
            bool empty = line.Length == 0;
            // An empty line is in the font of the line break that opens it.
            if (empty && start == 0)
                return null;
            // A paragraph of one line is set by its largest font; one of more, by the font most of it is in.
            var runs = empty ? [runAt[start - 1]] : runAt.GetRange(start, line.Length);
            bool oneLine = empty || ended || !line.Contains('\n') && runs.Distinct()
                .All(r => FitsOnOneLine(line, FormatOf(r) with { Bold = r.Bold, Italic = r.Italic }, text.Bounds.Width));
            var format = FormatOf(oneLine ? runs.MaxBy(r => r.FontSize ?? fmt.FontSize)!
                : runs.GroupBy(r => r).MaxBy(g => g.Count())!.Key);
            if (format.FontSize is not double size || LinePitchPoints(format, size) is not double pitch)
                return null;
            int drop = BaselineDropTwips(format);
            if (oneLine && Baseline(format) is int own)
                drop += Math.Max(0, runs.Distinct().Select(FormatOf).Where(f => f is { FontName: not null, FontSize: not null })
                    .Max(f => Baseline(f) ?? 0) - own);
            paragraphs.Add((start, oneLine, line.Length, format, pitch * starts[i].LineSpacing, drop));
        }
        var main = paragraphs.GroupBy(p => (p.Format.FontName?.ToLowerInvariant(), p.Format.FontSize))
            .MaxBy(g => g.Sum(p => p.Letters))!.First();
        var heights = new Dictionary<int, double>();
        int first = paragraphs[0].Drop, made = 0;
        double extra = 0;
        for (int i = 0; i < paragraphs.Count; i++)
        {
            var p = paragraphs[i];
            if (!p.OneLine)
                continue;
            int step = i + 1 < paragraphs.Count ? paragraphs[i + 1].Drop - first - made : 0;
            if (step != 0)
                heights[p.Start] = p.Pitch + step / 20.0;
            made += step;
            extra += (p.Pitch - main.Pitch) * 20;
        }
        return new FontChanges(heights, first, made, main.Format, main.Pitch, extra);
    }

    // A paragraph spaced apart from the text it is in, as the style of its <div>: its line
    // height at its own spacing. The box's lines are set at the spacing of the text's first
    // paragraph, and Crystal spaces each on its own: a tender notice's paragraphs at 1.1 under
    // a title at 1.0 ran 1.4pt a line closer than Crystal's, a line short by the foot.
    // The pitch is the box's, in its upright style, as its LineHeight is.
    private string ParagraphLineHeight(TextParagraph paragraph, ObjectFormat fmt) =>
        paragraph.LineSpacing != fmt.LineSpacing && fmt.FontSize is double size
            && LinePitchPoints(fmt with { Bold = false, Italic = false }, size) is double pitch
            ? $";line-height:{(pitch * paragraph.LineSpacing).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}pt"
            : "";

    // The em of a run in the text's own font and size, as an html style, where its weight or
    // slant gives it another em than the text is set at; null otherwise. Crystal draws each run at the em GDI
    // gives its own weight and slant, as it does a field in that style: a notice's bold line in
    // Arial 12, whose bold em is 10.5pt against 10.75pt upright, printed 2.4% narrower than the
    // same line drawn at the upright em, and a bold date beside it the same. The text is set at
    // the upright em whatever the object's own style, so a bold object's bold runs say theirs too.
    private static string? StyledEm(TextRun run, ObjectFormat fmt) =>
        fmt.FontSize is double size && EmPointsFor(fmt.FontName, size, run.Bold, run.Italic) is var own
        && Math.Abs(own - EmPointsFor(fmt.FontName, size)) > 0.0005
            ? $"font-size:{WrittenPoints(own).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}pt" : null;

    // The pitch of a bold or italic run in the text's own font and size, where its style sets
    // lines further apart than the upright one the box's lines are set at; null otherwise.
    // Crystal sets each line at the pitch of the tallest style on it: an 11pt Arial tender
    // form for the screen, 17 pixels a line upright and 18 bold, set its lines at 1.1 that
    // hold bold words 14.85pt apart and the rest 14.03pt.
    private double? TallerStyledPitch(TextRun run, ObjectFormat fmt) =>
        (run.Bold || run.Italic) && fmt.FontSize is double size
        && LinePitchPoints(fmt with { Bold = run.Bold, Italic = run.Italic }, size) is double styled
        && LinePitchPoints(fmt with { Bold = false, Italic = false }, size) is double upright
        && styled > upright
            ? styled : null;

    // The format a text object written as html is set in: its own, in the font of the first
    // run that prints, as the first line is drawn in it. Runs in another font or size carry
    // their own (RunFontStyle).
    private static ObjectFormat? HtmlBaseFormat(TextObject text) =>
        text.Format is not { } fmt ? null
        : text.Runs.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Text) && r.FontSize is not null) is { } first
            ? fmt with { FontName = first.FontName ?? fmt.FontName, FontSize = first.FontSize }
            : fmt;

    // The html style of a run in another font or size than the text it is in: its family, its
    // em in its own weight and slant (EmPointsFor) and Crystal's pitch for its lines
    // (LinePitchPoints); null for a run in the text's own font. The pitch is at the spacing of
    // the paragraph the run is in, the text's by default.
    private string? RunFontStyle(TextRun run, ObjectFormat fmt, double? spacing = null)
    {
        string? family = run.FontName ?? fmt.FontName;
        double? size = run.FontSize ?? fmt.FontSize;
        if (size is not double points || string.Equals(family, fmt.FontName, StringComparison.OrdinalIgnoreCase) && points == fmt.FontSize)
            return null;
        var runFormat = fmt with { FontName = family, FontSize = points, Bold = false, Italic = false };
        string style = $"font-family:{family};font-size:{EmPointsFor(family, points, run.Bold, run.Italic):0.###}pt";
        if (LinePitchPoints(runFormat, points) is double pitch)
            style += $";line-height:{pitch * (spacing ?? fmt.LineSpacing):0.###}pt";
        return style;
    }

    // Whether the paragraphs of a text object that print are aligned apart. A justified one
    // counts as at the left where each prints on one line, or where the box is justified and
    // only the justified ones are longer: such text stays plain, and one line looks the same
    // either way. Otherwise the two are set apart, or a letter's paragraph at the left was
    // spread to the right edge where Crystal leaves it ragged, and one justified under a
    // heading at the left was left ragged. Paragraphs of which one is indented are set apart
    // too: a textbox has no indent, so a bullet's lines all started under the bullet, and a
    // paragraph indented at both sides ran the box's full width.
    private static bool AlignsParagraphsApart(TextObject text) =>
        PrintingParagraphs(text.Text, text.Paragraphs).Any(p => p.Indented)
        || PrintingParagraphs(text.Text, text.Paragraphs).Select(p => p.LineSpacing).Distinct().Count() > 1
        || PrintingParagraphs(text.Text, text.Paragraphs).Select(p => p.Alignment is HorizontalAlignment.Default or HorizontalAlignment.Justify ? HorizontalAlignment.Left : p.Alignment)
            .Distinct().Count() > 1
        || PrintingParagraphs(text.Text, text.Paragraphs).Select(p => p.Alignment is HorizontalAlignment.Justify).Distinct().Count() > 1
            && PrintingParagraphs(text.Text, text.Paragraphs).Any(p =>
                (p.Alignment is HorizontalAlignment.Justify) != (text.Format?.HAlign is HorizontalAlignment.Justify) && RunsOn(text, p));

    // Whether a paragraph is longer than its text object is wide without what its fields hold,
    // and so prints on more than one line.
    private static bool RunsOn(TextObject text, TextParagraph paragraph)
    {
        int end = text.Text.IndexOf('\n', paragraph.Start);
        string own = System.Text.RegularExpressions.Regex.Replace(
            text.Text[paragraph.Start..(end < 0 ? text.Text.Length : end)], @"\{[^{}]*\}", "");
        return RunsFormat(text) is { FontName: { } family, FontSize: double size } fmt
            && TextWidths.Points(family, size, fmt.Bold, fmt.Italic, own) * 20 > text.Bounds.Width;
    }

    // Whether a paragraph's text is field references and nothing else that prints.
    private static bool HoldsOnlyFields(string paragraph) =>
        paragraph.Contains('{')
        && string.IsNullOrWhiteSpace(System.Text.RegularExpressions.Regex.Replace(paragraph, @"\{[^{}]*\}", ""));

    // A paragraph's indents as the style of its <div>: its margins from the box's edges and
    // its first line's indent from the left one, which the engine sets its lines by. A tab on
    // a first line that hangs left of the margin stops at the margin, so a bullet's text
    // starts where the lines under it do.
    private static string HtmlIndents(TextParagraph paragraph) =>
        (paragraph.LeftIndentTwips != 0 ? $";margin-left:{paragraph.LeftIndentTwips / 20.0:0.##}pt" : "")
        + (paragraph.RightIndentTwips != 0 ? $";margin-right:{paragraph.RightIndentTwips / 20.0:0.##}pt" : "")
        + (paragraph.FirstLineIndentTwips != 0 ? $";text-indent:{paragraph.FirstLineIndentTwips / 20.0:0.##}pt" : "");

    private static string HtmlTextAlign(HorizontalAlignment align) => align switch
    {
        HorizontalAlignment.Center => "center",
        HorizontalAlignment.Right => "right",
        HorizontalAlignment.Justify => "justify",
        _ => "left",
    };

    // A field's value inside html text: its own &, < and > as text, and its line breaks (CR
    // LF, CR or LF, as in plain text) as <br>. Taken as html, an address joined over several
    // lines printed on one, and a "<" in a name began a tag. Spaces in a row are kept, each
    // second one &nbsp;, as plain text keeps them: html folded the spaces between an
    // address's parts to one.
    private static string HtmlValue(string expr) =>
        $"Replace(Replace(Replace(Replace(Replace(Replace(Replace(CStr({expr}), \"&\", \"&amp;\"), \"<\", \"&lt;\"), \">\", \"&gt;\"), Chr(13) & Chr(10), \"<br>\"), Chr(13), \"<br>\"), Chr(10), \"<br>\"), \"  \", \" &nbsp;\")";

    // A field Crystal interprets as html drops a paragraph that holds nothing but a space, and
    // sets one that holds text on lines of its own, with no blank line before or after it, as it
    // sets a division: "Name<p> </p>Street" prints "NameStreet" on one line, and "a<p>b</p>c"
    // prints a, b and c on three. The engine set each paragraph a blank line below what came
    // before it, so a statement's address ran down the page with a gap under every line where
    // Crystal prints it on one. The value is handed to the engine with the empty paragraphs
    // taken out and the others as divisions. "<p>&nbsp;</p>" holds text, and stays a line. Only
    // a value that is text can hold a tag: a number or date keeps its type and its format, and
    // a null string is still nothing (Replace gives "" for it).
    private static readonly (string Find, string With)[] HtmlParagraphsAsCrystalSetsThem =
    [
        ("<p> </p>", ""), ("<P> </P>", ""), ("<p></p>", ""), ("<P></P>", ""),
        ("<p>", "<div>"), ("<P>", "<div>"), ("<p ", "<div "), ("<P ", "<div "), ("</p>", "</div>"), ("</P>", "</div>"),
    ];

    private static string HtmlParagraphsAsCrystal(string value, ObjectFormat? format, bool holdsText)
    {
        if (!holdsText || format is not { InterpretsHtml: true, IsTextObject: false, FormatString: null } || value is not ['=', .. var expr])
            return value;
        foreach (var (find, with) in HtmlParagraphsAsCrystalSetsThem)
            expr = $"Replace({expr}, \"{find}\", \"{with}\")";
        return "=" + expr;
    }

    // Whether a line of text in this font fits across a box without breaking. Each piece
    // LinesByFont makes is as tall as its lines, so a paragraph that wraps must stay whole:
    // a letter's body, split, lost every line past the first of each paragraph.
    //
    // The line is measured as the engine measures it where it breaks lines: in the font's
    // advance widths (TextWidths), at the em it is drawn at, against the box less the padding
    // that makes it break where Crystal breaks (LineBreakInset). A field's value is not known
    // here, so its reference counts as written, longer than most values, and a tab as a full
    // half inch. For a font or a character TextWidths does not hold, the width is taken
    // generously instead: capitals and figures at 0.62 of the size and other letters at 0.5,
    // a tenth more for bold, against nine tenths of the box.
    private bool FitsOnOneLine(string line, ObjectFormat fmt, int boxTwips)
    {
        line = line.TrimEnd(' ');
        if (fmt.FontSize is not double size)
            return false;
        if (TextWidths.Points(fmt.FontName, EmPointsFor(fmt.FontName, size, fmt.Bold, fmt.Italic),
                fmt.Bold, fmt.Italic, line.Replace("\t", "")) is double points)
        {
            var inset = LineBreakInset(fmt, boxTwips);
            return points * 20 + line.Count(c => c == '\t') * 720 <= boxTwips - inset.Left - inset.Right;
        }
        return line.Sum(c => char.IsUpper(c) || char.IsDigit(c) ? 0.62 : 0.5) * size * 20 * (fmt.Bold ? 1.1 : 1.0)
            <= boxTwips * 0.9;
    }

    // Whether a text object that may not grow is in a box that holds one line (see
    // CrystalLinesIn). Crystal does not break such a text into lines at all: it sets it on
    // the one line and cuts it off at the box's edge, as it does a field's value. Through
    // the runtime, a label of three words in a box 12pt tall printed its first two and most
    // of the third on its line, where the same label 24pt tall broke after the second word;
    // broken where a taller box breaks it, the one line printed the first two words alone.
    private bool HoldsOneLineOnly(TextObject text) =>
        text.Format is { CanGrow: false, FontSize: double size } fmt
        && LinePitchPoints(fmt, size) is double pitch
        && CrystalLinesIn(text.Bounds.Height, pitch * fmt.LineSpacing * 20) == 1;

    // Whether a line typed in several runs fits across its box, each run measured
    // in its own font at the size Crystal measures in, its point size. Such a text is written as
    // html in a box of one line too, so that each run prints in its own font: a motto's first
    // word in 36pt Arial before the rest in a script printed in the script. One that does not
    // fit is cut at the box's edge in Crystal, where html would break it and print nothing of the
    // rest, and stays plain text, and so does one with a field in it, whose value may not fit. A
    // font whose widths are not held is counted as wide capitals at the em it is drawn in, far
    // under its size in a script.
    private bool RunsFitOnOneLine(TextObject text)
    {
        if (text.Runs.Count < 2 || text.Text.AsSpan().IndexOfAny('{', '\n') >= 0)
            return false;
        double line = 0;
        foreach (var run in text.Runs)
        {
            string family = run.FontName ?? text.Format?.FontName ?? "Arial";
            double size = run.FontSize ?? text.Format?.FontSize ?? 10;
            line += (TextWidths.Points(family, size, run.Bold, run.Italic, run.Text.Replace("\t", ""))
                    ?? run.Text.Length * EmPointsFor(family, size, run.Bold, run.Italic) * 0.62) + run.Text.Count(c => c == '\t') * 36;
        }
        return line * 20 <= text.Bounds.Width;
    }

    // The text a text object prints. One set on one line (HoldsOneLineOnly) is cut where
    // Crystal cuts it: Crystal lays the line out in the widths it measures lines with (see
    // LineBreakInset), keeps each character that starts within the box and drops the rest
    // whole, and only then aligns what it kept. Through the runtime, an 8pt bold label
    // "Account # :" right-aligned in a box 42pt wide prints "Account #" against the box's
    // right edge, its colon dropped, where this engine, measuring the narrower font it
    // draws, fitted the whole label and printed it shifted left by the colon; a plain
    // "Total Amount Owing" loses one letter at a time as its box narrows. Text holding a
    // field or a tab is left whole, as are characters the width tables do not hold.
    private string PrintedText(TextObject text)
    {
        if (!HoldsOneLineOnly(text) || text.Text.Contains('{') || text.Text.Contains('\t')
            || text.Format is not { FontName: string family, FontSize: double size } fmt)
            return text.Text;
        int dpi = _measureDpi;
        int ppem = (int)Math.Round(size * dpi / 72, MidpointRounding.AwayFromZero);
        int boxPixels = (int)Math.Round(text.Bounds.Width * dpi / 1440.0, MidpointRounding.AwayFromZero);
        var lines = text.Text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            int keep = line.Length;
            for (int end = 1; end < line.Length; end++)
            {
                if (line[end] == '\r')
                    break;
                if (LinePixels(family, fmt.Bold, fmt.Italic, ppem, dpi, line[..end]) is not int before)
                {
                    keep = line.Length;
                    break;
                }
                // A character starts where the text before it ends, moved by its kerning with
                // the character before it.
                if (before + GdiKerning.MeasuredPixels(family, fmt.Bold, fmt.Italic, ppem, line[end - 1], line[end]) > boxPixels)
                {
                    keep = end;
                    break;
                }
            }
            if (keep < line.Length)
                lines[i] = line[..keep].TrimEnd(' ') + (line.EndsWith('\r') ? "\r" : "");
        }
        return string.Join('\n', lines);
    }

    // The text with its lines' ends written in where the room alone would not make them: a
    // no-break space between words that go to the next line together, or a line break (LinesOf).
    private static string WithLineEnds(string text, CrystalLines.Result? lines)
    {
        if (lines is null || lines.Joined.Count + lines.Broken.Count == 0)
            return text;
        var written = text.ToCharArray();
        foreach (int at in lines.Joined)
            written[at] = '\u00A0';
        foreach (int at in lines.Broken)
            written[at] = '\n';
        return new string(written);
    }

    // A line's width in whole pixels as Crystal measures it at dpi: GDI's hinted advances
    // with the font's pair kerning (GdiAdvances.KernedPixels), at the screen's 96 dpi or a
    // printer's resolution alike. Through the runtime, a row of capital Ws in Arial 8pt, printed on
    // a 600 dpi printer, gains its ninth W in a box 528 pixels wide: eight of GDI's hinted Ws
    // at 67 pixels to the em, 66 pixels each where the design width is 63. A printer em the
    // table does not reach takes the design advances each rounded to the pixel. Null where
    // the tables do not hold the font or a character.
    internal static int? LinePixels(string family, bool bold, bool italic, int ppem, int dpi, string line)
    {
        int? hinted = GdiAdvances.KernedPixels(family, bold, italic, ppem, line);
        if (hinted is not null || dpi == 96)
            return hinted;
        int px = 0;
        foreach (char c in line)
        {
            if (TextWidths.Units(family, bold, italic, c) is not int units)
                return null;
            px += (int)Math.Round(units * ppem / 2048.0, MidpointRounding.AwayFromZero);
        }
        return px + GdiKerning.MeasuredPixels(family, bold, italic, ppem, line);
    }

    // The line-break padding for a table cell holding obj, whose text the cell gives
    // roomTwips across, or the object's own width where the cell frames it. A plain cell's
    // text has its column's width less the padding that puts it inside the object, and a
    // column is not always as wide as the object it holds; Crystal breaks against the
    // object, so the padding takes whatever room the cell gives down to Crystal's.
    private CellInset TableCellLineBreak(ReportObject? obj, ReportDefinition report, int? roomTwips = null) =>
        obj is not null && BreaksIntoLines(obj, report)
            ? LineBreakInset(obj.Format, obj.Bounds.Width, roomTwips)
            : default;

    // Whether a placed field prints text: a column, formula, parameter or running total of
    // type String, and not a summary of one.
    private static bool IsStringField(FieldObject field, ReportDefinition? report) =>
        FieldDataType(field, report) == "String";

    // The type of what a placed field prints, as IsStringField reads it; null for a summary
    // or a field not found.
    private static string? FieldDataType(FieldObject field, ReportDefinition? report)
    {
        if (report is null || field.SummaryFunction is not null)
            return null;
        string bare = NormalizeFieldName(field.FieldName).TrimStart('?');
        string column = NormalizeFieldName(FieldNaming.WithoutTable(field.FieldName)).TrimStart('?');
        bool own = OwnColumn(field.TableName, field.FieldName) is not null;
        return report.Fields.FirstOrDefault(f => f switch
        {
            DatabaseField db => string.Equals(db.ColumnName, column, StringComparison.OrdinalIgnoreCase)
                && (!own || string.Equals(db.TableName, field.TableName, StringComparison.OrdinalIgnoreCase)),
            ParameterField p => string.Equals(p.Name.TrimStart('?'), bare, StringComparison.OrdinalIgnoreCase),
            _ => string.Equals(FieldKey(f), bare, StringComparison.OrdinalIgnoreCase),
        }) switch
        {
            DatabaseField db => db.DataType,
            FormulaField fo => fo.ResultType,
            ParameterField p => p.DataType,
            RunningTotalField rt => rt.DataType,
            _ => null,
        };
    }

    // leftOffsetTwips is where the container's own left edge sits on the page. Object
    // bounds are absolute, and a free-form container is normally at the page's left edge,
    // so it is zero everywhere except inside a table band - see WriteTableFreeFormRow.
    //
    // Clamped at zero because RDL has no negative Left: an object left of the table's
    // first column cannot be expressed inside it, and the table's own edge is the closest
    // place there is, which is where it lands today anyway.
    // A free-form body section's background: a Rectangle as wide as the page body and as
    // tall as the section, written before the section's objects so they draw over it.
    // Free-form sections take their objects' positions from the top of the body, which is
    // where this sits too.
    // A frame: the object's border edges and width, and nothing else. Nothing when it has none.
    // A line's or box's stroke, from its border record (RptParser.ExtractBorders): the style
    // code (a line's on its top edge), colour and width. A shape the file gives no record
    // keeps the solid black 1pt it always drew. A width of 0 is Crystal's hairline, drawn at
    // the thinnest width RDL allows.
    // The width WriteShapeBorder gives a line or box: the one recorded, at least a quarter
    // point, or the engine's own 1pt where the object records nothing of its border.
    private static int LineWidthTwips(ObjectFormat fmt) =>
        DescribesBorder(fmt) ? Math.Max(5, fmt.BorderWidthTwips) : 20;

    // Whether a line or box records anything of its border; one that does not is drawn solid.
    private static bool DescribesBorder(ObjectFormat fmt) =>
        fmt.BorderLeft != 0 || fmt.BorderRight != 0 || fmt.BorderTop != 0 || fmt.BorderBottom != 0
        || fmt.BackColor is not null || fmt.BorderWidthTwips != 0;

    // Crystal draws a box's lines inside its bounds, their outer edges on them, where the
    // engine centres a border on its item's edge: the Rectangle is drawn in by half a line
    // on every side. A piece's open side has no line and stays where it meets the next.
    private static ObjectBounds InsideItsLines(ObjectFormat fmt, ObjectBounds bounds, bool openTop, bool openBottom)
    {
        int half = !DescribesBorder(fmt) || fmt.BorderTop != 0 ? LineWidthTwips(fmt) / 2 : 0;
        half = Math.Max(0, Math.Min(half, Math.Min(bounds.Width, bounds.Height) / 2 - 1));
        int topHalf = openTop ? 0 : half, bottomHalf = openBottom ? 0 : half;
        return new(bounds.Left + half, bounds.Top + topHalf, bounds.Width - 2 * half, bounds.Height - topHalf - bottomHalf);
    }

    private static void WriteShapeBorder(XmlWriter w, ObjectFormat fmt, byte styleCode,
        bool openTop = false, bool openBottom = false)
    {
        bool described = DescribesBorder(fmt);
        w.WriteStartElement("BorderStyle", RdlNs);
        w.WriteElementString("Default", RdlNs, !described ? "Solid" : styleCode == 0 ? "None" : RdlBorderStyle(styleCode));
        // A piece of a box drawn across sections has no edge where it meets the next piece.
        if (openTop) w.WriteElementString("Top", RdlNs, "None");
        if (openBottom) w.WriteElementString("Bottom", RdlNs, "None");
        w.WriteEndElement();
        if (fmt.BorderColor is { } color)
        {
            w.WriteStartElement("BorderColor", RdlNs);
            w.WriteElementString("Default", RdlNs, color);
            w.WriteEndElement();
        }
        if (described)
        {
            w.WriteStartElement("BorderWidth", RdlNs);
            w.WriteElementString("Default", RdlNs, $"{Math.Max(0.25, fmt.BorderWidthTwips / 20.0):0.##}pt");
            w.WriteEndElement();
        }
    }

    private static void WriteFrameStyle(XmlWriter w, ObjectFormat fmt)
    {
        if (fmt.BorderLeft == 0 && fmt.BorderRight == 0 && fmt.BorderTop == 0 && fmt.BorderBottom == 0)
            return;
        w.WriteStartElement("Style", RdlNs);
        w.WriteStartElement("BorderStyle", RdlNs);
        if (fmt.BorderLeft != 0) w.WriteElementString("Left", RdlNs, RdlBorderStyle(fmt.BorderLeft));
        if (fmt.BorderRight != 0) w.WriteElementString("Right", RdlNs, RdlBorderStyle(fmt.BorderRight));
        if (fmt.BorderTop != 0) w.WriteElementString("Top", RdlNs, RdlBorderStyle(fmt.BorderTop));
        if (fmt.BorderBottom != 0) w.WriteElementString("Bottom", RdlNs, RdlBorderStyle(fmt.BorderBottom));
        w.WriteEndElement();
        // In its own colour: a work order's subreports are each framed in white, which shows
        // nothing on the page, and drawn in the default black they boxed every one.
        if (fmt.BorderColor is { } color)
        {
            w.WriteStartElement("BorderColor", RdlNs);
            w.WriteElementString("Default", RdlNs, color);
            w.WriteEndElement();
        }
        WriteBorderWidth(w, fmt);
        w.WriteEndElement(); // Style
    }

    private void WriteSectionBackdrop(XmlWriter w, ReportDefinition report, Section section, int topTwips = 0)
    {
        int bodyWidth = report.Page.WidthTwips - report.Page.LeftMarginTwips - report.Page.RightMarginTwips;
        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", SanitizeName($"Backdrop_{section.Type}_{++_textboxCounter}"));
        w.WriteElementString("Top", RdlNs, TwipsToRdl(topTwips));
        w.WriteElementString("Left", RdlNs, TwipsToRdl(0));
        w.WriteElementString("Width", RdlNs, TwipsToRdl(Math.Max(1, bodyWidth)));
        w.WriteElementString("Height", RdlNs, TwipsToRdl(section.HeightTwips));
        WriteItemVisibility(w, TranspileSuppressFormula(section.SuppressFormula, report) ?? (section.Suppress ? "true" : null));
        WriteBackgroundStyle(w, section.BackColor);
        w.WriteEndElement(); // Rectangle
    }

    // A section written as one positioned Rectangle in the Body, its objects inside at their
    // own positions, which RDL takes relative to the Rectangle. Its width is the section's
    // rightmost object, since a band in the Body has no table column to take one from.
    private void WriteBandRectangle(XmlWriter w, Section section, ReportDefinition report, int topTwips)
    {
        int width = section.Objects.Max(o => o.Bounds.Left + o.Bounds.Width);
        int height = Math.Max(section.HeightTwips, section.Objects.Max(o => o.Bounds.Top + o.Bounds.Height));
        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", SanitizeName($"Band_{section.Type}_{++_textboxCounter}"));
        w.WriteElementString("Top", RdlNs, TwipsToRdl(topTwips));
        w.WriteElementString("Left", RdlNs, TwipsToRdl(0));
        w.WriteElementString("Width", RdlNs, TwipsToRdl(width));
        w.WriteElementString("Height", RdlNs, TwipsToRdl(height));
        WriteBackgroundStyle(w, section.BackColor);
        // A Details section printed once starts and ends its page as it asks: a form's later
        // sections, each set to start a new page, printed under the first on page one.
        if (section.Type == SectionType.Details)
        {
            if (section.NewPageBefore && section.NewPageBeforeFormula is null || _startsPage.Contains(section))
                w.WriteElementString("PageBreakAtStart", RdlNs, "true");
            if (section.NewPageAfter && section.NewPageAfterFormula is null)
                w.WriteElementString("PageBreakAtEnd", RdlNs, "true");
        }
        w.WriteStartElement("ReportItems", RdlNs);
        WriteFreeFormObjects(w, section, report);
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement(); // Rectangle
    }

    private void WriteObjectPosition(XmlWriter w, ObjectBounds bounds, int leftOffsetTwips = 0, int topOffsetTwips = 0,
        string? zIndex = null)
    {
        w.WriteElementString("Top", RdlNs, TwipsToRdl(bounds.Top + topOffsetTwips));
        w.WriteElementString("Left", RdlNs, TwipsToRdl(Math.Max(0, bounds.Left - leftOffsetTwips)));
        w.WriteElementString("Width", RdlNs, TwipsToRdl(bounds.Width));
        w.WriteElementString("Height", RdlNs, TwipsToRdl(bounds.Height));
        // An object of a section drawn beneath the ones after it is drawn beneath them too.
        if ((zIndex ?? (_writingBeneath ? "-1" : null)) is { } z)
            w.WriteElementString("ZIndex", RdlNs, z);
    }

    // Something in the report, or in a subreport of it, has a dashed line or border, or a Line Style
    // formula that may give one. The engine takes a subreport's dashes from the report it prints in.
    private static bool MayDrawDashes(ReportDefinition report) =>
        report.Sections.Any(s => s.Objects.Any(o =>
            o.Format is { } f && (f.BorderLeft == DashedLine || f.BorderRight == DashedLine || f.BorderTop == DashedLine
                || f.BorderBottom == DashedLine || f.BorderTopFormula is not null || f.BorderBottomFormula is not null)
            || o is SubreportObject { Report: { } sub } && MayDrawDashes(sub)));

    // Some section of the report or of a subreport in it has a background colour.
    private static bool HasSectionBackground(ReportDefinition report) =>
        report.Sections.Any(s => s.BackColor is not null || !string.IsNullOrWhiteSpace(s.BackColorFormula)
            || s.Objects.OfType<SubreportObject>().Any(o => o.Report is { } sub && HasSectionBackground(sub)));

    private void WritePageHeader(XmlWriter w, ReportDefinition report, List<Section> consumedByTable)
    {
        var sections = report.Sections.Where(s => s.Type == SectionType.PageHeader && !consumedByTable.Contains(s)).ToList();
        if (sections.Count > 1)
        {
            WriteStackedPageBand(w, report, "PageHeader", sections);
            return;
        }
        var section = sections.FirstOrDefault();
        // An empty one is not written: on page 1 it is a gap below the report headers, which
        // the Body leaves (see EmptyPageHeaderTwips), and an RDL page header would put it above
        // them instead, as the engine reserves a page header's height at the top of every page.
        if (section is null || !HasRenderableContent(section)) return;

        w.WriteStartElement("PageHeader", RdlNs);
        w.WriteElementString("Height", RdlNs, TwipsToRdl(section.HeightTwips));
        w.WriteElementString("PrintOnFirstPage", RdlNs, "true");
        w.WriteElementString("PrintOnLastPage", RdlNs, "true");
        WriteBackgroundStyle(w, section.BackColor);
        w.WriteStartElement("ReportItems", RdlNs);
        WriteFreeFormObjects(w, section, report);
        w.WriteEndElement();
        w.WriteEndElement();
    }

    /// <summary>
    /// The height of a page header with nothing in it, which on page 1 Crystal prints below
    /// the report headers, as it does every page header: the pct_base probes' report and page
    /// headers are both 600 twips and empty, and their groups printed 30pt above Crystal's,
    /// below the report headers only. With several page headers it is the height of those not
    /// suppressed, when none of them holds anything: a statement whose first page header is
    /// suppressed and whose second is an empty 1365-twip spacer printed everything 0.95in
    /// above Crystal's. 0 when a page header that prints holds something (it is an RDL page
    /// header), may be suppressed by a formula, or is printed in the Body already.
    /// </summary>
    private int EmptyPageHeaderTwips(ReportDefinition report, IEnumerable<Section> consumed)
    {
        var headers = report.Sections.Where(s => s.Type == SectionType.PageHeader).ToList();
        // One suppressed outright, by its checkbox and no formula, is neither drawn nor spaced.
        bool Suppressed(Section s) => s.Suppress
            && string.IsNullOrWhiteSpace(System.Text.RegularExpressions.Regex.Replace(s.SuppressFormula ?? "", @"//[^\r\n]*", ""));
        var shown = headers.Where(s => !Suppressed(s)).ToList();
        if (shown.Any(consumed.Contains)
            || shown.Any(s => !SuppressFormulaIsAlwaysFalse(s)
                              && (s.Suppress || !string.IsNullOrWhiteSpace(s.SuppressFormula))
                           || HasRenderableContent(s)))
            return 0;
        return shown.Sum(s => Math.Max(0, s.HeightTwips));
    }

    /// <summary>
    /// Whether a section's suppress formula can only answer False: its last statement is the
    /// constant, or assigns it to a variable. The formula decides, whatever the Suppress box
    /// says, so the section always prints: a register's empty page header, its box ticked and
    /// its formula there only to set a shared variable to False, keeps its 11pt at the top of
    /// Crystal's page.
    /// </summary>
    internal static bool SuppressFormulaIsAlwaysFalse(Section section)
    {
        string formula = System.Text.RegularExpressions.Regex.Replace(section.SuppressFormula ?? "", @"//[^\r\n]*", "");
        string? last = formula.Split(';').Select(s => s.Trim()).LastOrDefault(s => s.Length > 0);
        return last is not null && System.Text.RegularExpressions.Regex.IsMatch(last,
            @"^(?:(?:(?:Shared|Global|Local)\s+)?(?:BooleanVar\s+)?[A-Za-z_][A-Za-z0-9_]*\s*:=\s*)?False$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private void WritePageFooter(XmlWriter w, ReportDefinition report, List<Section> consumedByTable)
    {
        var sections = report.Sections.Where(s => s.Type == SectionType.PageFooter && !consumedByTable.Contains(s)).ToList();
        if (sections.Count > 1)
        {
            WriteStackedPageBand(w, report, "PageFooter", sections);
            return;
        }
        var section = sections.FirstOrDefault();
        if (section is null) return;

        // An empty page footer still takes its height off every page. TenPct-DiscountDays'
        // is 30pt with nothing in it, and Crystal breaks its first page 30pt above the bottom
        // margin - the last row ends at 748.6pt, 792 - 12 - 30 = 750 - where leaving the
        // footer out let ours run on to the margin and take three more rows, moving every
        // page after it. So an empty footer is written with its height and no ReportItems,
        // which RDL allows and the engine requires: an empty ReportItems is fatal (see
        // HasRenderableContent). So does one that keeps its room though suppressed
        // (SuppressedPageFooterKeepsItsRoom). Any other suppressed one is left out, with what it
        // holds: written with its objects hidden it still took its height, and a listing whose
        // suppressed footer holds a page number broke its pages that much above Crystal's.
        if (SuppressedOutright(section)) return;
        bool hasContent = HasRenderableContent(section);
        bool takesRoom = SuppressedPageFooterKeepsItsRoom(section)
            || (!section.Suppress && section.SuppressFormula is null);
        if (!hasContent && (!takesRoom || section.HeightTwips <= 0))
            return;

        w.WriteStartElement("PageFooter", RdlNs);
        w.WriteElementString("Height", RdlNs, TwipsToRdl(section.HeightTwips));
        w.WriteElementString("PrintOnFirstPage", RdlNs, "true");
        w.WriteElementString("PrintOnLastPage", RdlNs, "true");
        WriteBackgroundStyle(w, section.BackColor);
        if (hasContent)
        {
            w.WriteStartElement("ReportItems", RdlNs);
            WriteFreeFormObjects(w, section, report);
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    // Whether a suppressed page footer still takes its height off every page: one with its
    // Suppress box ticked and a suppress formula that is more than comments. Crystal breaks
    // such an invoice's first page the footer's 92.4pt above the bottom margin, the footer
    // suppressed on it; measured on ten reports, each of which a record too many fitted on
    // the page without the room. One suppressed by the box alone (its formula only a comment)
    // takes no room: three reports whose footer block printed that much too high with it.
    // One with a formula and the box clear is left as it was, without room: the one such
    // report measured fits a group's footers on its page only so.
    private static bool SuppressedPageFooterKeepsItsRoom(Section section) =>
        section.Type == SectionType.PageFooter && section.Suppress && !SuppressedOutright(section);

    // Suppressed by the box alone, with no formula or one that is only comments.
    private static bool SuppressedOutright(Section section) =>
        section.Suppress && string.IsNullOrWhiteSpace(
            System.Text.RegularExpressions.Regex.Replace(section.SuppressFormula ?? "", @"//[^\r\n]*", ""));

    /// <summary>
    /// A page header or footer of several sections, as one RDL band with each section's
    /// objects below the ones before it. Only the first was written: StatementOfAccount's
    /// second page footer, the publisher's block and the page number, went missing once
    /// its first, the company address, stayed in the page footer rather than the table's.
    /// A section suppressed outright takes no space, as in Crystal; an empty one takes its
    /// height, as a single empty page footer does (see WritePageFooter).
    /// </summary>
    private void WriteStackedPageBand(XmlWriter w, ReportDefinition report, string band, List<Section> sections)
    {
        var shown = sections.Where(s => !s.Suppress && s.HeightTwips > 0).ToList();
        if (!shown.Any(HasRenderableContent)) return;

        w.WriteStartElement(band, RdlNs);
        w.WriteElementString("Height", RdlNs, TwipsToRdl(shown.Sum(s => s.HeightTwips)));
        w.WriteElementString("PrintOnFirstPage", RdlNs, "true");
        w.WriteElementString("PrintOnLastPage", RdlNs, "true");
        w.WriteStartElement("ReportItems", RdlNs);
        int top = 0;
        foreach (var section in shown)
        {
            if (section.BackColor is not null)
                WriteSectionBackdrop(w, report, section, top);
            if (HasRenderableContent(section))
                WriteFreeFormObjects(w, section, report, topOffsetTwips: top);
            top += section.HeightTwips;
        }
        w.WriteEndElement(); // ReportItems
        w.WriteEndElement();
    }

    // A section can have Objects.Count > 0 yet still produce zero XML elements —
    // WriteFreeFormObjects silently skips unresolved embedded images, subreports with
    // no linked report, and cross-tabs missing a row/column/cell axis. An empty
    // <ReportItems> is a fatal (Severity 8) error to the engine — "At least one item
    // must be in the ReportItems" — which doesn't just drop that one section; it
    // cascades into null-reference exceptions on every other expression evaluation for
    // the rest of the render. Mirrors the same skip conditions WriteFreeFormObjects's
    // switch uses, so a PageHeader/PageFooter with nothing real to show is omitted
    // entirely instead of emitting an empty shell (both are optional at the Report level).
    //
    // A section with no objects of its own still draws its piece of a box or upright line that
    // started in one above it: a title panel ending in an empty second page header had no
    // bottom edge.
    private bool HasRenderableContent(Section section) =>
        _shapePieces.ContainsKey(section) || section.Objects.Any(obj => obj switch
        {
            ImageObject { Source: ImageSourceKind.Embedded, ImageData: null } => false,
            SubreportObject { Report: null } => false,
            CrossTabObject ct => CrossTabGrid.Writable(ct),
            _ => true
        });

    // Bind child subreport parameters to parent values by naming convention.
    // Crystal stores the actual link table in encrypted streams, but linked child
    // parameters are conventionally named after the parent thing they bind to:
    // "Pm-Table.Column" (wizard links), "@Formula" (formula links), or the bare
    // parent field/parameter name. Unresolvable parameters stay promptable.
    /// <summary>
    /// How each of the child report's parameters is fed from the parent: either a parent
    /// DataSet field (a Fields! expression, which only resolves inside a DataRegion — see
    /// SubreportBindsParentFields) or one of the parent's own parameters. Parameters the
    /// parent has nothing to supply are left unbound.
    /// </summary>
    private static List<(string ChildParam, string ParentExpr)> SubreportParameterBindings(
        SubreportObject sub, ReportDefinition parent)
    {
        // The parent's column or formula of a name: "@Name" its formula and anything else its
        // column, where it has both.
        (string Field, string? Type)? NamedField(string source)
        {
            string name = BareLinkName(source);
            (string, string?)? formula = parent.Fields.OfType<FormulaField>().FirstOrDefault(f =>
                string.Equals(f.Name.TrimStart('@'), name, StringComparison.OrdinalIgnoreCase)) is { } fo
                    ? (FieldKey(fo), fo.ResultType) : null;
            var columns = parent.Fields.OfType<DatabaseField>().Where(f =>
                string.Equals(f.ColumnName, name, StringComparison.OrdinalIgnoreCase)).ToList();
            (string, string?)? column = (columns.FirstOrDefault(f => string.Equals($"{f.TableName}.{f.ColumnName}", source,
                    StringComparison.OrdinalIgnoreCase)) ?? columns.FirstOrDefault()) is { } db
                    ? (ColumnRead(source.StartsWith('@') ? name : source, name), db.DataType) : null;
            return source.StartsWith('@') ? formula ?? column : column ?? formula;
        }
        // "Table.Column" → "Column", and a formula's or parameter's name without its marker.
        static string BareLinkName(string source) =>
            FieldNaming.WithoutTable(source).Trim('@', '?', '$', '[', ']');

        var bindings = new List<(string ChildParam, string ParentExpr)>();
        foreach (var childParam in sub.Report!.Fields.OfType<ParameterField>())
        {
            // A link's name says what it takes: "Pm-?Name" the parent's parameter, "Pm-@Name"
            // its formula, "Pm-Table.Column" its column. A parameter not named "Pm-" takes the
            // parent's parameter of the same name, as Crystal passes it - a stored procedure's
            // @Invoice the parent's @Invoice, not a column or formula that shares the name.
            // The file's own link says so outright, whatever the parameter is called: an
            // invoice's customer code feeds a parameter its author named, and unlinked, the
            // subreport printed every customer's rows under each invoice.
            bool linked = childParam.Name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase);
            string source = linked ? childParam.Name[3..] : childParam.Name;
            if (sub.Links.TryGetValue(childParam.Name, out var parentField))
                (linked, source) = (true, parentField);
            string candidate = BareLinkName(source);

            string? expr = null;
            if ((!linked || source.StartsWith('?'))
                && parent.Fields.OfType<ParameterField>().FirstOrDefault(p =>
                    string.Equals(p.Name, linked ? source[1..] : source, StringComparison.OrdinalIgnoreCase))
                is { } sameParam)
                expr = $"=Parameters!{SanitizeName(FormulaTranspiler.StripSapParamWrapper(sameParam.Name))}.Value";
            else if (NamedField(source) is { } match
                // Matched by name alone, a column or formula feeds the parameter only where it
                // could: a string, or a value of the parameter's own kind. A stored procedure's
                // Boolean @Invoice is not the parent's Invoice column of invoice numbers.
                && (linked || ValueKindOf(childParam.DataType) is "String" or ""
                    || ValueKindOf(match.Type) is "" || ValueKindOf(match.Type) == ValueKindOf(childParam.DataType)))
                expr = $"=Fields!{SanitizeName(match.Field)}.Value";
            else if (parent.Fields.OfType<ParameterField>().FirstOrDefault(p =>
                    string.Equals(p.Name.Trim('@', '?', '$', '[', ']'), candidate, StringComparison.OrdinalIgnoreCase))
                is { } parentParam)
                // Must match the parent report's own declared parameter Name (see
                // WriteReportParameters — same "$[Id]" wrapper stripped there too).
                expr = $"=Parameters!{SanitizeName(FormulaTranspiler.StripSapParamWrapper(parentParam.Name))}.Value";

            if (expr is not null)
                // Must match the child report's own declared parameter Name exactly —
                // WriteReportParameters strips the same "$[Id]" SAP wrapper before
                // sanitizing, so this needs to strip it too or the two never agree.
                bindings.Add((SanitizeName(FormulaTranspiler.StripSapParamWrapper(childParam.Name)), expr));
        }
        return bindings;
    }

    // A model type's kind - Number, Boolean, DateTime or String - or "" when it is not known.
    private static string ValueKindOf(string? type) => type switch
    {
        "Float64" or "Float32" or "Currency" or "Int16" or "Int32" or "Number" => "Number",
        "Boolean" => "Boolean",
        "DateTime" or "Date" or "Time" => "DateTime",
        "String" => "String",
        _ => ""
    };

    /// <summary>
    /// Whether a placed subreport feeds any of its parameters from a parent DataSet field.
    /// Those become Fields! expressions, which the engine resolves by walking ancestors for
    /// a DataRegion — so such a Subreport has to sit inside the table, exactly like the
    /// field-bound header sections NeedsTableRouting already routes there. Left at Body
    /// level it fails with "Field 'X' not found" even though the field is in the DataSet.
    /// </summary>
    private static bool SubreportBindsParentFields(SubreportObject sub, ReportDefinition parent) =>
        sub.Report is not null
        && SubreportParameterBindings(sub, parent)
            .Any(b => b.ParentExpr.Contains("Fields!", StringComparison.Ordinal));

    private void WriteSubreportParameters(XmlWriter w, SubreportObject sub, ReportDefinition parent)
    {
        // Derived parent-field links first; a runtime value for the same parameter replaces
        // its link, and one for an unlinked parameter is added.
        var values = new List<(string ChildParam, string Expr)>(SubreportParameterBindings(sub, parent));
        foreach (var (declaredName, value) in sub.ParameterValueOverrides)
        {
            string childParam = SanitizeName(FormulaTranspiler.StripSapParamWrapper(declaredName));
            values.RemoveAll(b => string.Equals(b.ChildParam, childParam, StringComparison.OrdinalIgnoreCase));
            values.Add((childParam, LiteralExpression(value)));
        }
        if (values.Count == 0) return;

        w.WriteStartElement("Parameters", RdlNs);
        foreach (var (childParam, expr) in values)
        {
            w.WriteStartElement("Parameter", RdlNs);
            w.WriteAttributeString("Name", childParam);
            w.WriteElementString("Value", RdlNs, expr);
            w.WriteEndElement();
        }
        w.WriteEndElement(); // Parameters
    }

    /// <summary>A runtime value as the RDL expression that evaluates to it.</summary>
    private static string LiteralExpression(object? value) => value switch
    {
        null => "=Nothing",
        bool b => b ? "=True" : "=False",
        string s => $"={QuoteLiteral(s)}",
        DateTime d => $"=CDate({QuoteLiteral(d.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture))})",
        DateOnly d => $"=CDate({QuoteLiteral(d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))})",
        IFormattable n => "=" + n.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => $"={QuoteLiteral(value.ToString() ?? "")}"
    };

    // Crystal cross-tab → SSRS 2005 Matrix. RDL Matrix grouping levels are nested
    // outermost-first in document order: each <ColumnGrouping>/<RowGrouping> element is one
    // axis level, so N row fields or M column fields become N/M dynamic grouping levels. When
    // more than one summary cell is defined, they become an extra innermost *static* level:
    // rows (one <StaticRow> and one MatrixRow per cell) when Crystal stacks them, as it does
    // unless set otherwise, or columns (one <StaticColumn> and one MatrixCell/MatrixColumn per
    // cell) - the engine requires the counts to match the static level's (count ==
    // max(1, StaticCount)).
    //
    // The grid is drawn the way the file lays it out - see CrossTabGrid for the sizes, the
    // totals and the lines, and RptParser.CrossTab for where each comes from. Crystal's
    // grand totals are a Subtotal on the outermost grouping of each axis. Totals inside an
    // outer group (a nested level's subtotals) are not written: Crystal prints them by
    // default, but whether a file turns them off is not decoded, and no report in either
    // corpus with more than one level on an axis has rows to show what it does.
    private void WriteMatrix(XmlWriter w, CrossTabObject crossTab, string? hiddenExpr,
        int leftOffsetTwips = 0, int topOffsetTwips = 0)
    {
        if (!CrossTabGrid.Writable(crossTab))
            return;

        var grid = CrossTabGrid.Of(crossTab);
        // One field can be two levels of an axis - B1Budget_M's columns are its date twice,
        // by year and by month - or an axis of two cross-tabs, as ConsolidatedBalanceSheet's
        // quarters are, and a grouping name used twice is fatal to the report.
        var rowGroupNames = UniqueNames(crossTab.RowGroupFields
            .Select(f => $"MatrixRow_{SanitizeName(NormalizeFieldName(f))}"));
        var columnGroupNames = UniqueNames(crossTab.ColumnGroupFields
            .Select(f => $"MatrixColumn_{SanitizeName(NormalizeFieldName(f))}"));

        w.WriteStartElement("Matrix", RdlNs);
        w.WriteAttributeString("Name", SanitizeName(crossTab.Name.Length > 0 ? crossTab.Name : $"matrix_{++_textboxCounter}"));
        WriteObjectPosition(w, crossTab.Bounds, leftOffsetTwips, topOffsetTwips);
        WriteItemVisibility(w, hiddenExpr);
        w.WriteElementString("DataSetName", RdlNs, "DataSet1");

        w.WriteStartElement("ColumnGroupings", RdlNs);
        for (int k = 0; k < crossTab.ColumnGroupFields.Count; k++)
        {
            string colField = SanitizeName(NormalizeFieldName(crossTab.ColumnGroupFields[k]));
            w.WriteStartElement("ColumnGrouping", RdlNs);
            w.WriteElementString("Height", RdlNs, TwipsToRdl(grid.ColumnHeaderHeights[k]));
            w.WriteStartElement("DynamicColumns", RdlNs);
            w.WriteStartElement("Grouping", RdlNs);
            w.WriteAttributeString("Name", columnGroupNames[k]);
            w.WriteStartElement("GroupExpressions", RdlNs);
            w.WriteElementString("GroupExpression", RdlNs, $"=Fields!{colField}.Value");
            w.WriteEndElement(); // GroupExpressions
            w.WriteEndElement(); // Grouping
            if (k == 0 && !crossTab.SuppressRowGrandTotals && !grid.ColumnTotalTooNarrow)
                WriteMatrixGrandTotal(w, AxisLevel(crossTab.ColumnLevels, 0), grid.ColumnTotalFirst, grid);
            w.WriteStartElement("ReportItems", RdlNs);
            WriteMatrixTextbox(w, $"=Fields!{colField}.Value",
                AxisLevel(crossTab.ColumnLevels, k + 1)?.HeaderFormat, grid);
            w.WriteEndElement(); // ReportItems
            w.WriteEndElement(); // DynamicColumns
            w.WriteEndElement(); // ColumnGrouping
        }
        if (crossTab.Cells.Count > 1 && !grid.Stacked)
        {
            w.WriteStartElement("ColumnGrouping", RdlNs);
            w.WriteElementString("Height", RdlNs, "14pt");
            w.WriteStartElement("StaticColumns", RdlNs);
            foreach (var cell in crossTab.Cells)
            {
                w.WriteStartElement("StaticColumn", RdlNs);
                w.WriteStartElement("ReportItems", RdlNs);
                WriteMatrixTextbox(w, CellLabel(cell), new ObjectFormat { Bold = true }, grid);
                w.WriteEndElement(); // ReportItems
                w.WriteEndElement(); // StaticColumn
            }
            w.WriteEndElement(); // StaticColumns
            w.WriteEndElement(); // ColumnGrouping
        }
        w.WriteEndElement(); // ColumnGroupings

        w.WriteStartElement("RowGroupings", RdlNs);
        for (int k = 0; k < crossTab.RowGroupFields.Count; k++)
        {
            string rowField = SanitizeName(NormalizeFieldName(crossTab.RowGroupFields[k]));
            w.WriteStartElement("RowGrouping", RdlNs);
            w.WriteElementString("Width", RdlNs, TwipsToRdl(grid.RowHeaderWidths[k]));
            w.WriteStartElement("DynamicRows", RdlNs);
            w.WriteStartElement("Grouping", RdlNs);
            w.WriteAttributeString("Name", rowGroupNames[k]);
            w.WriteStartElement("GroupExpressions", RdlNs);
            w.WriteElementString("GroupExpression", RdlNs, $"=Fields!{rowField}.Value");
            w.WriteEndElement(); // GroupExpressions
            w.WriteEndElement(); // Grouping
            if (k == 0 && !crossTab.SuppressColumnGrandTotals)
                WriteMatrixGrandTotal(w, AxisLevel(crossTab.RowLevels, 0), grid.RowTotalFirst, grid);
            w.WriteStartElement("ReportItems", RdlNs);
            WriteMatrixTextbox(w, $"=Fields!{rowField}.Value",
                AxisLevel(crossTab.RowLevels, k + 1)?.HeaderFormat, grid);
            w.WriteEndElement(); // ReportItems
            w.WriteEndElement(); // DynamicRows
            w.WriteEndElement(); // RowGrouping
        }
        // Summaries stacked in the cell are an innermost static row level, one row each.
        // Crystal prints no label beside them unless the cross-tab asks for labels, which
        // is not decoded, so the label column is the row header's width left empty.
        if (grid.Stacked)
        {
            w.WriteStartElement("RowGrouping", RdlNs);
            w.WriteElementString("Width", RdlNs, TwipsToRdl(grid.SummaryLabelWidth));
            w.WriteStartElement("StaticRows", RdlNs);
            foreach (var _ in crossTab.Cells)
            {
                w.WriteStartElement("StaticRow", RdlNs);
                w.WriteStartElement("ReportItems", RdlNs);
                WriteMatrixTextbox(w, string.Empty, null, grid);
                w.WriteEndElement(); // ReportItems
                w.WriteEndElement(); // StaticRow
            }
            w.WriteEndElement(); // StaticRows
            w.WriteEndElement(); // RowGrouping
        }
        w.WriteEndElement(); // RowGroupings

        // The totals' own colours, on the cells as well as on their labels: a Subtotal's
        // Style is not something the engine applies, so the cell tells for itself whether
        // it is printing a total, by whether it is outside the outermost group.
        string? rowTotalColour = crossTab.SuppressColumnGrandTotals || rowGroupNames.Count == 0
            ? null : AxisLevel(crossTab.RowLevels, 0)?.TotalBackColor;
        string? columnTotalColour = crossTab.SuppressRowGrandTotals || grid.ColumnTotalTooNarrow
            ? null : AxisLevel(crossTab.ColumnLevels, 0)?.TotalBackColor;

        w.WriteStartElement("MatrixRows", RdlNs);
        if (grid.Stacked)
        {
            for (int i = 0; i < crossTab.Cells.Count; i++)
            {
                w.WriteStartElement("MatrixRow", RdlNs);
                w.WriteElementString("Height", RdlNs, TwipsToRdl(grid.RowHeight));
                w.WriteStartElement("MatrixCells", RdlNs);
                WriteMatrixCell(i);
                w.WriteEndElement(); // MatrixCells
                w.WriteEndElement(); // MatrixRow
            }
        }
        else
        {
            w.WriteStartElement("MatrixRow", RdlNs);
            w.WriteElementString("Height", RdlNs, TwipsToRdl(grid.RowHeight));
            w.WriteStartElement("MatrixCells", RdlNs);
            for (int i = 0; i < crossTab.Cells.Count; i++)
                WriteMatrixCell(i);
            w.WriteEndElement(); // MatrixCells
            w.WriteEndElement(); // MatrixRow
        }
        w.WriteEndElement(); // MatrixRows

        w.WriteStartElement("MatrixColumns", RdlNs);
        for (int i = 0; i < (grid.Stacked ? 1 : crossTab.Cells.Count); i++)
        {
            w.WriteStartElement("MatrixColumn", RdlNs);
            w.WriteElementString("Width", RdlNs, TwipsToRdl(grid.ColumnWidth));
            w.WriteEndElement(); // MatrixColumn
        }
        w.WriteEndElement(); // MatrixColumns

        w.WriteEndElement(); // Matrix

        void WriteMatrixCell(int i)
        {
            var cell = crossTab.Cells[i];
            string cellExpr = CrossTabCellExpression(cell);
            var format = grid.SummaryFormat(i);
            if (rowTotalColour is not null || columnTotalColour is not null)
                format = (format ?? new ObjectFormat()) with
                {
                    // The row group is read only with a row total colour, which needs one.
                    BackColor = TotalColourExpression(rowTotalColour, rowGroupNames.FirstOrDefault() ?? "",
                        columnTotalColour, columnGroupNames[0], format?.BackColor),
                };
            w.WriteStartElement("MatrixCell", RdlNs);
            w.WriteStartElement("ReportItems", RdlNs);
            WriteMatrixTextbox(w, cellExpr, format, grid);
            w.WriteEndElement(); // ReportItems
            w.WriteEndElement(); // MatrixCell
        }
    }

    // Each name as it is, or numbered when a grouping written earlier in the report has it.
    private List<string> UniqueNames(IEnumerable<string> names) =>
        names.Select(n =>
        {
            string name = n;
            for (int k = 2; !_matrixGroupingNames.Add(name); k++) name = $"{n}_{k}";
            return name;
        }).ToList();

    private static CrossTabAxisLevel? AxisLevel(List<CrossTabAxisLevel> levels, int level) =>
        levels.FirstOrDefault(l => l.Level == level);

    /// <summary>
    /// A summarized value. A Sum or a count of nothing prints 0 in Crystal, formatted like
    /// any other value: Canada-CrossTab's export has "$0.00" in every province that bought
    /// none of a product type, 33 of its 40 data cells, where the engine leaves an empty
    /// intersection blank. Other summaries of nothing are left blank - no export shows what
    /// Crystal prints for an empty average or maximum.
    ///
    /// The summary is the IIf's first branch because the engine types an IIf by that branch:
    /// with the literal 0 first, every amount was rounded to a whole number of dollars.
    /// </summary>
    private string CrossTabCellExpression(CrossTabCell cell)
    {
        string expr = BuildSummaryExpression(cell.Function, SanitizeName(NormalizeFieldName(cell.FieldName)));
        return cell.Function is AggregateFunction.Sum or AggregateFunction.Count or AggregateFunction.DistinctCount
            ? $"=IIf(Count(Fields!{SanitizeName(NormalizeFieldName(cell.FieldName))}.Value) > 0, {expr[1..]}, 0)"
            : expr;
    }

    /// <summary>
    /// The background of a summary cell: the Total row's colour outside every row group,
    /// the Total column's outside every column group, the cell's own everywhere else. Null
    /// when there is nothing to choose between.
    /// </summary>
    private static string? TotalColourExpression(string? rowTotal, string rowGroup,
        string? columnTotal, string columnGroup, string? own)
    {
        string expr = $"\"{own ?? "Transparent"}\"";
        if (columnTotal is not null)
            expr = $"IIf(InScope(\"{columnGroup}\"), {expr}, \"{columnTotal}\")";
        if (rowTotal is not null)
            expr = $"IIf(InScope(\"{rowGroup}\"), {expr}, \"{rowTotal}\")";
        return "=" + expr;
    }

    /// <summary>
    /// A grand total: the Subtotal of an axis's outermost grouping, labelled with the label
    /// Crystal keeps on that axis's level 0, in its font and colour.
    /// </summary>
    private void WriteMatrixGrandTotal(XmlWriter w, CrossTabAxisLevel? level0, bool first, CrossTabGrid grid)
    {
        string label = level0?.TotalLabel ?? "Total";
        var format = level0?.TotalLabelFormat;
        if (level0?.TotalBackColor is { } colour)
            format = (format ?? new ObjectFormat()) with { BackColor = colour };
        w.WriteStartElement("Subtotal", RdlNs);
        w.WriteStartElement("ReportItems", RdlNs);
        WriteMatrixTextbox(w, label.StartsWith('=') ? $"={QuoteLiteral(label)}" : label, format, grid);
        w.WriteEndElement(); // ReportItems
        if (first)
            w.WriteElementString("Position", RdlNs, "Before");
        w.WriteEndElement(); // Subtotal
    }

    /// <summary>
    /// The cross-tab's grid as the file lays it out, in twips.
    ///
    /// Each cell's box comes from the file (RptParser.ReadGridCellBox) and is the cell whole,
    /// margins included, so the innermost data cell's box is a Matrix column's width and a
    /// row's height: Canada-CrossTab's 1328 x 430 is the 66.4pt x 21.5pt pitch of the grid in
    /// Crystal's export. A Matrix has one width for every column and one height for every
    /// row, so a total column or row that Crystal sizes differently from the data takes the
    /// data's size here.
    ///
    /// The header bands are the file's two header sizes, split between the levels of an
    /// axis where the levels' own header cells say where one ends and the next begins.
    ///
    /// The totals print first when their cell sits before the data cell: left of it for the
    /// Total column, above it for the Total row (see ReadGridCellBox).
    ///
    /// Without a layout - a cross-tab the file holds no grid cells for - every size is the
    /// 1in by 14pt this converter has always written.
    /// </summary>
    private sealed class CrossTabGrid
    {
        // Crystal's export strokes the grid at width 0 - the thinnest line the device draws,
        // one pixel in the 300dpi reference renders - and 0.25pt is the thinnest RDL allows.
        private const int GridLineTwips = 5;

        public List<int> ColumnHeaderHeights { get; } = [];
        public List<int> RowHeaderWidths { get; } = [];
        public int ColumnWidth { get; private init; } = 1440;
        public int RowHeight { get; private init; } = 280;
        public int MarginLeft { get; private init; }
        public int MarginTop { get; private init; }
        public bool ShowGrid { get; private init; }
        public bool RowTotalFirst { get; private init; }
        public bool ColumnTotalFirst { get; private init; }
        public bool Stacked { get; private init; }
        public int SummaryLabelWidth { get; private init; }
        public bool ColumnTotalTooNarrow { get; private init; }
        private CrossTabCellLayout? DataCell { get; init; }

        // A line of the smallest text Crystal sets in a cell, margins included.
        private const int SummaryLineTwips = 180;

        // Narrower than the margins and one digit, a total column prints nothing in Crystal:
        // ConsolidatedBalanceSheet's is 270 twips, and its export shows the quarters alone.
        private const int NarrowestTotalTwips = 360;

        /// <summary>
        /// Whether the cross-tab can be written as a Matrix: summaries, a column axis, and a
        /// row axis - or, with no row groups, summaries stacked into rows of their own.
        /// </summary>
        public static bool Writable(CrossTabObject crossTab) =>
            crossTab.Cells.Count > 0 && crossTab.ColumnGroupFields.Count > 0
            && (crossTab.RowGroupFields.Count > 0 || Of(crossTab).Stacked);

        private static (CrossTabCellLayout? Data, CrossTabCellLayout? RowTotal, CrossTabCellLayout? ColumnTotal)
            Cells(List<CrossTabCellLayout> layouts)
        {
            if (layouts.Count == 0) return (null, null, null);
            int innerRow = layouts.Max(c => c.RowLevel), innerColumn = layouts.Max(c => c.ColumnLevel);
            return (layouts.FirstOrDefault(c => c.RowLevel == innerRow && c.ColumnLevel == innerColumn),
                layouts.FirstOrDefault(c => c.RowLevel == 0 && c.ColumnLevel == innerColumn),
                layouts.FirstOrDefault(c => c.RowLevel == innerRow && c.ColumnLevel == 0));
        }

        public static CrossTabGrid Of(CrossTabObject crossTab)
        {
            var (data, rowTotal, columnTotal) = Cells(crossTab.CellLayouts);
            bool sized = data is { Box.Width: > 0, Box.Height: > 0 };
            int summaries = crossTab.Cells.Count;
            // Crystal stacks a cell's summaries one above the next unless told to set them
            // side by side, and the cell is sized to match: a column wide and a line per
            // summary tall - B1Budget's three in 875 twips, ConsolidatedBalanceSheet's
            // thirteen in 4926. The setting itself is not decoded; the cell's shape tells.
            bool stacked = sized && summaries > 1 && data!.Box.Height / summaries >= SummaryLineTwips;
            var grid = new CrossTabGrid
            {
                DataCell = data,
                Stacked = stacked,
                SummaryLabelWidth = crossTab.RowGroupFields.Count == 0 ? Math.Max(1, crossTab.RowHeaderWidthTwips) : 1,
                ColumnTotalTooNarrow = columnTotal is { Box.Width: > 0 and < NarrowestTotalTwips },
                ColumnWidth = sized ? Math.Max(1, stacked ? data!.Box.Width : data!.Box.Width / summaries) : 1440,
                RowHeight = sized ? (stacked ? data!.Box.Height / summaries : data!.Box.Height) : 280,
                MarginLeft = data?.MarginLeftTwips ?? 0,
                MarginTop = data?.MarginTopTwips ?? 0,
                ShowGrid = crossTab.ShowGrid,
                RowTotalFirst = data is not null && rowTotal is not null && rowTotal.Box.Top < data.Box.Top,
                ColumnTotalFirst = data is not null && columnTotal is not null && columnTotal.Box.Left < data.Box.Left,
            };
            grid.ColumnHeaderHeights.AddRange(SplitBand(crossTab.ColumnHeaderHeightTwips, crossTab.Bounds.Top,
                crossTab.ColumnGroupFields.Count, crossTab.ColumnLevels, b => b.Top, grid.MarginTop, 280));
            grid.RowHeaderWidths.AddRange(SplitBand(crossTab.RowHeaderWidthTwips, crossTab.Bounds.Left,
                crossTab.RowGroupFields.Count, crossTab.RowLevels, b => b.Left, grid.MarginLeft, 1440));
            return grid;
        }

        /// <summary>
        /// A header band divided among an axis's levels. Each level's header cell starts one
        /// margin before its value does; the last runs to the end of the band. Where the
        /// cells do not give a consistent split, the band is shared equally.
        /// </summary>
        private static IEnumerable<int> SplitBand(int band, int bandStart, int count,
            List<CrossTabAxisLevel> levels, Func<ObjectBounds, int> edge, int margin, int fallback)
        {
            if (count == 0) return [];
            if (band <= 0) return Enumerable.Repeat(fallback, count);
            var starts = Enumerable.Range(1, count)
                .Select(k => levels.FirstOrDefault(l => l.Level == k)?.HeaderBounds is { } b ? edge(b) - margin : (int?)null)
                .ToList();
            if (count > 1 && starts.All(s => s is not null) && starts[0] == bandStart)
            {
                var sizes = starts.Select((s, k) => (k + 1 < count ? starts[k + 1]!.Value : bandStart + band) - s!.Value).ToList();
                if (sizes.All(s => s > 0)) return sizes;
            }
            return Enumerable.Repeat(Math.Max(1, band / count), count);
        }

        public ObjectFormat? SummaryFormat(int index) =>
            DataCell is { } d && index < d.SummaryFormats.Count ? d.SummaryFormats[index] : null;

        /// <summary>
        /// A cell's format with the grid's lines added - every edge, where the cell has no
        /// border of its own there - and the margin it insets its value by.
        /// </summary>
        public (ObjectFormat? Format, CellInset Inset) Style(ObjectFormat? format)
        {
            var inset = new CellInset(MarginLeft, MarginLeft, MarginTop, 0);
            if (!ShowGrid) return (format, inset);
            var f = format ?? new ObjectFormat();
            return (f with
            {
                BorderLeft = f.BorderLeft != 0 ? f.BorderLeft : (byte)1,
                BorderRight = f.BorderRight != 0 ? f.BorderRight : (byte)1,
                BorderTop = f.BorderTop != 0 ? f.BorderTop : (byte)1,
                BorderBottom = f.BorderBottom != 0 ? f.BorderBottom : (byte)1,
                BorderWidthTwips = f.BorderWidthTwips > 0 ? f.BorderWidthTwips : GridLineTwips,
            }, inset);
        }
    }

    private static string CellLabel(CrossTabCell cell) =>
        $"{RdlAggregateFunction(cell.Function)} of {NormalizeFieldName(cell.FieldName)}";

    // Chart with N dynamic category levels (outermost first, mirroring the multi-level
    // Matrix RowGroupings/ColumnGroupings convention — Chart builds an internal pseudo-
    // Matrix to compute its data, per the engine's own Chart.cs) and one series (the RDL
    // engine requires SeriesGroupings or CategoryGroupings, not both, for an unnamed single
    // series): one ChartData/ChartSeries/DataPoints/DataPoint/DataValues/DataValue/Value.
    // Schema confirmed against the Majorsilence.Reporting engine's own Chart/ChartData/
    // DynamicCategories definition source, not guessed.
    private void WriteChart(XmlWriter w, ChartObject chart, string? hiddenExpr, ReportDefinition? report,
        int leftOffsetTwips = 0, int topOffsetTwips = 0)
    {
        w.WriteStartElement("Chart", RdlNs);
        string name = SanitizeName(chart.Name.Length > 0 ? chart.Name : $"chart_{++_textboxCounter}");
        w.WriteAttributeString("Name", name);
        WriteObjectPosition(w, chart.Bounds, leftOffsetTwips, topOffsetTwips);
        WriteItemVisibility(w, hiddenExpr);
        WriteChartContent(w, chart, report, name);
        w.WriteEndElement(); // Chart
    }

    // Crystal stores a chart's group-by/summary field under its *display* name, which for
    // a table-qualified field is "TableName ColumnName" separated by a space
    // ("Employee Last Name"), not the bare column the DataSet declares ("Last Name").
    // Sanitizing that whole string yields Fields!Employee_Last_Name, which no <Field>
    // ever matches — while every other reference to the same column in the same report
    // correctly reads Fields!Last_Name. Resolve back to the real column when the raw name
    // is a known table+column pair; a name that already matches a declared column (the
    // common case — "Order Amount") or that matches nothing is returned untouched.
    private static string ResolveDisplayFieldName(string rawName, ReportDefinition? report)
    {
        string name = NormalizeFieldName(rawName);
        if (report is null) return name;

        var dbFields = report.Fields.OfType<DatabaseField>().ToList();
        if (dbFields.Any(f => string.Equals(f.ColumnName, name, StringComparison.OrdinalIgnoreCase)))
            return name;

        return dbFields.FirstOrDefault(f =>
            f.TableName.Length > 0 &&
            string.Equals($"{f.TableName} {f.ColumnName}", name, StringComparison.OrdinalIgnoreCase))
            ?.ColumnName ?? name;
    }

    private void WriteChartContent(XmlWriter w, ChartObject chart, ReportDefinition? report, string chartName)
    {
        // Named, not left to default: a data region may omit its dataset only while the
        // report has exactly one. A subreport converted with the row sentinel has two, and
        // a chart there without a name is a compile error ("Chart1 must specify a
        // DataSetName") that left the subreport unbuilt and its RunPage throwing.
        w.WriteElementString("DataSetName", RdlNs, "DataSet1");
        string ChartField(string table, string field) =>
            SanitizeName(OwnColumn(table, field) ?? ResolveDisplayFieldName(field, report));
        string seriesField = ChartField(chart.SeriesTable, chart.SeriesField);
        string valueExpr = BuildSummaryExpression(chart.SeriesFunction, seriesField);
        var levels = chart.CategoryFields
            .Select((f, i) => ChartField(i < chart.CategoryTables.Count ? chart.CategoryTables[i] : "", f))
            .ToList();
        var (categoryLevels, seriesLevel, subtype) = ChartGroupingLayout(chart, levels);

        // A chart over a top or bottom N group charts the groups the report prints: the
        // first N, in rank order. Top5USA-piechart's pie and Top5USAsubCanada's bars each
        // show exactly the report's five customers, largest first, in Crystal's renders;
        // without this they charted every customer in the data, in name order.
        var topN = report?.Groups.FirstOrDefault(g => g.TopN is not null && levels.Count > 0
            && string.Equals(ChartField(g.TableName, g.FieldName), levels[0],
                StringComparison.OrdinalIgnoreCase));
        string? rankExpr = topN is not null ? $"=Fields!{TopNRankField(topN.Level)}.Value" : null;
        if (topN?.TopN is { DiscardOthers: true } n)
        {
            w.WriteStartElement("Filters", RdlNs);
            w.WriteStartElement("Filter", RdlNs);
            string rank = $"Fields!{TopNRankField(topN.Level)}.Value";
            w.WriteElementString("FilterExpression", RdlNs, $"=IIf(IsNothing({rank}), 0, {rank})");
            w.WriteElementString("Operator", RdlNs, "LessThanOrEqual");
            w.WriteStartElement("FilterValues", RdlNs);
            w.WriteElementString("FilterValue", RdlNs, $"={n.Count}");
            w.WriteEndElement(); // FilterValues
            w.WriteEndElement(); // Filter
            w.WriteEndElement(); // Filters
        }
        // A level that is one of the report's groups on a date breaks where that group does,
        // on its interval ("for each month"), labelled with the group's name and sorted in
        // time: parking__orders charts six months, not thirty orders. It groups on the name
        // (one per interval) rather than the interval's start, because the engine labels a
        // category axis with the group's value, not its Label.
        // A chart with its own "on change of" interval (parking__chart_stock, by week) uses
        // that one.
        GroupDefinition? DateGroupFor(string field)
        {
            int level = levels.IndexOf(field);
            if (level >= 0 && level < chart.CategoryConditions.Count
                && chart.CategoryConditions[level] != GroupCondition.EachValue)
                return new GroupDefinition { FieldName = field, Condition = chart.CategoryConditions[level] };
            return report?.Groups.FirstOrDefault(g =>
                g.Condition != GroupCondition.EachValue
                && string.Equals(ChartField(g.TableName, g.FieldName), field,
                    StringComparison.OrdinalIgnoreCase));
        }
        string GroupExprFor(string field) => DateGroupFor(field) is { } g
            ? "=" + GroupNameExpression(g)
            : $"=Fields!{field}.Value";
        // Crystal prints a group on a whole-number column with thousands separators and no
        // decimals, in the legend and along the category axis: 2,018 for a year, 70,000.
        bool IsWholeNumber(string field) => report?.Fields.OfType<DatabaseField>().FirstOrDefault(f =>
            string.Equals(SanitizeName(OwnColumn(f.TableName, f.ColumnName) ?? f.ColumnName), field, StringComparison.OrdinalIgnoreCase))
            ?.DataType is "Int16" or "Int32";
        string LabelFor(string field) => DateGroupFor(field) is null && IsWholeNumber(field)
            ? $"=Format(Fields!{field}.Value, \"#,##0.##\")"
            : GroupExprFor(field);
        // A level in original order is charted as the records come (see ChartOrderField):
        // it sorts on the place the renderer gives it, and a category breaks on that place
        // before its value, so a value that comes back is a category again.
        string? RecordOrderFor(string field) => report is not null && levels.IndexOf(field) is var level and >= 0
            && ChartLevelInRecordOrder(report, chart, level)
                ? $"=Fields!{ChartOrderField(chart.ChartIndex, level)}.Value"
                : null;
        // A level of the chart's own "on change of" in ascending or descending order is charted
        // in the order of its values, numbers as numbers: months 3, 11, 15, where the engine
        // left to itself put the categories in the order of their text (11, 15, 3) and the
        // series in the order the records came.
        GroupSortOrder? ValueOrderFor(string field) => levels.IndexOf(field) is var level and >= 0
            && level < chart.CategorySortOrders.Count
            && chart.CategorySortOrders[level] is GroupSortOrder.Ascending or GroupSortOrder.Descending
                ? chart.CategorySortOrders[level]
                : null;
        string? SortFor(string field) => rankExpr is not null && field == levels[0] ? rankExpr
            : DateGroupFor(field) is { } g ? "=" + IntervalStart($"Fields!{field}.Value", g.Condition)
            : RecordOrderFor(field) ?? (ValueOrderFor(field) is not null ? $"=Fields!{field}.Value" : null);
        bool SortsDown(string field) => SortFor(field) is { } sort && sort == $"=Fields!{field}.Value"
            && ValueOrderFor(field) == GroupSortOrder.Descending;

        w.WriteElementString("Type", RdlNs, chart.Kind switch
        {
            ChartKind.Pie => "Pie",
            ChartKind.Doughnut => "Doughnut",
            ChartKind.Bar => "Bar",
            ChartKind.Line => "Line",
            ChartKind.Area => "Area",
            _ => "Column"
        });
        if (subtype is not null)
            w.WriteElementString("Subtype", RdlNs, subtype);
        // Crystal draws a chart's series, a pie's slices, or the categories of a chart coloured
        // by category, in its template's colours in order: steel blue, orange, green, ... The
        // engine's own palette starts pure blue, red, green.
        if (chart.Palette.Count > 0)
        {
            w.WriteElementString("Palette", RdlNs, "Custom");
            w.WriteStartElement("CustomPaletteColors", RdlNs);
            foreach (string colour in chart.Palette)
                w.WriteElementString("CustomPaletteColor", RdlNs, colour);
            w.WriteEndElement(); // CustomPaletteColors
        }
        // With a series as well, a chart whose template gives its colours to the groups draws every
        // bar of a group in the group's colour and lists the groups in its legend.
        if (chart.Kind == ChartKind.Column && chart.ColorByCategory && chart.ColorsByGroup && levels.Count == 2)
            w.WriteElementString("ColorBy", RdlNs, "Category");
        // Crystal's bars share 88% of their group's width, the room left at either side of it, and
        // each leaves 7.5% of its share between it and the next: a lone bar is 81% of the group,
        // and each of three 27%. Measured in the runtime's renders of charts of one to eight
        // groups and one to three series, flat and in depth.
        if (chart.Kind == ChartKind.Column)
        {
            w.WriteElementString("PointWidth", RdlNs, "88");
            w.WriteElementString("PointGap", RdlNs, "7.5");
        }
        // The depth effect: the bars go back to a wall that stands behind the plot area, as far to
        // the right and up as 2.25% of the chart's width and height. On a 228 by 120 point chart
        // the runtime draws it 20 pixels to the right and 12.5 up, at 300 to the inch.
        if (chart.Kind == ChartKind.Column && chart.DepthEffect)
        {
            w.WriteStartElement("ThreeDProperties", RdlNs);
            w.WriteElementString("Enabled", RdlNs, "true");
            w.WriteElementString("DepthRatio", RdlNs, "2.25");
            w.WriteEndElement(); // ThreeDProperties
        }
        if (chart.Title.Length > 0)
        {
            w.WriteStartElement("Title", RdlNs);
            w.WriteElementString("Caption", RdlNs, chart.Title);
            WriteChartFontStyle(w, chart.TitleFont);
            WriteChartArea(w, chart.TitleArea);
            w.WriteEndElement(); // Title
        }

        // The engine draws a legend only for a chart with series groupings, and lists the
        // series; that is the list Crystal draws too, whether its entries are the series
        // or, for a chart coloured by category, the categories.
        if (chart.ShowLegend && seriesLevel is not null)
        {
            w.WriteStartElement("Legend", RdlNs);
            w.WriteElementString("Visible", RdlNs, "true");
            w.WriteElementString("Position", RdlNs, chart.LegendPosition switch
            {
                ChartLegendPosition.Left => "LeftCenter",
                ChartLegendPosition.Bottom => "BottomCenter",
                _ => "RightCenter"
            });
            // Crystal sets a legend below the chart out in a row, one beside it in a column.
            bool row = chart.LegendPosition == ChartLegendPosition.Bottom;
            w.WriteElementString("Layout", RdlNs, row ? "Row" : "Column");
            // Crystal frames its legend with a thin line, in both the references, and leaves
            // room between the frame and the entries: its frame is 10.5 points tall around
            // one row of 5.25 point text, and stands clear of them at either end. The engine
            // frames a legend around its padding when the legend is given its place; a row
            // with Crystal's metrics (below) has that room already.
            WriteChartFontStyle(w, chart.LegendFont, border: true,
                padding: chart.LegendArea is null || row ? null : ("3pt", "1.5pt"));
            // Crystal centres the legend, as wide as its entries make it, on the area the
            // chart's template gives it.
            if (chart.LegendArea is { } a)
                w.WriteElementString("Bounds", RdlNs, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{a.Left * 100:0.##}% {a.Top * 100:0.##}% {a.Right * 100:0.##}% {a.Bottom * 100:0.##}%"));
            // Crystal sizes a row's entries from the legend's font: equal cells as wide as the
            // widest label, each with the series' line and its marker, the label a pixel after
            // it at 5.25 points; a row wider than the chart is broken into rows that grow
            // upward. The engine sets a row out so when its Metrics are Crystal's.
            if (row)
                w.WriteElementString("Metrics", RdlNs, "Crystal");
            w.WriteEndElement(); // Legend
        }

        if (categoryLevels.Count > 0)
        {
            w.WriteStartElement("CategoryGroupings", RdlNs);
            foreach (string categoryField in categoryLevels)
            {
                w.WriteStartElement("CategoryGrouping", RdlNs);
                w.WriteStartElement("DynamicCategories", RdlNs);
                WriteChartGrouping(w, $"{chartName}_Category_{categoryField}", GroupExprFor(categoryField), SortFor(categoryField),
                    firstGroupExpr: RecordOrderFor(categoryField), descending: SortsDown(categoryField));
                w.WriteElementString("Label", RdlNs, LabelFor(categoryField));
                w.WriteEndElement(); // DynamicCategories
                w.WriteEndElement(); // CategoryGrouping
            }
            w.WriteEndElement(); // CategoryGroupings
        }

        if (seriesLevel is not null)
        {
            w.WriteStartElement("SeriesGroupings", RdlNs);
            w.WriteStartElement("SeriesGrouping", RdlNs);
            w.WriteStartElement("DynamicSeries", RdlNs);
            WriteChartGrouping(w, $"{chartName}_Series_{seriesLevel}", GroupExprFor(seriesLevel), SortFor(seriesLevel),
                descending: SortsDown(seriesLevel));
            w.WriteElementString("Label", RdlNs, LabelFor(seriesLevel));
            w.WriteEndElement(); // DynamicSeries
            w.WriteEndElement(); // SeriesGrouping
            w.WriteEndElement(); // SeriesGroupings
        }

        if (chart.Kind is not (ChartKind.Pie or ChartKind.Doughnut))
        {
            // Crystal centres the group labels between the plot area's frame and the group axis
            // title; with the title placed, the engine gives them that room and centres them in it.
            WriteChartAxis(w, "CategoryAxis", chart.CategoryAxisTitle, chart.CategoryAxisTitleFont,
                chart.CategoryLabelFont, chart.CategoryAxisGridLines, verticalTitle: false, GroupTitleAreaAsPrinted(chart),
                labelVerticalAlign: "Middle");
            // Crystal sets the value axis's labels flush right against the axis, every one ending
            // where the widest does; the engine centres each in the room the widest takes. The
            // engine draws a second value axis's labels in the same style, where right would set
            // them away from their axis, so a chart with two keeps them centred.
            WriteChartAxis(w, "ValueAxis", chart.ValueAxisTitle, chart.ValueAxisTitleFont,
                chart.ValueLabelFont, chart.ValueAxisGridLines, verticalTitle: true, chart.ValueAxisTitleArea, crystalScale: true,
                labelAlign: chart.TwoValueAxes ? null : "Right");

            // Crystal frames the plot area of every axis chart in the references.
            w.WriteStartElement("PlotArea", RdlNs);
            w.WriteStartElement("Style", RdlNs);
            WriteThinBorder(w);
            w.WriteEndElement(); // Style
            // Crystal draws the frame where the chart's template places it, or on a printer where
            // it lays the chart out again, whatever room the title, labels and legend take; the
            // engine otherwise gives it all they leave.
            if (PlotFrameAsPrinted(chart) is { } f)
                w.WriteElementString("Bounds", RdlNs, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{f.Left * 100:0.##}% {f.Top * 100:0.##}% {f.Right * 100:0.##}% {f.Bottom * 100:0.##}%"));
            w.WriteEndElement(); // PlotArea
        }
        else if (chart.Kind == ChartKind.Doughnut)
        {
            // The engine draws a doughnut's hole in the plot area's style, and only when it
            // has one; without it the slices met in the middle as a pie's do.
            w.WriteStartElement("PlotArea", RdlNs);
            w.WriteStartElement("Style", RdlNs);
            w.WriteElementString("BackgroundColor", RdlNs, "White");
            w.WriteEndElement(); // Style
            w.WriteEndElement(); // PlotArea
        }
        else if (chart.PlotFrame is { } pieFrame)
            WritePieLayout(w, chart, pieFrame);

        w.WriteStartElement("ChartData", RdlNs);
        w.WriteStartElement("ChartSeries", RdlNs);
        w.WriteStartElement("DataPoints", RdlNs);
        w.WriteStartElement("DataPoint", RdlNs);
        w.WriteStartElement("DataValues", RdlNs);
        w.WriteStartElement("DataValue", RdlNs);
        w.WriteElementString("Value", RdlNs, valueExpr);
        w.WriteEndElement(); // DataValue
        w.WriteEndElement(); // DataValues
        // Crystal prints the values of a chart set to show them centred in each bar, in the
        // value axis's labels' type and the chart's number format for them. The engine sets a
        // side-by-side bar's label above the bar unless it asks for the Center position.
        if (chart.DataPoints == ChartDataPoints.Value && chart.Kind is not (ChartKind.Pie or ChartKind.Doughnut))
        {
            w.WriteStartElement("DataLabel", RdlNs);
            w.WriteStartElement("Style", RdlNs);
            w.WriteElementString("Format", RdlNs, chart.DataPointFormat ?? "#,##0.00");
            if (!string.IsNullOrEmpty(chart.ValueLabelFont.Name))
                w.WriteElementString("FontFamily", RdlNs, chart.ValueLabelFont.Name);
            if (chart.ValueLabelFont.SizePt is double size && size > 0)
                w.WriteElementString("FontSize", RdlNs,
                    size.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "pt");
            w.WriteElementString("TextAlign", RdlNs, "Center");
            w.WriteElementString("VerticalAlign", RdlNs, "Middle");
            w.WriteEndElement(); // Style
            w.WriteElementString("Visible", RdlNs, "true");
            w.WriteElementString("Position", RdlNs, "Center");
            w.WriteEndElement(); // DataLabel
        }
        // In its current template Crystal outlines no bar; the engine outlines one unless its
        // style says None.
        if (chart.Kind == ChartKind.Column && chart.ColorByCategory)
        {
            w.WriteStartElement("Style", RdlNs);
            w.WriteStartElement("BorderStyle", RdlNs);
            w.WriteElementString("Default", RdlNs, "None");
            w.WriteEndElement(); // BorderStyle
            w.WriteEndElement(); // Style
        }
        if (chart.Kind == ChartKind.Line)
        {
            // Crystal marks every series' points with a small square in the series' colour;
            // the engine otherwise gives each series its own shape, twice the size.
            w.WriteStartElement("Marker", RdlNs);
            w.WriteElementString("Type", RdlNs, "Square");
            w.WriteElementString("Size", RdlNs, "3.75pt");
            w.WriteEndElement(); // Marker
        }
        w.WriteEndElement(); // DataPoint
        w.WriteEndElement(); // DataPoints
        // Crystal draws a line chart's lines 0.75 points wide, one screen pixel, as heavy as
        // its grid lines; the engine's own width is two of its pixels, which are 0.75 points
        // each, and Small is one.
        if (chart.Kind == ChartKind.Line)
            w.WriteElementString("LineSize", RdlNs, "Small");
        // The last series of a chart with two value axes is read on the one at the right.
        if (chart is { TwoValueAxes: true, Stacking: ChartStacking.None } && seriesLevel is not null)
            w.WriteElementString("YAxis", RdlNs, "LastRight");
        w.WriteEndElement(); // ChartSeries
        w.WriteEndElement(); // ChartData
    }

    /// <summary>
    /// Which of a chart's group-by fields become RDL categories and which its series, and
    /// the RDL subtype that draws them as Crystal does.
    /// <para>The engine draws a pie per category, with the series as its slices (ChartPie
    /// loops categories, then series), where Crystal draws one pie whose slices are the
    /// groups. So a pie's innermost group-by becomes the series, and any outer ones remain
    /// categories: Crystal's "multiple pies", one per outer group.</para>
    /// <para>A one-series bar chart in Crystal's current template gives each category a
    /// colour of its own and lists the categories in its legend (Canada-CrossTab's reference;
    /// the template's fills are the colours its export draws, one per bar). The engine
    /// colours series, not categories, and draws a legend only of series, so the category
    /// field is used as the series as well, stacked: each category then holds exactly one
    /// non-empty series, drawn at full width in that series' colour, under its own label.</para>
    /// <para>A chart's second group-by is Crystal's "subdivided by": a bar or a point for each
    /// of its values within each value of the first, listed in the legend. A bill's usage
    /// graph on change of month, subdivided by year, draws a bar per year over each month.
    /// As a second category the engine drew no bars at all.</para>
    /// </summary>
    private static (List<string> Categories, string? Series, string? Subtype) ChartGroupingLayout(
        ChartObject chart, List<string> levels)
    {
        if (levels.Count == 0)
            return ([], null, null);

        if (chart.Kind is ChartKind.Pie or ChartKind.Doughnut)
            return (levels.Take(levels.Count - 1).ToList(), levels[^1], null);

        string stacking = chart.Stacking switch
        {
            ChartStacking.Stacked => "Stacked",
            ChartStacking.PercentStacked => "PercentStacked",
            _ => "Plain"
        };
        if (levels.Count == 2 && chart.Kind is ChartKind.Column or ChartKind.Bar or ChartKind.Area or ChartKind.Line)
            return ([levels[0]], levels[1], chart.Kind is ChartKind.Line ? null : stacking);

        if (chart.Kind is not (ChartKind.Column or ChartKind.Bar or ChartKind.Area))
            return (levels, null, null);

        if (chart.ColorByCategory && levels.Count == 1 && chart.Kind is ChartKind.Column or ChartKind.Bar)
            return (levels, levels[0], stacking == "PercentStacked" ? stacking : "Stacked");

        return (levels, null, stacking);
    }

    /// <summary>
    /// The plot area's frame as Crystal prints a bar chart on a printer. A chart's template keeps
    /// the frame as Crystal laid it out on the screen; set for a printer, Crystal lays the chart
    /// out again from its text, and the frame's top and bottom no longer stand where the template
    /// put them. In the runtime's renders of the four bar charts set for a printer whose frames
    /// the corpora's references show (six drawn, from templates whose frames start 12% to 19% of
    /// the way down):
    /// <list type="bullet">
    /// <item>the frame starts 6.1 points below the title's place, to within half a point, even
    /// where the template's frame starts 14 points lower;</item>
    /// <item>the group axis title is set at the foot of the chart, its text ending 3.04% of the
    /// chart's height above the bottom, or, with the legend below the chart, 3.4 points above the
    /// legend's place;</item>
    /// <item>the group labels end 2.8 points above the title's text, and the frame 0.91% of the
    /// chart's width above the labels' text (the room between the value labels and the frame
    /// grows with the width too: 16 pixels at 300 dpi on a 360 point chart, 25 on a 618 point one).</item>
    /// </list>
    /// Turned group labels take more room, by how much is not known, so their frame keeps the
    /// template's bottom. A chart for No Printer is printed as its template lays it out.
    /// </summary>
    private (double Left, double Top, double Right, double Bottom)? PlotFrameAsPrinted(ChartObject chart)
    {
        if (chart.PlotFrame is not { } f)
            return null;
        double heightPt = chart.Bounds.Height / 20.0, widthPt = chart.Bounds.Width / 20.0;
        if (!_printerBound || chart.Kind != ChartKind.Column || heightPt <= 0 || widthPt <= 0)
            return f;
        if (chart.Title.Length > 0 && chart.TitleArea is { } title)
            f.Top = title.Bottom + 6.1 / heightPt;
        if (!chart.CategoryLabelsTurned && GroupTitleBottomAsPrinted(chart) is double titleBottom
            && CellPoints(chart.CategoryAxisTitleFont) is double titleCell && CellPoints(chart.CategoryLabelFont) is double labelCell)
            f.Bottom = (titleBottom - titleCell - 2.8 - labelCell - 0.0091 * widthPt) / heightPt;
        return f.Top < f.Bottom ? f : chart.PlotFrame;
    }

    // Where the text of a bar chart's group axis title ends, in points from the chart's top, as
    // Crystal prints the chart on a printer (see PlotFrameAsPrinted); null where it is printed
    // where the template places it.
    private double? GroupTitleBottomAsPrinted(ChartObject chart)
    {
        double heightPt = chart.Bounds.Height / 20.0;
        if (!_printerBound || chart.Kind != ChartKind.Column || heightPt <= 0
            || chart.CategoryAxisTitle.Length == 0 || chart.CategoryAxisTitleArea is null)
            return null;
        if (chart.ShowLegend && chart.LegendPosition == ChartLegendPosition.Bottom)
            return chart.LegendArea is { } legend ? legend.Top * heightPt - 3.4 : null;
        return (1 - 0.0304) * heightPt;
    }

    // The group axis title's place: the template's, or, on a printer, a place as tall as its
    // text that ends where Crystal ends it; the engine centres the title on it.
    private (double Left, double Top, double Right, double Bottom)? GroupTitleAreaAsPrinted(ChartObject chart)
    {
        double heightPt = chart.Bounds.Height / 20.0;
        if (chart.CategoryAxisTitleArea is { } a && GroupTitleBottomAsPrinted(chart) is double bottom
            && CellPoints(chart.CategoryAxisTitleFont) is double cell)
            return (a.Left, (bottom - cell) / heightPt, a.Right, bottom / heightPt);
        return chart.CategoryAxisTitleArea;
    }

    // A chart text's line, ascent and descent, in points: the font's em times its cell's share.
    private static double? CellPoints(ChartFont font) =>
        font.Name is string family && WinMetrics.TryGetValue(family, out var m) && font.SizePt is double size && size > 0
            ? size * (m.WinAscent + m.WinDescent) / 2048.0
            : null;

    // The thickness of a tilted pie's side, in points per template unit and point of the
    // chart's size (the square root of its width times its height). The runtime drew the
    // side of a 711 by 531 point chart 40.3 points deep for 700 units and 17.3 for 300, and
    // of a 360 by 216 point chart 7.7 points for 300, whatever the tilt.
    private const double PieDepthPerUnit = 9.376e-5;

    /// <summary>
    /// Where and how Crystal draws a pie, which the chart's template holds (see
    /// ChartTemplateReader). Crystal lays a pie out in the template's plot frame, ended a
    /// little short of the legend where the legend reaches into it: the pie is 84.5% of the
    /// frame's width or height, whichever is less, centred in it, however much it is tilted.
    /// A tilted pie's top is an ellipse flattened by its tilt with its side below, and its
    /// slices start where the template says, at the top by default, and run clockwise. Moving
    /// the frame's edges one at a time in a copy of a report rendered through the runtime
    /// moved and sized the pie so. The engine draws a pie in its plot area's Bounds at its
    /// PointWidth, and a disc seen at an angle through ThreeDProperties.
    /// </summary>
    private static void WritePieLayout(XmlWriter w, ChartObject chart,
        (double Left, double Top, double Right, double Bottom) frame)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        double widthPt = chart.Bounds.Width / 20.0, heightPt = chart.Bounds.Height / 20.0;
        var view = widthPt > 0 && heightPt > 0 ? chart.PieView : null;
        double depthPt = Math.Max(0, view?.Depth ?? 0) * PieDepthPerUnit * Math.Sqrt(widthPt * heightPt);
        // The runtime centres the pie with its side an eighth of the side's depth above the
        // frame's centre: 21 pixels at 300 dpi for a side of 168, 9 for 72, 4 for 33.
        double raised = depthPt > 0 ? Math.Min(depthPt / 8 / heightPt, frame.Top) : 0;
        w.WriteStartElement("PlotArea", RdlNs);
        w.WriteElementString("Bounds", RdlNs, string.Create(inv,
            $"{frame.Left * 100:0.##}% {(frame.Top - raised) * 100:0.##}% {frame.Right * 100:0.##}% {(frame.Bottom - raised) * 100:0.##}%"));
        w.WriteEndElement(); // PlotArea
        w.WriteElementString("PointWidth", RdlNs, "85");
        if (view is not { } disc)
            return;
        w.WriteStartElement("ThreeDProperties", RdlNs);
        w.WriteElementString("Enabled", RdlNs, "true");
        w.WriteElementString("Inclination", RdlNs, Math.Clamp(disc.Tilt, 0, 90).ToString(inv));
        w.WriteElementString("Rotation", RdlNs, disc.Rotation.ToString(inv));
        w.WriteElementString("DepthRatio", RdlNs, (depthPt / widthPt * 100).ToString("0.###", inv));
        w.WriteEndElement(); // ThreeDProperties
    }

    private static void WriteChartGrouping(XmlWriter w, string name, string groupExpr, string? sortExpr = null,
        string? firstGroupExpr = null, bool descending = false)
    {
        // Named per chart: a report with two charts over the same field (Top5USA-piechart's
        // bar and pie) otherwise declares the same grouping name twice, which the engine
        // rejects outright ("Duplicate Grouping name").
        w.WriteStartElement("Grouping", RdlNs);
        w.WriteAttributeString("Name", name);
        w.WriteStartElement("GroupExpressions", RdlNs);
        if (firstGroupExpr is not null)
            w.WriteElementString("GroupExpression", RdlNs, firstGroupExpr);
        w.WriteElementString("GroupExpression", RdlNs, groupExpr);
        w.WriteEndElement(); // GroupExpressions
        w.WriteEndElement(); // Grouping
        if (sortExpr is not null)
        {
            w.WriteStartElement("Sorting", RdlNs);
            w.WriteStartElement("SortBy", RdlNs);
            w.WriteElementString("SortExpression", RdlNs, sortExpr);
            if (descending)
                w.WriteElementString("Direction", RdlNs, "Descending");
            w.WriteEndElement(); // SortBy
            w.WriteEndElement(); // Sorting
        }
    }

    // An axis with Crystal's title, label size and gridlines. Without an axis element the
    // engine draws no axis at all: no labels, no scale, no title.
    private void WriteChartAxis(XmlWriter w, string element, string title, ChartFont titleFont,
        ChartFont labelFont, bool gridLines, bool verticalTitle,
        (double Left, double Top, double Right, double Bottom)? titleArea, bool crystalScale = false,
        string? labelAlign = null, string? labelVerticalAlign = null)
    {
        w.WriteStartElement(element, RdlNs);
        w.WriteStartElement("Axis", RdlNs);
        w.WriteElementString("Visible", RdlNs, "true");
        WriteChartFontStyle(w, labelFont, textAlign: labelAlign, verticalAlign: labelVerticalAlign);
        if (title.Length > 0)
        {
            w.WriteStartElement("Title", RdlNs);
            w.WriteElementString("Caption", RdlNs, title);
            // Crystal turns the value-axis title to run up the axis. The engine can turn
            // text only to run down (tb-rl); that is the nearest it has.
            WriteChartFontStyle(w, titleFont, writingMode: verticalTitle ? "tb-rl" : null);
            WriteChartArea(w, titleArea);
            w.WriteEndElement(); // Title
        }
        if (gridLines)
        {
            w.WriteStartElement("MajorGridLines", RdlNs);
            w.WriteElementString("ShowGridLines", RdlNs, "true");
            w.WriteStartElement("Style", RdlNs);
            WriteThinBorder(w);
            w.WriteEndElement(); // Style
            w.WriteEndElement(); // MajorGridLines
        }
        // Crystal picks a value axis's ends and interval from the data: an interval of 1, 2, 4
        // or 5 times a power of ten, with zero on the axis and each end the first interval at or
        // beyond the data (241 runs 0 to 280 by 40). The engine's own scale takes about ten
        // intervals of 1, 2 or 5 (0 to 260 by 20); Scale asks it for Crystal's.
        if (crystalScale)
            w.WriteElementString("Scale", RdlNs, "Crystal");
        w.WriteEndElement(); // Axis
        w.WriteEndElement(); // element
    }

    // A title's place in the chart, which it is centred on.
    private static void WriteChartArea(XmlWriter w, (double Left, double Top, double Right, double Bottom)? area)
    {
        if (area is { } a)
            w.WriteElementString("Bounds", RdlNs, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{a.Left * 100:0.##}% {a.Top * 100:0.##}% {a.Right * 100:0.##}% {a.Bottom * 100:0.##}%"));
    }

    private void WriteChartFontStyle(XmlWriter w, ChartFont font, bool border = false,
        string? writingMode = null, (string Across, string Down)? padding = null, string? textAlign = null,
        string? verticalAlign = null)
    {
        w.WriteStartElement("Style", RdlNs);
        if (border)
            WriteThinBorder(w);
        if (!string.IsNullOrEmpty(font.Name))
            w.WriteElementString("FontFamily", RdlNs, font.Name);
        if (font.SizePt is double size && size > 0)
            w.WriteElementString("FontSize", RdlNs,
                size.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "pt");
        if (font.Bold)
            w.WriteElementString("FontWeight", RdlNs, "Bold");
        if (font.Italic)
            w.WriteElementString("FontStyle", RdlNs, "Italic");
        if (writingMode is not null)
            w.WriteElementString("WritingMode", RdlNs, writingMode);
        if (textAlign is not null)
            w.WriteElementString("TextAlign", RdlNs, textAlign);
        if (verticalAlign is not null)
            w.WriteElementString("VerticalAlign", RdlNs, verticalAlign);
        if (padding is { } pad)
        {
            w.WriteElementString("PaddingLeft", RdlNs, pad.Across);
            w.WriteElementString("PaddingRight", RdlNs, pad.Across);
            w.WriteElementString("PaddingTop", RdlNs, pad.Down);
            w.WriteElementString("PaddingBottom", RdlNs, pad.Down);
        }
        w.WriteEndElement(); // Style
    }

    // Crystal draws a chart for the device its report is formatted for. Where that is the screen
    // (No Printer) its frames and grid lines are one screen pixel wide, 0.75pt: the engine draws
    // them in whole pixels, rounding the width down, and 1pt is the width that gives one. Where it
    // is a printer they are about half that, 0.36pt.
    private void WriteThinBorder(XmlWriter w)
    {
        w.WriteStartElement("BorderStyle", RdlNs);
        w.WriteElementString("Default", RdlNs, "Solid");
        w.WriteEndElement();
        w.WriteStartElement("BorderColor", RdlNs);
        w.WriteElementString("Default", RdlNs, "Black");
        w.WriteEndElement();
        w.WriteStartElement("BorderWidth", RdlNs);
        w.WriteElementString("Default", RdlNs, _printerBound ? "0.36pt" : "1pt");
        w.WriteEndElement();
    }

    // A Matrix cell's textbox, styled as the cross-tab draws that cell: its own format, the
    // grid's lines and the cell margin (see CrossTabGrid.Style).
    private void WriteMatrixTextbox(XmlWriter w, string value, ObjectFormat? format, CrossTabGrid grid)
    {
        w.WriteStartElement("Textbox", RdlNs);
        w.WriteAttributeString("Name", $"Textbox_{++_textboxCounter}");
        w.WriteElementString("Value", RdlNs, value);
        var (style, inset) = grid.Style(format);
        WriteObjectStyle(w, style, value, inset);
        w.WriteEndElement();
    }

    private static void WriteItemVisibility(XmlWriter w, string? hiddenExpr)
    {
        if (hiddenExpr is null) return;
        w.WriteStartElement("Visibility", RdlNs);
        w.WriteElementString("Hidden", RdlNs, hiddenExpr);
        w.WriteEndElement();
    }

    // Whether a section is left out: by its suppress formula, which supersedes the checkbox when
    // both are present (Crystal keeps the stale static bit set alongside an attached formula),
    // by the checkbox, or because it is blank.
    private string? SectionHidden(Section section, ReportDefinition? report) =>
        EitherHidden(TranspileSuppressFormula(section.SuppressFormula, report) ?? (section.Suppress ? "true" : null),
            report is null ? null : BlankSectionHidden(section, report));

    // Emit a TableRow <Visibility> from the section's suppression.
    private void WriteRowVisibility(XmlWriter w, Section section, ReportDefinition? report)
    {
        string? expr = SectionHidden(section, report);
        if (expr is null) return;
        w.WriteStartElement("Visibility", RdlNs);
        w.WriteElementString("Hidden", RdlNs, expr);
        w.WriteEndElement();
    }

    /// <summary>
    /// Suppress Blank Section on a section of fields, as a Hidden expression: true where every
    /// field prints nothing. Crystal leaves such a section out, its height with it, on the
    /// records where it is blank: a page header of three title formulas that print empty put
    /// two budget reports' pages 0.68in below Crystal's, and a summary's empty group headers a
    /// gap above every group. A field prints nothing where it is text and empty, where its own
    /// suppress formula is true, and in the details where Suppress If Duplicated hides it: a
    /// details line of names that repeat and amounts a parameter suppresses prints on a
    /// group's first record alone, and takes no room on the others. Null for a section with
    /// anything else in it - text, a line, a picture, a number nothing hides, which prints 0
    /// when it is nothing - or with a suppress formula of its own or one that does not
    /// translate; those are left as they were. A section written free-form in the body, a
    /// report header, is not decided by this.
    /// A subreport set to Suppress Blank Subreport prints nothing where it has no records, not
    /// even its frame (<see cref="BlankSubreportField"/>): a work order's equipment and comments
    /// take no room under a task with none. A section of such subreports alone may have a
    /// suppress formula as well, which hides it on other records.
    /// </summary>
    private string? BlankSectionHidden(Section section, ReportDefinition report)
    {
        var blankSubreports = Root is null || ReferenceEquals(Root, report)
            ? BlankSubreports(report).Select(s => s.Sub).ToHashSet() : [];
        bool subreportsAlone = section.Objects.Any(blankSubreports.Contains)
            && section.Objects.All(o => blankSubreports.Contains(o) || o.SuppressOverride == true && o.SuppressFormula is null);
        if (!section.SuppressBlank || (section.Suppress || section.SuppressFormula is not null) && !subreportsAlone)
            return null;
        var knownFields = BuildKnownFieldsMap(report);
        var parameterMap = BuildParameterMap(report);
        var noGroups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tests = new List<string>();
        foreach (var obj in section.Objects)
        {
            if (obj.SuppressOverride == true && obj.SuppressFormula is null)
                continue;   // never prints
            if (obj is SubreportObject sub && blankSubreports.Contains(sub))
            {
                tests.Add($"(Fields!{BlankSubreportField(sub)}.Value = 1)");
                continue;
            }
            if (obj is not FieldObject { SummaryFunction: null } field)
                return null;
            string? suppressed = obj.SuppressFormula is null ? null : CellSuppressed(obj, report);
            if (obj.SuppressFormula is not null && suppressed is not ['=', ..])
                return null;
            string value = PlacedFieldValue(field, report, knownFields, noGroups, parameterMap);
            if (!value.StartsWith('='))
                return null;
            var hides = new List<string>();
            if (suppressed is not null)
                hides.Add($"({suppressed[1..]})");
            if (SuppressedIfDuplicated(obj, section) && DuplicateHiddenExpression(value, report) is { } duplicate)
                hides.Add($"({duplicate[1..]})");
            if (PrintsText(field, report))
                hides.Add($"(IsNothing({value[1..]}) OrElse CStr({value[1..]}) = \"\")");
            if (hides.Count == 0)
                return null;
            tests.Add(hides.Count == 1 ? hides[0] : $"({string.Join(" OrElse ", hides)})");
        }
        return tests.Count == 0 ? null : "=" + string.Join(" AndAlso ", tests);
    }

    // A field whose value is text: a string column, parameter or formula.
    private static bool PrintsText(FieldObject field, ReportDefinition report)
    {
        string name = field.FieldName.Trim('{', '}');
        if (name.StartsWith('?'))
            return report.Fields.OfType<ParameterField>().Any(p =>
                string.Equals(p.Name, name[1..], StringComparison.OrdinalIgnoreCase) && p.DataType == "String");
        string bare = NormalizeFieldName(name);
        if (name.StartsWith('@'))
            return report.Fields.OfType<FormulaField>().Any(f =>
                string.Equals(FieldKey(f), bare, StringComparison.OrdinalIgnoreCase) && f.ResultType == "String");
        var columns = report.Fields.OfType<DatabaseField>().Where(f =>
            string.Equals(f.Name, bare, StringComparison.OrdinalIgnoreCase)
            || string.Equals(f.ColumnName, bare, StringComparison.OrdinalIgnoreCase)).ToList();
        return columns.Count > 0 && columns.All(f => f.DataType == "String");
    }

    // Transpile a Crystal suppress formula into an RDL Hidden expression.
    // Returns null when there is no formula or it cannot be transpiled
    // (variable-based formulas fall back to "" — never hide on those).
    /// <summary>
    /// An object's own Suppress formula as a Hidden expression, null when it has none or it
    /// does not translate. CurrentFieldValue is the object's own value: JournalEntry's debit
    /// and credit columns are suppressed where "currentfieldvalue = 0". Only a placed field
    /// has one this can name; for a summary or a text object the formula is left out, and
    /// the object prints, as all of them did.
    /// </summary>
    private static string? ObjectSuppressExpression(ReportObject obj, ReportDefinition? report)
    {
        if (string.IsNullOrWhiteSpace(obj.SuppressFormula)) return null;
        string text = obj.SuppressFormula;
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"\bCurrentFieldValue\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            if (obj is not FieldObject { SummaryFunction: null } field) return null;
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\bCurrentFieldValue\b",
                "{" + (OwnColumn(field.TableName, field.FieldName) is null ? "" : field.TableName + ".") + field.FieldName.Trim('{', '}') + "}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        return TranspileSectionFormula(text, "ObjectSuppress", report);
    }

    /// <summary>
    /// Crystal's Suppress If Duplicated on a field in the details: the field prints only on
    /// a record whose value differs from the record printed before it, so a column repeating
    /// one value prints it once, on the first record of the run. A new group starts the
    /// comparison again, and so does a new page, which this does not follow. In a group
    /// section the Crystal runtime prints such a field in every instance, as it prints here.
    /// </summary>
    private static bool SuppressedIfDuplicated(ReportObject obj, Section section) =>
        section.Type == SectionType.Details
        && obj is FieldObject { SummaryFunction: null, Format.SuppressIfDuplicated: true }
            or TextObject { Format.SuppressIfDuplicated: true };

    /// <summary>
    /// The Hidden expression for a text object set to Suppress If Duplicated in the details.
    /// Its text is the same on every record, so Crystal prints it on the first record and on
    /// the first of each instance of the innermost group, where the comparison starts again,
    /// and on no other: a heading beside a list prints once, beside its first line.
    /// </summary>
    private static string TextDuplicateHiddenExpression(ReportDefinition report) =>
        report.Groups.Count == 0
            ? "=RowNumber(Nothing) > 1"
            : $"=RowNumber(\"Group{report.Groups.Count}\") > 1";

    /// <summary>A details cell's Hidden for <see cref="SuppressedIfDuplicated"/>, or null.</summary>
    private static string? DetailDuplicateHidden(ReportObject? obj, string value, ReportDefinition report) =>
        obj is FieldObject { SummaryFunction: null, Format.SuppressIfDuplicated: true }
            ? DuplicateHiddenExpression(value, report)
            : null;

    /// <summary>
    /// The Hidden expression for <see cref="SuppressedIfDuplicated"/>: the value equals the
    /// record before's, and that record is in the same instance of every group. Null when
    /// the value is not a plain field, which the record before cannot be read for. On the
    /// first record Previous is null and the value prints; in a table, Previous is scoped to
    /// it later (ScopeRecordFunctionsInTables), so it reads the record printed before rather
    /// than the one read before. A string formula that writes a line break is compared without
    /// the trimming of its last one that its value is printed with (WithoutFinalLineBreak).
    /// </summary>
    private static string? DuplicateHiddenExpression(string value, ReportDefinition report)
    {
        if (IsWithoutFinalLineBreak(value))
            value = "=" + value["=IIf(Right(".Length..value.IndexOf(',')];
        if (!System.Text.RegularExpressions.Regex.IsMatch(value, @"^=Fields![A-Za-z_][A-Za-z0-9_]*\.Value$"))
            return null;
        var sb = new StringBuilder($"={value[1..]} = Previous({value[1..]})");
        foreach (var grp in report.Groups)
        {
            string f = $"Fields!{GroupFieldName(grp)}.Value";
            sb.Append($" AndAlso {IntervalStart(f, grp.Condition)} = {IntervalStart($"Previous({f})", grp.Condition)}");
        }
        return sb.ToString();
    }

    // An object's own Suppress formula, for a table cell holding it. Crystal leaves the object
    // out where the formula is true and keeps its room: a statement's group header totals,
    // suppressed "{?level} <> 1", printed on every header line, and a trial balance's opening
    // and net columns, suppressed by a parameter, printed beside the period's. The cell's
    // textbox is hidden and the row keeps its height.
    private static string? CellSuppressed(ReportObject? obj, ReportDefinition report) =>
        obj is { SuppressOverride: null } ? ObjectSuppressExpression(obj, report) : null;

    // Hidden where either is.
    private static string? EitherHidden(string? a, string? b) => (a, b) switch
    {
        (null or "false", _) => b,
        (_, null or "false") => a,
        ("true", _) or (_, "true") => "true",
        _ => $"=({a![1..]}) OrElse ({b![1..]})",
    };

    private static string? TranspileSuppressFormula(string? crystalFormula, ReportDefinition? report = null) =>
        TranspileSectionFormula(crystalFormula, "SectionSuppress", report);

    private static string? TranspileNewPageBeforeFormula(string? crystalFormula, ReportDefinition? report = null) =>
        TranspileSectionFormula(crystalFormula, "SectionNewPageBefore", report);

    private static string? TranspileNewPageAfterFormula(string? crystalFormula, ReportDefinition? report = null) =>
        TranspileSectionFormula(crystalFormula, "SectionNewPageAfter", report);

    private static string? TranspileBackColorFormula(string? crystalFormula, ReportDefinition? report = null) =>
        TranspileSectionFormula(crystalFormula, "SectionBackColor", report);

    /// <summary>
    /// Rewrites a reference to Crystal's built-in "Group #N Name" field into the group's
    /// own field. Those are not columns and no DataSet declares them, so left as written
    /// the engine rejects the whole expression with "Field 'Group__N_Name' not found" -
    /// fatal when the expression is a table's visibility. The placed-object paths already
    /// resolve these through their own lookup; section formulas are transpiled straight
    /// from Crystal text and so need the same substitution applied afterwards.
    /// </summary>
    private static string ResolveGroupNameFields(string expr, ReportDefinition? report)
    {
        if (report is null || report.Groups.Count == 0
            || !expr.Contains("Group__", StringComparison.OrdinalIgnoreCase))
            return expr;

        return GroupNameFieldReference.Replace(expr, m =>
            int.TryParse(m.Groups[1].Value, out int n) && n >= 1 && n <= report.Groups.Count
                ? GroupNameExpression(report.Groups[n - 1])
                : m.Value);
    }

    /// <summary>
    /// The "Group #N Name" key for a reference to a group's name. Older reports name the
    /// field "Group #N" alone, placed or embedded in a text as "{Group #1}", and Crystal
    /// prints the group's name for it as for "Group #N Name"; it printed as "[Group #1]".
    /// </summary>
    private static string GroupNameFieldKey(string reference) =>
        GroupNumberAlone.IsMatch(reference) ? reference.Trim() + " Name" : reference;

    private static readonly System.Text.RegularExpressions.Regex GroupNumberAlone =
        new(@"^\s*Group #\d+\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The sanitised form of Crystal's "Group #N Name" special field.</summary>
    private static readonly System.Text.RegularExpressions.Regex GroupNameFieldReference =
        new(@"Fields!Group__(\d+)_Name\.Value",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static string? TranspileSectionFormula(string? crystalFormula, string debugName,
        ReportDefinition? report = null)
    {
        if (string.IsNullOrWhiteSpace(crystalFormula)) return null;
        if (debugName == "SectionSuppress" && report is not null)
            crystalFormula = PrintTimeVariables.WithEndOfReportFlagsUnset(crystalFormula, report);
        string expr = FormulaTranspiler.ToRdlExpression(new FormulaField
        {
            Name = debugName,
            FormulaText = crystalFormula,
            Syntax = FormulaSyntax.Crystal
        });
        expr = ResolveGroupNameFields(expr, report);
        if (string.IsNullOrWhiteSpace(expr) || expr is "=\"\"" or "=") return null;
        // A suppress or new-page formula that reads Next past the last record, or Previous
        // before the first, is null, and Crystal takes a null condition as false: the
        // section prints and no page starts. "{x} <> Next({x})" breaks after every group
        // but the last. The engine's Next and Previous are Nothing there, and compared they
        // can give True, so the condition is False wherever one it reads is Nothing.
        if (debugName is "SectionSuppress" or "SectionNewPageBefore" or "SectionNewPageAfter" or "ObjectSuppress"
            && ContainsRecordFunction(expr))
        {
            var calls = new List<string>();
            Formula.CrystalFormulaParser.Instance.CollectRecordReads(crystalFormula, calls);
            if (calls.Count > 0)
                expr = $"=IIf({string.Join(" Or ", calls.Distinct().Select(c => $"IsNothing({c})"))}, False, {expr[1..]})";
        }
        return expr;
    }

    // Crystal's Next and Previous read the record after or before the current one, in the
    // order the report prints its records.
    private static readonly System.Text.RegularExpressions.Regex RecordFunctionCall =
        new(@"\b(Next|Previous)\(");

    private static bool ContainsRecordFunction(string expr) => RecordFunctionCall.IsMatch(expr);

    /// <summary>
    /// Next and Previous scoped to the table they are read in, where they name no scope. The
    /// engine's Next and Previous with no scope walk the scope the expression is in: inside a
    /// group, that instance of the group, so the last record of a group has no Next; in the
    /// details of a table, the DataSet's rows in the order they were read, before the table
    /// sorted and grouped them. Crystal's Next is the record printed after this one, across
    /// groups. Scoped to the table they walk its rows as it prints them, from the row an
    /// expression is evaluated on: a group header's first record, a footer's last.
    /// </summary>
    internal static string ScopeRecordFunctions(string expr, string scope)
    {
        var sb = new StringBuilder(expr.Length + 32);
        int last = 0;
        foreach (System.Text.RegularExpressions.Match m in RecordFunctionCall.Matches(expr))
        {
            if (m.Index < last || InStringLiteral(expr, m.Index)) continue;
            int open = m.Index + m.Length - 1, depth = 0, close = -1;
            bool scoped = false, quoted = false;
            for (int i = open; i < expr.Length && close < 0; i++)
            {
                char c = expr[i];
                if (c == '"') quoted = !quoted;
                else if (quoted) continue;
                else if (c == '(') depth++;
                else if (c == ')' && --depth == 0) close = i;
                else if (c == ',' && depth == 1) scoped = true;
            }
            if (close < 0 || scoped) continue;
            sb.Append(expr, last, close - last).Append(", \"").Append(scope).Append('"');
            last = close;
        }
        return sb.Append(expr, last, expr.Length - last).ToString();
    }

    private static bool InStringLiteral(string expr, int index) => expr.Take(index).Count(c => c == '"') % 2 == 1;

    // Crystal summary function → SSRS/RDL aggregate function name
    private static string RdlAggregateFunction(AggregateFunction? fn) => fn switch
    {
        AggregateFunction.Count => "Count",
        AggregateFunction.DistinctCount => "CountDistinct",
        AggregateFunction.Average => "Avg",
        AggregateFunction.Maximum => "Max",
        AggregateFunction.Minimum => "Min",
        AggregateFunction.StandardDeviation => "StDev",
        AggregateFunction.Variance => "Var",
        AggregateFunction.Percentage => "Percentage",   // label only — see BuildSummaryExpression for the value
        _ => "Sum"   // null (plain numeric column heuristic) and Sum
    };

    // Full "=..." value expression for a (possibly summarized) field. Percentage is not
    // a single RDL function — so it needs its own two-part expression rather than a simple
    // "=Func(...)" wrap. Sum() with no explicit scope auto-scopes to the enclosing table
    // group when nested in one, and is divided by the sum over the scope it is a share of:
    // the grouping Crystal's "Percentage of" names (percentageScope, see PercentageScope),
    // or the whole DataSet for the grand total.
    private string BuildSummaryExpression(AggregateFunction? fn, string sanitizedFieldRef, string? percentageScope = null) => fn switch
    {
        null when _footerFormulaExpressions.TryGetValue(sanitizedFieldRef, out var footer) => footer,
        null => $"=Fields!{sanitizedFieldRef}.Value",
        AggregateFunction.Percentage =>
            $"=Sum(Fields!{sanitizedFieldRef}.Value) / Sum(Fields!{sanitizedFieldRef}.Value, \"{percentageScope ?? "DataSet1"}\") * 100",
        _ => $"={RdlAggregateFunction(fn)}(Fields!{sanitizedFieldRef}.Value)"
    };

    // The grouping a percentage written in group level ownLevel divides by: the group Crystal
    // says it is a share of (FieldObject.PercentageOfGroupLevel), when that group encloses
    // this one and so is in scope here; null for the grand total. pct_base_innergroup's city
    // percentages are shares of their country, and printed 6.48% for Crystal's 27.33%.
    private static string? PercentageScope(FieldObject field, int ownLevel) =>
        field.PercentageOfGroupLevel is int level && level < ownLevel ? $"Group{level + 1}" : null;

    private static bool IsNumericType(string? dataType) => dataType switch
    {
        "Float64" or "Float32" or "Decimal" or "Currency" or
        "Integer" or "Int16" or "Int32" or "Int64" => true,
        _ => false
    };

    // A formula body of nothing but blanks and // comments.
    private static bool HoldsNoCode(string? formula) =>
        (formula ?? string.Empty).Split('\n').All(line =>
            line.Trim() is var t && (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal)));

    /// <summary>
    /// A twip measurement, in points, exactly.
    ///
    /// This used to emit inches to three decimal places, and a thousandth of an inch is
    /// 0.3px at 300dpi - so every dimension lost up to half a pixel and, on a table row,
    /// that loss is a pitch rather than a one-off. Country-Region-Sort's rows start aligned
    /// with the real engine's and end 13px above them by the bottom of the page, from a
    /// per-row error of about a quarter of a pixel.
    ///
    /// Inches cannot fix this by adding digits: a twip is 1/1440in, whose decimal expansion
    /// repeats, so no finite number of decimal places is exact. Points can - a twip is
    /// exactly 0.05pt, so twips/20 always terminates within two decimal places and the
    /// conversion is lossless for every integer input.
    /// </summary>
    private static string TwipsToRdl(int twips) => $"{twips / 20.0:0.##}pt";

    private static string MapDataSourceKind(DataSourceKind kind) => kind switch
    {
        DataSourceKind.Odbc => "ODBC",
        DataSourceKind.OleDb => "OLEDB",
        DataSourceKind.Native => "SQL",
        DataSourceKind.Dataset => "SQL",
        _ => "SQL"
    };

    /// <summary>
    /// The column holding a top or bottom N group's rank: 1 for the group the summary ranks
    /// first (highest for a top N, lowest for a bottom N), within the groups above it.
    /// </summary>
    public static string TopNRankField(int groupLevel) => $"CrystalTopNRank{groupLevel}";

    /// <summary>
    /// The column numbering a group's runs. A group in original order takes the records as they
    /// come, once the groups above it have sorted them, and starts an instance wherever its
    /// value or a group's above it changes, so one value can head several instances. The groups
    /// inside it and the record sort fields sort the records of each instance. Where its
    /// direction is given by a formula and the report leaves null values as they are ("Convert
    /// Database NULL Values to Default" off), nothing inside it sorts: every group inside breaks
    /// on its runs too and the details print as they came. The renderer numbers the runs
    /// (RptEngine's TableJoiner.AddGroupRuns), and the group breaks and sorts on the number
    /// before its value.
    /// </summary>
    public static string GroupRunField(int groupLevel) => $"CrystalGroupRun{groupLevel}";

    /// <summary>
    /// The column that is 1 on each record a subreport has no records for. Crystal leaves out a
    /// section set to Suppress Blank Section where its subreports, set to Suppress Blank
    /// Subreport, are blank. An RDL section cannot ask its subreport, so the renderer, which
    /// has the data of both, says it (RptEngine's TableJoiner.AddBlankSubreports).
    /// </summary>
    public static string BlankSubreportField(SubreportObject sub) => $"CrystalBlankSubreport_{SanitizeName(sub.Name)}";

    /// <summary>
    /// The subreports <see cref="BlankSubreportField"/> tells of, with what selects the records
    /// of each: pairs of a column of its own and the report's column it equals, none where it
    /// prints all it is given. One selected in any other way, or by a formula or a parameter of
    /// the report, is left out, and its section keeps its room.
    /// </summary>
    public static IEnumerable<(SubreportObject Sub, IReadOnlyList<(string Own, string Outer)> Keys)> BlankSubreports(ReportDefinition report)
    {
        foreach (var sub in report.Sections.Where(s => s.SuppressBlank).SelectMany(s => s.Objects).OfType<SubreportObject>())
            if (sub is { SuppressBlank: true, OnDemand: false, Report: not null, Name.Length: > 0 } && SelectionKeys(sub) is { } keys)
                yield return (sub, keys);
    }

    private static readonly System.Text.RegularExpressions.Regex LinkTest = new(
        @"^\s*\(?\s*(?:\{(?<own>[^{}?@#%]+)\}\s*=\s*\{\?(?<param>[^{}]+)\}|\{\?(?<param>[^{}]+)\}\s*=\s*\{(?<own>[^{}?@#%]+)\})\s*\)?\s*$");

    private static List<(string Own, string Outer)>? SelectionKeys(SubreportObject sub)
    {
        string selection = System.Text.RegularExpressions.Regex.Replace(sub.Report!.RecordSelectionFormula ?? "", @"//[^\r\n]*", "").Trim();
        var keys = new List<(string, string)>();
        if (selection.Length == 0) return keys;
        foreach (string test in System.Text.RegularExpressions.Regex.Split(selection, @"\band\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            if (LinkTest.Match(test) is not { Success: true } m) return null;
            string param = m.Groups["param"].Value.Trim();
            string outer = sub.Links.TryGetValue(param, out var linked) ? linked
                : param.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase) ? param[3..] : "";
            outer = outer.Trim('{', '}');
            if (outer.Length == 0 || outer[0] is '@' or '?' or '#' or '%') return null;
            keys.Add((m.Groups["own"].Value.Trim(), outer));
        }
        return keys;
    }

    /// <summary>
    /// Whether a group breaks on its runs (<see cref="GroupRunField"/>): one in original order,
    /// or inside one nothing sorts in, on a database column or a formula. The renderer reads a
    /// column's values from the data and evaluates a formula's on each record.
    /// </summary>
    public static bool GroupsByRun(ReportDefinition report, GroupDefinition group) =>
        group.Condition == GroupCondition.EachValue && group.TopN is null
        && group.FieldName.Length > 0
        && (group.SortOrder == GroupSortOrder.OriginalOrder && InRecordOrder(report)
            || KeepsRecordOrder(report, group.Level));

    // Whether the records at a group level, or the details (int.MaxValue), keep the order they
    // came in, no sort of their own deciding anything: under a group whose formula puts it in
    // original order, in a report that leaves null values as they are.
    private static bool KeepsRecordOrder(ReportDefinition report, int level) =>
        !report.ConvertDatabaseNulls && InRecordOrder(report)
        && report.Groups.Any(g => g.Level <= level && g.SortOrder == GroupSortOrder.OriginalOrder && g.SortOrderFormula is not null);

    // Whether the data a renderer is given has the records in Crystal's order: a report that
    // reads one table, or several no link joins, whose rows the renderer combines as Crystal
    // does (TableJoiner.Join). Records from linked tables come in the order Crystal joins them,
    // which the data need not have, and their groups keep sorting on the value.
    private static bool InRecordOrder(ReportDefinition report) =>
        report.TableLinks.Count == 0 || TablesRead(report) <= 1;

    // The tables Crystal reads records from: those a field, a formula or a link names. A table
    // the report lists and nothing reads, a second copy of the first table's procedure, say,
    // Crystal leaves out of the query, and the records come as the one table has them.
    private static int TablesRead(ReportDefinition report)
    {
        var tables = report.DataSources.SelectMany(d => d.Tables)
            .Select(t => t.Alias.Length > 0 ? t.Alias : t.Name).ToList();
        if (tables.Count <= 1) return tables.Count;
        var formulas = report.Fields.OfType<FormulaField>().Select(f => f.FormulaText)
            .Concat(report.Sections.SelectMany(s => new[] { s.SuppressFormula, s.NewPageBeforeFormula,
                s.NewPageAfterFormula, s.NewPageAfterRecordsFormula, s.BackColorFormula }))
            .Append(report.RecordSelectionFormula).Append(report.GroupSelectionFormula)
            .Where(f => !string.IsNullOrEmpty(f)).ToList();
        return tables.Count(t =>
            report.Fields.OfType<DatabaseField>().Any(f => string.Equals(f.TableName, t, StringComparison.OrdinalIgnoreCase))
            || report.TableLinks.Any(l => string.Equals(l.SourceTable, t, StringComparison.OrdinalIgnoreCase)
                || string.Equals(l.TargetTable, t, StringComparison.OrdinalIgnoreCase))
            || formulas.Any(f => f!.Contains("{" + t + ".", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The data column that holds where a chart level in original order comes among the
    /// records. Crystal charts such a level as the records come: a category starts wherever
    /// its value, or a category's above it, changes from one record to the next, so a month
    /// that comes back in the next year is a category of its own; the series are listed in
    /// the order their values first appear. The records are the ones the chart's section
    /// charts, a group's for a chart in its header or footer, in the order the report's
    /// groups leave them. The renderer numbers both from 1
    /// (RptEngine's TableJoiner.AddChartOrders), a category by its run and a series by its
    /// value's first record, and the chart breaks a category on the number before its value
    /// and sorts either on it. Where the data has no such column the number is empty on every
    /// record, and the level breaks on its value alone.
    /// </summary>
    public static string ChartOrderField(int chartIndex, int level) => $"CrystalChartOrder{chartIndex}_{level}";

    /// <summary>
    /// Whether a chart level is charted in the order the records come
    /// (<see cref="ChartOrderField"/>): a level of the chart's own "on change of", in original
    /// order, on a database column, in a report whose records come as its one table has them
    /// (TablesRead) but for its groups: each sorted on a column's values, which
    /// leaves the records of one value in the order they came. A record sort, or a group
    /// ranked, on a date's interval, in a specified order or itself in original order, puts
    /// them in an order that is not worked out here.
    /// </summary>
    public static bool ChartLevelInRecordOrder(ReportDefinition report, ChartObject chart, int level) =>
        chart.ChartIndex >= 0 && level < chart.CategorySortOrders.Count
        && chart.CategorySortOrders[level] == GroupSortOrder.OriginalOrder
        && (level >= chart.CategoryConditions.Count || chart.CategoryConditions[level] == GroupCondition.EachValue)
        && chart.CategoryFields[level].Length > 0 && !chart.CategoryFields[level].StartsWith('@')
        && !(chart.ColorByCategory && chart.CategoryFields.Count == 1)
        && report.SortFields.Count == 0
        && report.Groups.All(g => g.Condition == GroupCondition.EachValue && g.TopN is null
            && g.SortOrder is GroupSortOrder.Ascending or GroupSortOrder.Descending
            && g.FieldName.Length > 0 && !g.FieldName.StartsWith('@'))
        && TablesRead(report) <= 1;

    /// <summary>
    /// Which of a chart's levels is its series, -1 when every level is a category: the last
    /// level of a pie or doughnut, and the second of two on an axis chart.
    /// </summary>
    public static int ChartSeriesLevel(ChartObject chart) => chart.Kind switch
    {
        ChartKind.Pie or ChartKind.Doughnut => chart.CategoryFields.Count - 1,
        ChartKind.Column or ChartKind.Bar or ChartKind.Area or ChartKind.Line when chart.CategoryFields.Count == 2 => 1,
        _ => -1
    };

    // A group in original order breaks and sorts on its run before its value. Where the
    // data has no run column the run is empty on every record, and the group breaks on its
    // value and sorts by it, as it would with no run.
    private static void WriteGroupRunKey(XmlWriter w, ReportDefinition report, GroupDefinition grp, string element)
    {
        if (!GroupsByRun(report, grp)) return;
        string run = $"=Fields!{GroupRunField(grp.Level)}.Value";
        if (element == "GroupExpression")
        {
            w.WriteElementString("GroupExpression", RdlNs, run);
            return;
        }
        w.WriteStartElement("SortBy", RdlNs);
        w.WriteElementString("SortExpression", RdlNs, run);
        w.WriteEndElement(); // SortBy
    }

    // The details table keeps a top or bottom N group's first N instances: a filter on the
    // data region, which this engine applies (a group's own Filters it parses and ignores).
    // The rows past N stay in the dataset, so a summary scoped to it, as a percentage of the
    // grand total is, still counts them, as Crystal's does. An empty rank passes, so a
    // renderer that adds no rank column prints every group.
    private static void WriteTopNFilters(XmlWriter w, ReportDefinition report)
    {
        var topN = report.Groups.Where(g => g.TopN is { DiscardOthers: true }).ToList();
        if (topN.Count == 0) return;
        w.WriteStartElement("Filters", RdlNs);
        foreach (var g in topN)
        {
            string rank = $"Fields!{TopNRankField(g.Level)}.Value";
            w.WriteStartElement("Filter", RdlNs);
            w.WriteElementString("FilterExpression", RdlNs, $"=IIf(IsNothing({rank}), 0, {rank})");
            w.WriteElementString("Operator", RdlNs, "LessThanOrEqual");
            w.WriteStartElement("FilterValues", RdlNs);
            w.WriteElementString("FilterValue", RdlNs, $"={g.TopN!.Count}");
            w.WriteEndElement(); // FilterValues
            w.WriteEndElement(); // Filter
        }
        w.WriteEndElement(); // Filters
    }

    /// <summary>The column a database field is read from in the pushed table: "Table.Column" when its table is known.</summary>
    internal static string QualifiedDataField(DatabaseField f) =>
        string.IsNullOrEmpty(f.TableName) ? f.ColumnName : $"{f.TableName}.{f.ColumnName}";

    // The query a report's own tables and links describe: every column of every table, the
    // tables joined as the links say, in link order. A link whose tables are both already in
    // the FROM clause adds its condition to the join that brought the second one in; a table
    // no link reaches is cross-joined, as Crystal queries it, when the report reads a field of
    // it; one it takes no field from Crystal leaves out of the query.
    private static string BuildSelectFromTables(DataSource source, ReportDefinition report)
    {
        if (source.Tables.Count == 0) return "SELECT * FROM <TableName>";
        var links = report.TableLinks;
        var ds = new DataSource
        {
            Tables = source.Tables.Where(t => report.ReadsTable(t.Alias.Length > 0 ? t.Alias : t.Name)).ToList()
        };
        var cols = ds.Tables
            .SelectMany(t => t.Columns.Select(c => $"{Bracket(t.Alias)}.{Bracket(c.Name)}"))
            .ToList();
        string select = cols.Count > 0 ? string.Join(", ", cols) : "*";

        string TableRef(TableDefinition t) =>
            t.Alias.Length > 0 && t.Alias != t.Name ? $"{Bracket(t.Name)} {Bracket(t.Alias)}" : Bracket(t.Name);
        string Alias(TableDefinition t) => t.Alias.Length > 0 ? t.Alias : t.Name;
        string Condition(TableLink l) =>
            $"{Bracket(l.SourceTable)}.{Bracket(l.SourceColumn)} {OperatorSql(l.Operator)} {Bracket(l.TargetTable)}.{Bracket(l.TargetColumn)}";

        var placed = new List<string>();                 // aliases in the FROM clause, in order
        var clauses = new List<string>();                // one entry per table placed: "name alias" or "JOIN name alias ON ..."
        var joinOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // alias -> clause index that joined it
        var where = new List<string>();
        var pending = links.ToList();

        void Place(TableDefinition t) { placed.Add(Alias(t)); joinOf[Alias(t)] = clauses.Count; clauses.Add(TableRef(t)); }
        TableDefinition? ByAlias(string alias) => ds.Tables.FirstOrDefault(t => string.Equals(Alias(t), alias, StringComparison.OrdinalIgnoreCase));

        Place(ds.Tables[0]);
        bool progress = true;
        while (progress)
        {
            progress = false;
            foreach (var link in pending.ToList())
            {
                bool sourceIn = placed.Contains(link.SourceTable, StringComparer.OrdinalIgnoreCase);
                bool targetIn = placed.Contains(link.TargetTable, StringComparer.OrdinalIgnoreCase);
                if (!sourceIn && !targetIn) continue;
                pending.Remove(link);
                progress = true;
                if (sourceIn && targetIn)
                {
                    // Both already in: the condition belongs to the join that brought the
                    // later one in, or to the WHERE clause when that was a cross join.
                    int idx = Math.Max(joinOf[link.SourceTable], joinOf[link.TargetTable]);
                    if (clauses[idx].Contains(" ON ", StringComparison.Ordinal))
                        clauses[idx] = $"{clauses[idx]} AND {Condition(link)}";
                    else
                        where.Add(Condition(link));
                    continue;
                }
                var joining = ByAlias(sourceIn ? link.TargetTable : link.SourceTable);
                if (joining is null) continue;
                // A left outer join written from the source's side; adding the source to a
                // FROM that already holds the target makes it a right outer join, and so on.
                string joinWord = (link.JoinType, sourceIn) switch
                {
                    (TableJoinType.LeftOuter, true) or (TableJoinType.RightOuter, false) => "LEFT OUTER JOIN",
                    (TableJoinType.RightOuter, true) or (TableJoinType.LeftOuter, false) => "RIGHT OUTER JOIN",
                    (TableJoinType.FullOuter, _) => "FULL OUTER JOIN",
                    _ => "INNER JOIN"
                };
                placed.Add(Alias(joining));
                joinOf[Alias(joining)] = clauses.Count;
                clauses.Add($"{joinWord} {TableRef(joining)} ON {Condition(link)}");
            }
            if (!progress)
            {
                // No link reaches the tables left; cross-join the next and carry on.
                var next = ds.Tables.FirstOrDefault(t => !placed.Contains(Alias(t), StringComparer.OrdinalIgnoreCase));
                if (next is null) break;
                Place(next);
                progress = true;
            }
        }

        var from = new System.Text.StringBuilder();
        for (int i = 0; i < clauses.Count; i++)
        {
            if (i == 0) from.Append(clauses[i]);
            else if (clauses[i].Contains(" JOIN ", StringComparison.Ordinal)) from.Append(' ').Append(clauses[i]);
            else from.Append(", ").Append(clauses[i]);
        }
        string tail = where.Count > 0 ? $" WHERE {string.Join(" AND ", where)}" : string.Empty;
        return $"SELECT {select} FROM {from}{tail}";
    }

    private static string Bracket(string name) => $"[{name}]";

    private static string OperatorSql(LinkOperator op) => op switch
    {
        LinkOperator.GreaterThan => ">",
        LinkOperator.LessThan => "<",
        LinkOperator.GreaterOrEqual => ">=",
        LinkOperator.LessOrEqual => "<=",
        LinkOperator.NotEqual => "<>",
        _ => "="
    };

    // Build SELECT from DatabaseField metadata when QESession tables aren't available.
    private static string BuildSelectFromFields(List<DatabaseField> dbFields)
    {
        if (dbFields.Count == 0) return "SELECT * FROM <TableName>";
        var tables = dbFields
            .Where(f => !string.IsNullOrEmpty(f.TableName))
            .Select(f => f.TableName!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (tables.Count == 0) return "SELECT * FROM <TableName>";
        string select = string.Join(", ", dbFields
            .Where(f => !string.IsNullOrEmpty(f.ColumnName))
            .Select(f => string.IsNullOrEmpty(f.TableName)
                ? $"[{f.ColumnName}]"
                : $"[{f.TableName}].[{f.ColumnName}]"));
        string from = string.Join(", ", tables.Select(t => $"[{t}]"));
        return $"SELECT {select} FROM {from}";
    }

    // Maps RptParser's DatabaseField.DataType strings (RptParser.MapCrValueType — Crystal
    // field-type codes) to the TypeName strings the engine's DataType.GetStyle actually
    // recognizes. Most already match verbatim; only the three renamed here don't. Returns
    // null for "String" (Field.Type already defaults to String, so it's not worth a line).
    private static string? RdlFieldTypeName(string crystalDataType) => crystalDataType switch
    {
        "Float32" => "Single",
        "Float64" => "Double",
        "Currency" => "Decimal",
        "String" => null,
        _ => crystalDataType,   // Boolean, Int16, Int32, DateTime already match as-is
    };

    /// <summary>
    /// Which detail column an object at this horizontal position belongs to: the last
    /// column that starts at or before it. Anything left of the first column belongs to
    /// the first, so an object indented differently from the detail row it labels still
    /// lands in the right cell. With no column starts to compare against, everything
    /// reports column 0, which reproduces the declaration-order behaviour this replaced.
    /// </summary>
    private static int ColumnIndexForLeft(int left, List<int> columnStarts)
    {
        int index = 0;
        for (int i = 0; i < columnStarts.Count; i++)
            if (left >= columnStarts[i]) index = i;
        return index;
    }

    private static string SanitizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Item1";
        string s = System.Text.RegularExpressions.Regex.Replace(name, @"[^A-Za-z0-9_]", "_");
        return char.IsDigit(s[0]) ? "_" + s : s;
    }

    // A group's grouping and sort expression: its field, or for a group on a date the start
    // of the interval the record falls in, a date itself so that the groups sort in time.
    private static string DatePartGroupExpression(string fieldRef, GroupCondition cond) =>
        "=" + IntervalStart(fieldRef, cond);

    /// <summary>
    /// The start of the interval a date falls in, as Crystal groups by it: the day; the
    /// week from its Sunday; two weeks, in fourteen-day periods counted from Sunday
    /// 0001-01-14 (so 2023-12-24 and 2024-01-07 start one);
    /// the 1st or the 16th; the month, quarter, half year or year from its first month;
    /// the hour, minute or second; or midnight or noon. Read from Crystal's own exports of
    /// the same report grouped each way.
    /// </summary>
    private static string IntervalStart(string f, GroupCondition cond)
    {
        string day = $"DateSerial(Year({f}), Month({f}), Day({f}))";
        return cond switch
        {
            GroupCondition.Daily => day,
            GroupCondition.Weekly => $"DateAdd(\"d\", 1 - Weekday({f}), {day})",
            GroupCondition.Biweekly =>
                $"DateAdd(\"d\", -((DateDiff(\"d\", DateSerial(1, 1, 1), {day}) + 1) Mod 14), {day})",
            GroupCondition.Semimonthly => $"DateSerial(Year({f}), Month({f}), IIf(Day({f}) < 16, 1, 16))",
            GroupCondition.Monthly => $"DateSerial(Year({f}), Month({f}), 1)",
            GroupCondition.Quarterly => $"DateSerial(Year({f}), Month({f}) - ((Month({f}) - 1) Mod 3), 1)",
            GroupCondition.Semiannually => $"DateSerial(Year({f}), IIf(Month({f}) < 7, 1, 7), 1)",
            GroupCondition.Annually => $"DateSerial(Year({f}), 1, 1)",
            GroupCondition.ByHour => $"DateAdd(\"h\", DatePart(\"h\", {f}), {day})",
            GroupCondition.ByMinute =>
                $"DateAdd(\"n\", DatePart(\"h\", {f}) * 60 + DatePart(\"n\", {f}), {day})",
            GroupCondition.BySecond =>
                $"DateAdd(\"s\", (DatePart(\"h\", {f}) * 60 + DatePart(\"n\", {f})) * 60 + DatePart(\"s\", {f}), {day})",
            GroupCondition.ByAmPm => $"DateAdd(\"h\", IIf(DatePart(\"h\", {f}) < 12, 0, 12), {day})",
            _ => f,
        };
    }

    /// <summary>
    /// What Crystal's "Group #N Name" prints for a group: its field, or for a group on a date
    /// the interval's start, in the form Crystal prints it. A day-based interval prints the
    /// machine's short date ("2024-01-03"); a month-based one the year and month ("2024-01");
    /// a year the year; a time-based one the date and the time on a 12-hour clock with no
    /// space before AM or PM ("2024-01-03 9:00AM"), and AM/PM groups 12:00AM or 12:00PM.
    /// An expression without its leading "=".
    /// </summary>
    private static string GroupNameExpression(GroupDefinition group)
    {
        // A group named by a formula prints the formula's value as its name, whatever it groups on.
        if (group.NameFormula is { } nameFormula)
            return $"Fields!{FormulaTranspiler.MarkedFieldName('@', nameFormula)}.Value";
        string f = $"Fields!{GroupFieldName(group)}.Value";
        if (group.Condition == GroupCondition.EachValue)
            return f;
        string v = IntervalStart(f, group.Condition);
        string date = $"Format({v}, \"d\")";
        string ampm = $"IIf(DatePart(\"h\", {f}) < 12, \"AM\", \"PM\")";
        return group.Condition switch
        {
            GroupCondition.Monthly or GroupCondition.Quarterly or GroupCondition.Semiannually
                => $"Format({v}, \"yyyy-MM\")",
            GroupCondition.Annually => $"Format({v}, \"yyyy\")",
            // "%h": a lone "h" would be read as a standard format, which there is none of.
            GroupCondition.ByHour => $"{date} & \" \" & Format({v}, \"%h\") & \":00\" & {ampm}",
            GroupCondition.ByMinute => $"{date} & \" \" & Format({v}, \"h:mm\") & {ampm}",
            GroupCondition.BySecond => $"{date} & \" \" & Format({v}, \"h:mm:ss\") & {ampm}",
            GroupCondition.ByAmPm => $"{date} & \" 12:00\" & {ampm}",
            _ => date,
        };
    }

    // Crystal prints a string's last line break as no line at all: "a" + Chr(10) prints one
    // line, and "a" + Chr(10) + Chr(10) two, the second empty. This engine starts a line after
    // every line break, so an address formula ending in four of them, to keep the room below
    // it, grew a line taller than Crystal's and pushed everything after it down. So a string
    // formula that writes a line break prints without its last one. A carriage return is a
    // line break to both, alone or before a line feed: an address ending in Chr(13), or in
    // Chr(13) + Chr(10), prints no line after its last, where the engine started one.
    private static bool WritesLineBreak(string formulaName, ReportDefinition? report) =>
        WritesMatch(formulaName, report, @"\bchrW?\s*\(\s*1[03]\s*\)|\bvbCrLf\b|\bvbLf\b|\bvbCr\b|\bvbNewLine\b");

    private static bool WritesCarriageReturn(string formulaName, ReportDefinition? report) =>
        WritesMatch(formulaName, report, @"\bchrW?\s*\(\s*13\s*\)|\bvbCrLf\b|\bvbCr\b|\bvbNewLine\b");

    // A string formula that writes a tab, which its field then prints at Crystal's tab stops.
    private static bool WritesTab(string formulaName, ReportDefinition? report) =>
        WritesMatch(formulaName, report, @"\bchrW?\s*\(\s*9\s*\)|\bvbTab\b|\t");

    private static bool WritesMatch(string formulaName, ReportDefinition? report, string pattern) =>
        report?.Fields.OfType<FormulaField>().FirstOrDefault(f =>
                FieldKey(f).Equals(formulaName, StringComparison.OrdinalIgnoreCase)) is { ResultType: "String" } f
        && System.Text.RegularExpressions.Regex.IsMatch(f.FormulaText, pattern,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Whether a field's value is WithoutFinalLineBreak's, which wraps exactly the fields whose
    // string formula writes a line break.
    private static bool IsWithoutFinalLineBreak(string? value) =>
        value is not null && value.StartsWith("=IIf(Right(", StringComparison.Ordinal);

    private static string WithoutFinalLineBreak(string x, bool carriageReturn) => carriageReturn
        ? $"=IIf(Right({x}, 2) = Chr(13) & Chr(10), Left({x}, Len({x}) - 2), "
          + $"IIf(Right({x}, 1) = Chr(10) Or Right({x}, 1) = Chr(13), Left({x}, Len({x}) - 1), {x}))"
        : $"=IIf(Right({x}, 1) = Chr(10), Left({x}, Len({x}) - 1), {x})";

    // Strip Crystal's field-type prefix (@=formula, #=running-total) so the sanitized
    // result matches the DataSet Field name (which is built from the bare name).
    // One that shares its name with an earlier field has a name of its own (SharedNames).
    private static string NormalizeFieldName(string name) =>
        name.Length <= 1 || name[0] is not ('@' or '#') ? name
        : FormulaTranspiler.MarkedFieldNames?.TryGetValue(name, out var own) == true ? own!
        : name[1..];

    // The name a field is looked up by, as NormalizeFieldName gives it for a reference to the
    // field. The fields are named without the marker, so a formula named "@Share" is one a
    // reference calls "@@Share".
    private static string FieldKey(ReportField f) => f switch
    {
        DatabaseField db => db.ColumnName,
        FormulaField when f.Name.Length > 0 => NormalizeFieldName("@" + f.Name),
        RunningTotalField when f.Name.Length > 0 => NormalizeFieldName("#" + f.Name),
        _ => f.Name.TrimStart('@', '#'),
    };

    // The special fields that print a date.
    private static bool IsSpecialDate(string name) =>
        name.Trim().ToLowerInvariant() is "print date" or "data date" or "modification date";

    // The special fields that print a time.
    private static bool IsSpecialTime(string name) =>
        name.Trim().ToLowerInvariant() is "print time" or "data time" or "modification time";

    // Map Crystal special field display names to SSRS RDL global expressions.
    // reportComments: value from OLE SummaryInformation, embedded as literal when "report comments" is referenced.
    // Returns null for unknown special fields (will render as [Name] placeholder).
    private static string? SpecialFieldExpression(string fieldName, string? reportComments = null, string? reportTitle = null) =>
        fieldName.ToLowerInvariant() switch
        {
            "page number"          => "=Globals!PageNumber",
            "total page count"     => "=Globals!TotalPages",
            "page n of m"          => "=\"Page \" & Globals!PageNumber & \" of \" & Globals!TotalPages",
            "print date"           => "=Format(Globals!ExecutionTime, \"d\")",
            "print time"           => "=Format(Globals!ExecutionTime, \"T\")",
            "modification date"    => "=Format(Globals!ExecutionTime, \"d\")",
            "modification time"    => "=Format(Globals!ExecutionTime, \"T\")",
            // When the data was read: for a report rendered from the data it is given, now.
            // Unmapped they printed as "[Data Date]" and "[Data Time]".
            "data date"            => "=Format(Globals!ExecutionTime, \"d\")",
            "data time"            => "=Format(Globals!ExecutionTime, \"T\")",
            // Crystal's title lives in OLE SummaryInformation (ReportDefinition.ReportTitle).
            // A report that has none prints nothing there, as Crystal does. It printed
            // Globals!ReportName, the RDL's own internal name: "Item1" over a property list
            // whose title Crystal leaves blank.
            "report title"         => string.IsNullOrEmpty(reportTitle)
                                        ? "=\"\""
                                        : $"={QuoteLiteral(reportTitle)}",
            "record number"        => "=RowNumber(Nothing)",
            "report comments"      => string.IsNullOrEmpty(reportComments)
                                        // Empty when there are none. As an expression: without the
                                        // "=" the engine printed the two quote marks themselves.
                                        ? "=\"\""
                                        : $"={QuoteLiteral(reportComments)}",
            _                      => null,
        };

    // "<Function> of <field>" as the aggregate over the field, where the field is one the
    // DataSet has; null otherwise. The scope is the one the text is in. A summary embedded in
    // a text object, as placed ones are read: "{Sum of @total}" in a tax agreement's
    // sentence printed itself.
    private static string? EmbeddedSummary(string reference, Dictionary<string, string> knownFields)
    {
        int of = reference.IndexOf(" of ", StringComparison.Ordinal);
        if (of <= 0) return null;
        AggregateFunction? fn = reference[..of] switch
        {
            "Sum" => AggregateFunction.Sum,
            "Count" => AggregateFunction.Count,
            "DistinctCount" or "Distinct Count" => AggregateFunction.DistinctCount,
            "Average" or "Avg" => AggregateFunction.Average,
            "Maximum" or "Max" => AggregateFunction.Maximum,
            "Minimum" or "Min" => AggregateFunction.Minimum,
            _ => null,
        };
        if (fn is null) return null;
        string field = NormalizeFieldName(reference[(of + 4)..].Trim());
        int dot = field.IndexOf('.');
        string bare = dot >= 0 ? field[(dot + 1)..] : field;
        string? real = knownFields.TryGetValue(field, out var f) ? f : knownFields.TryGetValue(bare, out var b) ? b : null;
        return real is null ? null : $"{RdlAggregateFunction(fn)}(Fields!{SanitizeName(ColumnRead(reference[(of + 4)..], real))}.Value)";
    }

    // Convert Crystal text with embedded {FieldName} field references to an RDL expression.
    // Pure literal text (no braces) is returned as-is.
    // Mixed text like "Total for {Customer Name}:" becomes:
    //   ="Total for " & Fields!Customer_Name.Value & ":"
    // A value in an embedded field's own format, where it sets one.
    private static string Formatted(string expr, Func<string, string>? format) =>
        format is null ? expr : format(expr);

    // A field or parameter embedded in a text object that has no value prints nothing, and
    // the text around it still prints, as in Crystal. Joined as it is, a null makes the
    // engine's "&" give null for the whole text: "Account: {@Code}" printed nothing at all on
    // a letter with no record. A reference standing alone keeps its value's type, for the
    // textbox's number format.
    private static string BlankWhenNull(string expr, Func<string, string>? format, bool joined) =>
        joined ? $"IIf(IsNothing({expr}), \"\", {Formatted(expr, format)})" : Formatted(expr, format);

    /// <summary>
    /// What puts the value of a field embedded in a text object in its own format, given the
    /// value's expression, or null for one that prints as it is.
    /// </summary>
    private static Func<string, int, Func<string, string>?> EmbeddedFormats(TextObject text, ReportDefinition? report)
    {
        var format = EmbeddedFormatStrings(text, report);
        return (reference, nth) =>
            text.FieldTimes.TryGetValue(TextObject.FormatKey(reference, nth), out var time)
            && EmbeddedTimeOrder(report, reference, time) is int order
            && (order == 3 || time.OnMachineFormats || format(reference, nth) is not null)
                ? value => EmbeddedTimeValue(value, time, order, format(reference, nth))
                : format(reference, nth) is { } f ? value => $"Format({value}, {QuoteLiteral(f)})" : null;
    }

    // What a field embedded in a text object prints of a date and time, as EmbeddedTime.Order has
    // it: its record's for a date and time, the time alone for a time of day. Null for any other
    // value, and for a date and time that prints its date in a format of its own.
    private static int? EmbeddedTimeOrder(ReportDefinition? report, string reference, EmbeddedTime time)
    {
        if (IsSpecialTime(reference)) return 3;
        string name = reference.Trim();
        char kind = name.FirstOrDefault();
        string column = FieldNaming.WithoutTable(name);
        (bool DateOnly, bool TimeOnly)? of = report?.Fields.Select(f => f switch
        {
            DatabaseField { DataType: "DateTime" } db when kind is not ('?' or '@' or '#')
                && string.Equals(db.ColumnName, column, StringComparison.OrdinalIgnoreCase) => (db.DateOnly, db.TimeOnly),
            ParameterField { DataType: "DateTime" } p when kind == '?'
                && string.Equals(p.Name.TrimStart('?'), name[1..], StringComparison.OrdinalIgnoreCase) => (p.DateOnly, p.TimeOnly),
            FormulaField { ResultType: "DateTime" } fo when kind == '@'
                && string.Equals(fo.Name, name[1..], StringComparison.OrdinalIgnoreCase) => (fo.DateOnly, fo.TimeOnly),
            _ => ((bool, bool)?)null,
        }).FirstOrDefault(t => t is not null);
        return of switch
        {
            (_, true) => 3,
            (false, _) when time.Order is 0 or 1 or 3 || time.OnMachineFormats => time.Order,
            _ => null,
        };
    }

    // A date and time as Crystal prints one inside a text, the same as on its own: "9:00 am" with
    // the designators its record holds, a space before an hour of one digit (ClockFormat), and
    // the date before or after it. On the machine's formats the date is its short date, which
    // only the machine that prints the report knows.
    private static string EmbeddedTimeValue(string value, EmbeddedTime time, int order, string? dateFormat)
    {
        if (order == 2) return $"Format({value}, \"d\")";
        string between = time.Separator.Length == 0 ? "" : $"'{time.Separator}'";
        string date = time.OnMachineFormats ? "" : dateFormat ?? "";
        var format = new ObjectFormat
        {
            HAlign = HorizontalAlignment.Left, AmDesignator = time.Am, PmDesignator = time.Pm,
            FormatString = order switch { 0 => date + between + time.Clock, 1 => time.Clock + between + date, _ => time.Clock },
        };
        string chosen = (DesignatorFormat(format, "=" + value) ?? ClockFormat(format, "=" + value))?[1..]
            ?? QuoteLiteral(format.FormatString);
        string printed = $"Format({value}, {chosen})", shortDate = $"Format({value}, \"d\")";
        return !time.OnMachineFormats || order == 3 ? printed
            : order == 0 ? $"{shortDate} & {printed}" : $"{printed} & {shortDate}";
    }

    /// <summary>
    /// The format of a field embedded in a text object, for a date field or parameter that
    /// sets one; null for anything else, since a date format given anything but a date
    /// prints the format itself. A Date that sets none prints the machine's short date and
    /// no time, as a placed one does (see RptParser's field formats): "Due {?Due Date}".
    /// A special date - Print Date, Data Date - is a date too: a letter's "{Print Date}" set
    /// to "October 23, 2026" printed the machine's short date.
    /// </summary>
    private static Func<string, int, string?> EmbeddedFormatStrings(TextObject text, ReportDefinition? report) => (reference, nth) =>
    {
        if (report is null) return null;
        string bare = reference.Trim().TrimStart('?', '@');
        int dot = bare.IndexOf('.');
        string column = dot >= 0 ? bare[(dot + 1)..] : bare;
        // A number prints in its own number format, two decimals and grouped thousands unless
        // it sets others; joined as it was, "${@total}" printed "$5096" for Crystal's
        // "$5,096.00". A Currency value takes the first of its two.
        string key = TextObject.FormatKey(reference, nth);
        if ((text.FieldNumberFormats.TryGetValue(key, out var numberFormats) || text.FieldNumberFormats.TryGetValue(reference, out numberFormats))
            && EmbeddedNumberType(report, reference, bare, column) is { } numberType)
            return numberType == "Currency" ? numberFormats.Currency : numberFormats.Number;
        if (!text.FieldFormats.TryGetValue(key, out var format) && !text.FieldFormats.TryGetValue(reference, out format))
        {
            char kind = reference.Trim().FirstOrDefault();
            return report.Fields.Any(f => f switch
            {
                DatabaseField db => db.DateOnly && kind is not ('?' or '@')
                    && string.Equals(db.ColumnName, column, StringComparison.OrdinalIgnoreCase),
                ParameterField p => p.DateOnly && kind == '?'
                    && string.Equals(p.Name.TrimStart('?'), bare, StringComparison.OrdinalIgnoreCase),
                FormulaField fo => fo.DateOnly && kind == '@'
                    && string.Equals(fo.Name, bare, StringComparison.OrdinalIgnoreCase),
                _ => false,
            }) ? "d" : null;
        }
        bool isDate = report.Fields.Any(f => f switch
        {
            DatabaseField db => string.Equals(db.ColumnName, column, StringComparison.OrdinalIgnoreCase)
                && db.DataType is "DateTime" or "Date",
            ParameterField p => string.Equals(p.Name.TrimStart('?'), bare, StringComparison.OrdinalIgnoreCase)
                && p.DataType is "DateTime" or "Date",
            FormulaField fo => string.Equals(fo.Name, bare, StringComparison.OrdinalIgnoreCase)
                && fo.ResultType is "DateTime" or "Date",
            _ => false,
        }) || IsSpecialDate(reference);
        return isDate ? format : null;
    };

    // "Currency" or "Number" for a field embedded in a text object that is one, else null.
    // Only a column or parameter of Crystal's Currency type takes the first record: a Number
    // column whose two records are (no symbol, "$") prints "$305.50" in Crystal, and a
    // Currency parameter whose records are ("$", no symbol) prints "$0.00". A column's
    // DataType says "Currency" for the field dictionary's Number type, so it is not asked.
    private static string? EmbeddedNumberType(ReportDefinition report, string reference, string bare, string column)
    {
        char kind = reference.Trim().FirstOrDefault();
        string? type = report.Fields.Select(f => f switch
        {
            DatabaseField db when kind is not ('?' or '@')
                && string.Equals(db.ColumnName, column, StringComparison.OrdinalIgnoreCase)
                => db.Currency ? "Currency" : IsNumericType(db.DataType) ? "Number" : db.DataType,
            ParameterField p when kind == '?'
                && string.Equals(p.Name.TrimStart('?'), bare, StringComparison.OrdinalIgnoreCase)
                => p.Currency ? "Currency" : p.DataType,
            FormulaField fo when kind == '@'
                && string.Equals(fo.Name.TrimStart('@'), bare, StringComparison.OrdinalIgnoreCase) => fo.ResultType,
            _ => null,
        }).FirstOrDefault(t => t is not null);
        return type == "Currency" ? "Currency" : type == "Number" || IsNumericType(type) ? "Number" : null;
    }

    private static string ResolveTextWithFieldRefs(string text, Dictionary<string, string> knownFields,
        Dictionary<string, string>? groupNameMap = null, string? reportComments = null, string? reportTitle = null,
        Dictionary<string, string>? parameterMap = null, Func<string, int, Func<string, string>?>? formatFor = null,
        Func<string, string>? valueAs = null, IReadOnlyCollection<string>? typed = null)
    {
        // RDL reads a leading "=" as "an expression follows", so literal text that starts
        // with one (a bare "=" used as a separator label, "=== Total ===", ...) becomes a
        // broken expression — "=" alone fails with "Constant or Identifier expected but not
        // found". Emit it as an expression yielding that literal instead.
        if (!text.Contains('{'))
            return text.StartsWith('=') || text.Contains('\n') ? $"={QuoteLiteral(text)}" : text;

        var parts = new List<string>();
        // A reference with text beside it, or another reference, is joined into one string.
        bool joined = text.IndexOf('{') > 0 || text.IndexOf('}') < text.Length - 1 || text.Count(c => c == '{') > 1;
        // valueAs, when given, turns each field's value into what the text needs it as (see
        // HtmlValue), together with the space on either side of it and the fields only a space
        // apart from it: html folds spaces in a row to one, and the two beside a value that is
        // empty only meet once it is known. "the {Item} order" with no item prints both
        // in Crystal, and printed one, so the line held a word of the next.
        var values = new List<(string Expr, bool Space)>();
        void Value(string expr)
        {
            if (valueAs is null)
                parts.Add(expr);
            else if (!string.IsNullOrWhiteSpace(expr))
                values.Add((expr, false));
        }
        void EndValues()
        {
            if (values.Count > 0 && values.All(v => v.Space))
                parts.Add(QuoteLiteral(" "));
            else if (values.Count > 0)
                parts.Add(valueAs!(values.Count == 1 ? values[0].Expr
                    : string.Join(" & ", values.Select(v => v.Space ? "\" \"" : $"CStr({v.Expr})"))));
            values.Clear();
        }
        void Literal(string literal, bool beforeField)
        {
            if (valueAs is null)
            {
                parts.Add(QuoteLiteral(literal));
                return;
            }
            if (values.Count > 0 && literal.StartsWith(' '))
            {
                values.Add((" ", true));
                literal = literal[1..];
            }
            if (literal.Length == 0)
                return;
            EndValues();
            bool space = beforeField && literal.EndsWith(' ');
            if (literal.Length > (space ? 1 : 0))
                parts.Add(QuoteLiteral(space ? literal[..^1] : literal));
            if (space)
                values.Add((" ", true));
        }

        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int pos = 0;
        while (pos < text.Length)
        {
            int open = text.IndexOf('{', pos);
            if (open < 0)
            {
                Literal(text[pos..], beforeField: false);
                break;
            }
            int close = text.IndexOf('}', open + 1);
            if (open > pos)
                Literal(text[pos..open], beforeField: close >= 0);
            if (close < 0)
            {
                Literal(text[open..], beforeField: false);
                break;
            }
            string refName = text[(open + 1)..close];
            // Typed in braces, not embedded: it prints as typed, whatever it names.
            if (typed?.Contains(refName, StringComparer.OrdinalIgnoreCase) == true)
            {
                Literal($"{{{refName}}}", beforeField: false);
                pos = close + 1;
                continue;
            }
            int nth = seen[refName] = seen.GetValueOrDefault(refName) + 1;
            string refNorm = NormalizeFieldName(refName);
            // Also try stripping "Table." prefix if present (e.g. {Customer.Customer Name})
            string refBare = NormalizeFieldName(FieldNaming.WithoutTable(refName));
            // Resolve to the DataSet's own declared casing, not the reference's own — this
            // engine's Fields lookup is case-sensitive (see the FieldObject case above).
            // A summary first: "Count of T.Owing" would otherwise be taken for the column.
            string? summary = EmbeddedSummary(refName, knownFields);
            string? resolvedRealName = summary is not null ? null
                : knownFields.TryGetValue(refNorm, out var byNorm) ? byNorm
                : knownFields.TryGetValue(refBare, out var byBare) ? byBare
                : null;
            if (summary is not null)
                Value(Formatted(summary, formatFor?.Invoke(refName, nth)));
            else if (resolvedRealName is not null)
                Value(BlankWhenNull($"Fields!{SanitizeName(ColumnRead(refName, resolvedRealName))}.Value", formatFor?.Invoke(refName, nth), joined));
            else if (groupNameMap is not null && groupNameMap.TryGetValue(GroupNameFieldKey(refName), out string? groupExpr))
                Value(groupExpr);
            // Crystal writes parameter references as {?Name}; the leading "?" is part of
            // the reference syntax, not of the declared parameter name. Only the "?" is
            // stripped here (not "@"/"#" too) - confirmed via --dumpfields that
            // BuildParameterMap's own keys are the declared ParameterField.Name verbatim,
            // which sometimes already includes a leading "@" (see the matching comment on
            // the FieldObject case above) - stripping it here would make this miss the very
            // key it needs to hit.
            else if (parameterMap is not null
                     && parameterMap.TryGetValue(refBare.TrimStart('?'), out string? paramExpr))
                Value(BlankWhenNull(paramExpr, formatFor?.Invoke(refName, nth), joined));
            // A special date in a format of its own is the date, in that format, as a placed
            // one is (see PlacedFieldValue); without one it is the machine's short date.
            // So is a special time.
            else if ((IsSpecialDate(refName) || IsSpecialTime(refName)) && formatFor?.Invoke(refName, nth) is { } specialFormat)
                Value(Formatted("Globals!ExecutionTime", specialFormat));
            else if (SpecialFieldExpression(refName, reportComments, reportTitle) is string sfe)
                Value(sfe.TrimStart('='));
            else
                Literal($"{{{refName}}}", beforeField: false);
            pos = close + 1;
        }
        EndValues();

        if (parts.Count == 0) return text;

        // A resolved part can come back empty (a group-name entry with nothing behind it, a
        // special field with no value), and joining only those yields a bare "=" — an
        // expression with no operand, which the engine rejects outright ("Constant or
        // Identifier expected but not found"). Drop the empties; if that leaves nothing,
        // the text genuinely resolves to nothing, so say so as an empty string literal.
        parts.RemoveAll(string.IsNullOrWhiteSpace);
        if (parts.Count == 0) return "=\"\"";

        // Always build an expression — even when all parts are string literals the resolved
        // content may differ from the original text (e.g. {report comments} → "Annual Summary").
        return "=" + string.Join(" & ", parts);
    }

    // A string literal for an expression. A line break - a text object's paragraphs - goes
    // in as Chr(10) between quoted parts rather than as a raw newline inside the quotes.
    private static string QuoteLiteral(string s)
    {
        if (s.Length == 0) return "\"\"";
        var lines = s.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        // A tab inside the quotes as Chr(9), as a line break is Chr(10).
        return string.Join(" & Chr(10) & ", lines.Select(l =>
            string.Join(" & Chr(9) & ", l.Split('\t').Select(part => $"\"{part.Replace("\"", "\"\"")}\""))));
    }

    // Case-insensitive-keyed map of every known field name to its *actual* declared
    // casing (the exact string WriteDataSets emits as <Field Name="...">). A free-form
    // object's own FieldName reference doesn't always match a DB column's stored case
    // exactly (e.g. a placed FieldObject named "Personal" against a column literally
    // named "personal") — and this engine's Fields lookup is case-sensitive, so emitting
    // Fields!Personal.Value against a declared Field Name="personal" fails outright.
    // Resolving through this map instead of the reference's own text keeps the two sides
    // in sync. Multiple fields differing only by case is vanishingly unlikely in
    // practice; first one wins if it happens.
    private static Dictionary<string, string> BuildKnownFieldsMap(ReportDefinition report) =>
        report.Fields
            // Parameters are declared as ReportParameters, never as DataSet fields, so a
            // reference resolved through this map would emit Fields!X.Value for a column
            // WriteDataSets never writes. They resolve via BuildParameterMap instead.
            .Where(f => f is not ParameterField)
            .GroupBy(FieldKey, StringComparer.OrdinalIgnoreCase)
            // A formula that shares its name with a column keeps the name, in its own spelling,
            // where the column was given another (ShadowedColumns); ColumnRead takes a column's
            // reference to that one.
            .ToDictionary(g => g.Key, g =>
                FormulaTranspiler.ColumnFieldNames?.ContainsKey(SanitizeName(g.Key)) == true
                && g.FirstOrDefault(f => f is FormulaField) is { } formula
                    ? FieldKey(formula)
                    : FieldKey(g.First()),
                StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The space the report headers among these sections take on the page: each one's
    /// height, except a header suppressed outright, which Crystal neither draws nor spaces.
    /// Top5USA-piechart's suppressed chart header is 5,583 twips, and counting it left a
    /// blank four inches between its title block and its groups. A header suppressed by a
    /// formula keeps its height, there being no way to know here whether it prints.
    /// </summary>
    // The space the report header sections take down the page, so where the ones after them
    // start. One set to underlay the sections after it takes none: they print from its top,
    // over it. Top5USAunderlay's first report header holds its France subreport, and the USA
    // list prints beside it in Crystal; stacked, the USA list came out below it.
    // A line or box at the bounds given, which for a piece of one drawn across sections are
    // the piece's, with no edge where it meets the piece before or after it.
    private void WriteShape(XmlWriter w, ShapeObject shape, ObjectBounds bounds, string? hiddenExpr,
        int leftOffsetTwips = 0, int topOffsetTwips = 0, bool openTop = false, bool openBottom = false, bool beneath = false)
    {
        if (shape is LineObject)
        {
            w.WriteStartElement("Line", RdlNs);
            w.WriteAttributeString("Name", SanitizeName(shape.Name.Length > 0 ? shape.Name : $"line_{++_textboxCounter}"));
            // Crystal draws a line only across or down the page; its bounds' short side
            // is the room the line was given, not a slope. Drawn as the RDL Line those
            // bounds describe, ChinaOrders-RunningTotals' 2.95pt-tall rules came out as
            // diagonals.
            var flat = bounds.Width >= bounds.Height ? bounds with { Height = 0 } : bounds with { Width = 0 };
            // A line across the page set to extend to the bottom of its section is drawn by
            // Crystal at the section's bottom edge, its width below, wherever it was placed:
            // an invoice's rule placed 75 twips above its page header's bottom prints there.
            if (_extendedLineTops.TryGetValue(shape, out int sectionBottom) && bounds == shape.Bounds)
                flat = flat with { Top = sectionBottom };
            // Crystal draws a line across the page with its top edge at the line's place and its
            // width below; the engine centres a line on its place. So it is set half its width
            // down. One down the page has its left edge at its place, and is set as much across.
            if (flat.Height == 0 && flat.Width > 0)
            {
                double top = (flat.Top + topOffsetTwips) / 20.0 + LineWidthTwips(shape.Format) / 40.0;
                w.WriteElementString("Top", RdlNs, $"{top:0.###}pt");
                w.WriteElementString("Left", RdlNs, TwipsToRdl(Math.Max(0, flat.Left - leftOffsetTwips)));
                w.WriteElementString("Width", RdlNs, TwipsToRdl(flat.Width));
                w.WriteElementString("Height", RdlNs, "0pt");
                if (beneath || _writingBeneath)
                    w.WriteElementString("ZIndex", RdlNs, beneath ? BoxZIndex : "-1");
            }
            else
                WriteObjectPosition(w, flat with { Left = flat.Left + LineWidthTwips(shape.Format) / 2 }, leftOffsetTwips, topOffsetTwips,
                    beneath ? BoxZIndex : null);
            WriteItemVisibility(w, hiddenExpr);
            w.WriteStartElement("Style", RdlNs);
            WriteShapeBorder(w, shape.Format, shape.Format.BorderTop);
            w.WriteEndElement();
            w.WriteEndElement();
            return;
        }

        w.WriteStartElement("Rectangle", RdlNs);
        w.WriteAttributeString("Name", SanitizeName(shape.Name.Length > 0 ? shape.Name : $"box_{++_textboxCounter}"));
        WriteObjectPosition(w, InsideItsLines(shape.Format, bounds, openTop, openBottom), leftOffsetTwips, topOffsetTwips,
            _boxesBeneath ? BoxZIndex : null);
        WriteItemVisibility(w, hiddenExpr);
        w.WriteStartElement("Style", RdlNs);
        if (shape.Format.BackColor is { } fill)
            w.WriteElementString("BackgroundColor", RdlNs, fill);
        WriteShapeBorder(w, shape.Format, shape.Format.BorderTop, openTop, openBottom);
        // Crystal rounds a box's corners as quarters of its corner ellipse: half the ellipse's
        // width along the top and bottom edges, half its height down the sides, and no more
        // than half the box, where it becomes an ellipse. A piece of a box drawn across
        // sections has an open edge and keeps square corners.
        if (shape is BoxObject { CornerEllipseWidthTwips: > 0, CornerEllipseHeightTwips: > 0 } box && !openTop && !openBottom)
        {
            string across = $"{box.CornerEllipseWidthTwips / 40.0:0.###}pt", down = $"{box.CornerEllipseHeightTwips / 40.0:0.###}pt";
            w.WriteElementString("CornerRadius", RdlNs, across == down ? across : $"{across} {down}");
        }
        w.WriteEndElement();
        w.WriteEndElement();
    }

    /// <summary>
    /// Boxes and upright lines Crystal draws from one report header down into a later one,
    /// cut into a piece for each header they cross, keyed by that header. Written whole in the
    /// header it starts in, one was drawn at its record's height, which is not where it ends,
    /// and made that band as tall as itself: Top5-Canadian-Customers' frame around its dates
    /// and description pushed everything below it 37pt down. Drawn whole once, it would cover
    /// what the headers hold, since the engine draws items in order of their top. Each piece
    /// fills its own header from where the shape starts or the header's top to where it ends
    /// or the header's bottom, and is drawn under that header's contents as Crystal draws it.
    /// A header that is suppressed or underlays takes no space and gets no piece.
    ///
    /// The same holds for the several sections of one group header or footer, and of the
    /// page header or footer: a work order's box drawn from its group's second header into
    /// its third was cut off at the bottom of the second, open, with the third's fields
    /// below it where Crystal draws them inside.
    /// </summary>
    private static Dictionary<Section, List<(ShapeObject Shape, ObjectBounds Bounds, bool OpenTop, bool OpenBottom)>>
        ShapePiecesAcrossReportHeaders(ReportDefinition report)
    {
        var pieces = new Dictionary<Section, List<(ShapeObject, ObjectBounds, bool, bool)>>();
        foreach (var headers in report.Sections
                     .Where(s => s.Type is not SectionType.Details)
                     .GroupBy(s => (s.Type, s.Type is SectionType.GroupHeader or SectionType.GroupFooter ? s.GroupLevel : 0))
                     .Select(g => g.ToList()))
            AddShapePieces(headers, pieces);
        AddShapePiecesDownGroups(report, pieces);
        AddShapePiecesDownPage(report, pieces);
        RunShapesToTheFootOfThePage(report, pieces);
        return pieces;
    }

    // A box or upright line that ends in a footer printed at the foot of the page: an invoice's
    // column rules, from under its headings to its totals. Crystal draws it down the page to that
    // footer however few records print, where the pieces its sections hold left it open from the
    // last record to the footer. A piece cannot reach over that blank paper, as nothing prints
    // there, but the footer stands at a known distance from the page's top, and so does a header
    // that starts the page. The piece in the header is drawn as long as that. Those in the
    // details stay: records that run on to another page carry the shape there.
    private static void RunShapesToTheFootOfThePage(ReportDefinition report,
        Dictionary<Section, List<(ShapeObject Shape, ObjectBounds Bounds, bool OpenTop, bool OpenBottom)>> pieces)
    {
        List<Section> Of(SectionType type) => report.Sections.Where(s => s.Type == type).ToList();
        static int Printed(IEnumerable<Section> sections) => sections.Where(s => !AlwaysSuppressed(s)).Sum(s => s.HeightTwips);
        List<Section> pageHeaders = Of(SectionType.PageHeader), details = Of(SectionType.Details), pageFooters = Of(SectionType.PageFooter);
        if (Printed(Of(SectionType.ReportHeader)) > 0)
            return;
        int footTwips = report.Page.HeightTwips - report.Page.BottomMarginTwips;

        foreach (var start in report.Sections.Where(s => !AlwaysSuppressed(s) && !s.Underlay
                     && s.Type is SectionType.PageHeader or SectionType.GroupHeader or SectionType.Details))
            foreach (var shape in start.Objects.OfType<ShapeObject>())
            {
                if (shape.EndSection is not { } end || shape is LineObject && shape.Bounds.Width > 0
                    || FooterTop(end) is not int footerTop || PageTop(start, end) is not int startTop)
                    continue;
                int height = footerTop + shape.EndBottomTwips - startTop - shape.Bounds.Top;
                if (height <= 0)
                    continue;
                // One with rounded corners is one box, closed where it ends; a square one is closed
                // by its piece in the footer, where it has one.
                bool rounded = shape is BoxObject { CornerEllipseWidthTwips: > 0 };
                foreach (var section in pieces.Keys.Where(s => ReferenceEquals(s, start) || rounded && s.Type != SectionType.Details).ToList())
                {
                    pieces[section].RemoveAll(p => ReferenceEquals(p.Shape, shape));
                    if (pieces[section].Count == 0)
                        pieces.Remove(section);
                }
                bool closedBelow = !pieces.Any(p => p.Key.Type != SectionType.Details && p.Value.Any(q => ReferenceEquals(q.Shape, shape)));
                if (!pieces.TryGetValue(start, out var list))
                    pieces[start] = list = [];
                list.Add((shape, shape.Bounds with { Height = height }, false, !closedBelow));
            }

        // How far from the page's top a footer that prints at its foot starts. One that a formula
        // may suppress keeps its height here: an invoice's box closed above all its footers'
        // heights, two of which did not print.
        int? FooterTop(Section end)
        {
            if (end.Type == SectionType.PageFooter)
                return AlwaysSuppressed(end) ? null : footTwips - Printed(pageFooters.SkipWhile(s => !ReferenceEquals(s, end)));
            if (end.Type != SectionType.GroupFooter)
                return null;
            var area = report.Sections.Where(s => s.Type == SectionType.GroupFooter && s.GroupLevel == end.GroupLevel).ToList();
            int from = area.FindIndex(s => s.PrintAtBottomOfPage), at = area.IndexOf(end);
            if (from < 0 || from > at || area.Take(at).Skip(from).Any(s => s.NewPageAfter && !AlwaysSuppressed(s)))
                return null;
            int last = area.FindIndex(at, s => s.NewPageAfter && !AlwaysSuppressed(s));
            return footTwips - Printed(pageFooters) - Printed(area.Take(last < 0 ? area.Count : last + 1).Skip(at));
        }

        // How far from the page's top a section starts, where it starts there on every page it
        // prints on: a page header; the header of a group whose footer is the one at the foot of the
        // page, after which nothing more fits; and details of which a page holds one record.
        int? PageTop(Section start, Section end)
        {
            List<Section> above = [.. start.Type == SectionType.PageHeader ? pageHeaders.TakeWhile(s => !ReferenceEquals(s, start)) : pageHeaders];
            if (start.Type == SectionType.GroupHeader)
            {
                if (end.Type != SectionType.GroupFooter || end.GroupLevel != start.GroupLevel
                    || Printed(Of(SectionType.GroupHeader).Where(s => s.GroupLevel < start.GroupLevel)) > 0)
                    return null;
                above.AddRange(report.Sections.Where(s => s.Type == SectionType.GroupHeader && s.GroupLevel == start.GroupLevel)
                    .TakeWhile(s => !ReferenceEquals(s, start)));
            }
            else if (start.Type == SectionType.Details)
            {
                if (end.Type != SectionType.PageFooter || Printed(Of(SectionType.GroupHeader)) + Printed(Of(SectionType.GroupFooter)) > 0
                    || report.Page.TopMarginTwips + Printed(pageHeaders) + 2 * Printed(details) <= footTwips - Printed(pageFooters))
                    return null;
                above.AddRange(details.TakeWhile(s => !ReferenceEquals(s, start)));
            }
            return above.All(s => OfOneHeight(s, start.SuppressFormula, end.SuppressFormula))
                ? report.Page.TopMarginTwips + Printed(above) : null;
        }
    }

    // Whether a section takes the same height every time: none, being suppressed, or its own, where
    // it is never blank, nothing suppresses it that does not also suppress the shape in question
    // and nothing in it grows past its foot. An address set in one line's box above the room for
    // its other lines grows into that room and moves nothing. Room for five lines is taken as
    // enough: one that prints a sixth moves what follows, and a shape measured from there runs
    // past its end by as much, where in pieces it would stop short on every page.
    private static bool OfOneHeight(Section section, params string?[] shapesFormulas) =>
        AlwaysSuppressed(section)
        || !(section.SuppressBlank && !section.Objects.Any(o => o.SuppressOverride != true
                 && (o is ShapeObject or ImageObject || o is TextObject { Text: var text } && !string.IsNullOrWhiteSpace(text))))
           && (string.IsNullOrWhiteSpace(section.SuppressFormula) || shapesFormulas.Contains(section.SuppressFormula))
           && !section.Objects.Any(o => o.SuppressOverride != true
               && (o.Format?.CanGrow == true && o.Bounds.Top + 5 * o.Bounds.Height > section.HeightTwips
                   || o is SubreportObject { Report: not null }));

    // A box or upright line drawn from a group's header into its details or a footer below
    // them: a list's frame around each group, a statement's column rules. Crystal draws it down
    // every record the group prints, however many there are and however tall they grow, and
    // closes it where it ends. Its stored height is the one it was designed with, which is
    // neither, so each section it crosses gets a piece, as a header's does.
    private static void AddShapePiecesDownGroups(ReportDefinition report,
        Dictionary<Section, List<(ShapeObject, ObjectBounds, bool, bool)>> pieces)
    {
        static bool InGroups(Section s) =>
            s.Type is SectionType.GroupHeader or SectionType.Details or SectionType.GroupFooter;
        var printed = report.Sections.Where(InGroups)
            .OrderBy(s => s.Type switch { SectionType.GroupHeader => 0, SectionType.Details => 1, _ => 2 })
            .ThenBy(s => s.Type == SectionType.GroupFooter ? -s.GroupLevel : s.GroupLevel)
            .ToList();
        foreach (var start in printed.Where(s => s.Type == SectionType.GroupHeader))
            AddShapePieces(printed, pieces, start, end => end.Type != SectionType.GroupHeader);
    }

    // One drawn from the page header, or a report header, into a section printed below it: a
    // form's column rules, from under its headings down to its last record. Crystal draws it
    // through everything printed between the two, records and groups however many there are,
    // where drawn whole at its designed height it stopped in the first record.
    //
    // A page footer, and a report footer printed at the bottom of the page, stand at a known
    // distance from the page's top, so a shape down to one is drawn whole, as tall as that.
    private static void AddShapePiecesDownPage(ReportDefinition report,
        Dictionary<Section, List<(ShapeObject, ObjectBounds, bool, bool)>> pieces)
    {
        List<Section> Of(SectionType type) => report.Sections.Where(s => s.Type == type).ToList();
        static int Printed(IEnumerable<Section> sections) => sections.Where(s => !AlwaysSuppressed(s)).Sum(s => s.HeightTwips);
        List<Section> reportHeaders = Of(SectionType.ReportHeader), pageHeaders = Of(SectionType.PageHeader),
            reportFooters = Of(SectionType.ReportFooter), pageFooters = Of(SectionType.PageFooter);
        List<Section> below = [.. Of(SectionType.GroupHeader).OrderBy(s => s.GroupLevel), .. Of(SectionType.Details),
            .. Of(SectionType.GroupFooter).OrderByDescending(s => s.GroupLevel), .. reportFooters, .. pageFooters];
        int footTwips = report.Page.HeightTwips - report.Page.BottomMarginTwips;

        foreach (var start in reportHeaders.Concat(pageHeaders))
        {
            bool onReportHeader = start.Type == SectionType.ReportHeader;
            var above = onReportHeader ? reportHeaders : pageHeaders;
            AddShapePieces([.. above, .. below], pieces, start,
                end => !above.Contains(end) && FooterTop(end) is null, throughDetails: true);

            // The page header's place is fixed only where no report header prints above it.
            if (AlwaysSuppressed(start) || start.Underlay || !onReportHeader && Printed(reportHeaders) > 0)
                continue;
            int startTop = report.Page.TopMarginTwips + Printed(above.TakeWhile(s => !ReferenceEquals(s, start)));
            foreach (var shape in start.Objects.OfType<ShapeObject>())
                if (shape.EndSection is { } end && FooterTop(end) is int footerTop && !(shape is LineObject && shape.Bounds.Width > 0))
                {
                    if (!pieces.TryGetValue(start, out var list))
                        pieces[start] = list = [];
                    list.Add((shape, shape.Bounds with { Height = footerTop + shape.EndBottomTwips - startTop - shape.Bounds.Top }, false, false));
                }
        }

        // How far from the page's top a footer that prints at its foot starts.
        int? FooterTop(Section end)
        {
            if (AlwaysSuppressed(end)) return null;
            if (end.Type == SectionType.PageFooter)
                return footTwips - Printed(pageFooters.SkipWhile(s => !ReferenceEquals(s, end)));
            return end.Type == SectionType.ReportFooter && end.PrintAtBottomOfPage
                ? footTwips - Printed(pageFooters) - Printed(reportFooters.SkipWhile(s => !ReferenceEquals(s, end)))
                : null;
        }
    }

    // Suppressed whatever the data: a suppress formula decides over the checkbox, as in
    // Crystal, so a section with both is drawn where its formula lets it.
    private static bool AlwaysSuppressed(Section section) =>
        section.Suppress && string.IsNullOrWhiteSpace(section.SuppressFormula);

    private static void AddShapePieces(List<Section> headers,
        Dictionary<Section, List<(ShapeObject, ObjectBounds, bool, bool)>> pieces,
        Section? only = null, Func<Section, bool>? endsIn = null, bool throughDetails = false)
    {
        foreach (var start in headers.Where(s => !AlwaysSuppressed(s) && !s.Underlay && (only is null || ReferenceEquals(s, only))))
            foreach (var shape in start.Objects.OfType<ShapeObject>())
            {
                if (shape.EndSection is not { } end || !headers.Contains(end) || endsIn?.Invoke(end) == false
                    || shape is LineObject && shape.Bounds.Width > 0)
                    continue;
                int from = headers.IndexOf(start), to = headers.IndexOf(end);
                if (to <= from)
                    continue;
                // A box with rounded corners, from a report or page header down into the records
                // below, is drawn whole, its corners kept, as tall as the sections it crosses
                // make it for one record: its top's distance down them to where it ends. Its
                // stored height is the one it was designed with: a work order's contact list's
                // frame was 865 twips there, where Crystal closes it 801 twips down, at the
                // bottom of the list's one record, and ours ran 3pt past the subreport's end.
                //
                // So is one across sections that each print once at one height: the panel under a
                // meter bill's totals, from one group footer into the next. In pieces it had square
                // corners, as an edge left open has none to round.
                if (shape is BoxObject { CornerEllipseWidthTwips: > 0 }
                    && (throughDetails || headers.Skip(from).Take(to - from).All(s =>
                        (s.Type != SectionType.Details || AlwaysSuppressed(s)) && OfOneHeight(s, start.SuppressFormula))))
                {
                    int height = EndBottomTwipsBelow(headers, from, to, shape);
                    if (height > 0)
                    {
                        if (!pieces.TryGetValue(start, out var whole))
                            pieces[start] = whole = [];
                        whole.Add((shape, shape.Bounds with { Height = height }, false, false));
                    }
                    continue;
                }
                // A rule that ends in the details runs through every record to the last one's.
                bool runsOn = throughDetails && shape is LineObject && end.Type == SectionType.Details;
                var drawn = new List<(Section Section, ObjectBounds Bounds)>();
                for (int i = from; i <= to; i++)
                {
                    var section = headers[i];
                    if (AlwaysSuppressed(section) || section.Underlay)
                        continue;
                    int top = i == from ? shape.Bounds.Top : 0;
                    int bottom = i == to && !runsOn ? shape.EndBottomTwips : section.HeightTwips;
                    if (bottom > top)
                        drawn.Add((section, shape.Bounds with { Top = top, Height = bottom - top }));
                }
                // Edges go on the first and last pieces drawn: ending in a suppressed header,
                // Top5USA-piechart's frame is closed at the bottom of the header before it. A
                // frame that ends below the details is not closed in them: they print for every
                // record, and an invoice's had a rule under each line that Crystal does not draw.
                for (int p = 0; p < drawn.Count; p++)
                {
                    if (!pieces.TryGetValue(drawn[p].Section, out var list))
                        pieces[drawn[p].Section] = list = [];
                    bool openBottom = p < drawn.Count - 1 || runsOn
                        || drawn[p].Section is { Type: SectionType.Details } last && !ReferenceEquals(last, end);
                    list.Add((shape, drawn[p].Bounds, p > 0, openBottom));
                }
            }
    }

    // How far down a shape reaches from its top, through the sections from its own
    // (headers[from]) to the one it ends in (headers[to]), each printed once.
    private static int EndBottomTwipsBelow(List<Section> headers, int from, int to, ShapeObject shape)
    {
        int height = shape.EndBottomTwips - shape.Bounds.Top;
        for (int i = from; i < to; i++)
            if (!AlwaysSuppressed(headers[i]) && !headers[i].Underlay)
                height += headers[i].HeightTwips;
        return height;
    }

    // See ShadowedColumns; empty outside a conversion.
    private Dictionary<string, string> _shadowedColumns = new(StringComparer.OrdinalIgnoreCase);

    // The DataSet field name of a database column.
    private string ColumnFieldName(DatabaseField f)
    {
        string name = SanitizeName(f.ColumnName);
        return _shadowedColumns.TryGetValue(name, out var renamed) ? renamed : name;
    }

    // The DataSet field a reference resolved to the name given reads: a database column's
    // under the name ShadowedColumns gave it, where a formula has the column's name, and a
    // formula ("@X"), running total ("#X") or parameter reference as it is.
    private static string ColumnRead(string reference, string name) =>
        OwnColumn(reference) is { } own ? own
        : reference.Trim().TrimStart('{') is { Length: > 0 } r && r[0] is not ('@' or '#' or '?' or '%')
        && FormulaTranspiler.ColumnFieldNames?.TryGetValue(SanitizeName(name), out var renamed) == true
            ? renamed!
            : name;

    // The same for a placed field, which keeps its column's table beside the column.
    private static string ColumnRead(FieldObject field, string name) =>
        OwnColumn(field.TableName, field.FieldName) ?? ColumnRead(field.FieldName, name);

    // The DataSet field GroupedColumns gives a table's column, or null where the column has the
    // field of its name.
    private static string? OwnColumn(string reference) =>
        s_groupedColumns is not null && s_groupedColumns.TryGetValue(reference.Trim().Trim('{', '}'), out var own) ? own : null;

    private static string? OwnColumn(string table, string column) =>
        table.Length > 0 ? OwnColumn($"{table}.{column}") : null;

    // The DataSet field a group, sort, summary or running total on a field reads.
    private static string ReadFieldName(string reference) =>
        ColumnRead(reference, SanitizeName(NormalizeFieldName(reference)));

    // See GroupedColumns; null outside a conversion.
    [ThreadStatic] private static Dictionary<string, string>? s_groupedColumns;

    // The DataSet field a group reads: the one GroupedColumns gives its table's column, or
    // the field of its name.
    private static string GroupFieldName(GroupDefinition group) =>
        s_groupedColumns is not null
        && s_groupedColumns.TryGetValue($"{group.TableName}.{group.FieldName}", out var name)
            ? name
            : ReadFieldName(group.FieldName);

    /// <summary>
    /// Columns a group reads from a table whose column name another table's column already
    /// gives its DataSet field, each keyed "Table.Column" and mapped to a field of its own.
    /// Crystal groups on the column of the table the group names: an invoice that groups on
    /// the invoice table's customer code and prints the customer table's prints one invoice
    /// per invoice code, and where the two tables are not linked the customer code changes
    /// from record to record. The DataSet keeps one field per name, the first table's, and
    /// grouping on it broke one invoice into one per customer row.
    ///
    /// A formula reads the column of the table it names too: a certificate whose owner's
    /// address is a formula of the customer table's Address1, beside a property table with a
    /// column ADDRESS1 of its own, printed the property's address in place of the owner's. So
    /// does everything else that names a column: a placed field, one in a text object, a
    /// summary, a chart, a running total, a sort, a subreport's link and a section's or an
    /// object's condition. A list that prints the account table's balance beside the ledger table's
    /// printed the one twice.
    /// </summary>
    private static Dictionary<string, string> GroupedColumns(ReportDefinition report)
    {
        var grouped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dbFields = report.Fields.OfType<DatabaseField>().ToList();
        var taken = report.Fields.Select(f => SanitizeName(f is DatabaseField ? f.Name : FieldKey(f)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var objects = report.Sections.SelectMany(s => s.Objects).ToList();
        var runningTotals = report.Fields.OfType<RunningTotalField>().ToList();
        // What names its column as a formula does.
        var texts = new[] { report.RecordSelectionFormula, report.GroupSelectionFormula }
            .Concat(report.Sections.SelectMany(s => new[] { s.SuppressFormula, s.NewPageBeforeFormula, s.NewPageAfterFormula,
                s.NewPageAfterRecordsFormula, s.BackColorFormula }))
            .Concat(objects.SelectMany(o => new[] { o.SuppressFormula, o.Format?.FontSizeFormula, o.Format?.FontStyleFormula,
                o.Format?.BorderTopFormula, o.Format?.BorderBottomFormula, o.Format?.DateOrderFormula,
                o.Format?.CurrencySymbolFormula, o.Format?.CurrencySymbolTypeFormula,
                (o as SubreportObject)?.OnDemandCaptionFormula, (o as TextObject)?.Text }))
            .Concat(objects.OfType<SubreportObject>().SelectMany(s => s.Links.Values).Select(l => "{" + l + "}"))
            .Concat(runningTotals.SelectMany(r => new[]
            {
                r.EvaluateOn == RunningTotalCondition.OnChangeOfField ? "{" + r.EvaluateCondition + "}" : r.EvaluateCondition,
                r.ResetOn == RunningTotalCondition.OnChangeOfField ? "{" + r.ResetCondition + "}" : r.ResetCondition,
            }));
        static IEnumerable<(string Table, string Column)> Named(IEnumerable<string?> texts) =>
            texts.OfType<string>().SelectMany(t => TableColumnReference.Matches(t))
                .Select(m => (TableOf(m.Groups[1].Value.Trim()), m.Groups[2].Value.Trim()));
        // A report moved to another table can keep the first one's name in a field, and data
        // given table by table then has no such column: those stay with the field there is.
        var tables = report.DataSources.SelectMany(d => d.Tables).Select(t => t.Alias.Length > 0 ? t.Alias : t.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var read = report.Groups.Select(g => (Table: g.TableName, Column: g.FieldName))
            .Concat(Named(report.Fields.OfType<FormulaField>().Select(f => f.FormulaText)))
            .Concat(Named(texts)
            .Concat(objects.OfType<FieldObject>().Select(o => (Table: o.TableName, Column: o.FieldName)))
            .Concat(objects.OfType<ChartObject>().SelectMany(c => c.CategoryTables.Zip(c.CategoryFields)
                .Append((c.SeriesTable, c.SeriesField))).Select(c => (Table: c.Item1, Column: c.Item2)))
            .Concat(report.SortFields.Select(s => (Table: s.TableName, Column: s.FieldName)))
            .Concat(runningTotals.Select(r => (Table: r.SummarizedTableName, Column: r.SummarizedFieldName)))
            .Where(c => tables.Count == 0 || tables.Contains(c.Table)));
        // A summary in a text object names its function first, "Sum of Table.Column".
        static string TableOf(string named) =>
            named.LastIndexOf(" of ", StringComparison.Ordinal) is > 0 and var of ? named[(of + 4)..] : named;
        foreach (var g in read)
        {
            if (string.IsNullOrEmpty(g.Table)) continue;
            var sameName = dbFields.Where(f => string.Equals(SanitizeName(f.ColumnName),
                SanitizeName(g.Column), StringComparison.OrdinalIgnoreCase)).ToList();
            if (sameName.Count < 2 || string.IsNullOrEmpty(sameName[0].TableName)
                || string.Equals(sameName[0].TableName, g.Table, StringComparison.OrdinalIgnoreCase)
                || !sameName.Skip(1).Any(f => string.Equals(f.TableName, g.Table, StringComparison.OrdinalIgnoreCase)))
                continue;
            string key = $"{g.Table}.{g.Column}";
            if (grouped.ContainsKey(key)) continue;
            // The DataSet writes the field under the column's own spelling, which a formula's
            // reference need not share.
            var column = sameName.Skip(1).First(f => string.Equals(f.TableName, g.Table, StringComparison.OrdinalIgnoreCase));
            string own = $"{column.TableName}.{column.ColumnName}";
            if (grouped.TryGetValue(own, out var existing))
            {
                grouped[key] = existing;
                continue;
            }
            string to = SanitizeName($"{g.Table}_{g.Column}");
            for (int i = 2; taken.Contains(to); i++) to = SanitizeName($"{g.Table}_{g.Column}{i}");
            taken.Add(to);
            grouped[key] = grouped[own] = to;
        }
        return grouped;
    }

    // A formula's reference to a table's column, "{Table.Column}".
    private static readonly System.Text.RegularExpressions.Regex TableColumnReference =
        new(@"\{([^.?@#{}]+)\.([^{}]+)\}");

    /// <summary>
    /// The formulas and running totals another field of the report has the DataSet name of,
    /// each keyed as a reference names it ("@Formula", "#Running Total") and mapped to a name
    /// of its own. Crystal tells a formula, a running total and a column of one name apart by
    /// the marker, and two formulas by any character that differs, where a DataSet holds one
    /// field per name, of letters, digits and underscores. The running total won: a summary
    /// whose formula Period Total adds interest to the running total of that name printed the
    /// running total, 330.00, where Crystal prints 340.00. Of two formulas, Line Text and
    /// line_text, the first won, and of a column and a running total the column, so a total
    /// beside the column it adds up printed the record's own value.
    ///
    /// A running total gives way to a column or formula, and a formula to an earlier one. A
    /// column gives way to a formula in ShadowedColumns.
    /// </summary>
    private static Dictionary<string, string> SharedNames(ReportDefinition report)
    {
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var columns = report.Fields.OfType<DatabaseField>().Select(f => SanitizeName(f.ColumnName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var marked = report.Fields.OfType<FormulaField>().Select(f => (Marker: '@', Name: f.Name))
            .Concat(report.Fields.OfType<RunningTotalField>().Select(f => (Marker: '#', Name: f.Name)))
            .Where(f => f.Name.Length > 0).ToList();
        var taken = marked.Select(f => SanitizeName(f.Name)).Concat(columns).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The formula or running total each name went to. A report that declares one twice
        // declares the same one, and both read its field.
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (marker, name) in marked)
        {
            string key = marker + name, safe = SanitizeName(name);
            if (renamed.ContainsKey(key)) continue;
            bool free = !(marker == '#' && columns.Contains(safe));
            if (free && (owners.TryAdd(safe, key) || string.Equals(owners[safe], key, StringComparison.OrdinalIgnoreCase)))
                continue;
            string stem = marker == '#' ? safe + "_running" : safe + "_", to = marker == '#' ? stem : stem + "2";
            for (int i = marker == '#' ? 2 : 3; !taken.Add(to); i++) to = stem + i;
            renamed[key] = to;
        }
        return renamed;
    }

    /// <summary>
    /// Columns a formula shares its name with, each mapped to the name the DataSet declares
    /// the column under instead, so that the formula keeps its own. A DataSet holds one field
    /// per name, and the column won: boyum__BOM's formula ParentPrice, "ToText
    /// ({Header.ParentPrice}) + ' ' + {Header.ParentCurrency}", printed the bare column,
    /// "240" where Crystal prints "240.00 $". Every placed "@ParentPrice" and every
    /// "{@ParentPrice}" already read Fields!ParentPrice, so giving that name to the formula
    /// puts them right, and the column's own references, which are all in formula text,
    /// are written to its new name (FormulaTranspiler.ColumnFieldName).
    ///
    /// Crystal keeps the two apart wherever both are read, too: a report grouped on a column
    /// Region that heads each group with its formula region, "Region: " + the column, prints
    /// the label and the region, where the column won and printed the region alone. So a
    /// placed or summarised column, one in a text object, and a group, sort or running total
    /// on it read the column's new name (ColumnRead), and a "@" reference the formula's. So
    /// does a subreport's link. Left to the column, as before, where a database picture shows
    /// it, or a chart or cross-tab might read it, which read it by its own name. A formula
    /// that is just the column itself ("{Header.Status}" named Status) is left to the column,
    /// which is the same value.
    /// </summary>
    private static Dictionary<string, string> ShadowedColumns(ReportDefinition report)
    {
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var columns = report.Fields.OfType<DatabaseField>().Select(f => SanitizeName(f.ColumnName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var taken = report.Fields.Select(f => SanitizeName(f is DatabaseField ? f.Name : FieldKey(f))).Concat(columns)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var objects = report.Sections.SelectMany(s => s.Objects).ToList();
        if (objects.Any(o => o is ChartObject or CrossTabObject))
            return renamed;

        static string LastPart(string reference)
        {
            string s = reference.Trim().Trim('{', '}');
            return SanitizeName(FieldNaming.WithoutTable(s));
        }
        static bool IsOtherKind(string reference) => reference.Trim().TrimStart('{') is { Length: > 0 } s && s[0] is '@' or '?' or '#' or '%';

        var readDirectly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in objects)
        {
            if (o is ImageObject { Source: ImageSourceKind.Database } image && !IsOtherKind(image.FieldName))
                readDirectly.Add(LastPart(image.FieldName));
        }

        foreach (var f in report.Fields.OfType<FormulaField>())
        {
            string name = SanitizeName(FieldKey(f));
            if (!columns.Contains(name) || readDirectly.Contains(name) || renamed.ContainsKey(name))
                continue;
            string body = System.Text.RegularExpressions.Regex.Replace(f.FormulaText, @"//[^\r\n]*", "").Trim().TrimEnd(';').Trim();
            if (System.Text.RegularExpressions.Regex.IsMatch(body, @"^\{[^{}@?#%]+\}$") && LastPart(body).Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            string to = name + "_column";
            for (int i = 2; taken.Contains(to); i++) to = $"{name}_column{i}";
            taken.Add(to);
            renamed[name] = to;
        }
        return renamed;
    }

    // A report header below another that does not fit in what is left of the first page.
    // Crystal keeps a section together by default and prints it whole at the top of the next
    // page. Its objects placed one by one in the body each moved on only when it did not fit
    // itself: a form's logo and title printed at the foot of the notice above it, and the
    // form's lines on the page after. In a table of its own (WriteRoutedReportHeaders) the
    // section is a row kept together, which the engine moves whole. One taller than a page
    // runs on, as it did. A subreport prints in its frame, not on pages of its own.
    private bool MovesToNextPageWhole(ReportDefinition report, Section section)
    {
        if (section.Type != SectionType.ReportHeader || Root is not null && !ReferenceEquals(Root, report)
            || !section.KeepTogether || section.Suppress || section.Underlay || section.SuppressFormula is not null
            || !HasRenderableContent(section))
            return false;
        int top = ReportHeaderSpaceTwips(report.Sections.TakeWhile(s => s != section));
        int room = report.Page.HeightTwips - report.Page.TopMarginTwips - report.Page.BottomMarginTwips
                   - report.Sections.Where(s => s.Type == SectionType.PageFooter && !s.Suppress).Sum(s => s.HeightTwips);
        return top > 0 && top + section.HeightTwips > room && section.HeightTwips <= room;
    }

    private static int ReportHeaderSpaceTwips(IEnumerable<Section> sections) =>
        sections.Where(s => s.Type == SectionType.ReportHeader && !s.Suppress && !s.Underlay).Sum(s => s.HeightTwips);

    private static int ReportFooterSpaceTwips(IEnumerable<Section> sections) =>
        sections.Where(s => s.Type == SectionType.ReportFooter && !s.Suppress && !s.Underlay).Sum(s => s.HeightTwips);

    /// <summary>
    /// Whether a Details table would have any column to build from: placed field objects,
    /// database columns, or images. WriteDetailsTable writes nothing at all when none of
    /// the three exist — a Details section holding only static text — so this is also what
    /// decides whether the Body commits to having a table. Deciding that on the broader
    /// "Details has any object" count opens a &lt;ReportItems&gt; the table never fills,
    /// which the engine rejects ("At least one item must be in the ReportItems").
    /// </summary>
    private static bool DetailsTableHasColumns(List<Section> detailsSections, ReportDefinition report) =>
        detailsSections.SelectMany(s => s.Objects.OfType<FieldObject>()).Any()
        || report.Fields.OfType<DatabaseField>().Any()
        || detailsSections.SelectMany(s => s.Objects.OfType<ImageObject>())
            .Any(i => i.Source == ImageSourceKind.Database || i.ImageData is not null);

    /// <summary>
    /// The value a null database field of this type reads as where the report converts
    /// database nulls, as the Crystal runtime reads it: "" for a string, 0 for a number and
    /// False for a boolean. Null for a date, whose default Crystal prints blank.
    /// </summary>
    private static string? NullDefaultLiteral(string dataType) => dataType switch
    {
        "String" => "\"\"",
        "Boolean" => "False",
        _ when IsNumericType(dataType) => "0",
        _ => null
    };

    /// <summary>The DataSet fields database images show, which have no default for a null.</summary>
    private static HashSet<string> DatabaseImageFieldNames(ReportDefinition report) =>
        report.Sections.SelectMany(s => s.Objects.OfType<ImageObject>())
            .Where(i => i.Source == ImageSourceKind.Database)
            .Select(i => SanitizeName(NormalizeFieldName(i.FieldName)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The name each database field's stored value is read under where the report converts
    /// database nulls (see WriteDataSets), by the field's own name. A field a database image
    /// shows is left out, as an image has no default.
    /// </summary>
    private Dictionary<string, string> StoredValueFieldNames(ReportDefinition report, List<DatabaseField> dbFields)
    {
        var images = DatabaseImageFieldNames(report);
        var taken = dbFields.Select(ColumnFieldName)
            .Concat(report.Fields.Where(f => f is not DatabaseField).Select(f => SanitizeName(FieldKey(f))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in dbFields)
        {
            string name = ColumnFieldName(f);
            if (names.ContainsKey(name) || images.Contains(name) || NullDefaultLiteral(f.DataType) is null) continue;
            string stored = name + "_Stored";
            while (!taken.Add(stored)) stored += "_";
            names[name] = stored;
        }
        return names;
    }

    /// <summary>
    /// A formula's value where the report keeps database nulls. Crystal stops a formula at the
    /// first null field it reads, and the formula is null and prints nothing: a name and address
    /// built from several columns, one of them null, prints no line at all. Read as "" or 0 the
    /// null let it print, and the lines it added grew the band. The fields the formula reads
    /// every time it runs are tested first. Switch, unlike IIf, keeps the expression's type
    /// and is Nothing when no test holds; the engine wants two pairs, so the second is one that
    /// never holds. Where the report converts other nulls, the formula prints its type's
    /// default instead.
    /// </summary>
    private static string NullGuard(string expr, IReadOnlyList<string> fields, string? defaultFor)
    {
        if (fields.Count == 0 || expr is "=\"\"" or "=0")
            return expr;
        // A comparison with Nothing, not IsNothing, which does not take the NaN a null number
        // reads as.
        string notNull = "Not (" + string.Join(" Or ", fields.Select(f => $"Fields!{f}.Value = Nothing")) + ")";
        string? fallback = defaultFor switch
        {
            null => null,
            "String" => "\"\"",
            "Boolean" => "False",
            "DateTime" or "Date" or "Time" => null,
            _ => "0"
        };
        return $"=Switch({notNull}, {expr[1..]}, {(fallback is null ? "False, Nothing" : "True, " + fallback)})";
    }

    /// <summary>
    /// The database fields a formula reads every time it runs (see RdlEmitter.CollectReads):
    /// its own, and where a formula that comes out null stays null, those of the formulas it
    /// reads, which are null when it would be.
    /// </summary>
    private static IEnumerable<string> NullableFields(string formula, Dictionary<string, List<string>> reads,
        HashSet<string> columns, bool throughFormulas, HashSet<string> visited)
    {
        if (!reads.TryGetValue(formula, out var read) || !visited.Add(formula))
            yield break;
        foreach (string name in read)
        {
            if (columns.Contains(name))
                yield return name;
            else if (throughFormulas)
                foreach (string field in NullableFields(name, reads, columns, throughFormulas, visited))
                    yield return field;
        }
    }

    /// <summary>
    /// Wraps text-typed column references in <c>Val()</c> when the expression is doing
    /// arithmetic on them. Crystal types plenty of numeric-looking columns as text, and the
    /// engine then rejects the whole expression ("'-' operator works only on numbers") —
    /// but *retyping the column* was tried and measurably regressed both corpora, because a
    /// column used as a number in one formula is routinely a genuine string in another. So
    /// the coercion goes at the reference site, leaving the column's declared type alone.
    ///
    /// Only applied to an expression containing <c>-</c>, <c>*</c> or <c>/</c> and holding
    /// no string literal and no <c>&amp;</c> — Crystal's <c>+</c> is concatenation whenever
    /// a string is in reach, so those two exclusions are what separate "summing text
    /// columns" from "joining them". Same rule the parser's numeric inference already uses.
    /// <c>Val</c> rather than <c>CDbl</c> because it is total: a blank or non-numeric value
    /// yields 0 instead of throwing mid-render.
    ///
    /// A column whose text is cut, measured or trimmed is read as text whatever arithmetic
    /// says where to cut it: Left({T.Name}, Len({T.Name}) - 1) gave "0" for a name.
    /// </summary>
    private static string CoerceStringFieldsForArithmetic(string expr, HashSet<string> stringFieldNames)
    {
        if (stringFieldNames.Count == 0) return expr;
        if (expr.Contains('"') || expr.Contains('&')) return expr;
        if (expr.IndexOfAny(['-', '*', '/']) < 0) return expr;

        return FieldReference.Replace(expr, m =>
            stringFieldNames.Contains(m.Groups[1].Value) && !TextArgument.IsMatch(expr[..m.Index]) ? $"Val({m.Value})" : m.Value);
    }

    // What stands before a field given to a function as its text.
    private static readonly System.Text.RegularExpressions.Regex TextArgument =
        new(@"\b(?:Left|Right|Mid|Len|Trim|LTrim|RTrim|UCase|LCase)\($",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Same use-site coercion as <see cref="CoerceStringFieldsForArithmetic"/>, for the
    /// other place an untyped column is rejected outright: <c>Not {flag}</c>, which the
    /// engine turns down with "NOT requires boolean expression" before any data is read.
    /// The column really is a flag - Crystal would not negate it otherwise - so the fix
    /// is to say so at the point of use rather than to retype the column, which would
    /// also change how every other reference to it reads its value.
    /// </summary>
    private static string CoerceStringFieldsForBoolean(string expr, HashSet<string> stringFieldNames)
    {
        if (stringFieldNames.Count == 0 || !expr.Contains("Not", StringComparison.OrdinalIgnoreCase))
            return expr;

        return NegatedFieldReference.Replace(expr, m =>
            stringFieldNames.Contains(m.Groups[1].Value)
                ? $"Not (CBool(Fields!{m.Groups[1].Value}.Value))"
                : m.Value);
    }

    /// <summary>
    /// "Not" applied to a parenthesised field reference - the only shape the emitter
    /// produces. Matching a bare or optionally-parenthesised operand instead would let
    /// the trailing ")" bind to a paren belonging to an enclosing expression, and
    /// rewriting the match would then unbalance it.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex NegatedFieldReference =
        new(@"\bNot\s*\(\s*Fields!([A-Za-z0-9_]+)\.Value\s*\)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex FieldReference =
        new(@"Fields!([A-Za-z0-9_]+)\.Value", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// A running total's evaluate formula as an RDL condition, without its leading "=", or
    /// null when it cannot be one: a formula that does not read as true or false (a
    /// comparison, And, Or, Not, In, Like, or an if whose branches are True or False) or that
    /// reads a field the DataSet will not have. Crystal requires the formula to be Boolean;
    /// one that is not would make the engine reject the whole running total.
    /// </summary>
    private static string? EvaluateConditionExpression(string? text,
        HashSet<string> dataSetFieldNames, HashSet<string> stringFieldNames)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string topLevel = System.Text.RegularExpressions.Regex.Replace(text, @"""[^""]*""|'[^']*'|\{[^}]*\}", "x");
        int depth = 0;
        var outside = new System.Text.StringBuilder();
        foreach (char c in topLevel)
        {
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (depth == 0) outside.Append(c);
        }
        string bare = outside.ToString();
        bool boolean = System.Text.RegularExpressions.Regex.IsMatch(bare, @"[<>=]|\b(?:and|or|not|in|like|startswith|isnull)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            && !System.Text.RegularExpressions.Regex.IsMatch(bare, @"^\s*if\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(bare, @"^\s*if\b.*\bthen\s+(?:true|false)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
        if (!boolean) return null;
        string expr = FormulaTranspiler.ToRdlExpression(new FormulaField { Name = "_", FormulaText = text });
        if (expr is "=\"\"" or "=0" || ReferencesUnknownField(expr, dataSetFieldNames)) return null;
        expr = CoerceStringFieldsForBoolean(CoerceStringFieldsForArithmetic(expr, stringFieldNames), stringFieldNames);
        return expr.StartsWith('=') ? expr[1..] : expr;
    }

    /// <summary>
    /// The group, numbered from 1 outermost first, within which a running total runs, or null
    /// for one that runs over the whole report. Crystal starts a total again before the record
    /// on which its reset happens, so that record is the first of the new run. A reset on a
    /// change of group is that group. A reset on a change of a field is a group on that field,
    /// where the report has one: its records are sorted by the field there, so the field's
    /// value changes where a new group starts. A reset formula that only asks whether fields
    /// changed from the record before, {T.F} &lt;&gt; Previous({T.F}) or several of them
    /// joined by Or, is the innermost of the groups on those fields. RDL starts a running
    /// value again only at a group, so any other reset, a field the report does not group on
    /// or any other formula, is left to run over the whole report.
    /// </summary>
    /// <summary>
    /// What a running total adds for one record, as Crystal formula text, where it sums and
    /// starts again with group <paramref name="group"/>: its field, or under an evaluate formula
    /// the field where the formula is true and 0 elsewhere. Read in that group's footer, the
    /// total is this summed over the group's records. Null for any other running total.
    /// </summary>
    private static string? RunningTotalPerRecord(ReportDefinition report, string name, int group)
    {
        var f = report.Fields.OfType<RunningTotalField>()
            .FirstOrDefault(r => r.Name.TrimStart('#').Equals(name, StringComparison.OrdinalIgnoreCase));
        if (f is null || f.Function != AggregateFunction.Sum || string.IsNullOrEmpty(f.SummarizedFieldName)
            || ResetGroupNumber(f, report) != group)
            return null;
        // The summarized field is named as a formula, a table's column, or a bare column.
        string summarized = f.SummarizedFieldName.Trim('{', '}');
        if (summarized.IndexOfAny(['@', '#', '?', '.']) < 0)
        {
            var columns = report.Fields.OfType<DatabaseField>().Where(d =>
                d.ColumnName.Equals(summarized, StringComparison.OrdinalIgnoreCase)).ToList();
            if ((columns.FirstOrDefault(d => d.TableName.Equals(f.SummarizedTableName, StringComparison.OrdinalIgnoreCase))
                    ?? columns.FirstOrDefault()) is not { } column)
                return null;
            summarized = $"{column.TableName}.{column.ColumnName}";
        }
        string field = "{" + summarized + "}";
        return f.EvaluateOn switch
        {
            RunningTotalCondition.None => field,
            RunningTotalCondition.OnFormula when !string.IsNullOrWhiteSpace(f.EvaluateCondition) =>
                $"if ({f.EvaluateCondition}) then {field} else 0",
            _ => null,
        };
    }

    private static int? ResetGroupNumber(RunningTotalField f, ReportDefinition report)
    {
        switch (f.ResetOn)
        {
            case RunningTotalCondition.OnChangeOfGroup:
                return f.ResetGroup >= 1 && f.ResetGroup <= report.Groups.Count ? f.ResetGroup : null;
            case RunningTotalCondition.OnChangeOfField:
                return GroupOnField(report, f.ResetCondition);
            case RunningTotalCondition.OnFormula when !string.IsNullOrWhiteSpace(f.ResetCondition):
                int? innermost = null;
                foreach (string term in System.Text.RegularExpressions.Regex.Split(f.ResetCondition, @"\bor\b",
                             System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    var m = FieldChangeTest.Match(term);
                    if (!m.Success || GroupOnField(report, m.Groups["a"].Success ? m.Groups["a"].Value : m.Groups["b"].Value) is not int group)
                        return null;
                    innermost = Math.Max(innermost ?? 0, group);
                }
                return innermost;
        }
        return null;
    }

    /// One field compared with its value on the record before: {T.F} &lt;&gt; Previous({T.F}),
    /// either way round, in parentheses or not.
    private static readonly System.Text.RegularExpressions.Regex FieldChangeTest = new(
        @"^\s*\(?\s*(?:\{(?<a>[^{}]+)\}\s*<>\s*Previous\s*\(\s*\{\k<a>\}\s*\)|Previous\s*\(\s*\{(?<b>[^{}]+)\}\s*\)\s*<>\s*\{\k<b>\})\s*\)?\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// The report's dates and dates and times, as a formula names them: "Table.Column",
    /// "@Formula" and "?Parameter" (see RdlEmitter.DateArithmetic).
    /// </summary>
    private static HashSet<string> DateReferences(ReportDefinition report) =>
        report.Fields.Select(f => f switch
            {
                DatabaseField db when db.DataType is "DateTime" or "Date" => $"{db.TableName}.{db.ColumnName}",
                ParameterField p when p.DataType is "DateTime" or "Date" => "?" + p.Name.TrimStart('?'),
                FormulaField fo when fo.ResultType is "DateTime" or "Date" => "@" + fo.Name.TrimStart('@'),
                _ => null,
            })
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The first group, numbered from 1, that starts a new group on each value of a field
    /// ("Table.Column" or "@Formula", braced or not), or null when no group does: a group on a
    /// date's interval, or in a specified order, breaks elsewhere than where the value changes.
    /// </summary>
    private static int? GroupOnField(ReportDefinition report, string? reference)
    {
        string name = (reference ?? "").Trim().Trim('{', '}').Trim();
        if (name.Length == 0) return null;
        int dot = FieldNaming.TableStop(name);
        string table = dot >= 0 ? name[..dot] : "";
        string column = dot >= 0 ? name[(dot + 1)..] : name;
        for (int gi = 0; gi < report.Groups.Count; gi++)
        {
            var g = report.Groups[gi];
            if (g.Condition == GroupCondition.EachValue && g.SortOrder != GroupSortOrder.Specified
                && string.Equals(g.FieldName, column, StringComparison.OrdinalIgnoreCase)
                && (table.Length == 0 || g.TableName.Length == 0 || string.Equals(g.TableName, table, StringComparison.OrdinalIgnoreCase)))
                return gi + 1;
        }
        return null;
    }

    /// <summary>
    /// Whether an RDL expression has one value on every record of an instance of the group at
    /// <paramref name="level"/> (0 the outermost): it reads only parameters, constants,
    /// aggregates over that group or one around it, and formulas that do the same, which
    /// <paramref name="formulaExpr"/> gives by field name.
    /// </summary>
    private static bool SameThroughGroup(string expr, int level, Func<string, string?> formulaExpr, int depth)
    {
        if (depth > 8) return false;
        var rest = new StringBuilder();
        int pos = 0;
        var aggregate = new System.Text.RegularExpressions.Regex(@"\b(Sum|Max|Min|Avg|Count|CountDistinct|First|Last)\s*\(");
        while (aggregate.Match(expr, pos) is { Success: true } m)
        {
            int close = -1, nesting = 0;
            bool quoted = false;
            for (int i = m.Index + m.Length - 1; i < expr.Length && close < 0; i++)
            {
                if (expr[i] == '"') quoted = !quoted;
                else if (!quoted && expr[i] == '(') nesting++;
                else if (!quoted && expr[i] == ')' && --nesting == 0) close = i;
            }
            if (close < 0) return false;
            var scope = System.Text.RegularExpressions.Regex.Match(expr[m.Index..(close + 1)], @",\s*""Group(\d+)""\s*\)$");
            if (!scope.Success || int.Parse(scope.Groups[1].Value) > level + 1) return false;
            rest.Append(expr, pos, m.Index - pos).Append('0');
            pos = close + 1;
        }
        rest.Append(expr, pos, expr.Length - pos);
        string unaggregated = rest.ToString();
        if (System.Text.RegularExpressions.Regex.IsMatch(unaggregated, @"\b(RunningValue|RowNumber|Previous|Next)\s*\(|Globals!"))
            return false;
        foreach (System.Text.RegularExpressions.Match f in System.Text.RegularExpressions.Regex.Matches(unaggregated, @"Fields!(\w+)\.Value"))
            if (formulaExpr(f.Groups[1].Value) is not string inner || !SameThroughGroup(inner.TrimStart('='), level, formulaExpr, depth + 1))
                return false;
        return true;
    }

    /// <summary>
    /// A DataSet field true on the first record of each instance of a group (numbered from 1,
    /// outermost first), for a running total evaluated on a change of that group that starts
    /// again with each instance of the group <paramref name="reset"/>. Crystal adds the record
    /// that starts each instance, as the instance starts, so a detail line already shows its
    /// instance's first record. An instance starts wherever the group's value or an outer
    /// group's changes, a date group's at the start of each interval: an account under a new
    /// region starts one of its own, and so does a null account. The records come sorted by the
    /// groups, so within an instance of the reset group, the records the total reads, a record
    /// starts an instance where it is the reset group's first, or where the values of the
    /// groups inside the reset group differ from the record before's. A field holds the test,
    /// since the engine refuses an aggregate inside another.
    ///
    /// Null for a total that runs over the whole report, or starts again inside the group it is
    /// evaluated on, for a group in a specified order, whose named groups are not printed, and
    /// for one whose field is not in the data. Over the whole report the record before is the
    /// table's, which the engine finds by reading every record up to it, and a running value
    /// read in a group footer reads every record again; a grouped report of 4,000 records took
    /// 100 seconds instead of 2.
    /// </summary>
    private static (string Name, string Value)? FirstRecordOfGroup(ReportDefinition report, int group, int reset,
        HashSet<string> dataSetFieldNames)
    {
        if (reset < 1 || reset > group || group > report.Groups.Count) return null;
        if (report.Groups.Take(group).Any(g => g.SortOrder == GroupSortOrder.Specified)) return null;
        string key = string.Join(" & ChrW(30) & ", report.Groups.Skip(reset).Take(group - reset).Select(g =>
        {
            string value = IntervalStart($"Fields!{GroupFieldName(g)}.Value", g.Condition);
            return $"IIf(IsNothing({value}), \"N\", \"V\" & CStr({value}))";
        }));
        if (ReferencesUnknownField(key, dataSetFieldNames)) return null;
        string test = $"RowNumber(\"Group{reset}\") = 1";
        if (key.Length > 0)
            test += $" OrElse {key} <> Previous({key}, \"Group{reset}\")";
        return ($"CrystalGroup{group}StartIn{reset}", "=" + test);
    }

    /// <summary>
    /// Whether an expression references a DataSet field that will not exist. Such a
    /// reference can never resolve, and the engine treats it as fatal rather than empty.
    /// </summary>
    private static bool ReferencesUnknownField(string expr, HashSet<string> dataSetFieldNames)
    {
        foreach (System.Text.RegularExpressions.Match m in FieldReference.Matches(expr))
            if (!dataSetFieldNames.Contains(m.Groups[1].Value))
                return true;
        return false;
    }

    /// Every function the engine's expression parser treats as an aggregate, and so
    /// refuses inside a Grouping expression (Parser.cs dispatches these to its
    /// FunctionAggr* family before ordinary function resolution).
    private static readonly string[] AggregateFunctionNames =
    [
        "Sum", "Avg", "Min", "Max", "Count", "CountRows", "CountDistinct",
        "First", "Last", "Next", "Previous", "RowNumber", "RunningValue",
        "StDev", "StDevP", "Var", "VarP", "Aggregate", "Level",
    ];

    private static bool ContainsAggregateCall(string expr) =>
        AggregateFunctionNames.Any(name => System.Text.RegularExpressions.Regex.IsMatch(
            expr, $@"\b{name}\s*\(", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

    /// <summary>
    /// Sanitized names of formulas that some formula references as a number — written
    /// adjacent to an arithmetic operator, as {@Total} * 2 or x - {@Total}. Only used to
    /// pick the placeholder for a formula that could not be translated, so it deliberately
    /// tests reference *sites* rather than trying to type the formula's own body. Mirrors
    /// the numeric-usage inference the parser applies to synthesized fields.
    /// </summary>
    private static HashSet<string> NumericallyUsedFormulaNames(ReportDefinition report,
        List<FormulaField> formulaFields)
    {
        // Section hooks count as reference sites too: a row-count formula is routinely
        // used only inside a table's suppress or page-break formula ("{@rowcount} -
        // ({?PerPage} - 1)"), never in another formula field, so scanning only the field
        // list left it degrading to "" and breaking that arithmetic. Not a comment: many a
        // formula opens with "//{@Name} to be placed in the group footer:", which read as a
        // division and gave a certificate's empty text a 0 to print.
        var texts = formulaFields.Select(f => f.FormulaText)
            .Concat(report.Sections.SelectMany(s => new[]
            {
                s.SuppressFormula, s.NewPageBeforeFormula, s.NewPageAfterFormula, s.BackColorFormula
            }))
            .Concat([report.RecordSelectionFormula, report.GroupSelectionFormula])
            .Where(t => !string.IsNullOrEmpty(t))
            .Select(t => WithoutComments(t!))
            .ToList();
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Not seeded with every formula the file records as numeric: an untranslatable one
        // that nothing does arithmetic on prints blank, which is less wrong than a 0.
        if (texts.Count == 0) return result;

        foreach (var f in formulaFields)
        {
            if (f.Name.Length == 0) continue;
            string reference = System.Text.RegularExpressions.Regex.Escape($"{{@{f.Name}}}");
            var adjacent = new System.Text.RegularExpressions.Regex(
                $@"[-*/]\s*\(*\s*{reference}|{reference}\s*\)*\s*[-*/]",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (texts.Any(t => adjacent.IsMatch(t)))
                result.Add(SanitizeName(FieldKey(f)));
        }

        // Numeric use is transitive, and the corpus needs it to be: a formula can be
        // subtracted from another while the values it is built out of are only ever
        // added together, and "+" alone is no evidence of arithmetic because Crystal
        // also concatenates with it. Carry the seed set down one reference at a time
        // instead, through bodies with no string literal in them - there every "+" must
        // be an addition, so every formula the body names is part of the same sum.
        // Without this a degraded operand two hops down stays "" and poisons the whole
        // expression with "'-' operator works only on numbers".
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var f in formulaFields)
            {
                if (f.Name.Length == 0 || !result.Contains(SanitizeName(FieldKey(f)))) continue;
                string body = WithoutComments(f.FormulaText ?? "");
                if (body.Contains('"')) continue;
                foreach (System.Text.RegularExpressions.Match m in
                         FormulaFieldReference.Matches(body))
                {
                    string referenced = FormulaTranspiler.MarkedFieldName('@', m.Groups[1].Value);
                    if (result.Add(referenced)) grew = true;
                }
            }
        }
        return result;
    }

    private static string WithoutComments(string formula) =>
        System.Text.RegularExpressions.Regex.Replace(formula, @"//[^\r\n]*", "");

    /// <summary>A "{@Name}" formula reference inside a Crystal formula body.</summary>
    private static readonly System.Text.RegularExpressions.Regex FormulaFieldReference =
        new(@"\{@([^}]+)\}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Declared parameters, keyed by the name a placed object or text reference uses and
    /// mapped to the RDL expression for them. The declared ReportParameter name has the
    /// SAP "$[Id]" wrapper stripped, so references must be built the same way to match.
    /// </summary>
    private static Dictionary<string, string> BuildParameterMap(ReportDefinition report) =>
        report.Fields.OfType<ParameterField>()
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => $"Parameters!{SanitizeName(FormulaTranspiler.StripSapParamWrapper(g.Key))}.Value",
                StringComparer.OrdinalIgnoreCase);
}
