using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A group whose condition field is empty (its tag-229 record names no field) is no group:
/// the runtime lists neither it nor its areas, and prints none of their sections. A report
/// left with such a group prints its other areas alone; its group sections, kept and written
/// into the table's header and footer, printed a whole page Crystal leaves blank.
/// </summary>
[TestFixture]
public class GroupWithoutFieldTests
{
    private static byte[] Mutf8(string s)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s + "\0");
        return [0, 0, (byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes];
    }

    private static TslvRecord Group(string field, int number) => new()
    {
        Tag = 229,
        Data = [.. Mutf8(field), 0, 0, 0, 0, 0, 0, .. Mutf8("Others"), 0, 0, 0, 1,
                .. Mutf8($"@Group #{number} Order"), 1, 0, 15, 0xFF, 0xFF],
    };

    // A group area pair at a level, with one header section and one footer section.
    private static IEnumerable<TslvRecord> GroupAreas(int level) =>
    [
        new() { Tag = 136, Data = [0, 0, 0, 0] },
        new() { Tag = 155, Data = [3, 0, (byte)level] },
        new() { Tag = 138, Data = [] },
        new() { Tag = 151, Data = [] },
        new() { Tag = 152, Data = [] },
        new() { Tag = 139, Data = [] },
        new() { Tag = 138, Data = [] },
        new() { Tag = 153, Data = [] },
        new() { Tag = 154, Data = [] },
        new() { Tag = 139, Data = [] },
        new() { Tag = 137, Data = [] },
    ];

    [Test]
    public void AGroupWithNoField_AndItsSections_AreLeftOut()
    {
        var report = RptParser.FromRecords([Group("", 1), Group("Orders.Region", 2), .. GroupAreas(0), .. GroupAreas(1)]);

        var groupSections = report.Sections
            .Where(s => s.Type is SectionType.GroupHeader or SectionType.GroupFooter).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(report.Groups.Select(g => (g.Level, g.FieldName)), Is.EqualTo(new[] { (0, "Region") }));
            Assert.That(groupSections, Has.Count.EqualTo(2), "only the real group's header and footer");
            Assert.That(groupSections.Select(s => s.GroupLevel), Is.All.EqualTo(0), "the real group's sections at its level");
        });
    }

    [Test]
    public void GroupsWithFields_KeepAllTheirSections()
    {
        var report = RptParser.FromRecords([Group("Orders.Country", 1), Group("Orders.Region", 2), .. GroupAreas(0), .. GroupAreas(1)]);

        Assert.Multiple(() =>
        {
            Assert.That(report.Groups.Select(g => g.Level), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(report.Sections.Where(s => s.Type is SectionType.GroupHeader).Select(s => s.GroupLevel),
                Is.EqualTo(new[] { 0, 1 }));
        });
    }
}
