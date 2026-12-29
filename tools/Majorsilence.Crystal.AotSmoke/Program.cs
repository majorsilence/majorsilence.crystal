// Checks a Native AOT build of the render path against the normal runtime:
//
//   aotsmoke render <rpt-dir> <out-dir>     renders every .rpt, with made-up rows, to every format
//   aotsmoke compare <out-dir> <out-dir>    compares two such folders
//
// The engine finds the functions and types an expression names by reflection, which a Native
// AOT build may have trimmed away, and the compiler cannot say whether it did. So render once
// on the normal runtime and once from a build published with -p:PublishAot=true, and compare
// (scripts/compare-aot.sh does it all).
//
// Exits 1 when a report failed to render or two folders differ, and 2 on bad arguments.

using System.Data;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.AotSmoke;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.RptEngine;
using Majorsilence.Crystal.Runtime;

if (args is ["compare", var left, var right] && Directory.Exists(left) && Directory.Exists(right))
    return RenderComparison.Run(left, right);

if (args is not ["render", var rptDir, var renderDir] || !Directory.Exists(rptDir))
{
    Console.Error.WriteLine("usage: aotsmoke render <rpt-dir> <out-dir> | compare <out-dir> <out-dir>");
    return 2;
}

string root = Path.GetFullPath(rptDir), outDir = Path.GetFullPath(renderDir);
Directory.CreateDirectory(outDir);
ReportEngine.Init();

int rendered = 0, failed = 0;
foreach (var file in Directory.EnumerateFiles(root, "*.rpt", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
{
    string name = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '_');
    foreach (var format in Enum.GetValues<ExportFormat>())
    {
        string target = Path.Combine(outDir, $"{name}.{format}");
        try
        {
            var definition = RptParser.Parse(file).Report ?? throw new InvalidDataException("not parsed");
            var overrides = new RuntimeOverrides { Data = Rows(definition) };
            StopTheClock(definition, overrides);
            foreach (var sub in SubreportsOf(definition))
                overrides.SubreportData[sub.ReportName.Length > 0 ? sub.ReportName : sub.SubreportName] = Rows(sub.Report!);

            using var rpt = File.OpenRead(file);
            var result = await new ReportEngine().ExportWithWarningsAsync(rpt, overrides, format);
            File.WriteAllBytes($"{target}.{result.Extension}", result.Bytes);
            rendered++;
        }
        catch (Exception ex)
        {
            // Kept beside the renders, so that a failure on one runtime only is a difference.
            File.WriteAllText($"{target}.error.txt", $"{ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine($"{name} {format}: {ex.GetType().Name}: {ex.Message}");
            failed++;
        }
    }
}

Console.WriteLine($"rendered {rendered}, {failed} failed");
return failed == 0 ? 0 : 1;

// The time of day a report prints would differ between any two runs: the fields that show it
// are suppressed (a date field too, as a CSV writes it with its time), and formulas that read
// it get a fixed one.
static void StopTheClock(ReportDefinition report, RuntimeOverrides overrides)
{
    foreach (var definition in SubreportsOf(report).Select(s => s.Report!).Prepend(report))
    {
        foreach (var field in definition.Sections.SelectMany(s => s.Objects).OfType<FieldObject>())
            if (field.Name.Length > 0 && field.FieldName.ToLowerInvariant()
                is "print time" or "data time" or "modification time" or "print date" or "data date" or "modification date")
                overrides.Suppress[field.Name] = true;

        foreach (var formula in definition.Fields.OfType<FormulaField>())
        {
            string text = Regex.Replace(formula.FormulaText, @"\b(CurrentDateTime|Now)\b(\s*\(\s*\))?",
                "DateTime(2024, 1, 15, 13, 30, 0)", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\b(CurrentTime|PrintTime|DataTime|ModificationTime)\b", "Time(13, 30, 0)", RegexOptions.IgnoreCase);
            if (text != formula.FormulaText)
                overrides.FormulaFieldText[formula.Name] = text;
        }
    }
}

static IEnumerable<SubreportObject> SubreportsOf(ReportDefinition report) =>
    report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Where(s => s.Report is not null);

// Twelve rows of each column's declared type, the same on every run. Every value comes three
// times, so that groups hold more than one record.
static DataTable Rows(ReportDefinition report)
{
    var table = new DataTable();
    foreach (var field in report.Fields.OfType<DatabaseField>())
        if (field.ColumnName.Length > 0 && !table.Columns.Contains(field.ColumnName))
            table.Columns.Add(field.ColumnName, field.DataType switch
            {
                "Float64" or "Double" or "Decimal" => typeof(double),
                "Int32" or "Int16" or "Int64" or "Integer" => typeof(int),
                "DateTime" => typeof(DateTime),
                "Boolean" => typeof(bool),
                _ => typeof(string)
            });

    for (int row = 0; row < 12 && table.Columns.Count > 0; row++)
    {
        int n = row / 3;
        var values = new object[table.Columns.Count];
        for (int c = 0; c < values.Length; c++)
        {
            var type = table.Columns[c].DataType;
            values[c] = type == typeof(double) ? 1234.5 * (n + 1) + c
                : type == typeof(int) ? n + 1
                : type == typeof(DateTime) ? new DateTime(2024, 1 + n, 15, 13, 30, 0)
                : type == typeof(bool) ? n % 2 == 0
                : $"Text {(char)('A' + n)}";
        }
        table.Rows.Add(values);
    }
    return table;
}
