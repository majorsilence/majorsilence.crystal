using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// Totals of totals kept in shared variables: a formula in the group footer adds what the
/// footer shows to a grand total, or a line with it to a list, and one in the report footer
/// shows the grand total. The report footer printed nothing.
/// </summary>
[TestFixture]
public class GrandTotalVariableTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static FieldObject Placed(string formula, int left, int top = 0) =>
        new() { Name = "o_" + formula, FieldName = "@" + formula, Bounds = new(left, top, 1440, 240), Format = new ObjectFormat { CanGrow = true } };

    private static FormulaField Basic(string name, string text, string type = "Float64") =>
        new() { Name = name, FormulaText = text.Replace("; ", "\r\n"), ResultType = type, Syntax = FormulaSyntax.Basic };

    // Each crew's hours by kind: reset in its header, added to in the details, shown in its
    // footer, where the "Add" formulas add them to the report's own.
    private static ReportDefinition Report(params FormulaField[] changed)
    {
        FormulaField[] formulas =
        [
            Basic("Day 1", "Shared DayHours as number; DayHours = 0; formula = DayHours"),
            Basic("Day 2", "Shared DayHours as number; if {T.Kind} = \"Day\" then; DayHours = DayHours + {T.Hours}; end if; formula = DayHours"),
            Basic("Day 3", "Shared DayHours as number; formula = DayHours"),
            Basic("Night 1", "Shared NightHours as number; NightHours = 0; formula = NightHours"),
            Basic("Night 2", "Shared NightHours as number; if {T.Kind} = \"Night\" then; NightHours = NightHours + {T.Hours}; end if; formula = NightHours"),
            Basic("Night 3", "Shared NightHours as number; formula = NightHours"),
            Basic("Both", "Shared BothHours as number; BothHours = {@Day 3} + {@Night 3}; formula = BothHours"),
            Basic("All Day Add", "Shared AllDay as number; AllDay = AllDay + {@Day 3}; formula = AllDay"),
            Basic("All Day", "Shared AllDay as number; formula = AllDay; AllDay = 0"),
            Basic("All Add", "Shared AllHours as number; AllHours = AllHours + {@Both}; formula = AllHours"),
            Basic("All", "Shared AllHours as number; formula = AllHours; AllHours = 0"),
            Basic("Lines Add", "Shared Lines as String; Shared LineHours as number; LineHours = {@Day 3} + {@Night 3}; "
                + "Lines = Lines + totext(LineHours) + CHR(10); LineHours = 0; formula = Lines", "String"),
            Basic("Lines", "Shared Lines as String; formula = Lines", "String"),
        ];
        return new()
        {
            ReportTitle = "Hours",
            Fields =
            [
                new DatabaseField { Name = "T.Crew", TableName = "T", ColumnName = "Crew", DataType = "String" },
                new DatabaseField { Name = "T.Kind", TableName = "T", ColumnName = "Kind", DataType = "String" },
                new DatabaseField { Name = "T.Hours", TableName = "T", ColumnName = "Hours", DataType = "Float64" },
                .. formulas.Select(f => changed.FirstOrDefault(c => c.Name == f.Name) ?? f),
            ],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Crew", TableName = "T" }],
            Sections =
            [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Suppress = true,
                    Objects = [Placed("Day 1", 0), Placed("Night 1", 1440)] },
                new Section { Type = SectionType.Details, HeightTwips = 240, Suppress = true,
                    Objects = [Placed("Day 2", 0), Placed("Night 2", 1440)] },
                new Section { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 480, Objects =
                    [Placed("Day 3", 0), Placed("Night 3", 1440), Placed("Both", 2880),
                     Suppressed(Placed("All Day Add", 0, 240)), Suppressed(Placed("All Add", 2880, 240)), Suppressed(Placed("Lines Add", 4320, 240))] },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 1200, Objects =
                    [Placed("All Day", 0), Placed("All", 2880), Placed("Lines", 4320)] },
            ]
        };
    }

    private static FieldObject Suppressed(FieldObject field)
    {
        field.SuppressOverride = true;
        return field;
    }

    // What the last group's footer and the report footer print, by the formula of each object.
    private static async Task<Dictionary<string, List<string>>> Printed(ReportDefinition report)
    {
        var data = new DataTable();
        data.Columns.Add("Crew", typeof(string));
        data.Columns.Add("Kind", typeof(string));
        data.Columns.Add("Hours", typeof(double));
        data.Rows.Add("A", "Day", 7.0);
        data.Rows.Add("A", "Day", 1.5);
        data.Rows.Add("A", "Night", 2.0);
        data.Rows.Add("B", "Night", 4.0);
        data.Rows.Add("B", "Day", 16.0);

        string dir = Path.Combine(Path.GetTempPath(), "grandtotal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var loaded = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await loaded.BuildPages();
            Assert.That(loaded.ErrorMaxSeverity, Is.LessThan(8), string.Join(" | ", loaded.ErrorItems?.Cast<string>() ?? []));
            return pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>()).OfType<PageText>()
                .Where(t => !string.IsNullOrWhiteSpace(t.Text))
                .GroupBy(t => Math.Round(t.X)).OrderBy(g => g.Key)
                .ToDictionary(g => (g.Key switch { < 60 => "Day", < 130 => "Night", < 200 => "Both", _ => "Lines" }),
                    g => g.OrderBy(t => t.Y).Select(t => t.Text).ToList());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task ATotalOfTheGroupsTotals_PrintsInTheReportFooter()
    {
        var printed = await Printed(Report());

        Assert.Multiple(() =>
        {
            Assert.That(printed["Day"], Is.EqualTo(new[] { "8.5", "16", "24.5" }).Or.EqualTo(new[] { "8.50", "16.00", "24.50" }));
            Assert.That(printed["Both"], Is.EqualTo(new[] { "10.5", "20", "30.5" }).Or.EqualTo(new[] { "10.50", "20.00", "30.50" }));
        });
    }

    [Test]
    public async Task AListWithALineForEachGroup_PrintsInTheReportFooter()
    {
        var printed = await Printed(Report());

        Assert.That(printed["Lines"].Select(l => l.Trim()), Is.EqualTo(new[] { "10.50", "20.00" }));
    }

    [Test]
    public async Task AListInABoxThatMayNotGrow_PrintsTheLinesItHolds()
    {
        // One line high, it prints the first group's line and no other.
        var report = Report();
        var lines = report.Sections[^1].Objects.OfType<FieldObject>().Single(f => f.FieldName == "@Lines");
        report.Sections[^1].Objects.Remove(lines);
        report.Sections[^1].Objects.Add(new FieldObject { Name = lines.Name, FieldName = lines.FieldName, Bounds = lines.Bounds });

        Assert.That((await Printed(report))["Lines"].Select(l => l.Trim()), Is.EqualTo(new[] { "10.50" }));
    }

    [Test]
    public async Task ATotalAddedToUnderATest_IsLeftEmpty()
    {
        // Only the groups the test holds for add to it, which is not the sum over the records.
        var printed = await Printed(Report(Basic("All Day Add",
            "Shared AllDay as number; if {@Night 3} > 3 then; AllDay = AllDay + {@Day 3}; end if; formula = AllDay")));

        Assert.That(printed["Day"], Has.Count.EqualTo(2), string.Join(" | ", printed["Day"]));
    }
}
