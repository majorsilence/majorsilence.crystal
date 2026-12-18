using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A text object set to Suppress If Duplicated keeps the flag in its tag-165 wrapper, in the
/// Int32 just past its tag-158 child. Its text is the same on every record, so in the details
/// Crystal prints it on the first record only, and again on the first of each group: a heading
/// set beside the first line of a list prints once, not on every line.
/// </summary>
[TestFixture]
public class TextSuppressIfDuplicatedTests
{
    // A tag-165 wrapper holding an empty tag-158 child of 68 bytes, then the flag and the
    // maximum number of lines (the bytes are xor-ed with the tag, 0x9E, as written).
    private static TslvRecord Wrapper(int flag)
    {
        var data = new byte[8 + 68 + 16];
        new byte[] { 0xF8, 0x9E, 0x07, 0x00, 0x00, 0x00, 0x00, 0x44 }.CopyTo(data, 0);
        for (int i = 8; i < 8 + 68; i++) data[i] = 0x9E;
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(76), flag);
        return new TslvRecord { Tag = 165, Data = data };
    }

    private static TslvRecord Static(string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        var data = new byte[4 + bytes.Length + 1];
        BinaryPrimitives.WriteInt32BigEndian(data, bytes.Length + 1);
        bytes.CopyTo(data, 4);
        return new TslvRecord { Tag = 194, Data = data };
    }

    private static TextObject Parse(int flag)
    {
        var records = new List<TslvRecord>
        {
            Wrapper(flag), new() { Tag = 192, Data = [] }, Static("Heading"), new() { Tag = 166, Data = [] },
        };
        return (TextObject)RptParser.ParseTextObject(records, 0, out _)!;
    }

    [Test]
    public void TheFlagAfterTheHeader_IsSuppressIfDuplicated()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Parse(1).Format.SuppressIfDuplicated, Is.True);
            Assert.That(Parse(0).Format.SuppressIfDuplicated, Is.False);
            Assert.That(Parse(1).Text, Is.EqualTo("Heading"));
        });
    }

    private static ReportDefinition Listing(bool grouped, bool duplicated) => new()
    {
        ReportTitle = "Listing",
        Fields =
        [
            new DatabaseField { Name = "T.Code", TableName = "T", ColumnName = "Code", DataType = "String" },
            new DatabaseField { Name = "T.Region", TableName = "T", ColumnName = "Region", DataType = "String" },
        ],
        Groups = grouped ? [new GroupDefinition { Level = 0, FieldName = "Region", TableName = "T" }] : [],
        Sections =
        [
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects =
            [
                new TextObject { Name = "Heading1", Text = "Codes", Bounds = new(0, 0, 1440, 240),
                    Format = new ObjectFormat { SuppressIfDuplicated = duplicated, IsTextObject = true } },
                new FieldObject { Name = "Code1", FieldName = "Code", Bounds = new(2880, 0, 1440, 240) },
            ] },
        ]
    };

    private static string? HiddenOfHeading(ReportDefinition report)
    {
        var doc = XDocument.Parse(new RdlConverter().Convert(report));
        var ns = doc.Root!.Name.Namespace;
        var box = doc.Descendants(ns + "Textbox").Single(t => (string?)t.Attribute("Name") == "Heading1");
        return box.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value;
    }

    [Test]
    public void InTheDetails_ItPrintsOnTheFirstRecordOnly()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HiddenOfHeading(Listing(grouped: false, duplicated: true)), Is.EqualTo("=RowNumber(Nothing) > 1"));
            Assert.That(HiddenOfHeading(Listing(grouped: false, duplicated: false)), Is.Null);
        });
    }

    [Test]
    public void InAGroupedReport_ItPrintsOnTheFirstRecordOfEachGroup()
    {
        Assert.That(HiddenOfHeading(Listing(grouped: true, duplicated: true)), Is.EqualTo("=RowNumber(\"Group1\") > 1"));
    }
}
