using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

// Crystal's string subscripts, x[n] and x[a To b], over ends known only as the report runs:
// each record holds a text, the two ends and what Crystal prints for them.
[TestFixture]
public class SubscriptRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static readonly (string Text, int From, int To, string Printed)[] Ranges =
    [
        ("abcde", 1, 3, "abc"),
        ("abcde", 1, -1, "abcde"),
        ("abcde", 2, -1, "bcde"),
        ("abcde", 1, -2, "abcd"),
        ("abcde", -3, -2, "cd"),
        ("abcde", 3, 9, "cde"),
        ("abcde", 4, 2, "bcd"),
        ("abcde", 7, 9, ""),
        // Crystal stops with an error for these; the subscript gives nothing and the rest prints.
        ("abcde", 1, 0, ""),
        ("abcde", 0, 2, ""),
        ("abcde", 1, -9, ""),
        ("", 1, -1, ""),
    ];

    private static async Task<List<string>> Printed(string formula, params (string Text, int From, int To)[] records)
    {
        var data = new DataTable();
        data.Columns.Add("Name", typeof(string));
        data.Columns.Add("First", typeof(double));
        data.Columns.Add("Last", typeof(double));
        foreach (var (text, from, to) in records) data.Rows.Add(text, (double)from, (double)to);

        var report = new ReportDefinition
        {
            ReportTitle = "Subscripts",
            Fields = [
                new DatabaseField { Name = "Name", ColumnName = "Name", TableName = "T", DataType = "String" },
                new DatabaseField { Name = "First", ColumnName = "First", TableName = "T", DataType = "Float64" },
                new DatabaseField { Name = "Last", ColumnName = "Last", TableName = "T", DataType = "Float64" },
                new FormulaField { Name = "Comma", FormulaText = "InStr({T.Name}, \",\")", ResultType = "Float64" },
                new FormulaField { Name = "Part", FormulaText = formula, ResultType = "String" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "Shown", FieldName = "@Part", Bounds = new(0, 0, 5760, 240) }] }]
        };

        string dir = Path.Combine(Path.GetTempPath(), "subscripts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var engineReport = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await engineReport.BuildPages();
            return pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>()
                .Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task EndsReadFromTheRecord_TakeTheCharactersCrystalTakes()
    {
        var printed = await Printed("\"[\" + {T.Name}[{T.First} To {T.Last}] + \"]\"",
            [.. Ranges.Select(r => (r.Text, r.From, r.To))]);

        Assert.That(printed, Is.EqualTo(Ranges.Select(r => $"[{r.Printed}]")));
    }

    [Test]
    public async Task EndsWrittenOut_TakeTheSame()
    {
        foreach (var (text, from, to, expected) in Ranges)
            Assert.That(await Printed($"\"[\" + {{T.Name}}[{from} To {to}] + \"]\"", (text, 0, 0)),
                Is.EqualTo(new[] { $"[{expected}]" }), $"\"{text}\"[{from} To {to}]");
    }

    [Test]
    public async Task ASinglePosition_CountsBackFromTheEndToo()
    {
        var printed = await Printed("\"[\" + {T.Name}[{T.First}] + \"]\"",
            ("abcde", 2, 0), ("abcde", -1, 0), ("abcde", -5, 0), ("abcde", 0, 0), ("abcde", -6, 0));

        Assert.That(printed, Is.EqualTo(new[] { "[b]", "[e]", "[a]", "[]", "[]" }));
        Assert.That(await Printed("{T.Name}[-1]", ("abcde", 0, 0)), Is.EqualTo(new[] { "e" }));
    }

    // Up to the character before a comma: with no comma to find, InStr is 0, the end -1, and
    // the text is all of it.
    [TestCase("{T.Name}[1 To (InStr({T.Name}, \",\") - 1)]")]
    [TestCase("{T.Name}[1 To ({@Comma} - 1)]")]
    public async Task UpToAWordTheTextDoesNotHold_IsTheWholeText(string formula)
    {
        Assert.That(await Printed(formula, ("Forty, Two", 0, 0), ("Zero", 0, 0)), Is.EqualTo(new[] { "Forty", "Zero" }));
    }

    [Test]
    public async Task AnEndWorkedOutFromAColumn_IsAPlaceInTheText()
    {
        Assert.That(await Printed("{T.Name}[1 To {T.Last} - 1]", ("Forty", 0, 5)), Is.EqualTo(new[] { "Fort" }));
    }
}
