using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// Fields Crystal tells apart by their marker or by a character an RDL name cannot hold print
/// each their own value: a formula beside the running total of its name, which it adds a fee
/// to, a running total beside the column of its name, and two formulas whose names differ in
/// a space and an underscore. Each pair shared one field, and both printed its value.
/// </summary>
[TestFixture]
public class SharedFieldNameRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static ReportDefinition Report(params string[] placed) => new()
    {
        ReportTitle = "Shared Names",
        Fields =
        [
            new DatabaseField { Name = "T.Amount", TableName = "T", ColumnName = "Amount", DataType = "Float64" },
            new DatabaseField { Name = "T.Fee", TableName = "T", ColumnName = "Fee", DataType = "Float64" },
            new RunningTotalField { Name = "Owing", DataType = "Float64", SummarizedFieldName = "Amount" },
            new RunningTotalField { Name = "Amount", DataType = "Float64", SummarizedFieldName = "Amount" },
            new FormulaField { Name = "Owing", FormulaText = "{#Owing} + {T.Fee}", ResultType = "Float64" },
            new FormulaField { Name = "Net_Due", FormulaText = "{T.Amount} - {T.Fee}", ResultType = "Float64" },
            new FormulaField { Name = "Net Due", FormulaText = "{T.Amount} * 10", ResultType = "Float64" },
        ],
        Groups = [],
        Sections =
        [
            new Section { Type = SectionType.Details, HeightTwips = 300, Objects =
            [
                .. placed.Select((f, i) => (ReportObject)new FieldObject
                {
                    Name = "Show" + i, FieldName = f, Bounds = new(i * 1440, 0, 1400, 240),
                    Format = new ObjectFormat { FormatString = "0.00" },
                }),
            ] },
        ]
    };

    [TestCase("@Owing", "#Owing", "102.00 100.00", "304.00 300.00")]
    [TestCase("Amount", "#Amount", "100.00 100.00", "200.00 300.00")]
    [TestCase("@Net_Due", "@Net Due", "98.00 1000.00", "196.00 2000.00")]
    public async Task EachPrintsItsOwnValue(string first, string second, string line1, string line2)
    {
        var data = new DataTable();
        data.Columns.Add("Amount", typeof(double));
        data.Columns.Add("Fee", typeof(double));
        data.Rows.Add(100.0, 2.0);
        data.Rows.Add(200.0, 4.0);

        string dir = Path.Combine(Path.GetTempPath(), "sharedname-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(Report(first, second), new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await report.BuildPages();
            var lines = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>()
                .Where(t => t.Text.Length > 0)
                .GroupBy(t => t.Y).OrderBy(g => g.Key)
                .Select(g => string.Join(" ", g.OrderBy(t => t.X).Select(t => t.Text))).ToList();

            Assert.That(lines, Is.EqualTo(new[] { line1, line2 }));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
