using System.Collections.Generic;

namespace Majorsilence.Crystal.Model.Fields;

public sealed class ParameterField : ReportField
{
    public string PromptText { get; init; } = string.Empty;
    // Settable for the same reason DatabaseField.DataType is: the parser refines
    // synthesized parameters' types from usage (see BackfillTableNamesFromFormulas).
    public string DataType { get; set; } = string.Empty;

    /// <summary>
    /// A Date parameter, as against a DateTime one. <see cref="DataType"/> is "DateTime" for
    /// both; this says Crystal prints only the date (see DatabaseField.DateOnly).
    /// </summary>
    public bool DateOnly { get; init; }

    /// <summary>A Time, with no date (see DatabaseField.TimeOnly).</summary>
    public bool TimeOnly { get; init; }

    /// <summary>
    /// A Currency parameter, as against a Number one. <see cref="DataType"/> is "Float64" for
    /// both; this says a field showing it takes its Currency number format (see
    /// DatabaseField.Currency).
    /// </summary>
    public bool Currency { get; init; }
    public bool AllowMultipleValues { get; init; }
    public string? DefaultValue { get; init; }
    /// <summary>Static pick-list entries as (Value, Label) pairs. Empty when no pick-list is defined.</summary>
    public IReadOnlyList<(string Value, string Label)> PickListValues { get; init; } = [];
}
