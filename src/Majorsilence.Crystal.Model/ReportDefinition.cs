using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Model;

public sealed class ReportDefinition
{
    public string ReportTitle { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public string ReportComments { get; init; } = string.Empty;
    public int CrVersion { get; init; }

    /// <summary>
    /// BCP 47 tag chosen to carry the number separators the file records, emitted as RDL's
    /// report-level Language. It is a separator carrier, not a claim about where the report
    /// is from: .NET substitutes the culture's own separators for "," and "." in a format
    /// string, so a report whose numbers use "." for thousands and "," for decimals can only
    /// be formatted correctly by naming a culture that spells them that way. Null when the
    /// file records no separators to go on.
    /// </summary>
    public string? Language { get; init; }

    public PageLayout Page { get; set; } = new();

    /// <summary>
    /// The printer the template is set for, or null when it is set for no printer (Crystal's
    /// "No Printer", which formats for the screen). Crystal formats a report set for a printer
    /// against a printer and one set for none against the screen, and text measures
    /// differently on the two: see RdlConverter's line pitch. Empty for a template that names
    /// no printer and is not set for No Printer either, which Crystal formats against the
    /// default printer.
    /// </summary>
    public string? PrinterName { get; init; }

    /// <summary>
    /// The resolution the template's printer settings ask for, in dots an inch; null where
    /// they name none. Crystal measures the text of a report set for a printer at it where the
    /// printer offers it (see RdlConverter's line breaks).
    /// </summary>
    public int? PrinterResolution { get; init; }

    public List<DataSource> DataSources { get; init; } = [];

    /// <summary>
    /// How the report's tables are joined, in the order the links apply. Empty for a report
    /// that reads one table, and for one whose links the file does not record.
    /// </summary>
    public List<TableLink> TableLinks { get; init; } = [];

    public List<ReportField> Fields { get; init; } = [];
    public List<GroupDefinition> Groups { get; init; } = [];
    public List<SortField> SortFields { get; init; } = [];
    public List<Section> Sections { get => _sections; init => _sections = value; }
    private List<Section> _sections = [];

    /// <summary>The same report with other sections.</summary>
    public ReportDefinition WithSections(List<Section> sections)
    {
        var copy = (ReportDefinition)MemberwiseClone();
        copy._sections = sections;
        return copy;
    }

    public string? RecordSelectionFormula { get; set; }
    public string? GroupSelectionFormula { get; set; }

    /// <summary>
    /// The report's "Convert Database NULL Values to Default" option: a null database value
    /// reads as "" or 0. True when the file does not say, which is how a null was always taken.
    /// </summary>
    public bool ConvertDatabaseNulls { get; init; } = true;

    /// <summary>
    /// The report's "Convert Other NULL Values to Default" option: a formula that comes out
    /// null prints, and reads in the formulas that use it, as "" or 0.
    /// </summary>
    public bool ConvertOtherNulls { get; init; } = true;

    /// <summary>
    /// The fonts the report names, each with the family Windows prints it in where the font is
    /// not installed: Times New Roman for a roman face, Courier New for a fixed-pitch one, Arial
    /// for the rest. The report records each font's kind beside its name for this.
    /// </summary>
    public IReadOnlyDictionary<string, string> FontStandIns { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The report's "Database Server is Case-Insensitive" option: its formulas and selection
    /// compare strings without regard to case ("a" = "A"). True when the file does not say, as
    /// Crystal makes a new report.
    /// </summary>
    public bool CaseInsensitiveStrings { get; init; } = true;

    /// <summary>
    /// The report's "Suppress Printing If No Records" option: given no records it prints
    /// nothing at all, a subreport neither its sections nor the pass Crystal otherwise makes
    /// over them.
    /// </summary>
    public bool SuppressIfNoRecords { get; init; }

    /// <summary>
    /// Crystal's "Format with Multiple Columns" on the Details: each record prints in a cell of
    /// this size, several to the page's width, as on a sheet of mailing labels. Null for a
    /// report that prints its details one to the page's width.
    /// </summary>
    public DetailColumns? DetailColumns { get; init; }

    /// <summary>
    /// Finds a subreport by name anywhere in the report tree (recursively, since a
    /// subreport can itself contain nested subreports). Subreports are only ever
    /// reachable via <see cref="SubreportObject.Report"/> on the objects placed in
    /// each section — there is no separate flat subreport list on the model.
    /// </summary>
    public ReportDefinition? FindSubreport(string name)
    {
        foreach (var section in Sections)
        {
            foreach (var sub in section.Objects.OfType<SubreportObject>())
            {
                if (string.Equals(sub.SubreportName, name, StringComparison.OrdinalIgnoreCase))
                    return sub.Report;

                var nested = sub.Report?.FindSubreport(name);
                if (nested is not null)
                    return nested;
            }
        }
        return null;
    }

    /// <summary>
    /// Whether Crystal reads a table when it runs the report. It reads the tables a link joins
    /// and the ones something the report prints, groups, sorts or selects by takes a field
    /// from; a table no link reaches and nothing reads is left out of the query, so its rows do
    /// not multiply the report's records. A formula placed nowhere reads nothing: a table only
    /// such a formula names is left out too. A report that reads no table keeps them all, and
    /// so does one whose fields all name a table it does not list: a report moved to another
    /// table can keep the first one's name in its fields.
    /// </summary>
    public bool ReadsTable(string alias)
    {
        var read = TablesRead();
        if (read.Count == 0 || read.Contains(alias)) return true;
        var tables = DataSources.SelectMany(d => d.Tables).ToList();
        return tables.Count > 0 && !tables.Any(t => read.Contains(t.Alias.Length > 0 ? t.Alias : t.Name));
    }

    private HashSet<string> TablesRead()
    {
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in TableLinks)
        {
            read.Add(link.SourceTable);
            read.Add(link.TargetTable);
        }

        var databaseFields = Fields.OfType<DatabaseField>().Where(f => f.TableName.Length > 0).ToList();
        var objects = Sections.SelectMany(s => s.Objects).ToList();
        // What a chart or a cross-tab reads is not followed here: with either, every table a
        // field is declared for counts as read.
        if (objects.Any(o => o is ChartObject or CrossTabObject))
        {
            read.UnionWith(databaseFields.Select(f => f.TableName));
            return read;
        }

        // Every place the report itself names a field: a name on its own (an object's field, a
        // group, a sort, a running total's field) or formula text with its {references}.
        var names = new List<string>();
        var texts = new List<string?> { RecordSelectionFormula, GroupSelectionFormula };
        foreach (var section in Sections)
            texts.AddRange([section.SuppressFormula, section.NewPageBeforeFormula, section.NewPageAfterFormula,
                section.NewPageAfterRecordsFormula, section.BackColorFormula]);
        foreach (var o in objects)
        {
            texts.AddRange([o.SuppressFormula, o.Format.FontSizeFormula, o.Format.FontStyleFormula,
                o.Format.BorderTopFormula, o.Format.BorderBottomFormula]);
            if (o is FieldObject field) names.Add(field.FieldName);
            if (o is TextObject text) texts.Add(text.Text);
            if (o is SubreportObject sub) names.AddRange(sub.Links.Values);
        }
        foreach (var group in Groups)
        {
            names.Add(group.TableName.Length > 0 ? $"{group.TableName}.{group.FieldName}" : group.FieldName);
            texts.Add(group.SortOrderFormula);
        }
        foreach (var sort in SortFields)
            names.Add(sort.TableName.Length > 0 ? $"{sort.TableName}.{sort.FieldName}" : sort.FieldName);
        foreach (var total in Fields.OfType<RunningTotalField>())
        {
            names.Add(total.SummarizedFieldName);
            texts.AddRange([total.EvaluateCondition, total.ResetCondition]);
        }

        // Formulas those name, and the ones these name in turn, add their own text.
        var formulas = Fields.OfType<FormulaField>().ToList();
        var followed = new HashSet<FormulaField>();
        bool Names(string name) =>
            names.Any(n => string.Equals(n.TrimStart('{').TrimEnd('}'), name, StringComparison.OrdinalIgnoreCase))
            || texts.Any(t => t is not null && t.Contains("{" + name + "}", StringComparison.OrdinalIgnoreCase));
        for (bool added = true; added;)
        {
            added = false;
            foreach (var formula in formulas)
                if (!followed.Contains(formula) && Names("@" + formula.Name))
                {
                    followed.Add(formula);
                    texts.Add(formula.FormulaText);
                    added = true;
                }
        }

        foreach (var f in databaseFields)
            if (Names($"{f.TableName}.{f.ColumnName}") || Names($"{f.TableName}.{f.Name}") || Names(f.Name))
                read.Add(f.TableName);
        return read;
    }
}

public sealed class DetailColumns
{
    public int WidthTwips { get; init; }
    public int HeightTwips { get; init; }
    public int HorizontalGapTwips { get; init; }
    public int VerticalGapTwips { get; init; }

    /// <summary>
    /// Crystal's Printing Direction: Down then Across fills a column before starting the next;
    /// Across then Down fills a row of cells first.
    /// </summary>
    public bool DownThenAcross { get; init; }
}

public sealed class PageLayout
{
    public int WidthTwips { get; init; } = 12240;
    public int HeightTwips { get; init; } = 15840;
    public int TopMarginTwips { get; init; } = 720;
    public int BottomMarginTwips { get; init; } = 720;
    public int LeftMarginTwips { get; init; } = 720;
    public int RightMarginTwips { get; init; } = 720;
    public PageOrientation Orientation { get; init; } = PageOrientation.Portrait;

    /// <summary>
    /// The template prints on its printer's default paper. Crystal then takes the page from
    /// whichever printer the report is formatted against, so <see cref="WidthTwips"/> and
    /// <see cref="HeightTwips"/> are only the page the designer's printer had.
    /// </summary>
    public bool PaperFromPrinter { get; init; }
}

public enum PageOrientation { Portrait, Landscape }
