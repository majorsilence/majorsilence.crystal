using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A field's own line spacing. A letter's address, a formula of four lines, set to one and a
/// quarter prints its lines that far apart in Crystal.
/// </summary>
[TestFixture]
public class FieldLineSpacingTests
{
    // The payload of a field's string format record (tag 250) with this spacing.
    private static TslvRecord StringFormat(params byte[] spacing) =>
        new() { Tag = 250, Data = [1, .. new byte[17], .. spacing, 0, 0, 0, 0] };

    [Test]
    public void AFieldsLineSpacing_IsRead()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RptParser.StringLineSpacing(StringFormat(0x01, 0, 0, 0)), Is.EqualTo(1.0));
            Assert.That(RptParser.StringLineSpacing(StringFormat(0x01, 0x40, 0, 0)), Is.EqualTo(1.25));
            Assert.That(RptParser.StringLineSpacing(StringFormat(0x02, 0, 0, 0)), Is.EqualTo(2.0));
            Assert.That(RptParser.StringLineSpacing(StringFormat(0, 0, 0, 0)), Is.EqualTo(1.0));
            Assert.That(RptParser.StringLineSpacing(new TslvRecord { Tag = 250, Data = new byte[16] }), Is.EqualTo(1.0));
        });
    }

    // A placed field's records: its own (tag 159), a string format with this spacing, its end.
    [Test]
    public void AFieldsLines_AreSetAtItsSpacing()
    {
        byte[] inner = StringFormat(0x01, 0x40, 0, 0).Data;
        List<TslvRecord> records =
        [
            new() { Tag = 159 },
            new() { Tag = 251, Data = [0xE0, 0xFA, 0, 0, 0, 0, 0, (byte)inner.Length, .. inner.Select(b => (byte)(b ^ 0xFA))] },
            new() { Tag = 160 },
        ];
        var field = RptParser.FieldObjectFrom(records);

        Assert.That(field!.Format.LineSpacing, Is.EqualTo(1.25));
    }

    [TestCase(1.0)]
    [TestCase(1.25)]
    public void TheLinesHeight_IsTheFontsByTheSpacing(double spacing)
    {
        XElement Style(double s) => XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Sections =
            [
                new Section
                {
                    Type = SectionType.ReportHeader, HeightTwips = 1000,
                    Objects = [new FieldObject { Name = "Address", FieldName = "Address", Bounds = new(0, 0, 4000, 1000),
                        Format = new ObjectFormat { FontName = "Arial", FontSize = 10, LineSpacing = s } }],
                },
            ],
        })).Descendants().First(e => e.Name.LocalName == "LineHeight");
        double Height(double s) => double.Parse(Style(s).Value.Replace("pt", ""), CultureInfo.InvariantCulture);

        Assert.That(Height(spacing), Is.EqualTo(Height(1.0) * spacing).Within(0.01));
    }
}
