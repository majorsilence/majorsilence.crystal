using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model.Fields;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Tests for the Irony-based Crystal Reports formula language parser.
/// Each test exercises a specific grammar construct and verifies the RDL output.
/// </summary>
[TestFixture]
public class FormulaParserTests
{
    // Convenience helper: parse Crystal Syntax and return the RDL expression (without leading "=")
    private static string Parse(string formula)
    {
        var f = new FormulaField { FormulaText = formula, Syntax = FormulaSyntax.Crystal };
        string result = FormulaTranspiler.ToRdlExpression(f);
        // Strip leading "=" added by FormulaTranspiler
        return result.StartsWith('=') ? result[1..] : result;
    }

    // ── Grammar construction ───────────────────────────────────────────────────

    [Test]
    public void Grammar_HasNoConflicts()
    {
        var parser = CrystalFormulaParser.Instance;
        foreach (var e in parser.GrammarErrors)
            Console.WriteLine($"[Grammar] {e}");
        Assert.That(parser.GrammarErrors, Is.Empty,
            "Irony reported grammar errors/conflicts that will cause incorrect parse trees");
    }

    // ── Literals ───────────────────────────────────────────────────────────────

    [Test]
    public void Literal_Integer()
    {
        Assert.That(Parse("42"), Is.EqualTo("42"));
    }

    [Test]
    public void Literal_Decimal()
    {
        Assert.That(Parse("3.14"), Is.EqualTo("3.14"));
    }

    [Test]
    public void Literal_StringDoubleQuote()
    {
        Assert.That(Parse("\"hello\""), Is.EqualTo("\"hello\""));
    }

    [Test]
    public void Literal_StringSingleQuote()
    {
        // Single-quoted Crystal string → double-quoted RDL string
        Assert.That(Parse("'hello'"), Is.EqualTo("\"hello\""));
    }

    [Test]
    public void Literal_BooleanTrue()
    {
        Assert.That(Parse("True"), Is.EqualTo("True"));
    }

    [Test]
    public void Literal_BooleanFalse()
    {
        Assert.That(Parse("False"), Is.EqualTo("False"));
    }

    [Test]
    public void Literal_Null()
    {
        Assert.That(Parse("Null"), Is.EqualTo("Nothing"));
    }

    [Test]
    public void Literal_DateHash()
    {
        Assert.That(Parse("#2020-01-15#"), Is.EqualTo("#2020-01-15#"));
    }

    // ── Field references ───────────────────────────────────────────────────────

    [Test]
    public void FieldRef_TableDotField()
    {
        Assert.That(Parse("{Orders.Amount}"), Is.EqualTo("Fields!Amount.Value"));
    }

    [Test]
    public void FieldRef_BareField()
    {
        Assert.That(Parse("{CustomerName}"), Is.EqualTo("Fields!CustomerName.Value"));
    }

    [Test]
    public void FieldRef_Parameter()
    {
        Assert.That(Parse("{?StartDate}"), Is.EqualTo("Parameters!StartDate.Value"));
    }

    [Test]
    public void FieldRef_FormulaRef()
    {
        string result = Parse("{@GrandTotal}");
        Assert.That(result, Is.EqualTo("Fields!GrandTotal.Value"),
            "Inline formula field refs should emit Fields!Name.Value");
    }

    // ── Arithmetic ─────────────────────────────────────────────────────────────

    [Test]
    public void Arithmetic_Addition()
    {
        string r = Parse("{Orders.Price} + {Orders.Tax}");
        Assert.That(r, Does.Contain("Fields!Price.Value"));
        Assert.That(r, Does.Contain("Fields!Tax.Value"));
        Assert.That(r, Does.Contain("+"));
    }

    // ── Forms from the conversion-bug batch (PR #24), one test each ───────────

    [Test]
    public void InRange_IsABoundedComparison()
    {
        Assert.That(Parse("{Orders.Qty} in 1 to 10"),
            Is.EqualTo("((Fields!Qty.Value >= 1) And (Fields!Qty.Value <= 10))"));
    }

    [Test]
    public void ArrayLiteralIndex_BecomesChoose()
    {
        Assert.That(Parse("[\"Sun\", \"Mon\"][Weekday({Orders.Date})]"),
            Is.EqualTo("Choose(Weekday(Fields!Date.Value), \"Sun\", \"Mon\")"));
    }

    [Test]
    public void NextIsNull_BecomesIsNothingOfNext()
    {
        Assert.That(Parse("NextIsNull({Orders.Qty})"), Is.EqualTo("IsNothing(Next(Fields!Qty.Value))"));
    }

    [Test]
    public void PreviousIsNull_BecomesIsNothingOfPrevious()
    {
        Assert.That(Parse("PreviousIsNull({Orders.Qty})"), Is.EqualTo("IsNothing(Previous(Fields!Qty.Value))"));
    }

    // Written in any case, they reach the engine by the names it has.
    [TestCase("next({Orders.Qty})", "Next(Fields!Qty.Value)")]
    [TestCase("PREVIOUS({Orders.Qty})", "Previous(Fields!Qty.Value)")]
    public void NextAndPrevious_KeepTheirNames(string formula, string expected)
    {
        Assert.That(Parse(formula), Is.EqualTo(expected));
    }

    [Test]
    public void DayOfWeekConstants_AreVbsFirstDayOfWeekNumbers()
    {
        Assert.That(Parse("DatePart(\"ww\", {Orders.Date}, crMonday)"),
            Is.EqualTo("DatePart(\"ww\", Fields!Date.Value, 2)"));
        Assert.That(Parse("crSunday"), Is.EqualTo("1"));
        Assert.That(Parse("crSaturday"), Is.EqualTo("7"));
    }

    [Test]
    public void AnIntegerLiteralBeyondInt32_StillParsesThroughTheGrammar()
    {
        // The grammar fallback would leave the Crystal text as it was; the grammar
        // parenthesizes the sum, which is how this proves which path emitted it.
        Assert.That(Parse("CStr({Orders.Qty} + 10000000000)"), Is.EqualTo("CStr((Fields!Qty.Value + 10000000000))"));
    }

    // Once "in A to B" parses, a record selection built on DateTime(y, m, d, h, n, s)
    // reaches the engine, which has only the one-argument CDateTime.
    [Test]
    public void DateTimeConstructor_ByArity()
    {
        Assert.That(Parse("DateTime({Orders.Text})"), Is.EqualTo("CDateTime(Fields!Text.Value)"));
        Assert.That(Parse("DateTime(2001, 4, 9)"), Is.EqualTo("DateSerial(2001, 4, 9)"));
        Assert.That(Parse("DateTime(2001, 4, 9, 13, 30, 5)"),
            Is.EqualTo("DateAdd(\"s\", 5, DateAdd(\"n\", 30, DateAdd(\"h\", 13, DateSerial(2001, 4, 9))))"));
        Assert.That(Parse("{Orders.Date} in DateTime(2001, 4, 9, 0, 0, 0) to DateTime(2002, 4, 9, 0, 0, 0)"),
            Does.StartWith("((Fields!Date.Value >= DateAdd(").And.Not.Contain("CDateTime"));
    }

    [Test]
    public void AScopedAggregate_DropsAnyNonConstantScope_WhateverItsShape()
    {
        Assert.That(Parse("Sum({Orders.Amount}, {Orders.Date}, \"daily\")"), Is.EqualTo("Sum(Fields!Amount.Value)"));
        Assert.That(Parse("Sum({Orders.Amount}, Val({Orders.Acct}))"), Is.EqualTo("Sum(Fields!Amount.Value)"));
        Assert.That(Parse("Sum({Orders.Amount}, \"DataSet1\")"), Is.EqualTo("Sum(Fields!Amount.Value, \"DataSet1\")"),
            "a quoted scope is the one form the engine accepts, and stays");
    }

    [Test]
    public void Arithmetic_ComplexPrecedence()
    {
        // 2 + 3 * 4 should parse as 2 + (3 * 4)
        string r = Parse("2 + 3 * 4");
        Assert.That(r, Is.Not.Null);
        // Just verify it parses without error and contains the numbers
        Assert.That(r, Does.Contain("2"));
        Assert.That(r, Does.Contain("3"));
        Assert.That(r, Does.Contain("4"));
    }

    // Crystal gives an If with no Else, and a Select with no match, the result type's
    // default: False, 0 or "". Nothing only where the type cannot be read from the branch.
    [TestCase("If {Orders.Qty} = 1 Then True", "IIf((Fields!Qty.Value = 1), True, False)")]
    [TestCase("If {Orders.Qty} = 1 Then 5", "IIf((Fields!Qty.Value = 1), 5, 0)")]
    [TestCase("If {Orders.Qty} = 1 Then \"a\"", "IIf((Fields!Qty.Value = 1), \"a\", \"\")")]
    [TestCase("If {Orders.Qty} = 1 Then {Orders.Qty} > 2", "IIf((Fields!Qty.Value = 1), (Fields!Qty.Value > 2), False)")]
    [TestCase("If {Orders.Qty} = 1 Then ToText({Orders.Qty})", "IIf((Fields!Qty.Value = 1), CStr(Fields!Qty.Value), \"\")")]
    [TestCase("If {Orders.Qty} = 1 Then {Orders.Qty}", "IIf((Fields!Qty.Value = 1), Fields!Qty.Value, Nothing)")]
    [TestCase("If {Orders.Qty} = 1 Then 5 Else If {Orders.Qty} = 2 Then 6",
        "IIf((Fields!Qty.Value = 1), 5.0, IIf((Fields!Qty.Value = 2), 6, 0))")]
    [TestCase("If {Orders.Qty} = 1 Then crFloatingCurrencySymbol", "IIf((Fields!Qty.Value = 1), 2, 0)")]
    [TestCase("If {Orders.Qty} = 1 Then crBold", "IIf((Fields!Qty.Value = 1), 1, 0)")]
    [TestCase("If {Orders.Qty} = 1 Then PageNumber", "IIf((Fields!Qty.Value = 1), Globals!PageNumber, 0)")]
    [TestCase("If {Orders.Qty} = 1 Then OnFirstRecord", "IIf((Fields!Qty.Value = 1), (RowNumber(Nothing) = 1), False)")]
    [TestCase("Select {Orders.Qty} Case 1: crDottedLine", "Switch((Fields!Qty.Value = 1), 4, True, 0)")]
    [TestCase("If {Orders.Qty} = 1 Then crRed", "IIf((Fields!Qty.Value = 1), \"Red\", Nothing)")]
    public void IfWithoutElse_FallsBackToTheTypesDefault(string formula, string expected)
    {
        Assert.That(Parse(formula), Is.EqualTo(expected));
    }

    // Where the report says which fields are numbers, a number field's branch gets 0 too: with
    // Nothing the engine's IIf failed converting it to the field's type, and printed blank.
    [TestCase("If {Orders.Kind} = 'Fee' Then {Orders.Qty}", "=IIf((RTrim(Fields!Kind.Value) = \"Fee\"), Fields!Qty.Value, 0)")]
    [TestCase("If {Orders.Kind} = 'Fee' Then {@Charge}", "=IIf((RTrim(Fields!Kind.Value) = \"Fee\"), Fields!Charge.Value, 0)")]
    [TestCase("If {Orders.Kind} = 'Fee' Then {Orders.Kind}", "=IIf((RTrim(Fields!Kind.Value) = \"Fee\"), Fields!Kind.Value, Nothing)")]
    public void IfWithoutElse_OfANumberField_FallsBackToZero(string formula, string expected)
    {
        var numbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Orders.Qty", "@Charge" };
        string rdl = FormulaTranspiler.ToRdlExpression(new FormulaField { Name = "F", FormulaText = formula }, null, numbers.Contains);
        Assert.That(rdl, Is.EqualTo(expected));
    }

    // The engine's IIf and Switch take their type from their first value, and read a whole
    // number as an Int32: a 0 there rounded the other branches to whole numbers. Crystal's
    // numbers are all doubles, so the 0 is written as one; a conditional of whole numbers
    // only, or of a number and Nothing, is left as it was.
    [TestCase("if {T.B} = 0 then 0 else {T.A} / {T.B}", "IIf((Fields!B.Value = 0), 0.0, (Fields!A.Value / Fields!B.Value))")]
    [TestCase("if {T.B} = 0 then -1 else {T.A}", "IIf((Fields!B.Value = 0), -1.0, Fields!A.Value)")]
    [TestCase("IIf({T.B} = 0, 100, {T.A})", "IIf((Fields!B.Value = 0), 100.0, Fields!A.Value)")]
    [TestCase("select {T.B} case 0: 0 default: {T.A}", "Switch((Fields!B.Value = 0), 0.0, True, Fields!A.Value)")]
    [TestCase("if {T.B} = 0 then 0 else 1", "IIf((Fields!B.Value = 0), 0, 1)")]
    [TestCase("if {T.B} = 0 then 0.5 else {T.A}", "IIf((Fields!B.Value = 0), 0.5, Fields!A.Value)")]
    public void AWholeNumberFirstBranch_IsWrittenAsADouble(string formula, string expected)
    {
        Assert.That(Parse(formula), Is.EqualTo(expected));
    }

    [Test]
    public void SelectWithoutDefault_FallsBackToTheTypesDefault()
    {
        string r = Parse("Select {Orders.Qty} Case 1: \"one\" Case 2: \"two\"");
        Assert.That(r, Does.EndWith(", True, \"\")"));

        string unknown = Parse("Select {Orders.Qty} Case 1: {Orders.Name}");
        Assert.That(unknown, Does.Not.Contain("True, "), "no default is added when the type is not known");
    }

    [Test]
    public void Arithmetic_Modulo()
    {
        string r = Parse("{Orders.Qty} Mod 10");
        Assert.That(r, Does.Contain("Mod"));
    }

    [Test]
    public void Arithmetic_IntegerDivision()
    {
        string r = Parse("{Orders.Total} \\ 3");
        Assert.That(r, Does.Contain("\\"));
    }

    [Test]
    public void Arithmetic_Power()
    {
        string r = Parse("2 ^ 8");
        Assert.That(r, Does.Contain("^"));
    }

    // ── String concatenation ───────────────────────────────────────────────────

    [Test]
    public void String_Concat_Ampersand()
    {
        string r = Parse("{Customer.FirstName} & \" \" & {Customer.LastName}");
        Assert.That(r, Does.Contain("Fields!FirstName.Value"));
        Assert.That(r, Does.Contain("Fields!LastName.Value"));
        Assert.That(r, Does.Contain("&"));
    }

    [Test]
    public void String_Concat_SingleQuoteStrings()
    {
        string r = Parse("'Hello' & ' ' & 'World'");
        Assert.That(r, Does.Contain("\"Hello\""));
        Assert.That(r, Does.Contain("\"World\""));
    }

    // ── Comparison operators ───────────────────────────────────────────────────

    [Test]
    public void Compare_GreaterThan()
    {
        string r = Parse("{Orders.Amount} > 100");
        Assert.That(r, Does.Contain(">"));
    }

    [Test]
    public void Compare_NotEqual()
    {
        string r = Parse("{Orders.Status} <> 'Cancelled'");
        Assert.That(r, Does.Contain("<>"));
    }

    // ── Logical operators ──────────────────────────────────────────────────────

    [Test]
    public void Logical_AndOr()
    {
        string r = Parse("{Orders.Amount} > 100 And {Orders.Amount} < 1000");
        Assert.That(r, Does.Contain("And"));
    }

    [Test]
    public void Logical_Not()
    {
        string r = Parse("Not {Orders.IsCancelled}");
        Assert.That(r, Does.Contain("Not"));
    }

    // ── If/Then/Else ───────────────────────────────────────────────────────────

    [Test]
    public void If_ThenElse_SingleValue()
    {
        string r = Parse("If {Orders.Amount} > 1000 Then 'High' Else 'Low'");
        Assert.That(r, Does.Contain("IIf("));
        Assert.That(r, Does.Contain("\"High\""));
        Assert.That(r, Does.Contain("\"Low\""));
    }

    [Test]
    public void If_ThenOnly_EmitsNothing()
    {
        string r = Parse("If {Orders.Qty} > 0 Then {Orders.Qty}");
        Assert.That(r, Does.Contain("IIf("));
        Assert.That(r, Does.Contain("Nothing"));
    }

    [Test]
    public void If_Nested()
    {
        string r = Parse(
            "If {Orders.Amount} > 1000 Then 'Large' " +
            "Else If {Orders.Amount} > 100 Then 'Medium' " +
            "Else 'Small'");
        Assert.That(r, Does.Contain("IIf("));
    }

    [Test]
    public void If_WithFieldRef_ThenStringLiteral()
    {
        // From existing ConverterTests
        string r = Parse("If {Orders.Amount} > 1000 Then 'High' Else 'Low'");
        Assert.That(r, Does.Contain("IIf("));
        Assert.That(r, Does.Contain("Fields!Amount.Value"));
    }

    // ── Function calls ─────────────────────────────────────────────────────────

    [Test]
    public void FuncCall_ToText_MapsToStr()
    {
        string r = Parse("ToText({Orders.Amount}, 2)");
        Assert.That(r, Does.Contain("CStr("));
    }

    [Test]
    public void FuncCall_IsNull_IsAComparisonWithNothing()
    {
        // The engine reads a null number as NaN, which IsNothing does not take for a null
        // and a comparison with Nothing does.
        string r = Parse("IsNull({Customer.MiddleName})");
        Assert.That(r, Is.EqualTo("(Fields!MiddleName.Value = Nothing)"));
    }

    // HasValue is IsNothing's opposite, so it cannot be a plain rename in FunctionMap. It
    // used to reach the engine verbatim and fail with "Function HasValue is not known",
    // which is fatal and loses the whole report - two reports in the rpt-rs corpus did
    // exactly that.
    [Test]
    public void FuncCall_HasValue_BecomesNotIsNothing()
    {
        string r = Parse("HasValue({?Customer})");
        Assert.That(r, Does.Contain("IsNothing("));
        Assert.That(r, Does.Contain("Not "),
            "HasValue is the negation, not a synonym");
    }

    // Crystal's DayOfWeek is VB's Weekday, which the engine has; "DayOfWeek" it does not.
    [Test]
    public void FuncCall_DayOfWeek_MapsToWeekday()
    {
        string r = Parse("DayOfWeek({Customer.SinceDate})");
        Assert.That(r, Does.Contain("Weekday("));
        Assert.That(r, Does.Not.Contain("DayOfWeek"));
    }

    [Test]
    public void FuncCall_Len()
    {
        string r = Parse("Len({Customer.Name})");
        Assert.That(r, Does.Contain("Len("));
    }

    [Test]
    public void FuncCall_Mid()
    {
        string r = Parse("Mid({Customer.Name}, 1, 3)");
        Assert.That(r, Does.Contain("Mid("));
        Assert.That(r, Does.Contain("1"));
        Assert.That(r, Does.Contain("3"));
    }

    [Test]
    public void FuncCall_Round()
    {
        string r = Parse("Round({Orders.Amount}, 2)");
        Assert.That(r, Does.Contain("Round("));
    }

    [Test]
    public void FuncCall_Year()
    {
        string r = Parse("Year({Orders.OrderDate})");
        Assert.That(r, Does.Contain("Year("));
    }

    [Test]
    public void FuncCall_DateDiff()
    {
        string r = Parse("DateDiff('d', {Orders.OrderDate}, {Orders.ShipDate})");
        Assert.That(r, Does.Contain("DateDiff("));
    }

    [Test]
    public void FuncCall_Left_Right()
    {
        string r = Parse("Left({Customer.Name}, 5) & Right({Customer.Name}, 3)");
        Assert.That(r, Does.Contain("Left("));
        Assert.That(r, Does.Contain("Right("));
    }

    // ── Bare identifier mappings ───────────────────────────────────────────────

    [Test]
    public void BareIdent_CurrentDate_MapsToToday()
    {
        string r = Parse("CurrentDate");
        Assert.That(r, Does.Contain("Today"));
    }

    // ── Multi-statement (last value returned) ──────────────────────────────────

    [Test]
    public void MultiStmt_LocalVarDecl_IsReducedToItsValue()
    {
        // A Local variable is working space: the formula is the expression it computes, with
        // the variable replaced by what it holds (CrystalStatements).
        string r = Parse("Local NumberVar x := 5; x + 10");
        Assert.That(r, Does.Contain("5").And.Contain("10").And.Not.Contain("x").And.Not.Contain("NumberVar"));
    }

    [Test]
    public void MultiStmt_VariableFromAnEarlierEvaluation_FallsBackToEmptyString()
    {
        // A Global variable read before this formula writes it holds whatever an earlier
        // evaluation left, which no RDL expression can know. The transpiler returns "" so the
        // DataSet field remains valid rather than emitting Crystal syntax the engine rejects.
        string r = Parse("Global NumberVar x; x + 10");
        Assert.That(r, Is.EqualTo("\"\""),
            "Crystal variable-declaration formulas should emit empty string, not raw Crystal syntax");
    }

    // ── Select Case ────────────────────────────────────────────────────────────

    [Test]
    public void SelectCase_SimpleValues()
    {
        string r = Parse(
            "Select Case {Orders.Status} " +
            "Case 1 : 'Active' " +
            "Case 2 : 'Inactive' " +
            "Default : 'Unknown'");
        Assert.That(r, Does.Contain("Switch("));
        Assert.That(r, Does.Contain("\"Active\""));
        Assert.That(r, Does.Contain("\"Inactive\""));
    }

    // ── Basic Syntax pre-processing ────────────────────────────────────────────

    [Test]
    public void BasicSyntax_StripsFormulaEquals()
    {
        var f = new FormulaField
        {
            FormulaText = "Formula = {Customer.Name}",
            Syntax = FormulaSyntax.Basic
        };
        string r = FormulaTranspiler.ToRdlExpression(f);
        Assert.That(r, Does.Contain("Fields!Name.Value"));
        Assert.That(r, Does.Not.Contain("Formula"));
    }

    [Test]
    public void BasicSyntax_IfEndIf()
    {
        var f = new FormulaField
        {
            FormulaText = "If {Orders.Amount} > 0 Then 'Yes' Else 'No' End If",
            Syntax = FormulaSyntax.Basic
        };
        string r = FormulaTranspiler.ToRdlExpression(f);
        Assert.That(r, Does.Contain("IIf("));
        Assert.That(r, Does.Not.Contain("End If"));
    }

    // ── Parentheses ────────────────────────────────────────────────────────────

    [Test]
    public void Parens_GroupExpression()
    {
        string r = Parse("({Orders.Price} + {Orders.Tax}) * {Orders.Qty}");
        Assert.That(r, Does.Contain("*"));
        Assert.That(r, Does.Contain("Fields!Price.Value"));
        Assert.That(r, Does.Contain("Fields!Tax.Value"));
        Assert.That(r, Does.Contain("Fields!Qty.Value"));
    }

    // ── Grammar error fallback ─────────────────────────────────────────────────

    [Test]
    public void FallbackToRegex_OnUnparseableFormula()
    {
        // A formula with syntax the grammar doesn't handle falls back to regex.
        // The regex fallback still handles basic field refs.
        string r = Parse("{Vendor.Name}");
        Assert.That(r, Does.Contain("Fields!Name.Value"));
    }

    // ── Regression: existing ConverterTests scenarios ─────────────────────────

    [Test]
    public void Regression_FieldConcatentation()
    {
        string r = Parse("{Customer.FirstName} & ' ' & {Customer.LastName}");
        Assert.That(r, Does.Contain("Fields!FirstName.Value"));
        Assert.That(r, Does.Contain("Fields!LastName.Value"));
    }

    [Test]
    public void Regression_ToTextAndCurrentDate()
    {
        string r = Parse("ToText({Orders.Amount}, 2) & ' on ' & ToText(CurrentDate, 'yyyy-MM-dd')");
        Assert.That(r, Does.Contain("CStr("));
        Assert.That(r, Does.Contain("Today"));
    }

    // Crystal prints a slash in a date's picture as written; .NET prints the machine's own date
    // separator for one that is not quoted.
    [TestCase("ToText({T.Day}, \"MM/dd/yyyy\")", "CStr(Fields!Day.Value, \"MM'/'dd'/'yyyy\")")]
    [TestCase("CStr({T.Day}, 'MMM dd/yy')", "CStr(Fields!Day.Value, \"MMM dd'/'yy\")")]
    [TestCase("ToText({T.Day}, \"dd'/'MM\")", "CStr(Fields!Day.Value, \"dd'/'MM\")")]
    [TestCase("ToText({T.Day}, \"MMM dd, yyyy\")", "CStr(Fields!Day.Value, \"MMM dd, yyyy\")")]
    [TestCase("ToText({T.Amount}, \"#/#\")", "CStr(Fields!Amount.Value, \"#/#\")")]
    public void ASlashInADatePicture_IsASlash(string formula, string expected) =>
        Assert.That(Parse(formula), Is.EqualTo(expected));

    // ── Basic syntax detected from the body ────────────────────────────────────
    // The .rpt parser reports every formula as Crystal syntax, so Basic-syntax bodies
    // have to be recognised from their own markers or they reach the engine as raw text.

    private static string ParseDeclaredCrystal(string text) =>
        FormulaTranspiler.ToRdlExpression(new FormulaField
        {
            FormulaText = text,
            Syntax = FormulaSyntax.Crystal
        });

    [Test]
    public void BasicIfChain_DeclaredAsCrystal_BecomesNestedIIf()
    {
        string r = ParseDeclaredCrystal(
            "if Trim({Acct.type}) = \"I\" then \n" +
            "formula = \"REVENUE:\"\n" +
            "elseif Trim({Acct.type}) = \"E\" then \n" +
            "formula = \"EXPENSES:\"\n" +
            "else\n" +
            "formula = \"OTHER:\"\n" +
            "end if");

        Assert.That(r, Does.Contain("IIf("), "the If/ElseIf chain should become nested IIf calls");
        Assert.That(r, Does.Contain("\"REVENUE:\""));
        Assert.That(r, Does.Contain("\"EXPENSES:\""));
        Assert.That(r, Does.Contain("\"OTHER:\""));
        Assert.That(r, Does.Not.Contain("formula ="), "the return-value assignment must not survive");
        Assert.That(r, Does.Not.Contain("end if"), "the statement terminator must not survive");
    }

    [Test]
    public void BasicIfChain_WithNoElse_FallsBackToEmptyString()
    {
        string r = ParseDeclaredCrystal(
            "if {Acct.flag} = 1 then\nformula = \"Yes\"\nend if");

        Assert.That(r, Does.Contain("IIf("));
        Assert.That(r, Does.Contain("\"\""), "no matching branch yields an empty result");
    }

    [Test]
    public void BasicSyntax_WholeLineApostropheComments_AreDropped()
    {
        string r = ParseDeclaredCrystal(
            "'if {P.BudgetType} = \"B\" then\n" +
            "'formula = {Acct.VarianceYear}\n" +
            "'end if\n" +
            "formula = {Acct.ActualYear}");

        Assert.That(r, Does.Contain("Fields!ActualYear.Value"), "the live assignment should survive");
        Assert.That(r, Does.Not.Contain("BudgetType"), "commented-out lines should be dropped");
    }

    // An apostrophe is Crystal's string delimiter as well as Basic's comment marker, so
    // comment stripping must only take whole commented lines — never cut mid-line.
    [Test]
    public void ApostropheStringLiterals_SurviveCommentStripping()
    {
        string r = ParseDeclaredCrystal(
            "if {Orders.Amount} > 0 then\nformula = 'Yes'\nelse\nformula = 'No'\nend if");

        Assert.That(r, Does.Contain("IIf("));
        Assert.That(r, Does.Contain("Yes"));
        Assert.That(r, Does.Contain("No"));
    }

    // A nested else-if chain with comments inside the branches defeats both the grammar and
    // the regex fallback. Whatever the fallback returns then still holds Crystal keywords,
    // and "Then" is not VB.NET expression syntax, so emitting it costs the whole report.
    [Test]
    public void UntranspilableNestedIfChain_DegradesInsteadOfLeakingKeywords()
    {
        string r = ParseDeclaredCrystal(
            "if {?Fiscal} = True then\n" +
            "    if onfirstrecord then\n" +
            "       {GL.DebitOpening}\n" +
            "    else if not onfirstrecord then\n" +
            "        //Normal Asset or Expense Account\n" +
            "        if {GL.Debit} = 0 then\n" +
            "            {GL.Debit} - {GL.Credit}\n" +
            "        else\n" +
            "            0");

        Assert.That(r, Does.Not.Contain("then").IgnoreCase,
            "a Crystal keyword must never reach the engine as part of an expression");
    }

    // The keyword guard keys on "Then", so report text containing it must not trip it.
    [Test]
    public void StringLiteralContainingKeyword_DoesNotTripTheGuard()
    {
        string r = ParseDeclaredCrystal("\"paid, and then cleared\"");
        Assert.That(r, Does.Contain("and then cleared"), "a literal must survive intact");
    }

    // These reports keep older versions of a formula commented out with //. A "End If" in
    // that dead text must not classify the live Crystal-syntax body as Basic: doing so ran
    // apostrophe-comment stripping over it and deleted every branch value, because each
    // begins with a Crystal string literal.
    [Test]
    public void CommentedOutBasicVersion_DoesNotMakeLiveCrystalBodyLookBasic()
    {
        string r = ParseDeclaredCrystal(
            "//'Shared EmpAddress as string\n" +
            "//If rtrim({R.address1}) <> \"\" Then\n" +
            "//End If\n" +
            "\n" +
            "if {?IncludeCustcode} = true then\n" +
            "    'In Account with: ' + trim({R.lastname})\n" +
            "else\n" +
            "    'In Account with: ' + trim({R.firstname})");

        Assert.That(r, Does.Contain("In Account with"),
            "the live branch values must survive — they start with a string literal, not a comment");
        Assert.That(r, Does.Contain("IIf("));
    }

    // "Else If" is valid Crystal syntax too, so it must not be treated as a Basic marker —
    // doing so sent Crystal formulas down the Basic path and truncated their literals.
    [Test]
    public void CrystalElseIf_IsNotTreatedAsBasicSyntax()
    {
        string r = ParseDeclaredCrystal(
            "If {Orders.Amount} > 1000 Then 'Large' Else If {Orders.Amount} > 100 Then 'Medium' Else 'Small'");

        Assert.That(r, Does.Contain("IIf("));
        Assert.That(r, Does.Contain("Large"));
        Assert.That(r, Does.Contain("Small"));
    }
    // ── Crystal-only functions with engine counterparts ───────────────────────

    // Roundup rounds up at a decimal place, which is not what Ceiling's second argument
    // means, so it maps to its own function rather than being folded into Ceiling.
    [Test]
    public void Function_Roundup_MapsToRoundUp()
    {
        Assert.That(Parse("Roundup({Orders.Amount})"), Is.EqualTo("RoundUp(Fields!Amount.Value)"));
        Assert.That(Parse("Roundup({Orders.Amount}, 2)"), Does.StartWith("RoundUp("));
        Assert.That(Parse("Roundup({Orders.Amount}, 2)"), Does.Not.Contain("Ceiling"));
    }

    [Test]
    public void Function_Picture_MapsToPicture()
    {
        Assert.That(Parse("Picture({Orders.Code}, \"xx-xx\")"),
            Is.EqualTo("Picture(Fields!Code.Value, \"xx-xx\")"));
    }

    // Crystal indents hierarchical groups with HierarchyLevel(GroupingLevel({field})).
    // RDL has no hierarchical grouping to name, but Level() is the same quantity - the
    // nesting depth of the current group - so both collapse onto it and the argument,
    // which only identified the group, goes with them.
    [Test]
    public void Function_HierarchyLevel_CollapsesToLevel()
    {
        Assert.That(Parse("HierarchyLevel(GroupingLevel({Assets.AssetId}))"), Is.EqualTo("Level()"));
        Assert.That(Parse("GroupingLevel({Assets.AssetId})"), Is.EqualTo("Level()"));
    }

    // ── Array literals ────────────────────────────────────────────────────────
    // Crystal's "[a, b, c]" written on its own rather than as the right side of "In".
    // The grammar had rules for the other two bracket forms — postfix subscripting and
    // "In [list]" — but none for this, so the formula fell to the regex fallback, which
    // resolved the field references and left the "[" in place. The engine's expression
    // parser has no "[" token at all ("Constant or Identifier expected but not found.
    // Found '['"), and that is fatal: the whole report is lost.

    // The corpus case. Join over a literal array is the concatenation it describes.
    [Test]
    public void ArrayLiteral_AsJoinArgument_BecomesConcatenation()
    {
        Assert.That(Parse("Join([{o.tier}, {o.name}, {o.currency_code}], \" - \")"),
            Is.EqualTo("(Fields!tier.Value & \" - \" & Fields!name.Value & \" - \" & Fields!currency_code.Value)"));
    }

    // Whatever else changes about the emission, a "[" must never reach the engine.
    [Test]
    public void ArrayLiteral_LeavesNoBracketInTheEmittedExpression()
    {
        Assert.That(Parse("Join([{o.tier}, {o.name}], \" - \")"), Does.Not.Contain("["));
    }

    // Crystal's one-argument Join concatenates with no separator; a one-element array is
    // just its element. Both shapes have to survive the list-collapsing Irony does.
    [Test]
    public void ArrayLiteral_JoinArities()
    {
        Assert.That(Parse("Join([{o.tier}])"), Is.EqualTo("(Fields!tier.Value)"));
        Assert.That(Parse("Join([{o.tier}, {o.name}])"),
            Is.EqualTo("(Fields!tier.Value & \"\" & Fields!name.Value)"));
    }

    // An array literal given to anything other than Join has no array to become — RDL has
    // no array type — so it spreads into the plain argument list it already looks like.
    [Test]
    public void ArrayLiteral_AsOtherFunctionArgument_SpreadsIntoArguments()
    {
        Assert.That(Parse("Maximum([1, 2, 3])"), Is.EqualTo("Max(1, 2, 3)"));
    }

    // The rule is confined to the argument position, so a bare array literal is still a
    // parse failure. Stated as a test because it is a deliberate limit, not an oversight:
    // there is no RDL expression a standalone array could become.
    [Test]
    public void ArrayLiteral_StandaloneOrNested_IsStillNotParsed()
    {
        Assert.That(CrystalFormulaParser.Instance.ToRdlExpression("[1, 2, 3]"), Is.Null,
            "an array literal outside an argument list has nothing to translate to");
        Assert.That(CrystalFormulaParser.Instance.ToRdlExpression("Join([[1,2],[3,4]], \",\")"), Is.Null,
            "the rule covers a flat, single-level list only");
    }

    // ── The two bracket forms the array literal must not disturb ──────────────

    // A "[" inside a string literal is report text, not a list opener. Seven private
    // reports write exactly this; a rule that treated any "[" as an array would break
    // every one of them.
    [Test]
    public void BracketInsideStringLiteral_IsLeftAlone()
    {
        Assert.That(Parse("\"Fund: [\" & {?Fund} & \"] has been Selected\""),
            Is.EqualTo("((\"Fund: [\" & Parameters!Fund.Value) & \"] has been Selected\")"));
    }

    // A backslash in a string is itself: Crystal strings have no escapes. "\" is one
    // backslash, the separator a location path is joined with, and "\\" is two. Read as an
    // escape, "\" ran on into the rest of the formula, and the formula printed nothing.
    [Test]
    public void BackslashInsideStringLiteral_IsItself()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Parse("{Bin.Area} + \"\\\" + {Bin.Shelf}"),
                Is.EqualTo("((Fields!Area.Value + \"\\\") + Fields!Shelf.Value)"));
            Assert.That(Parse("Replace({Bin.Path}, \"\\\\\", \"\")"),
                Is.EqualTo("Replace(Fields!Path.Value, \"\\\\\", \"\")"));
            Assert.That(Parse("'a\\' + \"b\""),
                Is.EqualTo("(\"a\\\" + \"b\")"));
        });
    }

    // The same, for a literal that is a whole bracketed phrase and for one next to a
    // subscript — the two constructs in one formula.
    [Test]
    public void BracketInsideStringLiteral_NextToASubscript_IsLeftAlone()
    {
        Assert.That(Parse("\"[none]\" & {Customer.Name}[1]"),
            Is.EqualTo("(\"[none]\" & Mid(Fields!Name.Value, 1, 1))"));
    }

    // Postfix subscripting: still a string slice, not an array.
    [Test]
    public void Subscript_StillMeansStringSlice()
    {
        Assert.That(Parse("{Customer.Name}[1]"), Is.EqualTo("Mid(Fields!Name.Value, 1, 1)"));
        Assert.That(Parse("{Customer.Name}[1 To 3]"),
            Is.EqualTo("Mid(Fields!Name.Value, 1, 3)"));
    }

    // A subscript whose ends are written out needs nothing worked out as it runs, unless one
    // counts back from the end; one that says no character is no text.
    [TestCase("{T.Name}[4 To 2]", "Mid(Fields!Name.Value, 2, 3)")]
    [TestCase("{T.Name}[1 To -1]", "Mid(Fields!Name.Value, 1)")]
    [TestCase("{T.Name}[1 To -3]", "Left(Fields!Name.Value, Math.Max(0, CInt(Len(Fields!Name.Value) - 2)))")]
    [TestCase("{T.Name}[1 To 0]", "\"\"")]
    [TestCase("{T.Name}[0]", "\"\"")]
    // A place found in a text is 0 or more, so nothing past it counts from the end.
    [TestCase("{T.Name}[1 To InStr({T.Name}, \",\")]",
        "Mid(Fields!Name.Value, 1, (InStr(Fields!Name.Value, \",\")) - (1) + 1)")]
    [TestCase("{T.Name}[(InStr({T.Name}, \",\") + 1) To (InStr({T.Name}, \",\") + 2)]",
        "Mid(Fields!Name.Value, (InStr(Fields!Name.Value, \",\") + 1), ((InStr(Fields!Name.Value, \",\") + 2)) - ((InStr(Fields!Name.Value, \",\") + 1)) + 1)")]
    public void Subscript_IsWrittenAsShortAsItsEndsAllow(string formula, string expected)
    {
        Assert.That(Parse(formula), Is.EqualTo(expected));
    }

    // "In [list]": still set membership, including the To range form that a plain
    // comma-separated element list could not express.
    [Test]
    public void InList_StillMeansSetMembership()
    {
        Assert.That(Parse("{Orders.Status} In [\"A\", \"B\"]"),
            Is.EqualTo("((Fields!Status.Value = \"A\") OrElse (Fields!Status.Value = \"B\"))"));
        Assert.That(Parse("{Orders.Amount} In [1 To 5]"),
            Is.EqualTo("(Fields!Amount.Value >= 1 AndAlso Fields!Amount.Value <= 5)"));
    }
}
