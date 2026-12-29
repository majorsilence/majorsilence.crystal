namespace Majorsilence.Crystal.Runtime;

/// <summary>
/// Read-only metadata about a parsed .rpt, shaped to mirror the sibling CrystalCmd
/// solution's <c>CrystalReportsAnalyzer</c> introspection output (parameters, tables,
/// subreports recursively, report object positions/text) — but sourced directly from
/// the already-parsed <c>Majorsilence.Crystal.Model.ReportDefinition</c>, with no render
/// step needed.
/// </summary>
public sealed class ReportAnalysis
{
    public required IReadOnlyList<string> Parameters { get; init; }

    /// <summary>Parameter name -> this model's <c>ParameterField.DataType</c> string.</summary>
    public required IReadOnlyDictionary<string, string> ParametersExtended { get; init; }

    /// <summary>The report's tables in the order Crystal numbers them: its <c>Database.Tables[0]</c> is the first.</summary>
    public required IReadOnlyList<DataTableAnalysis> DataTables { get; init; }

    /// <summary>
    /// How the tables are joined, in the order the links apply; what a caller pushing one
    /// table per Crystal table (<c>RuntimeOverrides.TableData</c>) can expect the engine to
    /// do with them. Empty for a one-table report.
    /// </summary>
    public required IReadOnlyList<TableLinkAnalysis> TableLinks { get; init; }

    public required IReadOnlyList<SubreportAnalysis> Subreports { get; init; }
    public required IReadOnlyList<ReportObjectAnalysis> ReportObjects { get; init; }
}

public sealed class DataTableAnalysis
{
    public required string TableName { get; init; }
    public required IReadOnlyList<string> ColumnNames { get; init; }
}

public sealed class TableLinkAnalysis
{
    public required string SourceTable { get; init; }
    public required string SourceColumn { get; init; }
    public required string TargetTable { get; init; }
    public required string TargetColumn { get; init; }

    /// <summary>Inner, LeftOuter, RightOuter or FullOuter, as <c>Model.TableJoinType</c> names them.</summary>
    public required string JoinType { get; init; }
}

public sealed class SubreportAnalysis
{
    /// <summary>
    /// The subreport as Crystal names it (its report's own name, e.g. "CanadaOrders.rpt"),
    /// or the placed object's name when the file records none. Overrides accept either.
    /// </summary>
    public required string SubreportName { get; init; }

    /// <summary>The placed object's name (e.g. "Subreport1"), the other name overrides accept.</summary>
    public string ObjectName { get; init; } = string.Empty;

    public required IReadOnlyList<string> Parameters { get; init; }
    public required IReadOnlyList<DataTableAnalysis> DataTables { get; init; }
}

public sealed class ReportObjectAnalysis
{
    public required string ObjectName { get; init; }
    public required int Width { get; init; }
    public required int TopPosition { get; init; }

    /// <summary>Literal text for a TextObject; otherwise the object's model type name.</summary>
    public required string ObjectValue { get; init; }
}
