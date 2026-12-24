using System.Text;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;

namespace Majorsilence.Crystal.Converter;

/// <summary>
/// Converts Crystal Reports formula syntax to RDL (VB.NET) expression syntax.
///
/// Uses the Irony-based <see cref="CrystalFormulaParser"/> as the primary engine.
/// Falls back to the legacy regex-based approach when parsing fails, so that
/// common patterns keep working even for formula constructs not yet in the grammar.
/// </summary>
public static class FormulaTranspiler
{
    public static string ToRdlExpression(FormulaField formula) => ToRdlExpression(formula, null);

    /// <param name="soleWriter">
    /// The carried variables only this formula assigns anywhere in the report and its
    /// subreports, when the caller knows the whole report (see CrystalStatements.Inline).
    /// </param>
    /// <param name="numericColumn">
    /// Whether a "Table.Column", "@Formula" or "?Parameter" is a number, when the caller
    /// knows the report's fields (see NumericToText).
    /// </param>
    /// <param name="reads">
    /// When given, receives the fields and formulas the formula reads every time it runs
    /// (see RdlEmitter.CollectReads); left empty for a formula the grammar does not take.
    /// </param>
    /// <param name="dateOnly">
    /// Whether a "Table.Column", "@Formula" or "?Parameter" is a Date with no time of day
    /// (see NumericToText); read only with <paramref name="numericColumn"/>.
    /// </param>
    /// <param name="carriedStart">
    /// What a carried variable holds when the formula starts, where the caller knows it
    /// (see PrintTimeVariables.CarriedStarts).
    /// </param>
    internal static string ToRdlExpression(FormulaField formula, Func<string, bool>? soleWriter,
        Func<string, bool>? numericColumn = null, ICollection<string>? reads = null,
        Func<string, bool>? dateOnly = null, Func<string, string?>? carriedStart = null)
    {
        // The declared syntax is not trustworthy on its own — the .rpt parser reports every
        // formula as Crystal syntax because the dialect flag isn't decoded from the binary —
        // so Basic-syntax bodies are also recognised from their own markers. Without that,
        // "formula = ..." assignments and "End If" reach the engine as raw text.
        string source = numericColumn is null ? formula.FormulaText
            : NumericToText(formula.FormulaText, numericColumn, dateOnly ?? (_ => false));
        bool basic = formula.Syntax == FormulaSyntax.Basic || LooksLikeBasicSyntax(source);
        string text = basic ? NormalizeBasic(source) : source;
        // A Basic-syntax formula declaring variables, or giving its value in several steps,
        // restated in Crystal syntax so that the statement reduction below can take it (see
        // BasicStatements).
        if (basic && (BasicVariableDeclaration.IsMatch(source) || AssignsInSteps(source))
            && BasicStatements.ToCrystal(source, formula.ResultType) is string asCrystal)
        {
            basic = false;
            text = asCrystal;
        }

        // An empty body — a formula that was only comments, or a Basic one whose every
        // assignment was commented out — must not reach the grammar: it parses an empty
        // program *successfully* and emits nothing, so the caller's "=" prefix is all that
        // survives, and a bare "=" is invalid RDL ("Constant or Identifier expected but not
        // found"). RegexTranspile has this guard, but the grammar succeeding means the
        // fallback never runs.
        if (string.IsNullOrWhiteSpace(text))
            return "=\"\"";
        // A formula written as statements over variables of its own, reduced to the one
        // expression it computes (see CrystalStatements). One that cannot be is left for the
        // variable guard below to degrade, as before.
        if (!basic && CrystalStatements.Inline(text, soleWriter, carriedStart) is string inlined)
            text = inlined;

        // Crystal special fields (Page Number, Total Page Count, ...) can be a formula's
        // entire body written bare, with no {} wrapper. These are multi-word phrases that
        // can never parse as a valid expression — the grammar sees two-plus bare
        // identifiers with nothing joining them ("Page" parses fine as an identifier,
        // then "Number" is unexpected leftover input) — so check for them up front rather
        // than let the grammar/regex-fallback pair pass the literal words straight
        // through as if they were VB.NET syntax (=Page Number, which the target engine
        // then rejects with "End of expression expected").
        if (BareSpecialFieldExpression(text.Trim()) is string bareSpecial)
            return bareSpecial;

        // Rewrite a summary *caption* into the call it describes, then let the normal
        // pipeline below do the actual work (see SummaryCaption).
        text = RewriteSummaryCaption(text);

        // CurrentFieldValue only exists inside Crystal's conditional-formatting hooks —
        // it's "the value of the field this format rule is attached to", a context a
        // DataSet expression simply doesn't have. There is no translation; the formula
        // can't evaluate. Degrade to an empty string (the same valid-but-empty-beats-
        // fatal tradeoff as variable declarations) instead of letting the identifier
        // through, where it breaks the enclosing call's reflection binding with a
        // misleading "Function Month is not known".
        if (Regex.IsMatch(text, @"\bCurrentFieldValue\b", RegexOptions.IgnoreCase))
            return "=\"\"";

        // Crystal permits a trailing decimal point on number literals ("Case 15000. To
        // 1000000.:"), which the grammar's NumberLiteral rejects — the whole formula then
        // falls through to the regex fallback and the Select Case reaches the engine as
        // raw text. Dropping a digit-trailing dot not followed by another digit (or an
        // identifier — that would be member access) is a no-op numerically.
        text = Regex.Replace(text, @"(?<=\d)\.(?![\d\w])", "");

        // Primary: Irony-based parse + emit. The emitter reads which references are numbers for
        // the default an If with no Else gives (see RdlEmitter.TypedDefault).
        var outerNumeric = NumericReference;
        NumericReference = numericColumn;
        string? result;
        try { result = CrystalFormulaParser.Instance.ToRdlExpression(text, reads); }
        finally { NumericReference = outerNumeric; }
        if (result != null)
            return $"={result}";

        // Fallback: regex-based (handles constructs the grammar doesn't yet cover)
        result = RegexTranspile(text);
        return $"={result}";
    }

    // Same phrases RdlConverter.SpecialFieldExpression recognizes for a placed
    // FieldObject's FieldName, reached a different way here (a formula's whole body,
    // rather than an object's bracketed field reference). Report-context-dependent ones
    // (Report Title, Report Comments) aren't included — not observed in this bare-body
    // shape in the corpus, and FormulaTranspiler has no report context to resolve them.
    private static string? BareSpecialFieldExpression(string text) => text.ToLowerInvariant() switch
    {
        "page number"       => "=Globals!PageNumber",
        "total page count"  => "=Globals!TotalPages",
        "page n of m"       => "=\"Page \" & Globals!PageNumber & \" of \" & Globals!TotalPages",
        "print date"        => "=Format(Globals!ExecutionTime, \"d\")",
        "print time"        => "=Format(Globals!ExecutionTime, \"T\")",
        "modification date" => "=Format(Globals!ExecutionTime, \"d\")",
        "modification time" => "=Format(Globals!ExecutionTime, \"T\")",
        "data date"         => "=Format(Globals!ExecutionTime, \"d\")",
        "data time"         => "=Format(Globals!ExecutionTime, \"T\")",
        "record number"     => "=RowNumber(Nothing)",
        _                   => null,
    };

    // Crystal's auto-generated caption for an inserted summary field — "Sum of
    // DunningData.OpenSum", "Average of Orders.Amount" — is sometimes stored as the
    // formula's actual body rather than just its display label. It's prose, not syntax,
    // so it can't parse; the words leak through the regex fallback and reach the engine
    // as "=Sum of Fields!OpenSum.Value" ("End of expression expected. At column 7").
    // Rewriting it to the call it describes ("Sum(DunningData.OpenSum)") lets the rest of
    // the pipeline resolve the field reference exactly as it would in a hand-written
    // formula, rather than duplicating that logic here. Anchored to the whole body so a
    // real expression that merely contains " of " is never touched.
    private static readonly Regex SummaryCaption = new(
        @"^\s*(Sum|Average|Count|Distinct\s*Count|Maximum|Minimum|" +
        @"Standard\s*Deviation|StdDev|Variance)\s+of\s+(\S.*?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);

    private static string RewriteSummaryCaption(string formula)
    {
        var m = SummaryCaption.Match(formula);
        if (!m.Success) return formula;

        string fn = Regex.Replace(m.Groups[1].Value, @"\s+", "").ToLowerInvariant() switch
        {
            "sum"                => "Sum",
            "average"            => "Avg",
            "count"              => "Count",
            "distinctcount"      => "CountDistinct",
            "maximum"            => "Max",
            "minimum"            => "Min",
            "standarddeviation"  => "StDev",
            "stddev"             => "StDev",
            "variance"           => "Var",
            _                    => "Sum",
        };
        return $"{fn}({m.Groups[2].Value})";
    }

    // ── Basic syntax pre-processor ──────────────────────────────────────────────

    // Crystal Basic adds "Formula = expr" at the top level and uses "End If"/"End Select".
    // Normalise before parsing so the grammar can treat both dialects identically.
    /// <summary>
    /// Whether a formula body is written in Crystal's *Basic* syntax, judged from the
    /// text. The .rpt parser reports every formula as Crystal syntax — the dialect flag
    /// isn't decoded from the binary — so the markers themselves are the only signal
    /// available: assignment to the pseudo-variable "formula" (Basic's way of returning a
    /// value) or the "End If"/"End Select" statement keywords. Deliberately *not*
    /// "Else If": Crystal syntax spells its own conditional that way too, so it says
    /// nothing about the dialect. Both markers here are meaningless in Crystal syntax,
    /// where the value is the expression itself.
    /// </summary>
    internal static bool LooksLikeBasicSyntax(string formula)
    {
        // Judge live code only. These reports routinely keep an older Basic-syntax version
        // of a formula commented out with //, and its "End If" must not make the live
        // Crystal-syntax body below it look Basic: that sends the body through
        // apostrophe-comment stripping, which deletes any line *beginning* with a Crystal
        // string literal — "'In Account with: ' + trim({x})" is a value, not a comment.
        string code = Regex.Replace(
            Regex.Replace(formula, @"/\*.*?\*/", "", RegexOptions.Singleline),
            @"//[^\r\n]*", "");
        return Regex.IsMatch(code, @"(?i)\bformula\s*=|\bend\s+if\b|\bend\s+select\b");
    }

    /// <summary>
    /// Drops whole-line apostrophe comments, the form the corpus actually uses (a branch or
    /// an entire body commented out line by line). Deliberately does not cut at an
    /// apostrophe *within* a line: the apostrophe is also Crystal's string delimiter, and
    /// Basic-syntax bodies are written with those literals too — cutting there truncates
    /// "'Yes'" to nothing.
    /// </summary>
    private static string StripBasicComments(string formula)
    {
        var sb = new StringBuilder(formula.Length);
        foreach (var line in formula.Split('\n'))
            if (!Regex.IsMatch(line, @"^\s*'"))
                sb.Append(line).Append('\n');
        return sb.ToString();
    }

    private static string NormalizeBasic(string formula)
    {
        bool assignedBeforeStripping = Regex.IsMatch(formula, @"(?i)\bformula\s*=");
        formula = StripBasicComments(formula);

        // Every assignment was commented out, leaving a bare If/Else skeleton that can
        // never produce a value ("if {?Flag} = true then / else"). Hand back nothing so the
        // formula degrades to an empty string, rather than letting the leftover keywords
        // reach the engine as raw text ("End of expression expected").
        if (assignedBeforeStripping && !Regex.IsMatch(formula, @"(?i)\bformula\s*="))
            return "";

        // A multi-branch If/ElseIf/Else ... End If assigning to "formula" is the shape
        // this dialect uses for anything conditional; RDL has no statements, so it has to
        // become nested IIf calls. Done before the single-branch handling below, which
        // cannot see past the first branch.
        if (TranspileBasicIfChain(formula) is string chain)
            return chain;

        // Strip leading "Formula = " or "formula ="
        formula = Regex.Replace(formula, @"(?i)^\s*formula\s*=\s*", "");

        // "End If" → nothing (the grammar has single-expr If/Then/Else)
        formula = Regex.Replace(formula, @"(?i)\bEnd\s+If\b", "");
        formula = Regex.Replace(formula, @"(?i)\bEnd\s+Select\b", "");

        return formula.Trim();
    }

    /// <summary>
    /// Whether a Basic-syntax body assigns its value more than once, other than as the one
    /// If ... End If TranspileBasicIfChain takes: <c>formula = ""</c> and then an If that
    /// assigns again, or an If followed by another. Each assignment replaces the value before
    /// it, and the last one reached is what the formula prints. Read as an expression, the
    /// second "=" was a comparison, and the field printed False.
    /// </summary>
    private static bool AssignsInSteps(string formula)
    {
        string code = StripBasicComments(Regex.Replace(formula, @"//[^\r\n]*", ""));
        return Regex.Matches(code, @"(?i)\bformula\s*=").Count > 1 && TranspileBasicIfChain(code) is null;
    }

    /// <summary>
    /// Rewrites Basic syntax's
    /// <c>If c1 Then formula = v1 ElseIf c2 Then formula = v2 Else formula = v3 End If</c>
    /// into <c>IIf(c1, v1, IIf(c2, v2, v3))</c>. With no Else branch the innermost value is
    /// an empty string, matching Crystal's "no branch matched" result for the text formulas
    /// this shape is used for. Returns null unless the body is exactly this shape — every
    /// branch a single assignment, no nesting, nothing after it — so anything more involved
    /// falls through to the normal pipeline rather than being mistranslated.
    /// </summary>
    private static string? TranspileBasicIfChain(string formula)
    {
        string text = formula.Trim();
        if (!Regex.IsMatch(text, @"^if\b", RegexOptions.IgnoreCase)) return null;
        if (!Regex.IsMatch(text, @"\bformula\s*=", RegexOptions.IgnoreCase)) return null;

        // Keep the delimiters so the branches can be walked in order.
        var parts = Regex.Split(text, @"(?i)\b(else\s*if|elseif|else|end\s+if)\b");

        var branches = new List<(string Cond, string Value)>();
        string? elseValue = null;

        // parts[0] is the leading "if <cond> then <body>".
        var first = Regex.Match(parts[0], @"(?is)^if\s+(?<cond>.+?)\s+then\b(?<body>.*)$");
        if (!first.Success) return null;
        if (SingleFormulaAssignment(first.Groups["body"].Value) is not string firstValue) return null;
        branches.Add((first.Groups["cond"].Value.Trim(), firstValue));

        for (int i = 1; i + 1 < parts.Length; i += 2)
        {
            string keyword = parts[i].Trim().ToLowerInvariant().Replace(" ", "");
            string segment = parts[i + 1];
            if (keyword == "endif")
            {
                // Statements after the If are not part of it, and can assign the value again.
                if (i + 2 < parts.Length || parts[i + 1].Trim().Length > 0) return null;
                break;
            }
            if (keyword == "else")
            {
                if (SingleFormulaAssignment(segment) is not string ev) return null;
                elseValue = ev;
                continue;
            }
            // else-if: "<cond> then <body>"
            var m = Regex.Match(segment, @"(?is)^\s*(?<cond>.+?)\s+then\b(?<body>.*)$");
            if (!m.Success) return null;
            if (SingleFormulaAssignment(m.Groups["body"].Value) is not string v) return null;
            branches.Add((m.Groups["cond"].Value.Trim(), v));
        }

        string result = elseValue ?? "\"\"";
        for (int i = branches.Count - 1; i >= 0; i--)
            result = $"IIf({branches[i].Cond}, {branches[i].Value}, {result})";
        return result;
    }

    /// <summary>
    /// The value a branch body assigns, when the body is exactly one "formula = value"
    /// assignment and nothing else; null otherwise (several statements, a nested If, or a
    /// body that assigns something other than the return value).
    /// </summary>
    private static string? SingleFormulaAssignment(string body)
    {
        var m = Regex.Match(body.Trim(), @"(?is)^formula\s*=\s*(?<value>.+)$");
        if (!m.Success) return null;
        string value = m.Groups["value"].Value.Trim();
        if (value.Length == 0) return null;
        if (Regex.IsMatch(value, @"(?i)\bformula\s*=|\bif\b.*\bthen\b")) return null;
        return value;
    }

    // Crystal variable-declaration patterns that cannot be mapped to SSRS VB.NET.
    // The Local/Global/Shared scope prefix is *optional* in Crystal — a bare
    // "stringvar timeString := ..." declares a local just as "Local StringVar ..." does —
    // so the scope group is optional here too. It used to be required, which let the
    // scopeless form slip past this guard entirely and reach the emitted RDL as
    // untranslatable junk (a reference to a variable RDL has no concept of), turning a
    // degraded-but-valid field into a fatal one. See CrystalFormulaGrammar's varDecl
    // note: this regex is deliberately the *only* place variable declarations are
    // handled, and it handles them by giving up cleanly.
    // Two spellings: Crystal syntax's "[scope] TypeVar name" and Basic syntax's
    // "Shared/Global/Local/Dim name as Type" — the private-corpus reports lean almost
    // entirely on the Basic form ("Shared CustomerAddress as string"), which used to
    // slip straight past this guard and reach the engine as raw text.
    private static readonly Regex BasicVariableDeclaration =
        new(@"(?im)^\s*(Dim|Shared|Global|Local)\s+\w+(?:\s*,\s*\w+)*\s+As\b", RegexOptions.Compiled);

    private static readonly Regex CrystalVarDecl =
        new(@"\b(?:(?:Local|Global|Shared)\s+)?(?:Number|String|Boolean|Currency|Date|DateTime|Time|Range)Var\b" +
            @"|\b(?:Local|Global|Shared|Dim)\s+\w+(?:\s*\(\s*\))?\s+as\s+(?:number|string|boolean|currency|date|datetime|time|double|single|integer|long|decimal)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ── Regex fallback (retained from original implementation) ─────────────────

    private static string RegexTranspile(string formula)
    {
        // The Irony grammar skips // and /* */ comments as NonGrammarTerminals, but this
        // fallback only runs when that parse FAILED — and the failing formulas routinely
        // open with Crystal's boilerplate "// This conditional formatting formula..."
        // block, which then leaks into the emitted RDL as literal slashes ("Constant or
        // Identifier expected but not found. Found '/'"). Strip comments first.
        formula = Regex.Replace(formula, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        formula = Regex.Replace(formula, @"//[^\r\n]*", "");

        // A formula that was nothing but comments (placeholder conditional-format hooks
        // are commonly saved that way) is now empty — "=" alone is invalid RDL.
        if (string.IsNullOrWhiteSpace(formula))
            return "\"\"";

        // Crystal variable declarations (Local NumberVar, etc.) cannot be transpiled
        if (CrystalVarDecl.IsMatch(formula))
            return "\"\""; // emit empty string so the RDL field remains valid
        // {TableName.FieldName} → Fields!SanitizedFieldName.Value
        formula = Regex.Replace(formula, @"\{([^.?@#%}]+)\.([^}]+)\}",
            m => $"Fields!{ColumnFieldName(m.Groups[2].Value, m.Groups[1].Value)}.Value");

        // {?ParameterName} → Parameters!ParameterName.Value ("$[Id]"-wrapped SAP Business
        // One parameter names unwrap to their real name first — "?$[BOY_AB_TODATE]" is the
        // parameter "BOY_AB_TODATE", not literally "$[BOY_AB_TODATE]").
        formula = Regex.Replace(formula, @"\{\?([^}]+)\}",
            m => $"Parameters!{SanitizeIdentifier(StripSapParamWrapper(m.Groups[1].Value))}.Value");

        // Bare ?ParameterName (without braces, e.g. stored in RecordSelectionFormula) → same
        formula = Regex.Replace(formula, @"(?<![A-Za-z0-9_!])\?(\$\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)",
            m => $"Parameters!{SanitizeIdentifier(StripSapParamWrapper(m.Groups[1].Value))}.Value");

        // {@FormulaName} / {#RunningTotalName} — references to another formula or
        // running-total field; both map to DataSet fields with the marker stripped
        formula = Regex.Replace(formula, @"\{([@#])([^}]+)\}",
            m => $"Fields!{MarkedFieldName(m.Groups[1].Value[0], m.Groups[2].Value)}.Value");

        // Bare @FormulaName / #RunningTotalName (without braces) → same DataSet-field
        // mapping. Excludes anything already preceded by "!" so a just-substituted
        // "Fields!X.Value" or "Parameters!X.Value" above never gets re-matched.
        formula = Regex.Replace(formula, @"(?<![A-Za-z0-9_!])@([A-Za-z_][A-Za-z0-9_]*)",
            m => $"Fields!{MarkedFieldName('@', m.Groups[1].Value)}.Value");
        formula = Regex.Replace(formula, @"(?<![A-Za-z0-9_!])#([A-Za-z_][A-Za-z0-9_]*)",
            m => $"Fields!{MarkedFieldName('#', m.Groups[1].Value)}.Value");

        // Bare Table.Column (without braces) → Fields!Column.Value, same rule the braced
        // {Table.Column} form above uses (the table half is discarded — Column names are
        // unique per flattened DataSet in this converter). "(?<![!.\w])" keeps this from
        // re-matching text a prior substitution already produced (e.g. the ".Value" tail
        // of a just-emitted "Fields!X.Value").
        formula = Regex.Replace(formula, @"(?<![!.\w])([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)(?!\s*\()",
            m => $"Fields!{ColumnFieldName(m.Groups[2].Value, m.Groups[1].Value)}.Value");

        // GroupName({field}) is the current group's value — the field itself (same
        // unwrap the emitter does; simple-argument forms only in this fallback). The
        // 2-arg form's second argument is a date-grouping condition — drop it.
        formula = Regex.Replace(formula, @"(?i)\bGroupName\s*\(([^(),]*)(?:,[^()]*)?\)", "($1)");

        // NthLargest(1, field [, groupField]) is the maximum (same rewrite the emitter
        // does). Only the literal-1 form is translated; any other N has no Max
        // equivalent and is left to surface rather than silently reporting a wrong value.
        formula = Regex.Replace(formula, @"(?i)\bNthLargest\s*\(\s*1\s*,\s*([^(),]*)(?:,[^()]*)?\)", "Max($1)");

        formula = ApplyFunctionMappings(formula);
        formula = TranspileIfThenElse(formula);

        // TranspileIfThenElse only rewrites the single-branch shape. A deeply nested
        // "else if" chain — especially with // comments inside the branches, which is how
        // these reports are actually written — defeats both it and the grammar, and what
        // comes back still contains Crystal's own keywords. "Then" is not VB.NET
        // expression syntax at all, so finding one outside a string literal is proof the
        // body was never translated: emitting it costs the whole report ("End of
        // expression expected"), where degrading costs one field. Same trade as every
        // other guard here.
        if (Regex.IsMatch(StripStringLiterals(formula), @"\bthen\b", RegexOptions.IgnoreCase))
            return "\"\"";

        // The same failure with the keywords consumed: a mangled multi-branch body can come
        // back as two complete expressions sitting next to each other across a line break
        // ("(RowNumber() = 1)" then "Fields!DebitOpening.Value"), which the engine rejects
        // with "End of expression expected". Detected as a value-ending character followed
        // by a value-starting one with no operator between, so an expression legitimately
        // wrapped after an operator or inside parens is untouched. Crystal's rule is that
        // the last statement wins, but the branch structure is already lost by this point,
        // so taking a fragment would report a plausible wrong number instead of nothing.
        if (Regex.IsMatch(StripStringLiterals(formula), @"[)\w""']\s*[\r\n]+\s*[\w""'(]"))
            return "\"\"";

        return formula.Trim();
    }

    // SAP Business One parameter fields are named "$[InternalId]" rather than a plain
    // identifier (e.g. Crystal field name "?$[BOY_AB_TODATE]" for parameter
    // "BOY_AB_TODATE") — unwrap that bracket before sanitizing, or the "$[" / "]"
    // characters get flattened into underscores and the result never matches the
    // parameter's real name.
    /// <summary>
    /// Blanks the contents of string literals so keyword checks cannot be fooled by report
    /// text that happens to contain one ("Paid only if cleared", "and then some").
    /// </summary>
    private static string StripStringLiterals(string formula) =>
        Regex.Replace(Regex.Replace(formula, "\"[^\"]*\"", "\"\""), @"'[^']*'", "''");

    public static string StripSapParamWrapper(string name)
    {
        name = name.Trim();
        return name.StartsWith("$[") && name.EndsWith(']')
            ? name[2..^1]
            : name;
    }

    private static readonly Regex ToTextCall = new(@"(?<![\w.])(ToText|CStr)\s*\(", RegexOptions.IgnoreCase);

    private static readonly Regex NumericArgument = new(
        @"^(?:\{(?<c>[^{}#%]+)\}|(?:Sum|Average|Maximum|Minimum)\s*\(\s*\{(?<c>[^{}@?#%]+)\}\s*(?:,\s*\{[^{}]*\}\s*)?\))$",
        RegexOptions.IgnoreCase);

    private static readonly Regex DecimalPlaces = new(@"^\s*\d+\s*$");

    /// <summary>
    /// Crystal's ToText (or CStr) of a number with nothing else prints it in the default
    /// number format, two decimals and grouped thousands: "50.00", "1,234.50". The engine's
    /// one-argument CStr is VB's, which prints "50", so boyum__BOM's prices came out "50 $"
    /// against Crystal's "50.00 $". Of a string or a date ToText is something else, and an
    /// expression cannot tell which it has, so only a column, formula or parameter the report
    /// types as a number, or a summary of a column, is given the two decimals and the
    /// grouping explicitly.
    ///
    /// Given the decimals, ToText(x, 2), Crystal still groups the thousands: "1,045.00",
    /// where the engine's two-argument CStr printed "1045.00". Only a number takes a number
    /// of decimals, so whatever x is, the grouping goes in beside them.
    ///
    /// Of a Date with no time of day ToText prints the machine's short date and nothing
    /// else, "2024-01-01", where the engine's CStr printed a midnight after it. The engine's
    /// CStr with a format string formats as .NET does, where "d" is that short date.
    /// </summary>
    private static string NumericToText(string formula, Func<string, bool> numericColumn, Func<string, bool> dateOnly)
    {
        var calls = ToTextCall.Matches(formula);
        if (calls.Count == 0) return formula;
        var numberVariables = NumberVariable.Matches(formula).SelectMany(m => m.Groups["v"].Value.Split(',')).Select(v => v.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int m = calls.Count - 1; m >= 0; m--)
        {
            int open = calls[m].Index + calls[m].Length - 1;
            int close = ClosingParen(formula, open, out int commas, out int lastComma);
            if (close < 0) continue;
            if (commas == 1 && DecimalPlaces.IsMatch(formula[(lastComma + 1)..close]))
            {
                formula = formula[..close] + ", \",\"" + formula[close..];
                continue;
            }
            if (commas == 1 && WholeNumberPicture.Match(formula[(lastComma + 1)..close]) is { Success: true } picture)
            {
                formula = formula[..calls[m].Index]
                          + PictureText(formula[(open + 1)..lastComma].Trim(), picture.Groups["p"].Value)
                          + formula[(close + 1)..];
                continue;
            }
            if (commas > 0) continue;
            if (IsDateCall(formula[(open + 1)..close].Trim()))
            {
                formula = formula[..close] + ", \"d\"" + formula[close..];
                continue;
            }
            // A number written out, or sums and products of numbers and what the report types
            // as numbers, is a number as surely: ToText(0) prints "0.00", ToText({T.Amount} * -1)
            // "-790.00" and ToText({T.Balance} + Sum({T.Interest}, {T.Id}) + {@Later}) "1,234.50". A
            // variable the formula declares as a number is one too.
            if (IsArithmetic(formula[(open + 1)..close], numericColumn, numberVariables))
            {
                formula = formula[..close] + ", 2, \",\"" + formula[close..];
                continue;
            }
            var arg = NumericArgument.Match(formula[(open + 1)..close].Trim());
            if (!arg.Success) continue;
            string name = arg.Groups["c"].Value.Trim();
            if (numericColumn(name))
                formula = formula[..close] + ", 2, \",\"" + formula[close..];
            else if (dateOnly(name))
                formula = formula[..close] + ", \"d\"" + formula[close..];
        }
        return formula;
    }

    private static readonly Regex WholeNumberPicture = new(@"^\s*([""'])(?<p>[#0]+)\1\s*$");

    /// <summary>
    /// Crystal's ToText(x, "####"): a picture of '#' and '0' and nothing else prints the whole
    /// part of x, cut toward zero, its digits against the right of the picture, each place
    /// they do not reach a space for '#' and a zero for '0', the units always a digit, more
    /// digits than places running on to the left, and a minus sign before it all: -1 prints
    /// "-   1", 0 "   0", 1.6 "   1", -0.4 "-   0", 123456 "123456", and 5 in "#0#" " 05".
    /// The engine's CStr formats it as .NET does, where "####" prints 0 as nothing, -1 as
    /// "-1" and 1.6 as "2", so a certificate's year labels built from a year parameter came
    /// out "/1" and "-1/" where Crystal printed "0/1" and "-   1/0". So the call is written as
    /// those pieces, in what both formula syntaxes have.
    /// </summary>
    private static string PictureText(string x, string picture)
    {
        string digits = $"ToText(Truncate(Abs({x})), \"0\")";
        string pad = picture.Replace('#', ' ');
        return $"(IIf(({x}) < 0, \"-\", \"\") + IIf(Len({digits}) >= {picture.Length}, {digits}, "
               + $"Left(\"{pad}\", {picture.Length} - Len({digits})) + {digits}))";
    }

    private static readonly Regex NumberReference = new(@"\{([^{}#%]+)\}");
    private static readonly Regex SummaryCall = new(
        @"\b(?:Sum|Average|Maximum|Minimum)\s*\(\s*(\{[^{}#%]+\})\s*(?:,\s*\{[^{}]*\}\s*(?:,\s*""[^""]*""\s*)?)?\)", RegexOptions.IgnoreCase);
    private static readonly Regex NumbersAndOperators = new(@"^[\d\s.+\-*/()]*\d[\d\s.+\-*/()]*$");

    // The variables a formula declares as numbers: "NumberVar x" in Crystal syntax, "Shared x, y
    // As Number" in Basic. A currency's text has its symbol, and is not one of them.
    private static readonly Regex NumberVariable = new(
        @"\bNumberVar\s+(?!Array\b)(?<v>[A-Za-z_]\w*)"
        + @"|\b(?:Dim|Shared|Global|Local)\s+(?<v>[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s+As\s+(?:Number|Double|Single|Integer|Long|Decimal)\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex Identifier = new(@"(?<![\w.])[A-Za-z_]\w*(?!\w|\s*[(\[.])");

    // Numbers, the columns, formulas and parameters the report types as numbers, summaries of
    // them, the formula's own number variables, and + - * / between them, with brackets.
    private static bool IsArithmetic(string arg, Func<string, bool> numericColumn, HashSet<string> numberVariables)
    {
        bool allNumeric = true;
        string bare = NumberReference.Replace(SummaryCall.Replace(arg, "$1"), m =>
        {
            allNumeric &= numericColumn(m.Groups[1].Value.Trim());
            return "0";
        });
        if (numberVariables.Count > 0)
            bare = Identifier.Replace(bare, m => numberVariables.Contains(m.Value) ? "0" : m.Value);
        return allNumeric && NumbersAndOperators.IsMatch(bare);
    }

    // DateValue, CDate and Date give a Date, which has no time of day, whatever they are
    // given: ToText(DateValue({T.Read})) of a date and time prints the short date alone.
    private static readonly Regex DateCall = new(@"^(?:DateValue|CDate|Date)\s*\(", RegexOptions.IgnoreCase);

    private static bool IsDateCall(string arg)
    {
        var call = DateCall.Match(arg);
        return call.Success && ClosingParen(arg, call.Length - 1, out _, out _) == arg.Length - 1;
    }

    // Where the bracket at open closes, outside string literals and field braces, and how
    // many commas separate arguments at its own level, the last at lastComma; -1 when it
    // does not close.
    private static int ClosingParen(string s, int open, out int commas, out int lastComma)
    {
        commas = 0;
        lastComma = -1;
        int depth = 0;
        char quote = '\0';
        bool inBrace = false;
        for (int i = open; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (inBrace) { if (c == '}') inBrace = false; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '{') inBrace = true;
            else if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return i;
            else if (c == ',' && depth == 1) { commas++; lastComma = i; }
        }
        return -1;
    }

    private static string ApplyFunctionMappings(string formula)
    {
        foreach (var (from, to) in RdlEmitter.FunctionMap)
        {
            formula = Regex.Replace(formula, $@"(?<!\w){Regex.Escape(from)}\s*\(",
                $"{to}(", RegexOptions.IgnoreCase);
        }

        // Bare identifier replacements (no parentheses)
        var bareMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PageNumber"]    = "Globals!PageNumber",
            ["TotalPageCount"] = "Globals!TotalPages",
            // Scope Nothing: Crystal counts records over the whole report (see RdlEmitter's map).
            ["OnFirstRecord"] = "(RowNumber(Nothing) = 1)",
            ["OnLastRecord"]  = "(RowNumber(Nothing) = CountRows(Nothing))",
            ["RecordNumber"]  = "RowNumber(Nothing)",
            ["CurrentDate"]   = "Today()",
            ["CurrentTime"]   = "TimeOfDay()",
            ["Today"]         = "Today()",
            ["Now"]           = "Now()",
            // Crystal color constants
            ["crBlack"]   = "\"Black\"",   ["crMaroon"] = "\"#800000\"",
            ["crGreen"]   = "\"Green\"",   ["crOlive"]  = "\"Olive\"",
            ["crNavy"]    = "\"Navy\"",    ["crPurple"] = "\"Purple\"",
            ["crTeal"]    = "\"Teal\"",    ["crSilver"] = "\"Silver\"",
            ["crRed"]     = "\"Red\"",     ["crLime"]   = "\"Lime\"",
            ["crYellow"]  = "\"Yellow\"",  ["crBlue"]   = "\"Blue\"",
            ["crFuchsia"] = "\"Fuchsia\"", ["crAqua"]   = "\"Aqua\"",
            ["crWhite"]   = "\"White\"",   ["crNoColor"]= "\"Transparent\"",
            // Crystal's currency symbol types
            ["crNoCurrencySymbol"] = "0", ["crFixedCurrencySymbol"] = "1", ["crFloatingCurrencySymbol"] = "2",
            // Crystal's font styles and line styles (see RdlEmitter's map)
            ["crRegular"] = "0", ["crBold"] = "1", ["crItalic"] = "2", ["crBoldItalic"] = "3",
            ["crNoLine"] = "0", ["crSingleLine"] = "1", ["crDoubleLine"] = "2", ["crDashedLine"] = "3", ["crDottedLine"] = "4",
        };
        foreach (var (from, to) in bareMap)
        {
            // "(?!\s*\()", not "\s*(?!\()" — the earlier form *consumed* the trailing
            // whitespace as part of the match, so Regex.Replace silently deleted it (e.g.
            // "CurrentDate\nELSE" -> "Today()ELSE", eating the newline that separated them
            // and breaking a later Then/Else split that depends on that whitespace still
            // being there). A pure lookahead checks the same "not followed by a call" rule
            // without consuming/replacing the whitespace itself.
            formula = Regex.Replace(formula, $@"(?<!\w){Regex.Escape(from)}(?!\w)(?!\s*\()",
                to, RegexOptions.IgnoreCase);
        }

        return formula;
    }

    private static string TranspileIfThenElse(string formula)
    {
        // \s* (not \s+) — Crystal allows "if(cond) THEN" with no space before the "(".
        // Singleline so "." spans the embedded newlines Crystal formulas commonly have
        // between If/Then/Else clauses (e.g. "if(...) THEN\nCurrentDate\nELSE\n...").
        var match = Regex.Match(formula,
            @"\bIf\b\s*(.+?)\s+\bThen\b\s+(.+?)\s+\bElse\b\s+(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (match.Success)
        {
            return $"IIf({match.Groups[1].Value.Trim()}, " +
                   $"{match.Groups[2].Value.Trim()}, " +
                   $"{match.Groups[3].Value.Trim()})";
        }
        return formula;
    }

    // Produce a valid SSRS identifier from a Crystal field/column name (same rule as RdlConverter.SanitizeName)
    /// <summary>
    /// Columns the DataSet declares under another name than their own, because a formula
    /// has that name (see RdlConverter.ShadowedColumns), keyed by the sanitized column
    /// name; set for the length of one conversion, null outside one.
    /// </summary>
    [ThreadStatic] internal static Dictionary<string, string>? ColumnFieldNames;

    /// <summary>
    /// Columns that have a DataSet field of their own because another table's column of the
    /// same name holds the plain name (see RdlConverter.GroupedColumns), keyed "Table.Column";
    /// set for the length of one conversion, null outside one.
    /// </summary>
    [ThreadStatic] internal static Dictionary<string, string>? TableColumnFieldNames;

    /// <summary>
    /// Whether the report being converted converts database nulls to their defaults
    /// (ReportDefinition.ConvertDatabaseNulls); set for the length of one conversion, false
    /// outside one.
    /// </summary>
    [ThreadStatic] internal static bool ConvertDatabaseNulls;

    /// <summary>
    /// Whether the report being converted compares strings without regard to case
    /// (ReportDefinition.CaseInsensitiveStrings); set for the length of one conversion, false
    /// outside one.
    /// </summary>
    [ThreadStatic] internal static bool CaseInsensitiveStrings;

    /// <summary>
    /// The DataSet fields of the database columns a database image shows, which keep their
    /// nulls where the report converts database nulls, as an image has no default; set for
    /// the length of one conversion, null outside one.
    /// </summary>
    [ThreadStatic] internal static HashSet<string>? NullKeepingColumns;

    /// <summary>
    /// The RDL grouping of the report's group on a field, given the field as a formula names
    /// it ("Table.Column" or "@Formula"), or null where the report has no such group; set
    /// for the length of one conversion, null outside one.
    /// </summary>
    [ThreadStatic] internal static Func<string, string?>? GroupingOnField;

    /// <summary>
    /// Whether a "Table.Column", "@Formula" or "?Parameter" is a number, as the caller of
    /// ToRdlExpression gives it; set for the length of one formula, null outside one.
    /// </summary>
    [ThreadStatic] internal static Func<string, bool>? NumericReference;

    /// <summary>
    /// Whether a "Table.Column", "@Formula" or "?Parameter" is a date or a date and time; set
    /// for the length of one conversion, null outside one (see RdlEmitter.DateArithmetic).
    /// </summary>
    [ThreadStatic] internal static Func<string, bool>? DateReference;

    /// <summary>
    /// The text of the report's formula of a name, or null where it has none; set for the
    /// length of one conversion, null outside one (see RdlEmitter.CharactersFrom).
    /// </summary>
    [ThreadStatic] internal static Func<string, string?>? FormulaTextOf;

    /// <summary>
    /// Whether a formula is one call of a function named in <paramref name="names"/> and
    /// nothing else, comments aside.
    /// </summary>
    internal static bool IsOneCall(string formula, IReadOnlySet<string> names)
    {
        string body = Regex.Replace(formula, @"//[^\r\n]*", "").Trim().TrimEnd(';').TrimEnd();
        var call = Regex.Match(body, @"^(\w+)\s*\(");
        return call.Success && names.Contains(call.Groups[1].Value)
            && ClosingParen(body, call.Length - 1, out _, out _) == body.Length - 1;
    }

    /// <summary>The DataSet field a database column is read from.</summary>
    internal static string ColumnFieldName(string column, string? table = null)
    {
        if (table is not null && TableColumnFieldNames is not null
            && TableColumnFieldNames.TryGetValue($"{table.Trim()}.{column.Trim()}", out var own))
            return own;
        string name = SanitizeIdentifier(column);
        return ColumnFieldNames is not null && ColumnFieldNames.TryGetValue(name, out var renamed) ? renamed : name;
    }

    /// <summary>
    /// The formulas and running totals whose DataSet field has another name than their own,
    /// because an earlier field has that one (see RdlConverter.SharedNames), keyed as a formula
    /// names them, "@Formula" or "#Running Total"; set for the length of one conversion, null
    /// outside one.
    /// </summary>
    [ThreadStatic] internal static Dictionary<string, string>? MarkedFieldNames;

    /// <summary>
    /// The DataSet field of the formula ('@') or running total ('#') of the name given.
    /// </summary>
    internal static string MarkedFieldName(char marker, string name) =>
        MarkedFieldNames is not null && MarkedFieldNames.TryGetValue(marker + name, out var own)
            ? own
            : SanitizeIdentifier(name);

    internal static string SanitizeIdentifier(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Field";
        string s = Regex.Replace(name, @"[^A-Za-z0-9_]", "_");
        return char.IsDigit(s[0]) ? "_" + s : s;
    }
}
