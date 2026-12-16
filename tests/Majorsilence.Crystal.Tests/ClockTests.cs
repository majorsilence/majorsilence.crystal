using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Which times get the space Crystal prints before an hour of one digit: those on a 12-hour clock
/// without a leading zero, not set against the right edge, where it would not show.
/// </summary>
[TestFixture]
public class ClockTests
{
    [TestCase("h':'mmtt", HorizontalAlignment.Left, true)]
    [TestCase("dd'/'MM'/'yyyy'  'h':'mmtt", HorizontalAlignment.Center, true)]
    [TestCase("h':'mmtt", HorizontalAlignment.Right, false)]
    [TestCase("hh':'mmtt", HorizontalAlignment.Left, false)]
    [TestCase("HH':'mm", HorizontalAlignment.Left, false)]
    [TestCase("dd' the'", HorizontalAlignment.Left, false)]
    public void ATimesFormat_PadsItsHour(string format, HorizontalAlignment align, bool pads)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Seen", ColumnName = "Seen", DataType = "DateTime" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects =
                [new FieldObject { FieldName = "Seen", Bounds = new(0, 0, 1440, 240),
                    Format = new ObjectFormat { FormatString = format, HAlign = align } }] }]
        }));
        string written = doc.Descendants().First(e => e.Name.LocalName == "Format").Value;

        Assert.That(written.StartsWith('='), Is.EqualTo(pads), written);
        if (!pads) Assert.That(written, Is.EqualTo(format));
    }
}
