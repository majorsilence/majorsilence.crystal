using Avalonia.Controls;
using Majorsilence.Crystal.RptEngine;
using Majorsilence.Forms;
using Majorsilence.Reporting.Rdl;
using Majorsilence.Reporting.RdlViewer;
using AvaloniaUserControl = Avalonia.Controls.UserControl;
using FormsPanel = Majorsilence.Forms.Panel;

namespace Majorsilence.Crystal.UI;

/// <summary>
/// Avalonia control hosting Majorsilence.Reporting's Majorsilence.Forms report viewer
/// (<see cref="RdlViewer"/> with its <see cref="ViewerToolstrip"/>: page navigation, zoom,
/// find, print and export), exposing an API shaped like a typical WinForms report-viewer
/// control: a report-document abstraction in, a <see cref="ReportLoaded"/> event out.
/// </summary>
public class RptReportViewer : AvaloniaUserControl
{
    private string? _tempDir;

    public RptReportViewer()
    {
        FormsViewer = new RdlViewer { Dock = DockStyle.Fill };
        var root = new FormsPanel { Dock = DockStyle.Fill };
        // Fill goes in first so the toolstrip docks above it.
        root.Controls.Add(FormsViewer);
        root.Controls.Add(new ViewerToolstrip(FormsViewer) { Dock = DockStyle.Top });
        Content = root.ToAvaloniaControl();
    }

    /// <summary>Raised once a report has been loaded, its data pushed and its pages built.</summary>
    public event EventHandler? ReportLoaded;

    /// <summary>
    /// The Majorsilence.Forms viewer inside this control, for what this wrapper does not
    /// surface itself: zoom, scroll mode, find, hyperlink and page-navigation events.
    /// </summary>
    public RdlViewer FormsViewer { get; }

    /// <summary>The number of pages the most recent load built.</summary>
    public int PageCount => FormsViewer.PageCount;

    /// <summary>The overrides the most recent load skipped because they named nothing in the report.</summary>
    public IReadOnlyList<string> Warnings { get; private set; } = [];

    /// <summary>
    /// Loads the report: converted, its data pushed and its parameters set as
    /// <c>Majorsilence.Crystal.RptEngine</c>'s <c>ReportEngine</c> does for an export, so the
    /// viewer shows the pages an export prints.
    /// </summary>
    public async Task SetReportAsync(RptReportDocument document)
    {
        ReportEngine.Init();

        CleanUpTempDir();
        string tempDir = Path.Combine(Path.GetTempPath(), "crystal-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        _tempDir = tempDir;

        PreparedReport prepared;
        using (var rpt = document.OpenRpt())
            prepared = await new ReportEngine().PrepareAsync(rpt, document.Overrides, tempDir);
        Warnings = prepared.Warnings;

        // Subreports are resolved as <name>.rdl files in the folder PrepareAsync wrote them to.
        FormsViewer.Folder = tempDir;
        FormsViewer.SetReportParameters(new Dictionary<string, string>());
        FormsViewer.SourceRdlNoLoad = prepared.Rdl;
        Report engineReport = await FormsViewer.Report()
            ?? throw new InvalidOperationException("The converted report could not be loaded by the report engine.");

        await prepared.PushDataAsync(engineReport);

        // Typed values on the report's own parameters, which the viewer runs with and shows in
        // its parameter panel.
        if (prepared.Parameters is not null && engineReport.UserReportParameters is { } userParameters)
        {
            foreach (UserReportParameter parameter in userParameters)
                if (prepared.Parameters.Contains(parameter.Name))
                    await parameter.SetValueAsync(prepared.Parameters[parameter.Name]!);
        }

        // Rebuild runs the data and lays the pages out again, now with the pushed data.
        await FormsViewer.Rebuild();
        ReportLoaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Re-renders against the same already-loaded report (e.g. after changing parameters).</summary>
    public Task ReloadAsync() => FormsViewer.Rebuild();

    /// <summary>Exports the loaded report: PDF, TIF, CSV, RTF, Excel, XML, HTML or MHTML.</summary>
    public Task SaveAsAsync(string fileName, OutputPresentationType type) => FormsViewer.SaveAs(fileName, type);

    private void CleanUpTempDir()
    {
        if (_tempDir is null) return;
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
        _tempDir = null;
    }
}
