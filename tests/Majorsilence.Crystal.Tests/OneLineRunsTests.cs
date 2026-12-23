using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A text in several fonts in a box one line tall. Crystal prints each run in its own font, as
/// it does in a taller box; it printed whole in the font of its last run.
/// </summary>
[TestFixture]
public class OneLineRunsTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    private static XElement Motto(int width, params TextRun[] runs)
    {
        var last = runs[^1];
        var report = new ReportDefinition
        {
            Sections =
            [
                new Section
                {
                    Type = SectionType.ReportHeader, HeightTwips = 1000,
                    Objects = [new TextObject
                    {
                        Name = "Motto", Text = string.Concat(runs.Select(r => r.Text)), Bounds = new(0, 0, width, 240), Runs = runs,
                        Format = new ObjectFormat { FontName = last.FontName, FontSize = last.FontSize, IsTextObject = true },
                    }],
                },
            ],
        };
        return XDocument.Parse(new RdlConverter().Convert(report)).Descendants(Rdl + "Textbox").Single(t => (string?)t.Attribute("Name") == "Motto");
    }

    private static readonly TextRun Harbour = new("HARBOUR ", "Times New Roman", 14, false, false, false);
    private static readonly TextRun Town = new("the oldest town", "Arial", 10, false, false, false);

    [Test]
    public void EachRunThatFits_PrintsInItsOwnFont()
    {
        var motto = Motto(6000, Harbour, Town);

        Assert.Multiple(() =>
        {
            Assert.That((string?)motto.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That((string?)motto.Element(Rdl + "Style")!.Element(Rdl + "FontFamily"), Is.EqualTo("Times New Roman").Or.EqualTo("Arial"));
            Assert.That(motto.ToString(), Does.Contain("Times New Roman").And.Contain("font-family:"));
            Assert.That(motto.Descendants(Rdl + "NoWrap"), Is.Empty);
        });
    }

    // The script's letters are drawn far smaller than its size, 36pt, says.
    [Test]
    public void AScriptWhoseWidthsAreNotHeld_IsCountedAtTheSizeItIsDrawn()
    {
        var motto = Motto(11000, new TextRun("HARBOUR ", "Arial", 36, false, false, false),
            new TextRun("the oldest town there", "Gabriola", 36, false, false, false));

        Assert.That((string?)motto.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
    }

    // The runs stand on one baseline, as far down as the deepest ascent among them: Gabriola's
    // is 42.9pt at 36pt, and Arial's 32.6.
    [Test]
    public void FontsOnOneLine_StandAsLowAsTheDeepestAscent()
    {
        static double Top(string second)
        {
            var motto = Motto(11000, new TextRun("HARBOUR ", "Arial", 36, false, false, false), new TextRun("old", second, 36, second == "Arial", false, false));
            return double.Parse(((string)motto.Element(Rdl + "Style")!.Element(Rdl + "PaddingTop")!)[..^2], System.Globalization.CultureInfo.InvariantCulture);
        }

        Assert.That(Top("Gabriola") - Top("Arial"), Is.EqualTo(42.9 - 32.6).Within(1.5));
    }

    // The engine starts a smaller run below a larger one's top, and drops what starts below the
    // first line's top and reaches the box's foot.
    [Test]
    public void ASmallerRun_HasRoomBelowIt()
    {
        var style = Motto(6000, new TextRun("H", "Courier New", 10.5, true, false, false), new TextRun("arbour", "Arial", 8, true, false, false)).Element(Rdl + "Style")!;
        double Points(string name) => double.Parse(((string)style.Element(Rdl + name)!)[..^2], System.Globalization.CultureInfo.InvariantCulture);

        Assert.That(Points("PaddingBottom"), Is.LessThanOrEqualTo(-Points("PaddingTop") - 12 + 0.1));
    }

    // Only the first of the lines typed fits in the box, and plain text prints it alone.
    [Test]
    public void TwoLinesTyped_StayPlain() =>
        Assert.That((string?)Motto(6000, Harbour, Town with { Text = "\nthe oldest town" }).Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.Null);

    // Crystal cuts the line at the box's edge, where html would break it.
    [Test]
    public void RunsWiderThanTheBox_StayOnOneLine()
    {
        var motto = Motto(1500, Harbour, Town);

        Assert.Multiple(() =>
        {
            Assert.That((string?)motto.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.Null);
            Assert.That((string?)motto.Descendants(Rdl + "NoWrap").SingleOrDefault(), Is.EqualTo("true"));
        });
    }

    // The value may be wider than the room left, and html would lose the words that do not fit.
    [Test]
    public void ALabelBeforeAField_StaysOnOneLine()
    {
        var label = Motto(3000, new TextRun("Reference: ", "Arial", 10, true, false, false), new TextRun("{Code}", "Arial", 10, false, false, false));

        Assert.Multiple(() =>
        {
            Assert.That((string?)label.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.Null);
            Assert.That((string?)label.Descendants(Rdl + "NoWrap").SingleOrDefault(), Is.EqualTo("true"));
        });
    }

    // Room kept back at the right, as for text that breaks into lines, would break this line.
    [Test]
    public void RunsThatFit_HaveTheWholeBox()
    {
        var motto = Motto(3200, Harbour, Town);

        Assert.Multiple(() =>
        {
            Assert.That((string?)motto.Element(Rdl + "Style")!.Element(Rdl + "Format"), Is.EqualTo("html"));
            Assert.That(motto.Descendants(Rdl + "PaddingRight").Concat(motto.Descendants(Rdl + "LineBreaks")).Concat(motto.Descendants(Rdl + "WrapInset")), Is.Empty);
        });
    }
}
