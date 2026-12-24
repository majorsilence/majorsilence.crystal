using System.Collections;
using System.Data;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine;

/// <summary>
/// A report made ready for an engine report parsed from <see cref="Rdl"/> (see
/// <see cref="ReportEngine.PrepareAsync(Stream, RuntimeOverrides, string)"/>): the RDL, the
/// parameter values, and the data to push onto it.
/// </summary>
public sealed class PreparedReport
{
    private readonly ReportDefinition _report;
    private readonly RuntimeOverrides _overrides;
    private readonly List<string> _warnings;
    private readonly Dictionary<string, DataTable> _subreportData;
    private readonly bool _hasSubreports;

    internal PreparedReport(ReportDefinition report, RuntimeOverrides overrides, List<string> warnings,
        string rdl, IDictionary? parameters, Dictionary<string, DataTable> subreportData, bool hasSubreports)
    {
        _report = report;
        _overrides = overrides;
        _warnings = warnings;
        Rdl = rdl;
        Parameters = parameters;
        _subreportData = subreportData;
        _hasSubreports = hasSubreports;
    }

    /// <summary>The main report's RDL, without a connection string; its data comes from <see cref="PushDataAsync"/>.</summary>
    public string Rdl { get; }

    /// <summary>The parameter values by RDL parameter name, as the engine's <c>RunGetData</c> takes them.</summary>
    public IDictionary? Parameters { get; }

    /// <summary>The overrides that named nothing in the report and were skipped.</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>Pushes the main and subreport data onto a report parsed from <see cref="Rdl"/>.</summary>
    public async Task PushDataAsync(Report engineReport)
    {
        // The main report's data: per-table data joined here with the file's links, or one
        // table the caller joined already, given the qualified column names the RDL reads.
        DataTable? mainData = null;
        if (_overrides.TableData.Count > 0)
        {
            if (_overrides.Data is not null)
                _warnings.Add("Data: ignored, since TableData was given.");
            mainData = TableJoiner.Join(_report, _overrides.TableData, _warnings);
        }
        else if (_overrides.Data is not null)
        {
            mainData = TableJoiner.QualifyColumns(_report, _overrides.Data);
        }
        RenderStages.Mark(RenderStages.Join);
        if (mainData is not null)
        {
            mainData = await SelectionProbe.RankAsync(_report, Rdl, mainData, Parameters);
            if (_hasSubreports)
            {
                var stems = RenderPrep.SubreportDefinitionsByCompanion(_report);
                mainData = TableJoiner.AddBlankSubreports(_report, mainData,
                    sub => _subreportData.GetValueOrDefault(stems.First(s => ReferenceEquals(s.Value, sub.Report)).Key));
            }
            await engineReport.DataSets["DataSet1"].SetData(mainData);
        }
        RenderStages.Mark(RenderStages.SetData);

        // A subreport's data. The engine raises SubreportDataRetrieval as each subreport is
        // about to fetch its data, with the report switched to that subreport's definition, so
        // a table set on its dataset then is what it renders from; its Description is the
        // companion's stem, written for this. Each companion also carries a dataset no data
        // region reads, given one row here, because the engine draws a subreport's body only
        // when some dataset of it has a row: Crystal prints a subreport's headers and footers
        // however few rows it has (#38). With a handler attached the engine stops caching a
        // subreport's data between its instances, since the handler might change it.
        if (_hasSubreports)
        {
            engineReport.SubreportDataRetrieval += (_, e) =>
            {
                RenderStages.Mark(RenderStages.SubreportDataStart);
                if (e.Report.DataSets?[RdlConverter.RowSentinelDataSetName] is { } sentinel)
                    sentinel.SetData(ReportEngine.SentinelRow()).GetAwaiter().GetResult();
                if (e.Report.Description is string stem && _subreportData.TryGetValue(stem, out var table)
                    && e.Report.DataSets?["DataSet1"] is { } dataSet)
                    dataSet.SetData(table).GetAwaiter().GetResult();
                RenderStages.Mark(RenderStages.SubreportDataEnd);
            };
        }
    }
}
