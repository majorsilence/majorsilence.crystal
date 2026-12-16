using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace Majorsilence.Crystal.Tests;

// A report moved to another table can keep the first one's name in all its fields. None of its
// own tables is then one a field is read from, and its query was built from an empty list.
[TestFixture]
public class UnlistedTableTests
{
    private static ReportDefinition Report(params string[] tables) => new()
    {
        DataSources = [new DataSource { Name = "DS", Tables = [.. tables.Select(t => new TableDefinition
        {
            Name = t, Alias = t, Columns = [new ColumnDefinition { Name = "Street", DataType = "String" }],
        })] }],
        Fields = [new DatabaseField { Name = "Street", TableName = "Labels", ColumnName = "Street", DataType = "String" }],
        Sections = [new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
            new FieldObject { Name = "Street1", FieldName = "Street", TableName = "Labels", Bounds = new(0, 0, 2880, 240) }] }],
    };

    [Test]
    public void FieldsThatNameNoTableOfTheReport_KeepItsTables()
    {
        var report = Report("Labels;1");

        Assert.That(report.ReadsTable("Labels;1"), Is.True);
        Assert.That(new RdlConverter().Convert(report), Does.Contain("FROM [Labels;1]"));
    }

    // A table nothing reads is still left out where the report does list the one its fields name.
    [Test]
    public void ATableNothingReads_IsStillLeftOut()
    {
        var report = Report("Labels", "Spare");

        Assert.That(report.ReadsTable("Labels"), Is.True);
        Assert.That(report.ReadsTable("Spare"), Is.False);
    }
}
