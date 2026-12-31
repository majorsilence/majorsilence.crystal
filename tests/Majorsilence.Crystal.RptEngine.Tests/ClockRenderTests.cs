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

    private static Task<List<string>> Printed(ObjectFormat format, params DateTime?[] times) =>
        Printed(new FieldObject { Name = "SeenField", FieldName = "Seen", Bounds = new(0, 0, 4320, 240), Format = format }, false, times);

    private static async Task<List<string>> Printed(ReportObject printed, bool timeOnly, params DateTime?[] times)
    {
        var report = new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Seen", ColumnName = "Seen", TableName = "T", DataType = "DateTime", TimeOnly = timeOnly },
                new DatabaseField { Name = "Visit", ColumnName = "Visit", TableName = "T", DataType = "String" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                printed,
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

    private static readonly DateTime Morning = new(2024, 11, 5, 9, 7, 8), Afternoon = new(2024, 8, 28, 15, 0, 0);

    // A date and time inside a text object prints what its records say of the two, in the
    // order they give, as one on its own does: a notice's "at 9:07 am" printed the date and
    // the machine's time. One with no value prints nothing, and the text around it still does.
    [TestCase(0, false, "at Nov 05  9:07 am.", "at Aug 28  3:00 pm.")]
    [TestCase(1, false, "at  9:07 am Nov 05.", "at  3:00 pm Aug 28.")]
    [TestCase(2, false, "at Nov 05.", "at Aug 28.")]
    [TestCase(3, false, "at  9:07 am.", "at  3:00 pm.")]
    [TestCase(0, true, "at  9:07 am.", "at  3:00 pm.")]
    public async Task ADateAndTimeInAText_PrintsWhatItsRecordsSay(int order, bool timeOnly, string morning, string afternoon)
    {
        var text = new TextObject
        {
            Name = "Note", Text = "at {T.Seen}.", Bounds = new(0, 0, 4320, 240), FieldFormats = new() { ["T.Seen"] = "MMM' 'dd" },
            FieldTimes = new() { ["T.Seen"] = new("h':'mmtt", " am", " pm", order, " ", false) },
        };

        Assert.That(await Printed(text, timeOnly, Morning, Afternoon, null), Is.EqualTo(new[] { morning, afternoon, "at ." }));
    }

    // On the machine's formats its date is the machine's short date, and its clock ends in AM or
    // PM as a placed one's does.
    [Test]
    public async Task ADateAndTimeInATextOnTheMachinesFormats_PrintsTheShortDateThenTheClock()
    {
        var text = new TextObject
        {
            Name = "Note", Text = "From {T.Seen}", Bounds = new(0, 0, 4320, 240),
            FieldTimes = new() { ["T.Seen"] = new("h':'mm':'sstt", "AM", "PM", 0, "  ", true) },
        };

        Assert.That(await Printed(text, false, Morning, Afternoon), Is.EqualTo(new[] {
            $"From {Morning.ToString("d", CultureInfo.CurrentCulture)}   9:07:08AM", $"From {Afternoon.ToString("d", CultureInfo.CurrentCulture)}   3:00:00PM" }));
    }

    // Print Time in a text, "Printed: 10:32 am", printed the machine's long time.
    [Test]
    public async Task PrintTimeInAText_PrintsInItsOwnClock()
    {
        var text = new TextObject
        {
            Name = "Note", Text = "Printed: {Print Time}", Bounds = new(0, 0, 4320, 240),
            FieldTimes = new() { ["Print Time"] = new("h':'mmtt", " am", " pm", 3, " ", false) },
        };

        Assert.That((await Printed(text, false, Morning)).Single(), Does.Match(@"^Printed: [ 1]\d:\d\d [ap]m$"));
    }
}
