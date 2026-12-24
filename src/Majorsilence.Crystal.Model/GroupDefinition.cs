using Majorsilence.Crystal.Model.Fields;

namespace Majorsilence.Crystal.Model;

public sealed class GroupDefinition
{
    public int Level { get; init; }
    // Settable: a sort override on a grouped report regroups it on the new field, as Crystal does.
    public string FieldName { get; set; } = string.Empty;
    /// <summary>The group field's table, by the alias the report uses; empty for a formula.</summary>
    public string TableName { get; set; } = string.Empty;
    // Settable: a direction formula can turn on a parameter, whose value comes with the render.
    public GroupSortOrder SortOrder { get; set; } = GroupSortOrder.Ascending;

    /// <summary>
    /// Crystal's "Use a Formula as Group Sort Order": the formula that gives the group's
    /// direction, null for a group without one. Where it gives one direction whatever the
    /// parameters are, <see cref="SortOrder"/> is that direction; one that turns on a
    /// parameter is worked out when the report is rendered (<see cref="GroupSortFormula"/>).
    /// </summary>
    public string? SortOrderFormula { get; init; }

    /// <summary>
    /// The interval a group on a date or time field breaks on ("for each month"); every
    /// other group breaks on each value.
    /// </summary>
    public GroupCondition Condition { get; init; } = GroupCondition.EachValue;

    /// <summary>
    /// Crystal's "Use a Formula as Group Name": the name of the formula field ("Group #2 Name")
    /// whose value the group's name prints, null for a group named by its own value.
    /// </summary>
    public string? NameFormula { get; init; }

    // Settable: the flag is on the group's area, read after the group itself.
    public bool RepeatGroupHeader { get; set; }

    /// <summary>
    /// Crystal's "Keep Group Together": a group that does not fit in the space left on the
    /// page starts on the next one. Settable for the reason RepeatGroupHeader is.
    /// </summary>
    public bool KeepTogether { get; set; }

    /// <summary>
    /// Keep only this group's top (or bottom) N instances by a summary, in that order; null
    /// for a group that prints every instance in its own sort order.
    /// </summary>
    public GroupTopN? TopN { get; set; }
}

/// <summary>
/// A group's top or bottom N: the groups ranked by a summary of a field, the first
/// <see cref="Count"/> printed. The others are discarded or gathered under
/// <see cref="OthersName"/>; either way Crystal's report totals still include their records.
/// </summary>
public sealed class GroupTopN
{
    public int Count { get; init; }

    /// <summary>The lowest N rather than the highest.</summary>
    public bool Bottom { get; set; }

    public AggregateFunction Function { get; set; } = AggregateFunction.Sum;

    /// <summary>The summarised column, and its table by the alias the report uses.</summary>
    public string FieldName { get; set; } = string.Empty;
    public string TableName { get; set; } = string.Empty;

    /// <summary>Whether the groups past N are left out, rather than gathered as one.</summary>
    public bool DiscardOthers { get; init; } = true;

    /// <summary>What the gathered other groups are called when they are not discarded.</summary>
    public string OthersName { get; init; } = "Others";
}

public enum GroupSortOrder { Ascending, Descending, OriginalOrder, Specified }
public enum GroupCondition
{
    EachValue, Daily, Weekly, Biweekly, Semimonthly, Monthly, Quarterly, Semiannually, Annually,
    BySecond, ByMinute, ByHour, ByAmPm
}
