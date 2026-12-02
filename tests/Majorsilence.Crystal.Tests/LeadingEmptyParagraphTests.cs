using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A text object's text is a run of paragraph records (tag 192), each followed by the static
/// text (tag 194) it holds, if any. Crystal prints every paragraph as a line, the empty ones
/// before the text too: a column of names typed after three empty paragraphs prints three
/// lines down its box.
/// </summary>
[TestFixture]
public class LeadingEmptyParagraphTests
{
    private static TslvRecord Paragraph() => new() { Tag = 192, Data = [] };

    private static TslvRecord Static(string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        var data = new byte[4 + bytes.Length + 1];
        BinaryPrimitives.WriteInt32BigEndian(data, bytes.Length + 1);
        bytes.CopyTo(data, 4);
        return new TslvRecord { Tag = 194, Data = data };
    }

    private static string TextOf(params TslvRecord[] body)
    {
        var records = new List<TslvRecord> { new() { Tag = 165, Data = [] } };
        records.AddRange(body);
        records.Add(new TslvRecord { Tag = 166, Data = [] });
        return ((TextObject)RptParser.ParseTextObject(records, 0, out _)!).Text;
    }

    [Test]
    public void EmptyParagraphsBeforeTheText_AreLinesOfTheText()
    {
        string text = TextOf(Paragraph(), Paragraph(), Paragraph(), Paragraph(), Static("Name"), Paragraph(), Paragraph(), Static("Title"));

        Assert.That(text, Is.EqualTo("\n\n\nName\n\nTitle"));
    }

    // Empty paragraphs after the text still print nothing.
    [Test]
    public void EmptyParagraphsAfterTheText_AreLeftOut()
    {
        string text = TextOf(Paragraph(), Static("Name"), Paragraph(), Paragraph());

        Assert.That(text, Is.EqualTo("Name"));
    }
}
