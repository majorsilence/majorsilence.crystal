namespace Majorsilence.Crystal.Model.Fields;

/// <summary>
/// A field as Crystal's records and formulas name it: a column as "Table.Column", and a
/// formula, running total, parameter or SQL expression by its marker and its name alone,
/// "@Name", "#Name", "?Name" or "%Name".
/// </summary>
public static class FieldNaming
{
    /// <summary>
    /// Where the full stop between a reference's table and column is, or -1 where it names no
    /// table. The first one is it, as a column's own name can hold more. The name behind a
    /// marker has no table, so a stop there is part of the name: the formula "No. of Units" is
    /// "@No. of Units", and a subreport's parameter "?Pm-Orders.Id". A summary is named by
    /// what it summarizes, "Sum of Orders.Amount" or "Sum of @No. of Units".
    /// </summary>
    public static int TableStop(string reference)
    {
        int stop = reference.IndexOf('.');
        if (stop < 0) return -1;
        string before = reference[..stop].TrimStart(' ', '{');
        return StartsWithMarker(before) || Markers.Any(m => before.Contains(" of " + m, StringComparison.Ordinal))
            ? -1 : stop;
    }

    /// <summary>The table a reference names, or "" where it names none.</summary>
    public static string Table(string reference) =>
        TableStop(reference) is > 0 and var stop ? reference[..stop] : string.Empty;

    /// <summary>A reference without the table it names.</summary>
    public static string WithoutTable(string reference) =>
        TableStop(reference) is >= 0 and var stop ? reference[(stop + 1)..] : reference;

    /// <summary>Whether a reference is to a formula, running total, parameter or SQL expression.</summary>
    public static bool StartsWithMarker(string reference) => reference.Length > 0 && Markers.Contains(reference[0]);

    private const string Markers = "@#?%";
}
