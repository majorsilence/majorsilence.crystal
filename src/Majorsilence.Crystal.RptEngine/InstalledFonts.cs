using System.Collections.Concurrent;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine;

/// <summary>
/// Whether the render engine has a font family to draw with: installed, bundled, or registered
/// by the host. The engine has no call that says, and draws a family it lacks in its default
/// one, so two letters are printed, one in the family and one in a family nobody has, and the
/// family is there when the PDF holds more than one font.
/// </summary>
internal static class InstalledFonts
{
    private const string NoSuchFamily = "No Such Family 7c1f";

    // Only what was found is remembered: a host may register a missing font later.
    private static readonly ConcurrentDictionary<string, bool> s_found = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<bool> HasAsync(string family)
    {
        if (s_found.ContainsKey(family)) return true;
        if (await FontsOfAsync(family) < 2) return false;
        s_found[family] = true;
        return true;
    }

    private static async Task<int> FontsOfAsync(string family)
    {
        string Letter(string name, string face) =>
            $"""<Textbox Name="{name}"><Height>0.3in</Height><Width>1in</Width><Style><FontFamily>{SecurityElement.Escape(face)}</FontFamily></Style><Value>A</Value></Textbox>""";
        string rdl =
            $"""
             <Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition">
               <PageHeight>2in</PageHeight><PageWidth>2in</PageWidth><Width>1in</Width>
               <Body><Height>1in</Height><ReportItems>{Letter("Asked", family)}{Letter("Missing", NoSuchFamily)}</ReportItems></Body>
             </Report>
             """;
        using var report = await new RDLParser(rdl) { SkipDatabaseSchemaValidation = true }.Parse();
        await report.RunGetData(null);
        using var gen = new MemoryStreamGen();
        await report.RunRender(gen, OutputPresentationType.PDF);
        string pdf = Encoding.Latin1.GetString(((MemoryStream)gen.GetStream()).ToArray());
        // A font's own file names it in a subset's tag, "ABCDEF+Arial", which is not its name.
        return Regex.Matches(pdf, @"/BaseFont\s*/(?:[A-Z]{6}\+)?([^\s/<>\[\]()]+)").Select(m => m.Groups[1].Value).Distinct().Count();
    }
}
