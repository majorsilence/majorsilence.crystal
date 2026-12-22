using System.Data;
using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A time of day on a 12-hour clock, rendered: Crystal prints a space before an hour of one
/// digit, so that the minutes line up.
/// </summary>
[TestFixture]
public class ClockRenderTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static async Task<List<string>> Printed(ObjectFormat format, params DateTime?[] times)
    {
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Seen", ColumnName = "Seen", TableName = "T", DataType = "DateTime" },
                new DatabaseField { Name = "Visit", ColumnName = "Visit", TableName = "T", DataType = "String" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "SeenField", FieldName = "Seen", Bounds = new(0, 0, 4320, 240), Format = format },
                new FieldObject { Name = "VisitField", FieldName = "Visit", Bounds = new(4320, 0, 1440, 240) }] }]
        };
        var data = new DataTable();
        data.Columns.Add("Seen", typeof(DateTime));
        data.Columns.Add("Visit");
        foreach (var time in times)
            data.Rows.Add(time is { } t ? t : DBNull.Value, "visit");
        string dir = Path.Combine(Path.GetTempPath(), "clock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var engineReport = await ReportEngine.LoadAsync(report, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await engineReport.BuildPages();
            return pages.Cast<Page>().First().Cast<PageItem>().OfType<PageText>().OrderBy(t => t.Y).ThenBy(t => t.X)
                .Select(t => t.Text).Where(t => t != "visit").ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task AnHourOfOneDigit_HasASpaceBeforeIt()
    {
        var left = new ObjectFormat { FormatString = "h':'mm':'sstt", HAlign = HorizontalAlignment.Left };
        var printed = await Printed(left, new(2024, 1, 5, 15, 0, 0), new(2024, 1, 5, 10, 30, 0), new(2024, 1, 5, 0, 5, 0));

        Assert.That(printed, Is.EqualTo(new[] { " 3:00:00PM", "10:30:00AM", "12:05:00AM" }));
    }

    // A time record's own designators print as they are stored, spaces and case kept, and a
    // short hour still has its space.
    [Test]
    public async Task ATimeWithItsOwnDesignators_PrintsThem()
    {
        var own = new ObjectFormat
        {
            FormatString = "MMM' 'd', 'yy'  'h':'mmtt", AmDesignator = " am", PmDesignator = " pm", HAlign = HorizontalAlignment.Left,
        };
        var printed = await Printed(own, new(2024, 11, 5, 11, 0, 0), new(2024, 8, 28, 16, 0, 0), new(2024, 3, 5, 0, 30, 0));

        Assert.That(printed, Is.EqualTo(new[] { "Nov 5, 24  11:00 am", "Aug 28, 24   4:00 pm", "Mar 5, 24  12:30 am" }));
    }

    [Test]
    public async Task ADateAndTimeOnTheMachinesFormats_PrintsTheShortDateThenTheClock()
    {
        var machine = new ObjectFormat { FormatAfterMachineDate = "'  'h':'mm':'sstt", HAlign = HorizontalAlignment.Left };
        var day = new DateTime(2024, 1, 5, 15, 0, 0);
        var printed = await Printed(machine, day, day.AddHours(-5), null);

        string date = day.ToString("d", CultureInfo.CurrentCulture);
        Assert.That(printed.Take(2), Is.EqualTo(new[] { date + "   3:00:00PM", date + "  10:00:00AM" }));
        Assert.That(printed.Skip(2).All(string.IsNullOrEmpty), Is.True, "a null date prints nothing");
    }
}
