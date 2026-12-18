using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;
using NUnit.Framework;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A font the machine has not got prints in the family Windows puts in its place, which goes by
/// the kind of font the report recorded: Crystal prints a heading in Elephant, a roman face, in
/// Times New Roman, and one in Monotype Corsiva, a script, in Arial.
/// </summary>
[TestFixture]
public class MissingFontTests
{
    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    [Test]
    public async Task AFontTheEngineHasNotGot_IsMissing_AndOneItIsGivenIsNot()
    {
        const string name = "Crystal Test Face";
        Assert.That(await InstalledFonts.HasAsync(name), Is.False);

        string? file = Directory.EnumerateFiles(Majorsilence.Forms.Drawing.FontResourceLoader.GetFontDirectory(), "*Mono*.ttf").FirstOrDefault();
        Assume.That(file, Is.Not.Null);
        PdfFonts.RegisterFont(name, file);
        Assert.That(await InstalledFonts.HasAsync(name), Is.True);
    }

    [Test]
    public void OnlyMissingFonts_AreReplaced_InObjectsRunsAndSubreports()
    {
        TextObject Text(string face) => new()
        {
            Name = "Heading", Text = "Notice of sale", Bounds = new(0, 0, 4000, 300),
            Format = new ObjectFormat { FontName = face, FontSize = 12, Italic = true },
            Runs = [new TextRun("Notice ", face, 12, false, true, false), new TextRun("of sale", "Arial", 12, false, false, false)],
        };
        ReportDefinition Report(params ReportObject[] objects) => new()
        {
            FontStandIns = new Dictionary<string, string> { ["Elephant"] = "Times New Roman", ["Verdana"] = "Arial" },
            Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 600, Objects = [.. objects] }],
        };
        var inner = Text("Elephant");
        var missing = Text("Elephant");
        var there = Text("Verdana");
        var report = Report(missing, there, new SubreportObject { Name = "Sub", SubreportName = "Sub", Report = Report(inner) });

        RenderPrep.ReplaceMissingFonts(report, f => f == "Elephant");

        Assert.Multiple(() =>
        {
            Assert.That(missing.Format.FontName, Is.EqualTo("Times New Roman"));
            Assert.That(missing.Format.Italic, Is.True);
            Assert.That(missing.Runs.Select(r => r.FontName), Is.EqualTo(new[] { "Times New Roman", "Arial" }));
            Assert.That(there.Format.FontName, Is.EqualTo("Verdana"));
            Assert.That(inner.Format.FontName, Is.EqualTo("Times New Roman"));
        });
    }
}
