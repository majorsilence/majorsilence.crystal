using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;
using NUnit.Framework;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A field Crystal interprets as html, whose value holds paragraphs: the lines it prints.
/// </summary>
[TestFixture]
public class HtmlFieldRenderTests
{
    // Crystal drops a paragraph that holds only a space, and sets one with text on lines of its
    // own, with no blank line before or after it, as it sets a division. "<p>&nbsp;</p>" holds
    // text: it takes a line of its own, which prints blank.
    [TestCase("AAA<p> </p>BBB<p>CCC</p>DDD<br>EEE", new[] { "AAABBB", "CCC", "DDD", "EEE" }, new[] { 0, 1, 2, 3 })]
    [TestCase("AAA<p>xxx</p>BBB", new[] { "AAA", "xxx", "BBB" }, new[] { 0, 1, 2 })]
    [TestCase("AAA<P></P>BBB<p>&nbsp;</p>CCC<div>DDD</div>EEE", new[] { "AAABBB", "CCC", "DDD", "EEE" }, new[] { 0, 2, 3, 4 })]
    public async Task ParagraphsInAnHtmlField_PrintAsCrystalPrintsThem(string value, string[] lines, int[] lineNumbers)
    {
        var laid = await Laid(value);
        float pitch = laid[1].Y - laid[0].Y;
        if (lineNumbers[1] == 2)
            pitch /= 2;

        Assert.Multiple(() =>
        {
            Assert.That(laid.Select(l => l.Text), Is.EqualTo(lines));
            Assert.That(laid.Select(l => (int)Math.Round((l.Y - laid[0].Y) / pitch)), Is.EqualTo(lineNumbers));
        });
    }

    // A null value prints nothing, as it does in Crystal, and the paragraphs taken out of the
    // value do not make it fail.
    [Test]
    public async Task ANullHtmlField_PrintsNothing() =>
        Assert.That(await Laid(null), Is.Empty);

    // The field's lines: the text set on each and where its top is.
    private static async Task<List<(string Text, float Y)>> Laid(string? value)
    {
        var definition = new ReportDefinition
        {
            ReportTitle = "Statement",
            Fields = [new DatabaseField { Name = "Mailing", ColumnName = "Mailing", TableName = "T", DataType = "String" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 2880, Objects = [
                new FieldObject { Name = "Address", FieldName = "Mailing", Bounds = new(0, 0, 5000, 2880),
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 10, InterpretsHtml = true } }] }]
        };
        var data = new DataTable();
        data.Columns.Add("Mailing");
        data.Rows.Add(value is null ? DBNull.Value : value);
        string dir = Path.Combine(Path.GetTempPath(), "htmlfield-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var report = await ReportEngine.LoadAsync(definition, new RuntimeOverrides { Data = data }, dir, []);
            using var pages = await report.BuildPages();
            var html = pages.Cast<Page>().SelectMany(p => p.Cast<PageItem>().OfType<PageTextHtml>()).SingleOrDefault();
            if (html is null)
                return [];
            await html.Build(pages.G);
            return html.Cast<PageItem>().OfType<PageText>().Where(t => t is not PageTextHtml && !string.IsNullOrWhiteSpace(t.Text))
                .GroupBy(t => (float)Math.Round(t.Y, 1)).OrderBy(g => g.Key)
                .Select(g => (string.Concat(g.OrderBy(t => t.X).Select(t => t.Text)).Trim(), g.Key)).ToList();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
