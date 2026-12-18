using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;
using NUnit.Framework;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A letter in more than one font, whose lines the engine lays out itself: it ends each one
/// where Crystal does, by GDI's hinted widths.
/// </summary>
[TestFixture]
public class LetterLineRenderTests
{
    // In Arial 10pt at the screen's 96 dpi, 200 pixels wide. By the engine's widths the second
    // line with "trees" is narrower than the first line, so no one width breaks both; Crystal
    // measures it at more than 200 pixels and ends the line before it.
    [TestCase(HorizontalAlignment.Left)]
    [TestCase(HorizontalAlignment.Justify)]
    public async Task ALetterInTwoFonts_BreaksWhereCrystalDoes(HorizontalAlignment align)
    {
        // On Linux the engine's graphics library measures a letter in whole pixels, not the
        // widths the PDF is drawn with: the first line comes out 2% wide and "down" leaves it.
        Assume.That(OperatingSystem.IsLinux(), Is.False, "the engine measures in whole pixels on Linux");
        const string text = "garden willow old their before down to a foxes anyone all coop so trees missing near";
        Assert.That(await Lines(align, [], new TextRun(text, "Arial", 10, false, false, false), new TextRun(" ends", "Arial", 10, true, false, false)),
            Is.EqualTo(new[]
            {
                "garden willow old their before down", "to a foxes anyone all coop so", "trees missing near ends",
            }));
    }

    // A paragraph justified and one at the left, whichever comes first and gives the box its
    // alignment: Crystal spreads the first's lines and leaves the other's ragged.
    [TestCase(HorizontalAlignment.Justify)]
    [TestCase(HorizontalAlignment.Left)]
    public async Task AJustifiedParagraphAndOneAtTheLeft_EachKeepsItsOwn(HorizontalAlignment first)
    {
        const string one = "the garden gate was left open all night so seven hens walked", two = "they were missing from their coop near the old barn today";
        var second = first == HorizontalAlignment.Left ? HorizontalAlignment.Justify : HorizontalAlignment.Left;
        var ends = await LineEnds(first, [new(0, first), new(one.Length + 1, second)], new TextRun(one + "\n" + two, "Arial", 10, false, false, false));

        Assert.That(ends, Has.Count.EqualTo(4));
        Assert.Multiple(() =>
        {
            Assert.That(ends[first == HorizontalAlignment.Justify ? 0 : 2], Is.EqualTo(150).Within(0.5), "a justified line reaches the right edge");
            Assert.That(ends[first == HorizontalAlignment.Justify ? 2 : 0], Is.LessThan(149), "a line at the left does not");
        });
    }

    // The words on either side of a field each have their space from it, and both print where it
    // is empty, as Crystal prints them; html sets spaces in a row as one.
    [TestCase("of {Code} to ", "", "of  to bold")]
    [TestCase("of {Code} to ", "hens", "of hens to bold")]
    [TestCase("of {Code} {Code} to ", "", "of   to bold")]
    [TestCase("of {Code}, to ", "hens ", "of hens , to bold")]
    [TestCase("of {Code} to ", "hens ", "of hens  to bold")]
    public async Task TheSpacesBesideAField_AllPrint(string text, string value, string line)
    {
        var laid = await Laid(HorizontalAlignment.Left, [],
            [new TextRun(text, "Arial", 10, false, false, false), new TextRun("bold", "Arial", 10, true, false, false)], value);
        Assert.That(string.Concat(laid.Single().Select(t => t.Text)), Is.EqualTo(line));
    }

    private static async Task<List<string>> Lines(HorizontalAlignment align, TextParagraph[] paragraphs, params TextRun[] runs) =>
        (await Laid(align, paragraphs, runs)).Select(l => string.Join(" ",
            string.Concat(l.Select(t => t.Text)).Split([' ', ' '], StringSplitOptions.RemoveEmptyEntries))).ToList();

    private static async Task<List<float>> LineEnds(HorizontalAlignment align, TextParagraph[] paragraphs, params TextRun[] runs) =>
        (await Laid(align, paragraphs, runs)).Select(l => l.Max(t => t.X + t.W) - l[0].HtmlParent.X).ToList();

    // The letter's lines, each the pieces of text set on it.
    private static async Task<List<List<PageText>>> Laid(HorizontalAlignment align, TextParagraph[] paragraphs, TextRun[] runs, string code = "a")
    {
        var definition = new ReportDefinition
        {
            ReportTitle = "Letter",
            Fields = [new DatabaseField { Name = "Code", ColumnName = "Code", TableName = "T", DataType = "String" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 2880, Objects = [
                new TextObject { Name = "Letter", Bounds = new(0, 0, 3000, 2880), Text = string.Concat(runs.Select(r => r.Text)), Runs = runs,
                    Paragraphs = paragraphs, Format = new ObjectFormat { FontName = "Arial", FontSize = 10, HAlign = align } }] }]
        };
        var data = new DataTable();
        data.Columns.Add("Code");
        data.Rows.Add(code);
        string dir = Path.Combine(Path.GetTempPath(), "letterlines-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(definition, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await report.BuildPages();
            var html = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>().OfType<PageTextHtml>()).Single();
            await html.Build(pages.G);
            return html.Cast<PageItem>().OfType<PageText>().Where(t => t is not PageTextHtml && !string.IsNullOrWhiteSpace(t.Text))
                .GroupBy(t => Math.Round(t.Y + t.H)).OrderBy(g => g.Key).Select(g => g.OrderBy(t => t.X).ToList()).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
