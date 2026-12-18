using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Keep Together on the Details area: all of a record's sections print on one page. Without it
/// Crystal places them one by one.
/// </summary>
[TestFixture]
public class AreaKeepTogetherTests
{
    private static ReportDefinition Corpus(string name)
    {
        string path = Path.GetFullPath($"../../../../rpt-corpus/{name}", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True, $"{name} not found — run scripts/download-test-rpts.sh");
        return RptParser.Parse(path).Report!;
    }

    [Test]
    public void AnAreasKeepTogether_IsRead()
    {
        // Of its group areas, the header and the footer of two sections set it and those of one
        // do not; nor does its details area.
        var report = Corpus("souvikduttachoudhury__CustomFunctions.rpt");
        var groupAreas = report.Sections.Where(s => s.Type is SectionType.GroupHeader or SectionType.GroupFooter)
            .GroupBy(s => (s.Type, s.GroupLevel)).ToList();

        Assert.That(groupAreas.Select(a => a.Count()), Has.Some.EqualTo(2).And.Some.EqualTo(1));
        foreach (var area in groupAreas)
            Assert.That(area.Select(s => s.AreaKeepTogether), Is.All.EqualTo(area.Count() > 1), area.Key.ToString());
        Assert.That(report.Sections.Where(s => s.Type == SectionType.Details).Select(s => s.AreaKeepTogether), Is.All.False);
    }

    private static string? RowsTogether(bool areaKeeps, int sections)
    {
        Section Band(SectionType type, bool keeps = false) => new()
        {
            Type = type, HeightTwips = 240, AreaKeepTogether = keeps, KeepTogether = false,
            Objects = [new FieldObject { FieldName = "Owner", Bounds = new(0, 0, 1440, 240) }]
        };
        var doc = XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Owner", ColumnName = "Owner", DataType = "String" }],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Owner" }],
            Sections = [Band(SectionType.GroupHeader), .. Enumerable.Range(0, sections).Select(_ => Band(SectionType.Details, areaKeeps))]
        }));
        return doc.Descendants().SingleOrDefault(e => e.Name.LocalName == "KeepDetailRowsTogether")?.Value;
    }

    // Its sections' own Keep Together is off: the area's is another setting.
    [TestCase(true, 2, "true")]
    [TestCase(false, 2, "false")]
    [TestCase(true, 1, null)]
    public void ARecordsSections_StayTogether_WhereTheirAreaKeepsThem(bool areaKeeps, int sections, string? expected) =>
        Assert.That(RowsTogether(areaKeeps, sections), Is.EqualTo(expected));
}
