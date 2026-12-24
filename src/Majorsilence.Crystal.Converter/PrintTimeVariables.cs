using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Converter;

/// <summary>
/// Crystal's commonest use of a variable, written as the aggregate it amounts to (#19).
///
/// A variable that is not Local keeps its value from one evaluation to the next, and
/// reports use that to total or list a group's records in three formulas: one in the
/// group header sets the variable to a constant, one in the details adds each record's
/// piece to it ("x := x + {T.Item} + chr(10)", usually in a suppressed section), and one
/// in the group footer shows it ("trim(x)"). An RDL expression has no variables, so all
/// three degraded to an empty value, and the footer printed nothing.
///
/// Between the reset and the footer, the details formula has run once for each of the
/// group's records, in order, so the footer's value is an aggregate of the piece over the
/// group's rows: Join(Aggregate(piece), "") for a string, Sum(piece) for a number. That is
/// what the footer formula is written as, with the variable replaced by its aggregate. It
/// goes on the footer's own textbox rather than the calculated field, because this engine
/// evaluates a calculated field per row with no group to aggregate over, and an aggregate
/// written in a group footer with no scope aggregates over that group.
///
/// Only the exact shape is rewritten; anything else keeps the empty value it had:
/// - the footer formula reads its variables and writes none, and is placed in one group's
///   footer only, or the report footer only;
/// - each variable is written only by resets (a constant, optionally under
///   "if not InRepeatedGroupHeader"), placed in that group's header (the report header for
///   a report-footer display), and by accumulations ("v := v + piece", optionally under
///   "if condition then"), each placed once and in details sections only;
/// - no reset or accumulation is referenced by another formula, so none runs anywhere else.
///   The footer formula may be: it only reads, so running it elsewhere as well changes
///   nothing it prints in the footer.
/// A formula that is placed nowhere does not run in Crystal, so it is ignored here too.
///
/// A number nothing resets, shown in a group's footer, carries over from the groups before
/// and is written as the running sum over the report, where the report runs once and
/// nothing outside it writes the variable (see Aggregate).
///
/// A grand total adds up the groups' own: a formula in the group footer adds what the footer
/// shows ("all := all + {@Total}"), and one in the report footer, or an outer group's, shows
/// it. The groups' sums added up are the sum over the records, so that is what it is written
/// as. In Basic syntax the last formula may clear the variable once it has read it ("formula =
/// all", "all = 0"); in the report footer nothing prints after it.
/// </summary>
internal static class PrintTimeVariables
{
    private const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex Declaration = new(
        @"^(?:(Local|Global|Shared)\s+)?(Number|Currency|String|Boolean|Date|DateTime|Time)Var(\s+Array)?\s+([A-Za-z_]\w*)\s*(?::=\s*(.*))?$",
        Ci | RegexOptions.Singleline);

    private static readonly Regex EvaluationTime = new(
        @"^(WhilePrintingRecords|WhileReadingRecords|BeforeReadingRecords)$", Ci);

    private static readonly Regex Constant = new(
        @"^(-?\d+(\.\d+)?|""[^""]*""|'[^']*'|True|False)$", Ci);

    private enum Kind { Reset, Accumulate, Read, Unsupported }

    private sealed record Use(Kind Kind, string? Piece = null, string? Condition = null);

    // Declared: variable -> declared numeric. Clears: the formula sets its variable to a constant
    // once it has taken its value from it, which Statements then leaves out.
    private sealed record Formula(FormulaField Field, string Name, List<string> Statements,
        Dictionary<string, bool> Declared, bool Clears = false);

    // A footer formula that prints a sum over its group's records: the group's level, and what
    // each record adds, as RDL expressions to add up.
    private sealed record GroupTotal(int Level, List<string> Pieces);

    /// <summary>
    /// The footer expression for each formula that fits, keyed by the formula's name as a
    /// placed field names it (no "@"). <paramref name="transpile"/> turns Crystal formula text
    /// into an RDL expression with its leading "=", or null when it cannot be used, and
    /// <paramref name="valueOf"/> gives the calculated field a formula was written as.
    /// </summary>
    internal static Dictionary<string, string> FooterExpressions(ReportDefinition report,
        Func<string, string?> transpile, Func<string, string?> valueOf, ReportDefinition? root = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var formulas = new List<Formula>();
        // Variables something this does not read could also write: a formula it cannot
        // follow, or a subreport sharing the variable.
        var untracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in report.Fields.OfType<FormulaField>())
        {
            if ((Parse(f, restateBasic: true) ?? ParseShownThenCleared(f)) is Formula { Declared.Count: > 0 } parsed)
            {
                formulas.Add(parsed);
                continue;
            }
            // A Basic-syntax formula can carry a Crystal-syntax label (the dialect flag is
            // not decoded), and its declarations look nothing like Crystal's, so both kinds
            // are looked for.
            untracked.UnionWith(DeclaredInBasic(f.FormulaText, sharedOnly: false));
            untracked.UnionWith(DeclaredInCrystal(f.FormulaText, sharedOnly: false));
        }
        foreach (var sub in Subreports(report))
            foreach (var f in sub.Fields.OfType<FormulaField>())
                untracked.UnionWith(DeclaredInCrystal(f.FormulaText, sharedOnly: true)
                    .Concat(DeclaredInBasic(f.FormulaText, sharedOnly: true)));
        if (formulas.Count == 0) return result;

        var placements = Placements(report);
        var referencedByFormula = ReferencedByAnotherFormula(report);
        var ownFormulas = report.Fields.OfType<FormulaField>().ToHashSet();
        var writers = VariableWriters.Collect(root ?? report);
        bool runsOnce = RunsOnce(report, root ?? report);
        // A variable nothing outside this report writes, in a report run once: with no reset it
        // starts at 0 and carries on through every group.
        bool FromZero(string v) => runsOnce && (!writers.TryGetValue(v, out var w) || w.All(ownFormulas.Contains));

        // A grand total adds up what the footers inside it show, so it is found once they are.
        var totals = new Dictionary<string, GroupTotal>(StringComparer.OrdinalIgnoreCase);
        var displaysRead = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (bool more = true; more;)
        {
            more = false;
            foreach (var display in formulas)
            {
                if (result.ContainsKey(display.Name)) continue;
                if (!placements.TryGetValue(display.Name, out var shownAt) || shownAt.Count == 0) continue;
                if (shownAt.Any(p => p.Text)) continue;
                // One footer: a group's, all at one level, or the report's.
                var types = shownAt.Select(p => p.Type).Distinct().ToList();
                if (types.Count != 1 || types[0] is not (SectionType.GroupFooter or SectionType.ReportFooter)) continue;
                bool reportFooter = types[0] == SectionType.ReportFooter;
                var levels = shownAt.Select(p => p.Level).Distinct().ToList();
                if (!reportFooter && levels.Count != 1) continue;
                int level = levels[0];
                if (display.Clears && (!reportFooter || shownAt.Count > 1)) continue;

                var vars = display.Declared.Keys.ToList();
                if (vars.Any(v => UseOf(display, v).Kind != Kind.Read)) continue;
                if (FinalExpression(display) is not string shown) continue;

                if (vars.Any(untracked.Contains)) continue;
                var aggregates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var v in vars)
                {
                    // Shown alone, the list is printed and nothing more is made of it.
                    bool printedAlone = vars.Count == 1 && Regex.IsMatch(Unwrap(shown),
                        $@"^(?:(?:L|R)?Trim\s*\(\s*{Regex.Escape(v)}\s*\)|{Regex.Escape(v)})$", Ci);
                    if (Aggregate(v, display.Declared[v], formulas, display, placements, referencedByFormula,
                            reportFooter, level, transpile, totals, out var perRecord, printedAlone, FromZero(v)) is not string aggregate)
                    {
                        aggregates.Clear();
                        if (printedAlone && reportFooter && !display.Declared[v] && FromZero(v)
                            && GroupLines(v, formulas, display, placements, referencedByFormula, valueOf, totals) is { } line)
                            result[display.Name] = line;
                        break;
                    }
                    aggregates[v] = aggregate;
                    if (perRecord is not null && !reportFooter && vars.Count == 1
                        && Unwrap(shown).Equals(v, StringComparison.OrdinalIgnoreCase))
                        totals[display.Name] = new GroupTotal(level, perRecord);
                }
                if (aggregates.Count != vars.Count) continue;

                // The footer formula's own expression, with each variable standing in as a
                // placeholder formula reference the transpiler leaves as a field.
                string text = shown;
                foreach (var v in vars)
                    text = ReplaceVariable(text, v, "{@" + Placeholder(v) + "}");
                if (transpile(text) is not string expr) continue;
                foreach (var v in vars)
                    expr = expr.Replace($"Fields!{Placeholder(v)}.Value", "(" + aggregates[v] + ")", StringComparison.OrdinalIgnoreCase);
                if (expr.Contains("Fields!" + PlaceholderPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                result[display.Name] = expr;
                more = true;
            }

            // A formula that adds up the footer's displays ("{@Total A} + {@Total B}"), placed in the
            // same footer, reads what they print there. It only reads them, so it is written with
            // each display's footer expression in place of its field. One that keeps its answer in a
            // variable of its own ("Shared Due As Number", "Due = {@Total A} + {@Total B}", "formula =
            // Due") prints the same.
            if (result.Count == 0) return result;
            foreach (var reader in report.Fields.OfType<FormulaField>())
            {
                string name = Name(reader);
                if (result.ContainsKey(name) && !displaysRead.ContainsKey(name) || !placements.TryGetValue(name, out var readAt)
                    || readAt.Count == 0 || readAt.Any(p => p.Text))
                    continue;
                // Read again when a display it reads has been found since.
                var read = FormulasRead(reader.FormulaText).Where(result.ContainsKey).ToList();
                if (read.Count <= displaysRead.GetValueOrDefault(name)) continue;
                var sites = readAt.Select(p => (p.Type, p.Level)).ToHashSet();
                if (sites.Count != 1 || read.Any(d => placements[d].Select(p => (p.Type, p.Level)).Any(x => !sites.Contains(x)))) continue;
                if (WithPlaceholders(reader.FormulaText, read, transpile) is not string expr) continue;
                if ((DeclaredInCrystal(reader.FormulaText, false).Any() || DeclaredInBasic(reader.FormulaText, false).Any())
                    && !Enumerable.Range(0, read.Count).All(i => expr.Contains(ReadPlaceholder(i), StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (sites.Single() is (SectionType.GroupFooter, var level) && AddedUp(expr, read, level, totals) is { } pieces)
                    totals[name] = new GroupTotal(level, pieces);
                for (int i = 0; i < read.Count; i++)
                    expr = expr.Replace(ReadPlaceholder(i), "(" + result[read[i]][1..] + ")", StringComparison.OrdinalIgnoreCase);
                if (expr.Contains("Fields!" + PlaceholderPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                result[name] = expr;
                displaysRead[name] = read.Count;
                more = true;
            }
        }
        return result;
    }

    // The formulas a formula refers to, outside its comments.
    private static List<string> FormulasRead(string text) =>
        Regex.Matches(Regex.Replace(text, @"//[^\r\n]*", ""), @"\{@([^{}]+)\}").Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string ReadPlaceholder(int i) => $"Fields!{Placeholder("Read" + i)}.Value";

    // Crystal formula text as RDL, with each formula of <paramref name="read"/> it refers to
    // left as ReadPlaceholder of its place in that list.
    private static string? WithPlaceholders(string text, List<string> read, Func<string, string?> transpile)
    {
        for (int i = 0; i < read.Count; i++)
            text = Regex.Replace(text, @"\{@" + Regex.Escape(read[i]) + @"\}", "{@" + Placeholder("Read" + i) + "}", Ci);
        return transpile(text);
    }

    // What each record adds to an expression WithPlaceholders gave, where it is nothing but group
    // totals of one level added up; null otherwise.
    private static List<string>? AddedUp(string expr, List<string> read, int level, Dictionary<string, GroupTotal> totals)
    {
        var pieces = new List<string>();
        foreach (var term in Regex.Replace(expr, @"^=|[()\s]", "").Split('+'))
        {
            int i = Enumerable.Range(0, read.Count).FirstOrDefault(n => term.Equals(ReadPlaceholder(n), StringComparison.OrdinalIgnoreCase), -1);
            if (i < 0 || !totals.TryGetValue(read[i], out var total) || total.Level != level) return null;
            pieces.AddRange(total.Pieces);
        }
        return pieces;
    }

    /// <summary>
    /// Formulas that number the records as they print: "WhilePrintingRecords; Global
    /// NumberVar n; n := n + 1", optionally ending "n". Evaluated once for each record, in
    /// details only, with nothing else writing n, the value is the record's position from the
    /// first: RowNumber(Nothing). Crystal evaluates a print-time formula once per record
    /// however many places use it, so a details colour formula reading it ("if {@Line_#} mod 2
    /// <> 0") reads the same number as the field showing it. Written as "" as variables are,
    /// boyum__BOM's line numbers printed nothing and its row colour formula failed.
    /// <paramref name="writers"/> is VariableWriters.Collect over the whole report tree.
    /// </summary>
    internal static HashSet<string> RecordCounters(ReportDefinition report,
        Dictionary<string, HashSet<FormulaField>> writers)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var formulas = report.Fields.OfType<FormulaField>().ToList();
        Dictionary<string, List<Placement>>? placements = null;
        foreach (var f in formulas)
        {
            if (f.Syntax != FormulaSyntax.Crystal || Parse(f) is not Formula parsed || parsed.Declared.Count != 1)
                continue;
            var (v, numeric) = parsed.Declared.Single();
            if (!numeric || !writers.TryGetValue(v, out var w) || w.Count != 1 || !w.Contains(f))
                continue;
            var rest = parsed.Statements.Where(s => !Declaration.IsMatch(s)).Select(Unwrap).ToList();
            string V = Regex.Escape(v);
            if (rest.Count is < 1 or > 2 || !Regex.IsMatch(rest[0], $@"^{V}\s*:=\s*{V}\s*\+\s*1$", Ci)
                || rest.Count == 2 && !rest[1].Equals(v, StringComparison.OrdinalIgnoreCase))
                continue;
            placements ??= Placements(report);
            var sites = EvaluatedIn(Name(f), report, formulas, placements, []);
            if (sites is { Count: > 0 } && sites.All(t => t == SectionType.Details))
                result.Add(Name(f));
        }
        return result;
    }

    /// <summary>
    /// What a carried string variable holds when a formula that adds to it starts, keyed by
    /// the formula's name and then the variable's. An address built in a Shared variable
    /// ("Shared Addr As String", then "Addr = Addr + {T.Line1} + Chr(10)" for each line that
    /// is not blank) reads the variable before writing it, and is paired with a formula that
    /// empties it ("Addr = """), placed in a section that prints before it, often a suppressed
    /// page header: Crystal still evaluates a suppressed section's formulas. So each time the
    /// address prints, the variable starts from what that reset left. Read as whatever an
    /// earlier evaluation left, the formula gave up and printed nothing, and a section
    /// suppressed when the address is empty never printed.
    ///
    /// Only that shape is taken: every other formula writing the variable in the whole report
    /// tree is of this report and sets it to one string constant (optionally under "if not
    /// InRepeatedGroupHeader") and nothing else, and is placed or used somewhere; the formula
    /// itself is evaluated somewhere, but not in the details, where it would run once for
    /// each record and carry each record's lines into the next. <paramref name="writers"/> is
    /// VariableWriters.Collect over the whole report tree.
    ///
    /// A formula that is the only writer of its variable, with no reset anywhere, adds to it
    /// from "", the value it holds before anything writes it, where it is evaluated outside the
    /// details. That is what Crystal prints the first time it runs: a notice's property address,
    /// in a group header, prints its own lines on the first notice. Crystal never empties the
    /// variable, so each notice after it prints every earlier notice's lines and then its own;
    /// this prints its own alone there, where before it printed nothing at all.
    /// </summary>
    internal static Dictionary<string, Dictionary<string, string>> CarriedStarts(ReportDefinition report,
        Dictionary<string, HashSet<FormulaField>> writers)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var formulas = report.Fields.OfType<FormulaField>().ToList();
        Dictionary<string, List<Placement>>? placements = null;
        HashSet<string>? referenced = null;
        HashSet<string>? used = null;
        foreach (var (v, all) in writers)
        {
            // A formula placed nowhere and used by nothing never runs, so it writes nothing: a
            // reset left behind when its section's objects were deleted does not empty the
            // variable, and the formula that builds it is its only writer in effect.
            used ??= UsedSomewhere(report);
            var w = all.Count < 2 ? all
                : all.Where(f => !formulas.Contains(f) || used.Contains(Name(f))).ToHashSet();
            if (w.Count == 1 && formulas.Contains(w.First()))
            {
                // Nothing but the formula itself writes the variable, so the first time it
                // runs the variable holds nothing yet: "". Placed in a header, the address
                // block's own lines are what Crystal prints for the first group; for each
                // group after it Crystal prints the earlier groups' lines first, which no
                // expression here can carry from one group to the next.
                placements ??= Placements(report);
                var own = EvaluatedIn(Name(w.First()), report, formulas, placements, []);
                if (own is not { Count: > 0 } || own.Contains(SectionType.Details)) continue;
                if (!result.TryGetValue(Name(w.First()), out var alone))
                    result[Name(w.First())] = alone = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                alone[v] = "\"\"";
                continue;
            }
            if (w.Count < 2 || !w.All(formulas.Contains)) continue;
            var resets = w.Select(f => (Field: f, Value: ResetConstant(f, v))).Where(r => r.Value is not null).ToList();
            var others = w.Where(f => resets.All(r => r.Field != f)).ToList();
            if (others.Count != 1 || resets.Count == 0 || resets.Select(r => r.Value).Distinct().Count() != 1
                || resets[0].Value is not ['"', ..] and not ['\'', ..])
                continue;
            placements ??= Placements(report);
            referenced ??= ReferencedByAnotherFormula(report);
            if (!resets.All(r => placements.ContainsKey(Name(r.Field)) || referenced.Contains(Name(r.Field)))) continue;
            var sites = EvaluatedIn(Name(others[0]), report, formulas, placements, []);
            if (sites is not { Count: > 0 } || sites.Contains(SectionType.Details)) continue;
            if (!result.TryGetValue(Name(others[0]), out var starts))
                result[Name(others[0])] = starts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            starts[v] = resets[0].Value!;
        }

        // A string variable that nothing Crystal evaluates writes holds "" wherever it is read:
        // the formulas that would fill it are placed nowhere and used by nothing that runs, as
        // when a section's objects were deleted and its formulas left behind. A line that joins
        // such a variable to a label and an amount Crystal prints with the variable empty and
        // the rest as written; read as an earlier evaluation's value, the formula gave up and
        // printed nothing.
        placements ??= Placements(report);
        var elsewhere = FormulaTextsOutsideFormulas(report);
        bool NeverRuns(FormulaField f) => formulas.Contains(f) && elsewhere is not null
            && EvaluatedIn(Name(f), report, formulas, placements, []) is { Count: 0 }
            && !elsewhere.Any(t => t.Contains("@" + Name(f), StringComparison.OrdinalIgnoreCase));
        foreach (var f in formulas)
        {
            if (Parse(f) is not Formula parsed) continue;
            foreach (var (v, numeric) in parsed.Declared)
            {
                if (numeric || writers.TryGetValue(v, out var all) && !all.All(NeverRuns)) continue;
                if (!result.TryGetValue(Name(f), out var starts))
                    result[Name(f)] = starts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                starts.TryAdd(v, "\"\"");
            }
        }
        return result;
    }

    // The formula texts of a report's sections, objects, groups, running totals, subreport
    // links and selection, which name the formulas they run; null where a chart or cross-tab
    // names its fields in ways not read here.
    private static List<string>? FormulaTextsOutsideFormulas(ReportDefinition report)
    {
        var objects = report.Sections.SelectMany(s => s.Objects).ToList();
        if (objects.Any(o => o is ChartObject or CrossTabObject))
            return null;
        return report.Sections.SelectMany(s => new[] { s.SuppressFormula, s.NewPageBeforeFormula,
                s.NewPageAfterFormula, s.NewPageAfterRecordsFormula, s.BackColorFormula })
            .Concat(objects.SelectMany(o => new[] { o.SuppressFormula, o.Format?.DateOrderFormula,
                o.Format?.CurrencySymbolFormula, o.Format?.CurrencySymbolTypeFormula, o.Format?.FontSizeFormula,
                o.Format?.FontStyleFormula, o.Format?.BorderTopFormula, o.Format?.BorderBottomFormula }))
            .Concat(objects.OfType<SubreportObject>().SelectMany(s => s.Links.Keys.Concat(s.Links.Values).Append(s.OnDemandCaptionFormula)))
            .Concat(report.Groups.SelectMany(g => new[] { g.SortOrderFormula, g.FieldName }))
            .Concat(report.Fields.OfType<RunningTotalField>().SelectMany(r => new[] { r.SummarizedFieldName, r.EvaluateCondition, r.ResetCondition }))
            .Append(report.RecordSelectionFormula).Append(report.GroupSelectionFormula)
            .OfType<string>().ToList();
    }

    /// <summary>
    /// What a string variable emptied in the page header holds when a formula in the details
    /// starts to add to it, keyed as CarriedStarts is, with the group whose first record the
    /// value is for. Crystal empties the variable at the top of each page and runs the details'
    /// formula record by record, so an address line in the details prints the lines of every
    /// record before it on its page and then its own. Which records share a page is not known
    /// here, but where two of them never can, the variable starts from what the reset left:
    ///
    /// - on every record (Group is null), where each starts a page or one record's sections
    ///   leave no room on the page for the next one's;
    /// - on a group's first record, where each group starts a page, or where the sections from
    ///   the last record of one group to the first of the next are taller than the page. An
    ///   invoice whose header fills half a page is the usual case.
    ///
    /// The other records of such a group keep the empty value: Crystal prints the earlier
    /// records' lines before theirs when they are on the same page and not when they are not.
    /// Sections only grow, so their designed heights are the least they take; one that may be
    /// left out counts for nothing. A page whose paper is the printer's has no known height.
    /// </summary>
    internal static Dictionary<string, (Dictionary<string, string> Starts, int? Group)> PageStarts(ReportDefinition report,
        Dictionary<string, HashSet<FormulaField>> writers)
    {
        var result = new Dictionary<string, (Dictionary<string, string> Starts, int? Group)>(StringComparer.OrdinalIgnoreCase);
        if (report.DetailColumns is not null) return result;
        var formulas = report.Fields.OfType<FormulaField>().ToList();
        Dictionary<string, List<Placement>>? placements = null;
        HashSet<string>? used = null;
        foreach (var (v, all) in writers)
        {
            if (all.Count < 2) continue;
            used ??= UsedSomewhere(report);
            var w = all.Where(f => !formulas.Contains(f) || used.Contains(Name(f))).ToList();
            if (w.Count != 2 || !w.All(formulas.Contains)) continue;
            if (w.FirstOrDefault(f => ResetConstant(f, v) is not null) is not { } reset
                || ResetConstant(reset, v) is not { } start || start[0] is not ('"' or '\''))
                continue;
            var add = w.Single(f => f != reset);
            placements ??= Placements(report);
            if (EvaluatedIn(Name(reset), report, formulas, placements, []) is not [SectionType.PageHeader]
                || EvaluatedIn(Name(add), report, formulas, placements, []) is not [SectionType.Details]
                || !placements.ContainsKey(Name(add))
                || NeverSharesAPage(report, Name(add)) is not { } alone)
                continue;
            if (!result.TryGetValue(Name(add), out var starts))
                result[Name(add)] = starts = (new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), alone.Group);
            starts.Starts[v] = start;
        }
        return result;
    }

    // Whether the field showing a formula in the details is never on a page with the same
    // field of an earlier record: of any (Group null), or of an earlier instance of a group,
    // the innermost for which that holds. Null where neither is certain.
    private static (bool Certain, int? Group)? NeverSharesAPage(ReportDefinition report, string formula)
    {
        var details = report.Sections.Where(s => s.Type == SectionType.Details).ToList();
        int at = details.FindIndex(s => s.Objects.OfType<FieldObject>().Any(o => o.FieldName.Trim('{', '}')
            .Equals("@" + formula, StringComparison.OrdinalIgnoreCase)));
        if (at < 0) return null;
        var formulas = report.Fields.OfType<FormulaField>().GroupBy(Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        bool AlwaysPrints(Section s) =>
            !s.Suppress && string.IsNullOrWhiteSpace(s.SuppressFormula) && !s.Underlay
            && (!s.SuppressBlank || s.Objects.Any(o => NeverBlank(o, formulas)));
        bool BreaksBefore(Section s) => AlwaysPrints(s) && s.NewPageBefore && s.NewPageBeforeFormula is null;
        bool BreaksAfter(Section s) => AlwaysPrints(s) && s.NewPageAfter && s.NewPageAfterFormula is null;

        int printable = report.Page.PaperFromPrinter ? int.MaxValue
            : report.Page.HeightTwips - report.Page.TopMarginTwips - report.Page.BottomMarginTwips;
        // A section kept together needs all its height to print under the last record's. One
        // that is not prints what fits, and is counted as nothing.
        var own = details[at];
        int ownHeight = AlwaysPrints(own) ? own.HeightTwips : 0;
        bool Parted(IEnumerable<Section> between)
        {
            var sections = between.ToList();
            return BreaksAfter(own) || BreaksBefore(own) || sections.Any(s => BreaksBefore(s) || BreaksAfter(s))
                || ownHeight + sections.Where(AlwaysPrints).Sum(s => (long)s.HeightTwips)
                    + (own.KeepTogether ? ownHeight : 0) > printable;
        }

        var after = details.Skip(at + 1);
        var before = details.Take(at);
        if (details.Any(s => s.NewPageAfterRecords == 1 && s.NewPageAfterRecordsFormula is null) || Parted(after.Concat(before)))
            return (true, null);
        for (int level = report.Groups.Count - 1; level >= 0; level--)
            if (Parted(after
                    .Concat(report.Sections.Where(s => s.Type is SectionType.GroupFooter or SectionType.GroupHeader && s.GroupLevel >= level))
                    .Concat(before)))
                return (true, level);
        return null;
    }

    // Whether an object prints something whatever the data, so that a section that suppresses
    // itself when blank prints: a label, a line or box, or a formula that reads no record and
    // decides nothing, and holds the date or some text ("Due: " + ToText({?Due})).
    private static bool NeverBlank(ReportObject o, Dictionary<string, FormulaField> formulas)
    {
        if (o.SuppressOverride == true || !string.IsNullOrWhiteSpace(o.SuppressFormula)) return false;
        if (o is ShapeObject) return true;
        if (o is TextObject t) return !string.IsNullOrWhiteSpace(Regex.Replace(t.Text ?? "", @"\{[^}]*\}", ""));
        if (o is not FieldObject f || f.Format?.SuppressIfDuplicated == true
            || !f.FieldName.Trim('{', '}').StartsWith('@')
            || !formulas.TryGetValue(f.FieldName.Trim('{', '}').TrimStart('@'), out var formula))
            return false;
        string text = Regex.Replace(formula.FormulaText, @"//[^\r\n]*", "");
        string code = StripStrings(text);
        return !Regex.IsMatch(text, @"\{[^?]") && !Regex.IsMatch(code, @"\b(if|iif|select|switch|choose|while|for|\w*var|shared|global|dim)\b", Ci)
            && (Regex.IsMatch(code, @"^\s*(formula\s*=\s*)?(CurrentDate|CurrentDateTime|PrintDate|Today)\s*$", Ci)
                || Regex.IsMatch(text, @"^\s*(formula\s*=\s*)?(""[^""]*[^""\s][^""]*""|'[^']*[^'\s][^']*')\s*(\+|&|$)", Ci));
    }

    // The constant a formula sets variable v to, when that is all it does: any statement
    // other than an evaluation time, a declaration, a bare name or its own result is an
    // assignment of a constant. Null otherwise, or when it does not assign v.
    private static string? ResetConstant(FormulaField f, string v)
    {
        string text = f.FormulaText;
        if (f.Syntax == FormulaSyntax.Basic || FormulaTranspiler.LooksLikeBasicSyntax(text))
        {
            if (BasicStatements.ToCrystal(text, f.ResultType) is not string asCrystal) return null;
            text = asCrystal;
        }
        if (SplitStatements(Regex.Replace(text, @"//[^\r\n]*", "")) is not { } statements) return null;
        string? value = null;
        foreach (var raw in statements)
        {
            string s = Unwrap(raw);
            if (EvaluationTime.IsMatch(s) || Regex.IsMatch(s, @"^[A-Za-z_]\w*$")) continue;
            var d = Declaration.Match(s);
            if (d.Success)
            {
                if (!d.Groups[5].Success) continue;
                s = d.Groups[4].Value + " := " + d.Groups[5].Value;
            }
            var onlyInNewGroup = Regex.Match(s, @"^if\s+not\s+InRepeatedGroupHeader\s+then\s+(.+)$", Ci | RegexOptions.Singleline);
            if (onlyInNewGroup.Success) s = Unwrap(onlyInNewGroup.Groups[1].Value);
            var assignment = Regex.Match(s, @"^([A-Za-z_]\w*)\s*:=\s*(.+)$", Ci | RegexOptions.Singleline);
            if (!assignment.Success) return null;
            if (assignment.Groups[1].Value == BasicStatements.Result) continue;
            string assigned = Unwrap(assignment.Groups[2].Value);
            if (!Constant.IsMatch(assigned)) return null;
            if (!assignment.Groups[1].Value.Equals(v, StringComparison.OrdinalIgnoreCase)) continue;
            if (value is not null && value != assigned) return null;
            value = assigned;
        }
        return value;
    }

    /// <summary>
    /// Running balances kept in a variable, keyed by the name of the formula that shows them,
    /// each written as the expression it amounts to. A statement opens each account at its
    /// balance forward and runs it down the lines: a formula in the account's group header sets
    /// the variable to the opening figure ("v := {@Opening}"), and one placed in the details
    /// adds each line's amount and shows the total so far ("v := v + {@Amount}; v"). Placed in
    /// an inner group's footer instead, it adds that group's total ("v := v + Sum({@Amount},
    /// {T.Inner})"). Basic syntax writes the same with "v = ..." and "formula = v". Crystal
    /// runs the header's formula as the group starts and the other once where it prints, in
    /// order, so what prints is the opening figure plus the amount summed over the group's
    /// records so far: RunningValue(amount, Sum, group). With no reset the variable starts at
    /// 0 and runs through the report. Written as "" as variables are, the statement's running
    /// balance column printed nothing.
    ///
    /// Only that shape is taken: a numeric variable that is Shared (a formula using one runs
    /// while printing records) or used under WhilePrintingRecords, written by these two
    /// formulas alone in the whole report tree; the reset placed only in one group's headers,
    /// its figure the same on every record of the group (<paramref name="groupConstant"/>, given
    /// the expression and the group's level); the accumulation placed only in details, or only
    /// in the footers of a group inside the reset's, adding that group's Sum; neither used by
    /// another formula or in a text object. <paramref name="writers"/> is
    /// VariableWriters.Collect over the whole report tree.
    ///
    /// A statement can also show the balance at the foot of the account, in a third formula that
    /// adds an amount less itself ("v = v + {@Amount} - {@Amount}", "formula = v"), placed in the
    /// footer of the reset's group or of a group between it and the accumulation. It adds
    /// nothing, so Crystal prints what the variable holds there: the balance after the group's
    /// last line, which is the same running sum read at that footer. And a formula that refers
    /// to the accumulation but is placed nowhere runs nowhere, so it does not count as a use.
    ///
    /// A string is listed the same way: "stringvar x := x + {T.Desc} + chr(10)", placed in the
    /// details, with "x := """ in the group header (often under "if not InRepeatedGroupHeader").
    /// Crystal prints what the variable holds on each record, the group's pieces so far, so the
    /// n-th record of a group prints n lines: the pieces joined over the group's records so far,
    /// Join(RunningValue(piece, Aggregate, group), ""). Written as "", each record printed nothing.
    /// </summary>
    internal static Dictionary<string, string> RunningBalances(ReportDefinition report,
        Dictionary<string, HashSet<FormulaField>> writers, Func<string, string?> transpile,
        Func<string, int, bool> groupConstant, Func<string, int, string?>? runningTotalPiece = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var carried = report.Fields.OfType<FormulaField>().Select(CarriedVariable).OfType<Carried>().ToList();
        if (!carried.Any(c => c.Accumulates)) return result;
        var placements = Placements(report);
        var referenced = ReferencedByAnotherFormula(report, evaluatedOnly: true);

        // Where a formula prints: its placements when all are one kind of section at one
        // level, used by no other formula and in no text object; null otherwise.
        List<Placement>? Sites(Carried c) =>
            !referenced.Contains(Name(c.Field)) && placements.TryGetValue(Name(c.Field), out var at)
            && at.Count > 0 && !at.Any(p => p.Text) && at.Select(p => (p.Type, p.Level)).Distinct().Count() == 1
                ? at : null;

        foreach (var add in carried.Where(c => c.Accumulates && !AddsNothing(c.Value)))
        {
            if (!writers.TryGetValue(add.Variable, out var w) || !w.Contains(add.Field)) continue;
            var resets = carried.Where(c => !c.Accumulates && w.Contains(c.Field)
                && c.Variable.Equals(add.Variable, StringComparison.OrdinalIgnoreCase)).ToList();
            var shows = carried.Where(c => c.Accumulates && AddsNothing(c.Value) && w.Contains(c.Field)
                && c.Variable.Equals(add.Variable, StringComparison.OrdinalIgnoreCase)).ToList();
            if (resets.Count > 1 || w.Count != 1 + resets.Count + shows.Count) continue;
            if (Sites(add) is not { } addAt || addAt[0].Type is not (SectionType.Details or SectionType.GroupFooter)) continue;
            // A string is a list of the records' pieces, and only in the details, record by record.
            if (add.Text && (addAt[0].Type != SectionType.Details || shows.Count > 0 || resets.Any(r => !r.Text))) continue;

            // A reset placed nowhere never runs, and the variable runs on from 0. One in a group
            // header repeated on each page runs again there, part way through the group: in the
            // details that drops the lines before the break from a statement's balance. Added up
            // in an inner group's footers it is a summary's total, and is kept: it prints as
            // Crystal prints it for a group on one page. For a group broken over a page Crystal
            // prints only what was added after the last break, which RDL cannot say, and this
            // prints the whole group's total.
            int? resetLevel = null;
            string? reset = null;
            if (resets.Count == 1 && (placements.ContainsKey(Name(resets[0].Field)) || referenced.Contains(Name(resets[0].Field))))
            {
                if (Sites(resets[0]) is not { } resetAt || resetAt[0].Type != SectionType.GroupHeader) continue;
                resetLevel = resetAt[0].Level;
                if (addAt[0].Type == SectionType.Details
                    && (report.Sections.Any(s => s.Type == SectionType.GroupHeader && s.GroupLevel == resetLevel && s.RepeatGroupHeader)
                        || report.Groups.Any(g => g.Level == resetLevel && g.RepeatGroupHeader)))
                    continue;
                // An empty string is a list's usual start, which the transpiler gives back as no
                // value at all.
                if (resets[0].Text && resets[0].Value is "\"\"" or "''") reset = "\"\"";
                else if (transpile(resets[0].Value) is not string resetExpr || !groupConstant(resetExpr[1..], resetLevel.Value)) continue;
                else reset = resetExpr[1..];
            }

            // In a group's footer the piece added is that group's total, which by the footer is
            // the running sum of what it totals over the group's records.
            string piece = add.Value;
            if (addAt[0].Type == SectionType.GroupFooter)
            {
                int level = addAt[0].Level;
                if (resetLevel >= level || GroupTotalPieces(piece, level + 1, runningTotalPiece) is not string perRecord)
                    continue;
                piece = perRecord;
            }
            if (transpile(piece) is not string pieceExpr || pieceExpr is "=\"\"" or "=0") continue;

            // A formula adding nothing shows the balance in a group footer from the reset's group
            // inward, outside the accumulation's: there the running sum has every line before it.
            int addLevel = addAt[0].Type == SectionType.GroupFooter ? addAt[0].Level : int.MaxValue;
            bool ShowsBalance(List<Placement>? at) => at is [{ Type: SectionType.GroupFooter } first, ..]
                && first.Level >= (resetLevel ?? 0) && first.Level < addLevel;
            if (!shows.All(c => ShowsBalance(Sites(c))))
                continue;

            string scope = resetLevel is int l ? $"\"Group{l + 1}\"" : "Nothing";
            string running = add.Text
                ? $"Join(RunningValue({pieceExpr[1..]}, Aggregate, {scope}), \"\")"
                : $"RunningValue({pieceExpr[1..]}, Sum, {scope})";
            string balance = reset is null or "\"\"" ? "=" + running : $"=({reset}) {(add.Text ? "&" : "+")} {running}";
            result[Name(add.Field)] = balance;
            foreach (var c in shows) result[Name(c.Field)] = balance;
            // A formula that only reads the variable ("formula = v") prints the same balance in
            // those footers: a summary's period total, added up in an inner group's footer and
            // shown in the outer group's, printed nothing where Crystal prints the total. A list
            // is followed in the details alone.
            if (add.Text) continue;
            foreach (var r in report.Fields.OfType<FormulaField>())
                if (!w.Contains(r) && ReadsOnly(r, add.Variable) && ShowsBalance(ReaderSites(report, r, placements)))
                    result[Name(r)] = balance;
        }
        return result;
    }

    // What an accumulation placed in group n's footer adds up over the group's records, as
    // Crystal formula text: each of its terms joined by "+" is the group's Sum of something
    // ("Sum(x, {T.Inner})"), which by the footer is x summed over the group's records, or a
    // running total that sums and starts again with group n, which by the footer has added each
    // of the group's records where its evaluate formula is true. Null for any other term.
    private static string? GroupTotalPieces(string piece, int group, Func<string, int, string?>? runningTotalPiece)
    {
        var terms = new List<string>();
        int depth = 0, start = 0;
        char quote = '\0';
        for (int i = 0; i <= piece.Length; i++)
        {
            char c = i < piece.Length ? piece[i] : '+';
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c is '(' or '{' or '[') depth++;
            else if (c is ')' or '}' or ']') depth--;
            else if (c == '+' && depth == 0) { terms.Add(piece[start..i].Trim()); start = i + 1; }
        }
        var perRecord = new List<string>();
        foreach (var term in terms)
        {
            var sum = Regex.Match(term, @"^Sum\s*\((.+),\s*\{([^{}]+)\}\s*\)$", Ci | RegexOptions.Singleline);
            if (sum.Success && Balanced(sum.Groups[1].Value)
                && FormulaTranspiler.GroupingOnField?.Invoke(sum.Groups[2].Value.Trim()) == $"Group{group}")
                perRecord.Add(terms.Count == 1 ? sum.Groups[1].Value : "(" + sum.Groups[1].Value + ")");
            else if (Regex.Match(term, @"^\{#([^{}]+)\}$") is { Success: true } rt
                     && runningTotalPiece?.Invoke(rt.Groups[1].Value, group) is string each)
                perRecord.Add("(" + each + ")");
            else
                return null;
        }
        return perRecord.Count == 0 ? null : string.Join(" + ", perRecord);
    }

    // Formula f declares v alone and does nothing but print it.
    private static bool ReadsOnly(FormulaField f, string v) =>
        Parse(f, restateBasic: true) is { } parsed && parsed.Declared.Count == 1 && parsed.Declared.ContainsKey(v)
        && UseOf(parsed, v).Kind == Kind.Read && FinalExpression(parsed) is string shown
        && Unwrap(shown).Equals(v, StringComparison.OrdinalIgnoreCase);

    // Where formula f prints, with every formula that refers to it, when all are field objects
    // and nothing else (a section, a selection, a text object) uses it; null otherwise.
    private static List<Placement>? ReaderSites(ReportDefinition report, FormulaField f, Dictionary<string, List<Placement>> placements)
    {
        var sites = new List<Placement>();
        var formulas = report.Fields.OfType<FormulaField>().ToList();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>([Name(f)]);
        while (queue.TryDequeue(out var name))
        {
            if (!visited.Add(name)) continue;
            string reference = "{@" + name + "}";
            bool Uses(string? text) => text?.Contains(reference, StringComparison.OrdinalIgnoreCase) == true;
            if (Uses(report.RecordSelectionFormula) || Uses(report.GroupSelectionFormula)
                || report.Sections.Any(s => Uses(s.SuppressFormula) || Uses(s.BackColorFormula)
                    || Uses(s.NewPageBeforeFormula) || Uses(s.NewPageAfterFormula)
                    || s.Objects.Any(o => Uses(o.SuppressFormula))))
                return null;
            if (placements.TryGetValue(name, out var at))
            {
                if (at.Any(p => p.Text)) return null;
                sites.AddRange(at);
            }
            foreach (var g in formulas.Where(g => Uses(g.FormulaText))) queue.Enqueue(Name(g));
        }
        return sites.Count > 0 && sites.Select(p => (p.Type, p.Level)).Distinct().Count() == 1 ? sites : null;
    }

    // "x - x", the same field or bracketed expression taken from itself: an amount that adds
    // nothing.
    private static bool AddsNothing(string piece)
    {
        for (int i = piece.IndexOf('-'); i > 0; i = piece.IndexOf('-', i + 1))
        {
            string left = piece[..i].Trim(), right = piece[(i + 1)..].Trim();
            if (left.Equals(right, StringComparison.OrdinalIgnoreCase)
                && (Regex.IsMatch(left, @"^\{[^{}]+\}$") || left.StartsWith('(') && ClosingBracket(left) == left.Length - 1))
                return true;
        }
        return false;
    }

    // A formula that sets a carried numeric or string variable and shows it: "v := value" (a
    // reset, optionally under "if not InRepeatedGroupHeader") or "v := v + value" (an
    // accumulation), optionally followed by "v", in either syntax.
    private sealed record Carried(FormulaField Field, string Variable, string Value, bool Accumulates, bool Text = false);

    private static Carried? CarriedVariable(FormulaField f)
    {
        string text = Regex.Replace(f.FormulaText, @"//[^\r\n]*", "");
        bool whilePrinting = Regex.IsMatch(text, @"\bWhilePrintingRecords\b", Ci);
        if (f.Syntax == FormulaSyntax.Basic || FormulaTranspiler.LooksLikeBasicSyntax(f.FormulaText))
        {
            // Basic's evaluation time is a statement of its own, which the restatement does not take.
            string? asCrystal = BasicStatements.ToCrystal(
                Regex.Replace(f.FormulaText, @"(?im)^\s*WhilePrintingRecords\s*$", ""), f.ResultType);
            if (asCrystal is null) return null;
            text = asCrystal;
        }
        if (SplitStatements(text) is not { } statements) return null;
        string? v = null;
        bool shared = false, isText = false;
        var rest = new List<string>();
        foreach (var s in statements)
        {
            if (EvaluationTime.IsMatch(s)) continue;
            var d = Declaration.Match(s);
            if (d.Success)
            {
                string name = d.Groups[4].Value;
                if (name == BasicStatements.Result) continue;
                string type = d.Groups[2].Value;
                if (v is not null || d.Groups[3].Length > 0 || d.Groups[1].Value.Equals("Local", StringComparison.OrdinalIgnoreCase)
                    || !(type.Equals("Number", StringComparison.OrdinalIgnoreCase) || type.Equals("Currency", StringComparison.OrdinalIgnoreCase)
                        || type.Equals("String", StringComparison.OrdinalIgnoreCase)))
                    return null;
                v = name;
                isText = type.Equals("String", StringComparison.OrdinalIgnoreCase);
                shared = d.Groups[1].Value.Equals("Shared", StringComparison.OrdinalIgnoreCase);
                if (d.Groups[5].Success) rest.Add(name + " := " + d.Groups[5].Value);
                continue;
            }
            rest.Add(Unwrap(s));
        }
        if (v is null || !(shared || whilePrinting)) return null;
        string V = Regex.Escape(v);
        string result = Regex.Escape(BasicStatements.Result);
        // The Basic restatement shows the variable through its result: "r := (v); r".
        if (rest.Count == 3 && Regex.IsMatch(rest[1], $@"^{result}\s*:=\s*\(\s*{V}\s*\)$", Ci) && rest[2] == BasicStatements.Result)
            rest.RemoveRange(1, 2);
        else if (rest.Count == 2 && rest[1].Equals(v, StringComparison.OrdinalIgnoreCase))
            rest.RemoveAt(1);
        if (rest.Count != 1) return null;
        // A reset in a group header that is not repeated on each page always runs. In a repeated
        // one it runs only where the group starts, which is the total RunningBalances gives for
        // an accumulation in a footer; it takes none for one in the details.
        var onlyInNewGroup = Regex.Match(rest[0], @"^if\s+not\s+InRepeatedGroupHeader\s+then\s+(.+)$", Ci | RegexOptions.Singleline);
        var assignment = Regex.Match(onlyInNewGroup.Success ? Unwrap(onlyInNewGroup.Groups[1].Value) : rest[0],
            $@"^{V}\s*:=\s*(.+)$", Ci | RegexOptions.Singleline);
        if (!assignment.Success) return null;
        string value = Unwrap(assignment.Groups[1].Value);
        var accumulation = Regex.Match(value, $@"^{V}\s*\+\s*(.+)$", Ci | RegexOptions.Singleline);
        if (onlyInNewGroup.Success && accumulation.Success) return null;
        string piece = accumulation.Success ? accumulation.Groups[1].Value.Trim() : value;
        if (piece.Contains(":=") || Regex.IsMatch(StripStrings(piece), $@"(?<![\w.{{@]){V}\b", Ci) || !Balanced(piece))
            return null;
        return new Carried(f, v, piece, accumulation.Success, isText);
    }

    // The kinds of section where formula name is evaluated: where it is placed, where each
    // formula that refers to it is, and sections whose own formulas refer to it; null when a
    // selection formula or a text object uses it, where once per record is not certain.
    private static List<SectionType>? EvaluatedIn(string name, ReportDefinition report, List<FormulaField> formulas,
        Dictionary<string, List<Placement>> placements, HashSet<string> visited)
    {
        if (!visited.Add(name)) return [];
        var sites = new List<SectionType>();
        if (placements.TryGetValue(name, out var at))
        {
            if (at.Any(p => p.Text)) return null;
            sites.AddRange(at.Select(p => p.Type));
        }
        string reference = "{@" + name + "}";
        bool Uses(string? text) => text?.Contains(reference, StringComparison.OrdinalIgnoreCase) == true;
        if (Uses(report.RecordSelectionFormula) || Uses(report.GroupSelectionFormula)) return null;
        foreach (var s in report.Sections)
            if (Uses(s.SuppressFormula) || Uses(s.BackColorFormula) || Uses(s.NewPageBeforeFormula) || Uses(s.NewPageAfterFormula))
                sites.Add(s.Type);
        foreach (var g in formulas.Where(g => Uses(g.FormulaText)))
        {
            if (EvaluatedIn(Name(g), report, formulas, placements, visited) is not List<SectionType> more) return null;
            sites.AddRange(more);
        }
        return sites;
    }

    private const string PlaceholderPrefix = "CrystalVariable_";
    private static string Placeholder(string variable) => PlaceholderPrefix + variable;

    /// <summary>An expression with each variable placeholder taken out, for checking the
    /// fields it refers to.</summary>
    internal static string WithoutPlaceholders(string expr) =>
        Regex.Replace(expr, @"Fields!" + PlaceholderPrefix + @"\w+\.Value", "\"\"", Ci);

    // The aggregate a footer at this place sees for variable v, or null when its writers do
    // not have the shape this handles. perRecord is what each record of the footer's group adds
    // to it, where it is a number that starts from the group's reset.
    private static string? Aggregate(string v, bool numeric, List<Formula> formulas, Formula display,
        Dictionary<string, List<Placement>> placements, HashSet<string> referencedByFormula,
        bool reportFooter, int level, Func<string, string?> transpile, Dictionary<string, GroupTotal> totals,
        out List<string>? perRecord, bool printedAlone = false, bool fromZero = false)
    {
        perRecord = null;
        var pieces = new List<string>();
        bool addsGroups = false, reset = false;
        string? lineList = null;
        foreach (var f in formulas)
        {
            if (f == display || !f.Declared.ContainsKey(v)) continue;
            if (f.Clears) return null;
            var use = UseOf(f, v);
            if (use.Kind == Kind.Read) continue;
            if (use.Kind == Kind.Unsupported) return null;
            var at = placements.TryGetValue(f.Name, out var p) ? p : [];
            if (at.Count == 0) continue;   // placed nowhere: Crystal never evaluates it
            if (referencedByFormula.Contains(f.Name) || at.Any(x => x.Text)) return null;
            if (f.Declared[v] != numeric) return null;
            if (use.Kind == Kind.Reset)
            {
                bool inItsHeader = reportFooter
                    ? at.All(x => x.Type == SectionType.ReportHeader)
                    : at.All(x => x.Type == SectionType.GroupHeader && x.Level == level);
                if (!inItsHeader) return null;
                reset = true;
                continue;
            }
            // A formula in the footer of a group inside this one runs once for each of those
            // groups. Adding the totals that footer shows, it adds what each of their records does.
            if (numeric && use.Condition is null && at.Count == 1 && at[0].Type == SectionType.GroupFooter
                && (reportFooter || at[0].Level > level))
            {
                var read = FormulasRead(use.Piece!);
                if (WithPlaceholders(use.Piece!, read, transpile) is not string sum
                    || AddedUp(sum, read, at[0].Level, totals) is not { } of)
                    return null;
                pieces.AddRange(of);
                addsGroups = true;
                continue;
            }
            // An accumulation runs once per record only where it is placed once, in details.
            if (at.Count != 1 || at[0].Type != SectionType.Details) return null;
            string pieceText = use.Condition is null
                ? use.Piece!
                : $"if {use.Condition} then ({use.Piece}) else {(numeric ? "0" : "\"\"")}";
            if (transpile(pieceText) is not string piece || piece == "=\"\"" || piece == "=0") return null;
            pieces.Add(piece[1..]);
            // Each record's line ended by a line break ("x := x + {T.Name} + chr(10)"). Crystal
            // prints a string's last line break as no line at all, where this engine starts an
            // empty line after it, and the footer grew a line taller than Crystal's. Printed as
            // it is shown, it is the lines joined by line breaks.
            var ended = Regex.Match(use.Piece!, @"^(.+?)\s*\+\s*chr\s*\(\s*10\s*\)$", Ci | RegexOptions.Singleline);
            if (printedAlone && !numeric && use.Condition is null && ended.Success && Balanced(ended.Groups[1].Value)
                && !Regex.IsMatch(StripStrings(ended.Groups[1].Value), @"[=<>&]|\b(if|then|else|and|or|not)\b", Ci)
                && transpile(ended.Groups[1].Value) is string line)
                lineList = $"Join(Aggregate({line[1..]}), Chr(10))";
        }
        // A group footer's value starts from its group header's reset. Without one it carries
        // over from the groups before: a number that starts at 0 is then the running sum of
        // what the records so far added, which RunningValue over the whole report gives where
        // the footer reads its group's last record.
        if (pieces.Count == 0 || addsGroups && !reset && !fromZero) return null;
        if (!reportFooter && !reset)
            return numeric && fromZero ? string.Join(" + ", pieces.Select(p => $"RunningValue({p}, Sum, Nothing)")) : null;
        if (numeric)
        {
            perRecord = pieces;
            return string.Join(" + ", pieces.Select(p => $"Sum({p})"));
        }
        // Several string accumulations interleave record by record in an order that depends
        // on where each sits; only a single one is certain.
        return pieces.Count == 1 ? lineList ?? $"Join(Aggregate({pieces[0]}), \"\")" : null;
    }

    /// <summary>
    /// Stands around the line of a list with a line for each group, shown in the report footer:
    /// what a table row for each of the groups prints (RdlConverter.WriteGroupLines).
    /// </summary>
    public const string GroupLinesMarker = "CrystalGroupLines";

    // Such a list: a formula in the outermost group's footer adds the group's total and a line
    // feed to a string ("all = all + ToText({@Total}) + Chr(10)"). Its line, in the group's scope.
    // Null for a formula that writes the string in any other way, or whose line holds anything
    // but the footer's totals.
    private static string? GroupLines(string v, List<Formula> formulas, Formula display,
        Dictionary<string, List<Placement>> placements, HashSet<string> referencedByFormula,
        Func<string, string?> valueOf, Dictionary<string, GroupTotal> totals)
    {
        string V = Regex.Escape(v);
        var writers = formulas.Where(f => f != display && f.Declared.ContainsKey(v) && placements.ContainsKey(f.Name)
            && (f.Clears || UseOf(f, v).Kind != Kind.Read)).ToList();
        if (writers is not [{ Clears: false } add] || referencedByFormula.Contains(add.Name)
            || placements[add.Name] is not [{ Type: SectionType.GroupFooter, Text: false, Level: 0 }]
            || add.Statements.Where(s => Regex.IsMatch(s, $@"(?<![\w.{{@]){V}\s*:=", Ci)).ToList() is not [var adds]
            || !Regex.IsMatch(Regex.Replace(adds, @"[()\s]", ""), $@"^{V}:={V}\+", Ci)
            || !Unwrap(add.Statements[^1]).Equals(v, StringComparison.OrdinalIgnoreCase)
            || valueOf(add.Name) is not string value || !Regex.IsMatch(value, @"\+ Chr\(10\)\)*$"))
            return null;
        var read = FormulasRead(add.Field.FormulaText).Where(n => totals.TryGetValue(n, out var t) && t.Level == 0).ToList();
        for (int i = 0; i < read.Count; i++)
            value = value.Replace($"Fields!{FormulaTranspiler.MarkedFieldName('@', read[i])}.Value", $"{{{i}}}", StringComparison.OrdinalIgnoreCase);
        if (read.Count == 0 || value.Contains("Fields!", StringComparison.OrdinalIgnoreCase)) return null;
        for (int i = 0; i < read.Count; i++)
            value = value.Replace($"{{{i}}}", "(" + string.Join(" + ", totals[read[i]].Pieces.Select(p => $"Sum({p})")) + ")");
        return $"={GroupLinesMarker}({value[1..]})";
    }

    private static Formula? Parse(FormulaField f, bool restateBasic = false)
    {
        string text = f.FormulaText;
        if (f.Syntax == FormulaSyntax.Basic || FormulaTranspiler.LooksLikeBasicSyntax(text))
        {
            if (!restateBasic || BasicAsStatements(f) is not string restated) return null;
            text = restated;
        }
        string body = Regex.Replace(text, @"//[^\r\n]*", "");
        var statements = SplitStatements(body);
        if (statements is null) return null;
        statements.RemoveAll(s => EvaluationTime.IsMatch(s));
        statements = HoistInlineDeclarations(statements);
        var declared = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool anyLocal = false;
        foreach (var s in statements)
        {
            var d = Declaration.Match(s);
            if (!d.Success) continue;
            string type = d.Groups[2].Value;
            // A Local variable starts afresh at every evaluation: nothing carries over.
            if (d.Groups[1].Value.Equals("Local", StringComparison.OrdinalIgnoreCase)) { anyLocal = true; continue; }
            if (d.Groups[3].Success && d.Groups[3].Length > 0) return null;   // arrays
            if (type.Equals("Number", StringComparison.OrdinalIgnoreCase) || type.Equals("Currency", StringComparison.OrdinalIgnoreCase))
                declared[d.Groups[4].Value] = true;
            else if (type.Equals("String", StringComparison.OrdinalIgnoreCase))
                declared[d.Groups[4].Value] = false;
            else
                return null;
        }
        // Local and carried variables together is a formula this does not follow.
        if (anyLocal && declared.Count > 0) return null;
        return new Formula(f, Name(f), statements, declared);
    }

    // A Basic-syntax formula restated as Crystal statements, so that the same three formulas
    // written in Basic ("Shared Total As Number", "Total = 0" in the group header, "If c Then
    // Total = Total + {T.Amount} End If" in the details, "formula = Total" in the footer) are
    // followed as the Crystal ones are. The restatement assigns a result variable and reads it
    // last; a result set by the last statement is that statement's value. A Shared variable runs
    // while printing records, as a Crystal one under WhilePrintingRecords does; a Global or Dim
    // one, or a result set anywhere but last, is not followed. Null when it is not that.
    private static string? BasicAsStatements(FormulaField f)
    {
        bool whilePrinting = Regex.IsMatch(f.FormulaText, @"(?im)^\s*WhilePrintingRecords\s*$");
        string? text = BasicStatements.ToCrystal(
            Regex.Replace(f.FormulaText, @"(?im)^\s*WhilePrintingRecords\s*$", ""), f.ResultType);
        if (text is null) return null;
        string r = Regex.Escape(BasicStatements.Result);
        text = Regex.Replace(text, $@"^Local \w+Var {r};\n", "");
        if (Regex.Matches(text, $@"\b{r}\b").Count != 2) return null;
        var last = Regex.Match(text, $@"^(.*)\b{r} := \((.*)\);\n{r}$", RegexOptions.Singleline);
        if (!last.Success || !Balanced(last.Groups[2].Value)) return null;
        if (!whilePrinting && Regex.IsMatch(text, @"^Global\s", RegexOptions.Multiline)) return null;
        return last.Groups[1].Value + last.Groups[2].Value;
    }

    // A Basic-syntax formula that shows a Shared variable and then sets it back to a constant
    // ("formula = Total", "Total = 0"), as the formula that shows it; null when it is not that.
    private static Formula? ParseShownThenCleared(FormulaField f)
    {
        if (f.Syntax != FormulaSyntax.Basic && !FormulaTranspiler.LooksLikeBasicSyntax(f.FormulaText)
            || BasicStatements.ToCrystal(f.FormulaText, f.ResultType) is not string text)
            return null;
        string r = Regex.Escape(BasicStatements.Result);
        var m = Regex.Match(text, $@"^Local \w+Var {r};\n(Shared \w+Var (\w+);\n){r} := \((\w+)\);\n(\w+) := \((.*)\);\n{r}$", Ci);
        if (!m.Success || !Constant.IsMatch(m.Groups[5].Value)
            || !new[] { 3, 4 }.All(g => m.Groups[g].Value.Equals(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase)))
            return null;
        return Parse(new FormulaField { Name = f.Name, FormulaText = m.Groups[1].Value + m.Groups[2].Value }) is { } shows
            ? shows with { Field = f, Clears = true } : null;
    }

    // A variable may be declared where it is assigned, inside a branch: "if {T.Kind} <> 'X' then
    // StringVar list := list + {T.Name}". It is the same variable as one declared on a line of
    // its own, so the declaration is taken out to a statement before and the branch left
    // assigning by name. A Local or an array is left where it is, and the formula is then one
    // this does not follow.
    private static readonly Regex InlineDeclaration = new(
        @"(?<![\w.{@])(?:(Global|Shared)\s+)?(Number|Currency|String)Var\s+([A-Za-z_]\w*)\s*:=", Ci);

    private static List<string> HoistInlineDeclarations(List<string> statements)
    {
        var result = new List<string>();
        foreach (var s in statements)
        {
            if (Declaration.IsMatch(s) || !InlineDeclaration.IsMatch(StripStrings(s)))
            {
                result.Add(s);
                continue;
            }
            var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string body = InlineDeclaration.Replace(s, m =>
            {
                if (declared.Add(m.Groups[3].Value))
                    result.Add($"{m.Groups[1].Value} {m.Groups[2].Value}Var {m.Groups[3].Value}".Trim());
                return m.Groups[3].Value + " :=";
            });
            result.Add(body);
        }
        return result;
    }

    // Crystal syntax: "Global NumberVar total", "Shared StringVar list", "stringvar x".
    private static IEnumerable<string> DeclaredInCrystal(string text, bool sharedOnly)
    {
        string body = Regex.Replace(text, @"//[^\r\n]*", "");
        foreach (Match m in Regex.Matches(body, @"(?:\b(Local|Global|Shared)\s+)?\b(?:Number|Currency|String|Boolean|Date|DateTime|Time)Var(?:\s+Array)?\s+([A-Za-z_]\w*)", Ci))
            if (sharedOnly ? m.Groups[1].Value.Equals("Shared", StringComparison.OrdinalIgnoreCase)
                           : !m.Groups[1].Value.Equals("Local", StringComparison.OrdinalIgnoreCase))
                yield return m.Groups[2].Value;
    }

    // Basic syntax: "Shared total As Number", "Global x As String", "Dim x As String".
    private static IEnumerable<string> DeclaredInBasic(string text, bool sharedOnly)
    {
        foreach (Match m in Regex.Matches(text, @"\b(Shared|Global|Dim)\s+([A-Za-z_]\w*)\s*(?:\(\s*\))?\s+As\b", Ci))
            if (!sharedOnly || m.Groups[1].Value.Equals("Shared", StringComparison.OrdinalIgnoreCase))
                yield return m.Groups[2].Value;
    }

    // Whether a report runs once in a run of root: it is root, or a subreport placed only in
    // root's report header or footer. One placed in a group or the details runs once for each,
    // and a Shared variable carries from one run into the next.
    private static bool RunsOnce(ReportDefinition report, ReportDefinition root)
    {
        if (ReferenceEquals(report, root)) return true;
        var placed = root.Sections.SelectMany(s => s.Objects.OfType<SubreportObject>()
            .Where(o => ReferenceEquals(o.Report, report)).Select(_ => s.Type)).ToList();
        return placed.Count > 0 && placed.All(t => t is SectionType.ReportHeader or SectionType.ReportFooter);
    }

    private static IEnumerable<ReportDefinition> Subreports(ReportDefinition report)
    {
        foreach (var s in report.Sections)
            foreach (var sub in s.Objects.OfType<SubreportObject>())
                if (sub.Report is not null)
                {
                    yield return sub.Report;
                    foreach (var nested in Subreports(sub.Report)) yield return nested;
                }
    }

    private static string Name(FormulaField f) => f.Name.TrimStart('@');

    // What formula f does with variable v.
    private static Use UseOf(Formula f, string v)
    {
        string V = Regex.Escape(v);
        var rest = new List<string>();
        foreach (var s in f.Statements)
        {
            var d = Declaration.Match(s);
            if (d.Success)
            {
                // A declaration with an initializer is an assignment to that variable.
                if (d.Groups[5].Success)
                    rest.Add(d.Groups[4].Value + " := " + d.Groups[5].Value);
                continue;
            }
            rest.Add(s);
        }
        if (rest.Count == 0) return new Use(Kind.Read);

        var writes = rest.Where(s => Regex.IsMatch(s, $@"(?<![\w.{{@]){V}\s*:=", Ci)).ToList();
        if (writes.Count == 0)
        {
            // Read only: the formula's value is its last statement, the others must be inert.
            return rest.Count == 1 ? new Use(Kind.Read) : new Use(Kind.Unsupported);
        }
        // "v := v + piece; v" shows what it has added so far, as a Basic formula ending
        // "formula = v" does; what it writes is the same.
        if (rest.Count == 2 && writes.Count == 1 && rest[0] == writes[0]
            && Unwrap(rest[1]).Equals(v, StringComparison.OrdinalIgnoreCase))
            rest.RemoveAt(1);
        if (rest.Count != 1 || writes.Count != 1) return new Use(Kind.Unsupported);

        // "if condition then body", or the body alone; the body may be wrapped in brackets.
        string statement = Unwrap(writes[0]);
        string? condition = null;
        var conditional = Regex.Match(statement, @"^if\s+(.+?)\s+then\s+(.+)$", Ci | RegexOptions.Singleline);
        if (conditional.Success)
        {
            condition = conditional.Groups[1].Value.Trim();
            statement = Unwrap(conditional.Groups[2].Value);
            if (Regex.IsMatch(statement, @"\belse\b", Ci))
            {
                // "if a then v := v + p else if b then v := v + q": each record adds the piece
                // of the branch it takes, and nothing where it takes none.
                return BranchedPiece(writes[0], v, f) is string branched
                    ? new Use(Kind.Accumulate, branched)
                    : new Use(Kind.Unsupported);
            }
        }
        var assignment = Regex.Match(statement, $@"^{V}\s*:=\s*(.+)$", Ci | RegexOptions.Singleline);
        if (!assignment.Success) return new Use(Kind.Unsupported);
        string value = Unwrap(assignment.Groups[1].Value);

        bool onlyInNewGroup = condition is not null && Regex.IsMatch(condition, @"^not\s+InRepeatedGroupHeader$", Ci);
        if (Constant.IsMatch(value) && (condition is null || onlyInNewGroup))
            return new Use(Kind.Reset);

        var accumulation = Regex.Match(value, $@"^{V}\s*\+\s*(.+)$", Ci | RegexOptions.Singleline);
        if (!accumulation.Success) return new Use(Kind.Unsupported);
        string piece = accumulation.Groups[1].Value.Trim();
        // The piece and condition must be plain expressions: no variable of any kind.
        if (MentionsVariable(piece, f) || (condition is not null && MentionsVariable(condition, f)))
            return new Use(Kind.Unsupported);
        if (!Balanced(piece) || (condition is not null && !Balanced(condition)))
            return new Use(Kind.Unsupported);
        return new Use(Kind.Accumulate, piece, condition);
    }

    // The piece an "if ... then v := v + p else ..." statement adds for a record, as one
    // expression: "if a then (p) else if b then (q) else" an empty string, or 0 for a number.
    // Null unless every branch adds to the variable and nothing else, with pieces and
    // conditions that read no variable.
    private static string? BranchedPiece(string statement, string v, Formula f)
    {
        statement = Unwrap(statement);
        string V = Regex.Escape(v);
        var assigned = Regex.Match(statement, $@"^{V}\s*:=\s*(.+)$", Ci | RegexOptions.Singleline);
        var add = Regex.Match(assigned.Success ? Unwrap(assigned.Groups[1].Value) : "", $@"^{V}\s*\+\s*(.+)$", Ci | RegexOptions.Singleline);
        if (add.Success)
        {
            string piece = add.Groups[1].Value.Trim();
            return !MentionsVariable(piece, f) && Balanced(piece) && TopLevelElse(piece) < 0 ? $"({piece})" : null;
        }
        var conditional = Regex.Match(statement, @"^if\s+(.+?)\s+then\s+(.+)$", Ci | RegexOptions.Singleline);
        if (!conditional.Success) return null;
        string condition = conditional.Groups[1].Value.Trim();
        if (MentionsVariable(condition, f) || !Balanced(condition)) return null;
        string body = conditional.Groups[2].Value;
        int at = TopLevelElse(body);
        string none = f.Declared.TryGetValue(v, out bool numeric) && numeric ? "0" : "\"\"";
        if (BranchedPiece(at < 0 ? body : body[..at], v, f) is not string taken) return null;
        if (at < 0) return $"if {condition} then {taken} else {none}";
        return BranchedPiece(body[(at + 4)..], v, f) is string otherwise
            ? $"if {condition} then {taken} else {otherwise}"
            : null;
    }

    // Where the first "else" outside brackets and string literals starts; -1 when there is none.
    private static int TopLevelElse(string s)
    {
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c is '(' or '{') depth++;
            else if (c is ')' or '}') depth--;
            else if (depth == 0 && i + 4 <= s.Length
                     && s.AsSpan(i, 4).Equals("else", StringComparison.OrdinalIgnoreCase)
                     && (i == 0 || !(char.IsLetterOrDigit(s[i - 1]) || s[i - 1] == '_'))
                     && (i + 4 == s.Length || !(char.IsLetterOrDigit(s[i + 4]) || s[i + 4] == '_')))
                return i;
        }
        return -1;
    }

    private static string? FinalExpression(Formula f)
    {
        var rest = f.Statements.Where(s => !Declaration.IsMatch(s)).ToList();
        return rest.Count == 1 ? rest[0] : null;
    }

    private static bool MentionsVariable(string text, Formula f) =>
        f.Declared.Keys.Any(v => Regex.IsMatch(StripStrings(text), $@"(?<![\w.{{@]){Regex.Escape(v)}\b", Ci))
        || Regex.IsMatch(text, @"\b(Number|Currency|String|Boolean|Date|DateTime|Time)Var\b|:=", Ci);

    private static string ReplaceVariable(string text, string v, string with)
    {
        // Outside string literals and braces only.
        return Regex.Replace(text, @"""[^""]*""|'[^']*'|\{[^}]*\}|(?<![\w.])" + Regex.Escape(v) + @"\b",
            m => m.Value.StartsWith('"') || m.Value.StartsWith('\'') || m.Value.StartsWith('{') ? m.Value : with, Ci);
    }

    private static string StripStrings(string text) => Regex.Replace(text, @"""[^""]*""|'[^']*'|\{[^}]*\}", "\"\"");

    // "( x := x + 1; )" and "x := x + 1;" alike: trailing semicolons, and brackets
    // around the whole statement.
    private static string Unwrap(string s)
    {
        while (true)
        {
            s = s.Trim();
            while (s.EndsWith(';')) s = s[..^1].TrimEnd();
            if (s.Length < 2 || s[0] != '(' || ClosingBracket(s) != s.Length - 1) return s;
            s = s[1..^1];
        }
    }

    // Where the bracket opening s closes, outside string literals; -1 when it does not.
    private static int ClosingBracket(string s)
    {
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return i;
        }
        return -1;
    }

    private static bool Balanced(string s)
    {
        int depth = 0;
        foreach (char c in StripStrings(s))
        {
            if (c == '(') depth++;
            else if (c == ')' && --depth < 0) return false;
        }
        return depth == 0;
    }

    // Top-level statements, split on ";" outside brackets and string literals; null when
    // the brackets do not balance.
    private static List<string>? SplitStatements(string body)
    {
        var list = new List<string>();
        int depth = 0, start = 0;
        char quote = '\0';
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') { if (--depth < 0) return null; }
            else if (c == ';' && depth == 0) { list.Add(body[start..i].Trim()); start = i + 1; }
        }
        if (depth != 0 || quote != '\0') return null;
        list.Add(body[start..].Trim());
        return list.Where(s => s.Length > 0).ToList();
    }

    private sealed record Placement(SectionType Type, int Level, bool Text);

    // Where each formula is placed: as a field object, or inside a text object's text.
    private static Dictionary<string, List<Placement>> Placements(ReportDefinition report)
    {
        var map = new Dictionary<string, List<Placement>>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, Placement p)
        {
            if (!map.TryGetValue(name, out var list)) map[name] = list = [];
            list.Add(p);
        }
        foreach (var s in report.Sections)
        foreach (var o in s.Objects)
        {
            if (o is FieldObject fo && fo.FieldName.TrimStart('{').StartsWith('@'))
                Add(fo.FieldName.Trim('{', '}').TrimStart('@'), new Placement(s.Type, s.GroupLevel, false));
            else if (o is TextObject t)
                foreach (Match m in Regex.Matches(t.Text ?? "", @"\{@([^}]+)\}"))
                    Add(m.Groups[1].Value, new Placement(s.Type, s.GroupLevel, true));
        }
        return map;
    }

    /// <summary>
    /// A section's suppress formula with each of the report's end-of-report flags read as
    /// False. A listing hides its column headings on the pages of the subreports that close
    /// it: a formula placed in the report footer sets a Boolean variable ("WhilePrintingRecords;
    /// Global BooleanVar done := True"), and the heading section, its Suppress box ticked, is
    /// suppressed by "Global BooleanVar done; if done = True then True". Until the report
    /// footer prints, the variable holds the False it starts with, so the headings print on
    /// every page of the listing; unread, the formula left the section to its box, and the
    /// listing printed no headings at all. The pages after the report footer starts are not
    /// told apart: the section prints there too.
    ///
    /// Only that shape is taken: a Global variable (one declared with no scope is Global)
    /// that the formula declares as BooleanVar and does not write, and that nothing writes or
    /// every writer of which is a formula of this report that does nothing but set it to True,
    /// placed in report footers only and used by no other formula. Returns the text unchanged
    /// where there is none.
    /// </summary>
    internal static string WithEndOfReportFlagsUnset(string suppressFormula, ReportDefinition report)
    {
        string text = Regex.Replace(suppressFormula, @"//[^\r\n]*", "");
        var declared = Regex.Matches(text, @"(?<!\w)(?:Global\s+)?BooleanVar\s+([A-Za-z_]\w*)\s*(?:;|$)", Ci)
            .Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (declared.Count == 0 || Regex.IsMatch(text, @"(?<!\w)(Shared|Local)\s+BooleanVar", Ci))
            return suppressFormula;

        var writers = VariableWriters.Collect(report);
        var placements = Placements(report);
        var referenced = ReferencedByAnotherFormula(report);
        var own = report.Fields.OfType<FormulaField>().ToHashSet();
        foreach (var v in declared)
        {
            if (Regex.IsMatch(text, $@"(?<![\w.{{@]){Regex.Escape(v)}\s*:=", Ci))
                continue;
            if (!writers.TryGetValue(v, out var set))
                set = [];
            var sets = new Regex($@"^\s*(?:WhilePrintingRecords\s*;)?\s*(?:Global\s+)?BooleanVar\s+{Regex.Escape(v)}\s*:=\s*True\s*;?\s*$", Ci);
            bool atTheEnd = set.All(f =>
            {
                string name = f.Name.TrimStart('@');
                return own.Contains(f) && sets.IsMatch(Regex.Replace(f.FormulaText, @"//[^\r\n]*", ""))
                    && !referenced.Contains(name)
                    && placements.TryGetValue(name, out var places) && places.Count > 0
                    && places.All(pl => pl.Type == SectionType.ReportFooter);
            });
            if (!atTheEnd)
                continue;
            // A declaration that ends the formula is its value, the variable's.
            text = Regex.Replace(text, $@"(?<!\w)(?:Global\s+)?BooleanVar\s+{Regex.Escape(v)}\s*;?\s*$", "False", Ci);
            text = Regex.Replace(text, $@"(?<!\w)(?:Global\s+)?BooleanVar\s+{Regex.Escape(v)}\s*;", "", Ci);
            text = Regex.Replace(text, $@"(?<![\w.{{@?#]){Regex.Escape(v)}(?!\w)", "False", Ci);
        }
        return text;
    }

    // The formulas that may run: those placed, and those any formula, section, object, group,
    // running total, subreport link or selection names. A chart or cross-tab names its fields
    // in ways not read here, so with one in the report every formula counts as used.
    private static HashSet<string> UsedSomewhere(ReportDefinition report)
    {
        var formulas = report.Fields.OfType<FormulaField>().ToList();
        if (FormulaTextsOutsideFormulas(report) is not { } elsewhere)
            return formulas.Select(Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var placed = Placements(report);
        // A mention of "@Name" anywhere counts, even inside a longer name: wrongly taking a
        // formula as used only leaves the variable as it was.
        bool Mentions(string? text, string name) => text?.Contains("@" + name, StringComparison.OrdinalIgnoreCase) == true;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in formulas)
            if (placed.ContainsKey(Name(f)) || elsewhere.Any(t => Mentions(t, Name(f)))
                || formulas.Any(g => g != f && Mentions(g.FormulaText, Name(f))))
                used.Add(Name(f));
        return used;
    }

    // Formulas another formula or a section's formula refers to, which would run there too.
    // A reference in a comment runs nothing: such formulas often open with a note naming
    // their partner ("//{@reset_x} goes in the group header"), and taking that for a use
    // left a footer's list printing nothing. With <paramref name="evaluatedOnly"/>, only
    // references from formulas Crystal evaluates count: one placed nowhere and used by
    // nothing that runs is never evaluated, so what it refers to does not run there.
    private static HashSet<string> ReferencedByAnotherFormula(ReportDefinition report, bool evaluatedOnly = false)
    {
        static IEnumerable<string> Refs(string? t) =>
            Regex.Matches(Regex.Replace(t ?? "", @"//[^\r\n]*", ""), @"\{@([^}]+)\}").Select(m => m.Groups[1].Value);
        var formulas = report.Fields.OfType<FormulaField>().ToList();
        var others = report.Sections.Select(s => s.SuppressFormula ?? "")
            .Append(report.RecordSelectionFormula ?? "")
            .Append(report.GroupSelectionFormula ?? "");
        if (!evaluatedOnly)
            return formulas.Select(f => f.FormulaText).Concat(others).SelectMany(Refs)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // What runs: formulas placed, or used by a section, an object, a group, a subreport's
        // link or the selection, and what those refer to in turn.
        var objects = report.Sections.SelectMany(s => s.Objects).ToList();
        var roots = new HashSet<string>(Placements(report).Keys, StringComparer.OrdinalIgnoreCase);
        roots.UnionWith(report.Sections.SelectMany(s => new[] { s.SuppressFormula, s.NewPageBeforeFormula,
                s.NewPageAfterFormula, s.NewPageAfterRecordsFormula, s.BackColorFormula })
            .Concat(objects.SelectMany(o => new[] { o.SuppressFormula, o.Format.DateOrderFormula,
                o.Format.CurrencySymbolFormula, o.Format.CurrencySymbolTypeFormula, o.Format.FontSizeFormula,
                o.Format.FontStyleFormula, o.Format.BorderTopFormula, o.Format.BorderBottomFormula }))
            .Concat(objects.OfType<SubreportObject>().SelectMany(s => s.Links.Keys.Concat(s.Links.Values).Append(s.OnDemandCaptionFormula)))
            .Concat(report.Groups.SelectMany(g => new[] { g.SortOrderFormula, "{" + g.FieldName.Trim('{', '}') + "}" }))
            .Append(report.RecordSelectionFormula).Append(report.GroupSelectionFormula)
            .SelectMany(Refs));
        var evaluated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(roots);
        while (queue.TryDequeue(out var name))
        {
            if (!evaluated.Add(name)) continue;
            foreach (var f in formulas.Where(f => Name(f).Equals(name, StringComparison.OrdinalIgnoreCase)))
                foreach (var r in Refs(f.FormulaText)) queue.Enqueue(r);
        }
        return formulas.Where(f => evaluated.Contains(Name(f))).Select(f => f.FormulaText).Concat(others)
            .SelectMany(Refs).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
