using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A group's bands print what Crystal prints for them: a group's name referred to as
/// "Group #N" alone, a footer of no height, and a total placed clear of its column.
/// </summary>
[TestFixture]
public class GroupBandPlacementTests
{
    private static readonly XNamespace Rdl = "http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition";

    // An order list grouped on region, an amount beside each customer and a total for each region.
    private static ReportDefinition Orders(Section footer, params ReportObject[] header) => new()
    {
        Fields =
        [
            new DatabaseField { Name = "Region", ColumnName = "Region", TableName = "Orders", DataType = "String" },
            new DatabaseField { Name = "Customer", ColumnName = "Customer", TableName = "Orders", DataType = "String" },
            new DatabaseField { Name = "Amount", ColumnName = "Amount", TableName = "Orders", DataType = "Float64" },
        ],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Region", TableName = "Orders" }],
        Sections =
        [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [.. header] },
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "CustomerField", FieldName = "Customer", Bounds = new(1080, 0, 2760, 221) },
                new FieldObject { Name = "AmountField", FieldName = "Amount", Bounds = new(3960, 0, 1260, 221) }] },
            footer,
        ]
    };

    private static Section Footer(int height, params ReportObject[] objects) =>
        new() { Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = height, Objects = [.. objects] };

    private static XDocument Converted(ReportDefinition report) => XDocument.Parse(new RdlConverter().Convert(report));

    private static XElement Band(XDocument rdl, string band) =>
        rdl.Descendants(Rdl + "TableGroup").First().Element(Rdl + band)!;

    private static double Points(string? measure) =>
        double.Parse(measure!.Replace("pt", ""), System.Globalization.CultureInfo.InvariantCulture);

    [Test]
    public void AFieldNamedGroupNumberAlone_PrintsTheGroupsName()
    {
        // Older reports name the group's name field "Group #1"; it printed as "[Group #1]".
        var rdl = Converted(Orders(Footer(0),
            new FieldObject { Name = "GroupName", FieldName = "Group #1", Bounds = new(0, 0, 1440, 240) }));

        Assert.That(Band(rdl, "Header").Descendants(Rdl + "Value").Select(v => v.Value),
            Does.Contain("=Fields!Region.Value").And.No.Contain("[Group #1]"));
    }

    [Test]
    public void GroupNumberAloneInAText_PrintsTheGroupsName()
    {
        // "{Group #1} - {Orders.Customer}" printed "{Group #1} - " and the customer.
        var rdl = Converted(Orders(Footer(0),
            new TextObject { Name = "Caption", Text = "{Group #1} - {Orders.Customer}", Bounds = new(0, 0, 4320, 240) }));

        string caption = Band(rdl, "Header").Descendants(Rdl + "Value").Select(v => v.Value)
            .Single(v => v.Contains("Customer"));
        Assert.That(caption, Does.StartWith("=Fields!Region.Value & \" - \"").And.Not.Contain("Group #1"));
    }

    [Test]
    public void AnEmptyFooterOfNoHeight_TakesNoRoom()
    {
        // Closed up in Crystal, it was given a line of its own, which doubled the pitch of a
        // group that changes on every record.
        var rdl = Converted(Orders(Footer(0)));

        Assert.That(Band(rdl, "Footer").Descendants(Rdl + "TableRow").Select(r => r.Element(Rdl + "Height")?.Value),
            Is.EqualTo(new[] { "0pt" }));
    }

    [Test]
    public void AFooterHoldingSomethingWithNoHeight_KeepsALine()
    {
        var rdl = Converted(Orders(Footer(0,
            new FieldObject { Name = "Total", FieldName = "Amount", SummaryFunction = AggregateFunction.Sum,
                Bounds = new(3960, 0, 1260, 221) })));

        Assert.That(Band(rdl, "Footer").Descendants(Rdl + "TableRow").First().Element(Rdl + "Height")?.Value,
            Is.EqualTo("12pt"));
    }

    [Test]
    public void ATotalClearOfItsColumn_PrintsWhereItIsPlaced()
    {
        // The total stands under the customers, left of the amount column; it went into the
        // amount column, a column's width to the right of where Crystal prints it.
        var rdl = Converted(Orders(Footer(240,
            new TextObject { Name = "TotalLabel", Text = "Totals", Bounds = new(0, 0, 1680, 229) },
            new FieldObject { Name = "Total", FieldName = "Amount", SummaryFunction = AggregateFunction.Sum,
                Bounds = new(2520, 0, 1260, 185) })));

        var total = Band(rdl, "Footer").Descendants(Rdl + "Textbox")
            .Single(t => t.Element(Rdl + "Value")?.Value == "=Sum(Fields!Amount.Value)");
        Assert.That(Points(total.Element(Rdl + "Left")?.Value), Is.EqualTo(126).Within(0.1));
    }

    // Two labels over one column: the column's cell holds one, and the other went to the edge
    // of the next empty cell, or of a row of its own.
    [Test]
    public void ALabelWithNoColumnOfItsOwn_PrintsWhereItIsPlaced()
    {
        var rdl = Converted(Orders(Footer(0),
            new FieldObject { Name = "Name", FieldName = "Region", Bounds = new(1080, 0, 1440, 240) },
            new TextObject { Name = "Owing", Text = "Owing", Bounds = new(3960, 0, 600, 240) },
            new TextObject { Name = "Paid", Text = "Paid", Bounds = new(4620, 0, 600, 240) }));

        var paid = Band(rdl, "Header").Descendants(Rdl + "Textbox").Single(t => t.Element(Rdl + "Value")?.Value == "Paid");
        // From the table's left edge, where the first column starts.
        Assert.That(Points(paid.Element(Rdl + "Left")?.Value), Is.EqualTo((4620 - 1080) / 20.0).Within(0.1));
    }

    // A level's second header section has no cells of its own: its one label went into the
    // first column's.
    [Test]
    public void ALabelInASecondHeaderSection_PrintsWhereItIsPlaced()
    {
        var report = Orders(Footer(0), new FieldObject { Name = "Name", FieldName = "Region", Bounds = new(1080, 0, 1440, 240) });
        report.Sections.Insert(1, new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 300,
            Objects = [new TextObject { Name = "Note", Text = "Note", Bounds = new(1200, 60, 600, 240) }] });

        var note = Band(Converted(report), "Header").Descendants(Rdl + "Textbox").Single(t => t.Element(Rdl + "Value")?.Value == "Note");
        Assert.Multiple(() =>
        {
            Assert.That(Points(note.Element(Rdl + "Left")?.Value), Is.EqualTo(6).Within(0.1));
            Assert.That(Points(note.Element(Rdl + "Top")?.Value), Is.EqualTo(3).Within(0.1));
        });
    }

    [Test]
    public void ATotalUnderItsColumn_StaysInTheColumnsCell()
    {
        var rdl = Converted(Orders(Footer(240,
            new FieldObject { Name = "Total", FieldName = "Amount", SummaryFunction = AggregateFunction.Sum,
                Bounds = new(3960, 0, 1260, 185) })));

        var cells = Band(rdl, "Footer").Descendants(Rdl + "TableCell").ToList();
        Assert.That(cells, Has.Count.GreaterThan(1));
        Assert.That(cells.Last().Descendants(Rdl + "Value").Single().Value, Is.EqualTo("=Sum(Fields!Amount.Value)"));
    }

    // A list grouped on region whose details print only a subreport of each customer's orders,
    // closed by a rule in the subreport's report footer.
    private static ReportDefinition RegionsWithSubreport(params ReportObject[] header) => new()
    {
        Fields =
        [
            new DatabaseField { Name = "Region", ColumnName = "Region", TableName = "Orders", DataType = "String" },
            new DatabaseField { Name = "RegionName", ColumnName = "RegionName", TableName = "Orders", DataType = "String" },
        ],
        Groups = [new GroupDefinition { Level = 0, FieldName = "Region", TableName = "Orders" }],
        Sections =
        [
            new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [.. header] },
            new Section { Type = SectionType.Details, HeightTwips = 540, Objects = [
                new SubreportObject { Name = "Orders", SubreportName = "Orders", Bounds = new(120, 120, 11000, 300), Report = OrdersSubreport() }] },
        ]
    };

    private static ReportDefinition OrdersSubreport() => new()
    {
        ReportTitle = "Orders",
        Fields = [new DatabaseField { Name = "OrderNo", ColumnName = "OrderNo", TableName = "OrderLines", DataType = "String" }],
        Sections =
        [
            new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                new FieldObject { Name = "OrderNoField", FieldName = "OrderNo", Bounds = new(120, 0, 1440, 221) }] },
            new Section { Type = SectionType.ReportFooter, HeightTwips = 220, Objects = [
                new LineObject { Name = "Rule", Bounds = new(120, 120, 11280, 0) }] },
        ]
    };

    [Test]
    public void ACaptionOverDetailsWithNoColumns_PrintsWhereItIsPlaced()
    {
        // With only a subreport in the details the table has no columns to place the caption
        // by: it went into the first of nine even columns, cut to its first words and drawn
        // at the table's edge.
        var rdl = Converted(RegionsWithSubreport(
            new TextObject { Name = "Caption", Text = "{Group #1} - {Orders.RegionName}", Bounds = new(120, 0, 3375, 240) }));

        var caption = Band(rdl, "Header").Descendants(Rdl + "Textbox")
            .Single(t => (t.Element(Rdl + "Value")?.Value ?? "").Contains("RegionName"));
        Assert.Multiple(() =>
        {
            Assert.That(Points(caption.Element(Rdl + "Left")?.Value), Is.EqualTo(6).Within(0.1));
            Assert.That(Points(caption.Element(Rdl + "Width")?.Value), Is.EqualTo(168.75).Within(0.1));
        });
    }

    [Test]
    public void ARuleInAReportFooter_Prints()
    {
        // The table's own footer row joined only the footer's text, and the rule closing each
        // customer's orders was lost.
        var footer = Converted(OrdersSubreport()).Descendants(Rdl + "Table").Single().Element(Rdl + "Footer");

        Assert.That(footer?.Descendants(Rdl + "Line").Count(), Is.EqualTo(1));
    }

    // Grouped on region, and named by a formula: what the group's name prints.
    private static ReportDefinition NamedByFormula(Section footer, params ReportObject[] header)
    {
        var report = Orders(footer, header);
        return new ReportDefinition
        {
            Fields = [.. report.Fields, new FormulaField { Name = "Group #1 Name", FormulaText = "if {Orders.Region} = 'N' then 'North'" }],
            Groups = [new GroupDefinition { Level = 0, FieldName = "Region", TableName = "Orders", NameFormula = "Group #1 Name" }],
            Sections = report.Sections,
        };
    }

    [Test]
    public void AGroupNamedByAFormula_PrintsTheFormula()
    {
        // The group's name field printed the region itself, and a group the formula names ""
        // printed its value where Crystal prints nothing.
        var rdl = Converted(NamedByFormula(Footer(0),
            new FieldObject { Name = "GroupName", FieldName = "Group #1", Bounds = new(0, 0, 1440, 240) }));

        Assert.That(Band(rdl, "Header").Descendants(Rdl + "Value").Select(v => v.Value),
            Does.Contain("=Fields!Group__1_Name.Value").And.No.Contain("=Fields!Region.Value"));
    }

    [Test]
    public void AFormulaReadingTheGroupsName_ReadsTheNameFormula()
    {
        // A footer suppressed where the group's name is empty: it read the region, never
        // empty, and printed under every group.
        var report = NamedByFormula(new Section
        {
            Type = SectionType.GroupFooter, GroupLevel = 0, HeightTwips = 240, SuppressFormula = "{@Group #1 Name} = ''",
            Objects = [new TextObject { Name = "Label", Text = "Totals", Bounds = new(0, 0, 1440, 240) }]
        });

        string hidden = Band(Converted(report), "Footer").Descendants(Rdl + "Hidden").First().Value;
        Assert.That(hidden, Does.Contain("Fields!Group__1_Name.Value").And.Not.Contain("Fields!Region.Value"));
    }

    [Test]
    public void AGroupNameFormulaHookedToTheGroup_NamesIt()
    {
        // A newer report's formula has a name of its own, and the group's record says where it
        // is among the formulas. One with no text says nothing.
        static byte[] Mutf8(string s) => [0, 0, 0, (byte)(s.Length + 1), .. System.Text.Encoding.ASCII.GetBytes(s + "\0")];
        static Majorsilence.Crystal.Parser.Chunks.TslvRecord Group(byte[] hook) => new()
        {
            Tag = 229,
            Data = [.. Mutf8("Orders.Placed"), 0, 0, 2, 0, 0, 0, .. Mutf8("Others"), 0, 0, 0, 1, .. Mutf8("@Group #1 Order"), 1, 0, 0, 0xFF, 0xFF, .. hook],
        };
        (string, string)?[] formulas = [null, ("Period Name", "'Period ' + {Orders.Period}"), ("Empty Name", " ")];
        ReportField[] fields = [new FormulaField { Name = "Period Name", FormulaText = "'Period ' + {Orders.Period}" }];
        string? Name(byte[] hook) => Majorsilence.Crystal.Parser.RptParser.NameFormulaOf(Group(hook), formulas, fields);

        Assert.Multiple(() =>
        {
            Assert.That(Name([.. Mutf8("@Group Name Formula"), 1, 0, 1]), Is.EqualTo("Period Name"));
            Assert.That(Name([.. Mutf8("@Group Name Formula"), 1, 0, 2]), Is.Null);
            Assert.That(Name([]), Is.Null);
        });
    }

    [Test]
    public void AGroupNameFormula_IsKeptAndNamesItsGroup()
    {
        // Crystal's Use a Formula as Group Name keeps the formula as "Group #N Name"; an empty
        // one is the group's own value, as are the other "Group #N" formulas.
        Assert.Multiple(() =>
        {
            Assert.That(Majorsilence.Crystal.Parser.RptParser.IsGroupNameFormula("Group #2 Name", "'North'"), Is.True);
            Assert.That(Majorsilence.Crystal.Parser.RptParser.IsGroupNameFormula("Group #2 Name", ""), Is.False);
            Assert.That(Majorsilence.Crystal.Parser.RptParser.IsGroupNameFormula("Group #2 Order", "'North'"), Is.False);
        });
    }
}
