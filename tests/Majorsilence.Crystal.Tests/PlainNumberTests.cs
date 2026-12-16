using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// Crystal prints a space before a number that has no currency symbol. Set against the right
/// edge it does not show; aligned left or centred, the number starts a space further in.
/// </summary>
[TestFixture]
public class PlainNumberTests
{
    private static string? Format(string format, HorizontalAlignment align)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(new ReportDefinition
        {
            Fields = [new DatabaseField { Name = "Amount", ColumnName = "Amount", DataType = "Float64" }],
            Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects =
                [new FieldObject { FieldName = "Amount", Bounds = new(0, 0, 1440, 240),
                    Format = new ObjectFormat { FormatString = format, HAlign = align } }] }]
        }));
        return doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Format")?.Value;
    }

    [TestCase(HorizontalAlignment.Left)]
    [TestCase(HorizontalAlignment.Center)]
    public void ANumberAlignedLeftOrCentred_HasASpaceBeforeIt(HorizontalAlignment align)
    {
        string format = Format("#,##0.00", align)!;

        Assert.That(1234.5.ToString(format, CultureInfo.InvariantCulture), Is.EqualTo(" 1,234.50"));
        Assert.That(0.0.ToString(format, CultureInfo.InvariantCulture), Is.EqualTo(" 0.00"));
        Assert.That((-1234.5).ToString(format, CultureInfo.InvariantCulture), Is.EqualTo("-1,234.50"));
    }

    [TestCase("#,##0.00", HorizontalAlignment.Right)]
    [TestCase("#,##0.00", HorizontalAlignment.Default)]
    [TestCase("\"$\"#,##0.00;\"$\"-#,##0.00", HorizontalAlignment.Left)]
    [TestCase("yyyy'-'MM'-'dd", HorizontalAlignment.Left)]
    public void AnyOtherFormat_IsAsItWas(string format, HorizontalAlignment align) =>
        Assert.That(Format(format, align), Is.EqualTo(format));
}
