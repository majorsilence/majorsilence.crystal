using System.Globalization;
using System.Text.RegularExpressions;

namespace Majorsilence.Crystal.Model;

/// <summary>
/// The direction a group's sort direction formula gives (Crystal's "Use a Formula as Group Sort
/// Order"): one of the constants crAscendingOrder, crDescendingOrder and crOriginalOrder, alone
/// or chosen by an If that tests one of the report's parameters. An If whose test fails and that
/// has no Else gives ascending order, whatever direction the group is stored with.
/// </summary>
public static class GroupSortFormula
{
    private static readonly Regex Choice = new(
        @"^if\s+(?<not>not\s+)?\(?\s*(?<not2>not\s+)?\{\?(?<name>[^}]+)\}\s*(?:(?<op>=|<>)\s*(?<value>true|false|""[^""]*""|'[^']*'|-?\d+(?:\.\d+)?)\s*)?\)?\s*then\s+(?<then>cr\w+)\s*(?:else\s+(?<else>.+))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The direction, or null for a formula of another shape and where it turns on a parameter
    /// <paramref name="parameter"/> gives no value for.
    /// </summary>
    /// <param name="formula">The formula's text, Crystal syntax; its comments are left out.</param>
    /// <param name="parameter">A parameter's value by its name, null when it is not known.</param>
    public static GroupSortOrder? Direction(string? formula, Func<string, object?>? parameter = null)
    {
        if (formula is null) return null;
        var code = formula.Split('\n')
            .Select(line => line.IndexOf("//", StringComparison.Ordinal) is var at and >= 0 ? line[..at] : line)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0);
        return Of(string.Join(" ", code).TrimEnd(';').Trim(), parameter);
    }

    private static GroupSortOrder? Of(string code, Func<string, object?>? parameter)
    {
        if (Constant(code) is { } constant) return constant;
        if (Choice.Match(code) is not { Success: true } m || Constant(m.Groups["then"].Value) is not { } met) return null;
        var unmet = m.Groups["else"].Success ? Of(m.Groups["else"].Value.Trim(), parameter) : GroupSortOrder.Ascending;
        if (unmet == met) return met;
        if (Test(m, parameter?.Invoke(m.Groups["name"].Value.Trim())) is not { } holds) return null;
        return holds ? met : unmet;
    }

    private static GroupSortOrder? Constant(string code) => code.ToLowerInvariant() switch
    {
        "crascendingorder" => GroupSortOrder.Ascending,
        "crdescendingorder" => GroupSortOrder.Descending,
        "croriginalorder" => GroupSortOrder.OriginalOrder,
        _ => null
    };

    // Whether the If's test holds for the parameter's value; null when it cannot be told.
    private static bool? Test(Match m, object? value)
    {
        string wanted = m.Groups["op"].Success ? m.Groups["value"].Value : "true";
        bool? equal = value switch
        {
            bool b when bool.TryParse(wanted, out bool w) => b == w,
            string s when wanted[0] is '"' or '\'' => string.Equals(s, wanted[1..^1], StringComparison.OrdinalIgnoreCase),
            null or bool or string or DateTime => null,
            IConvertible n when decimal.TryParse(wanted, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal w) =>
                n.ToDecimal(CultureInfo.InvariantCulture) == w,
            _ => null
        };
        bool negated = m.Groups["not"].Success ^ m.Groups["not2"].Success ^ m.Groups["op"].Value == "<>";
        return equal ^ negated;
    }
}
