using System.Data;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// A chart level in original order is charted as the records come: a category starts
/// wherever its value changes from one record to the next, so a value that comes back is a
/// category again, and the series are listed in the order their values first appear.
/// </summary>
[TestFixture]
public class ChartRecordOrderTests
{
    private static ReportDefinition Report(GroupSortOrder category, GroupSortOrder series,
        SectionType chartIn = SectionType.ReportHeader, params GroupDefinition[] groups) => new()
    {
        Groups = [.. groups],
        Fields =
        [
            new DatabaseField { Name = "T.Period", TableName = "T", ColumnName = "Period", DataType = "Int32" },
            new DatabaseField { Name = "T.Year", TableName = "T", ColumnName = "Year", DataType = "Int32" },
            new DatabaseField { Name = "T.Amount", TableName = "T", ColumnName = "Amount", DataType = "Float64" },
        ],
        Sections =
        [
            new Section { Type = chartIn, HeightTwips = 4400, Objects =
            [
                new ChartObject
                {
                    Name = "Lines", Bounds = new(0, 0, 7200, 4320), Kind = ChartKind.Line, ChartIndex = 0,
                    CategoryFields = ["Period", "Year"], SeriesField = "Amount",
                    CategoryConditions = [GroupCondition.EachValue, GroupCondition.EachValue],
                    CategorySortOrders = [category, series]
                }
            ] }
        ]
    };

    private static DataTable Data(params (int Year, int Period)[] rows)
    {
        var data = new DataTable();
        data.Columns.Add("Period", typeof(int));
        data.Columns.Add("Year", typeof(int));
        data.Columns.Add("Amount", typeof(double));
        foreach (var (year, period) in rows)
            data.Rows.Add(period, year, 10.0);
        return data;
    }

    private static List<object> Column(DataTable data, string name) =>
        data.Rows.Cast<DataRow>().Select(r => r[name]).ToList();

    [Test]
    public void AMonthThatComesBackInTheNextYear_IsACategoryAgain()
    {
        var report = Report(GroupSortOrder.OriginalOrder, GroupSortOrder.OriginalOrder);
        var data = TableJoiner.AddChartOrders(report, Data((2019, 11), (2019, 12), (2020, 11), (2020, 12)));

        Assert.Multiple(() =>
        {
            Assert.That(Column(data, RdlConverter.ChartOrderField(0, 0)), Is.EqualTo(new object[] { 1, 2, 3, 4 }));
            Assert.That(Column(data, RdlConverter.ChartOrderField(0, 1)), Is.EqualTo(new object[] { 1, 1, 2, 2 }));
        });
    }

    [Test]
    public void RecordsNextToOneAnotherWithOneValue_ShareACategory_AndSeriesKeepTheirFirstPlace()
    {
        var report = Report(GroupSortOrder.OriginalOrder, GroupSortOrder.OriginalOrder);
        var data = TableJoiner.AddChartOrders(report, Data((2020, 11), (2019, 11), (2020, 12), (2019, 12)));

        Assert.Multiple(() =>
        {
            Assert.That(Column(data, RdlConverter.ChartOrderField(0, 0)), Is.EqualTo(new object[] { 1, 1, 2, 2 }));
            Assert.That(Column(data, RdlConverter.ChartOrderField(0, 1)), Is.EqualTo(new object[] { 1, 2, 1, 2 }));
        });
    }

    [Test]
    public void OnlyTheRowsTheSelectionKeeps_AreNumbered()
    {
        var report = Report(GroupSortOrder.OriginalOrder, GroupSortOrder.Ascending);
        var data = TableJoiner.AddChartOrders(report, Data((2019, 11), (2019, 7), (2019, 11), (2019, 12)),
            new HashSet<int> { 0, 2, 3 });

        Assert.Multiple(() =>
        {
            Assert.That(Column(data, RdlConverter.ChartOrderField(0, 0)), Is.EqualTo(new object[] { 1, DBNull.Value, 1, 2 }));
            Assert.That(data.Columns.Contains(RdlConverter.ChartOrderField(0, 1)), Is.False, "the sorted series has no place");
        });
    }

    [Test]
    public void AChartInAGroupsHeader_IsNumberedAfreshInEachInstance_InTheOrderTheGroupLeaves()
    {
        // Grouped by year, descending: 2020's records come first, each year's in the order
        // they came, and each year's chart counts its own categories from 1.
        var report = Report(GroupSortOrder.OriginalOrder, GroupSortOrder.OriginalOrder, SectionType.GroupHeader,
            new GroupDefinition { Level = 0, TableName = "T", FieldName = "Year", SortOrder = GroupSortOrder.Descending });
        var data = TableJoiner.AddChartOrders(report, Data((2019, 11), (2020, 3), (2019, 12), (2020, 3), (2020, 1)));

        Assert.Multiple(() =>
        {
            Assert.That(Column(data, RdlConverter.ChartOrderField(0, 0)), Is.EqualTo(new object[] { 1, 1, 2, 1, 2 }));
            Assert.That(Column(data, RdlConverter.ChartOrderField(0, 1)), Is.EqualTo(new object[] { 1, 1, 1, 1, 1 }));
        });
    }

    [Test]
    public void AChartWhoseLevelsAreSorted_LeavesTheDataAsItIs()
    {
        var table = Data((2019, 11), (2020, 11));
        Assert.That(TableJoiner.AddChartOrders(Report(GroupSortOrder.Ascending, GroupSortOrder.Descending), table), Is.SameAs(table));
    }
}
