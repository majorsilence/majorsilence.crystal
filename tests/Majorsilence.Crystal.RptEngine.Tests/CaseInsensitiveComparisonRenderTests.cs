using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// With the report's "Database Server is Case-Insensitive" option on, Crystal compares strings
/// without regard to case: a code "inv" is not &lt;&gt; "I" in its first letter, "abc" is in
/// ["ABC"], and "abc" &lt; "ABC" is false. With the option off, case counts.
/// </summary>
[TestFixture]
public class CaseInsensitiveComparisonRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static readonly string[] Tests =
    [
        "'ne ' + (if mid({T.Code}, 1, 1) <> 'I' then 'T' else 'F')",
        "'in ' + (if {T.Code} in ['X', 'INV'] then 'T' else 'F')",
        "'lt ' + (if {T.Code} < 'INV' then 'T' else 'F')",
        "'case ' + (select {T.Code} case 'INV': 'T' default: 'F')",
    ];

    private static async Task<List<string>> Printed(bool caseInsensitive)
    {
        var fields = new List<ReportField> { new DatabaseField { Name = "T.Code", ColumnName = "Code", TableName = "T", DataType = "String" } };
        var objects = new List<ReportObject>();
        for (int i = 0; i < Tests.Length; i++)
        {
            fields.Add(new FormulaField { Name = "Test" + i, FormulaText = Tests[i], ResultType = "String" });
            objects.Add(new FieldObject { Name = "TestField" + i, FieldName = "@Test" + i, Bounds = new(0, i * 240, 2880, 240) });
        }
        var definition = new ReportDefinition
        {
            ReportTitle = "Codes",
            CaseInsensitiveStrings = caseInsensitive,
            Fields = fields,
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240 * Tests.Length, Objects = objects }]
        };
        var t = new DataTable();
        t.Columns.Add("Code", typeof(string));
        t.Rows.Add("inv");

        string dir = Path.Combine(Path.GetTempPath(), "casecompare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(definition, new RuntimeOverrides { Data = t }, dir, []);
            using var pages = await report.BuildPages();
            return pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>().Select(x => x.Text).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task WithTheOptionOn_StringsCompareWithoutRegardToCase()
    {
        var printed = await Printed(caseInsensitive: true);
        Assert.That(printed, Is.SupersetOf(new[] { "ne F", "in T", "lt F", "case T" }), string.Join(" | ", printed));
    }

    [Test]
    public async Task WithTheOptionOff_CaseCounts()
    {
        var printed = await Printed(caseInsensitive: false);
        Assert.That(printed, Is.SupersetOf(new[] { "ne T", "in F", "lt T", "case F" }), string.Join(" | ", printed));
    }
}
