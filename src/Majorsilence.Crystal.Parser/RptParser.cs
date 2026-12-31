using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Parser.Decryption;
using Majorsilence.Crystal.Parser.OleStorage;
using Majorsilence.Crystal.Parser.SavedData;
using Majorsilence.Crystal.Parser.Sections;

namespace Majorsilence.Crystal.Parser;

/// <summary>
/// Main entry point for parsing Crystal Reports .rpt files into a <see cref="ReportDefinition"/>.
///
/// The inflated TSLV stream layout:
///
/// AreaPair wrappers (flat, sibling records):
///   130/131  = ReportAreaPair   (Report Header + Footer areas)
///   132/133  = PageAreaPair     (Page Header + Footer areas)
///   134/135  = DetailAreaPair
///   136/137  = GroupAreaPair
///
/// Within each AreaPair (in order):
///   155 = AreaPairCode          (area pair type + group level)
///   138 = Area header           (area name, section count)  → end: 139
///   156 = AreaCode              (header vs footer, kind)
///   255 = SectionProperties     (area-level)
///   Section wrappers (one per section):
///     141/142 = ReportHeader section
///     143/144 = ReportFooter section
///     145/146 = PageHeader section
///     147/148 = PageFooter section
///     149/150 = Detail section
///     151/152 = GroupHeader section
///     153/154 = GroupFooter section
///   Section wrapper payload contains NESTED tag-140 (Section header):
///     tag-140 data: int32 height, bool hasRuler, int16u objectCount, string name
///   After section wrapper (flat):
///     157 = SectionCode
///     255 = SectionProperties   (section-level)
///     Objects (count from tag-140):
///       159 = FieldObject start  → payload contains nested 158 (ReportObject bounds)
///       160 = FieldObject end
///       165 = TextObject start   → payload contains nested 158
///       166 = TextObject end
///       170/171 = LineObject
///       172/173 = BoxObject
///
/// Tag-158 (ReportObject header, nested inside object wrappers):
///   int32 width, int32 height, int32 (zero), int32 (zero), string name
///   (all big-endian, from DataInputStream convention). Size only - no position.
/// Tag-190 (ObjectPlacement, the record immediately after each object wrapper):
///   uint16 left, uint16 top, in twips, relative to the section.
/// </summary>
public sealed partial class RptParser
{
    // FieldManager / field-definition tags
    /// <summary>
    /// Crystal's per-object and per-section format formulas. These arrive through the
    /// same record tag as user formulas but are not fields: they drive the Format Editor
    /// (a tooltip, a font size, a page break) rather than producing a row value, and one
    /// report carries as many copies as it has formatted objects - which is how they were
    /// found, as thousands of "Field X has duplicates" errors across 969 corpus files.
    ///
    /// Named rather than detected structurally because nothing in the record separates
    /// them from a user formula. The list is safe against catching a real one: across
    /// every occurrence of these names in both corpora, not one was referenced by another
    /// formula or placed as an object, so none could have contributed to a rendered
    /// report. It is not claimed to be complete - the last two were found in the public
    /// corpus after the rest came from the private one - but an unlisted hook cannot
    /// produce a duplicate field, because the converter refuses to emit a name twice. It
    /// merely leaks one unused field into the DataSet.
    /// </summary>
    private static readonly HashSet<string> ObjectFormatHookNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tool_Tip_Text", "Hyperlink_Text", "Display_String",
        "Font_Style", "Font_Size", "Font_Color", "Font_Name",
        "Top_Line_Style", "Bottom_Line_Style",
        "Currency_Symbol", "Currency_Symbol_Type", "Negative_Type",
        "Date_Order", "Date_First_Separator", "Date_Second_Separator",
        "Suppress_If_Zero", "Suppress_Blank_Section", "Section_Back_Color",
        "New_Page_Before", "New_Page_After", "New_Page_After_N_Records",
        "Reset_Page_N_After",
        "Running Total Condition Formula", "Group Sort Order Formula",
    };

    private const int TagDbFieldDef = 115;
    private const int TagFormulaFieldDef = 119;
    private const int TagParamFieldDef = 122;
    private const int TagCustomFunctionDef = 335;
    private const int TagReportOptions = 352;
    private const int TagRunningTotalFieldDef = 128;   // tag-128 → tag-126 → tag-113 (same as formula chain)

    // A running total's operation in Crystal's own numbering (0 sum, 1 average, 4 maximum,
    // 5 minimum, 6 count, 9 distinct count, 15 and 16 the Nth largest and smallest), with N
    // for those two. The largest and smallest with N of 1 are the maximum and minimum; the
    // variances and deviations, and any other N, stay a sum as before.
    private static AggregateFunction MapAggregateFunction(int code, int n) => code switch
    {
        1 => AggregateFunction.Average,
        4 => AggregateFunction.Maximum,
        5 => AggregateFunction.Minimum,
        6 => AggregateFunction.Count,
        9 => AggregateFunction.DistinctCount,
        15 when n == 1 => AggregateFunction.Maximum,
        16 when n == 1 => AggregateFunction.Minimum,
        _ => AggregateFunction.Sum
    };

    // Crystal Reports field value type codes (Little-Endian Int16 in TSLV tag-113).
    // Empirically derived, and codes 8 and 15 confirmed against the column *names* they
    // carry across a 120-file sample: every code-8 column is a yes/no flag (active,
    // approved, isEft, sendEftEmail, namealtered) and every code-15 one is a date
    // (asOfDate, dueDate, chqDate, changeDate). Code 8 previously said DateTime, which
    // left boolean columns non-boolean to the engine — "AND/OR operations require both
    // sides to be boolean expressions" for `{active} And {other}` — and code 15 fell
    // through to String, hiding real dates from the date-function overloads.
    //
    // The codes are the Crystal runtime's own value types: 0 and 1 the signed and unsigned
    // 8-bit integers, 2 and 3 the 16-bit, 4 and 5 the 32-bit, 6 Number, 7 Currency, 8
    // Boolean, 9 Date, 10 Time, 11 String, 12 and 13 the memos, 14 Blob, 15 DateTime. The
    // runtime gives every column of the corpora the type its code names here. There is no
    // 32-bit float among them: code 4, an identity column or a year, read as one, and was
    // typed Single in the RDL. An unsigned 32-bit integer stays a double, which holds it.
    // (The names for 6 and 7 are older than this and are read with DatabaseField.Currency.)
    private static string MapCrValueType(int code) => code switch
    {
        0  => "Int16",
        1  => "Int16",
        2  => "Int16",
        3  => "Int32",
        4  => "Int32",
        5  => "Float64",
        6  => "Currency",
        7  => "Float64",   // "Number" in Crystal UI (double-precision float)
        8  => "Boolean",
        9  => "DateTime",  // Date-only
        10 => "DateTime",
        11 => "String",
        12 => "String",    // Memo
        13 => "String",    // Memo
        14 => "String",    // Blob (treat as string for display)
        15 => "DateTime",
        _  => "String"
    };

    // A parameter's value type: 0-5 the integers, 6 Number, 7 Currency, 8 Boolean, 9 Date,
    // 10 Time, 11 String, 15 DateTime. Checked against the type the Crystal runtime gives
    // every parameter of the corpora, report and stored-procedure parameters alike. Read as
    // String, a Number parameter took "" for a blank one, and a String one was then retyped
    // by how a formula used it.
    // One of a running total's conditions at pos (see the tag-128 reading), and past it.
    // Anything it cannot read is no condition, as a total with none adds every record.
    private static (RunningTotalCondition On, int Group, string? Text, int Ordinal)
        ReadRunningTotalCondition(TslvRecord rec, ref int pos)
    {
        if (pos >= rec.Data.Length) return (RunningTotalCondition.None, 0, null, -1);
        var on = (RunningTotalCondition)rec.Data[pos++];
        switch (on)
        {
            case RunningTotalCondition.OnChangeOfGroup when pos + 2 <= rec.Data.Length:
                int group = (rec.Data[pos] << 8) | rec.Data[pos + 1];
                pos += 2;
                return (on, group, null, -1);
            case RunningTotalCondition.OnChangeOfField or RunningTotalCondition.OnFormula:
                string? text = rec.ReadMutf8String(pos, out int consumed);
                if (consumed <= 0 || pos + consumed + 3 > rec.Data.Length) break;
                int ordinal = (short)((rec.Data[pos + consumed + 1] << 8) | rec.Data[pos + consumed + 2]);
                pos += consumed + 3;
                return (on, 0, text, ordinal);
            case RunningTotalCondition.None:
                return (on, 0, null, -1);
        }
        pos = rec.Data.Length;
        return (RunningTotalCondition.None, 0, null, -1);
    }

    private static string MapParamValueType(int code) => code switch
    {
        >= 0 and <= 5 => "Int32",
        6  => "Float64",
        7  => "Float64",
        8  => "Boolean",
        9  => "DateTime",
        10 => "DateTime",
        15 => "DateTime",
        _  => "String"
    };

    // AreaPair boundary tags
    private const int TagReportAreaStart = 130;
    private const int TagPageAreaStart = 132;
    private const int TagDetailAreaStart = 134;
    private const int TagGroupAreaStart = 136;

    // Area (section) records
    private const int TagAreaHeader = 138;
    private const int TagAreaEnd = 139;
    private const int TagAreaCode = 156;
    private const int TagAreaPairCode = 155;
    private const int TagSectionProperties = 255;
    private const int TagSectionCode = 157;

    // Object records
    private const int TagFont = 8;
    private const int TagReportObjectHeader = 158;
    /// <summary>
    /// Object placement. Follows every object wrapper record as its immediate sibling,
    /// and carries the position the wrapper itself does not: two big-endian UInt16s,
    /// left then top, in twips, relative to the section's own top-left corner.
    /// </summary>
    private const int TagObjectPlacement = 190;
    private const int TagObjectBorder = 237;         // wraps a tag-236 child - see ExtractBorders
    private const int TagConditionalFormat = 191;    // one Highlighting Expert rule - see ExtractConditionalFormat

    /// <summary>
    /// Page setup. Two big-endian Int32s, page width then height in twips, already
    /// resolved for orientation - a landscape report stores the wider value first, so
    /// there is no separate flag to read.
    /// </summary>
    private const int TagPageSetup = 398;

    /// <summary>
    /// The template's own printer settings: two bytes, a 16-bit big-endian mask of which
    /// settings follow, then one 16-bit big-endian value per set bit in bit order, the
    /// fields and order of a Windows printer DEVMODE - see ExtractPageSetup.
    /// </summary>
    private const int TagPrinterSettings = 7;

    /// <summary>
    /// The printer the template is set for: two bytes, then the driver, printer and port
    /// names, each a big-endian Int32 length and that many bytes of NUL-terminated text -
    /// see ReadPrinterName.
    /// </summary>
    private const int TagPrinter = 3;

    /// <summary>
    /// Present when the template is set for "No Printer": two bytes, which the runtime then
    /// reports as the screen driver (DISPLAY) with NoPrinter set, and formats the template for
    /// the screen. See ResolveMargins. Such a template carries no record 3; one that has
    /// neither names no printer and is formatted against the default printer.
    /// </summary>
    private const int TagNoPrinter = 5;

    /// <summary>
    /// The page margins: four big-endian Int32s at bytes 3, 7, 11 and 15 - left, right, top,
    /// bottom, in twips - or 0x80000000 in all four when the report uses the default margins.
    /// </summary>
    private const int TagPageMargins = 102;

    /// <summary>The Details' multiple-column layout - see ReadDetailColumns.</summary>
    private const int TagDetailColumns = 108;

    /// <summary>One SQL Expression field - see ExtractSqlExpressions.</summary>
    private const int TagSqlExpression = 129;
    private const int TagFieldObjectStart = 159;
    private const int TagFieldObjectEnd = 160;
    private const int TagTextObjectStart = 165;
    private const int TagTextObjectEnd = 166;
    private const int TagSubreportObjectStart = 163; // placed subreport; inner report lives in the "Subdocument N" OLE storage
    private const int TagSubreportObjectEnd = 164;
    private const int TagSubreportLink = 262;        // inside 163..164: one link, the parameter's id and the parent's field
    private const int TagLineObjectStart = 170;
    private const int TagLineObjectEnd = 171;
    private const int TagBoxObjectStart = 172;
    private const int TagBoxObjectEnd = 173;
    private const int TagCrossTabObjectStart = 185;  // cross-tab grid; contains 229 group records and 161 cell objects
    private const int TagCrossTabObjectEnd = 186;
    private const int TagCrossTabCellStart = 161;    // wraps a nested tag-159 with the cell's field reference
    private const int TagCrossTabCellEnd = 162;
    private const int TagPictureObjectStart = 175;   // static picture; image bytes live in the "Embedding N" OLE storage
    private const int TagPictureObjectEnd = 176;
    private const int TagChartObjectStart = 180;     // chart/graph; nested 179→174→158 gives bounds/name
    private const int TagChartObjectEnd = 181;
    private const int TagChartTypeRecord = 284;      // byte[2]: data source (0 detail, 1 group, 2 cross-tab), not the chart style; byte[4]: ordinal
    private const int TagChartSeriesFieldRecord = 287; // fully-qualified "<Function> of Table.Column" MUTF-8 string
    private const int TagChartDefinitionRecord = 289;  // strings in order: title, bare category field, bare "<Function> of Column" (fallback)
    private const int TagChartDetailFieldDef = 127;    // "on change of group" charts: tag-127 -> tag-126 holds the raw (unaggregated) series field reference
    private const int TagBlobFieldObjectStart = 177; // database blob field rendered as image (barcodes, photos)
    private const int TagBlobFieldObjectEnd = 178;
    private const int TagOleObjectRef = 189;         // Int32 BE at [0] = index N of the "Embedding N" storage
    /// <summary>
    /// Paragraph start within a TextObject. Always 23 bytes, and data[12] is the
    /// paragraph's horizontal alignment using the same case() codes as the object-level
    /// record: 1=left, 2=center, 3=right, 4=justify.
    ///
    /// This is where a text object's alignment actually lives. The object-level record
    /// reads 0 - unset - for four fifths of the text objects in the corpus, and where
    /// the two are both set and disagree the real engine follows the paragraph.
    /// </summary>
    private const int TagTextParagraph = 192;
    private const int TagTextStaticSection = 194;   // static text run within a TextObject
    private const int TagTextFieldSection  = 196;   // field/special-field embed within a TextObject
    private const int TagTextFieldSectionEnd = 197;
    private const int TagFontColourProps   = 257;   // wrapper record whose tag-256 child holds ARGB foreground color
    private const int TagFontColour        = 256;   // 4-byte ARGB child: byte[0]=A, [1]=R, [2]=G, [3]=B
    private const int TagGroupCondition    = 229;   // group condition field: MUTF-8 "Table.FieldName" at offset 0
    private const int TagSortField         = 41;    // a sort: MUTF-8 field name, then kind, 0, ?, direction (see ExtractSortFields)
    /// <summary>
    /// Common field format. Exactly one per field object, wrapping a tag-240 child whose
    /// Int32 says whether the object takes the machine's own formats instead of the ones
    /// it stores. See ExtractUsesMachineFormats.
    /// </summary>
    private const int TagCommonFormat      = 241;
    private const int TagCommonFormatInner = 240;
    /// <summary>
    /// Date format. Exactly one per field object, wrapping a tag-242 child holding the
    /// date order, the per-component formats and the separators. See ExtractDateFormat.
    /// </summary>
    private const int TagDateFormat        = 243;
    private const int TagDateFormatInner   = 242;
    /// <summary>
    /// Time format, wrapping a tag-246 child: the hour base, where AM/PM goes, the hour,
    /// minute and second formats, then the AM, PM and two separator strings. See
    /// BuildTimeFormat.
    /// </summary>
    private const int TagTimeFormat        = 247;
    private const int TagTimeFormatInner   = 246;
    /// <summary>
    /// How a date and time print together, wrapping a tag-244 child: the order (0 date then
    /// time, 1 time then date, 2 the date alone, 3 the time alone), then the separator.
    /// </summary>
    private const int TagDateTimeFormat    = 245;
    private const int TagDateTimeFormatInner = 244;
    private const int TagNumericFormat     = 249;
    private const int TagNumericFormatInner = 248;
    /// <summary>
    /// String format, wrapping a tag-250 child whose data[13..14] is the maximum number of
    /// lines a growing field takes, big-endian, 0 for no limit. See ExtractMaxLines.
    /// </summary>
    private const int TagStringFormat      = 251;
    private const int TagStringFormatInner = 250;
    private const int TagObjectProps       = 253;   // ReportObjectProperties wrapper; tag-252 child holds alignment
    private const int TagObjectPropsInner  = 252;   // data[0..1]=lockSection(f()), data[2]=alignment(case())

    public static ParseResult Parse(string filePath)
    {
        try
        {
            using var reader = OleReader.Open(filePath);
            return Parse(reader);
        }
        catch (Exception ex)
        {
            return ParseResult.Failed($"Failed to parse '{filePath}': {ex.Message}");
        }
    }

    public static ParseResult Parse(Stream stream)
    {
        try
        {
            using var reader = OleReader.Open(stream);
            return Parse(reader);
        }
        catch (Exception ex)
        {
            return ParseResult.Failed($"Failed to parse stream: {ex.Message}");
        }
    }

    private static ParseResult Parse(OleReader ole)
    {
        var warnings = new List<string>();
        var errors = new List<string>();

        string reportTitle = string.Empty, reportAuthor = string.Empty, reportComments = string.Empty;
        if (ole.HasStream("\x05SummaryInformation"))
            (reportTitle, reportAuthor, reportComments) = SummaryInfoParser.Parse(ole.ReadStream("\x05SummaryInformation"));

        if (ole.HasStream("ReportInfo"))
            _ = new ReportInfoParser().Parse(ole.ReadStream("ReportInfo"));

        QeSessionRecord? qeSession = null;
        if (ole.HasStream("QESession"))
        {
            qeSession = new QeSessionParser().Parse(ole.ReadStream("QESession"));
            if (!qeSession.IsValid)
                warnings.Add("QESession stream missing or unrecognized QENG header.");
            else if (qeSession.IsEncrypted && !qeSession.DecryptionSucceeded)
                warnings.Add("QESession stream could not be decrypted.");
        }

        if (!ole.HasStream("Contents"))
            return ParseResult.Failed("No Contents stream found — not a valid Crystal Reports file.");

        byte[] contents = ole.ReadStream("Contents");
        byte[] inflated = ContentDecryptor.Decrypt(contents);

        List<TslvRecord> records = TslvReader.ReadAll(inflated);

        var report = BuildReport(records, warnings);
        if (qeSession?.DependencyGraph is { } graph)
            ApplyDependencyGraph(report, graph, warnings);
        ResolveEmbeddedImages(ole, report, warnings);
        ChartTemplateReader.Apply(ole, "", report.Sections.SelectMany(s => s.Objects).OfType<Model.Objects.ChartObject>(), warnings);
        ResolveSubreports(ole, report, warnings);
        if (!string.IsNullOrEmpty(reportTitle)) report.ReportTitle = reportTitle;
        if (!string.IsNullOrEmpty(reportAuthor)) report.Author = reportAuthor;
        if (!string.IsNullOrEmpty(reportComments)) report.ReportComments = reportComments;

        return new ParseResult
        {
            Success = true,
            Report = report.ToModel(),
            Warnings = warnings,
            Errors = errors,
            RawChunks = records,
            SavedRowCount = SavedRecordsIndex.ReadRowCount(ole),
            QeSession = qeSession
        };
    }

    /// <summary>
    /// Puts what the QESession dependency graph knows onto the report: the data source with
    /// its tables and their columns, the links between the tables, and the table each
    /// database field belongs to where the Contents stream left it unqualified.
    /// </summary>
    private static void ApplyDependencyGraph(ReportBuilder report, QeDependencyGraph graph, List<string> warnings)
    {
        if (graph.Tables.Count == 0) return;

        var tables = graph.Tables.Select(t => new TableDefinition
        {
            Name = t.Name,
            Alias = t.Alias,
            Columns = t.Fields.Select(f => new ColumnDefinition
            {
                Name = f.Name,
                DataType = MapQeValueType(f.ValueType)
            }).ToList()
        }).ToList();

        report.DataSources.Add(new DataSource
        {
            Name = "DataSource1",
            Kind = DataSourceKindFromDriver(graph.DriverName),
            DatabaseName = graph.DatabaseName,
            Tables = tables
        });

        // Links refer to fields by id; resolve each to its table's alias and the field's name.
        var fieldsById = new Dictionary<int, (string Table, string Column)>();
        foreach (var t in graph.Tables)
            foreach (var f in t.Fields)
                fieldsById[f.Id] = (t.Alias, f.Name);

        foreach (var link in graph.Links)
        {
            if (!fieldsById.TryGetValue(link.SourceFieldId, out var source)
                || !fieldsById.TryGetValue(link.TargetFieldId, out var target))
            {
                warnings.Add($"QESession: link {link.Id} refers to a field the graph does not list; skipped.");
                continue;
            }
            report.TableLinks.Add(new TableLink
            {
                SourceTable = source.Table,
                SourceColumn = source.Column,
                TargetTable = target.Table,
                TargetColumn = target.Column,
                JoinType = link.JoinTypeCode switch
                {
                    1 => TableJoinType.Inner,
                    2 => TableJoinType.LeftOuter,
                    3 => TableJoinType.RightOuter,
                    4 => TableJoinType.FullOuter,
                    _ => TableJoinType.Inner
                },
                Operator = link.OperatorCode switch
                {
                    4 => LinkOperator.Equal,
                    _ => LinkOperator.Unknown
                }
            });
            if (link.JoinTypeCode is < 1 or > 4 || link.OperatorCode != 4)
                warnings.Add($"QESession: link {source.Table}.{source.Column} to {target.Table}.{target.Column} has join code {link.JoinTypeCode} and operator code {link.OperatorCode}; read as an inner equal join.");
        }

        // A database field the Contents stream names by column only takes its table from
        // the graph when exactly one table has that column. Two tables sharing it is left
        // as it was: the field objects and formulas that name the table already set it.
        // The field dictionary lists a column once for each table it is read from, so where
        // the other fields of that name have their tables, this one has the table left over:
        // one table's code placed on the page, say, and another's the report groups on.
        var dbFields = report.Fields.OfType<DatabaseField>().ToList();
        foreach (var field in dbFields)
        {
            if (!string.IsNullOrEmpty(field.TableName)) continue;
            var owners = graph.Tables
                .Where(t => t.Fields.Any(f => string.Equals(f.Name, field.ColumnName, StringComparison.OrdinalIgnoreCase)))
                .Select(t => t.Alias)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (owners.Count > 1)
                owners.RemoveAll(o => dbFields.Any(f => f != field
                    && string.Equals(f.ColumnName, field.ColumnName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.TableName, o, StringComparison.OrdinalIgnoreCase)));
            if (owners.Count == 1)
                field.TableName = owners[0];
        }

        // A group names its column's table. Where two tables have the column and nothing else
        // named the field's, the field is the one the group reads.
        foreach (var g in report.Groups)
            if (g.TableName.Length > 0
                && graph.Tables.Any(t => string.Equals(t.Alias, g.TableName, StringComparison.OrdinalIgnoreCase)
                    && t.Fields.Any(f => string.Equals(f.Name, g.FieldName, StringComparison.OrdinalIgnoreCase))))
                ClaimTable(dbFields, g.TableName, g.FieldName);

        // A group on one table's column whose name the field dictionary lists only for another
        // table (a report that prints the customer table's code and groups on the invoice
        // table's) is given a field of its own, so that it is not read as the other's.
        foreach (var g in report.Groups)
        {
            if (g.TableName.Length == 0
                || !dbFields.Any(f => f.TableName.Length > 0 && string.Equals(f.ColumnName, g.FieldName, StringComparison.OrdinalIgnoreCase))
                || dbFields.Any(f => string.Equals(f.ColumnName, g.FieldName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.TableName, g.TableName, StringComparison.OrdinalIgnoreCase)))
                continue;
            var column = tables.FirstOrDefault(t => string.Equals(t.Alias, g.TableName, StringComparison.OrdinalIgnoreCase))
                ?.Columns.FirstOrDefault(c => string.Equals(c.Name, g.FieldName, StringComparison.OrdinalIgnoreCase));
            if (column is null) continue;
            var grouped = new DatabaseField
            {
                Name = column.Name,
                ColumnName = column.Name,
                TableName = g.TableName,
                DataType = column.DataType,
            };
            report.Fields.Add(grouped);
            dbFields.Add(grouped);
        }

        // A formula too (see ColumnsFormulasNameInAnotherTable), and everything else that names a
        // table's column: a section's or an object's formula, a text object, a placed field, a
        // chart, a running total and a sort.
        var objects = report.Sections.SelectMany(s => s.Objects).ToList();
        var formulaTexts = report.Fields.OfType<FormulaField>().Select(f => f.FormulaText)
            .Append(report.RecordSelectionFormula ?? "").Append(report.GroupSelectionFormula ?? "")
            .Concat(TableNamingTexts(report.FormulaTexts.Values, objects).OfType<string>())
            .Concat(objects.OfType<Model.Objects.FieldObject>().Select(o => (o.TableName, o.FieldName))
                .Concat(objects.OfType<Model.Objects.ChartObject>().SelectMany(c => c.CategoryTables.Zip(c.CategoryFields)
                    .Append((c.SeriesTable, c.SeriesField))))
                .Concat(report.Fields.OfType<RunningTotalField>().Select(r => (r.SummarizedTableName, r.SummarizedFieldName)))
                .Concat(report.SortFields.Select(s => (s.TableName, s.FieldName)))
                .Where(c => c.Item1.Length > 0).Select(c => $"{{{c.Item1}.{c.Item2}}}"));
        foreach (var named in ColumnsFormulasNameInAnotherTable(dbFields, formulaTexts, tables))
            report.Fields.Add(named);
    }

    /// <summary>
    /// A formula that names a table's column reads that table's. Where the field dictionary
    /// lists the column's name only for another table - a town's province printed in a
    /// letterhead, say, and a customer's in the address a formula builds - the formula read
    /// the other table's column. Each such column gets a field of its own for the table the
    /// formula names, typed as the table types it. A name whose field has no table yet is
    /// left to take the formula's.
    /// </summary>
    internal static List<DatabaseField> ColumnsFormulasNameInAnotherTable(
        IReadOnlyCollection<DatabaseField> dbFields, IEnumerable<string> formulaTexts, IReadOnlyCollection<TableDefinition> tables)
    {
        var added = new List<DatabaseField>();
        foreach (var text in formulaTexts)
        {
            if (string.IsNullOrEmpty(text)) continue;
            foreach (Match m in BracedTableColumn.Matches(text))
            {
                string table = m.Groups[1].Value.Trim(), name = m.Groups[2].Value.Trim();
                var sameName = dbFields.Concat(added)
                    .Where(f => string.Equals(f.ColumnName, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (sameName.Count == 0
                    || sameName.Any(f => f.TableName.Length == 0 || string.Equals(f.TableName, table, StringComparison.OrdinalIgnoreCase)))
                    continue;
                // The other field's table must be one the report reads, with that column: a
                // field can keep the name of a table the report was moved off, and the formula's
                // column is then that field's own.
                if (!sameName.Any(f => tables.Any(t => string.Equals(t.Alias, f.TableName, StringComparison.OrdinalIgnoreCase)
                        && t.Columns.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))))
                    continue;
                var column = tables.FirstOrDefault(t => string.Equals(t.Alias, table, StringComparison.OrdinalIgnoreCase))
                    ?.Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                if (column is null) continue;
                added.Add(new DatabaseField
                {
                    Name = column.Name,
                    ColumnName = column.Name,
                    TableName = table,
                    DataType = column.DataType,
                });
            }
        }
        return added;
    }

    // The QESession graph types its fields with the QueryEngine's own numbering, the one the
    // Crystal runtime's object model reports (Int8s=0 ... Int32s=4, Number=6, Currency=7,
    // Boolean=8, Date=9, Time=10, String=11, memos 12-13, Blob=14, DateTime=15), which is
    // not the field dictionary's numbering MapCrValueType reads.
    private static string MapQeValueType(int code) => code switch
    {
        0 or 1 or 2 or 3 => "Int16",
        4 or 5 => "Int32",
        6 => "Float64",
        7 => "Currency",
        8 => "Boolean",
        9 or 10 or 15 => "DateTime",
        _ => "String"
    };

    // A formula's result type, in the runtime's value-type numbering, which is the QueryEngine's:
    // 6 Number, 7 Currency, 8 Boolean, 9 Date, 10 Time, 11 String, 15 DateTime, 255 unknown.
    // Checked against FormulaFieldDefinition.ValueType for the 3,252 main-report formulas in
    // the public and third-party corpora: 3,241 agree exactly, and the other 11 are ones the
    // runtime itself reports as unknown.
    private static string? MapFormulaValueType(int code) => code switch
    {
        6 => "Float64",
        7 => "Currency",
        8 => "Boolean",
        9 or 10 or 15 => "DateTime",
        11 or 12 or 13 => "String",
        _ => null
    };

    private static DataSourceKind DataSourceKindFromDriver(string? driver)
    {
        if (string.IsNullOrEmpty(driver)) return DataSourceKind.Unknown;
        string d = driver.ToLowerInvariant();
        if (d.Contains("odbc")) return DataSourceKind.Odbc;
        if (d.Contains("adoplus") || d.Contains("dataset")) return DataSourceKind.Dataset;
        if (d.Contains("ado") || d.Contains("oledb")) return DataSourceKind.OleDb;
        return DataSourceKind.Native;
    }

    // The report a Contents stream's records describe, on its own (no QESession, pictures or
    // subreports), for tests that build the records.
    internal static ReportDefinition FromRecords(List<TslvRecord> records) => BuildReport(records, []).ToModel();

    private static ReportBuilder BuildReport(List<TslvRecord> records, List<string> warnings)
    {
        var report = new ReportBuilder();

        ExtractPageSetup(records, report);
        report.DetailColumns = ReadDetailColumns(records.FirstOrDefault(r => r.Tag == TagDetailColumns));
        ExtractNullOptions(records, report);
        ExtractFontStandIns(records, report);
        report.SuppressIfNoRecords = ReadSuppressIfNoRecords(records.FirstOrDefault(r => r.Tag == TagPageMargins));
        ExtractFields(records, report);
        ExtractSqlExpressions(records, report);
        ExpandCustomFunctionCalls(records, report);
        BackfillTableNamesFromFormulas(report);
        ExtractGroups(records, report);
        ExtractSortFields(records, report);
        ExtractPercentageBases(records, report);

        int i = 0;
        while (i < records.Count)
        {
            var rec = records[i];

            switch (rec.Tag)
            {
                // AreaPair containers — scan forward to collect contained areas
                case TagReportAreaStart:
                case TagPageAreaStart:
                case TagDetailAreaStart:
                case TagGroupAreaStart:
                    i = ParseAreaPair(records, i, report, warnings);
                    continue;

                default:
                    break;
            }
            i++;
        }
        BackfillTableNamesFromSectionFormulas(report.Fields.OfType<DatabaseField>().ToList(),
            TableNamingTexts(report.FormulaTexts.Values, report.Sections.SelectMany(s => s.Objects)));

        return report;
    }

    // Record 108 is the Details' "Format with Multiple Columns" layout: two strings, each a
    // big-endian Int32 length and that many bytes of NUL-terminated text (the label stock's
    // category and name, empty but for the NUL when it was not made from a stock), then
    // big-endian Int32s for the detail width and height and the horizontal and vertical gaps
    // between details, in twips, and a byte that is 1 for Down then Across and 0 for Across
    // then Down. A report printed one detail to the page's width stores a width of 0. The
    // label sheets in the corpus agree with their stock: 3 across at 2.625in plus 0.125in, 2
    // across at 4in plus 0.1875in, each the height of its label.
    internal static DetailColumns? ReadDetailColumns(TslvRecord? layout)
    {
        if (layout is null) return null;
        int at = 0;
        for (int s = 0; s < 2; s++)
        {
            if (at + 4 > layout.Data.Length) return null;
            int length = layout.ReadInt32BE(at);
            if (length < 0 || at + 4 + length > layout.Data.Length) return null;
            at += 4 + length;
        }
        if (at + 17 > layout.Data.Length) return null;
        int width = layout.ReadInt32BE(at), height = layout.ReadInt32BE(at + 4);
        int horizontalGap = layout.ReadInt32BE(at + 8), verticalGap = layout.ReadInt32BE(at + 12);
        if (width <= 0 || height < 0 || horizontalGap < 0 || verticalGap < 0) return null;
        return new DetailColumns
        {
            WidthTwips = width,
            HeightTwips = height,
            HorizontalGapTwips = horizontalGap,
            VerticalGapTwips = verticalGap,
            DownThenAcross = layout.Data[at + 16] != 0
        };
    }

    // The report options record (352) holds the two null options as flag bytes: "Convert
    // Database NULL Values to Default" at byte 4 and "Convert Other NULL Values to Default" at
    // byte 28, the values the Crystal runtime reports for the file. A file without the record
    // keeps both on, the way a null was taken before.
    private static void ExtractNullOptions(List<TslvRecord> records, ReportBuilder report)
    {
        var options = records.FirstOrDefault(r => r.Tag == TagReportOptions);
        report.CaseInsensitiveStrings = ReadCaseInsensitiveStrings(options);
        if (options is null || options.Data.Length < 30)
            return;
        report.ConvertDatabaseNulls = options.Data[4] != 0;
        report.ConvertOtherNulls = options.Data[28] != 0;
    }

    // Byte 12 of the report options record (352) is set where the report's "Database Server is
    // Case-Insensitive" option is off, as the Crystal runtime reports it for every file in the
    // corpora. Clear, Crystal compares strings without regard to case. A file without the
    // record compares that way, as a new report does. A subreport carries its own record and
    // follows it, not the option of the report it sits in.
    internal static bool ReadCaseInsensitiveStrings(TslvRecord? options)
        => options is null || options.Data.Length <= 12 || options.Data[12] == 0;

    // Byte 46 of record 102 (the margins' record) is "Suppress Printing If No Records". Given
    // no records, the Crystal runtime prints nothing at all for a report that sets it, where
    // one that does not prints its headers: given no rows, two that set it export an empty
    // document. Few reports set it, about one in 230 main reports and subreports.
    internal static bool ReadSuppressIfNoRecords(TslvRecord? record)
        => record is not null && record.Data.Length > 46 && record.Data[46] != 0;

    // Page size was hardcoded to US Letter portrait before this record was identified,
    // which put every landscape report - 17 of the 88 sample files, and about one in five
    // of the larger set - on a page of the wrong shape, and every A4 or Legal report on one
    // of the wrong size. Object positions are relative to the page body, so getting the
    // body wrong misplaces everything inside it.
    //
    // Record 398 holds the page the report was last laid out on, and byte 41 says whether
    // that page is the template's own. Set, Crystal prints on exactly that page. Clear, the
    // report follows a printer: Crystal prints on the paper the template's printer
    // settings name (record 7), or on the printer's default paper when they name none, and
    // 398 then only says what the designer's printer had. So 398 is taken as it stands
    // when the flag is set, and record 7's paper, where there is one, replaces it when the
    // flag is clear; record 7's orientation turns the page either way. A report following
    // a printer's default paper keeps 398's size, the best guess there is without that
    // printer, and is marked as the printer's so a caller that knows its printer can say
    // so. Margins keep their default; not every file carries the record either, and those
    // keep the default page as well.
    private static void ExtractPageSetup(List<TslvRecord> records, ReportBuilder report)
    {
        report.PrinterName = ReadPrinterName(records.FirstOrDefault(r => r.Tag == TagPrinter))
            ?? (records.Any(r => r.Tag == TagNoPrinter || r.Tag == TagPrinter) ? null : "");
        var printerSettings = records.FirstOrDefault(r => r.Tag == TagPrinterSettings);
        report.PrinterResolution = ReadPrinterResolution(printerSettings);
        if (ResolveMargins(records.FirstOrDefault(r => r.Tag == TagPageMargins),
                records.Any(r => r.Tag == TagNoPrinter)) is var (left, right, top, bottom))
        {
            report.Page.LeftMarginTwips = left;
            report.Page.RightMarginTwips = right;
            report.Page.TopMarginTwips = top;
            report.Page.BottomMarginTwips = bottom;
        }

        if (ResolvePage(records.FirstOrDefault(r => r.Tag == TagPageSetup), printerSettings,
                records.Any(r => r.Tag == TagNoPrinter))
            is not var (width, height, paperFromPrinter))
            return;

        report.Page.PaperFromPrinter = paperFromPrinter;
        report.Page.WidthTwips = width;
        report.Page.HeightTwips = height;
        report.Page.Orientation = width > height
            ? PageOrientation.Landscape
            : PageOrientation.Portrait;
    }

    // The report's margins, left, right, top and bottom in twips, from record 102; null keeps
    // the default. A report that sets its own margins stores them there, and the runtime
    // reports exactly those for all 60 such reports in the public and third-party corpora. One
    // left on the default margins stores 0x80000000 in all four, and the runtime then takes
    // the default margins of what the report prints to. A template set for No Printer
    // (record 5) prints to the screen driver, whose margins are 360 twips (a quarter inch),
    // and Crystal keeps them when the references set their printer on it. Every other one
    // is formatted for a printer and takes that printer's: 240 (a sixth of an inch) for the
    // printer the references are formatted against, and for the default printer the
    // runtime falls back to when the template names one it cannot find. The runtime
    // reports exactly this for 970 of 985 such reports left on its default printer; the
    // other 15 name a printer the machine has, and take that printer's quarter inch, where
    // their references, formatted against the reference printer, take the sixth. Taking
    // 240 everywhere put
    // typography__font_styles (720) 24pt up and left of Crystal's page, ServiceContract
    // (left 1008) 38.4pt left, and the parking reports (360) 6pt; reading the default from
    // the printer settings' orientation, as before, put 186 of them 6pt right and down of
    // Crystal's page, or left and up of it.
    internal static (int Left, int Right, int Top, int Bottom)? ResolveMargins(TslvRecord? margins, bool noPrinter)
    {
        if (margins is null || margins.Data.Length < 19) return null;

        int left = margins.ReadInt32BE(3), right = margins.ReadInt32BE(7);
        int top = margins.ReadInt32BE(11), bottom = margins.ReadInt32BE(15);
        if (left != int.MinValue || right != int.MinValue || top != int.MinValue || bottom != int.MinValue)
        {
            // A plausibility check rather than a range: negative or page-sized margins are
            // nothing a report sets.
            int[] all = [left, right, top, bottom];
            return all.All(m => m >= 0 && m < 14400) ? (left, right, top, bottom) : null;
        }

        int byDefault = noPrinter ? 360 : 240;
        return (byDefault, byDefault, byDefault, byDefault);
    }

    // The page Crystal prints on, in twips, from record 398 and the printer settings, and
    // whether it is the printer's default paper rather than one the template names; null
    // keeps the default page.
    //
    // A file with no 398 follows its printer: an older template carries record 7 alone, and
    // a ledger whose record 7 asked for landscape Letter printed portrait without this. One
    // with neither record stores no page at all and prints on its printer's paper; the
    // default page stands in for it.
    //
    // A template set for No Printer is formatted for the screen, not a printer, so no
    // printer's paper replaces its page: Crystal prints all nine in the larger set whose
    // page follows a printer on the page they store, against a printer that holds A4.
    internal static (int WidthTwips, int HeightTwips, bool PaperFromPrinter)? ResolvePage(TslvRecord? pageSetup, TslvRecord? printerSettings,
        bool noPrinter = false)
    {
        bool hasPage = pageSetup is not null && pageSetup.Data.Length >= 8;
        if (!hasPage && ReadPrinterPaper(printerSettings) is (null, null)) return (12240, 15840, !noPrinter);

        int width = hasPage ? pageSetup!.ReadInt32BE(0) : 12240;
        int height = hasPage ? pageSetup!.ReadInt32BE(4) : 15840;

        // A plausibility floor rather than a range: label stock as small as one inch
        // square is in the corpus, so only nonsense is rejected.
        if (width < 720 || height < 720) return null;

        bool followsPrinter = !hasPage || (pageSetup!.Data.Length > 41 && pageSetup.Data[41] == 0);
        if (!followsPrinter) return (width, height, false);

        var (paper, landscape) = ReadPrinterPaper(printerSettings);
        // Crystal lays a report out on the sheet in the printer's dots, and A4 is 7,014 of them
        // long at 600 an inch, 4 twips short of its 297mm. The page's fraction of a point sets
        // where everything on it prints, so the whole page was a fifth of a point too high.
        // With No Printer it is the paper's own length.
        if (paper == A4Paper && !noPrinter) paper = (11906, PrinterA4LengthTwips);
        // A paper with an orientation prints as the paper is stored for portrait and turned
        // for landscape. Most papers are taller than wide, but Ledger is 17 inches across in
        // portrait, and Crystal prints a portrait Ledger report 17 by 11.
        if (paper is var (paperWidth, paperHeight) && landscape is bool turned)
            return turned ? (paperHeight, paperWidth, false) : (paperWidth, paperHeight, false);
        var (sheetWidth, sheetHeight) = paper ?? (width, height);
        bool wide = landscape ?? width > height;
        (width, height) = wide
            ? (Math.Max(sheetWidth, sheetHeight), Math.Min(sheetWidth, sheetHeight))
            : (Math.Min(sheetWidth, sheetHeight), Math.Max(sheetWidth, sheetHeight));
        return (width, height, paper is null && !noPrinter);
    }

    // The paper a template's printer settings name, in twips, and the orientation they
    // give, each null when they give none. The mask's low bits are orientation (1
    // portrait, 2 landscape), a paper code in the Windows DMPAPER numbering, and a paper
    // length and width in tenths of a millimetre; an explicit length and width win over
    // the code, which is how a custom size is stored. An orientation applies with or
    // without a paper: Crystal turns the printer's own paper to it.
    internal static ((int WidthTwips, int HeightTwips)? Paper, bool? Landscape) ReadPrinterPaper(TslvRecord? settings)
    {
        if (settings is null || settings.Data.Length < 4) return (null, null);

        int mask = settings.ReadInt16BE(2);
        int at = 4;
        int? Next(int bit)
        {
            if ((mask & bit) == 0) return null;
            int value = settings.ReadInt16BE(at);
            at += 2;
            return value;
        }

        int? orientation = Next(0x1);
        int? paperCode = Next(0x2);
        int? length = Next(0x4);
        int? width = Next(0x8);

        (int, int)? paper = length > 0 && width > 0
            ? (TenthsOfMmToTwips(Math.Min(width.Value, LargestSheetWidth)), TenthsOfMmToTwips(Math.Min(length.Value, LargestSheetLength)))
            : paperCode is int code ? PaperSizeTwips(code) : null;
        bool? landscape = orientation switch { 1 => false, 2 => true, _ => null };
        return (paper, landscape);
    }

    // The resolution a template's printer settings ask for, in dots an inch: the DEVMODE's
    // print quality, bit 0x400 of the mask. Null where it is not given, or is one of Windows'
    // named qualities (draft to high), which are negative.
    internal static int? ReadPrinterResolution(TslvRecord? settings)
    {
        const int PrintQuality = 0x400;
        if (settings is null || settings.Data.Length < 4) return null;
        int mask = settings.ReadInt16BE(2);
        int at = 4;
        for (int bit = 1; bit < PrintQuality; bit <<= 1)
            if ((mask & bit) != 0) at += 2;
        return (mask & PrintQuality) != 0 && at + 2 <= settings.Data.Length && (short)settings.ReadInt16BE(at) is > 0 and short dpi
            ? dpi : null;
    }

    // The printer a template is set for, from record 3; null when it has none. A template set
    // for "No Printer" carries no record 3, and the runtime then reports the screen driver
    // (DISPLAY) for it. Every template in the corpora that does carry one names a Windows
    // print driver ("winspool"), a printer and a port.
    internal static string? ReadPrinterName(TslvRecord? printer)
    {
        if (printer is null) return null;
        var strings = new List<string>();
        int at = 2;
        while (strings.Count < 3 && at + 4 <= printer.Data.Length)
        {
            int length = printer.ReadInt32BE(at);
            at += 4;
            if (length < 0 || at + length > printer.Data.Length) break;
            strings.Add(System.Text.Encoding.Latin1.GetString(printer.Data, at, length).TrimEnd('\0'));
            at += length;
        }
        if (strings.Count < 2 || strings[0].Equals("DISPLAY", StringComparison.OrdinalIgnoreCase))
            return null;
        return strings[1];
    }

    private static int TenthsOfMmToTwips(int tenths) => (int)Math.Round(tenths * 1440 / 254.0);

    // The largest sheet the printer takes, in tenths of a millimetre: Legal, 8.5 by 14 inches,
    // the most an office printer feeds. A custom size in the printer settings is a request to
    // the printer, which gives no more than it can feed, and Crystal lays the report out on
    // the sheet it gets: a report asking for a 19 by 8.5 inch landscape sheet prints on Legal
    // landscape, 14 by 8.5, and the columns set beyond 14 inches are cut at the page's edge.
    // A named paper is not held to it, nor a page the template keeps as its own (record 398).
    private const int LargestSheetWidth = 2159, LargestSheetLength = 3556;

    private static readonly (int, int) A4Paper = (11906, 16838);
    private const int PrinterA4LengthTwips = 16834;

    // Portrait width and height, in twips, of the paper codes the corpora use.
    private static (int, int)? PaperSizeTwips(int code) => code switch
    {
        1 or 2 => (12240, 15840),      // Letter, Letter Small
        3 => (15840, 24480),           // Tabloid, 11 x 17 in
        4 => (24480, 15840),           // Ledger, 17 x 11 in: Tabloid's sheet, wide in portrait
        5 => (12240, 20160),           // Legal
        8 => (16838, 23811),           // A3
        9 or 10 => (11906, 16838),     // A4, A4 Small
        11 => (8391, 11906),           // A5
        _ => null
    };

    private static void ExtractFields(List<TslvRecord> records, ReportBuilder report)
    {
        foreach (var rec in records)
        {
            if (rec.Tag == TagDbFieldDef)
            {
                var ch114 = rec.ParseChildren().FirstOrDefault(c => c.Tag == 114);
                if (ch114 == null) continue;
                var ch113 = ch114.ParseChildren().FirstOrDefault(c => c.Tag == 113);
                if (ch113 == null) continue;

                string? name = ch113.ReadMutf8String(0, out int consumed);
                if (string.IsNullOrEmpty(name)) continue;

                int typeCode = ch113.ReadInt16LE(consumed);
                report.Fields.Add(new DatabaseField
                {
                    Name = name,
                    ColumnName = name,
                    TableName = string.Empty,
                    DataType = MapCrValueType(typeCode),
                    DateOnly = typeCode == 9,
                    TimeOnly = typeCode == 10,
                    // The field dictionary numbers types as the runtime does, 6 Number and 7
                    // Currency: Price (SRP) is a Currency field to the runtime and stores 7.
                    Currency = typeCode == 7,
                });
            }
            else if (rec.Tag == TagFormulaFieldDef)
            {
                // Every record takes a place, read or not: the ordinal is a position.
                report.FormulasByOrdinal.Add(null);
                var ch118 = rec.ParseChildren().FirstOrDefault(c => c.Tag == 118);
                if (ch118 == null) continue;

                var ch113 = ch118.ParseChildren().FirstOrDefault(c => c.Tag == 113);
                if (ch113 == null) continue;

                string? displayName = ch113.ReadMutf8String(0, out int nameConsumed);
                if (string.IsNullOrEmpty(displayName)) continue;
                // The formula's result type follows its name as an Int16 LE, in the runtime's own
                // value-type numbering (FormulaFieldDefinition.ValueType).
                int resultCode = ch113.ReadInt16LE(nameConsumed);
                string? resultType = MapFormulaValueType(resultCode);

                // tag-113 block occupies (header=8 + data) bytes within ch118.Data
                int blockEnd = 8 + ch113.Data.Length;

                // Layout after the block is a 2-byte big-endian count of the fields this
                // formula depends on, that many length-prefixed dependency strings, and
                // then the formula text itself. The count is genuinely 0 for a formula
                // that references nothing else — "whileprintingrecords; ..." counters,
                // pure literal labels, and the SAP "switch({@X_Language} = 'DK', ...)"
                // localization formulas whose only reference is to another *formula*.
                // This used to assume exactly one dependency string plus a fixed 3-byte
                // gap, so in the zero-dependency case it read the formula body itself as
                // the dependency, found nothing after it, and dropped the formula
                // entirely (45 of 76 formulas in boyum__ProductionOrder.rpt, including
                // every Title_* label; anything referencing them then failed to resolve).
                // The 3-byte gap only follows a non-empty dependency list.
                int off = blockEnd;
                int depCount = ch118.ReadInt16BE(off);
                off += 2;
                for (int i = 0; i < depCount; i++)
                {
                    _ = ch118.ReadMutf8String(off, out int depConsumed);
                    if (depConsumed <= 0) break;
                    off += depConsumed + 3;   // 3 filler bytes follow each dependency entry
                }

                // A formula's saved body can genuinely be empty in the raw file (confirmed
                // via a byte-level TSLV dump of RLInvoices.rpt's "Summary" formula: its
                // name block decodes correctly, and the bytes immediately after -- depCount
                // then a formula-text length prefix of exactly 1, "empty", then pure zero
                // padding to the end of the record -- leave no room for any other content;
                // this is a real, valid empty-formula record, not a misaligned read). Real
                // reports genuinely reference such formulas elsewhere ({@Summary} in a
                // table's Hidden condition here), so it still needs to exist as a declared
                // field the RDL can resolve -- unconditionally skipping it here left every
                // reference to it failing with "Field not found" instead of resolving to a
                // safe default. FormulaTranspiler.ToRdlExpression already treats an empty
                // body as "=\"\"" (see its own guard), so declaring the field with empty
                // text is safe all the way through the pipeline, not just at this layer.
                string formulaText = ch118.ReadMutf8String(off, out int textConsumed) ?? "";
                // Twenty bytes of options follow the text; the eighteenth is the formula's
                // "Default Values For Nulls" (1) or "Exceptions For Nulls" (0).
                int nullTreatment = off + textConsumed + 17;
                bool defaultValuesForNulls = textConsumed > 0 && nullTreatment < ch118.Data.Length
                    && ch118.Data[nullTreatment] == 1;

                // Every formula (including internal ones skipped below) is recorded by
                // name so section formula hooks (e.g. suppress) can resolve their text.
                report.FormulaTexts[displayName] = formulaText;
                report.FormulasByOrdinal[^1] = (displayName, formulaText);

                // Route system formulas to the dedicated model properties
                if (displayName == "Record Selection")
                {
                    report.RecordSelectionFormula = formulaText;
                    continue;
                }
                if (displayName == "Group Selection")
                {
                    report.GroupSelectionFormula = formulaText;
                    continue;
                }

                // Skip internal/invisible formula fields (section visibility, sort keys, etc.)
                // These are identifiable by Crystal's internal naming pattern. A group's name
                // formula is kept (see IsGroupNameFormula).
                if (displayName.Contains("_Visibility")
                    || displayName.StartsWith("Group #") && !IsGroupNameFormula(displayName, formulaText)
                    || ObjectFormatHookNames.Contains(displayName))
                    continue;

                report.Fields.Add(new FormulaField
                {
                    Name = displayName,
                    FormulaText = formulaText,
                    Syntax = FormulaSyntax.Crystal,
                    ResultType = resultType,
                    DateOnly = resultCode == 9,
                    TimeOnly = resultCode == 10,
                    DefaultValuesForNulls = defaultValuesForNulls
                });
            }
            else if (rec.Tag == TagParamFieldDef)
            {
                // tag-122 → tag-113 (name + type), rest of raw data contains prompt + pick-list strings
                var ch113 = rec.ParseChildren().FirstOrDefault(c => c.Tag == 113);
                if (ch113 == null) continue;
                string? name = ch113.ReadMutf8String(0, out int nc);
                if (string.IsNullOrEmpty(name)) continue;
                int typeCode = ch113.ReadInt16LE(nc);
                var (prompt, pickList) = ExtractParamPickList(rec.Data, name);
                // Real .rpt files can carry two ParamFieldDef records for the same
                // parameter name in one report's own Contents stream, with genuinely
                // different underlying bytes (confirmed via instrumentation on
                // CLRARAllocation.rpt: two distinct byte blobs per name, and for
                // @FromDate/@ToDate even a different type code, 9=DateTime vs an
                // unmapped 15 that falls back to String) -- a stale leftover
                // definition Crystal's binary format doesn't remove when a report is
                // edited and resaved, not a parsing loop revisiting the same record.
                // Unconditionally adding both crashes the RDL engine downstream with
                // "Item has already been added" the first time the name is looked up.
                // Keep the first occurrence: it is the one seen for every duplicated
                // name here, and the second copy's only observed difference (the
                // unmapped type 15) is less trustworthy than a clean, known mapping,
                // not more.
                if (!report.Fields.OfType<ParameterField>()
                        .Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    report.Fields.Add(new ParameterField
                    {
                        Name = name,
                        DataType = MapParamValueType(typeCode),
                        DateOnly = typeCode == 9,
                        TimeOnly = typeCode == 10,
                        Currency = typeCode == 7,
                        PromptText = prompt,
                        PickListValues = pickList
                    });
                }
            }
            else if (rec.Tag == TagRunningTotalFieldDef)
            {
                // tag-128 → tag-126 (SummaryFieldDefinitionBase) → tag-113 (FieldDefinition: name + type)
                // After the tag-113 block in ch126.Data: the operation as an Int16 LE and its N
                // as an Int16 BE (see MapAggregateFunction), then MUTF-8 "Table.ColumnName" (the
                // summarized field). Checked against the operation the Crystal runtime gives the
                // running totals of the corpora.
                var ch126 = rec.ParseChildren().FirstOrDefault(c => c.Tag == 126);
                if (ch126 == null) continue;
                var ch113 = ch126.ParseChildren().FirstOrDefault(c => c.Tag == 113);
                if (ch113 == null) continue;
                string? name = ch113.ReadMutf8String(0, out int consumed);
                if (string.IsNullOrEmpty(name)) continue;
                int typeCode = ch113.ReadInt16LE(consumed);

                int afterTag113 = ch113.StreamOffset + 8 + ch113.Data.Length;
                string summarizedField = string.Empty, summarizedTable = string.Empty;
                AggregateFunction function = AggregateFunction.Sum;
                if (afterTag113 + 4 < ch126.Data.Length)
                {
                    function = MapAggregateFunction(ch126.ReadInt16LE(afterTag113), ch126.ReadInt16BE(afterTag113 + 2));
                    string? summarizedFull = ch126.ReadMutf8String(afterTag113 + 4, out _);
                    if (!string.IsNullOrEmpty(summarizedFull))
                    {
                        summarizedField = FieldNaming.WithoutTable(summarizedFull);
                        summarizedTable = FieldNaming.Table(summarizedFull);
                    }
                }

                // The conditions follow the summary, reset first and then evaluate, each a byte
                // in Crystal's own numbering (0 none, 1 a field changes, 2 a group changes, 3 a
                // formula) and then what it names: a group as a big-endian Int16, numbered from
                // 1 outermost first; a field as its "Table.Column", or a formula as its name and
                // its position among the formula records, each a MUTF-8 string and a flag byte
                // and big-endian Int16 as a section's formula hooks have them. Checked against
                // the conditions the Crystal runtime gives the running totals of the corpora.
                int pos = 8 + ch126.Data.Length;
                var reset = ReadRunningTotalCondition(rec, ref pos);
                var evaluate = ReadRunningTotalCondition(rec, ref pos);

                var runningTotal = new RunningTotalField
                {
                    Name = name,
                    DataType = MapCrValueType(typeCode),
                    SummarizedFieldName = summarizedField,
                    SummarizedTableName = summarizedTable,
                    Function = function,
                    ResetOn = reset.On,
                    ResetGroup = reset.Group,
                    ResetCondition = reset.On == RunningTotalCondition.OnChangeOfField ? reset.Text : null,
                    EvaluateOn = evaluate.On,
                    EvaluateGroup = evaluate.Group,
                    EvaluateCondition = evaluate.On == RunningTotalCondition.OnChangeOfField ? evaluate.Text : null,
                };
                report.Fields.Add(runningTotal);
                // A formula's text is found by its position once every formula record is read.
                if (reset.On == RunningTotalCondition.OnFormula)
                    report.RunningTotalFormulas.Add((runningTotal, true, reset.Ordinal));
                if (evaluate.On == RunningTotalCondition.OnFormula)
                    report.RunningTotalFormulas.Add((runningTotal, false, evaluate.Ordinal));
            }
        }
    }

    // {Table.Column} / bare Table.Column, same two shapes FormulaTranspiler resolves at
    // convert time. Bare identifiers only — Crystal field names with spaces always need
    // the {...} wrapper to parse, so a bare match can't accidentally span into ordinary
    // formula text like "a.b" from unrelated syntax.
    //
    // The table-name group also allows an optional ";N" suffix — Crystal's own naming
    // convention for a stored procedure's Nth result set (e.g. {sp_CLFMInvoice;1.TotalVAT}),
    // extremely common across this corpus. Missing this made the regex fail to match the
    // *entire* braced reference for any such field, so Backfill() below never saw it and
    // never synthesized a DatabaseField for it — confirmed via a real report where a
    // formula named "TotalIncVAT" referenced {sp_CLFMInvoice;1.TotalIncVAT} (a genuinely
    // different, real column happening to share the formula's own name) but the column
    // was never registered, so the reference resolved as a same-name self-reference
    // instead and got degraded to "=\"\"" by the guard further down, breaking every
    // formula built on top of it.
    private static readonly Regex BracedTableColumn =
        new(@"\{([A-Za-z_][A-Za-z0-9_ ]*(?:;\d+)?)\.([A-Za-z_][A-Za-z0-9_ ]*)\}", RegexOptions.Compiled);
    private static readonly Regex BareTableColumn =
        new(@"(?<![{@#?.\w])([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)(?!\w)", RegexOptions.Compiled);
    // {@Formula}, {#Running Total}, {?Parameter} or {%SQL Expression}: a full stop in its name
    // is the name's own, not one between a table and a column (see FieldNaming).
    private static readonly Regex MarkedReference =
        new(@"\{[@#?%][^}]*\}", RegexOptions.Compiled);
    private static readonly Regex BracedParameterRef =
        new(@"\{\?([^}\r\n]+)\}", RegexOptions.Compiled);

    // DatabaseField.TableName is normally backfilled from a placed FieldObject's
    // "Table.Column" reference (see ParseFieldObject) — but a column that's only ever
    // reached *indirectly*, through a formula (e.g. formula "Status" with body
    // "{Header.Status}", with only the formula placed on the report, never the raw
    // column), never goes through that path and TableName stays permanently empty.
    // WriteDataSets needs at least one real table name to build a usable query instead
    // of the unresolved "SELECT * FROM <TableName>" placeholder, so scan formula bodies
    // for the same "Table.Column" shape too.
    // ── Custom functions (tag 335) ──────────────────────────────────────────────
    // A report-embedded custom function lives in a tag-335 record with the same
    // 118>113 name layout as a tag-119 formula. The *source* is stored XOR-obfuscated
    // with key 0x76 (a 0x76 byte therefore decodes to NUL and terminates the text;
    // there is also a separate XOR-0x07 copy of the name, unused here). The source is
    // a complete "Function (StringVar a, NumberVar b, ...) <body>" declaration in
    // ordinary Crystal syntax. Since RDL has no per-report function library, calls are
    // *inlined*: each call site in every formula body is replaced with the function
    // body wrapped in parens, with argument text substituted for parameter names —
    // after which the normal transpiler pipeline handles the result like any other
    // hand-written formula (including degrading variable-using bodies to "").

    private static readonly Regex CustomFnSignature = new(
        @"^\s*Function\s*\((?<params>[^)]*)\)\s*(?<body>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex CustomFnParam = new(
        @"(\w+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static void ExpandCustomFunctionCalls(List<TslvRecord> records, ReportBuilder report)
    {
        var functions = new Dictionary<string, ((string Name, string? Default)[] Params, string Body)>(StringComparer.OrdinalIgnoreCase);
        byte[] needle = "Function".Select(c => (byte)(c ^ 0x76)).ToArray();

        foreach (var rec in records.Where(r => r.Tag == TagCustomFunctionDef))
        {
            var ch118 = rec.ParseChildren().FirstOrDefault(c => c.Tag == 118);
            var ch113 = ch118?.ParseChildren().FirstOrDefault(c => c.Tag == 113);
            string? name = ch113?.ReadMutf8String(0, out _);
            if (string.IsNullOrEmpty(name)) continue;

            var d = rec.Data;
            int start = -1;
            for (int i = 0; i + needle.Length <= d.Length && start < 0; i++)
            {
                bool hit = true;
                for (int k = 0; k < needle.Length; k++)
                    if (d[i + k] != needle[k]) { hit = false; break; }
                if (hit) start = i;
            }
            if (start < 0) continue;

            var sb = new System.Text.StringBuilder();
            for (int i = start; i < d.Length && d[i] != 0x76; i++)
                sb.Append((char)(d[i] ^ 0x76));

            var m = CustomFnSignature.Match(sb.ToString());
            if (!m.Success) continue;
            // A parameter is "[Optional] TypeVar [range] name [:= default]" — the name is
            // the last identifier before any ":=" default expression.
            var paramList = m.Groups["params"].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p =>
                {
                    int def = p.IndexOf(":=", StringComparison.Ordinal);
                    string? defaultText = def >= 0 ? p[(def + 2)..].Trim() : null;
                    string decl = def >= 0 ? p[..def].Trim() : p;
                    return (Name: CustomFnParam.Match(decl).Groups[1].Value, Default: defaultText);
                })
                .Where(p => p.Name.Length > 0)
                .ToArray();
            functions[name] = (paramList, m.Groups["body"].Value.Trim());
        }

        if (functions.Count == 0) return;

        foreach (var formula in report.Fields.OfType<FormulaField>().ToList())
        {
            if (string.IsNullOrEmpty(formula.FormulaText)) continue;
            string text = formula.FormulaText;
            // Nested/repeated calls: keep expanding until stable, with a hard cap so a
            // self-referencing function can't loop forever.
            for (int pass = 0; pass < 10; pass++)
            {
                string next = ExpandOnce(text, functions);
                if (next == text) break;
                text = next;
            }
            formula.FormulaText = text;
        }
    }

    private static string ExpandOnce(string text, Dictionary<string, ((string Name, string? Default)[] Params, string Body)> functions)
    {
        foreach (var (name, fn) in functions)
        {
            int idx = 0;
            while ((idx = text.IndexOf(name, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                // Whole-identifier match followed by an argument list
                bool leftOk = idx == 0 || (!char.IsLetterOrDigit(text[idx - 1]) && text[idx - 1] != '_');
                int p = idx + name.Length;
                while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
                if (!leftOk || p >= text.Length || text[p] != '(') { idx += name.Length; continue; }

                // Balanced-paren argument extraction (quote-aware)
                int depth = 0, argStart = p + 1, end = -1;
                var args = new List<string>();
                bool inStr = false; char q = '"';
                for (int i = p; i < text.Length; i++)
                {
                    char c = text[i];
                    if (inStr) { if (c == q) inStr = false; continue; }
                    if (c == '"' || c == '\'') { inStr = true; q = c; continue; }
                    if (c == '(') depth++;
                    else if (c == ')')
                    {
                        depth--;
                        if (depth == 0) { args.Add(text[argStart..i]); end = i; break; }
                    }
                    else if (c == ',' && depth == 1) { args.Add(text[argStart..i]); argStart = i + 1; }
                }
                if (end < 0 || args.Count > fn.Params.Length) { idx += name.Length; continue; }
                // Omitted trailing arguments take the signature's Optional defaults.
                bool defaultsOk = true;
                for (int a = args.Count; a < fn.Params.Length; a++)
                {
                    if (fn.Params[a].Default is null) { defaultsOk = false; break; }
                    args.Add(fn.Params[a].Default!);
                }
                if (!defaultsOk) { idx += name.Length; continue; }

                // A body that *assigns* (":=") mutates its parameters/locals — that's a
                // procedure, not an expression, and textual substitution would produce
                // nonsense like "(2) := 2". Degrade the call to its first argument
                // (identity beats blank for the format-style functions this shape is,
                // and both beat a fatal error); no-arg procedures degrade to "".
                string body = fn.Body.Contains(":=")
                    ? (args.Count > 0 ? args[0].Trim() : "\"\"")
                    : fn.Body;
                if (!fn.Body.Contains(":="))
                    for (int a = 0; a < fn.Params.Length; a++)
                        body = Regex.Replace(body, $@"(?<![\w])({Regex.Escape(fn.Params[a].Name)})(?![\w])",
                            $"({args[a].Trim()})", RegexOptions.IgnoreCase);

                text = text[..idx] + "(" + body + ")" + text[(end + 1)..];
                idx += body.Length + 2;
            }
        }
        return text;
    }

    /// <summary>
    /// Each percentage summary's column, group and base group, from its tag-127 record.
    ///
    /// A summary is a tag-127 record holding a tag-126 one: the summarised field as a
    /// "Table.Column" string, then fields ending in FF FF, and after the tag-126 two empty
    /// records, the second's tag the summary's group (1 the outermost, 0 the whole report).
    /// A percentage's tag-126 runs two bytes longer: after the FF FF come an Int16 1 and the
    /// number of the group whose total it is a share of, 0 for the grand total. Setting
    /// Crystal's "Percentage of" to the report, the outer and the middle group of the
    /// pct_base probes changed that number, 0, 1 and 2, and nothing else; the runtime's own
    /// formula form names the same group ("PercentOfSum ({amount}, {city}, {country})").
    /// The plain Sum record beside each, which the percentage divides by, has a 0 there.
    /// </summary>
    private static void ExtractPercentageBases(List<TslvRecord> records, ReportBuilder report)
    {
        foreach (var rec in records.Where(r => r.Tag == TagChartDetailFieldDef))
        {
            var children = rec.ParseChildren();
            if (children.Count < 3 || children[0].Tag != 126) continue;
            var d = children[0].Data;
            int marker = -1;
            for (int i = d.Length - 2; i >= 0; i--)
                if (d[i] == 0xFF && d[i + 1] == 0xFF) { marker = i; break; }
            if (marker < 0 || marker + 6 > d.Length) continue;
            if (BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(marker + 2)) != 1) continue;
            int baseGroup = BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(marker + 4));

            string? field = null;
            for (int offset = 0; offset + 4 < d.Length && field is null; offset++)
                if (children[0].ReadMutf8String(offset, out int n) is { Length: >= 3 } s && n > 0
                    && s.Contains('.') && s.All(c => c >= 32 && c < 127))
                    field = s;
            if (field is null) continue;
            report.PercentageBases.Add((field[(field.LastIndexOf('.') + 1)..], children[^1].Tag, baseGroup));
        }
    }

    // Gives the table to a field of the column that has none yet, unless one already has it.
    // The field dictionary lists a column once for each table it is read from, so where one
    // field of the name has another table, the reference is to another field. False when the
    // report has no field of that column.
    internal static bool ClaimTable(List<DatabaseField> dbFields, string table, string column)
    {
        var named = dbFields.Where(f => string.Equals(f.ColumnName, column, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count == 0) return false;
        if (!named.Any(f => string.Equals(f.TableName, table, StringComparison.OrdinalIgnoreCase))
            && named.FirstOrDefault(f => string.IsNullOrEmpty(f.TableName)) is { } open)
            open.TableName = table;
        return true;
    }

    // A column named with its table only in a section's or an object's formula (a suppress
    // condition that tests one table's code against another's), or in a field embedded in a
    // text object ("Account: {Listing.Code}"), takes its table from there. Read after the
    // sections, so that a field object placed on the page, which names its table too, comes
    // first. Crystal prints the embedded field from its table: a letter's account number,
    // its column shared by two tables and placed nowhere else, printed empty here.
    internal static IEnumerable<string?> TableNamingTexts(IEnumerable<string?> formulaTexts,
        IEnumerable<Model.Objects.ReportObject> objects) =>
        formulaTexts.Concat(objects.OfType<Model.Objects.TextObject>().Select(t => t.Text));

    internal static void BackfillTableNamesFromSectionFormulas(List<DatabaseField> dbFields, IEnumerable<string?> formulaTexts)
    {
        foreach (var text in formulaTexts)
            if (!string.IsNullOrEmpty(text))
                foreach (Match m in BracedTableColumn.Matches(text))
                    ClaimTable(dbFields, m.Groups[1].Value, m.Groups[2].Value);
    }

    private static void BackfillTableNamesFromFormulas(ReportBuilder report)
    {
        var dbFields = report.Fields.OfType<DatabaseField>().ToList();
        var allColumns = dbFields.Select(f => f.ColumnName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var synthesizedFields = new List<DatabaseField>();

        // ToList: Backfill adds synthesized fields to report.Fields mid-loop. The selection
        // formulas name tables too: Top5-Items-GrossSales' Order Date is placed nowhere and
        // named only in "{Orders.Order Date} in DateTime (2001, ...)", and with Purchases
        // having an Order Date as well, the bare column read the wrong table's, empty, and
        // the date range filtered every record away.
        var texts = report.Fields.OfType<FormulaField>().Select(f => f.FormulaText).ToList();
        texts.Add(report.RecordSelectionFormula ?? "");
        texts.Add(report.GroupSelectionFormula ?? "");
        foreach (var text in texts)
        {
            if (string.IsNullOrEmpty(text)) continue;

            foreach (Match m in BracedTableColumn.Matches(text))
                Backfill(m.Groups[1].Value, m.Groups[2].Value, canSynthesize: true);
            foreach (Match m in BareTableColumn.Matches(MarkedReference.Replace(text, " ")))
                Backfill(m.Groups[1].Value, m.Groups[2].Value, canSynthesize: false);
        }

        // {?Name} parameter references get the same treatment as missing columns: SAP
        // Business One injects some parameters at print time ({?ObjectId@} most
        // prominently) without ever declaring them in the report's own parameter list,
        // and RDL rejects a Parameters! reference with no matching ReportParameter
        // outright. Synthesize a declaration for any referenced-but-undeclared name.
        var paramNames = report.Fields.OfType<ParameterField>()
            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var synthesizedParams = new List<ParameterField>();
        foreach (var formula in report.Fields.OfType<FormulaField>().ToList())
        {
            if (string.IsNullOrEmpty(formula.FormulaText)) continue;
            foreach (Match m in BracedParameterRef.Matches(formula.FormulaText))
            {
                string pname = m.Groups[1].Value.Trim();
                if (paramNames.Contains(pname)) continue;
                var sp = new ParameterField { Name = pname, DataType = "String" };
                report.Fields.Add(sp);
                paramNames.Add(pname);
                synthesizedParams.Add(sp);
            }
        }

        void Backfill(string table, string column, bool canSynthesize)
        {
            if (ClaimTable(dbFields, table, column))
                return;

            // A formula can reference a column the report's own field dictionary never
            // lists (the SAP CompanyInfo_* blocks are all like this — the *formula* is in
            // the dictionary, the raw {CompanyInfo.AddressFull} column behind it isn't).
            // Crystal treats those as ordinary database columns, so synthesize a
            // DatabaseField for each: without it the transpiled Fields!AddressFull.Value
            // has nothing to resolve against and the whole expression goes fatal (~239
            // occurrences across ~19 corpus files once formula extraction was fixed).
            // Braced references only — {Table.Column} is unambiguous, while the bare
            // shape can also match ordinary dotted text, good enough for backfilling an
            // existing field's table name but too loose to invent new fields from.
            // String is the only honest type guess; the real one isn't recoverable here.
            if (!canSynthesize || allColumns.Contains(column)) return;
            var synthesized = new DatabaseField
            {
                Name = column,
                ColumnName = column,
                TableName = table,
                DataType = "String"
            };
            report.Fields.Add(synthesized);
            dbFields.Add(synthesized);
            allColumns.Add(column);
            synthesizedFields.Add(synthesized);
        }

        // The String default above is fatal the moment a synthesized column or parameter
        // is used arithmetically — the engine type-checks '-' at parse time ("'-'
        // operator works only on numbers", e.g. {Journal.Line_Debit} -
        // {Journal.Line_Credit}). Upgrade a synthesized field/parameter to Float64 (a
        // Double TypeName / Float parameter type in the RDL) when it appears:
        //   - adjacent to unambiguous arithmetic (-, *, /), or
        //   - adjacent to '+' in a formula with no string literal and no '&' — Crystal
        //     overloads '+' for concatenation, but concatenation needs a string somewhere,
        //     and these corpora write pure-numeric sums as (({X.A}) + ({X.B})) - ({X.C}),
        //     where the '-' is adjacent only to the parens, never the refs themselves.
        // Scans FormulaTexts, not report.Fields: it holds *every* formula in the report,
        // including the section hooks (suppress, page-break, sort) that the field list
        // deliberately skips as internal. Those hooks are where page-count arithmetic
        // lives — "{?NumRecPerPage} - 1" in a table's suppress formula — so a parameter
        // used numerically only there was previously never inferred as numeric.
        bool UsedNumerically(string refPattern) => UsedNumericallyIn(report.FormulaTexts.Values, refPattern);

        // Synthesized columns only. Extending this to *declared* String columns was
        // tried and measurably regressed both corpora: a column Crystal types String and
        // uses numerically in one formula is routinely used as a genuine string in
        // another, and a global retype breaks the string uses (the honest fix is a
        // CDbl() wrap at each arithmetic reference site, which needs field-type
        // knowledge inside the transpiler — future work). A declared parameter has its
        // own type (MapParamValueType), which Crystal keeps every formula to, so only one
        // the report never declared is typed by its use.
        foreach (var f in synthesizedFields)
            if (UsedNumerically(Regex.Escape($"{{{f.TableName}.{f.ColumnName}}}")))
                f.DataType = "Float64";
        foreach (var p in synthesizedParams.Where(p => p.DataType is "String" or ""))
            if (UsedNumerically(Regex.Escape($"{{?{p.Name}}}")))
                p.DataType = "Float64";

        // The same reasoning for boolean context: a parameter written as the operand of
        // Not/And/Or, or compared against True/False, is a flag in every observed use, and
        // left String the engine rejects the whole expression ("NOT requires boolean
        // expression"). Applied only to undeclared parameters, not columns — the declared-column
        // retype above regressed both corpora and there is no reason to expect boolean to
        // behave differently there.
        bool UsedAsBoolean(string refPattern)
        {
            var boolContext = new Regex(
                $@"\bNot\s*\(*\s*{refPattern}"                       // Not {?Flag}
                + $@"|{refPattern}\s*\)*\s*(?:And|Or)\b"             // {?Flag} And ...
                + $@"|\b(?:And|Or)\s*\(*\s*{refPattern}"             // ... And {?Flag}
                + $@"|{refPattern}\s*=\s*(?:True|False)\b",          // {?Flag} = True
                RegexOptions.IgnoreCase);
            return report.FormulaTexts.Values.Any(t => !string.IsNullOrEmpty(t) && boolContext.IsMatch(t));
        }

        foreach (var p in synthesizedParams.Where(p => p.DataType is "String" or ""))
            if (UsedAsBoolean(Regex.Escape($"{{?{p.Name}}}")))
                p.DataType = "Boolean";
    }

    // Whether a field or parameter reference (refPattern, a regex) is used as a number in
    // any of the formulas: see the inference that calls it.
    internal static bool UsedNumericallyIn(IEnumerable<string?> formulaTexts, string refPattern)
    {
        // Case-insensitive, like the boolean inference below: Crystal resolves a
        // "{?Name}" reference without regard to case, so a report can declare
        // "UpToYear" and subtract from "{?UptoYear}". Matching exactly left that
        // parameter String and the subtraction was rejected outright.
        var strict = new Regex($@"[-*/]\s*\(*\s*{refPattern}|{refPattern}\s*\)*\s*[-*/]", RegexOptions.IgnoreCase);
        var plus = new Regex($@"\+\s*\(*\s*{refPattern}|{refPattern}\s*\)*\s*\+", RegexOptions.IgnoreCase);
        // A reference that is the argument of a function only strings go into is a
        // string, and so is what the function gives back: "trim({?Town}) + ChrW(13)"
        // joins lines, but the bracket that closes trim let {?Town} read as next to the
        // '+', and an address built that way printed "0" for every blank line.
        var stringArgument = new Regex(
            $@"\b(?:Trim|LTrim|RTrim|UpperCase|LowerCase|UCase|LCase|ProperCase|StrReverse)\s*\(\s*{refPattern}\s*\)",
            RegexOptions.IgnoreCase);
        foreach (var text in formulaTexts)
        {
            if (string.IsNullOrEmpty(text)) continue;
            if (strict.IsMatch(text)) return true;
            string operands = stringArgument.Replace(text, "\"\"");
            if (plus.IsMatch(operands)
                && !operands.Contains('"') && !operands.Contains('\'')
                && !operands.Contains('&'))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The report's record sorts, from its tag-41 records in the order they apply. A tag-41
    /// record is the sorted field's name ("Table.Column", "@Formula", or a summary such as
    /// "Sum of Table.Column"), then four bytes: [0] the field's kind (0 a database field,
    /// 1 a formula, 2 a summary, which is a group's top or bottom N); [1] zero; [2] not
    /// established; [3] for a record sort its direction, 0 ascending and 1 descending.
    /// Checked against the Crystal runtime's own sort list for every record sort in the
    /// corpora, and the direction by saving a report through it with one sort reversed.
    /// A record sort on a field the report also groups on is folded into the group by
    /// Crystal, whose runtime lists it as a group sort, so it is not kept here.
    /// </summary>
    private static void ExtractSortFields(List<TslvRecord> records, ReportBuilder report)
    {
        // A summary sort (kind 2) belongs to the next group that stores an N, in group order;
        // its byte 3 is 1 for the top N and 0 for the bottom.
        var awaitingSummary = new Queue<GroupDefinition>(report.Groups.Where(g => g.TopN is not null));
        foreach (var rec in records)
        {
            if (rec.Tag != TagSortField) continue;
            string? name = rec.ReadMutf8String(0, out int used);
            if (string.IsNullOrEmpty(name) || used + 4 > rec.Data.Length) continue;
            byte kind = rec.Data[used];
            byte direction = rec.Data[used + 3];
            if (kind == 2)
            {
                if (awaitingSummary.Count == 0) continue;
                var group = awaitingSummary.Dequeue();
                int dot = FieldNaming.TableStop(name);
                var (fn, summaryTable) = dot > 0 ? ParseSummaryPrefix(name[..dot]) : (null, string.Empty);
                if (fn is null || dot <= 0) { group.TopN = null; continue; }
                group.TopN!.Function = fn.Value;
                group.TopN.TableName = summaryTable;
                group.TopN.FieldName = name[(dot + 1)..];
                group.TopN.Bottom = direction == 0;
                continue;
            }
            if (kind > 2) continue;

            string table = string.Empty, field = name;
            if (kind == 0)
            {
                int dot = name.IndexOf('.');
                if (dot > 0) { table = name[..dot]; field = name[(dot + 1)..]; }
            }
            else if (!field.StartsWith('@'))
            {
                field = "@" + field;
            }

            // The same field, so the same table too: two tables can share a column name.
            if (report.Groups.Any(g => string.Equals(g.FieldName, field, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(g.TableName, table, StringComparison.OrdinalIgnoreCase)))
                continue;

            report.SortFields.Add(new SortField
            {
                FieldName = field,
                TableName = table,
                Direction = direction == 1 ? SortDirection.Descending : SortDirection.Ascending
            });
        }
        // A group storing an N with no summary sort to rank by is not a top or bottom N.
        foreach (var group in awaitingSummary) group.TopN = null;
    }

    private static void ExtractGroups(List<TslvRecord> records, ReportBuilder report)
    {
        int level = 0;
        foreach (var rec in records)
        {
            if (rec.Tag != TagGroupCondition) continue;

            // tag-229 is shared by the report's own groups AND by cross-tab/chart axis
            // definitions (marked "@Row #N Order" / "@Column #N Order" / "@Detail Value
            // Grid #N Order" instead of "@Group #N Order") — skip anything that isn't a
            // real report group, or those axis fields leak in as phantom groups.
            if (ScanStrings(rec).FirstOrDefault(s => s.StartsWith("@Group #", StringComparison.Ordinal)) is not { } hook)
                continue;
            // The hook names the group's place among the report's groups, "@Group #N Order",
            // which is the level (N - 1) its area pair's AreaPairCode gives.
            int areaLevel = Regex.Match(hook, @"^@Group #(\d+)") is { Success: true } m
                ? int.Parse(m.Groups[1].Value) - 1 : level;

            // tag-229 layout: MUTF-8 "Table.FieldName" at offset 0, then six bytes: two not
            // read, the date interval (nc+3), and the sort direction twice (nc+4, nc+5).
            // Each was found by changing one group setting through the runtime's object
            // model, saving a copy and comparing the records; the runtime's own group
            // options agree for every group in the public and third-party corpora.
            //
            // A group whose field is empty is no group: the runtime lists neither it nor its
            // areas, and does not print their sections. Its area pair is skipped (ParseAreaPair).
            string? tableField = rec.ReadMutf8String(0, out int nc);
            string fieldName = tableField is null ? string.Empty : FieldNaming.WithoutTable(tableField);
            string groupTable = tableField is null ? string.Empty : FieldNaming.Table(tableField);
            if (string.IsNullOrEmpty(fieldName))
            {
                report.GroupAreasWithoutGroup.Add(areaLevel);
                continue;
            }
            report.GroupLevelOfArea[areaLevel] = level;

            int dateCode = nc + 3 < rec.Data.Length ? rec.Data[nc + 3] : 0;
            int sortCode = nc + 4 < rec.Data.Length ? rec.Data[nc + 4] : 0;

            GroupSortOrder sort = sortCode switch
            {
                1 => GroupSortOrder.Descending,
                2 => GroupSortOrder.OriginalOrder,
                3 => GroupSortOrder.Specified,
                _ => GroupSortOrder.Ascending
            };

            // The interval is the runtime's date condition, 0 daily to 11 AM/PM. Every group
            // carries the byte, 0 on a group that is not on a date, so it means something
            // only on a date or time field, where 0 is "for each day".
            GroupCondition condition = IsDateGroupField(report, groupTable, fieldName)
                ? DateInterval(dateCode)
                : GroupCondition.EachValue;

            // After the tail, the group's first "Others" string, then a big-endian UInt16 N for
            // a top or bottom N (0 when the group has none), a UInt16 that is 1 when the other
            // groups are discarded, and the name they are gathered under otherwise. Which
            // summary ranks them, and in which direction, is a tag-41 record (ExtractSortFields).
            GroupTopN? topN = null;
            int othersAt = nc + 6;
            if (othersAt + 4 <= rec.Data.Length && rec.ReadMutf8String(othersAt, out int othersUsed) is not null)
            {
                int p = othersAt + othersUsed;
                if (p + 4 <= rec.Data.Length)
                {
                    int n = (rec.Data[p] << 8) | rec.Data[p + 1];
                    bool discard = ((rec.Data[p + 2] << 8) | rec.Data[p + 3]) != 0;
                    string othersName = rec.ReadMutf8String(p + 4, out _) ?? "Others";
                    if (n > 0)
                        topN = new GroupTopN { Count = n, DiscardOthers = discard, OthersName = othersName };
                }
            }

            // The direction can be a formula ("Use a Formula as Group Sort Order"), and Crystal
            // then sorts by what it returns, whatever direction is stored: a group stored as
            // ascending whose formula is crOriginalOrder keeps the records' order.
            string? sortFormula = GroupSortFormulaOrdinal(rec) is { } ordinal
                && ordinal < report.FormulasByOrdinal.Count && report.FormulasByOrdinal[ordinal] is { } formula
                    ? formula.Text
                    : null;
            if (ConstantSortOrder(sortFormula) is { } formulaOrder)
                sort = formulaOrder;

            report.Groups.Add(new GroupDefinition
            {
                Level     = level,
                NameFormula = NameFormulaOf(rec, report.FormulasByOrdinal, report.Fields)
                    ?? report.Fields.OfType<FormulaField>().FirstOrDefault(f => f.Name == $"Group #{level + 1} Name")?.Name,
                FieldName = fieldName,
                TableName = groupTable,
                SortOrder = sort,
                SortOrderFormula = sortFormula,
                Condition = condition,
                TopN = topN,
            });
            level++;
        }
    }

    // A formula named "Group #N Name" with a body is Crystal's Use a Formula as Group Name:
    // what the group's name prints, in its header's name field and wherever a formula reads
    // {@Group #N Name}. An empty one says nothing, and the name is the group's value.
    internal static bool IsGroupNameFormula(string name, string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^Group #\d+ Name$")
        && !string.IsNullOrWhiteSpace(text);

    // Where a group's sort direction formula is among the formula records, null when the
    // group has none. The tag-229 record names the
    // hook, "@Group Sort Order Formula", and after the name come a byte and then, as a
    // big-endian UInt16, the formula's position among the formula records
    // (FormulasByOrdinal), as a section's formula hooks give theirs. A group without the
    // formula has no such name.
    internal static int? GroupSortFormulaOrdinal(TslvRecord rec) => HookOrdinal(rec, "@Group Sort Order Formula\0"u8);

    // The formula a group's "Use a Formula as Group Name" names, which newer reports hook to
    // the group's record ("@Group Name Formula") as its sort direction's is: the name of its
    // field, or null without one. One with no text says nothing, and the group prints its value.
    internal static string? NameFormulaOf(TslvRecord rec, IReadOnlyList<(string Name, string Text)?> formulas, IEnumerable<ReportField> fields) =>
        HookOrdinal(rec, "@Group Name Formula\0"u8) is { } ordinal && ordinal < formulas.Count
        && formulas[ordinal] is { } formula && !string.IsNullOrWhiteSpace(formula.Text)
            // Two groups' formulas can have the one name, and the field is the first's.
            ? fields.OfType<FormulaField>().FirstOrDefault(f => f.Name == formula.Name) is { } field && field.FormulaText == formula.Text
                ? field.Name : null
            : null;

    private static int? HookOrdinal(TslvRecord rec, ReadOnlySpan<byte> hook)
    {
        int at = rec.Data.AsSpan().IndexOf(hook);
        if (at < 0) return null;
        int p = at + hook.Length;
        if (p + 3 > rec.Data.Length) return null;
        return (rec.Data[p + 1] << 8) | rec.Data[p + 2];
    }

    // The direction a sort direction formula gives whatever the report's parameters are: one of
    // Crystal's constants and nothing else but comments (the formula editor's own template is a
    // comment listing the three, and a constant taken out of its comment there keeps the note
    // that followed it on the line), or an If that comes to the same direction either way; null
    // for a formula that turns on a parameter, and for none.
    internal static GroupSortOrder? ConstantSortOrder(string? formula) => GroupSortFormula.Direction(formula);

    // A tag-229 date interval byte: the runtime's date condition, 0 daily to 11 AM/PM.
    private static GroupCondition DateInterval(int code) => code switch
    {
        1 => GroupCondition.Weekly,
        2 => GroupCondition.Biweekly,
        3 => GroupCondition.Semimonthly,
        4 => GroupCondition.Monthly,
        5 => GroupCondition.Quarterly,
        6 => GroupCondition.Semiannually,
        7 => GroupCondition.Annually,
        8 => GroupCondition.BySecond,
        9 => GroupCondition.ByMinute,
        10 => GroupCondition.ByHour,
        11 => GroupCondition.ByAmPm,
        _ => GroupCondition.Daily
    };

    /// <summary>
    /// SQL Expression fields ("%Name"): an expression the database evaluates for each row,
    /// one tag-129 record each. Bytes 4..7 are the length of a block that follows at 8, its
    /// bytes XOR 0x71: a big-endian Int32 name length (the terminating NUL included), the
    /// name, then the value type, a little-endian Int16 in the runtime's numbering
    /// (MapQeValueType: 7 Currency, 4 Int32s). After the block,
    /// a plain big-endian Int32 length and the SQL text. Read against the runtime's
    /// SQLExpressionFieldDefinition for the four such fields in the public and third-party
    /// corpora: `Orders`.`Order Amount` (Currency) three times, and
    /// ("invoice"."due_date" - "invoice"."invoice_date") (Int32s).
    ///
    /// The SQL is kept as the Crystal formula it amounts to, each quoted `Table`.`Column` or
    /// "table"."column" reference a {Table.Column} field, so a column or arithmetic over
    /// columns prints its value. Unread, a placed one printed "[%Amount]". SQL the formula
    /// transpiler does not read degrades the way any such formula does.
    /// </summary>
    private static void ExtractSqlExpressions(List<TslvRecord> records, ReportBuilder report)
    {
        foreach (var rec in records.Where(r => r.Tag == TagSqlExpression))
        {
            var d = rec.Data;
            if (d.Length < 16) continue;
            int blockLength = (d[4] << 24) | (d[5] << 16) | (d[6] << 8) | d[7];
            if (blockLength < 6 || 8 + blockLength + 4 > d.Length) continue;
            byte X(int i) => (byte)(d[i] ^ 0x71);
            int nameLength = (X(8) << 24) | (X(9) << 16) | (X(10) << 8) | X(11);
            if (nameLength < 1 || 12 + nameLength > 8 + blockLength) continue;
            var name = new string(Enumerable.Range(12, nameLength).Select(i => (char)X(i)).ToArray()).TrimEnd('\0');
            int typeAt = 12 + nameLength;
            int typeCode = typeAt + 1 < 8 + blockLength ? X(typeAt) | (X(typeAt + 1) << 8) : -1;

            int textAt = 8 + blockLength;
            int textLength = (d[textAt] << 24) | (d[textAt + 1] << 16) | (d[textAt + 2] << 8) | d[textAt + 3];
            if (name.Length == 0 || textLength < 1 || textAt + 4 + textLength > d.Length) continue;
            string sql = System.Text.Encoding.UTF8.GetString(d, textAt + 4, textLength).TrimEnd('\0');

            string formula = System.Text.RegularExpressions.Regex.Replace(sql,
                "([`\"])([^`\"]+)\\1\\.([`\"])([^`\"]+)\\3", m => $"{{{m.Groups[2].Value}.{m.Groups[4].Value}}}");
            string type = MapQeValueType(typeCode);
            report.Fields.Add(new FormulaField
            {
                Name = "%" + name,
                FormulaText = formula,
                Syntax = FormulaSyntax.Crystal,
                ResultType = type is "Int16" or "Int32" ? "Float64" : type,
            });
        }
    }

    /// <summary>The special fields that print a date.</summary>
    internal static bool IsSpecialDateField(string name) =>
        name.ToLowerInvariant() is "print date" or "data date" or "modification date" or "file creation date";

    // The time Crystal prints for an object on the machine's formats; see where it is used.
    internal const string MachineClock = "h':'mm':'sstt";

    // The format a Print Time, Data Time or Modification Time object prints in: its time
    // record's, or on the machine's formats the machine's clock. Null for any other field.
    internal static string? SpecialTimeFormat(string? name, bool usesMachineFormats, string? recordFormat) =>
        !IsSpecialTimeField(name) ? null : usesMachineFormats ? MachineClock : recordFormat;

    private static bool IsSpecialTimeField(string? name) =>
        name?.ToLowerInvariant() is "print time" or "data time" or "modification time";

    // Whether a group's field is a date, time or date-time: a database column of that type,
    // or a formula that returns one.
    private static bool IsDateGroupField(ReportBuilder report, string table, string field)
    {
        if (field.StartsWith('@'))
        {
            string formula = field[1..];
            return report.Fields.OfType<FormulaField>().Any(f =>
                string.Equals(f.Name.TrimStart('@'), formula, StringComparison.OrdinalIgnoreCase)
                && f.ResultType == "DateTime");
        }
        return report.Fields.OfType<DatabaseField>().Any(f =>
            string.Equals(f.ColumnName, field, StringComparison.OrdinalIgnoreCase)
            && (table.Length == 0 || f.TableName.Length == 0
                || string.Equals(f.TableName, table, StringComparison.OrdinalIgnoreCase))
            && f.DataType == "DateTime");
    }

    private static int ParseAreaPair(List<TslvRecord> records, int start, ReportBuilder report, List<string> warnings)
    {
        int endTag = records[start].Tag + 1;  // 130→131, 132→133, 134→135, 136→137
        int groupLevel = 0;  // set from AreaPairCode if present
        int i = start + 1;

        while (i < records.Count && records[i].Tag != endTag)
        {
            var rec = records[i];

            if (rec.Tag == TagAreaPairCode)
            {
                // AreaPairCode: int8u = AreaPairKind, int16u = group level
                if (rec.Data.Length >= 3)
                    groupLevel = rec.ReadInt16BE(1);
                if (records[start].Tag == TagGroupAreaStart)
                {
                    if (report.GroupAreasWithoutGroup.Contains(groupLevel))
                    {
                        while (i < records.Count && records[i].Tag != endTag) i++;
                        return i + 1;
                    }
                    groupLevel = report.GroupLevelOfArea.GetValueOrDefault(groupLevel, groupLevel);
                }
                // A group's area pair (tag-136) opens with its options: Int16 repeat group
                // header on each page, Int16 keep group together. Found by turning each on
                // through the runtime's object model and comparing the saved copies.
                if (records[start].Tag == TagGroupAreaStart && records[start].Data.Length >= 2
                    && report.Groups.FirstOrDefault(g => g.Level == groupLevel) is { } group)
                {
                    group.RepeatGroupHeader = records[start].ReadInt16BE(0) != 0;
                    group.KeepTogether = records[start].Data.Length >= 4 && records[start].ReadInt16BE(2) != 0;
                }
                i++;
                continue;
            }

            if (rec.Tag == TagAreaHeader)
            {
                i = ParseArea(records, i, report, warnings, records[start].Tag, groupLevel);
                continue;
            }

            i++;
        }

        return i + 1;  // skip end tag
    }

    private static int ParseArea(List<TslvRecord> records, int start, ReportBuilder report, List<string> warnings,
        int areaPairTag, int groupLevel)
    {
        var areaRec = records[start];

        int i = start + 1;

        // Skip AreaCode (tag 156) immediately after 138
        if (i < records.Count && records[i].Tag == TagAreaCode)
            i++;

        // SectionProperties (tag 255) at area level — e.g. a group footer area split
        // into multiple sub-sections carries "New Page After" once for the whole area,
        // not per sub-section (the per-section tag-255 hook table is empty in that case).
        // Falls back onto every section in the area when the section itself has none.
        var areaHooks = new Dictionary<int, FormulaHook>();
        bool areaHidden = false;
        (bool Before, bool After) areaNewPage = (false, false);
        int areaRecordsPerPage = 0;
        bool areaAtBottom = false;
        bool areaResetsPageNumber = false;
        bool areaKeepsTogether = false;
        if (i < records.Count && records[i].Tag == TagSectionProperties)
        {
            areaAtBottom = AreaPrintsAtBottomOfPage(records[i]);
            areaKeepsTogether = AreaKeepsTogether(records[i]);
            areaHooks = ExtractFormulaHookEntries(records[i]);
            areaHidden = AreaIsHidden(records[i]);
            areaNewPage = AreaNewPage(records[i]);
            areaRecordsPerPage = AreaRecordsPerPage(records[i]);
            areaResetsPageNumber = AreaResetsPageNumber(records[i]);
            i++;
        }

        // Parse sections until tag 139 (area end)
        int firstSection = report.Sections.Count;
        while (i < records.Count && records[i].Tag != TagAreaEnd)
        {
            var rec = records[i];
            if (TslvRecord.IsSectionStart(rec.Tag))
            {
                // The section wrapper tag encodes the type directly (141=RH, 143=RF, 145=PH, etc.)
                i = ParseSection(records, i, report, warnings, TslvRecord.SectionKindFromTag(rec.Tag), groupLevel, areaHooks, areaHidden);
                continue;
            }
            i++;
        }

        // The area's own New Page Before starts a page before its first section, and its New
        // Page After one after its last.
        if (report.Sections.Count > firstSection)
        {
            if (areaNewPage.Before) report.Sections[firstSection].NewPageBefore = true;
            if (areaNewPage.After) report.Sections[^1].NewPageAfter = true;
            // The area's own Print at Bottom of Page puts all of it at the foot of the page:
            // its first section goes there with the rest after it.
            if (areaAtBottom) report.Sections[firstSection].PrintAtBottomOfPage = true;
            // New Page After N Visible Records belongs to the area too, and counts the records
            // of all its sections together; formula entry 12 gives N in place of the count.
            FormulaHook? recordsHook = areaHooks.TryGetValue(12, out var hook) ? hook : null;
            for (int s = firstSection; s < report.Sections.Count; s++)
            {
                // The area's own Reset Page Number After resets after the area, whichever of
                // its sections print: each section carries it, and one that prints resets.
                if (areaResetsPageNumber) report.Sections[s].ResetPageNumber = true;
                report.Sections[s].AreaKeepTogether = areaKeepsTogether;
                report.Sections[s].NewPageAfterRecords = areaRecordsPerPage;
                report.Sections[s].NewPageAfterRecordsFormulaHook = recordsHook;
            }
        }

        return i + 1;  // skip tag 139
    }

    private static int ParseSection(List<TslvRecord> records, int start, ReportBuilder report, List<string> warnings,
        SectionKind kind, int groupLevel, Dictionary<int, FormulaHook>? areaHooks = null, bool areaHidden = false)
    {
        var wrapperRec = records[start];
        int endTag = wrapperRec.Tag + 1;

        // Extract nested tag-140 (Section header) from the section wrapper's decoded payload
        int heightTwips = 0;
        int objectCount = 0;
        string sectionName = string.Empty;
        bool suppress = areaHidden;

        var children = wrapperRec.ParseChildren();
        var sectionHeader = children.FirstOrDefault(r => r.Tag == 140);
        if (sectionHeader != null)
        {
            // tag-140 data: int32 height, int16u hasRuler, int16u objectCount, string name
            heightTwips = sectionHeader.ReadInt32BE(0);
            if (heightTwips < 0) heightTwips = -heightTwips;
            objectCount = sectionHeader.ReadInt16BE(6);
            sectionName = sectionHeader.ReadMutf8String(8, out _) ?? string.Empty;
        }

        var section = new SectionBuilder
        {
            Kind = kind,
            GroupLevel = groupLevel,
            HeightTwips = heightTwips,
            Suppress = suppress,
            Name = sectionName,
            RepeatGroupHeader = kind == SectionKind.GroupHeader &&
                report.Groups.FirstOrDefault(g => g.Level == groupLevel)?.RepeatGroupHeader == true
        };

        int i = start + 1;  // advance past section wrapper

        // Skip SectionCode (157); read SectionProperties (255) for flags
        while (i < records.Count && records[i].Tag is TagSectionCode or TagSectionProperties)
        {
            if (records[i].Tag == TagSectionProperties)
            {
                var (sup, npb, npa, rpn, underlay) = ExtractSectionFlags(records[i]);
                section.Underlay        = underlay;
                section.KeepTogether    = SectionKeepsTogether(records[i]);
                section.SuppressBlank   = SectionSuppressesBlank(records[i]);
                section.BackColor       = ExtractSectionBackColor(records[i]);
                // A section prints only when its area does too: an area suppressed, or
                // hidden for drill-down, takes every section in it out of the printed report.
                section.Suppress        = sup || areaHidden;
                section.NewPageBefore   = npb;
                section.NewPageAfter    = npa;
                section.ResetPageNumber = rpn;
                section.PrintAtBottomOfPage = SectionPrintsAtBottomOfPage(records[i]);

                var hooks = ExtractFormulaHookEntries(records[i]);
                FormulaHook? Hook(int entry) =>
                    hooks.TryGetValue(entry, out var own) ? own
                    : areaHooks is not null && areaHooks.TryGetValue(entry, out var area) ? area
                    : null;
                section.SuppressFormulaHook      = SuppressHook(hooks.TryGetValue(0, out var ownSuppress) ? ownSuppress : null, Hook(0), sup, areaHidden);
                section.AreaSuppressFormulaHook  = !areaHidden && hooks.TryGetValue(0, out var sectionSuppress)
                    && areaHooks is not null && areaHooks.TryGetValue(0, out var areaSuppress) && areaSuppress != sectionSuppress
                    ? areaSuppress : null;
                section.NewPageBeforeFormulaHook = Hook(2);
                section.NewPageAfterFormulaHook  = Hook(3);
                section.BackColorFormulaHook     = Hook(9);
            }
            i++;
        }

        // Objects carry no position in their own record; it arrives in the tag-190
        // that follows the wrapper. Applying it here rather than in each object parser
        // keeps the one rule in one place - it is the same record in the same position
        // for every object type.
        void AddPlaced(Model.Objects.ReportObject? obj, int wrapperIndex, int endIndex)
        {
            if (obj is null) return;
            obj.Bounds = ApplyPlacement(records, wrapperIndex, obj.Bounds);
            ReadObjectSuppression(obj, wrapperIndex, endIndex);
            section.Objects.Add(obj);
        }

        // An object's Suppress, from its own properties record (the first tag-253 in its
        // records): the formula when it has one - Crystal lets that decide, ticked box or
        // not - and the box otherwise. See ExtractObjectProps and ExtractFormulaHookEntries.
        void ReadObjectSuppression(Model.Objects.ReportObject obj, int from, int to)
        {
            for (int r = from; r < Math.Min(to, records.Count); r++)
            {
                if (records[r].Tag != TagObjectProps) continue;
                if (ExtractFormulaHookEntries(records[r], TagObjectPropsInner).TryGetValue(0, out var hook))
                {
                    section.ObjectSuppressHooks[obj] = hook;
                    if (IsSuppressedObject(records[r])) section.ObjectsSuppressedByBox.Add(obj);
                }
                else if (IsSuppressedObject(records[r]))
                    obj.SuppressOverride = true;
                return;
            }
        }

        // Read objectCount objects
        int parsed = 0;
        while (i < records.Count && records[i].Tag != endTag && parsed < objectCount + 100)
        {
            var rec = records[i];
            if (rec.Tag == TagFieldObjectStart)
            {
                var obj = ParseFieldObject(records, i, out int next, report, section);
                AddPlaced(obj, i, next);
                // A percentage in a group section is the one summary record of its column and
                // group; its base is that record's (see ExtractPercentageBases).
                if (obj is FieldObject { SummaryFunction: AggregateFunction.Percentage } pct
                    && kind is SectionKind.GroupHeader or SectionKind.GroupFooter)
                {
                    string column = pct.FieldName[(pct.FieldName.LastIndexOf('.') + 1)..];
                    var match = report.PercentageBases.FirstOrDefault(p =>
                        p.Group == groupLevel + 1 && string.Equals(p.Column, column, StringComparison.OrdinalIgnoreCase));
                    if (match.Column is not null && match.Base > 0)
                        pct.PercentageOfGroupLevel = match.Base - 1;
                }
                i = next;
                parsed++;
                continue;
            }
            if (rec.Tag == TagTextObjectStart)
            {
                var obj = ParseTextObject(records, i, out int next);
                AddPlaced(obj, i, next);
                i = next;
                parsed++;
                continue;
            }
            if (rec.Tag == TagPictureObjectStart)
            {
                var obj = ParsePictureObject(records, i, out int next);
                AddPlaced(obj, i, next);
                i = next;
                parsed++;
                continue;
            }
            if (rec.Tag == TagSubreportObjectStart)
            {
                var obj = ParseSubreportObject(records, i, out int next);
                AddPlaced(obj, i, next);
                i = next;
                parsed++;
                continue;
            }
            if (rec.Tag == TagCrossTabObjectStart)
            {
                var obj = ParseCrossTabObject(records, i, out int next, report);
                AddPlaced(obj, i, next);
                i = next;
                parsed++;
                continue;
            }
            if (rec.Tag == TagChartObjectStart)
            {
                var obj = ParseChartObject(records, i, out int next, report);
                AddPlaced(obj, i, next);
                i = next;
                parsed++;
                continue;
            }
            if (rec.Tag is TagLineObjectStart or TagBoxObjectStart)
            {
                // Lines drawn right-to-left / bottom-up carry negative extents in
                // tag-158; magnitude is what matters for the RDL item size.
                // Zero-extent records (no visible shape) are dropped.
                var shapeBounds = ExtractShapeBounds(rec);
                Model.Objects.ShapeObject? shape = null;
                if (shapeBounds.Width > 0 || shapeBounds.Height > 0)
                {
                    shape = rec.Tag == TagLineObjectStart
                        ? new Model.Objects.LineObject { Name = ExtractObjectName(rec), Bounds = shapeBounds }
                        : new Model.Objects.BoxObject { Name = ExtractObjectName(rec), Bounds = shapeBounds };
                    AddPlaced(shape, i, i);
                    shape.ExtendToBottomOfSection = ExtractShapeExtends(rec);
                    if (ExtractShapeEnd(rec) is { } end)
                        report.ShapeEnds.Add((shape, end.SectionIndex, end.BottomTwips));
                }
                int shapeStart = i;
                int shapeEnd = rec.Tag + 1;
                while (i < records.Count && records[i].Tag != shapeEnd && records[i].Tag != endTag)
                {
                    // Its colour, fill, line width and style: the border record a field carries
                    // (see ExtractBorders). Without it every box drew as a thin black outline
                    // and every line as a thin black one.
                    if (shape is not null && records[i].Tag == TagObjectBorder && ExtractBorders(records[i]) is { } b)
                        shape.Format = new ObjectFormat
                        {
                            BorderLeft = b.L, BorderRight = b.R, BorderTop = b.T, BorderBottom = b.B,
                            DropShadow = b.Shadow, BackColor = b.BackColor, BorderWidthTwips = b.WidthTwips,
                            BorderColor = b.Color,
                        };
                    if (shape is Model.Objects.BoxObject box && records[i].Tag == TagObjectBorder
                        && ExtractCornerEllipse(records[i]) is { } corner)
                        (box.CornerEllipseWidthTwips, box.CornerEllipseHeightTwips) = corner;
                    i++;
                }
                if (shape is not null) ReadObjectSuppression(shape, shapeStart, i);
                if (i < records.Count && records[i].Tag == shapeEnd) i++;
                parsed++;
                continue;
            }
            if (rec.Tag == TagBlobFieldObjectStart)
            {
                var obj = ParseBlobFieldObject(records, i, out int next);
                AddPlaced(obj, i, next);
                i = next;
                parsed++;
                continue;
            }
            // Unknown object type — skip to its end tag
            if (rec.Tag is >= 159 and <= 200 && (rec.Tag % 2 == 1))
            {
                int objEnd = rec.Tag + 1;
                while (i < records.Count && records[i].Tag != objEnd && records[i].Tag != endTag)
                    i++;
                if (i < records.Count && records[i].Tag == objEnd) i++;
                parsed++;
                continue;
            }
            i++;
        }

        // Skip to and past the section end tag
        while (i < records.Count && records[i].Tag != endTag)
            i++;
        if (i < records.Count) i++;

        report.Sections.Add(section);
        return i;
    }

    private static bool IsNumericDataType(string? dataType) =>
        dataType is "Int16" or "Int32" or "Float32" or "Float64" or "Currency";

    /// <summary>
    /// Whether a field reference names a numeric database column. Accepts the bare column
    /// name a field object resolves to, or a formula's "Table.Column" reference, which is
    /// matched on the column after the first dot as field objects are.
    /// </summary>
    // Whether a running total prints a number: a count always does, and any other summary
    // does when its recorded type says so or the field it summarises is a number. Without
    // this a running total's numeric format was dropped and ChinaOrders-RunningTotals printed
    // 40.5 and 12424.800000000001 where Crystal prints $40.50 and $12,424.80.
    private static bool IsNumericRunningTotal(ReportBuilder report, string name)
    {
        var total = report.Fields.OfType<RunningTotalField>().FirstOrDefault(f =>
            string.Equals(f.Name.TrimStart('#'), name, StringComparison.OrdinalIgnoreCase));
        if (total is null) return false;
        if (total.Function is AggregateFunction.Count or AggregateFunction.DistinctCount) return true;
        if (IsNumericDataType(total.DataType)) return true;
        string source = total.SummarizedFieldName;
        return source.Length > 0
            && (IsNumericColumn(report, source)
                || (source.StartsWith('@') && IsNumericFormula(report, source[1..])));
    }

    // Whether a field prints a value of Crystal's Currency type: a Currency column, or a
    // formula the file records as returning one, or a total of either. A count is a Number.
    private static bool IsCurrencyValued(ReportBuilder report, string name, AggregateFunction? function)
    {
        if (function is AggregateFunction.Count or AggregateFunction.DistinctCount) return false;
        if (name.StartsWith('@'))
            return report.Fields.OfType<FormulaField>().Any(f =>
                string.Equals(f.Name.TrimStart('@'), name[1..], StringComparison.OrdinalIgnoreCase)
                && f.ResultType == "Currency");
        if (name.StartsWith('#'))
            return report.Fields.OfType<RunningTotalField>().FirstOrDefault(f =>
                    string.Equals(f.Name.TrimStart('#'), name[1..], StringComparison.OrdinalIgnoreCase))
                is { } total && total.SummarizedFieldName.Length > 0
                && IsCurrencyValued(report, total.SummarizedFieldName, total.Function);
        string column = report.Fields.OfType<DatabaseField>().Any(f =>
            string.Equals(f.ColumnName, name, StringComparison.OrdinalIgnoreCase)) || name.IndexOf('.') <= 0
            ? name : name[(name.IndexOf('.') + 1)..];
        return report.Fields.OfType<DatabaseField>().Any(f =>
            string.Equals(f.ColumnName, column, StringComparison.OrdinalIgnoreCase) && f.Currency);
    }

    private static bool IsNumericColumn(ReportBuilder report, string reference)
    {
        bool Matches(string column) => report.Fields.OfType<DatabaseField>().Any(f =>
            string.Equals(f.ColumnName, column, StringComparison.OrdinalIgnoreCase)
            && IsNumericDataType(f.DataType));

        if (Matches(reference)) return true;
        int dot = reference.IndexOf('.');
        return dot > 0 && Matches(reference[(dot + 1)..]);
    }

    /// <summary>
    /// Whether the named formula certainly returns a number. A formula that refers, however
    /// indirectly, to itself proves nothing and is not numeric.
    /// </summary>
    private static bool IsNumericFormula(ReportBuilder report, string formulaName,
        HashSet<string>? visiting = null)
    {
        var formula = report.Fields.OfType<FormulaField>().FirstOrDefault(f =>
            string.Equals(f.Name, formulaName, StringComparison.OrdinalIgnoreCase));
        if (formula is null) return false;
        // The file records the type; reading the text is the fallback for a formula whose
        // recorded type is unknown.
        if (formula.ResultType is { } type)
            return type is "Float64" or "Currency";
        if (formula.Syntax != FormulaSyntax.Crystal) return false;

        visiting ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!visiting.Add(formulaName)) return false;
        return FormulaResultType.IsNumeric(formula.FormulaText,
            reference => IsNumericColumn(report, reference),
            name => IsNumericFormula(report, name, visiting));
    }

    internal static Model.Objects.FieldObject? FieldObjectFrom(List<TslvRecord> records) =>
        ParseFieldObject(records, 0, out _) as Model.Objects.FieldObject;

    private static Model.Objects.ReportObject? ParseFieldObject(List<TslvRecord> records, int start,
        out int nextIndex, ReportBuilder? report = null, SectionBuilder? section = null)
    {
        // FieldObject: tag-159 (wrapper containing nested 158), then field-specific records, then tag-160
        var wrapper = records[start];
        var bounds = ExtractObjectBounds(wrapper);
        string objectName = ExtractObjectName(wrapper);
        string name = objectName;

        // The "Table.FieldName" field reference is embedded in the tag-159 wrapper's decoded
        // payload. Scanning for it gives the actual DB field name (e.g., "Customer Name")
        // rather than the internal Crystal object name (e.g., "TCustomerName1").
        // Summary fields carry a function prefix: "Sum of Table.Column".
        var (tableName, fieldRef) = ExtractFieldRefFull(wrapper);
        AggregateFunction? summaryFunction = null;
        if (tableName is not null && ParseSummaryPrefix(tableName) is var (fn, tableRemainder) && fn is not null)
        {
            summaryFunction = fn;
            tableName = tableRemainder;
        }
        // A summary of a formula has no table to split at, so its prefix stays on the whole
        // reference: "Sum of @Amount". Unread, a notice's total due printed as
        // "[Sum of @Amount]"; 466 such fields in the private corpus, and every public
        // JournalEntry's credit and debit totals.
        else if (tableName is null && fieldRef is not null
                 && ParseSummaryPrefix(fieldRef) is (AggregateFunction formulaFn, var summarised)
                 && summarised.Length > 1 && summarised[0] is '@' or '#' or '?')
        {
            summaryFunction = formulaFn;
            fieldRef = summarised;
        }
        if (!string.IsNullOrEmpty(fieldRef))
        {
            name = fieldRef;
            // Backfill TableName on the matching DatabaseField if we found a table prefix
            if (!string.IsNullOrEmpty(tableName) && report is not null)
            {
                ClaimTable(report.Fields.OfType<DatabaseField>().ToList(), tableName, fieldRef);
            }
        }

        nextIndex = start + 1;
        Model.Objects.ObjectFormat format = new();
        string? foreColor = null;
        string? dateFormat = null, timeFormat = null;
        (string Am, string Pm)? designators = null;
        (FormulaHook Hook, string[] Formats)? dateOrder = null;
        (int Order, string Separator)? dateTimeJoin = null;
        bool usesMachineFormats = false, suppressIfDuplicated = false;
        NumericFormatRecord? numericFormat = null, currencyFormat = null;
        CurrencySymbolHooks? numericHooks = null, currencyHooks = null;
        (byte L, byte R, byte T, byte B, bool Shadow, string? BackColor, int WidthTwips, string? Color)? borders = null;
        HorizontalAlignment hAlign = HorizontalAlignment.Default;
        VerticalAlignment vAlign = VerticalAlignment.Top;
        int rotation = 0;
        bool canGrow = false, keepTogether = true;
        int maxLines = 0;
        double lineSpacing = 1.0;
        bool interpretsHtml = false;
        var conditions = new List<ConditionalFormat>();
        FormulaHook? sizeHook = null, styleHook = null, topHook = null, bottomHook = null;
        while (nextIndex < records.Count && records[nextIndex].Tag != TagFieldObjectEnd)
        {
            if (records[nextIndex].Tag == TagConditionalFormat
                && ExtractConditionalFormat(records[nextIndex]) is { } cf)
                conditions.Add(cf);
            if (records[nextIndex].Tag == TagFont)
                format = ExtractFontFormat(records[nextIndex]);
            else if (records[nextIndex].Tag == TagFontColourProps)
            {
                foreColor = ExtractForeColor(records[nextIndex]);
                sizeHook ??= NamedHook(records[nextIndex], TagFontColour, 1, "Font_Size");
                styleHook ??= NamedHook(records[nextIndex], TagFontColour, 4, "Font_Style");
            }
            else if (records[nextIndex].Tag == TagObjectProps)
            {
                (hAlign, canGrow, keepTogether) = ExtractObjectProps(records[nextIndex]);
                vAlign = ExtractVerticalAlignment(records[nextIndex]);
                rotation = ExtractTextRotation(records[nextIndex]);
            }
            else if (records[nextIndex].Tag == TagCommonFormat)
            {
                usesMachineFormats |= ExtractUsesMachineFormats(records[nextIndex]);
                suppressIfDuplicated |= ExtractSuppressIfDuplicated(records[nextIndex]);
            }
            else if (records[nextIndex].Tag == TagStringFormat && maxLines == 0)
            {
                maxLines = ExtractMaxLines(records[nextIndex]);
                interpretsHtml |= ExtractInterpretsHtml(records[nextIndex]);
                lineSpacing = records[nextIndex].ParseChildren().FirstOrDefault(c => c.Tag == TagStringFormatInner) is { } ch
                    ? StringLineSpacing(ch) : lineSpacing;
            }
            else if (records[nextIndex].Tag == TagDateFormat)
            {
                if (dateFormat is null) dateOrder = ExtractDateOrderFormula(records[nextIndex]);
                dateFormat ??= ExtractDateFormat(records[nextIndex]);
            }
            else if (records[nextIndex].Tag == TagTimeFormat && timeFormat is null)
                timeFormat = ExtractTimeFormat(records[nextIndex], out designators);
            else if (records[nextIndex].Tag == TagDateTimeFormat)
                dateTimeJoin ??= ExtractDateTimeJoin(records[nextIndex]);
            else if (records[nextIndex].Tag == TagNumericFormat)
            {
                // An object carries two of these: the first is its format for a Currency
                // value and the second for any other number. See ExtractNumericFormat.
                var numeric = ExtractNumericFormat(records[nextIndex]);
                var hooks = ExtractCurrencySymbolHooks(records[nextIndex]);
                if (currencyFormat is null) (currencyFormat, currencyHooks) = (numeric, hooks);
                if (numeric is not null) (numericFormat, numericHooks) = (numeric, hooks);
            }
            else if (records[nextIndex].Tag == TagObjectBorder)
            {
                borders ??= ExtractBorders(records[nextIndex]);
                topHook ??= NamedHook(records[nextIndex], TagObjectBorder - 1, 2, "Top_Line_Style");
                bottomHook ??= NamedHook(records[nextIndex], TagObjectBorder - 1, 3, "Bottom_Line_Style");
            }
            nextIndex++;
        }
        if (nextIndex < records.Count) nextIndex++;

        // Every field object carries a date-format record, including the ones showing a
        // string or a number, where it holds whatever the object was last defaulted to.
        // So the format is only worth anything on a field the report itself calls a date.
        // A date formula, a date parameter and the special date fields are dates too: a
        // notice's Data Date printed the machine's short date where Crystal prints the
        // "October 23, 2026" its record asks for.
        bool Shows(string type) => report is not null && !string.IsNullOrEmpty(name)
            && (report.Fields.OfType<DatabaseField>().Any(f =>
                    string.Equals(f.ColumnName, name, StringComparison.OrdinalIgnoreCase)
                    && f.DataType == type)
                || (name.StartsWith('@') && report.Fields.OfType<FormulaField>().Any(f =>
                    string.Equals(f.Name.TrimStart('@'), name[1..], StringComparison.OrdinalIgnoreCase)
                    && f.ResultType == type))
                || (name.StartsWith('?') && report.Fields.OfType<ParameterField>().Any(f =>
                    string.Equals(f.Name.TrimStart('?'), name.TrimStart('?'), StringComparison.OrdinalIgnoreCase)
                    && f.DataType == type)));
        bool isDateField = Shows("DateTime")
            || report is not null && !string.IsNullOrEmpty(name) && IsSpecialDateField(name);
        // Crystal's default alignment prints a date, a time or a date and time at the left of
        // its object, as it does text; only a number goes to the right. RDL's General (no
        // TextAlign) puts a date at the right with the numbers, so a date object left at the
        // default says Left: an order list's dates printed against the right edge of their
        // boxes, away from their column's heading. A count of dates is a number and is not one.
        // General goes by the value the engine is handed, not the type Crystal declares, so a
        // text field says Left too: item codes of digits printed at the right of their column.
        if (hAlign == HorizontalAlignment.Default
            && (isDateField || IsSpecialTimeField(name) || Shows("String"))
            && summaryFunction is null or AggregateFunction.Maximum or AggregateFunction.Minimum)
            hAlign = HorizontalAlignment.Left;
        // An object on the machine's own formats prints the machine's short date whatever
        // its date record holds - separator included, which is why such a field renders with
        // dashes on this machine while holding a "/". Writing a format there would bake the
        // converting machine's locale into the report.
        if (!isDateField || usesMachineFormats) dateFormat = null;
        string? plainDateFormat = dateFormat;
        // A date and time prints both, in the order and with the separator its record gives,
        // and a time of day its time alone: a work order's created date printed
        // "31/01/2024", where Crystal prints "31/01/2024  04:00PM".
        var column = report is null || string.IsNullOrEmpty(name) ? null
            : report.Fields.OfType<DatabaseField>().FirstOrDefault(f =>
                string.Equals(f.ColumnName, name, StringComparison.OrdinalIgnoreCase) && f.DataType == "DateTime");
        if (dateFormat is not null && column is not null && timeFormat is not null)
        {
            if (column.TimeOnly)
                dateFormat = timeFormat;
            else if (!column.DateOnly && dateTimeJoin is var (order, separator))
                dateFormat = order switch
                {
                    0 => dateFormat + FormatLiteral(separator) + timeFormat,
                    1 => timeFormat + FormatLiteral(separator) + dateFormat,
                    3 => timeFormat,
                    _ => dateFormat,
                };
        }
        // A Date Order formula picks the order as the report prints, a receipt's from a
        // parameter: "2024 Jan, 01" for year-month-day where the record's own order is
        // month-day-year. Only a plain date takes it; a date joined to a time keeps its own.
        string[]? dateFormatsByOrder = null;
        FormulaHook? dateOrderHook = null;
        if (dateOrder is { } orderFormula && plainDateFormat is not null && dateFormat == plainDateFormat)
        {
            dateFormatsByOrder = orderFormula.Formats;
            dateOrderHook = orderFormula.Hook;
        }
        // A date with no time of day, on the machine's formats, prints the machine's short
        // date and nothing else, where unformatted it printed a midnight after it: an
        // employee's birthdate "2024-05-25 12:00:00 AM" wrapped onto a second line and
        // pushed the half of the page below it down. A Date parameter or formula is the
        // same: an invoice date parameter printed "2024-01-01 12:00:00" where Crystal
        // prints "2024-01-01".
        if (dateFormat is null && report is not null && !string.IsNullOrEmpty(name)
            && (report.Fields.OfType<DatabaseField>().Any(f =>
                    string.Equals(f.ColumnName, name, StringComparison.OrdinalIgnoreCase) && f.DateOnly)
                || (name.StartsWith('?') && report.Fields.OfType<ParameterField>().Any(f => f.DateOnly
                    && string.Equals(f.Name.TrimStart('?'), name[1..], StringComparison.OrdinalIgnoreCase)))
                || (name.StartsWith('@') && report.Fields.OfType<FormulaField>().Any(f => f.DateOnly
                    && string.Equals(f.Name.TrimStart('@'), name[1..], StringComparison.OrdinalIgnoreCase)))))
            dateFormat = "d";
        // So does a date and time on the machine's formats whose record prints the date
        // alone: an appointment's end "2024-07-17 16:00:00" printed its time after the date,
        // where Crystal prints "2024-07-17".
        else if (dateFormat is null && usesMachineFormats && column is { TimeOnly: false }
                 && dateTimeJoin is (2, _))
            dateFormat = "d";
        // One whose record prints both prints the machine's short date, the record's separator
        // and the machine's clock: "2024-06-19  12:00:00PM", where .NET's own "2024-06-19
        // 12:00:00 PM" was printed. The short date is the machine's that renders the report, so
        // the converter writes the format as an expression.
        string? machineJoin = dateFormat is null && usesMachineFormats && column is { TimeOnly: false, DateOnly: false }
            && summaryFunction is null or AggregateFunction.Maximum or AggregateFunction.Minimum
            && dateTimeJoin is (0, var between) ? FormatLiteral(between) + MachineClock : null;
        // Print Time and the other special times print in their object's time record, where the
        // converter printed "3:05:07 PM" for a listing's "Printed: 3:05:07PM". An object on the
        // machine's formats takes the machine's clock instead of its record: the Crystal runtime reports the same 12-hour clock, hour without a leading zero and
        // "AM" or "PM" straight after the seconds, for every Print Time on the machine's
        // formats, whatever its record holds, and prints "3:12:12PM" for one whose record asks
        // for a 24-hour clock, which printed "15:12:12". The machine's own settings cannot be
        // known here, so that clock, the one Windows' English settings give, is written.
        if (dateFormat is null && SpecialTimeFormat(name, usesMachineFormats, timeFormat) is { } clock)
            dateFormat = clock;
        var ownDesignators = !usesMachineFormats && timeFormat is not null && dateFormat?.Contains(timeFormat) == true
            ? designators : null;

        // The numeric record is carried by every field object, string ones included, where
        // it holds whatever the object was last defaulted to - Customer Name's says two
        // decimals. Applying a numeric format to a string would corrupt it, so this asks the
        // report what the field is rather than trusting the record's presence. A summary
        // field is formatted as whatever it summarises, which is the same column name.
        //
        // A formula object is numeric when the file records its formula as returning a number
        // (FormulaField.ResultType), or, where the file says the type is unknown, when its
        // text shows it - see FormulaResultType. Without that its numeric record was always
        // dropped, and a price times 0.9 printed as 13.05 and 8.982 where Crystal prints
        // $13.05 and $8.98.
        bool isNumericField = report is not null && !string.IsNullOrEmpty(name)
            && (IsNumericColumn(report, name)
                || (name.StartsWith('@') && IsNumericFormula(report, name[1..]))
                || (name.StartsWith('#') && IsNumericRunningTotal(report, name[1..]))
                || (name.StartsWith('%') && IsNumericFormula(report, name))
                // A number parameter placed on the page takes its object's format as a
                // column does: a receipt's tendered amount prints "$0.00", not "0".
                || (name.StartsWith('?') && report.Fields.OfType<ParameterField>().Any(f =>
                    string.Equals(f.Name.TrimStart('?'), name[1..], StringComparison.OrdinalIgnoreCase)
                    && IsNumericDataType(f.DataType))));
        // One Language covers the whole report, so the first record that names a pair this
        // recognises wins. A report mixing separator conventions between fields is not
        // something either corpus contains.
        if (report is not null && report.NumberLanguage is null && numericFormat is { } lang)
            report.NumberLanguage = LanguageForSeparators(lang.Thousands, lang.DecimalSep);

        // A currency value prints with the object's currency format: Price (SRP) is bracketed
        // with a floating "$" in its first record and a plain leading minus in its second.
        if (report is not null && !string.IsNullOrEmpty(name)
            && IsCurrencyValued(report, name, summaryFunction) && currencyFormat is not null)
            (numericFormat, numericHooks) = (currencyFormat, currencyHooks);
        string? numberFormat = isNumericField && !isDateField && numericFormat is { } n
            ? BuildNumericFormat(n, usesMachineFormats)
            : null;
        // A Currency Symbol or Currency Symbol Type formula decides the symbol as the report
        // prints: a symbol formula reading a parameter prints the parameter's text where the
        // record holds "$". The format for each type, with a stand-in for the symbol where a
        // formula gives it, is what the converter chooses among.
        string[]? formatsBySymbolType = null;
        if (numberFormat is not null && numericFormat is { } nf && numericHooks is { } symbolHooks)
        {
            var symbolRecord = symbolHooks.Symbol is null ? nf : nf with { Currency = Model.Objects.ObjectFormat.CurrencySymbolStandIn };
            var formats = Enumerable.Range(0, 3)
                .Select(type => BuildNumericFormat(symbolRecord with { Symbol = type }, usesMachineFormats))
                .ToArray();
            if (formats.All(f => f is not null))
                formatsBySymbolType = formats!;
        }
        dateFormat ??= numberFormat;
        // A percentage summary with no format of its own prints as Crystal's default for one:
        // two decimals and a percent sign ("3.59%", from the runtime's export of Top5USA).
        // Quoted, because a bare % in a .NET format multiplies the value by 100 again.
        if (dateFormat is null && summaryFunction == AggregateFunction.Percentage)
            dateFormat = "0.00'%'";

        // The spacing is of the lines of text; a number or a date prints one.
        if (isNumericField || isDateField)
            lineSpacing = 1.0;
        if (foreColor != null || hAlign != HorizontalAlignment.Default || vAlign != VerticalAlignment.Top || rotation != 0 || lineSpacing != 1.0 || dateFormat != null
            || borders is not null || conditions.Count > 0 || canGrow || !keepTogether || suppressIfDuplicated || interpretsHtml)
            format = new ObjectFormat
            {
                FontName = format.FontName, FontSize = format.FontSize, Bold = format.Bold,
                Italic = format.Italic, Underline = format.Underline, ForeColor = foreColor,
                HAlign = hAlign, VAlign = vAlign, TextRotation = rotation, FormatString = dateFormat,
                FormatAfterMachineDate = machineJoin,
                // The time record's own designators, where the format prints its time.
                AmDesignator = ownDesignators?.Am,
                PmDesignator = ownDesignators?.Pm,
                SuppressIfDuplicated = suppressIfDuplicated,
                BorderLeft = borders?.L ?? 0, BorderRight = borders?.R ?? 0,
                BorderTop = borders?.T ?? 0, BorderBottom = borders?.B ?? 0,
                DropShadow = borders?.Shadow ?? false, BackColor = borders?.BackColor,
                BorderWidthTwips = borders?.WidthTwips ?? 0, BorderColor = borders?.Color,
                CanGrow = canGrow,
                KeepTogether = keepTogether,
                MaxLines = maxLines,
                LineSpacing = lineSpacing,
                InterpretsHtml = interpretsHtml,
                Conditions = conditions,
                DateFormatsByOrder = dateFormatsByOrder,
                FormatsBySymbolType = formatsBySymbolType,
                CurrencySymbolType = numericFormat?.Symbol ?? 0,
                FixedSymbolBoxTwips = numberFormat is not null && numericFormat?.Symbol == 1 ? bounds.Width : 0,
                FormatAfterFirstSymbol = numberFormat is not null && numericFormat is { } own
                    ? FormatAfterFirstSymbol(own, usesMachineFormats) : null,
            };

        var field = new Model.Objects.FieldObject
        {
            Name = objectName,
            FieldName = name,
            TableName = tableName ?? string.Empty,
            SummaryFunction = summaryFunction,
            Bounds = bounds,
            Format = format
        };
        // The formula's text is read after the sections; it is put on the object then.
        if (dateOrderHook is { } h && section is not null)
            section.ObjectDateOrderHooks[field] = h;
        if (formatsBySymbolType is not null && numericHooks is { } sh && section is not null)
            section.ObjectCurrencySymbolHooks[field] = sh;
        if ((sizeHook ?? styleHook ?? topHook ?? bottomHook) is not null && section is not null)
            section.ObjectFontAndLineHooks[field] = new FontAndLineHooks(sizeHook, styleHook, topHook, bottomHook);
        return field;
    }

    // A summary field reference reads "<Function> of Table.Column"; because the split
    // in ExtractFieldRefFull happens at the first dot, the function prefix ends up at
    // the start of the table part (e.g. "Sum of Orders"). Observed prefixes: Sum,
    // Count, DistinctCount, Max, Min (plus Average/StdDev/Variance from the Crystal UI).
    // Non-English Crystal versions localize the prefix — unknown prefixes are ignored.
    //
    // Crystal's "Percentage of Total" summary is a *compound* prefix —
    // "Percentage of <Function> of Table.Column" (e.g. "Percentage of Sum of
    // Orders.Order_Amount") — so it's checked first and the inner function/table
    // chain is resolved recursively; the inner function itself is discarded (RDL
    // emission always divides by the DataSet-wide total, see AggregateFunction.Percentage).
    private static (AggregateFunction?, string) ParseSummaryPrefix(string tablePart)
    {
        const string percentPrefix = "Percentage of ";
        if (tablePart.StartsWith(percentPrefix, StringComparison.Ordinal))
        {
            var (_, remainder) = ParseSummaryPrefix(tablePart[percentPrefix.Length..]);
            return (AggregateFunction.Percentage, remainder);
        }

        int sep = tablePart.IndexOf(" of ", StringComparison.Ordinal);
        if (sep <= 0) return (null, tablePart);

        AggregateFunction? fn = tablePart[..sep] switch
        {
            "Sum" => AggregateFunction.Sum,
            "Count" => AggregateFunction.Count,
            "DistinctCount" or "Distinct Count" => AggregateFunction.DistinctCount,
            "Average" or "Avg" => AggregateFunction.Average,
            "Max" or "Maximum" => AggregateFunction.Maximum,
            "Min" or "Minimum" => AggregateFunction.Minimum,
            "StdDev" => AggregateFunction.StandardDeviation,
            "Variance" => AggregateFunction.Variance,
            _ => null
        };
        return fn is null ? (null, tablePart) : (fn, tablePart[(sep + 4)..]);
    }

    // PictureObject: tag-175 (wrapper containing nested 158), then a tag-189 OLE reference
    // whose Int32 BE at offset 0 is the index N of the "Embedding N" storage holding the
    // image bytes, then tag-176. Image data is resolved later when the OLE reader is in scope.
    private static Model.Objects.ReportObject? ParsePictureObject(List<TslvRecord> records, int start, out int nextIndex)
    {
        // Bounds/name are nested one level deeper than most object types: tag-175
        // wrapper -> tag-174 drawing header -> tag-158 (same 174->158 step ChartObject
        // uses one level further down from its own tag-179 layer). Reading tag-158
        // directly off the tag-175 wrapper misses it entirely, yielding an all-zero
        // (invisible) image.
        var wrapper = records[start];
        var inner174 = wrapper.ParseChildren().FirstOrDefault(c => c.Tag == 174);
        var bounds = inner174 is not null ? ExtractObjectBounds(inner174) : new ObjectBounds(0, 0, 0, 0);
        string name = inner174 is not null ? ExtractObjectName(inner174) : string.Empty;

        // Storages count from 0: ConsolidatedBalanceSheet's logo is "Embedding 0".
        int? embeddingIndex = null;
        nextIndex = start + 1;
        while (nextIndex < records.Count && records[nextIndex].Tag != TagPictureObjectEnd)
        {
            if (records[nextIndex].Tag == TagOleObjectRef && records[nextIndex].Data.Length >= 4)
                embeddingIndex = records[nextIndex].ReadInt32BE(0);
            nextIndex++;
        }
        if (nextIndex < records.Count) nextIndex++;

        if (embeddingIndex is null) return null;
        return new Model.Objects.ImageObject
        {
            Name = name,
            Source = Model.Objects.ImageSourceKind.Embedded,
            EmbeddingIndex = embeddingIndex.Value,
            Bounds = bounds
        };
    }

    // BlobFieldObject: tag-177 (wrapper containing nested 158 and the "Table.FieldName"
    // reference of the blob column), then tag-178. The image comes from the database at
    // render time, so only the field reference is captured.
    private static Model.Objects.ReportObject? ParseBlobFieldObject(List<TslvRecord> records, int start, out int nextIndex)
    {
        var wrapper = records[start];
        var bounds = ExtractObjectBounds(wrapper);
        string name = ExtractObjectName(wrapper);
        var (_, fieldRef) = ExtractFieldRefFull(wrapper);

        nextIndex = start + 1;
        while (nextIndex < records.Count && records[nextIndex].Tag != TagBlobFieldObjectEnd)
            nextIndex++;
        if (nextIndex < records.Count) nextIndex++;

        if (string.IsNullOrEmpty(fieldRef)) return null;
        return new Model.Objects.ImageObject
        {
            Name = name,
            Source = Model.Objects.ImageSourceKind.Database,
            FieldName = fieldRef,
            Bounds = bounds
        };
    }

    // SubreportObject: tag-163 wrapper. The nested tag-158 child gives bounds and the
    // subreport name; the Int32 BE immediately after the tag-158 block (8-byte header
    // + data) is the index N of the "Subdocument N" storage holding the inner report.
    private static Model.Objects.ReportObject? ParseSubreportObject(List<TslvRecord> records, int start, out int nextIndex)
    {
        var wrapper = records[start];
        var bounds = ExtractObjectBounds(wrapper);
        string name = ExtractObjectName(wrapper);

        int subdocIndex = 0;
        bool onDemand = false;
        string? caption = null;
        var ch158 = wrapper.ParseChildren().FirstOrDefault(r => r.Tag == TagReportObjectHeader);
        if (ch158 is not null)
        {
            // After the tag-158 child: the subdocument index (Int32), a 1 (Int16), the
            // on-demand flag (Int16), then the on-demand caption formula's name and the preview
            // tab's, each a length-prefixed string with a hook after it. Over the 2,324-file
            // corpus the Crystal runtime reports EnableOnDemand for exactly the 36 of 865
            // placed subreports whose flag is 1.
            int at = 8 + ch158.Data.Length;
            subdocIndex = wrapper.ReadInt32BE(at);
            onDemand = wrapper.ReadInt16BE(at + 6) == 1;
            if (onDemand && wrapper.ReadMutf8String(at + 8, out _) is { Length: > 1 } named && named[0] == '@')
                caption = named;
        }

        // The object's border, the frame Crystal draws around the subreport, is in the same
        // border record a text or field object carries. Its font is the caption's.
        (byte L, byte R, byte T, byte B, bool Shadow, string? BackColor, int WidthTwips, string? Color)? borders = null;
        ObjectFormat? font = null;
        string? foreColor = null;
        nextIndex = start + 1;
        // Each link is a record of its own: the id of the subreport's parameter it feeds (the
        // Int16 that follows the name block in that parameter's record, see ResolveSubreports),
        // then the parent's field as a length-prefixed string.
        var linkSources = new List<(int ParameterId, string ParentField)>();
        while (nextIndex < records.Count && records[nextIndex].Tag != TagSubreportObjectEnd)
        {
            if (records[nextIndex].Tag == TagSubreportLink && records[nextIndex].Data.Length > 6
                && records[nextIndex].ReadMutf8String(2, out _) is { Length: > 0 } parentField)
                linkSources.Add((records[nextIndex].ReadInt16BE(0) & 0xFFFF, parentField));
            else if (records[nextIndex].Tag == TagObjectBorder)
                borders ??= ExtractBorders(records[nextIndex]);
            else if (onDemand && records[nextIndex].Tag == TagFont)
                font ??= ExtractFontFormat(records[nextIndex]);
            else if (onDemand && records[nextIndex].Tag == TagFontColourProps)
                foreColor ??= ExtractForeColor(records[nextIndex]);
            nextIndex++;
        }
        if (nextIndex < records.Count) nextIndex++;

        if (subdocIndex <= 0) return null;
        // The wrapper's last Int16 is Suppress Blank Subreport: over the 2,324-file corpus it is
        // 0 or 1 in every placed subreport, and 1 in 137 of 902. Given no records, the Crystal
        // runtime prints nothing for a subreport with the 1 and the headings of one with the 0.
        bool suppressBlank = wrapper.Data.Length >= 2 && wrapper.ReadInt16BE(wrapper.Data.Length - 2) == 1;
        var format = (font ?? new ObjectFormat()) with { ForeColor = foreColor };
        var placed = new Model.Objects.SubreportObject
        {
            Name = name,
            SubreportName = name.Length > 0 ? name : $"Subreport{subdocIndex}",
            SubdocumentIndex = subdocIndex,
            OnDemand = onDemand,
            SuppressBlank = suppressBlank,
            OnDemandCaptionFormula = caption,
            Bounds = bounds,
            Format = borders is { } b
                ? format with
                {
                    BorderLeft = b.L, BorderRight = b.R, BorderTop = b.T, BorderBottom = b.B,
                    DropShadow = b.Shadow, BackColor = b.BackColor, BorderWidthTwips = b.WidthTwips,
                    BorderColor = b.Color,
                }
                : format
        };
        if (linkSources.Count > 0)
            s_linkSources.Add(placed, linkSources);
        return placed;
    }

    // A placed subreport's links as its record gives them, until its inner report is parsed
    // and the parameter each one feeds can be named (see ResolveSubreports).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        Model.Objects.SubreportObject, List<(int ParameterId, string ParentField)>> s_linkSources = new();

    // CrossTabObject: tag-185 wrapper (nested 158 gives bounds/name), then until tag-186:
    //   - tag-229 group records carrying the axis field ("Table.Column" at offset 0) and
    //     an axis marker string "Row #N Name" / "Column #N Name" further in the payload;
    //     records without a leading field reference are grand-total placeholders.
    //   - tag-161/162 cell objects wrapping a nested tag-159 whose field reference is
    //     either an axis placeholder ("Row #N Name") or a summary ("Sum of Table.Column").
    private static Model.Objects.ReportObject? ParseCrossTabObject(List<TslvRecord> records, int start, out int nextIndex,
        ReportBuilder? report = null)
    {
        var wrapper = records[start];
        var crossTab = new Model.Objects.CrossTabObject
        {
            Name = ExtractObjectName(wrapper),
            Bounds = ExtractObjectBounds(wrapper)
        };

        nextIndex = start + 1;
        while (nextIndex < records.Count && records[nextIndex].Tag != TagCrossTabObjectEnd)
        {
            var rec = records[nextIndex];
            if (rec.Tag == TagGroupCondition)
            {
                string? tableField = rec.ReadMutf8String(0, out _);
                // A formula axis is the formula's name alone: B1Budget's "@DataEntryCodeAndName"
                // rows and invoice aging's "@AgingBucket" were dropped, and the grid with them.
                bool formula = tableField?.StartsWith('@') == true;
                if (!string.IsNullOrEmpty(tableField) && (formula || tableField.Contains('.')))
                {
                    string column = formula ? tableField : tableField[(tableField.IndexOf('.') + 1)..];
                    string? axis = ScanStrings(rec).FirstOrDefault(s =>
                        s.StartsWith("Row #", StringComparison.Ordinal) ||
                        s.StartsWith("Column #", StringComparison.Ordinal));
                    if (axis is not null && axis.StartsWith("Row #", StringComparison.Ordinal))
                        crossTab.RowGroupFields.Add(column);
                    else if (axis is not null)
                        crossTab.ColumnGroupFields.Add(column);
                }
            }
            else if (rec.Tag == TagCrossTabCellStart)
            {
                var ch159 = rec.ParseChildren().FirstOrDefault(c => c.Tag == TagFieldObjectStart);
                if (ch159 is not null)
                {
                    var (fn, summarized) = CrossTabSummary(ch159);
                    if (fn is not null && summarized is not null)
                    {
                        var cell = new Model.Objects.CrossTabCell(summarized, fn.Value);
                        if (!crossTab.Cells.Contains(cell))   // the same cell repeats for total rows/columns
                            crossTab.Cells.Add(cell);
                    }
                }
                // skip the cell object's interior records
                while (nextIndex < records.Count && records[nextIndex].Tag != TagCrossTabCellEnd)
                    nextIndex++;
            }
            nextIndex++;
        }
        if (nextIndex < records.Count) nextIndex++;
        ReadCrossTabLayout(crossTab, records, start, nextIndex, report);

        return crossTab.RowGroupFields.Count > 0 || crossTab.ColumnGroupFields.Count > 0 || crossTab.Cells.Count > 0
            ? crossTab
            : null;
    }

    // A cross-tab cell's summary and the column or formula it summarizes. "Sum of
    // Table.Column" splits at its dot; "Sum of @formula" has none and comes back whole -
    // ConsolidatedBalanceSheet's four totals, and B1Budget's "@Difference". Null for a cell
    // that is not a summary, such as a "Row #1 Name" header.
    private static (AggregateFunction? Function, string? Column) CrossTabSummary(TslvRecord fieldObject)
    {
        var (table, column) = ExtractFieldRefFull(fieldObject);
        if (table is not null)
            return ParseSummaryPrefix(table).Item1 is { } fn && column is not null ? (fn, column) : (null, null);
        return column is not null && ParseSummaryPrefix(column) is ({ } f, var rest) && rest.StartsWith('@')
            ? (f, rest)
            : (null, null);
    }

    // ChartObject: tag-180 wrapper, bounds/name nested three levels deep (179 → 174 → 158,
    // one level deeper than every other object type), then flat sibling records until
    // tag-181. The chart's style, text, legend and gridlines are tag-289's
    // (ChartDefinitionDecoder); its text sizes and colours are in its template stream,
    // applied after parsing (ChartTemplateReader).
    //
    // Two distinct chart data-source modes exist:
    //   Field-bound: tag-289 holds the chart's title (first MUTF-8 string), bare category
    //     field name (second string), and an unqualified "<Function> of Column" series
    //     reference (third string, fallback only). tag-287, when present, holds the
    //     fully-qualified "<Function> of Table.Column" series reference and is preferred.
    //   On-change-of-group ("Detail Value Grid"): one or more flat tag-229 group-condition
    //     records — same record cross-tabs use for their row/column axes — each carrying a
    //     "Table.Column" field reference and an "@Detail Value Grid #N Order" marker string
    //     (distinguishing it from the report's own unrelated groups, which are marked
    //     "@Group #N Order" instead); these become the category axis levels, outermost
    //     first in document order. The series is an *unaggregated* per-row field or formula
    //     reference nested tag-127 → tag-126 (analogous to the tag-128 → tag-126 running-total
    //     chain, but without a function code — Crystal charts the raw detail value, not a
    //     summary). The reference is either "Table.Column" or "@FormulaName".
    private static Model.Objects.ReportObject? ParseChartObject(List<TslvRecord> records, int start,
        out int nextIndex, ReportBuilder? report = null)
    {
        var wrapper = records[start];
        var inner179 = wrapper.ParseChildren().FirstOrDefault(c => c.Tag == 179);
        var inner174 = inner179?.ParseChildren().FirstOrDefault(c => c.Tag == 174);
        var bounds = inner174 is not null ? ExtractObjectBounds(inner174) : new ObjectBounds(0, 0, 0, 0);
        string name = inner174 is not null ? ExtractObjectName(inner174) : string.Empty;

        string title = string.Empty;
        string fieldBoundCategory = string.Empty;
        var groupCategoryFields = new List<string>();
        var groupCategoryTables = new List<string>();
        var groupCategoryConditions = new List<GroupCondition>();
        var groupCategorySortOrders = new List<GroupSortOrder>();
        var groupCategorySortFormulas = new List<string?>();
        string seriesField = string.Empty, seriesTable = string.Empty;
        AggregateFunction seriesFunction = AggregateFunction.Sum;
        bool haveQualifiedSeries = false;
        ChartDefinitionDecoder.Definition? definition = null;
        int dataSource = -1, groupIndex = 0;

        nextIndex = start + 1;
        while (nextIndex < records.Count && records[nextIndex].Tag != TagChartObjectEnd)
        {
            var rec = records[nextIndex];
            // tag-284 byte[2] is not the chart type: it is the chart's data source (0 for
            // a chart over detail records, 1 over groups, 2 over a cross-tab - the runtime's
            // ChartDefinition.ChartType, renumbered). It was read as "pie": the public
            // corpus's sixteen group charts carry 1 there, and the runtime reports fourteen
            // of them as stacked bars, one as a pie and one as a doughnut. The style is
            // tag-289's.
            if (rec.Tag == TagChartTypeRecord && rec.Data.Length > 3)
            {
                dataSource = rec.Data[2];
                groupIndex = rec.Data[3];
            }
            else if (rec.Tag == TagChartSeriesFieldRecord)
            {
                string? qualified = ScanStrings(rec).FirstOrDefault(s => s.Contains(" of "));
                if (qualified is not null && ParseSummaryPrefix(qualified) is var (fn, remainder) && fn is not null)
                {
                    seriesFunction = fn.Value;
                    seriesField = FieldNaming.WithoutTable(remainder);
                    seriesTable = FieldNaming.Table(remainder);
                    haveQualifiedSeries = true;
                }
            }
            else if (rec.Tag == TagChartDefinitionRecord)
            {
                // On-change-of-group charts (tag-229 already seen by this point in
                // document order) put only a redundant axis-label string here when no
                // custom title was set — not a real title — so a lone string is treated
                // as a title only in field-bound mode or when a second string confirms
                // the first one really is a title (as in the two-string case).
                definition = ChartDefinitionDecoder.Decode(rec);
                var strings = ScanStrings(rec).ToList();
                if (definition is not null)
                    title = definition.Title;
                else if (strings.Count > 1 || (strings.Count > 0 && groupCategoryFields.Count == 0))
                    title = strings[0];
                if (strings.Count > 1) fieldBoundCategory = strings[1];
                if (!haveQualifiedSeries && strings.Count > 2 &&
                    ParseSummaryPrefix(strings[2]) is var (fn2, remainder2) && fn2 is not null)
                {
                    seriesFunction = fn2.Value;
                    seriesField = remainder2;
                    seriesTable = string.Empty;
                }
            }
            else if (rec.Tag == TagGroupCondition)
            {
                string? tableField = rec.ReadMutf8String(0, out int nc);
                bool isChartAxis = ScanStrings(rec).Any(s => s.Contains("Detail Value Grid"));
                if (isChartAxis && !string.IsNullOrEmpty(tableField) && FieldNaming.TableStop(tableField) is >= 0 and var dot)
                {
                    string field = tableField[(dot + 1)..];
                    groupCategoryFields.Add(field);
                    groupCategoryTables.Add(tableField[..dot]);
                    // The chart's own "on change of", laid out as a report group's (see
                    // ExtractGroups): on a date, the interval it charts by. parking__chart_stock
                    // charts weeks of orders, not each order.
                    groupCategoryConditions.Add(report is not null && IsDateGroupField(report, tableField[..dot], field)
                        && nc + 3 < rec.Data.Length
                        ? DateInterval(rec.Data[nc + 3])
                        : GroupCondition.EachValue);
                    // Its order too is stored as a report group's is, and can be a formula
                    // in the same way ("Use a Formula as Group Sort Order").
                    GroupSortOrder order = (nc + 4 < rec.Data.Length ? rec.Data[nc + 4] : 0) switch
                    {
                        1 => GroupSortOrder.Descending,
                        2 => GroupSortOrder.OriginalOrder,
                        3 => GroupSortOrder.Specified,
                        _ => GroupSortOrder.Ascending
                    };
                    string? orderFormula = report is not null && GroupSortFormulaOrdinal(rec) is { } ordinal
                        && ordinal < report.FormulasByOrdinal.Count && report.FormulasByOrdinal[ordinal] is { } formula
                            ? formula.Text
                            : null;
                    if (ConstantSortOrder(orderFormula) is { } formulaOrder)
                        order = formulaOrder;
                    groupCategorySortOrders.Add(order);
                    groupCategorySortFormulas.Add(orderFormula);
                }
            }
            else if (rec.Tag == TagChartDetailFieldDef && !haveQualifiedSeries)
            {
                // The series can be a plain "Table.Column" field or an "@FormulaName"
                // reference to a calculated field (e.g. "@amt pos").
                var ch126 = rec.ParseChildren().FirstOrDefault(c => c.Tag == 126);
                string? fieldRef = ch126 is not null
                    ? ScanStrings(ch126).FirstOrDefault(s => s.Contains('.') || s.StartsWith('@'))
                    : null;
                if (fieldRef is not null)
                {
                    if (fieldRef.StartsWith('@'))
                    {
                        seriesField = fieldRef[1..];
                        seriesTable = string.Empty;
                    }
                    else
                    {
                        int dot = fieldRef.IndexOf('.');
                        seriesField = dot > 0 ? fieldRef[(dot + 1)..] : fieldRef;
                        seriesTable = dot > 0 ? fieldRef[..dot] : string.Empty;
                    }
                }
            }
            nextIndex++;
        }
        if (nextIndex < records.Count) nextIndex++;

        // A chart's category has to be a field this report actually has. ScanStrings
        // brute-forces every MUTF-8 string out of the definition record, and that record
        // ends with the chart's font block - eight or more names like "Arial" or
        // "MS Shell Dlg". A chart that carries no category string of its own (a Gantt, or
        // one grouped by an on-change-of field) leaves those fonts as the only strings
        // after the title, so strings[1] was a typeface: the converter emitted
        // Fields!MS_Shell_Dlg.Value and a ChartCategory_MS_Shell_Dlg grouping, which the
        // engine rejects outright - "Field 'MS_Shell_Dlg' not found", and five reports in
        // one corpus family then collided on the duplicate grouping name. Asking the
        // report what its fields are separates the two cases without having to know which
        // typefaces exist.
        if (fieldBoundCategory.Length > 0 && !IsKnownFieldName(fieldBoundCategory, report))
            fieldBoundCategory = string.Empty;

        var categoryFields = groupCategoryFields.Count > 0
            ? groupCategoryFields
            : fieldBoundCategory.Length > 0 ? [fieldBoundCategory] : [];
        var categoryTables = groupCategoryTables;

        // A chart over the report's groups (tag-284 byte[2] = 1) charts one of those groups,
        // and its group-by is that group's field: the runtime's ConditionFields for each such
        // chart in the corpora is the report's own group field. The definition record only
        // repeats it as the group-axis title, which a chart with its axis titles turned off
        // leaves empty - thirteen charts in the third-party corpus were dropped for that.
        // Byte[3] is taken as the group's index; it, and the runtime's ChartGroupIndex, are 0
        // for every chart seen.
        if (categoryFields.Count == 0 && dataSource == 1 && report is not null
            && groupIndex < report.Groups.Count && report.Groups[groupIndex].FieldName.Length > 0)
        {
            categoryFields = [report.Groups[groupIndex].FieldName];
            categoryTables = [report.Groups[groupIndex].TableName];
        }

        if (categoryFields.Count == 0 || seriesField.Length == 0)
            return null;   // not enough to build a usable chart

        var (kind, stacking) = definition is not null
            ? ChartDefinitionDecoder.MapStyle(definition.StyleType, definition.Subtype)
            : (Model.Objects.ChartKind.Column, Model.Objects.ChartStacking.None);
        return new Model.Objects.ChartObject
        {
            Name = name,
            Bounds = bounds,
            DepthEffect = definition is { } d && ChartDefinitionDecoder.IsInDepth(d.StyleType, d.Subtype),
            TwoValueAxes = definition is { } twoAxes && ChartDefinitionDecoder.HasTwoValueAxes(twoAxes.StyleType, twoAxes.Subtype),
            Title = title,
            Kind = kind,
            Stacking = stacking,
            CategoryFields = categoryFields,
            CategoryTables = categoryTables,
            CategoryConditions = ReferenceEquals(categoryFields, groupCategoryFields) ? groupCategoryConditions : [],
            CategorySortOrders = ReferenceEquals(categoryFields, groupCategoryFields) ? groupCategorySortOrders : [],
            CategorySortOrderFormulas = ReferenceEquals(categoryFields, groupCategoryFields) ? groupCategorySortFormulas : [],
            SeriesField = seriesField,
            SeriesTable = seriesTable,
            SeriesFunction = seriesFunction,
            // The template streams are numbered in the order of every tag-180 in this
            // Contents stream, including charts this parser could not use.
            ChartIndex = records.Take(start).Count(r => r.Tag == TagChartObjectStart),
            CategoryAxisTitle = definition?.GroupTitle ?? string.Empty,
            ValueAxisTitle = definition?.DataTitle ?? string.Empty,
            ShowLegend = definition?.ShowLegend ?? false,
            LegendPosition = definition?.LegendPosition ?? Model.Objects.ChartLegendPosition.Right,
            CategoryAxisGridLines = definition?.GroupGridLines ?? false,
            ValueAxisGridLines = definition?.DataGridLines ?? false,
            TitleFont = definition?.TitleFont ?? new(),
            CategoryAxisTitleFont = definition?.GroupTitleFont ?? new(),
            ValueAxisTitleFont = definition?.DataTitleFont ?? new(),
            LegendFont = definition?.LegendFont ?? new(),
            DataPoints = definition?.DataPoints ?? Model.Objects.ChartDataPoints.None,
            DataPointFormat = definition?.DataPointFormat,
            CategoryLabelFont = definition?.GroupLabelFont ?? new(),
            ValueLabelFont = definition?.DataLabelFont ?? new()
        };
    }

    /// <summary>
    /// Whether a name is one of the report's own fields, by the spellings Crystal uses for a
    /// chart's group-by: the bare column, the "TableName ColumnName" display form a
    /// table-qualified field is stored under, or a formula field's name. Used to tell a real
    /// category apart from a string that merely happens to sit in the same record.
    /// </summary>
    private static bool IsKnownFieldName(string name, ReportBuilder? report)
    {
        if (report is null) return true;   // nothing to check against; keep prior behaviour

        // The parser stores field names as the file spells them, so normalise only the two
        // decorations a reference can carry: a formula's "@" and a "Table." qualifier.
        string n = FieldNaming.WithoutTable(name).TrimStart('@');

        foreach (var f in report.Fields.OfType<DatabaseField>())
        {
            if (f.ColumnName.Length == 0) continue;
            if (string.Equals(f.ColumnName, n, StringComparison.OrdinalIgnoreCase)) return true;
            if (f.TableName.Length > 0 &&
                string.Equals($"{f.TableName} {f.ColumnName}", n, StringComparison.OrdinalIgnoreCase))
                return true;
            // Crystal stores a chart's group-by under its display name, which for a
            // table-qualified field is "TableName ColumnName" with a space -
            // Top3-Employee-Sales stores "Employee Last Name" for the column "Last Name".
            // Matching on the qualified pair alone is not enough, because TableName is not
            // always populated by the time a chart is parsed, so the suffix is checked too.
            // A typeface does not end in one of the report's own column names.
            if (n.Length > f.ColumnName.Length
                && n.EndsWith(f.ColumnName, StringComparison.OrdinalIgnoreCase)
                && n[n.Length - f.ColumnName.Length - 1] == ' ')
                return true;
        }
        return report.Fields.OfType<FormulaField>()
            .Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase));
    }

    // All MUTF-8 strings locatable in a record's decoded payload (brute-force offsets).
    private static IEnumerable<string> ScanStrings(TslvRecord rec)
    {
        for (int offset = 0; offset + 8 < rec.Data.Length; offset++)
        {
            string? s = rec.ReadMutf8String(offset, out int consumed);
            if (consumed > 0 && !string.IsNullOrEmpty(s) && s.Length >= 3 && s.All(c => c >= 0x20 && c < 0x7F))
                yield return s;
        }
    }

    /// <summary>Sniff the MIME type of raw image bytes; null when the format is unrecognized.</summary>
    private static string? SniffImageMime(byte[] data) => data switch
    {
        [0x42, 0x4D, ..] => "image/bmp",
        [0x89, 0x50, 0x4E, 0x47, ..] => "image/png",
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x47, 0x49, 0x46, 0x38, ..] => "image/gif",
        _ => null
    };


    // Resolve embedded picture objects against their "Embedding N/CONTENTS" OLE streams.
    // storagePrefix is "" for the root report and "Subdocument N/" inside subreports.
    private static void ResolveEmbeddedImages(OleReader ole, ReportBuilder report, List<string> warnings,
        string storagePrefix = "")
    {
        foreach (var img in report.Sections
                     .SelectMany(s => s.Objects)
                     .OfType<Model.Objects.ImageObject>()
                     .Where(i => i.Source == Model.Objects.ImageSourceKind.Embedded))
        {
            byte[]? bytes = null;
            int wmfOffset = 0;
            try
            {
                bytes = ole.ReadStreamAt($"{storagePrefix}Embedding {img.EmbeddingIndex}/CONTENTS");
            }
            catch
            {
                // Non-picture OLE embeddings (packages) have no CONTENTS; their
                // \x02OlePres000 presentation stream holds a WMF after a small header.
                try
                {
                    byte[] pres = ole.ReadStreamAt($"{storagePrefix}Embedding {img.EmbeddingIndex}/\x02OlePres000");
                    int found = WmfRasterizer.FindMetafileOffset(pres);
                    if (found >= 0) { bytes = pres; wmfOffset = found; }
                }
                catch { /* fall through to the warning below */ }
            }

            if (bytes is null)
            {
                warnings.Add($"Embedded object {img.EmbeddingIndex} has no CONTENTS or presentation image stream — image skipped.");
                continue;
            }

            string? mime = SniffImageMime(bytes);
            if (mime is not null)
            {
                img.ImageData = bytes;
                img.MimeType = mime;
                continue;
            }

            int metafileOffset = wmfOffset > 0 ? wmfOffset : WmfRasterizer.FindMetafileOffset(bytes);
            if (metafileOffset >= 0)
            {
                byte[]? png = WmfRasterizer.TryRasterizeToPng(bytes, metafileOffset, wmfOffset > 0, out bool clearGround);
                if (png is not null)
                {
                    img.ImageData = png;
                    img.MimeType = "image/png";
                    img.HasClearGround = clearGround;
                    continue;
                }
                warnings.Add($"Embedded image {img.EmbeddingIndex} is a WMF/EMF metafile that could not be rasterized — image skipped.");
                continue;
            }

            warnings.Add($"Embedded image {img.EmbeddingIndex} has an unrecognized format — image skipped.");
        }
    }

    // Parse each subreport object's "Subdocument N/Contents" stream into a nested
    // ReportDefinition. Subreports can themselves contain images and subreports;
    // recursion is capped defensively.
    private static void ResolveSubreports(OleReader ole, ReportBuilder report, List<string> warnings,
        string storagePrefix = "", int depth = 0)
    {
        foreach (var sub in report.Sections
                     .SelectMany(s => s.Objects)
                     .OfType<Model.Objects.SubreportObject>())
        {
            if (depth >= 3)
            {
                warnings.Add($"Subreport '{sub.SubreportName}': nesting deeper than 3 levels — skipped.");
                continue;
            }

            string innerPrefix = $"{storagePrefix}Subdocument {sub.SubdocumentIndex}/";
            try
            {
                byte[] contents = ole.ReadStreamAt($"{innerPrefix}Contents");
                byte[] inflated = ContentDecryptor.Decrypt(contents);
                var innerRecords = TslvReader.ReadAll(inflated);
                var innerBuilder = BuildReport(innerRecords, warnings);
                // The subreport's own report name: a MUTF-8 string at offset 7 of its first
                // record (tag 100), empty in a main report. It is what the Crystal runtime
                // calls the subreport, and differs from the placed object's name in every
                // corpus subreport ("CanadaOrders.rpt" against "Subreport1").
                if (innerRecords.Count > 0 && innerRecords[0].Tag == 100
                    && innerRecords[0].ReadMutf8String(7, out _) is { Length: > 0 } reportName)
                    sub.ReportName = reportName;
                // A link names the parameter it feeds by an id, the Int16 after the name block
                // (tag 113) of that parameter's record. An invoice links its customer code to a
                // parameter its author named, which no "Pm-" name gives away.
                if (s_linkSources.TryGetValue(sub, out var linkSources))
                    foreach (var rec in innerRecords.Where(r => r.Tag == TagParamFieldDef))
                    {
                        var nameBlock = rec.ParseChildren().FirstOrDefault(c => c.Tag == 113);
                        if (nameBlock?.ReadMutf8String(0, out _) is not { Length: > 0 } parameter
                            || rec.Data.Length < 8 + nameBlock.Data.Length + 2)
                            continue;
                        int id = rec.ReadInt16BE(8 + nameBlock.Data.Length) & 0xFFFF;
                        foreach (var link in linkSources.Where(l => l.ParameterId == id))
                            sub.Links.TryAdd(parameter, link.ParentField);
                    }
                // A subreport's storage carries its own QESession, with its own tables and links.
                if (ole.HasStreamAt($"{innerPrefix}QESession")
                    && new QeSessionParser().Parse(ole.ReadStreamAt($"{innerPrefix}QESession")).DependencyGraph is { } innerGraph)
                    ApplyDependencyGraph(innerBuilder, innerGraph, warnings);
                ResolveEmbeddedImages(ole, innerBuilder, warnings, innerPrefix);
                ChartTemplateReader.Apply(ole, innerPrefix,
                    innerBuilder.Sections.SelectMany(s => s.Objects).OfType<Model.Objects.ChartObject>(), warnings);
                ResolveSubreports(ole, innerBuilder, warnings, innerPrefix, depth + 1);
                if (string.IsNullOrEmpty(innerBuilder.ReportTitle))
                    innerBuilder.ReportTitle = sub.SubreportName;
                sub.Report = innerBuilder.ToModel();
            }
            catch (Exception ex)
            {
                warnings.Add($"Subreport '{sub.SubreportName}': failed to parse 'Subdocument {sub.SubdocumentIndex}' — {ex.Message}");
            }
        }
    }

    // Scan the tag-159 wrapper's decoded payload for a "Table.FieldName" MUTF-8 string.
    // Returns (tableName, columnName) — tableName may be null for special/formula fields.
    // Falls back to (null, displayName) for the first meaningful non-dot string.
    internal static (string? Table, string? Column) ExtractFieldRefFull(TslvRecord wrapper)
    {
        var data = wrapper.Data;
        string? fallback = null;
        for (int offset = 16; offset + 8 < data.Length; offset++)
        {
            string? s = wrapper.ReadMutf8String(offset, out int nc);
            if (nc <= 0 || string.IsNullOrEmpty(s)) continue;
            int stop = s.IndexOf('.');
            if (stop > 0 && stop < s.Length - 1 && s.Length >= 5)
                return FieldNaming.TableStop(s) < 0 ? (null, s) : (s[..stop], s[(stop + 1)..]);
            // A reference to a formula, parameter, running total or SQL expression carries its
            // prefix, so it is taken however short: boyum__BOM's "@Qty" and "@UoM" printed
            // "[Qty1]" and "[UoM1]", their objects' names, when only five characters and up were.
            bool prefixed = s.Length >= 2 && s[0] is '@' or '?' or '#' or '%';
            if (fallback is null && (s.Length >= 5 || prefixed) && s.All(c => c >= 32 && c < 127))
                fallback = s;
        }
        return (null, fallback);
    }

    private static string? ExtractFieldRef(TslvRecord wrapper) =>
        ExtractFieldRefFull(wrapper).Column;

    // A text object read from its records, the tag-165 wrapper first, for tests.
    internal static Model.Objects.TextObject? TextObjectFrom(List<TslvRecord> records) =>
        ParseTextObject(records, 0, out _) as Model.Objects.TextObject;

    internal static Model.Objects.ReportObject? ParseTextObject(List<TslvRecord> records, int start, out int nextIndex)
    {
        // TextObject: tag-165 (wrapper containing nested 158), then text paragraph records, then tag-166
        var wrapper = records[start];
        var bounds = ExtractObjectBounds(wrapper);

        // Text content comes from tag-194 (static text) and tag-196 (field reference) records
        // in the flat stream between the 165 wrapper and the 166 end tag.
        // tag-192 = paragraph start; tag-195 = text-section end (no content).
        var text = new System.Text.StringBuilder();
        nextIndex = start + 1;
        Model.Objects.ObjectFormat format = new();
        string? foreColor = null;
        (byte L, byte R, byte T, byte B, bool Shadow, string? BackColor, int WidthTwips, string? Color)? borders = null;
        HorizontalAlignment hAlign = HorizontalAlignment.Default;
        VerticalAlignment vAlign = VerticalAlignment.Top;
        int rotation = 0;
        // The alignment of the first paragraph that prints anything. An empty first paragraph's
        // own alignment does not show: an invoice's closing message, typed after an empty
        // paragraph set at the left, prints centred in Crystal as its own paragraphs are.
        HorizontalAlignment? paragraphAlign = null, firstAlign = null, currentAlign = null;
        var paragraphs = new List<Model.Objects.TextParagraph>();
        bool paragraphSeen = false;
        double? lineSpacing = null;
        bool canGrow = false, keepTogether = true;
        var conditions = new List<ConditionalFormat>();
        // A field embedded in the text carries its own format records between its tag-196
        // and tag-197, as a placed field does: a notice's "On {?Sale Date}" is
        // set to print "January 01, 2024".
        var fieldFormats = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? embedded = null, embeddedDate = null;
        bool embeddedMachine = false;
        // Its time and what a date and time prints of the two: the same notice's "at {?Sale Date}"
        // is set to print the time alone, "9:00 am".
        var fieldTimes = new Dictionary<string, Model.Objects.EmbeddedTime>(StringComparer.OrdinalIgnoreCase);
        string? embeddedClock = null;
        (string Am, string Pm)? embeddedDesignators = null;
        (int Order, string Separator)? embeddedJoin = null;
        // Its number formats too, the first for a Currency value and the second for any other
        // number, as a placed field's: a certificate's "owing in the amount of ${@total}"
        // prints "$5,096.00".
        var numberFormats = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        // What is in braces in the typed text itself is no field: a letter with "{@Pay By}" typed
        // into it prints that, though the report has a formula of the name.
        var typedText = new System.Text.StringBuilder();
        var embeddedNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        NumericFormatRecord? embeddedCurrency = null, embeddedNumber = null;
        // Each static or field section carries its own font after its text, so the pieces
        // are kept with theirs; a paragraph's break goes at the start of the piece after it.
        var pieces = new List<(System.Text.StringBuilder Text, Model.Objects.ObjectFormat? Font)>();
        // The colour of each of the pieces, by its place among them.
        var pieceColors = new Dictionary<int, string?>();
        string breaks = string.Empty;
        while (nextIndex < records.Count && records[nextIndex].Tag != TagTextObjectEnd)
        {
            if (embedded is not null)
            {
                if (records[nextIndex].Tag == TagCommonFormat)
                    embeddedMachine |= ExtractUsesMachineFormats(records[nextIndex]);
                else if (records[nextIndex].Tag == TagDateFormat)
                    embeddedDate ??= ExtractDateFormat(records[nextIndex]);
                else if (records[nextIndex].Tag == TagTimeFormat && embeddedClock is null)
                    embeddedClock = ExtractTimeFormat(records[nextIndex], out embeddedDesignators);
                else if (records[nextIndex].Tag == TagDateTimeFormat)
                    embeddedJoin ??= ExtractDateTimeJoin(records[nextIndex]);
                else if (records[nextIndex].Tag == TagNumericFormat
                         && ExtractNumericFormat(records[nextIndex]) is { } numeric)
                {
                    embeddedCurrency ??= numeric;
                    embeddedNumber = numeric;
                }
                else if (records[nextIndex].Tag == TagTextFieldSectionEnd)
                {
                    // Each time a field is in the text it has its own: a letter "for the year 0" and
                    // "not later than June 30, 0.00" holds the one parameter twice.
                    string key = Model.Objects.TextObject.FormatKey(embedded, embeddedNames.GetValueOrDefault(embedded));
                    if (embeddedDate is not null && !embeddedMachine)
                        fieldFormats[key] = embeddedDate;
                    // The machine's clock is a placed Print Time's (see SpecialTimeFormat), its
                    // designators the English ones.
                    var (am, pm) = !embeddedMachine && embeddedDesignators is { } own ? own : ("AM", "PM");
                    if ((embeddedMachine ? MachineClock : embeddedClock) is { } clock && embeddedJoin is var (order, separator))
                        fieldTimes[key] = new(clock, am, pm, order, separator, embeddedMachine);
                    if (embeddedNumber is { } number)
                        numberFormats[key] = (BuildNumericFormat(embeddedCurrency!.Value, embeddedMachine),
                            BuildNumericFormat(number, embeddedMachine));
                    (embedded, embeddedCurrency, embeddedNumber) = (null, null, null);
                }
            }
            if (records[nextIndex].Tag == TagConditionalFormat
                && ExtractConditionalFormat(records[nextIndex]) is { } cf)
                conditions.Add(cf);
            if (records[nextIndex].Tag == TagFont)
            {
                format = ExtractFontFormat(records[nextIndex]);
                if (pieces.Count > 0 && pieces[^1].Font is null)
                    pieces[^1] = (pieces[^1].Text, format);
            }
            else if (records[nextIndex].Tag == TagFontColourProps)
            {
                foreColor = ExtractForeColor(records[nextIndex]);
                if (pieces.Count > 0)
                    pieceColors.TryAdd(pieces.Count - 1, foreColor);
            }
            else if (records[nextIndex].Tag == TagObjectBorder)
                borders ??= ExtractBorders(records[nextIndex]);
            else if (records[nextIndex].Tag == TagObjectProps)
            {
                (hAlign, canGrow, keepTogether) = ExtractObjectProps(records[nextIndex]);
                vAlign = ExtractVerticalAlignment(records[nextIndex]);
                rotation = ExtractTextRotation(records[nextIndex]);
            }
            else if (records[nextIndex].Tag == TagTextParagraph)
            {
                currentAlign = ExtractParagraphAlignment(records[nextIndex]);
                firstAlign ??= currentAlign;
                lineSpacing ??= ExtractParagraphLineSpacing(records[nextIndex]);
                // Each paragraph after the first starts a new line. They were run together,
                // so a two-paragraph label - a heading and its text, an address over two
                // lines - printed as one line with the second glued to the end of the first.
                // Empty paragraphs before the text are lines too: Crystal prints a column of
                // names typed after three empty lines three lines down its box, where they
                // printed from its top.
                if (paragraphSeen)
                {
                    text.Append('\n');
                    breaks += "\n";
                }
                paragraphSeen = true;
                var (leftIndent, rightIndent, firstIndent) = ExtractParagraphIndents(records[nextIndex]);
                paragraphs.Add(new(text.Length, ExtractParagraphAlignment(records[nextIndex]) ?? HorizontalAlignment.Default)
                {
                    LeftIndentTwips = leftIndent, RightIndentTwips = rightIndent, FirstLineIndentTwips = firstIndent,
                    // NaN until the text's own spacing is known: see below.
                    LineSpacing = ExtractParagraphLineSpacing(records[nextIndex]) ?? double.NaN,
                });
            }
            else if (records[nextIndex].Tag == TagTextStaticSection)
            {
                var s = records[nextIndex].ReadMutf8String(0, out _);
                // Tabs are kept: the engine puts each on the next half-inch stop, as Crystal
                // does. A run can be nothing else - the wizard header's "\t\t" between
                // "{Print Date}" and "Last modified:" - and dropping them ran the two together.
                if (!string.IsNullOrEmpty(s))
                {
                    text.Append(s.TrimEnd('\n', '\r'));
                    typedText.Append(s);
                }
                if (!string.IsNullOrWhiteSpace(s))
                    paragraphAlign ??= currentAlign;
                pieces.Add((new System.Text.StringBuilder(breaks + (s ?? string.Empty).TrimEnd('\n', '\r')), null));
                breaks = string.Empty;
            }
            else if (records[nextIndex].Tag == TagTextFieldSection)
            {
                var s = records[nextIndex].ReadMutf8String(0, out _);
                if (!string.IsNullOrEmpty(s))
                {
                    text.Append($"{{{s}}}");
                    typedText.Append('\n');
                    embeddedNames[s] = embeddedNames.GetValueOrDefault(s) + 1;
                    paragraphAlign ??= currentAlign;
                }
                pieces.Add((new System.Text.StringBuilder(breaks + (string.IsNullOrEmpty(s) ? string.Empty : $"{{{s}}}")), null));
                breaks = string.Empty;
                (embedded, embeddedDate, embeddedMachine) = (s, null, false);
                (embeddedClock, embeddedDesignators, embeddedJoin) = (null, null, null);
            }
            nextIndex++;
        }
        if (nextIndex < records.Count) nextIndex++;
        // Empty paragraphs at the end print nothing, and their font is not the text's: a column
        // label "Year" in 12pt typed with a final Enter in 8pt prints in 12pt in Crystal, and
        // taken from the last font record it printed in 8pt. Paragraphs of only tabs and spaces
        // print nothing either: a certificate's paragraphs in 10pt, ending in a line of tabs in
        // 12pt, printed all in 12pt. Only where the text is all in that one font; text in
        // several is drawn in the last run's (see TextRun).
        int lastText = pieces.FindLastIndex(p => !string.IsNullOrWhiteSpace(p.Text.ToString()));
        if (lastText >= 0 && lastText < pieces.Count - 1 && pieces[lastText].Font is { } textFont
            && pieces.Take(lastText + 1).Where(p => !string.IsNullOrWhiteSpace(p.Text.ToString()))
                .All(p => p.Font is null || (p.Font.FontName, p.Font.FontSize, p.Font.Bold, p.Font.Italic, p.Font.Underline)
                    == (textFont.FontName, textFont.FontSize, textFont.Bold, textFont.Italic, textFont.Underline)))
            format = format with
            {
                FontName = textFont.FontName, FontSize = textFont.FontSize, Bold = textFont.Bold,
                Italic = textFont.Italic, Underline = textFont.Underline,
            };
        // Text in one font and size whose runs differ only in bold, italic or underline is set in
        // that font and size too: a notice's paragraph in 14pt Arial, with its service and contact
        // in bold, ended in an empty paragraph in 10pt and printed all in 10pt. Only the family and
        // size: a letter in 10pt whose longest run is in bold printed all of it in bold.
        else if (lastText >= 0 && lastText < pieces.Count - 1 && TextPiecesFont(pieces, lastText) is { } sharedFont
                 && (!string.Equals(sharedFont.FontName, format.FontName, StringComparison.OrdinalIgnoreCase)
                     || sharedFont.FontSize != format.FontSize))
            format = format with { FontName = sharedFont.FontName, FontSize = sharedFont.FontSize };
        // Nor is their colour the text's: a grey address typed with a final Enter in black
        // prints grey in Crystal, and in the last record's colour it printed black. Only where
        // the text that prints is all in one colour.
        if (lastText >= 0 && lastText < pieces.Count - 1 && pieceColors.TryGetValue(lastText, out var textColor)
            && Enumerable.Range(0, lastText).Where(i => !string.IsNullOrWhiteSpace(pieces[i].Text.ToString()))
                .All(i => pieceColors.TryGetValue(i, out var color) && color == textColor))
            foreColor = textColor;
        // The paragraph wins outright, not merely when the object-level record is unset.
        // Where the two are both set and disagree, the real engine renders the
        // paragraph's alignment.
        hAlign = paragraphAlign ?? firstAlign ?? hAlign;
        if (foreColor != null || hAlign != HorizontalAlignment.Default || vAlign != VerticalAlignment.Top || rotation != 0 || borders is not null
            || conditions.Count > 0 || canGrow || !keepTogether || lineSpacing is not null and not 1.0)
            format = new ObjectFormat
            {
                FontName = format.FontName, FontSize = format.FontSize, Bold = format.Bold,
                Italic = format.Italic, Underline = format.Underline, ForeColor = foreColor,
                HAlign = hAlign, VAlign = vAlign, TextRotation = rotation,
                BorderLeft = borders?.L ?? 0, BorderRight = borders?.R ?? 0,
                BorderTop = borders?.T ?? 0, BorderBottom = borders?.B ?? 0,
                DropShadow = borders?.Shadow ?? false, BackColor = borders?.BackColor,
                BorderWidthTwips = borders?.WidthTwips ?? 0, BorderColor = borders?.Color,
                CanGrow = canGrow,
                KeepTogether = keepTogether,
                MaxLines = canGrow ? ExtractTextMaxLines(wrapper) : 0,
                Conditions = conditions,
                LineSpacing = lineSpacing ?? 1.0,
            };

        // A label typed with a final Enter ends in an empty paragraph. Kept, it became a blank
        // last line that a growing or bottom-aligned label made room for.
        int emptyLinesAfter = 0;
        while (text.Length > 0 && text[^1] == '\n')
        {
            text.Length--;
            emptyLinesAfter++;
        }
        var runs = TextRuns(pieces, text.Length);
        // A paragraph whose record holds no spacing is spaced as the text is, not taken as single
        // and set apart from paragraphs spaced otherwise.
        paragraphs = paragraphs
            .Select(p => double.IsNaN(p.LineSpacing) ? p with { LineSpacing = lineSpacing ?? 1.0 } : p)
            .ToList();
        paragraphs = ParagraphsAlignedApart(paragraphs, text.ToString());

        string name = ExtractObjectName(wrapper);
        // An empty text object prints nothing, as Crystal's does. It printed its own name, as a
        // placeholder for text not read: a certificate's empty Text31 over the signature line
        // printed "Text31". Of the 54 that came out as their names in the public reports and
        // a hundred private ones, the runtime reads 52 as empty and 2 as text that is the name.
        return new Model.Objects.TextObject
        {
            Name = name, Text = text.ToString(), Bounds = bounds,
            Format = format with
            {
                IsTextObject = true, MainRun = runs.MaxBy(r => r.Text.Length),
                SuppressIfDuplicated = ExtractTextSuppressIfDuplicated(wrapper),
            },
            FieldFormats = fieldFormats, FieldTimes = fieldTimes, FieldNumberFormats = numberFormats, Runs = runs,
            Paragraphs = paragraphs, EmptyLinesAfter = emptyLinesAfter,
            TypedBraces = [.. Regex.Matches(typedText.ToString(), @"\{([^{}\n]+)\}").Select(m => m.Groups[1].Value)
                .Where(typed => !embeddedNames.ContainsKey(typed)).Distinct(StringComparer.OrdinalIgnoreCase)],
        };
    }

    // A text object's paragraphs, when those that print anything are not all aligned alike
    // (left and unset are alike), one of them is indented, or they are not all spaced alike;
    // none otherwise. Paragraphs past the end of the text, the empty ones its last line breaks
    // were taken off with, are dropped.
    private static List<Model.Objects.TextParagraph> ParagraphsAlignedApart(
        List<Model.Objects.TextParagraph> paragraphs, string text)
    {
        paragraphs = paragraphs.Where(p => p.Start <= text.Length).ToList();
        var printing = paragraphs
            .Where((p, i) => !string.IsNullOrWhiteSpace(
                text[p.Start..(i + 1 < paragraphs.Count ? paragraphs[i + 1].Start : text.Length)]))
            .ToList();
        return printing.Any(p => p.Indented)
            || printing.Select(p => p.Alignment == HorizontalAlignment.Default ? HorizontalAlignment.Left : p.Alignment)
                .Distinct().Count() > 1
            || printing.Select(p => p.LineSpacing).Distinct().Count() > 1
            ? paragraphs : [];
    }

    // The font the text up to and including pieces[lastText] is set in, when every piece of it
    // that prints is in one family and size, whatever their bold, italic or underline: that
    // family and size, in the style of its longest piece. A piece without a font record of its
    // own is in the font before it. Null when the text is in more than one family or size.
    private static Model.Objects.ObjectFormat? TextPiecesFont(
        List<(System.Text.StringBuilder Text, Model.Objects.ObjectFormat? Font)> pieces, int lastText)
    {
        Model.Objects.ObjectFormat? current = null, longest = null;
        int longestLength = -1;
        for (int i = 0; i <= lastText; i++)
        {
            current = pieces[i].Font ?? current;
            string piece = pieces[i].Text.ToString();
            if (string.IsNullOrWhiteSpace(piece))
                continue;
            if (current is null)
                return null;
            if (longest is not null && (!string.Equals(current.FontName, longest.FontName, StringComparison.OrdinalIgnoreCase)
                                        || current.FontSize != longest.FontSize))
                return null;
            if (piece.Length > longestLength)
                (longest, longestLength) = (current, piece.Length);
        }
        return longest;
    }

    // A text object's pieces as runs, when their fonts are not all the same; none otherwise.
    // A piece without a font record of its own is in the font before it. Cut to the text's
    // length, which has its last line breaks taken off.
    private static List<Model.Objects.TextRun> TextRuns(
        List<(System.Text.StringBuilder Text, Model.Objects.ObjectFormat? Font)> pieces, int length)
    {
        var runs = new List<Model.Objects.TextRun>();
        Model.Objects.ObjectFormat? font = pieces.Select(p => p.Font).FirstOrDefault(f => f is not null);
        if (font is null) return runs;
        int at = 0;
        // An empty first paragraph is a line in its own font, as an empty paragraph further down
        // is in the font of the line break that opens it: Crystal sets an invoice's closing
        // message, typed after an empty paragraph in Verdana 7.5 above its text in Verdana 10,
        // a 7.5pt line lower in its box, where the empty line taken in 10pt set it 3.5pt lower
        // still. It has no line break of its own, so the one that ends it carries its font.
        Model.Objects.ObjectFormat? emptyFirst = null;
        foreach (var (pieceText, pieceFont) in pieces)
        {
            font = pieceFont ?? font;
            string t = pieceText.ToString();
            if (at + t.Length > length) t = t[..Math.Max(0, length - at)];
            if (at == 0 && t.Length == 0 && emptyFirst is null && pieceFont is not null)
                emptyFirst = pieceFont;
            if (at == 0 && emptyFirst is not null && t.StartsWith('\n'))
            {
                runs.Add(new Model.Objects.TextRun("\n", emptyFirst.FontName, emptyFirst.FontSize,
                    emptyFirst.Bold, emptyFirst.Italic, emptyFirst.Underline));
                at++;
                t = t[1..];
            }
            at += t.Length;
            if (t.Length == 0) continue;
            var run = new Model.Objects.TextRun(t, font.FontName, font.FontSize, font.Bold, font.Italic, font.Underline);
            // Pieces in one font are one run.
            if (runs.Count > 0 && runs[^1] with { Text = "" } == run with { Text = "" })
                runs[^1] = runs[^1] with { Text = runs[^1].Text + t };
            else
                runs.Add(run);
        }
        if (runs.Count < 2) runs.Clear();
        return runs;
    }

    // tag-8 (Font) layout after MUTF-8 name (consumed=nc):
    //   nc+0..nc+3  = charset/pitch flags (e.g. 0x10, 0x00, 0x01, 0x00)
    //   nc+4        = font size in points (1 byte, e.g. 10 = 10pt)
    //   nc+5..nc+8  = style flags, int32 BE: 0x00000001 = underline, 0x00010000 = italic,
    //                 zero = normal. Those are the only bits either corpus uses: across
    //                 2,324 private and 88 public files the field only ever holds 0, 1,
    //                 0x10000, or 0x10001 - the last being both at once, which is what
    //                 makes them independent flags rather than one enumeration.
    //
    //                 This was previously read as 0x02 = italic and 0x04 = underline.
    //                 Neither bit is ever set in either corpus, so both attributes were
    //                 dead: no report emitted an italic or an underline. The values here
    //                 are the ones the files actually carry - the column headings of
    //                 CustomerList (6), Country-Region-Sort (4) and boyum__SampleReport (2)
    //                 are underlined in the real engine's output and hold exactly that many
    //                 records with 0x1, and SalesByCustomer-Grouped's one italic title is
    //                 its one record with 0x10000.
    //   nc+9..nc+12 = font weight as int32 BE (700=bold, 400=normal)
    //   nc+13..nc+16 = font size in TWIPS as int32 BE, and the size worth reading. The
    //                 byte at nc+4 is the same number rounded to a whole point, which loses
    //                 every half-point size: 2,581 records in the private corpus disagree
    //                 with it, among them 5.95pt (1,090 records), 7.95pt (614) and 10.5pt
    //                 (258). Two public records and a handful of private ones hold something
    //                 else entirely at this offset, so the byte is kept as the sanity check -
    //                 the twips value is used only when it agrees with it to within a point.
    //
    //                 Not covered by a test, and it cannot be with what is committed here:
    //                 every size in the public corpus is a whole number of points, so the
    //                 byte and the twips field agree on all 3,142 of its font records and a
    //                 test over them passes whichever is read. The evidence for this half is
    //                 the private corpus's 2,581 disagreeing records; the em conversion the
    //                 converter applies is what the tests do cover.
    private static Model.Objects.ObjectFormat ExtractFontFormat(TslvRecord fontRec)
    {
        if (fontRec.Data.Length < 14) return new();
        string? fontName = fontRec.ReadMutf8String(0, out int nc);
        if (nc <= 0 || fontRec.Data.Length < nc + 13) return new();

        int sizeByte = fontRec.Data[nc + 4];
        double fontSize = sizeByte;
        if (fontRec.Data.Length >= nc + 17)
        {
            double precise = fontRec.ReadInt32BE(nc + 13) / 20.0;
            if (precise > 0 && System.Math.Abs(precise - sizeByte) < 1.0) fontSize = precise;
        }
        int eFlags   = fontRec.Data.Length >= nc + 9 ? fontRec.ReadInt32BE(nc + 5) : 0;
        int weight   = fontRec.ReadInt32BE(nc + 9);
        bool underline = (eFlags & 0x00000001) != 0;
        bool italic    = (eFlags & 0x00010000) != 0;
        bool bold      = weight >= 600;

        return new Model.Objects.ObjectFormat
        {
            FontName  = PrintedFace(fontName),
            FontSize  = fontSize > 0 ? fontSize : null,
            Bold      = bold,
            Italic    = italic,
            Underline = underline,
        };
    }

    // The family byte after a font's name is Windows' own (10 roman, 20 swiss, 30 modern, 40
    // script), and the next its pitch (1 fixed). Windows picks a missing font's stand-in by them,
    // and Crystal prints that: Elephant in Times New Roman, Monotype Corsiva in Arial.
    private static void ExtractFontStandIns(List<TslvRecord> records, ReportBuilder report)
    {
        foreach (var rec in records.Where(r => r.Tag == TagFont))
            if (rec.ReadMutf8String(0, out int nc) is { Length: > 0 } name && nc > 0 && rec.Data.Length >= nc + 13
                && PrintedFace(name) == name && !FontsWithoutStandIn.Contains(name))
                report.FontStandIns[name] = StandInFor(name, rec.Data[nc], rec.Data[nc + 1]);
    }

    // Fonts every Windows has, so that Crystal never prints a stand-in for them: on a system
    // without one the report keeps its measures. And symbol fonts, as no letters stand in for pictures.
    private static readonly HashSet<string> FontsWithoutStandIn = new(StringComparer.OrdinalIgnoreCase)
    {
        "Arial", "Arial Black", "Calibri", "Cambria", "Courier New", "Impact", "Tahoma", "Times New Roman", "Verdana",
        "Symbol", "Webdings", "Wingdings", "Wingdings 2", "Wingdings 3",
    };

    // A name that starts with "@" asks for the face that is set upright down a vertical line,
    // which only the East Asian fonts have, and Windows gives its Korean one.
    internal static string StandInFor(string name, byte family, byte pitch) =>
        name.StartsWith('@') ? "Malgun Gothic"
        : (family & 0xF0) == 0x10 ? "Times New Roman"
        : (pitch & 3) == 1 ? "Courier New"
        : "Arial";

    // A printer's own device font, "Device Font 10cpi" and the like, has no outline on any
    // other machine, and Windows draws text set in it in the fixed-pitch face it matches
    // instead: Crystal prints a receipt set in "Device Font 10cpi" in Courier New, at the
    // object's point size. The name says it is fixed pitch, ten characters to the inch.
    internal static string? PrintedFace(string? fontName) =>
        fontName is not null && System.Text.RegularExpressions.Regex.IsMatch(fontName, @"^Device Font \d+(\.\d+)?cpi$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            ? "Courier New"
            : fontName;

    // tag-257 (FontColourProperties) wraps a tag-256 child with 4 bytes: flag, B, G, R.
    // Byte 0 = 0 means a colour is set. Returns "#RRGGBB" or null if default/black.
    //
    // The channel order is BLUE first. This was read as R,G,B, and on the greys and blacks
    // the fixture-backed reports use the two orders agree, so nothing caught it - but the
    // real engine renders {Top5USA}'s fore colour 00A5795A as (0.353, 0.475, 0.647) and
    // 00800000 as (0, 0, 0.502): steel blue and navy, the B,G,R reading, where R,G,B gives
    // brown and maroon. Same order as the border record's background colour, whose tan
    // 007DA5BF fill the real engine paints as (0.749, 0.647, 0.49).
    /// <summary>
    /// One Highlighting Expert rule. Layout, all of it read off two reports whose renders
    /// give the answer:
    ///
    /// <code>
    ///   [0..3]  comparison operator, little-endian: 3 = less than, 5 = greater than
    ///   [4]     length of the threshold string, including its terminator
    ///   [5..]   the threshold as ASCII decimal, NUL-terminated ("1000.00")
    ///   +3      padding
    ///   [.]     length of a second value, same framing, "0.00" in every record in either
    ///           corpus - presumably the second operand of a range comparison, and unused
    ///           by the two operators seen here
    ///   +1      padding
    ///   [.+0..3]  font colour, as flag,B,G,R - flag 0 sets it, 2 leaves it alone
    ///   [.+4..7]  background colour, same encoding
    ///   [.]     one trailing byte
    /// </code>
    ///
    /// The operators and the channel order are not guesses. `USA-Orders-RWB-colored` has a
    /// single rule - operator 5, threshold 100000.00, colour bytes `00 00 80 00` - and the
    /// real engine renders every one of its 20 state subtotals above $100,000 in
    /// <c>#008000</c> and every one below in the object's own colour. Read as flag,B,G,R
    /// those bytes are exactly #008000, and no other split of them is. The complementary
    /// rule comes from `SalesByCustomer-Grouped`: operator 3, threshold 1000.00, colours
    /// `00 00 00 FF` and `00 C0 C0 C0`, and its $53.90 subtotal renders red on grey.
    ///
    /// An operator this does not recognise returns null. Crystal's expert offers equality
    /// and range comparisons too, and one sample cannot tell "less than" from "not equal" -
    /// applying the wrong one would highlight the wrong rows, which is worse output than no
    /// highlight.
    /// </summary>
    private static ConditionalFormat? ExtractConditionalFormat(TslvRecord rec)
    {
        var d = rec.Data;
        if (d.Length < 16) return null;

        ConditionalOperator op;
        switch (d[0] | (d[1] << 8) | (d[2] << 16) | (d[3] << 24))
        {
            case 3: op = ConditionalOperator.LessThan; break;
            case 5: op = ConditionalOperator.GreaterThan; break;
            default: return null;
        }

        int p = 4;
        if (!ReadAsciiNumber(d, ref p, out double threshold)) return null;
        p += 3;                                     // padding after the threshold
        if (p >= d.Length) return null;
        p += 1 + d[p];                              // skip the second value outright
        p += 1;                                     // padding before the colours

        if (p + 8 > d.Length) return null;
        string? font = ColourAt(d, p);
        string? back = ColourAt(d, p + 4);
        if (font is null && back is null) return null;
        return new ConditionalFormat(op, threshold, font, back);

        // flag,B,G,R, the same order the object's own colour records use. Any flag but 0
        // means the rule does not touch that colour: RWB's background is 02 FF FF FF and
        // the engine leaves its background alone rather than painting it white.
        static string? ColourAt(byte[] b, int i) =>
            b[i] != 0 ? null : $"#{b[i + 3]:X2}{b[i + 2]:X2}{b[i + 1]:X2}";
    }

    /// <summary>
    /// Reads a [length][ASCII digits, NUL-terminated] number and advances past it.
    /// </summary>
    private static bool ReadAsciiNumber(byte[] d, ref int pos, out double value)
    {
        value = 0;
        if (pos >= d.Length) return false;
        int len = d[pos];
        if (len == 0 || pos + 1 + len > d.Length) return false;
        var text = System.Text.Encoding.ASCII.GetString(d, pos + 1, len).TrimEnd('\0');
        pos += 1 + len;
        return double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static string? ExtractForeColor(TslvRecord fontColourProps)
    {
        var ch = fontColourProps.ParseChildren().FirstOrDefault(c => c.Tag == TagFontColour && c.Data.Length >= 4);
        if (ch is null) return null;
        byte b = ch.Data[1], g = ch.Data[2], r = ch.Data[3];
        return (r == 0 && g == 0 && b == 0) ? null : $"#{r:X2}{g:X2}{b:X2}";
    }

    /// <summary>
    /// tag-237 wraps a tag-236 child holding the object's border and background:
    ///   data[0..3]   = edge style codes, left, right, top, bottom (0 none, 1 single,
    ///                  2 double, 3 dashed, 4 dotted)
    ///   data[9]      = drop shadow flag
    ///   data[10..13] = border colour: a flag byte, then B, G, R
    ///   data[14..17] = background colour: a flag byte, then B, G, R; FF FF FF FF is none
    ///   data[18..21] = border line width, big-endian twips (20 = 1pt, the default)
    ///
    /// The flag is 0 in the files Crystal's designer writes, and 0xFF in the meridian ones,
    /// whose colours are as real: the runtime gives employee_directory's banner box the fill
    /// #5F3A1F that FF 1F 3A 5F holds, and its rules the colour #998C2C of FF 2C 8C 99. Read
    /// as unset, the banner drew empty, its white title invisible, and the rules black. Only
    /// all four bytes FF is no colour; no file has a border colour so.
    ///
    /// Line and box objects carry the same record: a box's edges, line colour, fill and line
    /// width, a line's style on its top edge. Each of those was confirmed by changing it
    /// through the runtime's object model and comparing the saved copies (a box's colour
    /// #112233 stored 00 33 22 11 at 10..13, its fill #445566 00 66 55 44 at 14..17, a
    /// thickness of 300 twips 0x12C at 18..21, a dashed box 3 and a dotted line 4).
    ///
    /// Bottom is proven by the two column labels whose only decoration is the rule under
    /// them; top by a balance sheet whose sixteen edges=0010 objects are the totals with a
    /// line above; the background byte order by the real engine painting 007DA5BF as
    /// (0.749, 0.647, 0.49) - tan, the B,G,R reading. Left/right cannot be told apart by
    /// any corpus file (every box sets both), so that half of the order is convention.
    /// Style codes 2-4 follow Crystal's line-style list; only 1 is corpus-verified.
    /// </summary>
    private static (byte L, byte R, byte T, byte B, bool Shadow, string? BackColor, int WidthTwips, string? Color)?
        ExtractBorders(TslvRecord borderProps)
    {
        var ch = borderProps.ParseChildren().FirstOrDefault(c => c.Tag == TagObjectBorder - 1 && c.Data.Length >= 22);
        if (ch is null) return null;
        var d = ch.Data;
        bool None(int i) => d[i] == 0xFF && d[i + 1] == 0xFF && d[i + 2] == 0xFF && d[i + 3] == 0xFF;
        string? back = None(14) ? null : $"#{d[17]:X2}{d[16]:X2}{d[15]:X2}";
        string? color = !None(10) && (d[11] | d[12] | d[13]) != 0 ? $"#{d[13]:X2}{d[12]:X2}{d[11]:X2}" : null;
        int width = (d[18] << 24) | (d[19] << 16) | (d[20] << 8) | d[21];
        if (d[0] == 0 && d[1] == 0 && d[2] == 0 && d[3] == 0 && d[9] == 0 && back is null)
            return null;
        return (d[0], d[1], d[2], d[3], d[9] != 0, back, width, color);
    }

    /// <summary>
    /// A box's Rounding, in the tag-236 border record after the line width:
    ///   data[26..27] = width of the ellipse each corner is a quarter of, big-endian twips
    ///   data[28..29] = that ellipse's height
    /// Both are 0 for square corners. Set through the runtime's object model to a width of 500
    /// and a height of 200, a box stored 01 F4 and 00 C8 there and changed nothing else, and
    /// Crystal drew its corners 250 twips along the top and bottom edges and 100 down the
    /// sides: half the ellipse each way. The runtime reports the same sizes for every rounded
    /// box of the public corpora.
    /// </summary>
    private static (int WidthTwips, int HeightTwips)? ExtractCornerEllipse(TslvRecord borderProps)
    {
        var ch = borderProps.ParseChildren().FirstOrDefault(c => c.Tag == TagObjectBorder - 1 && c.Data.Length >= 30);
        if (ch is null) return null;
        int width = BinaryPrimitives.ReadInt16BigEndian(ch.Data.AsSpan(26));
        int height = BinaryPrimitives.ReadInt16BigEndian(ch.Data.AsSpan(28));
        return width > 0 && height > 0 ? (width, height) : null;
    }

    /// <summary>
    /// tag-253 (ReportObjectProperties) → tag-252 child. The object's own Common-tab
    /// settings:
    ///   data[0..1] = shown (Int16 BE bool): 0 when the object's Suppress box is ticked.
    ///                Ticking it through the runtime's object model on CustomerList's Text1
    ///                and CustomerID1 turned 00 01 into 00 00 and changed nothing else of
    ///                theirs; a certificate's "omit of os=0" note, which the runtime reports
    ///                suppressed and its export leaves out, has 00 00. It was read as
    ///                lockToSection and ignored, so every suppressed object printed.
    ///   data[2]    = case() alignment code (0=unset, 1=left, 2=center, 3=right, 4=justify)
    ///   data[3]    = vertical alignment: 6 top, 7 middle, 8 bottom
    ///   data[4..5] = Keep Object Together (Int16 BE bool)
    ///   data[9]    = Can Grow (Int16 BE bool at data[8..9]; the high byte is always zero)
    ///   data[20..21] = text rotation in degrees (Int16 BE)
    ///
    /// Can Grow is Crystal's "let this object take as many lines as its value needs"
    /// checkbox, off by default, and what identifies data[9] as it is the company the flag
    /// keeps. Across the 88 public reports it is set on 118 of 3,191 objects, and the split
    /// by object kind is the tell: every one of the 22 subreport objects has it, and not one
    /// of the 189 lines, 70 boxes, 27 pictures, 17 charts or 109 cross-tab cells does.
    /// Crystal offers Can Grow only for text, field, subreport and cross-tab objects - it is
    /// greyed out for the rest - and it forces it on for a subreport, which cannot be
    /// clipped to a fixed height. No other Common-tab boolean has that shape: "Keep Object
    /// Together" is checked by default, so it would be on for most objects rather than 3.7%
    /// of them, and "Suppress If Duplicated" is offered for fields only, so it could not be
    /// set on 29 text objects and 22 subreports.
    ///
    /// It is also not Suppress, which is the one reading that would be actively harmful:
    /// Top5USA-piechart's Text2 has the flag set and the real engine plainly renders it -
    /// it is the "Printed Date: ... Last modified: ..." line inside the report header's
    /// grey box.
    ///
    /// The objects carrying it read like the ones an author would tick it for: Remarks,
    /// Comments, OrderRemarks, BudgetComments, ReportComments, Resolution, Details,
    /// LineDescription, SpecialLineText - free-text columns, several of them left exactly
    /// one line tall (210-221 twips) because the flag is what gives them the rest. In the
    /// benbrahim777 reports built from Crystal's own report wizard the flag is on Field4,
    /// the Report Comments special field, and off on Text3, the static "Report Description:"
    /// label beside it.
    ///
    /// What this does NOT establish: no reference render in the public corpus contains a
    /// flagged object whose value is long enough to wrap, so the bit has not been confirmed
    /// against observed growth. The evidence is the distribution and the naming, plus the
    /// disproof of Suppress above. A private-corpus sweep or a real-Crystal render of a
    /// report with a long memo field would settle it outright.
    /// </summary>
    private static (HorizontalAlignment HAlign, bool CanGrow, bool KeepTogether) ExtractObjectProps(TslvRecord objProps)
    {
        var ch = objProps.ParseChildren().FirstOrDefault(c => c.Tag == TagObjectPropsInner && c.Data.Length >= 3);
        if (ch is null) return (HorizontalAlignment.Default, false, true);
        bool canGrow = ch.Data.Length >= 10 && ch.Data[9] != 0;
        bool keepTogether = ch.Data.Length < 6 || ch.ReadInt16BE(4) != 0;
        return (AlignmentFromCode(ch.Data[2]), canGrow, keepTogether);
    }

    // Whether an object's Suppress box is ticked: the tag-252 data[0..1] above.
    private static bool IsSuppressedObject(TslvRecord objProps) =>
        objProps.ParseChildren().FirstOrDefault(c => c.Tag == TagObjectPropsInner && c.Data.Length >= 2) is { } ch
        && ch.Data[0] == 0 && ch.Data[1] == 0;

    // An object's vertical alignment, the tag-252 data[3] above. Of a few thousand reports
    // about one in fifty sets one other than top, and each object that does prints lower in
    // Crystal's render by the room its lines leave in its box, or half of it.
    private static VerticalAlignment ExtractVerticalAlignment(TslvRecord objProps) =>
        objProps.ParseChildren().FirstOrDefault(c => c.Tag == TagObjectPropsInner && c.Data.Length >= 4)?.Data[3] switch
        {
            7 => VerticalAlignment.Middle,
            8 => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Top,
        };

    // An object's text rotation, the tag-252 data[20..21] above: 90 or 270, the two Crystal
    // offers, and 0 for any other value.
    private static int ExtractTextRotation(TslvRecord objProps) =>
        objProps.ParseChildren().FirstOrDefault(c => c.Tag == TagObjectPropsInner && c.Data.Length >= 22) is { } ch
        && ((ch.Data[20] << 8) | ch.Data[21]) is (90 or 270) and var degrees ? degrees : 0;

    // Both the object-level record and the paragraph record spell alignment the same
    // way. 0 means unset, and only the object-level record ever uses it. Unset and Left
    // differ for a number, which Crystal right-aligns unless told otherwise:
    // boyum__BOM's line numbers are set Left and print at the left of their column.
    private static HorizontalAlignment AlignmentFromCode(byte code) => code switch
    {
        1 => HorizontalAlignment.Left,
        2 => HorizontalAlignment.Center,
        3 => HorizontalAlignment.Right,
        4 => HorizontalAlignment.Justify,
        _ => HorizontalAlignment.Default,
    };

    // A paragraph's alignment, from its tag-192 record; a text object takes its first printing one's.
    // Nearly every text object holds one paragraph; where there are several they almost
    // always share an alignment, and the model has one alignment per object, so the rest
    // are ignored rather than reconciled.
    private static HorizontalAlignment? ExtractParagraphAlignment(TslvRecord paragraph) =>
        paragraph.Data.Length >= 13 ? AlignmentFromCode(paragraph.Data[12]) : null;

    // A paragraph's indents in twips, from its tag-192 record: data[0..3] the left, data[4..7]
    // the right and data[8..11] the first line's, each a big-endian signed integer. The first
    // line's is from the left indent: a bullet's paragraph stores 555 and -551, its bullet 4
    // twips in and its text, after a tab, 555. Anything past 22 inches is not an indent.
    internal static (int Left, int Right, int FirstLine) ExtractParagraphIndents(TslvRecord paragraph)
    {
        if (paragraph.Data.Length < 12)
            return default;
        int Indent(int offset) => paragraph.ReadInt32BE(offset) is var twips && Math.Abs(twips) <= 31680 ? twips : 0;
        return (Indent(0), Indent(4), Indent(8));
    }

    // A paragraph's line spacing as a multiple of the font's own: data[19..22], big-endian
    // with 24 bits of fraction, 01 00 00 00 for single and 01 80 00 00 for one and a half.
    // The paragraph typography probe's single, 1.5 and double paragraphs store 1.0, 1.5 and
    // 2.0, and Crystal sets their lines 60, 89 and 119 pixels apart at 300 dpi. data[16] is not
    // part of it: the probe's are all 1, but a tender notice's paragraphs with 2 to 5 there hold
    // 1.0 and 1.1 as their neighbours do, and Crystal spaces them so.
    private static double? ExtractParagraphLineSpacing(TslvRecord paragraph)
    {
        var d = paragraph.Data;
        if (d.Length < 23) return null;
        int fixedPoint = (d[19] << 24) | (d[20] << 16) | (d[21] << 8) | d[22];
        double multiple = fixedPoint / 16777216.0;
        return multiple is > 0 and < 10 ? multiple : null;
    }

    // A date field's format, as a .NET format string, or null to leave it to the renderer.
    //
    // Only an explicit order is honoured. Order 1 means "use the machine's short date",
    // which is what the renderer already does when given no format at all, so the faithful
    // thing is to emit nothing rather than to bake this machine's locale into the report.
    /// <summary>
    /// One tag-249 → tag-248 (NumericFormat) record: how a field prints a number. The Crystal
    /// runtime reads back each of these from the same bytes, checked on 1,970 objects of the
    /// private corpus and 2,136 of the public one, and by saving copies with one option
    /// changed at a time:
    ///   data[1]  = suppress if zero
    ///   data[2]  = the negative format: 0 none, 1 leading minus, 2 trailing minus,
    ///              3 bracketed
    ///   data[4]  = thousands separator on
    ///   data[6]  = leading zero on ("0.50", against ".50")
    ///   data[8]  = decimal places (0-5 across both corpora)
    ///   data[9]  = the rounding, 11 minus the places it rounds to; it equals 11 minus the
    ///              decimal places in all but 7 of 152,816 private records, and is not read
    ///   data[10] = the currency symbol: 0 none, 1 fixed, 2 floating
    ///   data[12] = one currency symbol per page: a trial balance's columns that set it print
    ///              "$" on their first amount alone, and the one that does not, on each
    ///   data[13] = where the symbol goes, and whether the negative sign goes inside it (next
    ///              to the number) or outside it: 0 leading, sign inside ("$(1)", "$-1"),
    ///              1 leading, sign outside ("($1)", "-$1"), 2 trailing, sign inside
    ///              ("(1)$", "1-$"), 3 trailing, sign outside ("(1$)", "1$-")
    ///   from data[14], each a big-endian Int32 length and that many bytes, null-terminated:
    ///              the thousands separator, the decimal separator and the currency symbol;
    ///              then six bytes whose last is "reverse sign for display", set in none of
    ///              either corpus; then the "show zero values as" text, "&lt;Default
    ///              Format&gt;" for the number itself.
    ///
    /// An object carries two of these. The first is its format for a value of the Currency
    /// type and the second for any other number - every Number and integer object the runtime
    /// reads in both corpora matches its second record, and every currency detail field its
    /// first. That is what settles the symbol on Country-Region-Sort's Customer ID, which has
    /// "$" in its first record and none in its second and prints a bare "158".
    ///
    /// Whether the record says to show the symbol is data[10]. It used to be read from
    /// data[2] and data[4], which are the negative format and the grouping and are nearly
    /// always on, so a column that stores "$" and shows none - an invoice list's outstanding
    /// balance - printed one.
    /// </summary>
    internal readonly record struct NumericFormatRecord(int Decimals, int Negative, bool Grouping,
        bool LeadingZero, bool SuppressZero, int Symbol, int SymbolPosition,
        string Thousands, string DecimalSep, string Currency, string? ZeroText, bool OneSymbolPerPage = false);

    internal static NumericFormatRecord? ExtractNumericFormat(TslvRecord numericFormat)
    {
        var ch = numericFormat.ParseChildren()
            .FirstOrDefault(c => c.Tag == TagNumericFormatInner && c.Data.Length >= 20);
        if (ch is null) return null;
        var d = ch.Data;

        int pos = 14;
        string? Next()
        {
            if (pos + 4 > d.Length) return null;
            int len = (d[pos] << 24) | (d[pos + 1] << 16) | (d[pos + 2] << 8) | d[pos + 3];
            if (len < 0 || pos + 4 + len > d.Length) return null;
            string s = System.Text.Encoding.UTF8.GetString(d, pos + 4, len).TrimEnd('\0');
            pos += 4 + len;
            return s;
        }
        string? thousands = Next(), decimalSep = Next(), currency = Next();
        if (thousands is null || decimalSep is null || currency is null) return null;
        pos += 6;
        string? zero = Next();

        return new NumericFormatRecord(d[8], d[2], d[4] != 0, d[6] != 0, d[1] != 0, d[10], d[13],
            thousands, decimalSep, currency, zero is null or "<Default Format>" ? null : zero, d[12] != 0);
    }

    /// <summary>
    /// A .NET numeric format string for what the record describes, or null when it cannot be
    /// expressed.
    ///
    /// .NET substitutes the *rendering culture's* separators for "," and "." in a format
    /// string, so the separators themselves are left to the culture the report names (see
    /// LanguageForSeparators). A negative or zero value that prints differently from a
    /// positive one gets its own section, ";"-separated, which is how .NET says the same.
    ///
    /// A bracketed or trailing-minus format leaves a space after a positive number and a
    /// zero, where its ")" or "-" would go, so a column of them lines up on its digits:
    /// Crystal's PDF has a real space glyph after "$14.50" and after a zero printed "-", and
    /// none after the same values in a leading-minus format, with or without a symbol. A
    /// symbol after the number takes that place instead, and an object on the machine's
    /// formats takes Windows' "-$53.90", with nothing to reserve. A cross-tab cell leaves no
    /// room either (reserveRoom false): Canada-CrossTab's "$230,190.63" ends at its margin.
    ///
    /// The space is a no-break space. The engine trims ordinary trailing spaces from each
    /// line before it aligns it - rightly, or the space at a word-wrap break would push the
    /// line off its alignment - so a plain one never reaches the page. U+00A0 is not trimmed
    /// and is the same width as a space in the same font.
    ///
    /// A fixed symbol prints at the object's left edge, the number at its right; a format
    /// string cannot place it there, so it floats beside the number as a floating one does.
    /// </summary>
    internal static string? BuildNumericFormat(NumericFormatRecord n, bool machineFormats,
        bool reserveRoom = true)
    {
        if (n.Decimals is < 0 or > 9) return null;
        // Separators are not checked here: "," and "." in the format string are placeholders
        // that .NET fills from the rendering culture, and the report names that culture.
        string number = (n.Grouping && n.Thousands == "," ? (n.LeadingZero ? "#,##0" : "#,###")
                                                          : (n.LeadingZero ? "0" : "#"))
                      + (n.Decimals > 0 ? "." + new string('0', n.Decimals) : string.Empty);

        // Quoted so a letter symbol ("kr", "Rs") or a "%" is a literal rather than a format
        // specifier; the symbol carries its own spacing ("kr. ").
        static string Quoted(string text) => "\"" + text.Replace("\"", string.Empty) + "\"";
        bool showSymbol = n.Symbol != 0 && n.Currency.Length > 0;
        // "Inside" and "outside" are the negative sign's place against the symbol: with the
        // sign inside, Crystal prints "$-4,258.03" and "$(4,258.03)", the symbol outermost;
        // with it outside, "-$4,258.03" and "($4,258.03)". The runtime prints so for each of
        // the four positions with each negative format, for a Number and a Currency value.
        // The machine's formats put the sign outside, as Windows' "-$53.90" does.
        int position = machineFormats ? 1 : n.SymbolPosition;
        bool leading = position is 0 or 1, signOutside = position is 1 or 3;
        string symbol = Quoted(n.Currency);
        string WithSymbol(string body) => leading ? symbol + body : body + symbol;

        int negative = machineFormats ? 1 : n.Negative;
        string room = reserveRoom && negative is 2 or 3 && !(showSymbol && !leading) ? "\"\u00A0\"" : string.Empty;

        string positive = showSymbol ? WithSymbol(number) : number;
        string inner = showSymbol && signOutside ? WithSymbol(number) : number;
        string signed = negative switch
        {
            1 => "-" + inner,
            2 => inner + "-",
            3 => "(" + inner + ")",
            _ => inner,
        };
        string negativeSection = showSymbol && !signOutside ? WithSymbol(signed) : signed;
        string? zeroSection = n.SuppressZero ? "\"\""
            : n.ZeroText is { } zero ? Quoted(zero) + room
            : null;

        // .NET's own negative is a minus in front of the whole, so a plain leading minus
        // needs no section of its own.
        if (room.Length == 0 && zeroSection is null && negativeSection == "-" + positive)
            return positive;
        return positive + room + ";" + negativeSection + (zeroSection is null ? string.Empty : ";" + zeroSection);
    }

    /// <summary>
    /// The format of every amount on a page but the first, where the record sets its fixed
    /// symbol to print once on each; null where every amount has the symbol. No print of a
    /// floating symbol set so is known, and it stays on every amount.
    /// </summary>
    internal static string? FormatAfterFirstSymbol(NumericFormatRecord n, bool machineFormats) =>
        n is { OneSymbolPerPage: true, Symbol: 1 } ? BuildNumericFormat(n with { Symbol = 0 }, machineFormats) : null;

    /// <summary>
    /// A BCP 47 tag whose separators are the ones the file records, or null when the pair is
    /// not one this recognises. Chosen purely to carry the separators - de-DE stands for
    /// every "1.234,56" locale here, not for Germany - because .NET has no way to state
    /// separators in a format string directly.
    /// </summary>
    private static string? LanguageForSeparators(string thousands, string decimalSep) =>
        (thousands, decimalSep) switch
        {
            (",", ".") => "en-US",
            (".", ",") => "de-DE",
            ("", ".")  => "en-US",
            _          => null,
        };

    /// <summary>
    /// Whether the object takes the machine's own formats rather than the ones it stores.
    ///
    /// This is the "use the system default format" state, and it sits in its own record
    /// rather than in any of the per-type format records: a tag-241 wrapper whose tag-240
    /// child is four bytes holding **two** Int16 flags — data[0..1] is "suppress if
    /// duplicated" and data[2..3] is this one, 1 for "use the machine's formats".
    ///
    /// Reading all four bytes as one Int32 is what a corpus of only-ever-zero high halves
    /// invites and it is wrong: 816 objects in the 2,324-file corpus set the first flag, and
    /// 25 of them set it while leaving this one clear, which as an Int32 reads 65,536 and
    /// looks set.
    ///
    /// It settles what the date-format record's bytes cannot. Every field object carries a
    /// date-format record whatever its type, and an object on the machine's formats keeps
    /// whatever was last in that record, so the bytes there go stale; this flag says whether
    /// to read them at all. Against what the reports themselves say the flag is: 2,136 of
    /// 2,136 objects in the 88-file public corpus, 702 of 702 in the third-party corpus, and
    /// 71,327 of 71,348 in the 2,324-file corpus, whose 21 disagreements are every one of
    /// them a field the report does not call a date.
    /// </summary>
    private static bool ExtractUsesMachineFormats(TslvRecord commonFormat)
    {
        var ch = commonFormat.ParseChildren()
            .FirstOrDefault(c => c.Tag == TagCommonFormatInner && c.Data.Length >= 4);
        return ch is not null && UsesMachineFormats(ch);
    }

    /// <summary>
    /// A growing field's maximum number of lines: tag-250 data[13..14] inside the field's
    /// string format record, big-endian, 0 for no limit. Saving a field with 0, 5, 9 and 300
    /// lines changes these bytes and nothing else in the object, and 70,000 is kept as its
    /// low 16 bits. Over the 2,324-file corpus the Crystal runtime reports the same limit as
    /// this for 13,621 of its 13,623 growing objects, 325 of them limited, 1 and 12 lines the
    /// most common; the other two hold 3 here and report none.
    /// </summary>
    private static int ExtractMaxLines(TslvRecord stringFormat)
    {
        var ch = stringFormat.ParseChildren().FirstOrDefault(c => c.Tag == TagStringFormatInner);
        return ch is null ? 0 : MaxLines(ch);
    }

    /// <summary>The limit itself, over the tag-250 payload. See ExtractMaxLines.</summary>
    internal static int MaxLines(TslvRecord ch) => ch.Data.Length >= 15 ? ch.ReadInt16BE(13) : 0;

    /// <summary>
    /// Whether a field's text is interpreted as HTML: tag-250 data[15] inside its string
    /// format record, 2 for HTML (0 for none). The Crystal runtime reports HTML text for the
    /// objects that hold 2 here and standard text for the rest; no file in either corpus
    /// holds 1, which would be RTF.
    /// </summary>
    private static bool ExtractInterpretsHtml(TslvRecord stringFormat) =>
        stringFormat.ParseChildren().FirstOrDefault(c => c.Tag == TagStringFormatInner) is { } ch && InterpretsHtml(ch);

    /// <summary>
    /// A field's line spacing as a multiple of the font's own: tag-250 data[18..21] inside its
    /// string format record, big-endian with 24 bits of fraction, as a text object's paragraph
    /// keeps its own (see ExtractParagraphLineSpacing). A letter's address in Arial 10 that
    /// holds 01 40 00 00 prints its lines 1.25 times as far apart as one that holds 01 00 00 00.
    /// </summary>
    internal static double StringLineSpacing(TslvRecord ch) =>
        ch.Data.Length >= 22 && ch.ReadInt32BE(18) / 16777216.0 is > 0 and < 10 and var multiple ? multiple : 1.0;

    /// <summary>The flag itself, over the tag-250 payload. See ExtractInterpretsHtml.</summary>
    internal static bool InterpretsHtml(TslvRecord ch) => ch.Data.Length > 15 && ch.Data[15] == 2;

    /// <summary>
    /// A text object's maximum number of lines: the Int32 four bytes past the end of its
    /// tag-158 child in the tag-165 wrapper, big-endian, 0 for no limit. Saving a growing
    /// text object with 0, 3, 7 and 70,000 lines changes these bytes and nothing else, and the
    /// Crystal runtime reports the same limit for all 1,623 growing text objects in the corpus.
    /// </summary>
    private static int ExtractTextMaxLines(TslvRecord wrapper)
    {
        var ch158 = wrapper.ParseChildren().FirstOrDefault(r => r.Tag == TagReportObjectHeader);
        if (ch158 is null) return 0;
        int at = 8 + ch158.Data.Length + 4;
        return wrapper.Data.Length >= at + 4 ? Math.Max(0, wrapper.ReadInt32BE(at)) : 0;
    }

    /// <summary>
    /// A text object's "Suppress If Duplicated": the Int32 just past the end of its tag-158
    /// child in the tag-165 wrapper, big-endian, non-zero when set; the maximum number of lines
    /// follows it. A text object has no common format record, where a field keeps the flag.
    /// Its text never changes, so in the details Crystal prints it on the first record only:
    /// a heading set beside the first of a list of codes prints once, not on every line.
    /// 345 of the 51,541 text objects in a corpus of 2,321 reports have it set.
    /// </summary>
    private static bool ExtractTextSuppressIfDuplicated(TslvRecord wrapper)
    {
        var ch158 = wrapper.ParseChildren().FirstOrDefault(r => r.Tag == TagReportObjectHeader);
        if (ch158 is null) return false;
        int at = 8 + ch158.Data.Length;
        return wrapper.Data.Length >= at + 4 && wrapper.ReadInt32BE(at) != 0;
    }

    /// <summary>
    /// Crystal's "Suppress If Duplicated": the field prints only on a record whose value
    /// differs from the one printed for the record before it. The first of the two Int16
    /// flags in the tag-240 child of the common format record; see ExtractUsesMachineFormats.
    /// The Crystal runtime reports the same flag as this for each of 1,413 field objects in
    /// a sample of 35 reports, 81 of them set.
    /// </summary>
    private static bool ExtractSuppressIfDuplicated(TslvRecord commonFormat)
    {
        var ch = commonFormat.ParseChildren()
            .FirstOrDefault(c => c.Tag == TagCommonFormatInner && c.Data.Length >= 4);
        return ch is not null && SuppressIfDuplicated(ch);
    }

    /// <summary>The flag itself, over the tag-240 payload. See ExtractSuppressIfDuplicated.</summary>
    internal static bool SuppressIfDuplicated(TslvRecord ch) =>
        ch.Data.Length >= 4 && ch.ReadInt16BE(0) != 0;

    /// <summary>The flag itself, over the tag-240 payload. See ExtractUsesMachineFormats.</summary>
    internal static bool UsesMachineFormats(TslvRecord ch) =>
        ch.Data.Length >= 4 && ch.ReadInt16BE(2) != 0;

    /// <summary>
    /// The .NET format string for the date format the record describes, or null when the
    /// record does not describe one this can express.
    ///
    /// The record is eight component bytes followed by a run of MUTF-8 strings:
    ///
    /// <code>
    ///   [0] order    0 = year-month-day, 1 = day-month-year, 2 = month-day-year
    ///   [1] year     0 = yy,  1 = yyyy, 2 = no year
    ///   [2] month    0 = M,   1 = MM,   2 = MMM (Apr), 3 = MMMM (April), 4 = no month
    ///   [3] day      0 = d,   1 = dd,   2 = no day
    ///   [4] day of week   0 = ddd (Tue), 1 = dddd (Tuesday), 2 = none
    ///   [5] system default   0 = long date, 1 = short date, 2 = this format (not read here:
    ///                        the machine format is decided from [2] and [3], as below)
    ///   [6..7]       not established (2, 1 throughout the corpora)
    ///   strings      prefix, first separator, second separator, suffix, day-of-week separator
    ///   byte         day-of-week position: 0 before the date, 1 after it
    /// </code>
    ///
    /// The first separator goes between the first and second component of the order, the
    /// second between the second and third - which is what makes "Apr 3, 2002" out of a
    /// space and a comma-space, the commonest of the separator pairs that differ.
    ///
    /// Ground truth is what the engine renders, read back from its own export. Each of the
    /// three component bytes was walked through all of its values one at a time on a report
    /// that renders a date, holding the other two fixed, and the rendering read back from
    /// each: 2002/4/3, 2002/04/3, 2002/Apr/3, 2002/April/3, 2002/3 for the month byte;
    /// 2002/04/3, 2002/04/03, 2002/04 for the day byte; 02/04/3, 2002/04/3, 04/3 for the
    /// year byte. The order byte cannot be varied that way and is pinned by reports instead:
    /// 0 by one rendering 2002/04/3, 1 by two rendering 17-Sep-2026, 2 by four rendering
    /// 04/24/2001.
    ///
    /// A component set to "none" drops out with the separator after it, or the one before it
    /// when it is the last. The prefix and suffix are literal text around the date, and the
    /// day of week goes outside them with its own separator. These were measured by setting
    /// each through the Crystal runtime on a report, saving it, and reading the saved file's
    /// export back: 18 settings, each rendering exactly as this format string does.
    /// </summary>
    private static string? ExtractTimeFormat(TslvRecord timeFormat, out (string Am, string Pm)? designators)
    {
        designators = null;
        var ch = timeFormat.ParseChildren()
            .FirstOrDefault(c => c.Tag == TagTimeFormatInner && c.Data.Length >= 5);
        return ch is null ? null : BuildTimeFormat(ch, out designators);
    }

    private static (int Order, string Separator)? ExtractDateTimeJoin(TslvRecord join)
    {
        var ch = join.ParseChildren().FirstOrDefault(c => c.Tag == TagDateTimeFormatInner && c.Data.Length >= 2);
        if (ch is null) return null;
        string? separator = ch.ReadMutf8String(1, out int consumed);
        return consumed > 0 && separator is not null && IsWritableSeparator(separator) ? (ch.Data[0], separator) : null;
    }

    // Literal text in a .NET format string, quoted, or nothing when there is none.
    private static string FormatLiteral(string s) => s.Length == 0 ? string.Empty : $"'{s}'";

    /// <summary>
    /// A time format from its tag-246 payload: [0] 0 a 12-hour clock, 1 a 24-hour one; [1]
    /// AM/PM 0 before the time, 1 after; [2] the hour 0 with a leading zero, 1 without, 2
    /// none; [3] and [4] the minute and second the same way; then the AM and PM strings and
    /// the hour-minute and minute-second separators. Read against the runtime's TimeFormat
    /// for the fields of a report that sets them. AM and PM print as .NET's "tt", which the
    /// converter gives the English designators. Crystal prints the record's own designators,
    /// so a clock with any others, a timesheet's " am" and " pm", has its "tt" stand for those
    /// in <paramref name="designators"/>, spaces included, for the converter to choose between
    /// by the hour. Without that its time had no format, and a date and time printed the date
    /// alone.
    /// </summary>
    internal static string? BuildTimeFormat(TslvRecord ch) => BuildTimeFormat(ch, out _);

    internal static string? BuildTimeFormat(TslvRecord ch, out (string Am, string Pm)? designators)
    {
        designators = null;
        var d = ch.Data;
        if (d.Length < 5 || d[0] > 1 || d[1] > 1 || d[2] > 2 || d[3] > 2 || d[4] > 2) return null;
        var strings = new List<string>();
        for (int pos = 5; strings.Count < 4;)
        {
            string? s = ch.ReadMutf8String(pos, out int consumed);
            if (consumed <= 0 || s is null) return null;
            strings.Add(s);
            pos += consumed;
        }
        if (!strings.All(IsWritableSeparator)) return null;
        string am = strings[0], pm = strings[1], hourMinute = strings[2], minuteSecond = strings[3];
        bool twelve = d[0] == 0;
        string? hour = d[2] switch { 0 => twelve ? "hh" : "HH", 1 => twelve ? "h" : "H", _ => null };
        string? minute = d[3] switch { 0 => "mm", 1 => "m", _ => null };
        string? second = d[4] switch { 0 => "ss", 1 => "s", _ => null };
        var parts = new List<string>();
        if (hour is not null) parts.Add(hour);
        if (minute is not null)
        {
            if (parts.Count > 0) parts.Add(FormatLiteral(hourMinute));
            parts.Add(minute);
        }
        if (second is not null)
        {
            if (parts.Count > 0) parts.Add(FormatLiteral(minute is not null ? minuteSecond : hourMinute));
            parts.Add(second);
        }
        if (parts.Count == 0) return null;
        string time = string.Concat(parts);
        if (!twelve) return time;
        // The designator with whatever spaces Crystal stored around it: " AM" after the time
        // prints "4:00 PM", "AM" prints "4:00PM".
        string lead = am[..(am.Length - am.TrimStart().Length)], trail = am[am.TrimEnd().Length..];
        string tt;
        if (am.Trim() != "AM" || pm.Trim() != "PM"
            || pm[..(pm.Length - pm.TrimStart().Length)] != lead || pm[pm.TrimEnd().Length..] != trail)
        {
            if (am.Trim().Length == 0 || pm.Trim().Length == 0) return null;
            designators = (am, pm);
            tt = "tt";
        }
        else
            tt = FormatLiteral(lead) + "tt" + FormatLiteral(trail);
        return d[1] == 1 ? time + tt : tt + time;
    }

    private static string? ExtractDateFormat(TslvRecord dateFormat)
    {
        var ch = dateFormat.ParseChildren()
            .FirstOrDefault(c => c.Tag == TagDateFormatInner && c.Data.Length >= 8);
        return ch is null ? null : BuildDateFormat(ch);
    }

    // A numeric format record's Currency Symbol Type and Currency Symbol formulas, from the
    // hooks after its tag-248 child: entry 6 is @Currency_Symbol_Type and 11 @Currency_Symbol,
    // which the runtime reports as the field's CurrencySymbolFormat and CurrencySymbol
    // condition formulas. Null when the record has neither.
    internal static CurrencySymbolHooks? ExtractCurrencySymbolHooks(TslvRecord numericFormat)
    {
        var hooks = ExtractFormulaHookEntries(numericFormat, TagNumericFormatInner);
        FormulaHook? Named(int entry, string name) =>
            hooks.TryGetValue(entry, out var h) && h.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ? h : null;
        var type = Named(6, "Currency_Symbol_Type");
        var symbol = Named(11, "Currency_Symbol");
        return type is null && symbol is null ? null : new CurrencySymbolHooks(type, symbol);
    }

    internal sealed record CurrencySymbolHooks(FormulaHook? Type, FormulaHook? Symbol);

    // A field's Font Size and Font Style formulas, from the hooks after the tag-256 child of
    // its font colour record (tag 257): entry 1 is @Font_Size and 4 @Font_Style (0 is
    // @Font_Color, 3 @Font_Underline, 5 @Font_Name). Its Top and Bottom Line Style
    // formulas are entries 2 and 3 after the tag-236 child of its border record (tag 237).
    // A statement printing each line in the size and weight its row asks for carries all four.
    internal static FormulaHook? NamedHook(TslvRecord rec, int childTag, int entry, string name) =>
        ExtractFormulaHookEntries(rec, childTag).TryGetValue(entry, out var h)
        && h.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ? h : null;

    internal sealed record FontAndLineHooks(FormulaHook? Size, FormulaHook? Style, FormulaHook? Top, FormulaHook? Bottom);

    // A date format's Date Order formula, from the record's first hook entry, with the format
    // for each order it can return, indexed by Crystal's constant: crYearMonthDay 0,
    // crDayMonthYear 1, crMonthDayYear 2 - the same codes as the record's own data[0]. Null
    // when the record has no such formula or one of the orders cannot be written.
    private static (FormulaHook Hook, string[] Formats)? ExtractDateOrderFormula(TslvRecord dateFormat)
    {
        if (!ExtractFormulaHookEntries(dateFormat, TagDateFormatInner).TryGetValue(0, out var hook)) return null;
        var ch = dateFormat.ParseChildren()
            .FirstOrDefault(c => c.Tag == TagDateFormatInner && c.Data.Length >= 8);
        if (ch is null) return null;
        var formats = new string[3];
        for (byte order = 0; order < 3; order++)
        {
            if (BuildDateFormat(ch, order) is not { } f) return null;
            formats[order] = f;
        }
        return (hook, formats);
    }

    /// <summary>The decode itself, over the tag-242 payload. See ExtractDateFormat. order, when
    /// given, stands in for the record's own date order, data[0].</summary>
    internal static string? BuildDateFormat(TslvRecord ch, byte? order = null)
    {
        var d = ch.Data;
        if (d.Length < 8) return null;

        string? year = d[1] switch { 0 => "yy", 1 => "yyyy", 2 => null, _ => Unreadable };
        string? month = d[2] switch { 0 => "M", 1 => "MM", 2 => "MMM", 3 => "MMMM", 4 => null, _ => Unreadable };
        string? day = d[3] switch { 0 => "d", 1 => "dd", 2 => null, _ => Unreadable };
        if (ReferenceEquals(year, Unreadable) || ReferenceEquals(month, Unreadable)
            || ReferenceEquals(day, Unreadable)) return null;

        string?[] ordered = (order ?? d[0]) switch
        {
            0 => [year, month, day],
            1 => [day, month, year],
            2 => [month, day, year],
            _ => [],
        };
        var parts = ordered.Where(p => p is not null).ToList();
        if (parts.Count == 0) return null;

        // prefix, first separator, second separator, suffix, day-of-week separator
        var strings = new List<string>();
        int afterStrings = 8;
        for (int pos = 8; strings.Count < 5;)
        {
            string? s = ch.ReadMutf8String(pos, out int consumed);
            if (consumed <= 0 || s is null) break;
            strings.Add(s);
            pos += consumed;
            afterStrings = pos;
        }
        if (strings.Count < 4) return null;
        if (!strings.All(IsWritableSeparator)) return null;

        string prefix = strings[0], first = strings[1], second = strings[2], suffix = strings[3];

        // Quoted, because .NET reads a bare "/" in a format string as "whatever this
        // machine's date separator is" rather than as a slash. Crystal means the
        // character it stored: it renders 05/26/2001 on a machine whose own separator is
        // a dash, and an unquoted MM/dd/yyyy renders 05-26-2001 there.
        static string Quote(string s) => s.Length == 0 ? string.Empty : $"'{s}'";

        // A component set to none takes one separator with it: the one after it, or the one
        // before it when it is the last. Month-day-year with the day dropped prints 04/2001
        // from "/" and "-", with the month dropped 24-2001, with the year dropped 04/24.
        string date;
        if (parts.Count == 3)
        {
            date = parts[0] + Quote(first) + parts[1] + Quote(second) + parts[2];
        }
        else if (parts.Count == 2)
        {
            bool firstDropped = ordered[0] is null;
            date = parts[0] + Quote(firstDropped ? second : first) + parts[1];
        }
        else
        {
            date = parts[0];
        }

        // The prefix and suffix are literal text around the date itself, inside any day of
        // week: "<04/24/2001", "Tue, <04/24/2001", "04/24/2001> Tuesday".
        date = Quote(prefix) + date + Quote(suffix);

        // The day of week, byte [4]: 0 short (Tue), 1 long (Tuesday), 2 none. Its separator is
        // the fifth string, and the byte after that string is its position: 0 before the
        // date ("Tue, 04/24/2001"), 1 after it ("04/24/2001 Tue").
        string? dayOfWeek = d[4] switch { 0 => "ddd", 1 => "dddd", 2 => null, _ => Unreadable };
        if (ReferenceEquals(dayOfWeek, Unreadable)) return null;
        if (dayOfWeek is not null)
        {
            if (strings.Count < 5 || afterStrings >= d.Length) return null;
            string dowSeparator = Quote(strings[4]);
            date = d[afterStrings] switch
            {
                0 => dayOfWeek + dowSeparator + date,
                1 => date + dowSeparator + dayOfWeek,
                _ => Unreadable,
            };
            if (ReferenceEquals(date, Unreadable)) return null;
        }
        return date;
    }

    /// <summary>Sentinel for a component byte holding a value this does not know.</summary>
    private static readonly string Unreadable = new('\0', 1);

    /// <summary>
    /// A separator can be written into a .NET format string when it is printable ASCII and
    /// carries no apostrophe, which is the character that quotes it.
    /// </summary>
    private static bool IsWritableSeparator(string s) =>
        s.All(c => c is >= ' ' and <= '~' and not '\'');

    // tag-255 SectionProperties contains a tag-254 child (53 bytes) with section flags.
    // Layout:
    //   case() = Int8:
    //     [0]     = AreaPairKind (1=Page, 2=Report, 3=Group, 4=Detail)
    //   f() = Int16 BE for each bool:
    //     [1..2]  = mP (isHeader: 1=header area, 0=footer area)
    //     [3..4]  = mQ (isSection: non-zero=section-level, 0=area-level)
    //     [5..6]  = !suppress (1=visible, 0=suppressed)
    //     [7..8]  = !hideArea (1=visible, 0=hidden)
    //     [9..10] = newPageBefore (non-zero=true)
    //     [11..12]= newPageAfter (non-zero=true)
    //     [13..14]= keepTogether
    //     [15..16]= suppressBlankSection
    //     [17..18]= resetPageNAfter
    //     [19..20]= printAtBottomOfPage
    //     [21..22]= underlay
    //   c() = Int32:
    //     [23..26]= backColour: a set flag (0 = set, 0xFF = none) then B, G, R, the same
    //               layout objects use; checked against the Crystal runtime's colour for
    //               ten sections of seven distinct colours, each matching only this order
    //   f() = Int16 BE:
    //     [27..28]= freeFormPlacement
    //     [49..50]= newPageAfterNRecords (area-level records only)
    // The section's background colour, from bytes 23..26 of the tag-254 child (see the
    // layout above). Section-level records only: an area-level record's slot is unset.
    private static string? ExtractSectionBackColor(TslvRecord sectionProps)
    {
        var ch = sectionProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 27) return null;
        var d = ch.Data;
        if (d[3] == 0 && d[4] == 0) return null;
        return d[23] == 0 ? $"#{d[26]:X2}{d[25]:X2}{d[24]:X2}" : null;
    }

    // An area's own suppress and "hide (drill-down OK)" flags, bytes 5..6 and 7..8 of an
    // area-level record's tag-254 child (see the layout above). Hidden is how a summary
    // report leaves its details out while keeping them for drill-down: Crystal does not
    // print them, and for printing and export it is the same as suppressed. Checked against
    // the runtime's AreaFormat.EnableHideForDrillDown and EnableSuppress for every area in
    // the public and third-party corpora.
    private static bool AreaIsHidden(TslvRecord areaProps)
    {
        var ch = areaProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 9) return false;
        var d = ch.Data;
        if (d[3] != 0 || d[4] != 0) return false;            // a section-level record
        bool suppressed = d[5] == 0 && d[6] == 0;
        bool hidden     = d[7] == 0 && d[8] == 0;
        return suppressed || hidden;
    }

    // An area's own New Page Before and New Page After, bytes 9..10 and 11..12 of an
    // area-level record's tag-254 child, the slots a section's take (see the layout above).
    // A statement's group footer area sets New Page After for the area as a whole, on none
    // of its sections. Checked against the runtime's AreaFormat.EnableNewPageBefore and
    // EnableNewPageAfter for every area of the three corpora.
    private static (bool Before, bool After) AreaNewPage(TslvRecord areaProps)
    {
        var ch = areaProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 13) return (false, false);
        var d = ch.Data;
        if (d[3] != 0 || d[4] != 0) return (false, false);    // a section-level record
        return (d[9] != 0 || d[10] != 0, d[11] != 0 || d[12] != 0);
    }

    // An area's New Page After N Visible Records, the Int16 at 49..50 of an area-level
    // record's tag-254 child; 0 when it is off. Setting it to 7, 9 and 300 on a Details area
    // through the runtime's object model changed these two bytes and nothing else. It agrees
    // with the runtime's AreaFormat.VisibleRecordNumberPerPage, and formula entry 12 with its
    // RecordNumberPerPage formula, for 422 reports: the public and third-party corpora whole,
    // and every report of the private one that sets either, with 150 that do not. Every one
    // of them that sets it does so on a Details area.
    private static int AreaRecordsPerPage(TslvRecord areaProps)
    {
        var ch = areaProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 51) return 0;
        var d = ch.Data;
        if (d[3] != 0 || d[4] != 0) return 0;                  // a section-level record
        return (short)((d[49] << 8) | d[50]);
    }

    // An area's own Reset Page Number After, bytes 17..18 of an area-level record's tag-254
    // child, the slot a section's takes (see the layout above). An invoice's group footer area
    // sets it, with New Page After, on none of its sections; the Crystal runtime numbers each
    // invoice's pages from 1 with the invoice's own page count as the total.
    private static bool AreaResetsPageNumber(TslvRecord areaProps)
    {
        var ch = areaProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 19) return false;
        var d = ch.Data;
        if (d[3] != 0 || d[4] != 0) return false;              // a section-level record
        return d[17] != 0 || d[18] != 0;
    }

    // A section's suppress formula decides only for its own section. An area suppressed or
    // hidden takes all of its sections out whatever their formulas say, so a formula that
    // comes out false does not bring one back: a bill's group header area, hidden, holds a
    // strip whose formula is false for every customer, and Crystal prints it for none.
    //
    // A section with no formula of its own takes its area's, which suppresses the area's
    // sections together; the section's own Suppress still takes it out where the area's formula
    // is false. A statement's group header area has a formula, false for every account, over
    // two spacer sections each suppressed by its own checkbox: the runtime lists the formula on
    // the area and none on the sections, and Crystal prints neither. Read as the section's
    // formula, superseding the checkbox, both printed, pushing the statement down 0.5in.
    private static FormulaHook? SuppressHook(FormulaHook? ownHook, FormulaHook? sectionHook, bool suppressed,
        bool areaHidden) =>
        areaHidden || ownHook is null && suppressed ? null : sectionHook;

    // A section with a suppress formula of its own, in an area with one too, prints only where
    // neither is true: the area's formula takes every section of the area out together, as it
    // does those without a formula. An invoice's footer area, suppressed by "not OnLastRecord",
    // holds a section per rate whose own formula hides it when the rate is blank; Crystal prints
    // the rates under the last invoice only, where they printed under every one. The two are
    // joined as one Crystal-syntax expression; a formula of statements (";"), or one in Basic
    // syntax, cannot be, and keeps the section's own alone as before. One that is nothing but
    // comments decides nothing, and the section's Suppress box does, as for an object: an empty
    // Details under "//OnFirstRecord = FALSE" prints, and takes its height for every record.
    internal static string? EitherSuppresses(string? own, string? area)
    {
        if (own is null || IsCommentsOnly(own))
            return null;
        if (area is null || IsCommentsOnly(area)
            || !IsOneExpression(own) || !IsOneExpression(area))
            return own;
        return $"({area}\r\n) or ({own}\r\n)";
    }

    private static bool IsOneExpression(string formula)
    {
        string code = System.Text.RegularExpressions.Regex.Replace(formula, @"//[^\r\n]*|""[^""]*""|'[^'\r\n]*'", "");
        return !code.Contains(';') && !code.Contains(":=")
            && !System.Text.RegularExpressions.Regex.IsMatch(code,
                @"\bformula\s*=|^\s*(dim|shared|global|local|whileprintingrecords|whilereadingrecords)\b|\bend\s+if\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline);
    }

    // The name of the suppress formula a section takes, given its properties record and its
    // area's, as ParseArea and ParseSection read them.
    internal static string? SectionSuppressFormulaName(TslvRecord sectionProps, TslvRecord areaProps)
    {
        var own = ExtractFormulaHookEntries(sectionProps);
        var area = ExtractFormulaHookEntries(areaProps);
        var hook = own.TryGetValue(0, out var o) ? o : area.TryGetValue(0, out var a) ? a : (FormulaHook?)null;
        return SuppressHook(own.TryGetValue(0, out var ownSuppress) ? ownSuppress : null, hook, ExtractSectionFlags(sectionProps).suppress,
            AreaIsHidden(areaProps))?.Name;
    }

    // A section's Keep Together, the Int16 at 13..14 of a section-level record's tag-254
    // child (see the layout above). It agrees with the runtime's SectionFormat.EnableKeepTogether
    // for every report of all three corpora, the 243 sections that turn it off among them; a
    // record without the slot keeps Crystal's default, on.
    private static bool SectionKeepsTogether(TslvRecord sectionProps)
    {
        var ch = sectionProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 15) return true;
        var d = ch.Data;
        if (d[3] == 0 && d[4] == 0) return true;               // an area-level record
        return d[13] != 0 || d[14] != 0;
    }

    // An area's own Keep Together, the same slot of an area-level record.
    private static bool AreaKeepsTogether(TslvRecord areaProps)
    {
        var ch = areaProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 15) return false;
        var d = ch.Data;
        if (d[3] != 0 || d[4] != 0) return false;              // a section-level record
        return d[13] != 0 || d[14] != 0;
    }

    // Suppress Blank Section on a section whose every object is suppressed outright: it never
    // prints, as if it were suppressed itself. A report header holding one hidden field took
    // its height above the page header, which Crystal starts the page with. So whatever the
    // section's own suppress formula says, which can only hide it more: an invoice's subtotal
    // section, its label and sum both suppressed, takes no room in Crystal where the formula
    // lets it print, while the section under it with the same formula and the option off
    // prints empty. A section with an object a formula decides is left to it.
    internal static bool BlankSectionPrintsNothing(bool suppressBlank,
        IReadOnlyList<Model.Objects.ReportObject> objects) =>
        suppressBlank && objects.Count > 0
        && objects.All(o => o.SuppressOverride == true && o.SuppressFormula is null);

    // A section's Suppress Blank Section, the Int16 at 15..16 of the same child, the slot of
    // the @Suppress_Blank_Section hook. It agrees with the runtime's
    // SectionFormat.EnableSuppressIfBlank for every section the runtime lists in all three
    // corpora, about 3,400 that set it; off in an area-level record and where there is no slot.
    private static bool SectionSuppressesBlank(TslvRecord sectionProps)
    {
        var ch = sectionProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 17) return false;
        var d = ch.Data;
        if (d[3] == 0 && d[4] == 0) return false;              // an area-level record
        return d[15] != 0 || d[16] != 0;
    }

    // A section's Print at Bottom of Page, the Int16 at 19..20 of a section-level record's
    // tag-254 child (see the layout above).
    internal static bool SectionPrintsAtBottomOfPage(TslvRecord sectionProps)
    {
        var ch = sectionProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 21) return false;
        var d = ch.Data;
        if (d[3] == 0 && d[4] == 0) return false;             // an area-level record
        return d[19] != 0 || d[20] != 0;
    }

    // An area's own Print at Bottom of Page, the same slot of an area-level record: a footer
    // area of several sections sets it for the area as a whole.
    internal static bool AreaPrintsAtBottomOfPage(TslvRecord areaProps)
    {
        var ch = areaProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 21) return false;
        var d = ch.Data;
        if (d[3] != 0 || d[4] != 0) return false;             // a section-level record
        return d[19] != 0 || d[20] != 0;
    }

    private static (bool suppress, bool newPageBefore, bool newPageAfter, bool resetPageNumber, bool underlay) ExtractSectionFlags(TslvRecord sectionProps)
    {
        var ch = sectionProps.ParseChildren().FirstOrDefault(c => c.Tag == 254);
        if (ch is null || ch.Data.Length < 13) return (false, false, false, false, false);

        var d = ch.Data;
        bool isSection   = (d[3] != 0 || d[4] != 0);   // mQ non-zero → section-level
        if (!isSection) return (false, false, false, false, false);    // area-level record has no per-section flags

        bool suppress        = (d[5] == 0 && d[6] == 0);   // !suppress == 0 → suppressed
        bool newPageBefore   = (d[9] != 0 || d[10] != 0);
        bool newPageAfter    = (d[11] != 0 || d[12] != 0);
        bool resetPageNumber = d.Length > 18 && (d[17] != 0 || d[18] != 0);  // resetPageNAfter
        // Underlay Following Sections: the Int16 at 21..22, found by turning it on for each
        // of Top5USAunderlay's nine sections through the runtime's object model in turn -
        // each copy differs from the original in that byte of its own section and nowhere else.
        bool underlay        = d.Length > 22 && (d[21] != 0 || d[22] != 0);
        return (suppress, newPageBefore, newPageAfter, resetPageNumber, underlay);
    }

    // After the tag-254 child block, the tag-255 payload holds a sequence of formula
    // hook entries — one per formula-drivable section property, in tag-254 flag order.
    // Each entry is a MUTF-8 formula name (empty when no formula is attached, referenced
    // with an '@' prefix) plus 3 trailer bytes. Crystal names these formulas after the
    // property they drive, confirmed corpus-wide via crystalcli scan's
    // suppress-formula-candidate detector: entry 0 = @Section_Visibility (suppress),
    // 2 = @New_Page_Before, 3 = @New_Page_After, 5 = @Suppress_Blank_Section,
    // 6 = @Reset_Page_N_After, 8 = @Underlay_Section, 9 = @Section_Back_Color,
    // 12 = @New_Page_After_N_Records. Only 0, 2, 3, 9 and 12 are wired to model properties;
    // 5/6/8 are identified but not yet emitted. Returns all entries in one pass,
    // keyed by index (empty entries omitted).
    //
    // Because every section's formula takes its property's name, the name alone does not
    // say which formula an entry means: a report with three suppressed sections has three
    // formulas called Section_Visibility. The trailer does - a flag byte and then a
    // big-endian Int16, the formula's position among the report's formula records (tag
    // 119), with -1 in an empty entry. boyum__ServiceContract's four Section_Visibility
    // hooks point at formulas 94, 95, 96 and 98, which are its two "{Lines.ItemCode}=''"
    // and two "{Lines.ItmsGrpNam}=''" formulas, each against the band it belongs to.
    // Across all three corpora, 7,564 hooks, every ordinal names a formula of the hook's own
    // name and none falls outside the list.
    //
    // An object's properties record (tag-253) is laid out the same way after its tag-252
    // child, with the hooks of the object's own formulas: entry 0 is @Object_Visibility, its
    // Suppress formula, and 10 @Display_String. JournalEntry's debits and credits carry
    // "currentfieldvalue = 0" there, and ServiceContract's titles "{@ContactPerson}=''", as
    // the runtime reports their conditional Suppress formulas.
    private static Dictionary<int, FormulaHook> ExtractFormulaHookEntries(TslvRecord sectionProps, int childTag = 254)
    {
        var result = new Dictionary<int, FormulaHook>();
        var ch254 = sectionProps.ParseChildren().FirstOrDefault(c => c.Tag == childTag);
        if (ch254 is null) return result;

        int pos = 8 + ch254.Data.Length;
        for (int entry = 0; ; entry++)
        {
            string? name = sectionProps.ReadMutf8String(pos, out int consumed);
            if (consumed <= 0 || name is null) break;   // out of entry space
            int trailer = pos + consumed;
            pos += consumed + 3;   // 3 trailer bytes per entry
            if (name.Length == 0) continue;
            int ordinal = trailer + 2 < sectionProps.Data.Length
                ? (short)((sectionProps.Data[trailer + 1] << 8) | sectionProps.Data[trailer + 2])
                : -1;
            result[entry] = new FormulaHook(name.TrimStart('@'), ordinal);
        }
        return result;
    }

    /// <summary>True when a Crystal-syntax formula holds no code: only blanks and // comments.</summary>
    internal static bool IsCommentsOnly(string formula) =>
        formula.Split('\n').All(line =>
            line.Trim() is var t && (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal)));

    /// <summary>A section property's formula: its name, and its position among the
    /// report's formula records, -1 when the file does not give one.</summary>
    internal readonly record struct FormulaHook(string Name, int Ordinal);

    // Apply the tag-190 placement record that follows an object wrapper.
    //
    // The wrapper's own nested tag-158 carries size but no position - its two spare
    // int32 slots are zero in every object of every corpus file. Position lives here
    // instead, in the record immediately after the wrapper: UInt16 left, UInt16 top,
    // twips, relative to the section. UInt16 rather than int32 is what the record's
    // four-byte length forces, and it is not a limit worth worrying about: it tops out
    // at just over 45 inches, and the largest offset seen anywhere is 20.
    //
    // Every object wrapper examined is followed by one, so a missing record means the
    // caller is looking at the wrong index rather than at an object without a position;
    // the bounds are returned unchanged in that case, which puts the object at the
    // section origin instead of somewhere arbitrary.
    private static ObjectBounds ApplyPlacement(List<TslvRecord> records, int wrapperIndex, ObjectBounds bounds)
    {
        if (wrapperIndex + 1 >= records.Count) return bounds;
        var placement = records[wrapperIndex + 1];
        if (placement.Tag != TagObjectPlacement || placement.Data.Length < 4) return bounds;
        int left = (placement.Data[0] << 8) | placement.Data[1];
        int top  = (placement.Data[2] << 8) | placement.Data[3];
        return bounds with { Left = left, Top = top };
    }

    // Extract ObjectBounds from the nested tag-158 within an object wrapper record
    private static ObjectBounds ExtractObjectBounds(TslvRecord wrapper)
    {
        var children = wrapper.ParseChildren();
        var objHeader = children.FirstOrDefault(r => r.Tag == TagReportObjectHeader);
        if (objHeader == null || objHeader.Data.Length < 16)
            return new ObjectBounds(0, 0, 0, 0);

        // tag-158 data layout:
        //   [0-3]  int32 = object width in twips
        //   [4-7]  int32 = object height in twips
        //   [8-11] int32 = always zero
        //   [12-15] int32 = always zero
        //   [16+]  MUTF-8 string = object name, then a colour/flag trailer
        //
        // The record holds size only. The two zero slots were once read as left/top, but
        // they are zero in every object of every corpus file, and dumping the whole
        // payload shows everything after the name is identical across every object in a
        // report - a colour and flag trailer. Position comes from the tag-190 that
        // follows the wrapper; see ApplyPlacement.
        int width  = objHeader.ReadInt32BE(0);
        int height = objHeader.ReadInt32BE(4);
        if (width < 0) width = 0;
        if (height < 0) height = 0;
        return new ObjectBounds(0, 0, width, height);
    }

    // The tag-169 drawing header ends with where the shape ends: an Int16 BE index of the
    // section it ends in, counted in the order the sections print (report headers, page
    // headers, group headers outermost first, details, group footers innermost first, report
    // footers, page footers), its right edge, and how far down that section it ends, then an
    // Int16. They agree with the runtime's EndSectionName and Bottom for 386 of the public
    // and third-party corpora's 390 lines and boxes; the other four are a box wider than an
    // Int16 holds, whose index reads negative, and lines drawn bottom-up, whose index is a
    // section before their own. Neither is taken as an end.
    private static (int SectionIndex, int BottomTwips)? ExtractShapeEnd(TslvRecord wrapper)
    {
        var header = wrapper.ParseChildren().FirstOrDefault(r => r.Tag == 169);
        if (header is null || header.Data.Length < 8)
            return null;
        int n = header.Data.Length;
        int index = BinaryPrimitives.ReadInt16BigEndian(header.Data.AsSpan(n - 8));
        int bottom = BinaryPrimitives.ReadInt16BigEndian(header.Data.AsSpan(n - 4));
        return index < 0 ? null : (index, bottom);
    }

    // The Int16 that closes the tag-169 drawing header is Extend to Bottom of Section When
    // Printing: 1 where the runtime reports the line or box extended, 0 where it does not.
    private static bool ExtractShapeExtends(TslvRecord wrapper)
    {
        var header = wrapper.ParseChildren().FirstOrDefault(r => r.Tag == 169);
        return header is not null && header.Data.Length >= 8
            && BinaryPrimitives.ReadInt16BigEndian(header.Data.AsSpan(header.Data.Length - 2)) == 1;
    }

    // Like ExtractObjectBounds but keeps the magnitude of negative extents
    // (lines/boxes drawn from the far corner) instead of clamping to zero.
    // Shape wrappers nest one level deeper than other objects:
    // tag-170/172 → tag-169 drawing header → tag-158 bounds.
    private static ObjectBounds ExtractShapeBounds(TslvRecord wrapper)
    {
        var children = wrapper.ParseChildren();
        var objHeader = children.FirstOrDefault(r => r.Tag == TagReportObjectHeader)
                        ?? children.SelectMany(c => c.ParseChildren())
                            .FirstOrDefault(r => r.Tag == TagReportObjectHeader);
        if (objHeader == null || objHeader.Data.Length < 16)
            return new ObjectBounds(0, 0, 0, 0);
        int width  = Math.Abs(objHeader.ReadInt32BE(0));
        int height = Math.Abs(objHeader.ReadInt32BE(4));
        return new ObjectBounds(0, 0, width, height);
    }

    private static string ExtractObjectName(TslvRecord wrapper)
    {
        var children = wrapper.ParseChildren();
        var objHeader = children.FirstOrDefault(r => r.Tag == TagReportObjectHeader);
        if (objHeader == null || objHeader.Data.Length < 16) return string.Empty;
        // Name starts at offset 16 (after the 4 int32s: width, height, left, top)
        return objHeader.ReadMutf8String(16, out _) ?? string.Empty;
    }

    /// <summary>
    /// Scan the raw tag-122 data for the prompt text and any static pick-list entries.
    ///
    /// Layout (empirically derived from Boyum IT and benbrahim777 corpus files):
    ///   The data is a mix of TSLV child records and raw MUTF-8 strings.
    ///   MUTF-8 strings: BE-Int32 length (including null) + UTF-8 bytes + null.
    ///   The pick-list entries are the longest run of BACK-TO-BACK consecutive strings;
    ///   scattered/isolated strings are internal labels, range refs, or COM refs.
    ///   The prompt text ends with ':' and appears elsewhere in the data.
    ///   Some parameters store value+label pairs (short value, longer label);
    ///   those are detected and paired so SSRS gets both <Value> and <Label>.
    /// </summary>
    private static (string Prompt, System.Collections.Generic.IReadOnlyList<(string Value, string Label)> PickList)
        ExtractParamPickList(byte[] data, string paramName)
    {
        // Pass 1: collect all MUTF-8 strings with their byte offsets
        var all = new System.Collections.Generic.List<(int Start, int End, string Text)>();
        for (int i = 0; i < data.Length - 6; i++)
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i));
            if (n < 2 || n > 200 || i + 4 + n > data.Length) continue;
            bool ok = true;
            for (int j = i + 4; j < i + 4 + n - 1; j++)
                if (data[j] < 0x20) { ok = false; break; }
            if (!ok || data[i + 4 + n - 1] != 0) continue;
            string s = System.Text.Encoding.UTF8.GetString(data, i + 4, n - 1);
            if (s.Length >= 2 && s.Any(c => char.IsLetter(c)))
                all.Add((i, i + 4 + n, s));
        }

        // Extract prompt text (ends with ':') from anywhere in the data
        string prompt = string.Empty;
        foreach (var (_, _, text) in all)
        {
            if (text.EndsWith(':') && prompt.Length == 0)
                prompt = text[..^1].Trim();
        }

        // Pass 2: find the longest run of CONSECUTIVE strings (each starts exactly where prev ended)
        string nameCore = paramName.Trim('@', '$', '[', ']').Trim();
        var best = new System.Collections.Generic.List<string>();
        var cur  = new System.Collections.Generic.List<string>();
        int prevEnd = -1;
        foreach (var (start, end, text) in all)
        {
            // Skip non-value strings even inside a run
            if (text == paramName || text == nameCore ||
                text.StartsWith("crobj://") || text.EndsWith(':') ||
                text.Contains('.') && text.Contains(' ') == false) // "Table.Column" refs
            {
                prevEnd = -1; cur.Clear();
                continue;
            }
            if (start == prevEnd)
                cur.Add(text);
            else
            {
                cur.Clear();
                cur.Add(text);
            }
            prevEnd = end;
            if (cur.Count > best.Count)
                best = [.. cur];
        }

        if (best.Count < 2)
            return (prompt, System.Array.Empty<(string, string)>());

        // Detect value+label pairs: even count, first half are word-prefixes of second half
        var pickList = new System.Collections.Generic.List<(string Value, string Label)>();
        int half = best.Count / 2;
        bool isPaired = best.Count % 2 == 0 && half >= 2 &&
            Enumerable.Range(0, half).All(i =>
                best[i + half].StartsWith(best[i], System.StringComparison.OrdinalIgnoreCase) &&
                best[i + half].Length > best[i].Length);

        if (isPaired)
        {
            for (int i = 0; i < half; i++)
                pickList.Add((best[i], best[i + half]));
        }
        else
        {
            foreach (var v in best)
                pickList.Add((v, v));
        }

        return (prompt, pickList);
    }

    private static SectionKind DecodeAreaKind(int areaPairTag, TslvRecord areaCodeRec)
    {
        // AreaCode (tag 156): AreaPairCode data + bool isHeader
        // AreaPairCode: int8u = AreaPairKind value, int16u = group level
        if (areaCodeRec.Data.Length < 4) return SectionKind.Unknown;
        bool isHeader = areaCodeRec.ReadInt16BE(3) != 0;  // bool as int16u after AreaPairCode (3 bytes)

        return areaPairTag switch
        {
            TagReportAreaStart => isHeader ? SectionKind.ReportHeader : SectionKind.ReportFooter,
            TagPageAreaStart => isHeader ? SectionKind.PageHeader : SectionKind.PageFooter,
            TagDetailAreaStart => SectionKind.Detail,
            TagGroupAreaStart => isHeader ? SectionKind.GroupHeader : SectionKind.GroupFooter,
            _ => SectionKind.Unknown
        };
    }

    // --- Builder types ---

    private sealed class ReportBuilder
    {
        public string ReportTitle { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string ReportComments { get; set; } = string.Empty;
        public PageLayoutBuilder Page { get; } = new();
        public List<DataSource> DataSources { get; } = [];
        public List<TableLink> TableLinks { get; } = [];
        public List<ReportField> Fields { get; } = [];
        public List<GroupDefinition> Groups { get; } = [];
        // Group area pairs by the level their AreaPairCode gives: those of a group with no
        // field, which do not print, and the level of each real group's (see ExtractGroups).
        public HashSet<int> GroupAreasWithoutGroup { get; } = [];
        public Dictionary<int, int> GroupLevelOfArea { get; } = [];
        public List<SortField> SortFields { get; } = [];
        public List<SectionBuilder> Sections { get; } = [];
        public string? RecordSelectionFormula { get; set; }
        public string? GroupSelectionFormula { get; set; }
        public bool ConvertDatabaseNulls { get; set; } = true;
        public bool ConvertOtherNulls { get; set; } = true;
        public bool CaseInsensitiveStrings { get; set; } = true;
        public bool SuppressIfNoRecords { get; set; }
        public DetailColumns? DetailColumns { get; set; }

        /// <summary>All formula display names → Crystal text, including internal formulas
        /// (e.g. section visibility) that are not exposed as report fields.</summary>
        public Dictionary<string, string> FormulaTexts { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>See <see cref="ReportDefinition.FontStandIns"/>.</summary>
        public Dictionary<string, string> FontStandIns { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Every formula record in file order, as a section's formula hook counts
        /// them; null for a record with no name. Unlike <see cref="FormulaTexts"/> this keeps
        /// formulas that share a name apart.</summary>
        public List<(string Name, string Text)?> FormulasByOrdinal { get; } = [];

        /// <summary>Running totals whose reset (true) or evaluate condition is a formula, with
        /// its position among the formula records, for its text once they are all read.</summary>
        public List<(RunningTotalField Field, bool Reset, int Ordinal)> RunningTotalFormulas { get; } = [];

        /// <summary>Set from the first numeric-format record that names its separators.</summary>
        public string? NumberLanguage { get; set; }

        public string? PrinterName { get; set; }
        public int? PrinterResolution { get; set; }

        /// <summary>Each percentage summary's column, the group it is in (1 the outermost) and
        /// the group whose total it is a share of (0 the grand total); see ExtractPercentageBases.</summary>
        public List<(string Column, int Group, int Base)> PercentageBases { get; } = [];

        /// <summary>Each line and box with the section index and bottom its drawing header
        /// gives for its end (see ExtractShapeEnd), resolved once every section is read.</summary>
        public List<(Model.Objects.ShapeObject Shape, int SectionIndex, int BottomTwips)> ShapeEnds { get; } = [];

        public ReportDefinition ToModel()
        {
            foreach (var (field, reset, ordinal) in RunningTotalFormulas)
                if (ordinal >= 0 && ordinal < FormulasByOrdinal.Count && FormulasByOrdinal[ordinal] is { } formula)
                {
                    if (reset) field.ResetCondition = formula.Text;
                    else field.EvaluateCondition = formula.Text;
                }
            var sections = Sections.Select(s => s.ToModel(FormulaTexts, FormulasByOrdinal)).ToList();
            ResolveShapeEnds(sections);
            return new()
            {
                ReportTitle = ReportTitle,
                Author = Author,
                ReportComments = ReportComments,
                Language = NumberLanguage,
                CrVersion = 0,  // version extraction not yet implemented
                Page = Page.ToModel(),
                PrinterName = PrinterName,
                PrinterResolution = PrinterResolution,
                DataSources = DataSources,
                TableLinks = TableLinks,
                Fields = Fields,
                Groups = Groups,
                SortFields = SortFields,
                Sections = sections,
                RecordSelectionFormula = RecordSelectionFormula,
                GroupSelectionFormula = GroupSelectionFormula,
                ConvertDatabaseNulls = ConvertDatabaseNulls,
                ConvertOtherNulls = ConvertOtherNulls,
                FontStandIns = FontStandIns,
                CaseInsensitiveStrings = CaseInsensitiveStrings,
                SuppressIfNoRecords = SuppressIfNoRecords,
                DetailColumns = DetailColumns
            };
        }

        // A shape's end counts sections in the order they print; the file holds them area by
        // area. Only an end in a later section than the shape's own is kept.
        private void ResolveShapeEnds(List<Section> sections)
        {
            if (ShapeEnds.Count == 0)
                return;
            var printOrder = sections
                .OrderBy(s => s.Type switch
                {
                    SectionType.ReportHeader => 0,
                    SectionType.PageHeader => 1,
                    SectionType.GroupHeader => 2,
                    SectionType.Details => 3,
                    SectionType.GroupFooter => 4,
                    SectionType.ReportFooter => 5,
                    SectionType.PageFooter => 6,
                    _ => 7,
                })
                .ThenBy(s => s.Type == SectionType.GroupFooter ? -s.GroupLevel : s.GroupLevel)
                .ToList();
            foreach (var (shape, index, bottom) in ShapeEnds)
            {
                int own = printOrder.FindIndex(s => s.Objects.Contains(shape));
                if (own < 0 || index <= own || index >= printOrder.Count)
                    continue;
                shape.EndSection = printOrder[index];
                shape.EndBottomTwips = bottom;
            }
        }
    }

    private sealed class PageLayoutBuilder
    {
        public int WidthTwips { get; set; } = 12240;
        public int HeightTwips { get; set; } = 15840;
        // The margins of a file with no margin record (see ResolveMargins): 240 twips, a
        // sixth of an inch, the runtime's default margin when no printer says otherwise.
        //
        // Half an inch was assumed once, and it is not a harmless difference. Object
        // positions are relative to the page body, so too generous a margin narrows the
        // body until content that Crystal fits on the page no longer fits on ours. The
        // reference report's own columns need 10.45 inches, which half-inch margins do
        // not leave room for on a landscape page.
        public int TopMarginTwips { get; set; } = 240;
        public int BottomMarginTwips { get; set; } = 240;
        public int LeftMarginTwips { get; set; } = 240;
        public int RightMarginTwips { get; set; } = 240;
        public PageOrientation Orientation { get; set; } = PageOrientation.Portrait;
        public bool PaperFromPrinter { get; set; }

        public PageLayout ToModel() => new()
        {
            PaperFromPrinter = PaperFromPrinter,
            WidthTwips = WidthTwips,
            HeightTwips = HeightTwips,
            TopMarginTwips = TopMarginTwips,
            BottomMarginTwips = BottomMarginTwips,
            LeftMarginTwips = LeftMarginTwips,
            RightMarginTwips = RightMarginTwips,
            Orientation = Orientation
        };
    }

    private sealed class SectionBuilder
    {
        public SectionKind Kind { get; init; }
        public int GroupLevel { get; init; }
        public int HeightTwips { get; set; }
        public bool Suppress { get; set; }
        public bool NewPageBefore { get; set; }
        public bool NewPageAfter { get; set; }
        public bool ResetPageNumber { get; set; }
        public bool PrintAtBottomOfPage { get; set; }
        public bool Underlay { get; set; }
        public bool KeepTogether { get; set; } = true;
        public bool AreaKeepTogether { get; set; }
        public bool SuppressBlank { get; set; }
        public bool RepeatGroupHeader { get; set; }
        public string Name { get; set; } = string.Empty;
        public FormulaHook? SuppressFormulaHook { get; set; }
        // The area's suppress formula, where the section has one of its own as well.
        public FormulaHook? AreaSuppressFormulaHook { get; set; }
        public FormulaHook? NewPageBeforeFormulaHook { get; set; }
        public FormulaHook? NewPageAfterFormulaHook { get; set; }
        public FormulaHook? BackColorFormulaHook { get; set; }
        public int NewPageAfterRecords { get; set; }
        public FormulaHook? NewPageAfterRecordsFormulaHook { get; set; }
        public string? BackColor { get; set; }
        public List<Model.Objects.ReportObject> Objects { get; } = [];
        public Dictionary<Model.Objects.ReportObject, FormulaHook> ObjectSuppressHooks { get; } = [];
        public HashSet<Model.Objects.ReportObject> ObjectsSuppressedByBox { get; } = [];
        public Dictionary<Model.Objects.ReportObject, FormulaHook> ObjectDateOrderHooks { get; } = [];
        public Dictionary<Model.Objects.ReportObject, CurrencySymbolHooks> ObjectCurrencySymbolHooks { get; } = [];
        public Dictionary<Model.Objects.ReportObject, FontAndLineHooks> ObjectFontAndLineHooks { get; } = [];

        public Section ToModel(Dictionary<string, string>? formulaTexts = null,
            List<(string Name, string Text)?>? formulasByOrdinal = null) => new()
        {
            Type = KindToSectionType(Kind),
            GroupLevel = GroupLevel,
            HeightTwips = HeightTwips,
            Suppress = Suppress || PrintsNothing(formulaTexts, formulasByOrdinal),
            NewPageBefore = NewPageBefore,
            NewPageAfter = NewPageAfter,
            ResetPageNumber = ResetPageNumber,
            PrintAtBottomOfPage = PrintAtBottomOfPage,
            Underlay = Underlay,
            KeepTogether = KeepTogether,
            AreaKeepTogether = AreaKeepTogether,
            SuppressBlank = SuppressBlank,
            RepeatGroupHeader = RepeatGroupHeader,
            // A formula is no use on a section that never prints, and would decide it instead of
            // the checkbox (see PrintsNothing).
            SuppressFormula = PrintsNothing(formulaTexts, formulasByOrdinal) ? null
                : EitherSuppresses(ResolveFormulaText(SuppressFormulaHook, formulaTexts, formulasByOrdinal),
                ResolveFormulaText(AreaSuppressFormulaHook, formulaTexts, formulasByOrdinal)),
            NewPageBeforeFormula = ResolveFormulaText(NewPageBeforeFormulaHook, formulaTexts, formulasByOrdinal),
            NewPageAfterFormula = ResolveFormulaText(NewPageAfterFormulaHook, formulaTexts, formulasByOrdinal),
            BackColorFormula = ResolveFormulaText(BackColorFormulaHook, formulaTexts, formulasByOrdinal),
            NewPageAfterRecords = NewPageAfterRecords,
            NewPageAfterRecordsFormula = ResolveFormulaText(NewPageAfterRecordsFormulaHook, formulaTexts, formulasByOrdinal)
                is { } recordsFormula && !IsCommentsOnly(recordsFormula) ? recordsFormula : null,
            BackColor = BackColor,
            Objects = ResolveObjectFormulas(formulaTexts, formulasByOrdinal)
        };

        private bool PrintsNothing(Dictionary<string, string>? formulaTexts,
            List<(string Name, string Text)?>? formulasByOrdinal) =>
            BlankSectionPrintsNothing(SuppressBlank, ResolveObjectFormulas(formulaTexts, formulasByOrdinal));

        private List<Model.Objects.ReportObject> ResolveObjectFormulas(Dictionary<string, string>? formulaTexts,
            List<(string Name, string Text)?>? formulasByOrdinal)
        {
            foreach (var (obj, hook) in ObjectSuppressHooks)
            {
                obj.SuppressFormula = ResolveFormulaText(hook, formulaTexts, formulasByOrdinal);
                // A formula that is nothing but comments decides nothing, and Crystal goes by
                // the box: a field whose suppress formula was commented out stays suppressed
                // when the box is ticked, and prints when it is not.
                if (obj.SuppressFormula is not null && IsCommentsOnly(obj.SuppressFormula))
                {
                    obj.SuppressFormula = null;
                    if (ObjectsSuppressedByBox.Contains(obj)) obj.SuppressOverride = true;
                }
            }
            foreach (var (obj, hook) in ObjectDateOrderHooks)
                if (ResolveFormulaText(hook, formulaTexts, formulasByOrdinal) is { } text && !IsCommentsOnly(text))
                    obj.Format = obj.Format with { DateOrderFormula = text };
            foreach (var (obj, hooks) in ObjectCurrencySymbolHooks)
            {
                string? Text(FormulaHook? hook) =>
                    ResolveFormulaText(hook, formulaTexts, formulasByOrdinal) is { } t && !IsCommentsOnly(t) ? t : null;
                obj.Format = obj.Format with
                {
                    CurrencySymbolTypeFormula = Text(hooks.Type),
                    CurrencySymbolFormula = Text(hooks.Symbol),
                };
            }
            foreach (var (obj, hooks) in ObjectFontAndLineHooks)
            {
                string? Text(FormulaHook? hook) =>
                    ResolveFormulaText(hook, formulaTexts, formulasByOrdinal) is { } t && !IsCommentsOnly(t) ? t : null;
                obj.Format = obj.Format with
                {
                    FontSizeFormula = Text(hooks.Size),
                    FontStyleFormula = Text(hooks.Style),
                    BorderTopFormula = Text(hooks.Top),
                    BorderBottomFormula = Text(hooks.Bottom),
                };
            }
            return Objects;
        }

        // By ordinal, which picks out the one formula among several of the same name - see
        // ExtractFormulaHookEntries - and by name only where the ordinal does not lead to a
        // formula of that name, which by name alone is the last one read.
        private static string? ResolveFormulaText(FormulaHook? hook, Dictionary<string, string>? formulaTexts,
            List<(string Name, string Text)?>? formulasByOrdinal)
        {
            if (hook is not { } h) return null;
            if (formulasByOrdinal is not null && h.Ordinal >= 0 && h.Ordinal < formulasByOrdinal.Count
                && formulasByOrdinal[h.Ordinal] is { } byOrdinal
                && string.Equals(byOrdinal.Name, h.Name, StringComparison.OrdinalIgnoreCase))
                return byOrdinal.Text;
            return formulaTexts is not null && formulaTexts.TryGetValue(h.Name, out var text) ? text : null;
        }

        private static SectionType KindToSectionType(SectionKind k) => k switch
        {
            SectionKind.ReportHeader => SectionType.ReportHeader,
            SectionKind.ReportFooter => SectionType.ReportFooter,
            SectionKind.PageHeader => SectionType.PageHeader,
            SectionKind.PageFooter => SectionType.PageFooter,
            SectionKind.Detail => SectionType.Details,
            SectionKind.GroupHeader => SectionType.GroupHeader,
            SectionKind.GroupFooter => SectionType.GroupFooter,
            _ => SectionType.Details
        };
    }
}
