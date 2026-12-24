using System.Data;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Runtime;

/// <summary>
/// Takes a parsed .rpt (<see cref="ReportDefinition"/>) from bake-time overrides through
/// to RDL text, with no dependency on any specific render engine — callers (headless
/// PDF export, an interactive Avalonia viewer, etc.) each own the final "hand this RDL to
/// an engine and render" step themselves.
/// </summary>
public static class RenderPrep
{
    /// <summary>
    /// Applies to the model BEFORE <see cref="RdlConverter.Convert"/>, since RDL expresses
    /// these as static XML rather than something settable at render time. Table data and
    /// parameters are render-time concerns instead (RunGetData reads parameters directly,
    /// and SetData pushes table data straight onto the parsed RDL Report object) — neither
    /// ever touches this model, so they aren't handled here.
    /// </summary>
    /// <returns>
    /// One line per override that named nothing in the report (an object, formula, field,
    /// subreport or subreport parameter that does not exist). Such an override is skipped,
    /// not fatal, and the caller decides whether to surface the list.
    /// </returns>
    public static IReadOnlyList<string> ApplyBakeTimeOverrides(ReportDefinition report, RuntimeOverrides overrides)
    {
        var warnings = new List<string>();

        if (overrides.RecordSelectionFormula is not null)
            report.RecordSelectionFormula = overrides.RecordSelectionFormula;

        if (overrides.SortByFieldName is not null)
            ApplySortBy(report, overrides.SortByFieldName, warnings);

        ApplyFormulaText(report, overrides, warnings);

        var lookups = new ObjectLookups(overrides);
        ApplyObjectOverrides(report, overrides, lookups);
        foreach (var sub in AllSubreports(report))
            ApplyObjectOverrides(sub, overrides, lookups);
        lookups.ReportUnmatched(warnings);

        ApplySubreportParameters(report, overrides, warnings);

        if (overrides.PrinterPaper is { } paper && report.Page.PaperFromPrinter)
            report.Page = OnPaper(report.Page, paper);
        return warnings;
    }

    /// <summary>
    /// Sets the direction of each group whose sort direction formula turns on a parameter, from
    /// the values the report is rendered with (<see cref="ParameterCoercion.Coerce"/>) and the
    /// report's own defaults. Before <see cref="RdlConverter.Convert"/>, which writes the
    /// group's sort. A group whose direction cannot be told keeps the one it is stored with.
    /// </summary>
    public static void ApplyGroupDirections(ReportDefinition report, System.Collections.IDictionary? parameters)
    {
        object? Value(string name)
        {
            var field = report.Fields.OfType<ParameterField>()
                .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
            if (field is null) return null;
            string key = RdlConverter.ParameterRdlName(field);
            if (parameters?.Contains(key) == true) return parameters[key];
            return string.IsNullOrEmpty(field.DefaultValue) ? null
                : ParameterCoercion.Coerce(report, new Dictionary<string, object?> { [field.Name] = field.DefaultValue }).Values?[key];
        }

        foreach (var group in report.Groups)
            if (GroupSortFormula.Direction(group.SortOrderFormula, Value) is { } direction)
                group.SortOrder = direction;
    }

    // The page on the given paper, turned the way the template's page is turned.
    private static PageLayout OnPaper(PageLayout page, PaperSize paper)
    {
        int shortSide = Math.Min(paper.WidthTwips, paper.HeightTwips);
        int longSide = Math.Max(paper.WidthTwips, paper.HeightTwips);
        bool landscape = page.WidthTwips > page.HeightTwips;
        return new PageLayout
        {
            WidthTwips = landscape ? longSide : shortSide,
            HeightTwips = landscape ? shortSide : longSide,
            TopMarginTwips = page.TopMarginTwips,
            BottomMarginTwips = page.BottomMarginTwips,
            LeftMarginTwips = page.LeftMarginTwips,
            RightMarginTwips = page.RightMarginTwips,
            Orientation = landscape ? PageOrientation.Landscape : PageOrientation.Portrait,
            PaperFromPrinter = true,
        };
    }

    // What the real engine's callers do: SortFields[0].Field = the field. Crystal's sort list
    // puts each group's own sort first, so on a grouped report that re-points the first
    // group, regrouping the report on the field (a date field it refuses, since a date group
    // needs date options). On a report with record sorts and no groups it replaces the first
    // record sort. On a report with neither, the list is empty and the runtime raises an
    // error, which its callers log; here it is a warning and nothing changes. Measured by
    // making each change through the runtime and reading the result back.
    private static void ApplySortBy(ReportDefinition report, string sortBy, List<string> warnings)
    {
        string name = sortBy.Trim().Trim('{', '}');
        int dot = name.IndexOf('.');
        string? table = dot >= 0 ? name[..dot] : null;
        string column = dot >= 0 ? name[(dot + 1)..] : name;

        // A column the report uses, or else any column of its tables, which then becomes a
        // field of the report so the sort has something to read.
        var field = report.Fields.OfType<DatabaseField>().FirstOrDefault(f =>
            string.Equals(f.ColumnName, column, StringComparison.OrdinalIgnoreCase)
            && (table is null || string.Equals(f.TableName, table, StringComparison.OrdinalIgnoreCase)));
        if (field is null)
        {
            var match = report.DataSources.SelectMany(ds => ds.Tables)
                .Where(t => table is null || string.Equals(t.Alias.Length > 0 ? t.Alias : t.Name, table, StringComparison.OrdinalIgnoreCase))
                .SelectMany(t => t.Columns.Select(c => (Table: t, Column: c)))
                .FirstOrDefault(p => string.Equals(p.Column.Name, column, StringComparison.OrdinalIgnoreCase));
            if (match.Table is not null)
            {
                field = new DatabaseField
                {
                    Name = match.Column.Name,
                    ColumnName = match.Column.Name,
                    TableName = match.Table.Alias.Length > 0 ? match.Table.Alias : match.Table.Name,
                    DataType = match.Column.DataType
                };
                report.Fields.Add(field);
            }
        }
        if (field is null)
        {
            warnings.Add($"SortByFieldName: no database field '{sortBy}' in the report");
            return;
        }

        if (report.Groups.Count > 0)
        {
            if (field.DataType == "DateTime")
            {
                warnings.Add($"SortByFieldName: '{sortBy}' is a date; the report's first sort is its first group's, and Crystal does not regroup on a date this way");
                return;
            }
            report.Groups[0].FieldName = field.ColumnName;
            report.Groups[0].TableName = field.TableName;
        }
        else if (report.SortFields.Count > 0)
        {
            report.SortFields[0].FieldName = field.ColumnName;
            report.SortFields[0].TableName = field.TableName;
        }
        else
        {
            warnings.Add($"SortByFieldName: the report defines no sort fields, so there is none to replace");
        }
    }

    private static void ApplyFormulaText(ReportDefinition report, RuntimeOverrides overrides, List<string> warnings)
    {
        if (overrides.FormulaFieldText.Count == 0) return;
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, newText) in overrides.FormulaFieldText)
        {
            string bare = key.TrimStart('@');
            foreach (var formula in report.Fields.OfType<FormulaField>()
                         .Where(f => string.Equals(f.Name.TrimStart('@'), bare, StringComparison.OrdinalIgnoreCase)))
            {
                formula.FormulaText = newText;
                matched.Add(key);
            }
        }
        foreach (var key in overrides.FormulaFieldText.Keys.Where(k => !matched.Contains(k)))
            warnings.Add($"FormulaFieldText: no formula field named '{key}'");
    }

    // Case-insensitive views of the per-object dictionaries, plus which keys matched any
    // object in the main report or a subreport, so an unmatched key is reported once.
    private sealed class ObjectLookups(RuntimeOverrides overrides)
    {
        public readonly Dictionary<string, bool> Suppress = new(overrides.Suppress, StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, bool> CanGrow = new(overrides.CanGrow, StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> Resize = new(overrides.Resize, StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> ObjectText = new(overrides.ObjectText, StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Matched = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<int> MovesMatched = [];

        public void ReportUnmatched(List<string> warnings)
        {
            foreach (var key in overrides.Suppress.Keys.Where(k => !Matched.Contains("Suppress:" + k)))
                warnings.Add($"Suppress: no report object named '{key}'");
            foreach (var key in overrides.CanGrow.Keys.Where(k => !Matched.Contains("CanGrow:" + k)))
                warnings.Add($"CanGrow: no report object named '{key}'");
            foreach (var key in overrides.Resize.Keys.Where(k => !Matched.Contains("Resize:" + k)))
                warnings.Add($"Resize: no report object named '{key}'");
            foreach (var key in overrides.ObjectText.Keys.Where(k => !Matched.Contains("ObjectText:" + k)))
                warnings.Add($"ObjectText: no text object named '{key}'");
            for (int i = 0; i < overrides.MoveObjectPosition.Count; i++)
                if (!MovesMatched.Contains(i))
                    warnings.Add($"MoveObjectPosition: no report object named '{overrides.MoveObjectPosition[i].ObjectName}'");
        }
    }

    private static void ApplyObjectOverrides(ReportDefinition report, RuntimeOverrides overrides, ObjectLookups l)
    {
        foreach (var section in report.Sections)
        foreach (var obj in section.Objects)
        {
            if (obj.Name.Length == 0) continue;

            if (l.Suppress.TryGetValue(obj.Name, out bool suppress))
            {
                obj.SuppressOverride = suppress;
                l.Matched.Add("Suppress:" + obj.Name);
            }

            if (l.CanGrow.TryGetValue(obj.Name, out bool canGrow))
            {
                obj.Format = obj.Format with { CanGrow = canGrow };
                l.Matched.Add("CanGrow:" + obj.Name);
            }

            if (l.Resize.TryGetValue(obj.Name, out int width))
            {
                obj.Bounds = obj.Bounds with { Width = width };
                l.Matched.Add("Resize:" + obj.Name);
            }

            if (obj is TextObject text && l.ObjectText.TryGetValue(obj.Name, out string? newText))
            {
                text.Text = newText;
                l.Matched.Add("ObjectText:" + obj.Name);
            }
        }

        for (int i = 0; i < overrides.MoveObjectPosition.Count; i++)
        {
            var move = overrides.MoveObjectPosition[i];
            var hit = report.Sections
                .SelectMany(s => s.Objects.Select(o => (Section: s, Object: o)))
                .FirstOrDefault(x => string.Equals(x.Object.Name, move.ObjectName, StringComparison.OrdinalIgnoreCase));
            if (hit.Object is null) continue;
            l.MovesMatched.Add(i);

            var (section, obj) = hit;
            if (move.Axis == MoveAxis.Left)
            {
                obj.Bounds = obj.Bounds with { Left = move.Relative ? obj.Bounds.Left + move.Amount : move.Amount };
                continue;
            }

            // A Top move stays inside the section, as the real engine's callers keep it:
            // never above 0, never below where the object's bottom would leave the section.
            int wanted = move.Relative ? obj.Bounds.Top + move.Amount : move.Amount;
            int ceiling = Math.Max(0, section.HeightTwips - obj.Bounds.Height);
            obj.Bounds = obj.Bounds with { Top = Math.Max(0, Math.Min(wanted, ceiling)) };
        }
    }

    private static void ApplySubreportParameters(ReportDefinition report, RuntimeOverrides overrides, List<string> warnings)
    {
        foreach (var (subName, values) in overrides.SubreportParameters)
        {
            var subs = AllSubreportObjects(report)
                .Where(s => s.IsNamed(subName) && s.Report is not null)
                .ToList();
            if (subs.Count == 0)
            {
                warnings.Add($"SubreportParameters: no subreport named '{subName}'");
                continue;
            }

            foreach (var (paramName, value) in values)
            {
                string bare = FormulaTranspiler.StripSapParamWrapper(paramName).Trim('@', '?', '{', '}');
                bool any = false;
                foreach (var sub in subs)
                {
                    var declared = sub.Report!.Fields.OfType<ParameterField>().FirstOrDefault(p =>
                        string.Equals(FormulaTranspiler.StripSapParamWrapper(p.Name).Trim('@', '?', '{', '}'), bare,
                            StringComparison.OrdinalIgnoreCase));
                    if (declared is null) continue;
                    sub.ParameterValueOverrides[declared.Name] = value;
                    any = true;
                }
                if (!any)
                    warnings.Add($"SubreportParameters: subreport '{subName}' has no parameter named '{paramName}'");
            }
        }
    }

    private static IEnumerable<SubreportObject> AllSubreportObjects(ReportDefinition report)
    {
        foreach (var section in report.Sections)
        foreach (var sub in section.Objects.OfType<SubreportObject>())
        {
            yield return sub;
            if (sub.Report is not null)
                foreach (var nested in AllSubreportObjects(sub.Report))
                    yield return nested;
        }
    }

    /// <summary>Every subreport in the tree, recursively (a subreport can itself contain nested subreports).</summary>
    public static IEnumerable<ReportDefinition> AllSubreports(ReportDefinition report)
    {
        foreach (var section in report.Sections)
        foreach (var sub in section.Objects.OfType<SubreportObject>())
        {
            if (sub.Report is null) continue;
            yield return sub.Report;
            foreach (var nested in AllSubreports(sub.Report))
                yield return nested;
        }
    }

    /// <summary>
    /// Puts each font the report names and <paramref name="isMissing"/> says the renderer has
    /// not got in the family Windows prints it in instead (see
    /// <see cref="ReportDefinition.FontStandIns"/>), in the report and its subreports. It is done
    /// before the report is converted, as the converter sizes and spaces text by its font.
    /// </summary>
    public static void ReplaceMissingFonts(ReportDefinition report, Func<string, bool> isMissing)
    {
        foreach (var part in AllSubreports(report).Prepend(report).ToList())
        {
            var standIns = part.FontStandIns.Where(f => !f.Key.Equals(f.Value, StringComparison.OrdinalIgnoreCase) && isMissing(f.Key))
                .ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
            if (standIns.Count == 0) continue;

            string? Face(string? name) => name is not null && standIns.TryGetValue(name, out var face) ? face : name;
            TextRun Run(TextRun run) => run with { FontName = Face(run.FontName) };
            ObjectFormat? Format(ObjectFormat? f) =>
                f is null ? null : f with { FontName = Face(f.FontName), MainRun = f.MainRun is { } run ? Run(run) : null };

            foreach (var obj in part.Sections.SelectMany(s => s.Objects))
            {
                obj.Format = Format(obj.Format)!;
                if (obj is TextObject { Runs.Count: > 0 } text)
                    text.Runs = text.Runs.Select(Run).ToList();
                if (obj is not CrossTabObject crossTab) continue;
                foreach (var cell in crossTab.CellLayouts)
                    for (int i = 0; i < cell.SummaryFormats.Count; i++)
                        cell.SummaryFormats[i] = Format(cell.SummaryFormats[i])!;
                foreach (var level in crossTab.RowLevels.Concat(crossTab.ColumnLevels))
                    (level.HeaderFormat, level.TotalLabelFormat) = (Format(level.HeaderFormat), Format(level.TotalLabelFormat));
            }
        }
    }

    /// <summary>
    /// Converts the main report plus every subreport in its tree to RDL text, without
    /// writing anything to disk — the naming (<see cref="RdlConverter.SubreportRdlName"/>)
    /// matches exactly what the parent RDL's own <c>&lt;Subreport&gt;&lt;ReportName&gt;</c>
    /// elements expect, so a caller that writes the returned companions to a directory and
    /// points a render engine's "Folder" at it (however that engine lazily loads
    /// subreports) will resolve correctly.
    /// </summary>
    /// <param name="keyedDescriptions">
    /// Write each companion's file stem as its RDL Description, so a renderer can tell which
    /// subreport is loading from the engine's SubreportDataRetrieval event, where Description
    /// is what identifies it. Titles can repeat; the stems cannot.
    /// </param>
    /// <param name="rowSentinel">
    /// Give each companion the extra dataset <see cref="RdlConverter.RowSentinel"/> describes,
    /// for a renderer that gives it a row so a subreport with no rows still prints its headers.
    /// </param>
    public static (string MainRdl, Dictionary<string, string> SubreportRdlByFileStem) ConvertWithSubreports(
        ReportDefinition report, string namePrefixStem = "Report", bool omitConnections = false, bool keyedDescriptions = false,
        bool rowSentinel = false)
    {
        string mainRdl = new RdlConverter { OmitConnections = omitConnections }.Convert(report, $"{namePrefixStem}_");
        var companions = new Dictionary<string, string>();
        foreach (var (sub, name) in SubreportCompanions(report, namePrefixStem).ToList())
        {
            // A subreport is laid out in its placed object, not on a page: a full-width band
            // in it ends at the object's edge, and its side margins do not apply. Its stored
            // page is put back afterwards, so the model is unchanged.
            var page = sub.Report!.Page;
            sub.Report.Page = new PageLayout
            {
                WidthTwips = sub.Bounds.Width > 0 ? sub.Bounds.Width : page.WidthTwips,
                HeightTwips = page.HeightTwips,
                TopMarginTwips = page.TopMarginTwips,
                BottomMarginTwips = page.BottomMarginTwips,
                LeftMarginTwips = 0,
                RightMarginTwips = 0,
                Orientation = page.Orientation,
                PaperFromPrinter = page.PaperFromPrinter,
            };
            var unclip = sub.Bounds.Width > 0 ? ClipToWidth(sub.Report, sub.Bounds.Width) : null;
            try
            {
                companions[name] = new RdlConverter
                {
                    OmitConnections = omitConnections,
                    Description = keyedDescriptions ? name : null,
                    RowSentinel = rowSentinel,
                    BlankWithoutRows = sub.SuppressBlank,
                    TrailingRoomTwips = RdlConverter.SubreportTrailingRoomTwips(sub.Format),
                    Root = report
                }.Convert(sub.Report, $"{name}_");
            }
            finally
            {
                sub.Report.Page = page;
                unclip?.Invoke();
            }
        }
        return (mainRdl, companions);
    }

    // Crystal prints a subreport's contents inside the object it is placed in and cuts them at
    // its right edge: a receipt laid out across the page, placed in a subreport 2.6in wide,
    // prints its first column and the start of its second, cut through a word. The engine
    // draws a subreport's items wherever they are, so the receipt's other columns printed
    // across the page beside it. An object that starts at or past the edge is left out, and a
    // line or box that runs past it is ended there. Text that runs past the edge is left as
    // it is, as the engine cannot cut it. Returns what puts the subreport back as it was.
    private static Action? ClipToWidth(ReportDefinition sub, int width)
    {
        var lists = new List<(List<ReportObject> List, ReportObject[] Was)>();
        var bounds = new List<(ReportObject Obj, ObjectBounds Was)>();
        foreach (var section in sub.Sections)
        {
            if (section.Objects.Any(o => o.Bounds.Left >= width))
            {
                lists.Add((section.Objects, section.Objects.ToArray()));
                section.Objects.RemoveAll(o => o.Bounds.Left >= width);
            }
            foreach (var shape in section.Objects.OfType<ShapeObject>()
                         .Where(o => o.Bounds.Left + o.Bounds.Width > width))
            {
                bounds.Add((shape, shape.Bounds));
                shape.Bounds = shape.Bounds with { Width = width - shape.Bounds.Left };
            }
        }
        if (lists.Count == 0 && bounds.Count == 0)
            return null;
        return () =>
        {
            foreach (var (list, was) in lists)
            {
                list.Clear();
                list.AddRange(was);
            }
            foreach (var (obj, was) in bounds)
                obj.Bounds = was;
        };
    }

    // Every placed subreport with a definition, with the companion file stem it is written
    // under: the parent's stem, then the subreport's name, so a nested subreport's stem
    // carries its parent's.
    private static IEnumerable<(SubreportObject Sub, string Stem)> SubreportCompanions(ReportDefinition report, string namePrefixStem)
    {
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
                     .Where(s => s.Report is not null))
        {
            string name = RdlConverter.SubreportRdlName($"{namePrefixStem}_", sub.SubreportName);
            yield return (sub, name);
            foreach (var nested in SubreportCompanions(sub.Report!, name))
                yield return nested;
        }
    }

    /// <summary>Each subreport companion's file stem, as <see cref="ConvertWithSubreports"/> names it, and its definition.</summary>
    public static Dictionary<string, ReportDefinition> SubreportDefinitionsByCompanion(ReportDefinition report, string namePrefixStem = "Report") =>
        SubreportCompanions(report, namePrefixStem).ToDictionary(c => c.Stem, c => c.Sub.Report!, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <see cref="RuntimeOverrides.SubreportData"/> and <see cref="RuntimeOverrides.SubreportTableData"/>
    /// keyed by the companion file stem each subreport's data goes to, as
    /// <see cref="ConvertWithSubreports"/> names them: per-table data joined with the
    /// subreport's own links (<see cref="TableJoiner.Join(ReportDefinition, IReadOnlyDictionary{string, DataTable}, List{string})"/>),
    /// one table given the qualified column names that subreport's RDL reads
    /// (<see cref="TableJoiner.QualifyColumns"/>). Subreport names match case-insensitively; a
    /// name that matches no subreport is reported, as other overrides are, and skipped.
    /// </summary>
    public static Dictionary<string, DataTable> SubreportDataByCompanion(ReportDefinition report, RuntimeOverrides overrides,
        List<string> warnings, string namePrefixStem = "Report")
    {
        var byStem = new Dictionary<string, DataTable>(StringComparer.OrdinalIgnoreCase);
        if (overrides.SubreportData.Count == 0 && overrides.SubreportTableData.Count == 0) return byStem;

        var companions = SubreportCompanions(report, namePrefixStem).ToList();
        foreach (var (subName, table) in overrides.SubreportData)
        {
            var matches = companions
                .Where(c => c.Sub.IsNamed(subName))
                .ToList();
            if (matches.Count == 0)
            {
                warnings.Add($"SubreportData: no subreport named '{subName}'");
                continue;
            }
            foreach (var (sub, stem) in matches)
                byStem[stem] = TableJoiner.QualifyColumns(sub.Report!, table);
        }

        foreach (var (subName, tables) in overrides.SubreportTableData)
        {
            var matches = companions.Where(c => c.Sub.IsNamed(subName)).ToList();
            if (matches.Count == 0)
                warnings.Add($"SubreportTableData: no subreport named '{subName}'");
            else if (matches.Any(c => byStem.ContainsKey(c.Stem)))
                warnings.Add($"SubreportData: ignored for subreport '{subName}', since SubreportTableData was given.");
            // One subreport placed twice says the same things twice.
            var said = new List<string>();
            foreach (var (sub, stem) in matches)
                byStem[stem] = TableJoiner.Join(sub.Report!, tables, said, $"SubreportTableData ({subName})", "subreport");
            warnings.AddRange(said.Distinct());
        }
        return byStem;
    }

    public static ReportAnalysis Analyze(ReportDefinition report)
    {
        var parameters = report.Fields.OfType<ParameterField>().ToList();
        return new ReportAnalysis
        {
            Parameters = parameters.Select(p => p.Name).ToList(),
            ParametersExtended = parameters.ToDictionary(p => p.Name, p => p.DataType),
            DataTables = BuildDataTables(report),
            TableLinks = report.TableLinks.Select(l => new TableLinkAnalysis
            {
                SourceTable = l.SourceTable,
                SourceColumn = l.SourceColumn,
                TargetTable = l.TargetTable,
                TargetColumn = l.TargetColumn,
                JoinType = l.JoinType.ToString()
            }).ToList(),
            Subreports = report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
                .Where(s => s.Report is not null)
                .Select(BuildSubreportAnalysis)
                .ToList(),
            ReportObjects = BuildReportObjects(report)
        };
    }

    private static SubreportAnalysis BuildSubreportAnalysis(SubreportObject sub) => new()
    {
        SubreportName = sub.ReportName.Length > 0 ? sub.ReportName : sub.SubreportName,
        ObjectName = sub.SubreportName,
        Parameters = sub.Report!.Fields.OfType<ParameterField>().Select(p => p.Name).ToList(),
        DataTables = BuildDataTables(sub.Report!)
    };

    // The tables the QESession stream lists, by the alias the report uses, which is what the
    // Crystal runtime's own Table.Name reports and what a caller names a pushed table by. A
    // file whose QESession did not decode has no table list, so, as RdlConverter does for
    // its query (WriteDataSets.BuildSelectFromFields), the database fields stand in.
    private static List<DataTableAnalysis> BuildDataTables(ReportDefinition report)
    {
        var fromDataSource = report.DataSources.SelectMany(ds => ds.Tables)
            .Select(t => new DataTableAnalysis
            {
                TableName = t.Alias.Length > 0 ? t.Alias : t.Name,
                ColumnNames = t.Columns.Select(c => c.Name).ToList()
            })
            .ToList();
        if (fromDataSource.Count > 0)
            return fromDataSource;

        return report.Fields.OfType<DatabaseField>()
            .GroupBy(f => f.TableName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new DataTableAnalysis
            {
                TableName = g.Key,
                ColumnNames = g.Select(f => f.ColumnName).ToList()
            })
            .ToList();
    }

    private static List<ReportObjectAnalysis> BuildReportObjects(ReportDefinition report) =>
        report.Sections.SelectMany(s => s.Objects)
            .Where(o => o.Name.Length > 0)
            .Select(o => new ReportObjectAnalysis
            {
                ObjectName = o.Name,
                Width = o.Bounds.Width,
                TopPosition = o.Bounds.Top,
                ObjectValue = o is TextObject text ? text.Text : o.GetType().FullName ?? o.GetType().Name
            })
            .ToList();
}
