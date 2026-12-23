using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A paragraph with tabs typed where its lines were meant to end. Crystal ends a line before the
/// first tab whose stop is past the box's edge, and that tab and those after it set the next
/// line's first word in.
/// </summary>
[TestFixture]
public class TabbedLinesTests
{
    // Every character ten pixels wide, stops every fifty, in a box of 200.
    private static string[]? Lines(string text)
    {
        var starts = TabbedLines.Starts(text, 0, text.Length, 200, 50, (from, to) => (to - from) * 10);
        if (starts is null) return null;
        int[] ends = [0, .. starts, text.Length];
        return [.. ends.Zip(ends.Skip(1), (a, b) => text[a..b])];
    }

    [Test]
    public void TabsPastTheEdge_StartTheNextLine()
    {
        // The text ends at 130: the first tab's stop is 150, the second's 200, the third's past it.
        Assert.That(Lines("one two three\t\t\tfour"), Is.EqualTo(new[] { "one two three\t\t", "\tfour" }));
    }

    [Test]
    public void ALineBrokenAtASpace_IsBrokenThereToo()
    {
        // The second line's text ends at 140: its first tab's stop is 150, the next's 200, the third's past it.
        Assert.That(Lines("one two three four five six seven\t\t\tten"),
            Is.EqualTo(new[] { "one two three four ", "five six seven\t\t", "\tten" }));
    }

    [Test]
    public void ATabThatFits_StaysInItsLine() => Assert.That(Lines("\t1.\tone two"), Is.EqualTo(new[] { "\t1.\tone two" }));

    [Test]
    public void AWordWiderThanTheBox_IsLeftToTheEngine() => Assert.That(Lines("\tone two three\t\t\tabcdefghijklmnopqrstuvw"), Is.Null);

    private static string Value(string text, HorizontalAlignment align) => Box(text, align).Element(Rdl + "Value")!.Value;

    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static XElement Box(string text, HorizontalAlignment align)
    {
        var report = new ReportDefinition
        {
            Sections =
            [
                new Section
                {
                    Type = SectionType.ReportHeader, HeightTwips = 1000,
                    Objects = [new TextObject
                    {
                        Name = "Clause", Text = text, Bounds = new(0, 0, 3000, 960),
                        Format = new ObjectFormat { FontName = "Arial", FontSize = 10, HAlign = align, IsTextObject = true },
                    }],
                },
            ],
        };
        return XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Textbox")
            .Single(t => (string?)t.Attribute("Name") == "Clause");
    }

    // The box is 150pt wide and the text about 120: the tabs' stops are at 126, 144 and 162.
    private const string Clause = "The fees will be more than\t\t\t$100.";

    [Test]
    public void AClausesLines_AreWrittenAsCrystalEndsThem() =>
        Assert.That(Value(Clause, HorizontalAlignment.Left).Split("Chr(10)"), Has.Length.EqualTo(2));

    // Room kept back at the right would break a line Crystal fills.
    [Test]
    public void AClausesBox_KeepsItsWholeWidth() =>
        Assert.That(Box(Clause, HorizontalAlignment.Left).Descendants(Rdl + "PaddingRight"), Is.Empty);

    // Five notes of two lines, two of them in 10pt and the rest in 8pt, in a box a point taller
    // than their ten lines. The room left to the engine counts the larger lines in: where it did
    // not, the engine left out the last line, which Crystal prints.
    [Test]
    public void TheRoomForTheLines_CountsThoseInALargerFont()
    {
        const string small = "1\tThe fees will be more\t\tthan that.", large = "2\tThe fees will be a lot\t\tthan that.";
        var report = new ReportDefinition
        {
            Sections =
            [
                new Section
                {
                    Type = SectionType.ReportHeader, HeightTwips = 2000,
                    Objects = [new TextObject
                    {
                        Name = "Notes", Text = $"{large}\n{large}\n{small}\n{small}\n{small}", Bounds = new(0, 0, 2400, 2240),
                        Runs = [new($"{large}\n{large}", "Arial", 10, false, false, false), new($"\n{small}\n{small}\n{small}", "Arial", 8, false, false, false)],
                        Format = new ObjectFormat { FontName = "Arial", FontSize = 8, IsTextObject = true },
                    }],
                },
            ],
        };
        var box = XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Textbox")
            .Single(t => (string?)t.Attribute("Name") == "Notes");
        double Style(string element) => double.Parse(((string)box.Element(Rdl + "Style")!.Element(Rdl + element)!).Replace("pt", ""), CultureInfo.InvariantCulture);

        // Four lines at 12pt and five at 10.5pt, then the last one's letters, an 8pt line's.
        Assert.That(112 - Style("PaddingTop") - Style("PaddingBottom"), Is.GreaterThanOrEqualTo(4 * 12 + 5 * 10.5 + 7.9));
    }

    // Tabs that all stay in their lines leave nothing to put right.
    [Test]
    public void ATextNoLineOfWhichStartsAtATab_IsLeftToTheEngine() =>
        Assert.That(Value("1.\tThe fees will be more than a hundred dollars.", HorizontalAlignment.Left), Does.Not.Contain("Chr(10)"));

    [Test]
    public void ALineSpreadToBothEdges_IsLeftToTheEngine() =>
        Assert.That(Value(Clause, HorizontalAlignment.Justify), Does.Not.Contain("Chr(10)"));

    [Test]
    public void AParagraphWithAField_IsLeftToTheEngine() =>
        Assert.That(Value("For {Name}: " + Clause, HorizontalAlignment.Left), Does.Not.Contain("Chr(10)"));
}
