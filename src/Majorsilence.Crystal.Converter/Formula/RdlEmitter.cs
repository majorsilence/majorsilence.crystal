using System.Text;
using System.Text.RegularExpressions;
using Irony.Parsing;

namespace Majorsilence.Crystal.Converter.Formula;

/// <summary>
/// Walks an Irony ParseTree produced by <see cref="CrystalFormulaGrammar"/> and emits
/// a VB.NET / RDL expression string.
///
/// Tree shape after MarkPunctuation/MarkTransient:
///   expr (binary) → [left:expr, op:KeyTerm, right:expr]  (3 children)
///   expr (unary)  → [op:KeyTerm, operand:expr]            (2 children)
///   expr (in+list) → [left:expr, "In", caseValueList]     (3 children)
///   expr (in+range) → [left:expr, "In", lo:expr, hi:expr]  (4 children -- "To" is
///                     grammar punctuation, stripped from the tree)
///   ifExpr        → [cond:expr, then:expr] or
///                   [cond:expr, then:expr, else:expr]      (2 or 3 children)
///   selectExpr    → [disc:expr, caseClauseList] or
///                   [disc:expr, caseClauseList, default:expr] (2 or 3 children)
///   caseClause    → [result:expr]                    for Case Else
///                   [op, rhs, result]                for Case Is &lt;op&gt; rhs
///                   [caseValueList, result]           for Case list
///   stmtList      → [stmt, stmt, ..., lastStmt]
///   varDecl       → [id] or [id, initExpr]
///   funcCall      → [id] or [id, argList]
/// </summary>
public static class RdlEmitter
{
    /// <summary>Crystal function name → RDL / VB.NET function or global.</summary>
    public static readonly Dictionary<string, string> FunctionMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Type conversion
            ["totext"]          = "CStr",
            ["tostring"]        = "CStr",
            ["cstr"]            = "CStr",
            ["tonumber"]        = "CDbl",
            ["cdbl"]            = "CDbl",
            ["cint"]            = "CInt",
            ["clng"]            = "CLng",
            ["cbool"]           = "CBool",
            ["cdate"]           = "CDate",
            ["ccur"]            = "CDec",
            // Null / empty
            ["isnull"]          = "IsNothing",
            ["isnullorempty"]   = "IsNothing",
            // Whether a string reads as a date; the engine has it as IsDateTime and knows no
            // IsDate ("Function isdate is not known", which loses the report).
            ["isdate"]          = "IsDateTime",
            // HasValue is the opposite of IsNothing, so it cannot be a plain rename - it is
            // wrapped below. Listed here only so the two stay findable together.
            // String
            ["len"]             = "Len",
            ["length"]          = "Len",
            ["left"]            = "Left",
            ["right"]           = "Right",
            ["mid"]             = "Mid",
            ["trim"]            = "Trim",
            ["ltrim"]           = "LTrim",
            ["rtrim"]           = "RTrim",
            ["ucase"]           = "UCase",
            ["uppercase"]       = "UCase",
            ["lcase"]           = "LCase",
            ["lowercase"]       = "LCase",
            ["propercase"]      = "StrConv",
            ["instr"]           = "InStr",
            ["instrrev"]        = "InStrRev",
            ["replace"]         = "Replace",
            ["replaceall"]      = "Replace",
            ["space"]           = "Space",
            ["rept"]            = "StrDup",
            ["replicatestring"] = "StrDup",
            ["chr"]             = "Chr",
            ["asc"]             = "Asc",
            ["strreverse"]      = "StrReverse",
            // Crystal's DayOfWeek is VB's Weekday, which the engine has (VBFunctions.cs);
            // "DayOfWeek" it does not, and reached it as an unknown function.
            ["dayofweek"]       = "Weekday",
            // Math
            ["abs"]             = "Abs",
            ["round"]           = "Round",
            ["int"]             = "Int",
            ["truncate"]        = "Fix",
            ["fix"]             = "Fix",
            ["sgn"]             = "Sgn",
            ["sqrt"]            = "Sqr",
            ["exp"]             = "Exp",
            ["log"]             = "Log",
            ["sin"]             = "Sin",
            ["cos"]             = "Cos",
            ["tan"]             = "Tan",
            ["atn"]             = "Atn",
            ["pi"]              = "Math.PI",
            ["random"]          = "Rnd",
            // Date/time
            ["dateadd"]         = "DateAdd",
            ["datediff"]        = "DateDiff",
            ["datepart"]        = "DatePart",
            ["dateserial"]      = "DateSerial",
            // Crystal's Date(year, month, day) — confirmed corpus usage is always this
            // 3-arg constructor form, same shape as VB.NET's DateSerial. Crystal's other
            // Date() overloads (1-arg date-value coercion) aren't handled by this mapping.
            ["date"]            = "DateSerial",
            ["datevalue"]       = "DateValue",
            ["year"]            = "Year",
            ["month"]           = "Month",
            ["day"]             = "Day",
            ["hour"]            = "Hour",
            ["minute"]          = "Minute",
            ["second"]          = "Second",
            ["weekday"]         = "Weekday",
            ["monthname"]       = "MonthName",
            ["weekdayname"]     = "WeekdayName",
            ["now"]             = "Now",
            ["datetime"]        = "CDateTime",
            ["cdatetime"]       = "CDateTime",
            ["today"]           = "Today",
            ["currentdate"]     = "Today",
            ["currenttime"]     = "TimeOfDay",
            ["currentdatetime"] = "Now",
            ["timer"]           = "Timer",
            // Crystal-only helpers that now have engine counterparts: Roundup rounds
            // up at a decimal place (unlike Ceiling's "nearest multiple" second
            // argument) and Picture formats a string through an "x"-placeholder mask.
            ["roundup"]         = "RoundUp",
            ["picture"]         = "Picture",
            // Aggregates
            ["sum"]             = "Sum",
            ["count"]           = "Count",
            ["distinctcount"]   = "CountDistinct",
            ["average"]         = "Avg",
            ["avg"]             = "Avg",
            ["minimum"]         = "Min",
            ["maximum"]         = "Max",
            ["first"]           = "First",
            ["last"]            = "Last",
            ["previousvalue"]   = "Previous",
            ["previous"]        = "Previous",
            ["next"]            = "Next",
            // Report state
            ["pagenumber"]      = "Globals!PageNumber",
            ["totalpagecount"]  = "Globals!TotalPages",
            ["reportname"]      = "Globals!ReportName",
            // SAP Business One templates favor switch(cond1, val1, cond2, val2, ..., True,
            // default) as a plain function call instead of Crystal's native Select/Case —
            // same alternating-pairs shape EmitSelectCase already builds by hand, and the
            // target engine's expression parser recognizes "Switch" as a real construct
            // (Parser.cs: case "switch" -> new FunctionSwitch(args)), so the args need no
            // reshaping at all — just the function name capitalized.
            ["switch"]          = "Switch",
        };

    private static readonly Dictionary<string, string> BareIdentMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["pagenumber"]      = "Globals!PageNumber",
            ["totalpagecount"]  = "Globals!TotalPages",
            ["reportname"]      = "Globals!ReportName",
            ["currentdate"]     = "Today()",
            ["currenttime"]     = "TimeOfDay()",
            ["currentdatetime"] = "Now()",
            ["today"]           = "Today()",
            ["now"]             = "Now()",
            // When the report printed, when its data was read and when it was last saved:
            // for a report rendered from the data it is given, all now.
            ["printdate"]       = "Today()",
            ["printtime"]       = "TimeOfDay()",
            ["datadate"]        = "Today()",
            ["datatime"]        = "TimeOfDay()",
            ["modificationdate"] = "Today()",
            ["modificationtime"] = "TimeOfDay()",
            ["pi"]              = "Math.PI",
            ["true"]            = "True",
            ["false"]           = "False",
            ["null"]            = "Nothing",
            // Crystal record-position predicates. The engine types a bare unknown
            // identifier as non-boolean, so "Not OnFirstRecord" was fatal ("NOT requires
            // boolean expression"); both RowNumber and CountRows are real engine
            // built-ins (ExprParser/Parser.cs), so express the predicates through them.
            // Crystal counts records over the whole report, so the scope is Nothing: a bare
            // RowNumber() counts the innermost scope, which is a single row once the details
            // are grouped for a per-record page break.
            ["onfirstrecord"]   = "(RowNumber(Nothing) = 1)",
            ["onlastrecord"]    = "(RowNumber(Nothing) = CountRows(Nothing))",
            // Crystal's "Record Number" special field, written without the space when
            // referenced bare in a formula rather than placed as a field.
            ["recordnumber"]    = "RowNumber(Nothing)",
            // Crystal color constants → CSS color strings for SSRS
            ["crBlack"]         = "\"Black\"",
            ["crMaroon"]        = "\"#800000\"",
            ["crGreen"]         = "\"Green\"",
            ["crOlive"]         = "\"Olive\"",
            ["crNavy"]          = "\"Navy\"",
            ["crPurple"]        = "\"Purple\"",
            ["crTeal"]          = "\"Teal\"",
            ["crSilver"]        = "\"Silver\"",
            ["crRed"]           = "\"Red\"",
            ["crLime"]          = "\"Lime\"",
            ["crYellow"]        = "\"Yellow\"",
            ["crBlue"]          = "\"Blue\"",
            ["crFuchsia"]       = "\"Fuchsia\"",
            ["crAqua"]          = "\"Aqua\"",
            ["crWhite"]         = "\"White\"",
            ["crNoColor"]       = "\"Transparent\"",
            // Crystal's currency symbol types, as a Currency Symbol Type formula returns them.
            ["crNoCurrencySymbol"]       = "0",
            ["crFixedCurrencySymbol"]    = "1",
            ["crFloatingCurrencySymbol"] = "2",
            // Crystal's font styles and line styles, as Font Style and Line Style formulas
            // return them; the runtime evaluates crBold to 1 and crDottedLine to 4.
            ["crRegular"]       = "0",
            ["crBold"]          = "1",
            ["crItalic"]        = "2",
            ["crBoldItalic"]    = "3",
            ["crNoLine"]        = "0",
            ["crSingleLine"]    = "1",
            ["crDoubleLine"]    = "2",
            ["crDashedLine"]    = "3",
            ["crDottedLine"]    = "4",
            // Crystal's DayOfWeek constants, used as DatePart/DateDiff's optional
            // first-day-of-week argument (e.g. DatePart("ww", {X.Date}, crMonday)).
            // Crystal mirrors VB's own FirstDayOfWeek enum values exactly (documented in
            // Crystal's own function reference): Sunday=1 through Saturday=7. Mapped to
            // plain integer literals since VBFunctions.cs's DatePart 3-arg overload takes
            // the day as a 1-7 number, not a .NET DayOfWeek enum value.
            ["crSunday"]        = "1",
            ["crMonday"]        = "2",
            ["crTuesday"]       = "3",
            ["crWednesday"]     = "4",
            ["crThursday"]      = "5",
            ["crFriday"]        = "6",
            ["crSaturday"]      = "7",
        };

    // Operator tokens that are logical/relational and stay VB.NET keywords
    private static readonly HashSet<string> VbKeywordOps =
        new(StringComparer.OrdinalIgnoreCase)
        { "And", "Or", "Not", "Xor", "Eqv", "Imp", "Mod", "Like" };

    // RDL aggregate functions whose optional 2nd argument is a *scope*. In this engine
    // (RdlEngine/ExprParser/Parser.cs), a scope on these functions must be a quoted
    // DataSet or Grouping name, so Crystal's "Sum grouped by field" shorthand (2nd arg =
    // a group-by field reference) is written with the grouping on that field, or without
    // the argument where there is none; see EmitFuncCall.
    private static readonly HashSet<string> ScopedAggregateFunctions =
        new(StringComparer.OrdinalIgnoreCase)
        { "Sum", "Count", "CountDistinct", "Avg", "Min", "Max", "First", "Last" };

    public static string Emit(ParseTree tree)
    {
        return tree.HasErrors() || tree.Root == null ? "\"\"" : EmitNode(tree.Root).Trim();
    }

    /// <summary>
    /// The fields and formulas (each a Fields! name) a formula reads every time it runs.
    /// Where a report keeps database nulls, Crystal stops a formula at the first null field
    /// it reads and the formula is null. A read it may skip does not count: a branch of an
    /// If or a Select, the right side of And and Or (Crystal skips it once the left decides),
    /// and the argument of IsNull, which reads no value. The arguments of IIf all count, as
    /// Crystal evaluates every one. A summary, Previous and Next read other records.
    /// </summary>
    public static void CollectReads(ParseTree tree, ICollection<string> reads)
    {
        if (!tree.HasErrors() && tree.Root != null)
            CollectReads(tree.Root, reads);
    }

    private static readonly HashSet<string> FunctionsReadingNoValue = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsNull", "IsNullOrEmpty", "HasValue", "PreviousIsNull", "NextIsNull", "Previous", "Next",
        "Sum", "Count", "DistinctCount", "Average", "Maximum", "Minimum", "StdDev", "PopulationStdDev",
        "Variance", "PopulationVariance", "Median", "Mode", "NthLargest", "NthSmallest", "NthMostFrequent",
        "PercentOfSum", "PercentOfCount", "PercentOfAverage", "PercentOfMaximum", "PercentOfMinimum",
        "PercentOfDistinctCount", "GroupName"
    };

    private static void CollectReads(ParseTreeNode node, ICollection<string> reads)
    {
        switch (node.Term.Name)
        {
            case CrystalFormulaGrammar.IfExprRule:
            case CrystalFormulaGrammar.SelectExprRule:
                CollectReads(node.ChildNodes[0], reads);
                return;
            case CrystalFormulaGrammar.FuncCallRule:
                if (FunctionsReadingNoValue.Contains(node.ChildNodes[0].Token?.ValueString ?? ""))
                    return;
                break;
            case CrystalFormulaGrammar.ExprRule when node.ChildNodes.Count == 3
                && (node.ChildNodes[1].Token?.ValueString ?? node.ChildNodes[1].Term.Name) is { } op
                && (op.Equals("And", StringComparison.OrdinalIgnoreCase) || op.Equals("Or", StringComparison.OrdinalIgnoreCase)):
                CollectReads(node.ChildNodes[0], reads);
                return;
            case CrystalFormulaGrammar.FieldRefTerm:
                // A parameter is never a null field; a running total is one until it has added a record.
                if (node.Token.ValueString.TrimStart('{') is { } inner && !inner.StartsWith('?'))
                    reads.Add(EmitFieldRef(node.Token.ValueString)["Fields!".Length..^".Value".Length]);
                return;
            case CrystalFormulaGrammar.DottedRefRule:
            case CrystalFormulaGrammar.AtRefRule:
            case CrystalFormulaGrammar.HashRefRule:
                reads.Add(EmitNode(node)["Fields!".Length..^".Value".Length]);
                return;
        }
        foreach (var child in node.ChildNodes)
            CollectReads(child, reads);
    }

    /// <summary>
    /// The Next and Previous calls a formula reads every time it runs, as RDL. Past the last
    /// record Crystal's Next is null, as Previous is before the first, and a formula that
    /// reads either there stops and is null: "{x} &lt;&gt; Next({x})" is neither true nor
    /// false on the last record. A read it may skip does not count, as for CollectReads.
    /// </summary>
    public static void CollectRecordReads(ParseTree tree, ICollection<string> calls)
    {
        if (!tree.HasErrors() && tree.Root != null)
            CollectRecordReads(tree.Root, calls);
    }

    private static void CollectRecordReads(ParseTreeNode node, ICollection<string> calls)
    {
        switch (node.Term.Name)
        {
            case CrystalFormulaGrammar.IfExprRule:
            case CrystalFormulaGrammar.SelectExprRule:
                CollectRecordReads(node.ChildNodes[0], calls);
                return;
            case CrystalFormulaGrammar.FuncCallRule:
                string fn = node.ChildNodes[0].Token?.ValueString ?? "";
                if ((fn.Equals("Next", StringComparison.OrdinalIgnoreCase) || fn.Equals("Previous", StringComparison.OrdinalIgnoreCase)
                     || fn.Equals("PreviousValue", StringComparison.OrdinalIgnoreCase)) && GetArgCount(node) == 1)
                {
                    calls.Add(EmitNode(node));
                    return;
                }
                if (FunctionsReadingNoValue.Contains(fn))
                    return;
                break;
            case CrystalFormulaGrammar.ExprRule when node.ChildNodes.Count == 3
                && (node.ChildNodes[1].Token?.ValueString ?? node.ChildNodes[1].Term.Name) is { } op
                && (op.Equals("And", StringComparison.OrdinalIgnoreCase) || op.Equals("Or", StringComparison.OrdinalIgnoreCase)):
                CollectRecordReads(node.ChildNodes[0], calls);
                return;
        }
        foreach (var child in node.ChildNodes)
            CollectRecordReads(child, calls);
    }

    private static string EmitNode(ParseTreeNode node)
    {
        string name = node.Term.Name;

        // ── Transparent single-child passthrough ──────────────────────────────
        // atRef/hashRef end up with exactly one child too (the "@"/"#" prefix is
        // punctuation, stripped before this ever runs) but still need their own
        // Fields!X.Value wrapping below, not a bare passthrough of the identifier.
        // An arrayLit is excluded for the same reason: its brackets are punctuation, so a
        // one-element literal would otherwise collapse into that element and lose the fact
        // that it was ever a list.
        if (node.ChildNodes.Count == 1
            && name != CrystalFormulaGrammar.ArgListRule
            && name != CrystalFormulaGrammar.AtRefRule
            && name != CrystalFormulaGrammar.HashRefRule
            && name != CrystalFormulaGrammar.ArrayLitRule)
            return EmitNode(node.ChildNodes[0]);

        switch (name)
        {
            // ── Statement list: return only the last expression ────────────────
            case CrystalFormulaGrammar.StmtListRule:
                return EmitNode(node.ChildNodes[^1]);

            // ── Expressions ────────────────────────────────────────────────────
            case CrystalFormulaGrammar.ExprRule:
                return EmitExpr(node);

            // ── If/Then/Else ───────────────────────────────────────────────────
            // After MarkPunctuation removes If/Then/Else, children are:
            //   [cond, then]          (2 children)
            //   [cond, then, else]    (3 children)
            case CrystalFormulaGrammar.IfExprRule:
            {
                string cond  = EmitNode(node.ChildNodes[0]);
                string thenV = EmitNode(node.ChildNodes[1]);
                // Crystal gives an If with no Else the then-branch type's default when the
                // condition is false: False, 0 or "" (measured in the Crystal runtime). The
                // engine cannot use Nothing where a boolean or number is wanted ("Object must
                // implement IConvertible"), so the default is written out where the type
                // can be read from the branch; Nothing only where it cannot.
                string elseV = node.ChildNodes.Count >= 3
                    ? EmitNode(node.ChildNodes[2])
                    : TypedDefault(node.ChildNodes[1]);
                return $"IIf({cond}, {TypedByTheOtherBranches(thenV, [elseV])}, {elseV})";
            }

            // ── Select Case ────────────────────────────────────────────────────
            // After MarkPunctuation removes Select/Case/Default/:, children are:
            //   [disc, caseClauseList]           (2 children)
            //   [disc, caseClauseList, default]  (3 children)
            case CrystalFormulaGrammar.SelectExprRule:
                return EmitSelectCase(node);

            // ── Case clause list ───────────────────────────────────────────────
            case CrystalFormulaGrammar.CaseClauseListRule:
                return string.Join(", ", node.ChildNodes.Select(EmitNode));

            // ── Individual case clause ─────────────────────────────────────────
            // After MarkPunctuation removes Case/Is/Else/:
            //   [result]              → Case Else / Default
            //   [op, rhs, result]     → Case Is <op> rhs
            //   [caseValueList, result] → Case list
            case CrystalFormulaGrammar.CaseClauseRule:
                return EmitNode(node.ChildNodes[^1]);  // just the result; context built by EmitSelectCase

            // ── Case value list ────────────────────────────────────────────────
            case CrystalFormulaGrammar.CaseValueListRule:
                return string.Join(", ", node.ChildNodes.Select(EmitNode));

            // ── Range value: expr To expr (2 children after "To" is removed) ───
            case CrystalFormulaGrammar.CaseValueRule:
                return node.ChildNodes.Count == 2
                    ? $"{EmitNode(node.ChildNodes[0])} To {EmitNode(node.ChildNodes[1])}"
                    : EmitNode(node.ChildNodes[0]);

            // ── Function call ──────────────────────────────────────────────────
            // After MarkPunctuation removes (, ) → children: [id] or [id, argList]
            case CrystalFormulaGrammar.FuncCallRule:
                return EmitFuncCall(node);

            // ── Argument list ──────────────────────────────────────────────────
            case CrystalFormulaGrammar.ArgListRule:
                return string.Join(", ", node.ChildNodes.Select(EmitNode));

            // ── Array literal ──────────────────────────────────────────────────
            // Reached only for a literal no enclosing construct consumed — Join's is
            // rewritten into a concatenation in EmitFuncCall before this runs. RDL has
            // no array type to emit, so the elements are spread as the comma-separated
            // list they already are, which is what a function documented as taking "an
            // array" (Maximum([1,2,3])) means once there are no arrays.
            case CrystalFormulaGrammar.ArrayLitRule:
                return string.Join(", ", GetArrayElements(node).Select(EmitNode));

            case CrystalFormulaGrammar.ArrayElemsRule:
                return string.Join(", ", node.ChildNodes.Select(EmitNode));

            // ── Terminals ──────────────────────────────────────────────────────
            case CrystalFormulaGrammar.NumberTerm:
                return node.Token.ValueString;

            case CrystalFormulaGrammar.StringDqTerm:
            case CrystalFormulaGrammar.StringSqTerm:
                return $"\"{EscapeVb(node.Token.Value?.ToString() ?? "")}\"";

            case CrystalFormulaGrammar.DateLitTerm:
                return node.Token.ValueString;

            case CrystalFormulaGrammar.FieldRefTerm:
                return EmitFieldRef(node.Token.ValueString);

            case CrystalFormulaGrammar.IdentTerm:
                return EmitIdent(node.Token.ValueString);

            // ── Bare (unbracketed) references ───────────────────────────────────
            // Table.Column -> Fields!Column.Value, the table naming the field only where the
            // column has one of its own, as EmitFieldRef does for the braced {Table.Column}.
            case CrystalFormulaGrammar.DottedRefRule:
            {
                string columnName = node.ChildNodes[^1].Token?.ValueString ?? "";
                string? tableName = node.ChildNodes.Count > 1 ? node.ChildNodes[^2].Token?.ValueString : null;
                return $"Fields!{FormulaTranspiler.ColumnFieldName(columnName, tableName)}.Value";
            }

            // @FormulaName -> Fields!FormulaName.Value, same as braced {@FormulaName}.
            case CrystalFormulaGrammar.AtRefRule:
            {
                string atName = node.ChildNodes[0].Token?.ValueString ?? "";
                return $"Fields!{FormulaTranspiler.MarkedFieldName('@', atName)}.Value";
            }

            // #RunningTotalName -> Fields!RunningTotalName.Value (running totals are
            // emitted as DataSet Fields too — see RdlConverter.WriteDataSets).
            case CrystalFormulaGrammar.HashRefRule:
            {
                string hashName = node.ChildNodes[0].Token?.ValueString ?? "";
                return $"Fields!{FormulaTranspiler.MarkedFieldName('#', hashName)}.Value";
            }

            // ── String slicing ───────────────────────────────────────────────────
            // Crystal's postfix "[n]" / "[n To m]" (1-based, inclusive) on a string
            // value. After MarkPunctuation removes [, ], To, children are:
            //   [base, index]        -> single character
            //   [base, from, to]     -> substring
            // VB.NET's Mid(str, start, length) uses the same 1-based start, so this
            // maps directly rather than needing any index-shifting.
            case CrystalFormulaGrammar.SliceExprRule:
            {
                string baseExpr = EmitNode(node.ChildNodes[0]);
                if (node.ChildNodes.Count == 2)
                {
                    string index = EmitNode(node.ChildNodes[1]);
                    // Subscripting an *array* selects an element, not a character. Crystal's
                    // Split returns an array, so "Split({x}, "-")[2]" means the second
                    // field — Mid would take the second character of it instead. The engine
                    // has no array indexing, so the pair collapses into one call.
                    if (baseExpr.StartsWith("Split(", StringComparison.OrdinalIgnoreCase)
                        && baseExpr.EndsWith(")", StringComparison.Ordinal))
                        return $"SplitPart({baseExpr[6..^1]}, {index})";
                    return CharactersFrom(baseExpr, node.ChildNodes[1], node.ChildNodes[1]);
                }
                return CharactersFrom(baseExpr, node.ChildNodes[1], node.ChildNodes[2]);
            }

            // Crystal's array-literal indexing, ["Sun","Mon",...][Weekday({X.Date})] —
            // the RDL engine's Choose(index, choice1, choice2, ...) is 1-based (confirmed
            // by reading FunctionChoose.cs directly: index 1 selects the first choice
            // argument), matching Crystal's own array-literal indexing exactly, and
            // Weekday() already returns 1=Sunday..7=Saturday, the same convention — no
            // index adjustment needed in either direction.
            case CrystalFormulaGrammar.ArrayIndexExprRule:
            {
                string idx = EmitNode(node.ChildNodes[1]);
                var elems = GetArrayElements(node.ChildNodes[0]).Select(EmitNode);
                return $"Choose({idx}, {string.Join(", ", elems)})";
            }

            // Boolean/null keyword literals
            case "True":  return "True";
            case "False": return "False";
            case "Null":  return "Nothing";

            // ── Fallback: concatenate children ────────────────────────────────
            default:
                if (node.Token != null)
                    return node.Token.ValueString;
                return string.Join(" ", node.ChildNodes.Select(EmitNode));
        }
    }

    // ── String subscripts ─────────────────────────────────────────────────────

    /// <summary>
    /// Crystal's x[from To to]: the characters from one position to another, both counted, the
    /// first being 1. A negative position counts back from the end, -1 being the last character;
    /// an end past the last character stops there; a start past it gives nothing; and ends the
    /// wrong way round are taken the right way round. Of "abcde", [1 To -1] is all of it,
    /// [-3 To -2] "cd", [3 To 9] "cde" and [4 To 2] "bcd". So a name taken up to a word it does
    /// not hold, x[1 To InStr(x, " and ") - 1], is the whole name, where Mid was asked for a
    /// length of -1, failed, and left the field blank.
    ///
    /// There is no position 0, nor one further back than the first character: Crystal stops the
    /// report there with an error. Here the subscript gives no characters, so that the rest of
    /// the formula and of the report still prints.
    /// </summary>
    private static string CharactersFrom(string x, ParseTreeNode from, ParseTreeNode to)
    {
        int? first = WholeNumber(from), last = WholeNumber(to);
        if (first == 0 || last == 0) return "\"\"";
        if (first > 0 && last > 0)
            return $"Mid({x}, {Math.Min(first.Value, last.Value)}, {Math.Abs(last.Value - first.Value) + 1})";

        string a = EmitNode(from), b = EmitNode(to);
        // Positions counted from the start and the right way round, whatever the data holds.
        bool single = ReferenceEquals(from, to);
        if (single && IsPositive(from))
            return $"Mid({x}, {a}, 1)";
        if (!single && (first == 1 && IsNeverNegative(to) || IsPositive(from) && IsLaterThan(to, from)))
            return $"Mid({x}, {a}, ({b}) - ({a}) + 1)";

        // From the first character: up to the last, or as far as the other end says.
        if (first == 1 && last == -1) return $"Mid({x}, 1)";
        if (first == 1)
            return last < 0 ? $"Left({x}, Math.Max(0, CInt(Len({x}) - {-last - 1})))"
                : $"Left({x}, IIf({b} < 0, Math.Max(0, CInt(Len({x}) + 1 + {b})), {b}))";

        string start = PositionFromStart(x, from, a), end = PositionFromStart(x, to, b);
        var inside = new[] { (from, start), (to, end) }.Where(p => !IsPositive(p.Item1))
            .Select(p => $"({p.Item2} < 1)").Distinct().ToList();
        string test = inside.Count > 1 ? $"({string.Join(" Or ", inside)})" : inside[0];
        return single ? $"IIf({test}, \"\", Mid({x}, {start}, 1))"
            : $"IIf({test}, \"\", Mid({x}, IIf({start} < {end}, {start}, {end}), Abs({end} - {start}) + 1))";
    }

    // A subscript's position counted from the first character.
    private static string PositionFromStart(string x, ParseTreeNode position, string emitted) =>
        WholeNumber(position) is < 0 and var back ? $"(Len({x}) - {-back - 1})"
        : IsNeverNegative(position) ? emitted
        : $"IIf({emitted} < 0, CInt(Len({x}) + 1 + {emitted}), {emitted})";

    private static ParseTreeNode Unwrapped(ParseTreeNode node)
    {
        while (node.ChildNodes.Count == 1 && node.Token is null
               && node.Term.Name is not (CrystalFormulaGrammar.AtRefRule or CrystalFormulaGrammar.HashRefRule))
            node = node.ChildNodes[0];
        return node;
    }

    // A whole number written out, with a minus sign or not; null for anything else.
    private static int? WholeNumber(ParseTreeNode node)
    {
        node = Unwrapped(node);
        if (node.Term.Name == CrystalFormulaGrammar.NumberTerm)
            return int.TryParse(node.Token.ValueString, out int n) ? n : null;
        return node.Term.Name == CrystalFormulaGrammar.ExprRule && node.ChildNodes.Count == 2
            && (node.ChildNodes[0].Token?.ValueString ?? node.ChildNodes[0].Term.Name) == "-"
            ? -WholeNumber(node.ChildNodes[1]) : null;
    }

    // Whether a position is one of the text's length or a place found in it, which is 0 or
    // more, or a formula that is no more than that, or such a value and a number added.
    private static bool IsNeverNegative(ParseTreeNode node)
    {
        node = Unwrapped(node);
        if (WholeNumber(node) is int n) return n >= 0;
        if (Shifted(node) is var (value, by)) return by >= 0 && IsNeverNegative(value);
        return node.Term.Name switch
        {
            CrystalFormulaGrammar.FuncCallRule => NeverNegativeFunctions.Contains(node.ChildNodes[0].Token?.ValueString ?? ""),
            CrystalFormulaGrammar.FieldRefTerm => node.Token.ValueString.TrimStart('{').TrimEnd('}').Trim() is { } name
                && name.StartsWith('@') && FormulaTranspiler.FormulaTextOf?.Invoke(name[1..]) is { } text
                && FormulaTranspiler.IsOneCall(text, NeverNegativeFunctions),
            _ => false,
        };
    }

    private static readonly HashSet<string> NeverNegativeFunctions = new(StringComparer.OrdinalIgnoreCase)
        { "InStr", "InStrRev", "Len", "Length" };

    private static bool IsPositive(ParseTreeNode node) =>
        WholeNumber(node) > 0 || Shifted(node) is var (value, by) && by > 0 && IsNeverNegative(value);

    // Whether one position is another with a number added to it.
    private static bool IsLaterThan(ParseTreeNode node, ParseTreeNode other)
    {
        var (value, by) = Shifted(node) ?? (node, 0);
        var (otherValue, otherBy) = Shifted(other) ?? (other, 0);
        return by >= otherBy && EmitNode(value) == EmitNode(otherValue);
    }

    // "v + 2" as v and 2, "v - 1" as v and -1; null for anything else.
    private static (ParseTreeNode Value, int By)? Shifted(ParseTreeNode node)
    {
        node = Unwrapped(node);
        if (node.Term.Name != CrystalFormulaGrammar.ExprRule || node.ChildNodes.Count != 3
            || WholeNumber(node.ChildNodes[2]) is not int by)
            return null;
        return (node.ChildNodes[1].Token?.ValueString ?? node.ChildNodes[1].Term.Name) switch
        {
            "+" => (node.ChildNodes[0], by),
            "-" => (node.ChildNodes[0], -by),
            _ => null,
        };
    }

    // ── Expression dispatch ───────────────────────────────────────────────────

    private static string EmitExpr(ParseTreeNode node)
    {
        int n = node.ChildNodes.Count;

        // Binary:  left op right  (3 children, middle is operator terminal)
        if (n == 3)
        {
            var mid = node.ChildNodes[1];
            string opStr = (mid.Token?.ValueString ?? mid.Term.Name).ToUpper();

            // In-expression: left "In" caseValueList (set membership), or left "In" expr
            // (Crystal's string-containment form, {X} in "USA" — substring test).
            if (opStr == "IN")
            {
                if (node.ChildNodes[2].Term.Name == CrystalFormulaGrammar.CaseValueListRule)
                    return EmitInExpr(node.ChildNodes[0], node.ChildNodes[2]);
                return $"(InStr({CaseFolded(node.ChildNodes[2], EmitNode(node.ChildNodes[2]))}, "
                       + $"{CaseFolded(node.ChildNodes[0], EmitNode(node.ChildNodes[0]))}) > 0)";
            }

            string left  = EmitNode(node.ChildNodes[0]);
            string op    = NormalizeOp(mid.Token?.ValueString ?? mid.Term.Name);
            string right = EmitNode(node.ChildNodes[2]);

            // Crystal's \ and Mod round each operand to a whole number, half away from zero,
            // before dividing: 7.5 Mod 2 is 0 and 7 \ 2.5 is 2. The engine's Mod takes its
            // operands as they are and its \ rounds them half to even, so round them here;
            // on whole numbers both then agree with Crystal, the quotient truncated and the
            // remainder taking the dividend's sign.
            if (opStr is "\\" or "MOD")
                return $"({RoundHalfAwayFromZero(left, "0")} {op} {RoundHalfAwayFromZero(right, "0")})";

            if (opStr is "+" or "-" && DateArithmetic(node.ChildNodes[0], opStr, node.ChildNodes[2], left, right) is { } dated)
                return dated;

            // Crystal compares strings as if the shorter were padded with spaces: "ab" = "ab   "
            // and "" = " " are true, and "a" < "a " is not. So a comparison with a string on
            // either side ignores trailing spaces: a literal loses its own here, anything else
            // is trimmed as it runs. A blank parameter tested with Mid({?Code}, 1, 1) <> " "
            // was unequal, and what that hides was hidden.
            bool strings = IsRelOp(op)
                && (InferKind(node.ChildNodes[0]) == ValueKind.String || InferKind(node.ChildNodes[2]) == ValueKind.String);
            if (strings)
            {
                left = TrailingSpacesOff(node.ChildNodes[0], left);
                right = TrailingSpacesOff(node.ChildNodes[2], right);
            }

            // A field tested against the empty string: Crystal takes a null field as '' there,
            // so {Lines.ItemCode} = '' is true for an item line with no code, and the item
            // band of boyum__ServiceContract is hidden on every row that has none. The engine
            // compares Nothing with "" as unequal, so each such row printed as a blank band.
            if (op is "=" or "<>" && (IsEmptyStringLiteral(right) ? left : IsEmptyStringLiteral(left) ? right : null) is { } field
                && FieldValueRef.IsMatch(field))
                return op == "="
                    ? $"(IsNothing({field}) Or RTrim({field}) = \"\")"
                    : $"(Not IsNothing({field}) And RTrim({field}) <> \"\")";

            if (strings)
            {
                if (!EndsTrimmed(node.ChildNodes[0])) left = $"RTrim({left})";
                if (!EndsTrimmed(node.ChildNodes[2])) right = $"RTrim({right})";
            }

            if ((strings || opStr == "LIKE") && !Caseless(node.ChildNodes[0], left) && !Caseless(node.ChildNodes[2], right))
            {
                left = CaseFolded(node.ChildNodes[0], left);
                right = CaseFolded(node.ChildNodes[2], right);
            }

            // Two Chr calls joined: the engine's Chr gives a single character, and its + adds
            // two of those as numbers, which fails. An address block ending in a blank line and
            // a telephone number, Chr(10) + Chr(10) + {T.Phone}, printed nothing at all.
            if (op == "+" && IsCharacter(node.ChildNodes[0]) && IsCharacter(node.ChildNodes[2]))
                op = "&";

            return $"({left} {op} {right})";
        }

        // Bare range test: left "In" lo hi  (4 children) — Crystal's {X} in A to B,
        // equivalent to (X >= A And X <= B). "To" is grammar punctuation (MarkPunctuation
        // strips it from the tree, confirmed by inspection), so this rule's real shape is
        // 4 children, not 5 as the grammar's "+To+" text might suggest -- distinguished
        // from the 3-child "In" forms above purely by count, and verified via --parsetest
        // (a first attempt assuming 5 children silently fell through to the default
        // space-joined fallback below, producing visibly wrong output with "to" missing
        // entirely -- caught before this went further, not shipped on the first guess).
        if (n == 4)
        {
            string rangeLeft = EmitNode(node.ChildNodes[0]);
            string rangeLo   = EmitNode(node.ChildNodes[2]);
            string rangeHi   = EmitNode(node.ChildNodes[3]);
            if (ComparesStrings(node.ChildNodes[0], [node.ChildNodes[2], node.ChildNodes[3]]))
            {
                rangeLeft = CaseFolded(node.ChildNodes[0], rangeLeft);
                rangeLo   = CaseFolded(node.ChildNodes[2], rangeLo);
                rangeHi   = CaseFolded(node.ChildNodes[3], rangeHi);
            }
            return $"(({rangeLeft} >= {rangeLo}) And ({rangeLeft} <= {rangeHi}))";
        }

        // Unary:  op operand  (2 children, first is operator keyword/symbol)
        if (n == 2)
        {
            var opToken = node.ChildNodes[0];
            string opStr = (opToken.Token?.ValueString ?? opToken.Term.Name).ToUpper();
            string operand = EmitNode(node.ChildNodes[1]);

            if (opStr == "NOT") return $"Not ({operand})";
            if (opStr == "-")   return $"(-{operand})";
            return operand;  // unary + is a no-op
        }

        // Transparent
        if (n == 1) return EmitNode(node.ChildNodes[0]);

        return string.Join(" ", node.ChildNodes.Select(EmitNode));
    }

    // Whether a node is a call of Chr or ChrW, alone or in brackets.
    private static bool IsCharacter(ParseTreeNode node)
    {
        while (node.ChildNodes.Count == 1)
            node = node.ChildNodes[0];
        return node.Term.Name == CrystalFormulaGrammar.FuncCallRule
            && (node.ChildNodes[0].Token?.ValueString ?? "") is { } name
            && (name.Equals("Chr", StringComparison.OrdinalIgnoreCase) || name.Equals("ChrW", StringComparison.OrdinalIgnoreCase));
    }

    // A date plus or minus a number is the date that many days on or back: Crystal prints a
    // notice's date of 19 November 2024 plus 60 as January 18, 2025. The engine cannot add a
    // number to a date, and the field printed blank, so it is written as DateAdd. A number
    // plus a date is the same; a date minus a date stays a number of days.
    private static string? DateArithmetic(ParseTreeNode leftNode, string op, ParseTreeNode rightNode,
        string left, string right)
    {
        if (IsDate(leftNode) && InferKind(rightNode) == ValueKind.Number)
            return $"DateAdd(\"d\", {(op == "-" ? $"-({right})" : right)}, {left})";
        if (op == "+" && IsDate(rightNode) && InferKind(leftNode) == ValueKind.Number)
            return $"DateAdd(\"d\", {left}, {right})";
        return null;
    }

    private static readonly HashSet<string> DateFunctions = new(StringComparer.OrdinalIgnoreCase)
        { "CurrentDate", "CurrentDateTime", "Date", "DateTime", "CDate", "CDateTime", "DateSerial", "DateValue", "DateAdd" };

    // Whether a node is a date or a date and time: a field the report types so, or a call
    // that makes one.
    private static bool IsDate(ParseTreeNode node)
    {
        while (node.ChildNodes.Count == 1 && node.Term.Name == CrystalFormulaGrammar.ExprRule)
            node = node.ChildNodes[0];
        return node.Term.Name switch
        {
            CrystalFormulaGrammar.FieldRefTerm => FormulaTranspiler.DateReference is { } date
                && date(node.Token.ValueString.Trim().TrimStart('{').TrimEnd('}').Trim()),
            CrystalFormulaGrammar.FuncCallRule => DateFunctions.Contains(node.ChildNodes[0].Token?.ValueString ?? ""),
            _ => false,
        };
    }

    // Where the report's "Database Server is Case-Insensitive" option is on (it is in nearly
    // every report), Crystal compares strings without regard to case: "i" <> "I" is false, and
    // so are "abc" < "ABC" and "abc" in ["ABC"]. It does so in =, <>, <, >, <=, >=, Like, In and
    // Select Case alike, for literals as well as database values. InStr, Replace and StrComp
    // keep their own default, which heeds case. So each side of a string comparison is put in
    // upper case: a literal as it is written, anything else as it runs.
    private static string CaseFolded(ParseTreeNode node, string emitted)
    {
        if (!FormulaTranspiler.CaseInsensitiveStrings) return emitted;
        if (IsStringLiteral(node) && emitted.Length >= 2 && emitted[0] == '"' && emitted[^1] == '"')
            return emitted.ToUpperInvariant();
        return emitted.StartsWith("UCase(", StringComparison.Ordinal) || emitted.StartsWith("RTrim(UCase(", StringComparison.Ordinal)
            ? emitted
            : $"UCase({emitted})";
    }

    // A string literal with no letters ("1", "-"): case cannot change a comparison with it.
    private static bool Caseless(ParseTreeNode node, string emitted)
        => IsStringLiteral(node) && emitted.ToUpperInvariant() == emitted.ToLowerInvariant();

    // Whether a value tested against a list, a range or in a Select Case is a string, so that
    // case does not count: it is, or one of the values it is tested against is, and not every
    // one of those is a literal with no letters.
    private static bool ComparesStrings(ParseTreeNode disc, IEnumerable<ParseTreeNode> values)
    {
        if (!FormulaTranspiler.CaseInsensitiveStrings) return false;
        var tested = values.SelectMany(v => v.Term.Name == CrystalFormulaGrammar.CaseValueRule ? v.ChildNodes : [v]).ToList();
        return (InferKind(disc) == ValueKind.String || tested.Any(v => InferKind(v) == ValueKind.String))
               && !tested.All(v => Caseless(v, EmitNode(v)));
    }

    private static bool IsEmptyStringLiteral(string emitted) => emitted == "\"\"";

    private static bool IsStringLiteral(ParseTreeNode node)
    {
        while (node.ChildNodes.Count == 1 && node.Token is null) node = node.ChildNodes[0];
        return node.Term.Name is CrystalFormulaGrammar.StringDqTerm or CrystalFormulaGrammar.StringSqTerm;
    }

    // A literal (trimmed as it is emitted), or a call that already trims its end.
    private static bool EndsTrimmed(ParseTreeNode node)
    {
        while (node.ChildNodes.Count == 1 && node.Token is null) node = node.ChildNodes[0];
        return IsStringLiteral(node)
            || node.Term.Name == CrystalFormulaGrammar.FuncCallRule
               && (node.ChildNodes[0].Token?.ValueString ?? "") is { } name
               && (name.Equals("Trim", StringComparison.OrdinalIgnoreCase) || name.Equals("RTrim", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("TrimRight", StringComparison.OrdinalIgnoreCase));
    }

    // A string literal as emitted ("ab  ") without its trailing spaces ("ab"); anything else as it is.
    private static string TrailingSpacesOff(ParseTreeNode node, string emitted) =>
        IsStringLiteral(node) && emitted.Length >= 2 && emitted[0] == '"' && emitted[^1] == '"'
            ? "\"" + emitted[1..^1].TrimEnd(' ') + "\""
            : emitted;

    private static readonly System.Text.RegularExpressions.Regex FieldValueRef =
        new(@"^Fields![A-Za-z_][A-Za-z0-9_]*\.Value$");

    // ── Select Case → Switch() ───────────────────────────────────────────────

    private static string EmitSelectCase(ParseTreeNode node)
    {
        // children: [disc, caseClauseList] or [disc, caseClauseList, defaultExpr]
        string disc = EmitNode(node.ChildNodes[0]);
        var clauseList = node.ChildNodes[1];
        ParseTreeNode? defaultExpr = node.ChildNodes.Count >= 3 ? node.ChildNodes[2] : null;

        var pairs = new List<(string Cond, string Value)>();

        // The values the cases test against: a "Case Is op v" clause's v, a list clause's list.
        var tested = clauseList.ChildNodes.Where(c => c.ChildNodes.Count >= 2)
            .SelectMany(c => c.ChildNodes.Count == 3 && c.ChildNodes[0].Token != null ? [c.ChildNodes[1]]
                : c.ChildNodes[0].Term.Name == CrystalFormulaGrammar.CaseValueListRule ? c.ChildNodes[0].ChildNodes
                : [c.ChildNodes[0]]);
        bool fold = ComparesStrings(node.ChildNodes[0], tested);
        if (fold) disc = CaseFolded(node.ChildNodes[0], disc);
        string Value(ParseTreeNode v) => fold ? CaseFolded(v, EmitNode(v)) : EmitNode(v);

        foreach (var clause in clauseList.ChildNodes)
        {
            // After MarkPunctuation removes Case/Is/Else/:, clause children:
            //   Case Else    → [result]
            //   Case Is op v → [op-token, rhs-expr, result-expr]
            //   Case list    → [caseValueList, result-expr]
            int cn = clause.ChildNodes.Count;

            if (cn == 1)
            {
                // Case Else / Default in list form — treat as default
                pairs.Add(("True", EmitNode(clause.ChildNodes[0])));
            }
            else if (cn == 3 && clause.ChildNodes[0].Token != null
                              && IsRelOp(clause.ChildNodes[0].Token.ValueString))
            {
                // Case Is <op> val : result — e.g. "Case Is < 100 : ..."
                string op   = NormalizeOp(clause.ChildNodes[0].Token.ValueString);
                string rhs  = Value(clause.ChildNodes[1]);
                string res  = EmitNode(clause.ChildNodes[2]);
                pairs.Add(($"({disc} {op} {rhs})", res));
            }
            else if (cn >= 2)
            {
                // Case valueList : result
                var valListNode = clause.ChildNodes[0];
                string result = EmitNode(clause.ChildNodes[^1]);
                string cond = BuildCaseCond(disc, valListNode, Value);
                pairs.Add((cond, result));
            }
        }

        if (defaultExpr != null)
        {
            pairs.Add(("True", EmitNode(defaultExpr)));
        }
        else if (clauseList.ChildNodes.Count > 0 && !Joined(pairs).Contains("True, "))
        {
            // No Default and no Case Else: Crystal returns the result type's default when
            // nothing matches, the same rule as an If with no Else. Left to the engine, a
            // Switch with no match is Nothing, which fails where a boolean or number is
            // wanted; written out only when the type can be read from the first result.
            string fallback = TypedDefault(clauseList.ChildNodes[0].ChildNodes[^1]);
            if (fallback != "Nothing")
                pairs.Add(("True", fallback));
        }

        if (pairs.Count > 0)
            pairs[0] = (pairs[0].Cond, TypedByTheOtherBranches(pairs[0].Value, pairs.Skip(1).Select(p => p.Value)));
        return $"Switch({Joined(pairs)})";

        static string Joined(List<(string Cond, string Value)> pairs)
            => string.Join(", ", pairs.Select(p => $"{p.Cond}, {p.Value}"));
    }

    // ── Result type of a branch, for the default Crystal gives a branch that is not taken ──

    private enum ValueKind { Unknown, Number, String, Boolean }

    private static readonly HashSet<string> NumberFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Round", "RoundUp", "Truncate", "Int", "Fix", "Abs", "Sgn", "Sqr", "Sqrt", "Exp", "Log", "Len", "Length",
        "Val", "ToNumber", "CDbl", "CInt", "CLng", "CDec", "Sum", "Count", "DistinctCount", "Average", "Maximum",
        "Minimum", "Remainder", "InStr", "InStrRev", "Year", "Month", "Day", "Hour", "Minute", "Second",
        "Weekday", "DayOfWeek", "DateDiff", "DatePart", "PageNumber", "TotalPageCount", "RecordNumber",
        "Sin", "Cos", "Tan", "Atn", "Pi", "Random", "Timer", "Rnd", "Level", "RowNumber", "CountRows"
    };

    private static readonly HashSet<string> StringFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ToText", "CStr", "Left", "Right", "Mid", "Trim", "LTrim", "RTrim", "TrimLeft", "TrimRight", "UCase",
        "LCase", "UpperCase", "LowerCase", "ProperCase", "StrConv", "Replace", "ReplaceAll", "Space", "Chr",
        "ChrW", "StrReverse", "ToWords", "Picture", "Join", "Format", "MonthName", "WeekdayName", "Rept",
        "ReplicateString", "StrDup", "Filter", "GroupName", "TotalPageCountText"
    };

    private static readonly HashSet<string> BooleanFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsNull", "HasValue", "IsNumeric", "IsDate", "IsNothing", "OnFirstRecord", "OnLastRecord", "Not"
    };

    private static readonly HashSet<string> BooleanOps = new(StringComparer.OrdinalIgnoreCase)
        { "=", "<>", "<", ">", "<=", ">=", "And", "Or", "Xor", "Eqv", "Imp", "Like", "In", "Not" };

    /// <summary>The literal Crystal returns for a branch of this node's type that is not taken.</summary>
    private static string TypedDefault(ParseTreeNode node) => InferKind(node) switch
    {
        ValueKind.Number => "0",
        ValueKind.String => "\"\"",
        ValueKind.Boolean => "False",
        _ => "Nothing"
    };

    /// <summary>
    /// The value that gives a conditional its type, written so the other branches keep theirs.
    /// Crystal's numbers are all doubles, but the engine reads a whole number written without
    /// a point as an Int32, and its IIf and Switch take their type from their first value and
    /// convert the others to it: IIf(x = 0, 0, a / b) rounded a / b to a whole number, and
    /// -853.75 printed -854.00. A whole number there is written as a double wherever another
    /// branch is not a whole number too.
    /// </summary>
    private static string TypedByTheOtherBranches(string first, IEnumerable<string> others)
        => WholeNumberLiteral.IsMatch(first)
           && others.Any(o => !WholeNumberLiteral.IsMatch(o) && o != "Nothing" && !o.StartsWith('"'))
            ? Regex.Replace(first, @"\d+", "$0.0")
            : first;

    private static readonly Regex WholeNumberLiteral = new(@"^\(?-?\d+\)?$");

    private static ValueKind InferKind(ParseTreeNode node)
    {
        string term = node.Term.Name;
        if (term == CrystalFormulaGrammar.NumberTerm) return ValueKind.Number;
        if (term == CrystalFormulaGrammar.StringDqTerm || term == CrystalFormulaGrammar.StringSqTerm) return ValueKind.String;
        if (term is "True" or "False") return ValueKind.Boolean;

        switch (term)
        {
            case CrystalFormulaGrammar.IfExprRule:
                return InferKind(node.ChildNodes[1]);
            case CrystalFormulaGrammar.SelectExprRule:
                return node.ChildNodes.Count >= 3 ? InferKind(node.ChildNodes[2])
                    : node.ChildNodes[1].ChildNodes.Count > 0 ? InferKind(node.ChildNodes[1].ChildNodes[0].ChildNodes[^1])
                    : ValueKind.Unknown;
            case CrystalFormulaGrammar.FuncCallRule:
            {
                string name = node.ChildNodes[0].Token?.ValueString ?? "";
                if (NumberFunctions.Contains(name)) return ValueKind.Number;
                if (StringFunctions.Contains(name)) return ValueKind.String;
                if (BooleanFunctions.Contains(name)) return ValueKind.Boolean;
                return ValueKind.Unknown;
            }
            case CrystalFormulaGrammar.SliceExprRule:
                return ValueKind.String;
            // A number field: If {T.Amount} > 0 Then {T.Amount} is 0 where the test fails, and
            // with Nothing there the engine's IIf failed converting it to the field's type, so
            // the formula printed blank and a sum over it failed.
            case CrystalFormulaGrammar.FieldRefTerm:
                return FormulaTranspiler.NumericReference is { } numeric
                       && numeric(node.Token.ValueString.Trim().TrimStart('{').TrimEnd('}').Trim())
                    ? ValueKind.Number : ValueKind.Unknown;
            // A name Crystal gives a number, PageNumber or crFloatingCurrencySymbol. A currency
            // symbol type of "if OnFirstRecord then crFloatingCurrencySymbol" is 0 on every
            // other record, crNoCurrencySymbol. A colour has no kind here: its default would be
            // no colour's name, and Nothing leaves the section without one.
            case CrystalFormulaGrammar.IdentTerm:
            {
                string name = node.Token.ValueString;
                if (NumberFunctions.Contains(name)
                    || BareIdentMap.TryGetValue(name, out var written) && WholeNumberLiteral.IsMatch(written))
                    return ValueKind.Number;
                return BooleanFunctions.Contains(name) ? ValueKind.Boolean : ValueKind.Unknown;
            }
            case CrystalFormulaGrammar.ExprRule:
                break;
            default:
                return ValueKind.Unknown;
        }

        int n = node.ChildNodes.Count;
        if (n == 1) return InferKind(node.ChildNodes[0]);
        if (n == 2)
        {
            string op = node.ChildNodes[0].Token?.ValueString ?? node.ChildNodes[0].Term.Name;
            if (op.Equals("Not", StringComparison.OrdinalIgnoreCase)) return ValueKind.Boolean;
            if (op is "-" or "+") return InferKind(node.ChildNodes[1]);
            return ValueKind.Unknown;
        }
        if (n >= 3)
        {
            string op = node.ChildNodes[1].Token?.ValueString ?? node.ChildNodes[1].Term.Name;
            if (BooleanOps.Contains(op)) return ValueKind.Boolean;
            if (op == "&") return ValueKind.String;
            // A date moved by a number of days is a date (see DateArithmetic).
            if (op == "+" && (IsDate(node.ChildNodes[0]) || IsDate(node.ChildNodes[2]))
                || op == "-" && IsDate(node.ChildNodes[0]) && !IsDate(node.ChildNodes[2]))
                return ValueKind.Unknown;
            if (op == "+")
            {
                var l = InferKind(node.ChildNodes[0]);
                var r = InferKind(node.ChildNodes[2]);
                if (l == ValueKind.String || r == ValueKind.String) return ValueKind.String;
                return l == ValueKind.Number || r == ValueKind.Number ? ValueKind.Number : ValueKind.Unknown;
            }
            if (op is "-" or "*" or "/" or "\\" or "^" or "%" || op.Equals("Mod", StringComparison.OrdinalIgnoreCase))
                return ValueKind.Number;
        }
        return ValueKind.Unknown;
    }

    private static string BuildCaseCond(string disc, ParseTreeNode valListNode, Func<ParseTreeNode, string> emit)
    {
        if (valListNode.Term.Name != CrystalFormulaGrammar.CaseValueListRule)
        {
            // Single value node — emit as equality
            return $"({disc} = {emit(valListNode)})";
        }

        var parts = new List<string>();
        foreach (var v in valListNode.ChildNodes)
        {
            if (v.Term.Name == CrystalFormulaGrammar.CaseValueRule)
            {
                if (v.ChildNodes.Count == 2)  // range: lo To hi
                {
                    string lo = emit(v.ChildNodes[0]);
                    string hi = emit(v.ChildNodes[1]);
                    parts.Add($"({disc} >= {lo} AndAlso {disc} <= {hi})");
                }
                else
                {
                    string val = emit(v.ChildNodes[0]);
                    parts.Add($"({disc} = {val})");
                }
            }
            else
            {
                parts.Add($"({disc} = {emit(v)})");
            }
        }
        return parts.Count == 1
            ? parts[0]
            : $"({string.Join(" OrElse ", parts)})";
    }

    // ── In-expression ─────────────────────────────────────────────────────────

    private static string EmitInExpr(ParseTreeNode leftNode, ParseTreeNode listNode)
    {
        string disc = EmitNode(leftNode);
        var parts = new List<string>();

        IEnumerable<ParseTreeNode> values =
            listNode.Term.Name == CrystalFormulaGrammar.CaseValueListRule
                ? listNode.ChildNodes
                : [listNode];
        bool fold = ComparesStrings(leftNode, values);
        if (fold) disc = CaseFolded(leftNode, disc);
        string Value(ParseTreeNode v) => fold ? CaseFolded(v, EmitNode(v)) : EmitNode(v);

        foreach (var v in values)
        {
            if (v.Term.Name == CrystalFormulaGrammar.CaseValueRule && v.ChildNodes.Count == 2)
            {
                string lo = Value(v.ChildNodes[0]);
                string hi = Value(v.ChildNodes[1]);
                parts.Add($"({disc} >= {lo} AndAlso {disc} <= {hi})");
            }
            else
            {
                string val = Value(v);
                parts.Add($"({disc} = {val})");
            }
        }

        return parts.Count == 0 ? "False"
             : parts.Count == 1 ? parts[0]
             : $"({string.Join(" OrElse ", parts)})";
    }

    // ── Function call ─────────────────────────────────────────────────────────

    private static string EmitFuncCall(ParseTreeNode node)
    {
        // Children after MarkPunctuation removes ( ): [id] or [id, argList]
        string funcName = node.ChildNodes[0].Token?.ValueString ?? "";

        // Crystal's HasValue({?p}) asks whether a parameter was answered. The engine has no
        // such function - it reached it verbatim and failed with "Function HasValue is not
        // known", which is fatal and loses the whole report. It is the negation of
        // IsNothing, so it needs wrapping rather than renaming.
        if (string.Equals(funcName, "HasValue", StringComparison.OrdinalIgnoreCase)
            && node.ChildNodes.Count > 1)
        {
            var hvArgs = GetArgNodes(node);
            if (hvArgs.Count == 1)
                return $"Not (IsNothing({EmitNode(hvArgs[0])}))";
        }

        // Where the report converts database nulls, Crystal's IsNull of a database field is
        // False: a null it holds, or one a record with no match across an outer join gives
        // it, reads as the type's default. Most fields read that default here too (see
        // RdlConverter.WriteDataSets), but a date stays null, so the test is answered here.
        // A picture has no default: IsNull of a column a database image shows is still True
        // where it holds none, and is the test below.
        if (FormulaTranspiler.ConvertDatabaseNulls
            && string.Equals(funcName, "IsNull", StringComparison.OrdinalIgnoreCase)
            && GetArgNodes(node) is { Count: 1 } isNullArgs && IsDatabaseFieldRef(isNullArgs[0])
            && !(FormulaTranspiler.NullKeepingColumns is { } keepNulls
                 && EmitNode(isNullArgs[0]) is var fieldRef
                 && fieldRef.StartsWith("Fields!", StringComparison.Ordinal) && fieldRef.EndsWith(".Value", StringComparison.Ordinal)
                 && keepNulls.Contains(fieldRef["Fields!".Length..^".Value".Length])))
            return "False";

        // The engine reads a null number as NaN, which its IsNothing does not take for a
        // null, so IsNull of a number field was never true. A comparison with Nothing takes
        // a null of any type, NaN among them.
        if (string.Equals(funcName, "IsNull", StringComparison.OrdinalIgnoreCase)
            && GetArgNodes(node) is { Count: 1 } nullArgs)
            return $"({EmitNode(nullArgs[0])} = Nothing)";

        // Crystal's Join(array, delimiter) concatenates an array's elements with the
        // delimiter between them. The engine has neither a Join function nor any array
        // type, so the only form with a translation is the one Crystal reports actually
        // write — a literal array — and that one is just the concatenation it stands for:
        // Join([a, b, c], " - ") → (a & " - " & b & " - " & c). A Join over a non-literal
        // (Join(Split(...), ",")) has no array to unroll and is left alone.
        if (string.Equals(funcName, "Join", StringComparison.OrdinalIgnoreCase))
        {
            var joinArgs = GetArgNodes(node);
            if (joinArgs.Count is 1 or 2
                && joinArgs[0].Term.Name == CrystalFormulaGrammar.ArrayLitRule)
            {
                var elems = GetArrayElements(joinArgs[0]).Select(EmitNode).ToList();
                // Crystal's one-argument Join concatenates with no separator.
                string sep = joinArgs.Count == 2 ? EmitNode(joinArgs[1]) : "\"\"";
                return elems.Count == 0 ? "\"\"" : $"({string.Join($" & {sep} & ", elems)})";
            }
        }

        // Crystal's Round(x [, places]) rounds half away from zero, and at the decimal digits
        // as written: Round(0.125, 2) is 0.13 and Round(1.005, 2) is 1.01. The engine's Round
        // rounds a double half to even (0.12, and 1.00 because 1.005 is just under in binary),
        // so round through the engine's decimal overload with MidpointRounding.AwayFromZero.
        // Negative places round to tens, hundreds, ...; the decimal overload takes none, so
        // scale down, round to a whole number and scale back up.
        if (string.Equals(funcName, "Round", StringComparison.OrdinalIgnoreCase))
        {
            var roundArgs = GetArgNodes(node);
            if (roundArgs.Count is 1 or 2)
            {
                string value = EmitNode(roundArgs[0]);
                string places = roundArgs.Count == 2 ? EmitNode(roundArgs[1]) : "0";
                var negative = Regex.Match(places, @"^\(?\s*-\s*(\d+)\s*\)?$");
                if (negative.Success && int.TryParse(negative.Groups[1].Value, out int tens) && tens is > 0 and <= 15)
                {
                    string scale = "1" + new string('0', tens);
                    return $"({RoundHalfAwayFromZero($"({value} / {scale})", "0")} * {scale})";
                }
                return RoundHalfAwayFromZero(value, places);
            }
        }

        if (FunctionMap.TryGetValue(funcName, out string? rdl))
            funcName = rdl;

        if (funcName.Contains('!'))  // Globals!PageNumber etc.
            return funcName;

        // Property-style mappings (e.g. Math.PI) must not be called as functions
        if (funcName.Contains('.') && !funcName.EndsWith(')'))
            return funcName;

        // Crystal's "Sum grouped by field" shorthand — =Sum({Orders.Amount},
        // {Customer.Name}) — passes the group-by field as the 2nd argument. This
        // engine's Sum/Count/etc. take a quoted scope, a DataSet or Grouping name, so
        // the field reference itself has no valid translation; where no grouping
        // stands for it, drop it and emit the unscoped 1-arg form instead of a scope
        // that would always fail to resolve.
        // The test is on the *emitted* argument rather than only the node shape: the
        // engine's rule is that a scope must be a constant, so any second argument that
        // comes out as a field reference is invalid however it was written, and shapes
        // TryGetPlainColumnName doesn't recognize otherwise reach the engine as
        // "Fields!X.Value function's scope must be a constant".
        //
        // Crystal also has a 3-arg form for the same shorthand — Sum({Orders.Amount},
        // {Orders.Date}, "daily") — adding a date-grouping interval ("daily", "weekly",
        // ...) as a 3rd argument. GetTwoArgNodes only matched exactly 2 args, so this
        // shape fell straight through to the naive emitter, which passed the group-by
        // field through unchanged as the RDL scope argument and hit the exact same
        // "scope must be a constant" error this guard exists to prevent. Same
        // reasoning applies regardless of the interval argument's presence: there is no
        // RDL translation for either the group-by field or the interval, so both are
        // dropped together.
        //
        // A real report's Sum(field, Val({X.StockAccount})) wraps the group-by field in
        // a function call, so the emitted argument starts with "Val(" rather than
        // "Fields!" and slipped past the check above — same underlying rule ("scope
        // must be a constant"), just not caught by name-shape matching. Generalized to
        // the actual rule instead of another specific shape: the *only* valid scope RDL
        // accepts is a quoted string literal (a DataSet name); anything else, wrapped or
        // bare, is invalid and gets dropped the same way.
        //
        // Crystal's summary over a group is that group's total for the record the formula is
        // evaluated on, wherever the formula prints, so when the report groups on the field
        // the summary names that group's grouping as its scope. Unscoped, a formula's
        // calculated field, which has no group around it, summed every record in the report.
        // A date interval groups otherwise than by value and keeps the unscoped form.
        if (ScopedAggregateFunctions.Contains(funcName) && GetArgNodes(node) is { Count: 2 or 3 } scopedArgs
            && !EmitNode(scopedArgs[1]).StartsWith('"'))
        {
            if (scopedArgs.Count == 2 && FormulaTranspiler.GroupingOnField is { } groupingOnField
                && FieldReferenceText(scopedArgs[1]) is { } groupField && groupingOnField(groupField) is { } grouping)
                return $"{funcName}({EmitNode(scopedArgs[0])}, \"{grouping}\")";
            return $"{funcName}({EmitNode(scopedArgs[0])})";
        }

        string args = node.ChildNodes.Count >= 2
            ? EmitNode(node.ChildNodes[1])
            : "";

        // Crystal's Date() is overloaded: Date(y,m,d) constructs (→ DateSerial, the
        // FunctionMap default) but Date(x) coerces a value to a date — a different VB
        // function entirely. Pick by arity, or the 1-arg form emits DateSerial(x), which
        // has no such overload and dies in reflection binding ("DateSerial is not known").
        if (funcName == "DateSerial" && GetArgCount(node) == 1)
            funcName = "CDate";

        // Crystal's DateTime(...) is overloaded too: one argument coerces (the engine's
        // CDateTime), three build a date, and six build a date and time. The engine has
        // only the one-argument form, so the others are built from DateSerial and DateAdd,
        // which it has. Seen in a public report's record selection, "{Order Date} in
        // DateTime(2001, 4, 9, 0, 0, 0) to DateTime(2002, 4, 9, 0, 0, 0)", which once the
        // range test parsed reached the engine as an unknown six-argument CDateTime.
        if (funcName == "CDateTime" && GetArgCount(node) is 3 or 6)
        {
            var a = GetArgNodes(node).Select(EmitNode).ToList();
            string date = $"DateSerial({a[0]}, {a[1]}, {a[2]})";
            return a.Count == 3
                ? date
                : $"DateAdd(\"s\", {a[5]}, DateAdd(\"n\", {a[4]}, DateAdd(\"h\", {a[3]}, {date})))";
        }

        // Crystal's NextIsNull({field}) and PreviousIsNull({field}) test whether there is a
        // next or previous record: past either end Crystal's Next and Previous are null. The
        // engine's Next and Previous return Nothing there too.
        if (funcName.Equals("NextIsNull", StringComparison.OrdinalIgnoreCase) && GetArgCount(node) == 1)
            return $"IsNothing(Next({EmitNode(GetArgNodes(node)[0])}))";
        if (funcName.Equals("PreviousIsNull", StringComparison.OrdinalIgnoreCase) && GetArgCount(node) == 1)
            return $"IsNothing(Previous({EmitNode(GetArgNodes(node)[0])}))";

        // Crystal's GroupName({field}) is "the current group's value for this group-by
        // field" — in a grouped RDL row context that is simply the field itself. There
        // is no engine function to call; unwrap to the argument. The 2-arg form adds a
        // date-grouping condition ("daily", "monthly", ...) — degrade to the field too.
        if (funcName.Equals("GroupName", StringComparison.OrdinalIgnoreCase) && GetArgCount(node) >= 1)
            return EmitNode(GetArgNodes(node)[0]);

        // Crystal indents hierarchical groups with HierarchyLevel(GroupingLevel({field})):
        // the inner call names the group and the outer one gives its depth, and the result
        // is multiplied out into a left margin. RDL has no hierarchical grouping to name,
        // but its Level() is the same quantity - the nesting depth of the current group -
        // so both collapse to it. The argument only identified the group and is dropped
        // with it; Level() reads the depth from the row it is evaluated on.
        if (funcName.Equals("HierarchyLevel", StringComparison.OrdinalIgnoreCase)
            || funcName.Equals("GroupingLevel", StringComparison.OrdinalIgnoreCase))
            return "Level()";

        // Crystal's NthLargest(N, field [, groupField]) is the Nth largest value in a
        // set. Every observed use is N = 1, which is exactly Max(field). The optional
        // third argument names the group to evaluate within: like Sum's above, it is the
        // largest in the current record's instance of that group, so where the report
        // groups on the field it is scoped to that group's grouping, and otherwise dropped.
        // Unscoped, a balance-forward statement printed the largest balance-forward figure
        // in the whole report on every account's statement. An N that isn't a literal 1
        // has no Max equivalent and is left alone deliberately — better to surface than to
        // silently report the wrong number.
        if (funcName.Equals("NthLargest", StringComparison.OrdinalIgnoreCase))
        {
            var nthArgs = GetArgNodes(node);
            if (nthArgs.Count == 3 && EmitNode(nthArgs[0]).Trim() == "1"
                && FormulaTranspiler.GroupingOnField is { } groupingOnField
                && FieldReferenceText(nthArgs[2]) is { } groupField && groupingOnField(groupField) is { } grouping)
                return $"Max({EmitNode(nthArgs[1])}, \"{grouping}\")";
            if (nthArgs.Count >= 2 && EmitNode(nthArgs[0]).Trim() == "1")
                return $"Max({EmitNode(nthArgs[1])})";
        }

        // Crystal's ProperCase(x) maps to VB's StrConv(x, conversion). The conversion is
        // emitted as VB's plain numeric constant (3 = proper case) — the VbStrConv enum
        // has no meaning to this engine's expression parser, which resolves bare dotted
        // names as identifiers and reports "VbStrConv.ProperCase is an unknown identifer".
        if (funcName == "StrConv" && GetArgCount(node) == 1)
            args = $"{args}, 3";

        // Crystal's own IIf(c, a, b) and Switch(c1, v1, c2, v2, ...) take their type from
        // their values as an If does (see TypedByTheOtherBranches).
        if (funcName.Equals("IIf", StringComparison.OrdinalIgnoreCase) && GetArgNodes(node) is { Count: 3 } iifArgs)
        {
            var a = iifArgs.Select(EmitNode).ToList();
            return $"{funcName}({a[0]}, {TypedByTheOtherBranches(a[1], [a[2]])}, {a[2]})";
        }
        if (funcName == "Switch" && GetArgNodes(node) is { Count: >= 4 } switchArgs && switchArgs.Count % 2 == 0)
        {
            var a = switchArgs.Select(EmitNode).ToList();
            a[1] = TypedByTheOtherBranches(a[1], a.Where((_, i) => i % 2 == 1).Skip(1));
            return $"Switch({string.Join(", ", a)})";
        }

        // A slash in a date's picture prints as written in Crystal: ToText({date}, "MM/dd/yyyy")
        // is 03/11/2024 on any machine. In a .NET picture it stands for the machine's own date
        // separator, and a Canadian one printed 03-11-2024. Quoted, it is a slash.
        if ((funcName == "CStr" || funcName.Equals("Format", StringComparison.OrdinalIgnoreCase))
            && GetArgNodes(node) is { Count: >= 2 } textArgs
            && EmitNode(textArgs[1]) is ['"', .., '"'] picture && picture.IndexOfAny(['d', 'M', 'y']) >= 0)
        {
            var a = textArgs.Select(EmitNode).ToList();
            a[1] = Regex.Replace(picture, "'[^']*'|/", m => m.Value == "/" ? "'/'" : m.Value);
            return $"{funcName}({string.Join(", ", a)})";
        }

        return $"{funcName}({args})";
    }

    /// <summary>
    /// The argument nodes of a funcCall. A single argument is the argument node itself
    /// rather than an argList, so unwrapping that shape is needed everywhere arguments
    /// are inspected.
    /// </summary>
    private static IList<ParseTreeNode> GetArgNodes(ParseTreeNode funcCallNode)
    {
        if (funcCallNode.ChildNodes.Count < 2) return [];
        var argListNode = funcCallNode.ChildNodes[1];
        return argListNode.Term.Name == CrystalFormulaGrammar.ArgListRule
            ? argListNode.ChildNodes
            : [argListNode];
    }

    /// <summary>
    /// The element nodes of an arrayLit. Irony collapses a one-element list, so the
    /// literal's only child is the arrayElems list for two or more elements and the
    /// element itself for one — the same unwrapping argList needs.
    /// </summary>
    private static IList<ParseTreeNode> GetArrayElements(ParseTreeNode arrayLitNode)
    {
        if (arrayLitNode.ChildNodes.Count == 0) return [];
        var inner = arrayLitNode.ChildNodes[0];
        return inner.Term.Name == CrystalFormulaGrammar.ArrayElemsRule
            ? inner.ChildNodes
            : [inner];
    }

    private static int GetArgCount(ParseTreeNode funcCallNode)
        => GetArgNodes(funcCallNode).Count;

    /// <summary>
    /// Rounds <paramref name="value"/> to <paramref name="places"/> decimal places, half away
    /// from zero, as Crystal does. The engine's Round(decimal, places, mode) is the one overload
    /// that takes a MidpointRounding (1 = AwayFromZero); CDbl gives back the number type the
    /// rest of the expression expects.
    /// <para>
    /// A double such as 1.005 is really 1.00499999999999989..., so it must reach the decimal
    /// as the number it was written as. Up to .NET 10 CDec did that itself, keeping 15
    /// significant digits; from .NET 11 it converts the double exactly, and 1.005 would round
    /// to 1.00. So the decimal is first rounded to 15 significant digits here: the places
    /// that leaves are 14 less the value's power of ten, held to Round's 0 to 28. The tiny
    /// addend keeps the logarithm of zero finite.
    /// </para>
    /// </summary>
    private static string RoundHalfAwayFromZero(string value, string places)
    {
        string digits = $"Math.Min(28, Math.Max(0, 14 - CInt(Int(Math.Log10(Abs({value}) + 1E-300)))))";
        return $"CDbl(Round(Round(CDec({value}), {digits}), {places}, 1))";
    }

    private static (ParseTreeNode, ParseTreeNode)? GetTwoArgNodes(ParseTreeNode funcCallNode)
    {
        var args = GetArgNodes(funcCallNode);
        return args.Count == 2 ? (args[0], args[1]) : null;
    }

    // Extracts a bare column name from an argument node *without* emitting it as the
    // usual Fields!X.Value — needed to check for a group-scope match before deciding
    // whether this argument is a value or a Grouping-name reference. Returns null for
    // anything that isn't a plain column reference (parameter/formula/running-total
    // refs, expressions, literals, ...), which correctly leaves those to the normal
    // EmitNode path unchanged.
    private static string? TryGetPlainColumnName(ParseTreeNode node)
    {
        while (node.ChildNodes.Count == 1
               && node.Term.Name != CrystalFormulaGrammar.AtRefRule
               && node.Term.Name != CrystalFormulaGrammar.HashRefRule)
            node = node.ChildNodes[0];

        switch (node.Term.Name)
        {
            case CrystalFormulaGrammar.FieldRefTerm:
            {
                string inner = node.Token.ValueString.TrimStart('{').TrimEnd('}');
                if (inner.StartsWith('?') || inner.StartsWith('@')) return null;
                int dot = inner.LastIndexOf('.');
                return dot >= 0 ? inner[(dot + 1)..] : inner;
            }
            case CrystalFormulaGrammar.DottedRefRule:
                return node.ChildNodes[^1].Token?.ValueString;
            case CrystalFormulaGrammar.IdentTerm:
                return node.Token.ValueString;
            default:
                return null;
        }
    }

    // A field as the formula names it, {Table.Column} or {@Formula} without its braces, or
    // null for anything else.
    private static string? FieldReferenceText(ParseTreeNode node)
    {
        while (node.ChildNodes.Count == 1)
            node = node.ChildNodes[0];
        if (node.Term.Name != CrystalFormulaGrammar.FieldRefTerm) return null;
        string inner = node.Token.ValueString.Trim().TrimStart('{').TrimEnd('}').Trim();
        return inner.StartsWith('?') || inner.StartsWith('#') ? null : inner;
    }

    // Whether a node is a database field, {Table.Column}: not a parameter, formula, running
    // total or SQL expression.
    private static bool IsDatabaseFieldRef(ParseTreeNode node)
    {
        while (node.ChildNodes.Count == 1
               && node.Term.Name != CrystalFormulaGrammar.AtRefRule
               && node.Term.Name != CrystalFormulaGrammar.HashRefRule)
            node = node.ChildNodes[0];
        return node.Term.Name == CrystalFormulaGrammar.FieldRefTerm
            && node.Token.ValueString.TrimStart('{').TrimEnd('}') is { } inner
            && inner.Contains('.') && !"?@#%".Contains(inner[0]);
    }

    // ── Field references ──────────────────────────────────────────────────────

    private static string EmitFieldRef(string raw)
    {
        string inner = raw.TrimStart('{').TrimEnd('}');

        if (inner.StartsWith('?'))
            return $"Parameters!{FormulaTranspiler.SanitizeIdentifier(FormulaTranspiler.StripSapParamWrapper(inner[1..]))}.Value";

        if (inner.StartsWith('@'))
            return $"Fields!{FormulaTranspiler.MarkedFieldName(inner[0], inner[1..])}.Value";

        // {#RunningTotal} — the running-total marker was never stripped in the braced
        // form (bare #X and {@X} both were), so SanitizeIdentifier turned "#RTotal0"
        // into "_RTotal0" while the DataSet declares the field as "RTotal0".
        if (inner.StartsWith('#'))
            return $"Fields!{FormulaTranspiler.MarkedFieldName(inner[0], inner[1..])}.Value";

        // The table ends at the first full stop; a column's own name can hold more.
        int dot = inner.IndexOf('.');
        string fieldName = dot >= 0 ? inner[(dot + 1)..] : inner;
        return $"Fields!{FormulaTranspiler.ColumnFieldName(fieldName, dot >= 0 ? inner[..dot] : null)}.Value";
    }

    private static string EmitIdent(string name)
    {
        return BareIdentMap.TryGetValue(name, out string? mapped) ? mapped : name;
    }

    // ── Operator normalisation ────────────────────────────────────────────────

    private static string NormalizeOp(string op)
    {
        // VB.NET keyword operators must be title-cased
        if (VbKeywordOps.Contains(op))
            return char.ToUpper(op[0]) + op[1..].ToLower();
        return op;  // symbols stay as-is
    }

    private static bool IsRelOp(string s) =>
        s is "=" or "<>" or "<" or ">" or "<=" or ">=";

    private static string EscapeVb(string s) => s.Replace("\"", "\"\"");
}
