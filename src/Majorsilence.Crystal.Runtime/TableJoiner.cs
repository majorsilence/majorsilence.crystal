using System.Data;
using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Runtime;

/// <summary>
/// Builds the one flattened table the converted RDL's <c>DataSet1</c> reads from, out of
/// per-table data joined as the report's links say, or out of a table the caller joined
/// already. Every column of the result is named "Table.Column", which is what the converter
/// writes as each field's <c>DataField</c>; a column no other table shares is also exposed
/// under its bare name, for a field whose table the file did not record.
/// </summary>
public static class TableJoiner
{
    /// <summary>
    /// Joins the caller's per-table data with the report's links, in link order. The table the
    /// links start from starts the result; each link in turn brings in the table it reaches,
    /// inner or outer as recorded, or, when both its tables are in already, keeps the rows that
    /// satisfy it. A table no link reaches is cross-joined, as Crystal queries it, when the
    /// report reads a field of it; Crystal does not read one it takes no field from, and its
    /// rows are left out. The records come in Crystal's order: the starting table's change
    /// slowest, and then those of the tables no link reaches, the last one the report uses
    /// first. Without links the first table it uses starts. Tables the caller did
    /// not push are reported and left out, with the links that need them, where Crystal prints
    /// nothing at all: it fails a report one of whose tables was given no data.
    /// </summary>
    public static DataTable Join(ReportDefinition report, IReadOnlyDictionary<string, DataTable> tables, List<string> warnings) =>
        Join(report, tables, warnings, "TableData", "report");

    /// <summary>As the public one, for the warnings to name the override and what it is for.</summary>
    internal static DataTable Join(ReportDefinition report, IReadOnlyDictionary<string, DataTable> tables, List<string> warnings,
        string label, string reader)
    {
        var byAlias = new Dictionary<string, DataTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, table) in tables)
            byAlias[name] = table;

        // The report's tables in its own order, then any the caller pushed that it does not list.
        var reportTables = report.DataSources.SelectMany(ds => ds.Tables).Select(t => t.Alias.Length > 0 ? t.Alias : t.Name).ToList();
        if (reportTables.Count == 0)
            reportTables = report.Fields.OfType<DatabaseField>().Select(f => f.TableName)
                .Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var name in byAlias.Keys)
            if (!reportTables.Contains(name, StringComparer.OrdinalIgnoreCase))
                warnings.Add($"{label}: the {reader} has no table named '{name}'; it is not used.");
        // Crystal takes the tables in the order the report first uses a field of each, which its
        // field dictionary keeps, not in the order it lists them.
        var used = report.Fields.OfType<DatabaseField>().Select(f => f.TableName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int FirstUse(string table) => used.FindIndex(t => string.Equals(t, table, StringComparison.OrdinalIgnoreCase)) is >= 0 and var i ? i : int.MaxValue;
        var order = reportTables.Where(byAlias.ContainsKey).Where(report.ReadsTable).OrderBy(FirstUse).ToList();
        foreach (var missing in reportTables.Where(t => !byAlias.ContainsKey(t)).Where(report.ReadsTable))
            warnings.Add($"{label}: no data was pushed for table '{missing}'; it renders empty.");

        var result = new DataTable();
        if (order.Count == 0) return result;

        var pending = report.TableLinks
            .Where(l => byAlias.ContainsKey(l.SourceTable) && byAlias.ContainsKey(l.TargetTable))
            .ToList();

        // The outermost table, whose records change slowest: the one the links start from, or
        // without links the first used.
        bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        string first = order.FirstOrDefault(t => pending.Any(l => Is(l.SourceTable, t)) && !pending.Any(l => Is(l.TargetTable, t)))
            ?? order.FirstOrDefault(t => pending.Any(l => Is(l.SourceTable, t)))
            ?? order[0];
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first };
        result = Qualified(first, byAlias[first]);
        bool progress = true;
        while (progress)
        {
            progress = false;
            foreach (var link in pending.ToList())
            {
                bool sourceIn = placed.Contains(link.SourceTable);
                bool targetIn = placed.Contains(link.TargetTable);
                if (!sourceIn && !targetIn) continue;
                pending.Remove(link);
                progress = true;

                if (sourceIn && targetIn)
                {
                    result = Filter(result, $"{link.SourceTable}.{link.SourceColumn}", $"{link.TargetTable}.{link.TargetColumn}", link);
                    continue;
                }

                // A left outer join keeps every source row. Adding the source to a result
                // that already holds the target keeps every row of the right side instead.
                string joiningAlias = sourceIn ? link.TargetTable : link.SourceTable;
                var right = Qualified(joiningAlias, byAlias[joiningAlias]);
                string leftKey = sourceIn ? $"{link.SourceTable}.{link.SourceColumn}" : $"{link.TargetTable}.{link.TargetColumn}";
                string rightKey = sourceIn ? $"{link.TargetTable}.{link.TargetColumn}" : $"{link.SourceTable}.{link.SourceColumn}";
                bool keepLeft = link.JoinType == TableJoinType.FullOuter
                    || (sourceIn ? link.JoinType == TableJoinType.LeftOuter : link.JoinType == TableJoinType.RightOuter);
                bool keepRight = link.JoinType == TableJoinType.FullOuter
                    || (sourceIn ? link.JoinType == TableJoinType.RightOuter : link.JoinType == TableJoinType.LeftOuter);
                var op = sourceIn ? link.Operator : Mirror(link.Operator);
                result = Merge(result, right, leftKey, rightKey, op, keepLeft, keepRight);
                placed.Add(joiningAlias);
            }

            if (!progress)
            {
                // No link reaches the tables left: the last used comes next.
                var next = order.LastOrDefault(t => !placed.Contains(t));
                if (next is null) break;
                result = CrossJoin(result, Qualified(next, byAlias[next]));
                placed.Add(next);
                progress = true;
            }
        }

        AddBareNames(result);
        AddLeftoverNames(report, reportTables, result);
        return result;
    }

    /// <summary>
    /// A table the caller joined already, with every column a database field reads added
    /// under the qualified name the converter writes ("Customer.Customer ID") when the
    /// table has it under the bare one. The caller's table is not changed.
    /// </summary>
    public static DataTable QualifyColumns(ReportDefinition report, DataTable data)
    {
        var wanted = report.Fields.OfType<DatabaseField>()
            .Where(f => f.TableName.Length > 0 && f.ColumnName.Length > 0)
            .Select(f => (Qualified: $"{f.TableName}.{f.ColumnName}", Bare: f.ColumnName))
            .Where(p => !data.Columns.Contains(p.Qualified) && data.Columns.Contains(p.Bare))
            .DistinctBy(p => p.Qualified, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (wanted.Count == 0) return data;

        var copy = data.Copy();
        foreach (var (qualified, bare) in wanted)
        {
            var source = copy.Columns[bare]!;
            var added = copy.Columns.Add(qualified, source.DataType);
            foreach (DataRow row in copy.Rows)
                row[added] = row[source];
        }
        return copy;
    }

    /// <summary>
    /// The data with a rank column for each top or bottom N group
    /// (<see cref="Converter.RdlConverter.TopNRankField"/>): within the groups above it, each of
    /// the group's instances ranked by its summary, 1 first, highest first for a top N and
    /// lowest first for a bottom N, ties by the group's value. The converted report filters and
    /// sorts on it. A group on a formula, or one whose columns the data lacks, gets no rank,
    /// and then prints every instance. The caller's table is not changed.
    /// </summary>
    public static DataTable AddTopNRanks(ReportDefinition report, DataTable data, ISet<int>? selectedRows = null)
    {
        var groups = report.Groups.OrderBy(g => g.Level).ToList();
        if (!groups.Any(g => g.TopN is not null)) return data;

        string? Column(string table, string field)
        {
            if (field.Length == 0 || field.StartsWith('@')) return null;
            if (table.Length > 0 && data.Columns.Contains($"{table}.{field}")) return $"{table}.{field}";
            return data.Columns.Contains(field) ? field : null;
        }

        DataTable? result = null;
        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (g.TopN is not { } topN) continue;
            string? key = Column(g.TableName, g.FieldName);
            string? measure = Column(topN.TableName, topN.FieldName);
            if (key is null || (measure is null && topN.Function is not AggregateFunction.Count)) continue;
            var outer = groups.Take(i).Select(o => Column(o.TableName, o.FieldName)).ToList();
            if (outer.Any(c => c is null)) continue;

            result ??= data.Copy();
            var rankColumn = result.Columns.Add(Converter.RdlConverter.TopNRankField(g.Level), typeof(int));
            var rows = result.Rows.Cast<DataRow>().ToList();
            // Crystal ranks the groups its record selection leaves, so a row the selection drops
            // does not count towards its group's summary.
            var ranked = selectedRows is null ? rows : rows.Where((r, index) => selectedRows.Contains(index)).ToList();
            foreach (var partition in ranked.GroupBy(r => string.Join("\u001f", outer.Select(c => Normalize(r[c!])?.ToString() ?? "\u0000"))))
            {
                var instances = partition
                    .GroupBy(r => Normalize(r[key]) ?? DBNull.Value, KeyComparer.Instance)
                    .Select(inst => (Key: inst.Key, Rows: inst.ToList(), Value: Aggregate(topN.Function, inst, measure)))
                    .ToList();
                var ordered = (topN.Bottom
                        ? instances.OrderBy(x => x.Value, NullsLast.Instance)
                        : instances.OrderByDescending(x => x.Value, NullsFirstDescending.Instance))
                    .ThenBy(x => x.Key is DBNull ? null : x.Key.ToString(), StringComparer.OrdinalIgnoreCase)
                    .ToList();
                for (int rank = 0; rank < ordered.Count; rank++)
                    foreach (var row in ordered[rank].Rows)
                        row[rankColumn] = rank + 1;
            }
        }
        return result ?? data;
    }

    /// <summary>
    /// The data with a run column for each group that breaks on its runs, in original order or
    /// inside one nothing sorts in (<see cref="Converter.RdlConverter.GroupRunField"/>). Crystal
    /// takes the groups from the outermost in: one that sorts puts the records of each instance
    /// above it in order, those of equal value staying as they came, and one that does not
    /// starts an instance wherever its value or a group's above it changes from one record to
    /// the next. The runs are numbered from 1 in that order, counting only the rows the record
    /// selection keeps. A group on a formula takes its value on each row from
    /// <paramref name="formulaValues"/> (by group level, then row index), as the renderer
    /// evaluated it. Where that order cannot be told from the data (linked tables, whose
    /// records come in the order Crystal joins them, or, at or above the last group with runs,
    /// a group on a formula with no values given, on a date's interval, in a specified order
    /// or ranked by a summary) no run is added, and the groups break on their values. The
    /// caller's table is not changed.
    /// </summary>
    public static DataTable AddGroupRuns(ReportDefinition report, DataTable data, ISet<int>? selectedRows = null,
        IReadOnlyDictionary<int, IReadOnlyList<object?>>? formulaValues = null)
    {
        var groups = report.Groups.OrderBy(g => g.Level).ToList();
        int last = groups.FindLastIndex(g => Converter.RdlConverter.GroupsByRun(report, g));
        if (last < 0) return data;
        groups = groups.Take(last + 1).ToList();   // the groups inside the last with runs change none
        if (groups.Any(g => g.Condition != GroupCondition.EachValue || g.TopN is not null
                || g.SortOrder == GroupSortOrder.Specified))
            return data;

        string? Column(string table, string field)
        {
            if (field.Length == 0 || field.StartsWith('@')) return null;
            if (table.Length > 0 && data.Columns.Contains($"{table}.{field}")) return $"{table}.{field}";
            return data.Columns.Contains(field) ? field : null;
        }

        Func<(DataRow Row, int Index), object?>? Value(GroupDefinition g)
        {
            if (formulaValues is not null && formulaValues.TryGetValue(g.Level, out var byRow))
                return r => r.Index < byRow.Count ? Normalize(byRow[r.Index]) : null;
            string? column = Column(g.TableName, g.FieldName);
            return column is null ? null : r => Normalize(r.Row[column]);
        }

        var values = groups.Select(Value).ToList();
        if (values.Any(v => v is null)) return data;

        var result = data.Copy();
        var inOrder = result.Rows.Cast<DataRow>()
            .Select((r, index) => (Row: r, Index: index))
            .Where(r => selectedRows is null || selectedRows.Contains(r.Index))
            .ToList();
        // The instance of the groups taken so far each record is in, numbered in print order.
        var instance = new Dictionary<int, int>();
        foreach (var (group, value) in groups.Zip(values))
        {
            bool byRun = Converter.RdlConverter.GroupsByRun(report, group);
            if (!byRun)
            {
                var within = inOrder.OrderBy(r => instance.GetValueOrDefault(r.Index));
                inOrder = (group.SortOrder == GroupSortOrder.Descending
                    ? within.ThenByDescending(value!, SortComparer.Instance)
                    : within.ThenBy(value!, SortComparer.Instance)).ToList();
            }
            var runColumn = byRun ? result.Columns.Add(Converter.RdlConverter.GroupRunField(group.Level), typeof(int)) : null;
            int run = 0, outer = 0;
            (DataRow Row, int Index)? previous = null;
            foreach (var row in inOrder)
            {
                int above = instance.GetValueOrDefault(row.Index);
                if (previous is not { } p || above != outer || !Equals(value!(p), value(row)))
                    run++;
                instance[row.Index] = run;
                if (runColumn is not null)
                    row.Row[runColumn] = run;
                (previous, outer) = (row, above);
            }
        }
        return result;
    }

    /// <summary>
    /// The data with an order column for each chart level charted as the records come
    /// (<see cref="Converter.RdlConverter.ChartOrderField"/>), numbered from 1 over the rows
    /// the record selection keeps: a category level by its run, which starts wherever its
    /// value or a category's above it changes from one record to the next, and the series
    /// level by the first record its value appears on. The records are taken in the order
    /// the report's groups sort them, those equal in every group keeping the order they came
    /// in, and a chart in a group's header or footer is numbered afresh in each instance of
    /// the group. A level whose column the data lacks, or a chart in a report with a group
    /// whose column it lacks, gets none, and then breaks on its values. The caller's table
    /// is not changed.
    /// </summary>
    public static DataTable AddChartOrders(ReportDefinition report, DataTable data, ISet<int>? selectedRows = null)
    {
        string? Column(string field)
        {
            if (data.Columns.Contains(field)) return field;
            var qualified = data.Columns.Cast<DataColumn>()
                .Where(c => c.ColumnName.EndsWith("." + field, StringComparison.OrdinalIgnoreCase)).ToList();
            return qualified.Count == 1 ? qualified[0].ColumnName : null;
        }

        var groups = report.Groups.OrderBy(g => g.Level).ToList();
        var groupColumns = groups
            .Select(g => g.TableName.Length > 0 && data.Columns.Contains($"{g.TableName}.{g.FieldName}")
                ? $"{g.TableName}.{g.FieldName}" : Column(g.FieldName))
            .ToList();
        if (groupColumns.Any(c => c is null)) return data;

        // The rows in the order the groups print them.
        List<DataRow> InGroupOrder(DataTable table)
        {
            var rows = table.Rows.Cast<DataRow>()
                .Where((r, index) => selectedRows is null || selectedRows.Contains(index)).ToList();
            IOrderedEnumerable<DataRow>? ordered = null;
            foreach (var (g, c) in groups.Zip(groupColumns))
            {
                Func<DataRow, object?> key = r => Normalize(r[c!]);
                bool descending = g.SortOrder == GroupSortOrder.Descending;
                ordered = ordered is null
                    ? descending ? rows.OrderByDescending(key, SortComparer.Instance) : rows.OrderBy(key, SortComparer.Instance)
                    : descending ? ordered.ThenByDescending(key, SortComparer.Instance) : ordered.ThenBy(key, SortComparer.Instance);
            }
            return ordered?.ToList() ?? rows;
        }

        DataTable? result = null;
        foreach (var section in report.Sections)
        foreach (var chart in section.Objects.OfType<Model.Objects.ChartObject>())
        {
            // The groups whose every instance has a chart of its own.
            var within = section.Type switch
            {
                SectionType.GroupHeader or SectionType.GroupFooter =>
                    groupColumns.Where((c, i) => groups[i].Level <= section.GroupLevel).ToList(),
                SectionType.Details => groupColumns,
                _ => []
            };
            bool SameInstance(DataRow a, DataRow b) => within.All(c => KeyComparer.Instance.Equals(
                Normalize(a[c!]) ?? DBNull.Value, Normalize(b[c!]) ?? DBNull.Value));
            int series = Converter.RdlConverter.ChartSeriesLevel(chart);
            var above = new List<string>();   // the category levels above the one being numbered
            for (int level = 0; level < chart.CategoryFields.Count; level++)
            {
                string? column = Column(chart.CategoryFields[level]);
                bool ordered = column is not null && Converter.RdlConverter.ChartLevelInRecordOrder(report, chart, level);
                string name = Converter.RdlConverter.ChartOrderField(chart.ChartIndex, level);
                if (ordered && !(result ?? data).Columns.Contains(name))
                {
                    result ??= data.Copy();
                    var orderColumn = result.Columns.Add(name, typeof(int));
                    var rows = InGroupOrder(result);
                    if (level == series)
                    {
                        var seen = new Dictionary<object, int>(KeyComparer.Instance);
                        DataRow? before = null;
                        foreach (var row in rows)
                        {
                            if (before is not null && !SameInstance(before, row))
                                seen.Clear();
                            before = row;
                            object key = Normalize(row[column!]) ?? DBNull.Value;
                            if (!seen.TryGetValue(key, out int place))
                                seen[key] = place = seen.Count + 1;
                            row[orderColumn] = place;
                        }
                    }
                    else
                    {
                        var keys = above.Append(column!).ToList();
                        int run = 0;
                        DataRow? previous = null;
                        foreach (var row in rows)
                        {
                            if (previous is not null && !SameInstance(previous, row))
                                (run, previous) = (0, null);
                            if (previous is null || keys.Any(k => !KeyComparer.Instance.Equals(
                                    Normalize(previous[k]) ?? DBNull.Value, Normalize(row[k]) ?? DBNull.Value)))
                                run++;
                            row[orderColumn] = run;
                            previous = row;
                        }
                    }
                }
                if (level != series && column is not null)
                    above.Add(column);
            }
        }
        return result ?? data;
    }

    /// <summary>
    /// The data with a column for each subreport whose section is left out where it is blank
    /// (<see cref="Converter.RdlConverter.BlankSubreportField"/>): 1 on a record none of the
    /// rows <paramref name="rowsOf"/> gives the subreport is linked to, null rows being none.
    /// Values that might be the same to the subreport's own selection count as linked, text and
    /// numbers alike, so a subreport with records is never called blank; nor is one whose link
    /// columns the data lacks. The caller's table is not changed.
    /// </summary>
    public static DataTable AddBlankSubreports(ReportDefinition report, DataTable data, Func<SubreportObject, DataTable?> rowsOf)
    {
        DataTable? result = null;
        foreach (var (sub, keys) in Converter.RdlConverter.BlankSubreports(report))
        {
            string name = Converter.RdlConverter.BlankSubreportField(sub);
            if ((result ?? data).Columns.Contains(name)) continue;
            var rows = rowsOf(sub);
            var own = keys.Select(k => rows is null ? null : ColumnOf(rows, k.Own)).ToList();
            var outer = keys.Select(k => ColumnOf(data, k.Outer)).ToList();
            bool known = rows is null or { Rows.Count: 0 } || own.Concat(outer).All(c => c is not null);
            var linked = known && rows is { Rows.Count: > 0 }
                ? rows.Rows.Cast<DataRow>().Select(r => LinkKey(r, own)).ToHashSet() : [];

            result ??= data.Copy();
            var blank = result.Columns.Add(name, typeof(int));
            foreach (DataRow row in result.Rows)
                row[blank] = known && (rows is null || rows.Rows.Count == 0 || !linked.Contains(LinkKey(row, outer))) ? 1 : 0;
        }
        return result ?? data;
    }

    private static string? ColumnOf(DataTable data, string field)
    {
        if (data.Columns.Contains(field)) return data.Columns[field]!.ColumnName;
        string bare = field[(field.LastIndexOf('.') + 1)..];
        return data.Columns.Contains(bare) ? data.Columns[bare]!.ColumnName : null;
    }

    // A record's link values as one text. A null may read as the empty value of its type, a
    // blank or a zero, and a number may be compared with one in a text column.
    private static string LinkKey(DataRow row, List<string?> columns) => string.Join('\u001F', columns.Select(c => row[c!] switch
    {
        DBNull => "",
        DateTime d => d.ToString("s", CultureInfo.InvariantCulture),
        var v => Convert.ToString(v, CultureInfo.InvariantCulture)!.Trim() is var text
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal n)
                ? n == 0 ? "" : n.ToString("G29", CultureInfo.InvariantCulture) : text.ToUpperInvariant()
    }));

    // The engine's order for sort keys: an empty value first, text by the machine's culture.
    private sealed class SortComparer : IComparer<object?>
    {
        public static readonly SortComparer Instance = new();
        public int Compare(object? x, object? y) => (x, y) switch
        {
            (null, null) => 0, (null, _) => -1, (_, null) => 1,
            (string a, string b) => string.Compare(a, b, StringComparison.CurrentCulture),
            (IComparable a, _) when x.GetType() == y.GetType() => a.CompareTo(y),
            _ => 0
        };
    }

    private static double? Aggregate(AggregateFunction fn, IEnumerable<DataRow> rows, string? column)
    {
        var values = column is null ? [] : rows.Select(r => r[column]).Where(v => v is not DBNull and not null).ToList();
        double? Number(object v) => v is IConvertible c && double.TryParse(Convert.ToString(c, System.Globalization.CultureInfo.InvariantCulture),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
        var numbers = values.Select(Number).Where(n => n is not null).Select(n => n!.Value).ToList();
        return fn switch
        {
            AggregateFunction.Count => column is null ? rows.Count() : values.Count,
            AggregateFunction.DistinctCount => values.Distinct(KeyComparer.Instance).Count(),
            AggregateFunction.Average => numbers.Count > 0 ? numbers.Average() : null,
            AggregateFunction.Maximum => numbers.Count > 0 ? numbers.Max() : null,
            AggregateFunction.Minimum => numbers.Count > 0 ? numbers.Min() : null,
            _ => numbers.Sum()
        };
    }

    private sealed class NullsLast : IComparer<double?>
    {
        public static readonly NullsLast Instance = new();
        public int Compare(double? x, double? y) => (x, y) switch
        {
            (null, null) => 0, (null, _) => 1, (_, null) => -1, _ => x.Value.CompareTo(y.Value)
        };
    }

    // For a descending order, so that an empty summary still comes last.
    private sealed class NullsFirstDescending : IComparer<double?>
    {
        public static readonly NullsFirstDescending Instance = new();
        public int Compare(double? x, double? y) => (x, y) switch
        {
            (null, null) => 0, (null, _) => -1, (_, null) => 1, _ => x.Value.CompareTo(y.Value)
        };
    }

    // The table's columns renamed "Alias.Column".
    private static DataTable Qualified(string alias, DataTable table)
    {
        var q = new DataTable();
        foreach (DataColumn c in table.Columns)
            q.Columns.Add($"{alias}.{c.ColumnName}", c.DataType);
        foreach (DataRow row in table.Rows)
            q.Rows.Add(row.ItemArray);
        return q;
    }

    // A field can keep the name of a table since taken out of the report, when an old formula
    // still says it, and the converted report then reads "OldTable.Column", which nobody can
    // push. Its values are those of the table that has the column now: the only one, or the one
    // a field on the page, a group or a sort names, or else the report's first.
    private static void AddLeftoverNames(ReportDefinition report, List<string> reportTables, DataTable result)
    {
        var named = report.Sections.SelectMany(s => s.Objects).OfType<FieldObject>().Select(o => (Table: o.TableName, Column: o.FieldName))
            .Concat(report.Groups.Select(g => (Table: g.TableName, Column: g.FieldName)))
            .Concat(report.SortFields.Select(s => (Table: s.TableName, Column: s.FieldName)))
            .Where(n => n.Table.Length > 0).ToList();
        foreach (var field in report.Fields.OfType<DatabaseField>())
        {
            string leftover = $"{field.TableName}.{field.ColumnName}";
            if (field.TableName.Length == 0 || reportTables.Contains(field.TableName, StringComparer.OrdinalIgnoreCase)
                || result.Columns.Contains(leftover))
                continue;
            var source = named.Where(n => string.Equals(n.Column, field.ColumnName, StringComparison.OrdinalIgnoreCase)).Select(n => n.Table)
                .Concat(reportTables)
                .Select(t => result.Columns[$"{t}.{field.ColumnName}"])
                .FirstOrDefault(c => c is not null);
            if (source is null) continue;
            var added = result.Columns.Add(leftover, source.DataType);
            foreach (DataRow row in result.Rows)
                row[added] = row[source];
        }
    }

    // For every "Alias.Column" whose Column no other table in the result has, the same
    // values under "Column" too.
    private static void AddBareNames(DataTable result)
    {
        var bare = result.Columns.Cast<DataColumn>()
            .Select(c => (Column: c, Bare: c.ColumnName[(c.ColumnName.IndexOf('.') + 1)..]))
            .Where(p => p.Column.ColumnName.Contains('.'))
            .GroupBy(p => p.Bare, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1 && !result.Columns.Contains(g.Key))
            .Select(g => g.First())
            .ToList();
        foreach (var (column, name) in bare)
        {
            var added = result.Columns.Add(name, column.DataType);
            foreach (DataRow row in result.Rows)
                row[added] = row[column];
        }
    }

    private static DataTable Merge(DataTable left, DataTable right, string leftKey, string rightKey,
        LinkOperator op, bool keepLeft, bool keepRight)
    {
        var result = new DataTable();
        foreach (DataColumn c in left.Columns) result.Columns.Add(c.ColumnName, c.DataType);
        foreach (DataColumn c in right.Columns) result.Columns.Add(c.ColumnName, c.DataType);

        int leftCount = left.Columns.Count, rightCount = right.Columns.Count;
        bool hasLeftKey = left.Columns.Contains(leftKey), hasRightKey = right.Columns.Contains(rightKey);
        var matchedRight = new bool[right.Rows.Count];

        // An equal join finds its matches by hashing the key; any other comparison walks
        // the right side for each left row.
        Dictionary<object, List<int>>? index = null;
        if (op is LinkOperator.Equal or LinkOperator.Unknown && hasRightKey)
        {
            index = new Dictionary<object, List<int>>(KeyComparer.Instance);
            for (int i = 0; i < right.Rows.Count; i++)
            {
                var key = Normalize(right.Rows[i][rightKey]);
                if (key is null) continue;
                if (!index.TryGetValue(key, out var list)) index[key] = list = [];
                list.Add(i);
            }
        }

        foreach (DataRow l in left.Rows)
        {
            bool matched = false;
            if (hasLeftKey && hasRightKey)
            {
                var key = Normalize(l[leftKey]);
                if (key is not null)
                {
                    IEnumerable<int> candidates = index is not null
                        ? (index.TryGetValue(key, out var hits) ? hits : [])
                        : Enumerable.Range(0, right.Rows.Count).Where(i => Compare(key, Normalize(right.Rows[i][rightKey]), op));
                    foreach (int i in candidates)
                    {
                        matched = true;
                        matchedRight[i] = true;
                        var values = new object[leftCount + rightCount];
                        l.ItemArray.CopyTo(values, 0);
                        right.Rows[i].ItemArray.CopyTo(values, leftCount);
                        result.Rows.Add(values);
                    }
                }
            }
            if (!matched && keepLeft)
            {
                var values = new object[leftCount + rightCount];
                l.ItemArray.CopyTo(values, 0);
                for (int i = leftCount; i < values.Length; i++) values[i] = DBNull.Value;
                result.Rows.Add(values);
            }
        }
        if (keepRight)
        {
            for (int i = 0; i < right.Rows.Count; i++)
            {
                if (matchedRight[i]) continue;
                var values = new object[leftCount + rightCount];
                for (int j = 0; j < leftCount; j++) values[j] = DBNull.Value;
                right.Rows[i].ItemArray.CopyTo(values, leftCount);
                result.Rows.Add(values);
            }
        }
        return result;
    }

    // A second link between two tables already joined: keep the rows that satisfy it, and
    // the rows an outer join padded with nulls on either side.
    private static DataTable Filter(DataTable table, string leftKey, string rightKey, TableLink link)
    {
        if (!table.Columns.Contains(leftKey) || !table.Columns.Contains(rightKey)) return table;
        var result = table.Clone();
        foreach (DataRow row in table.Rows)
        {
            var a = Normalize(row[leftKey]);
            var b = Normalize(row[rightKey]);
            bool keep = (a is null || b is null)
                ? link.JoinType != TableJoinType.Inner
                : Compare(a, b, link.Operator);
            if (keep) result.Rows.Add(row.ItemArray);
        }
        return result;
    }

    private static DataTable CrossJoin(DataTable left, DataTable right)
    {
        var result = new DataTable();
        foreach (DataColumn c in left.Columns) result.Columns.Add(c.ColumnName, c.DataType);
        foreach (DataColumn c in right.Columns) result.Columns.Add(c.ColumnName, c.DataType);
        int leftCount = left.Columns.Count;
        foreach (DataRow l in left.Rows)
            foreach (DataRow r in right.Rows)
            {
                var values = new object[result.Columns.Count];
                l.ItemArray.CopyTo(values, 0);
                r.ItemArray.CopyTo(values, leftCount);
                result.Rows.Add(values);
            }
        return result;
    }

    private static LinkOperator Mirror(LinkOperator op) => op switch
    {
        LinkOperator.GreaterThan => LinkOperator.LessThan,
        LinkOperator.LessThan => LinkOperator.GreaterThan,
        LinkOperator.GreaterOrEqual => LinkOperator.LessOrEqual,
        LinkOperator.LessOrEqual => LinkOperator.GreaterOrEqual,
        _ => op
    };

    // Keys compare as a database would: nulls match nothing, numbers by value whatever their
    // width, strings without regard to case.
    private static object? Normalize(object? value) => value switch
    {
        null or DBNull => null,
        string s => s,
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal
            => Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture),
        _ => value
    };

    private static bool Compare(object a, object? b, LinkOperator op)
    {
        if (b is null) return false;
        if (op is LinkOperator.Equal or LinkOperator.Unknown) return KeyComparer.Instance.Equals(a, b);
        if (op == LinkOperator.NotEqual) return !KeyComparer.Instance.Equals(a, b);
        int c;
        if (a is string sa && b is string sb) c = string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
        else if (a is IComparable ca && a.GetType() == b.GetType()) c = ca.CompareTo(b);
        else return false;
        return op switch
        {
            LinkOperator.GreaterThan => c > 0,
            LinkOperator.LessThan => c < 0,
            LinkOperator.GreaterOrEqual => c >= 0,
            LinkOperator.LessOrEqual => c <= 0,
            _ => c == 0
        };
    }

    private sealed class KeyComparer : IEqualityComparer<object>
    {
        public static readonly KeyComparer Instance = new();

        public new bool Equals(object? x, object? y) =>
            x is string a && y is string b ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase) : object.Equals(x, y);

        public int GetHashCode(object obj) =>
            obj is string s ? StringComparer.OrdinalIgnoreCase.GetHashCode(s) : obj.GetHashCode();
    }
}
