using System.Text;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// The family a font prints in where it is not installed, which goes by the kind of font the
/// report recorded beside its name: Crystal prints a heading in Elephant, a roman face, in Times
/// New Roman, and one in Monotype Corsiva, a script, in Arial.
/// </summary>
[TestFixture]
public class FontStandInTests
{
    [TestCase("Elephant", 0x10, 2, "Times New Roman")]
    [TestCase("Monotype Corsiva", 0x40, 2, "Arial")]
    [TestCase("Line Printer", 0x30, 1, "Courier New")]
    [TestCase("Some Cheque Font", 0x00, 0, "Arial")]
    [TestCase("@Arial Unicode MS", 0x20, 2, "Malgun Gothic")]
    public void AMissingFontsStandIn_GoesByItsKind(string name, int family, int pitch, string expected) =>
        Assert.That(RptParser.StandInFor(name, (byte)family, (byte)pitch), Is.EqualTo(expected));

    private static TslvRecord Font(string name, byte family, byte pitch)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name + "\0");
        return new TslvRecord { Tag = 8, Data = [0, 0, 0, (byte)bytes.Length, .. bytes, family, pitch, 1, 0, 10, 0, 0, 0, 0, 0, 0, 1, 0x90] };
    }

    [Test]
    public void TheReportsFonts_AreReadWithTheirStandIns()
    {
        var report = RptParser.FromRecords([Font("Elephant", 0x10, 2), Font("Arial", 0x10, 0), Font("Wingdings", 0, 0)]);

        // Every Windows has Arial, whatever kind the report says it is, and Wingdings has no letters.
        Assert.That(report.FontStandIns, Is.EqualTo(new Dictionary<string, string> { ["Elephant"] = "Times New Roman" }));
    }
}
