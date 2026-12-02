using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using NUnit.Framework;

namespace Majorsilence.Crystal.Tests;

/// <summary>
/// A column several tables share ("name" in a customer, a city and a country table) is listed
/// in the field dictionary once for each table it is read from, by column only. Each reference
/// that names a table gives that table to one of those fields, so that each table's column is
/// read and not the first table's for all of them.
/// </summary>
[TestFixture]
public class SharedColumnTableTests
{
    private static ReportDefinition ParseExternal(string stem)
    {
        string path = Path.GetFullPath($"../../../../rpt-corpus-external/{stem}.rpt", AppContext.BaseDirectory);
        Assume.That(File.Exists(path), Is.True,
            "Corpus file not found - run scripts/download-test-rpts.sh --with-rpt-rs");
        var result = RptParser.Parse(path);
        Assert.That(result.Success, Is.True);
        return result.Report!;
    }

    private static List<string> TablesOf(ReportDefinition report, string column) =>
        report.Fields.OfType<DatabaseField>().Where(f => f.ColumnName == column).Select(f => f.TableName).ToList();

    // The statement's address formula reads "{customer.name} & ... & {city.name} & ... &
    // {country.name}". The customer's field took its table from the page; the city and the
    // country were left with no table, so both read the customer's name.
    [Test]
    public void AFormulaNamingAnotherTablesColumn_GivesThatTableToAFieldOfItsOwn()
    {
        var tables = TablesOf(ParseExternal("meridian_sales__01_customer_statement"), "name");

        Assert.That(tables, Does.Contain("customer").And.Contain("city").And.Contain("country"));
    }

    // A catalog grouped on its division's, group's and class's name: each group reads one of
    // the dictionary's own fields of the column, rather than a field added beside them while
    // those stay without a table.
    [Test]
    public void AGroupOnASharedColumn_TakesTheDictionarysFieldOfThatColumn()
    {
        var tables = TablesOf(ParseExternal("meridian_sales__02_product_catalog"), "name");

        Assert.That(tables, Has.Count.EqualTo(5));
        Assert.That(tables, Does.Contain("cat_division").And.Contain("cat_group").And.Contain("cat_class"));
    }

    // A details section shown only where one table's code equals another's names both in its
    // suppress formula and nowhere else; each field of the column takes one of the tables.
    [Test]
    public void ASectionFormulaNamingTwoTablesColumns_GivesEachFieldOneOfThem()
    {
        var fields = new List<DatabaseField>
        {
            new() { Name = "Code", ColumnName = "Code" },
            new() { Name = "Code", ColumnName = "Code" },
        };

        RptParser.BackfillTableNamesFromSectionFormulas(fields, ["{Header.Code} <> {Line.Code}"]);

        Assert.That(fields.Select(f => f.TableName), Is.EqualTo(new[] { "Header", "Line" }));
    }

    // A reference to a table a field already has, or to a column the report has no field of,
    // changes nothing.
    [Test]
    public void AReferenceToATableAlreadyGiven_LeavesTheOpenFieldOpen()
    {
        var fields = new List<DatabaseField>
        {
            new() { Name = "Code", ColumnName = "Code", TableName = "Header" },
            new() { Name = "Code", ColumnName = "Code" },
        };

        RptParser.BackfillTableNamesFromSectionFormulas(fields, ["{Header.Code} = \"A\" and {Other.Amount} > 0"]);

        Assert.That(fields.Select(f => f.TableName), Is.EqualTo(new[] { "Header", "" }));
    }

    // A letter's "Account: {Listing.Code}", a column the listing and the balances share and
    // placed nowhere else: the embedded field takes the listing's table, as Crystal prints it.
    [Test]
    public void AFieldEmbeddedInATextObject_GivesItsTableToAFieldOfTheColumn()
    {
        var fields = new List<DatabaseField>
        {
            new() { Name = "Code", ColumnName = "Code" },
            new() { Name = "Amount", ColumnName = "Amount", TableName = "Balances" },
        };
        var text = new Majorsilence.Crystal.Model.Objects.TextObject
        {
            Name = "Text1", Text = "Account: {Listing.Code}", Bounds = new(0, 0, 2000, 240),
        };

        RptParser.BackfillTableNamesFromSectionFormulas(fields, RptParser.TableNamingTexts([], [text]));

        Assert.That(fields[0].TableName, Is.EqualTo("Listing"));
    }
}
