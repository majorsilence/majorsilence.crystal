namespace Majorsilence.Crystal.RptEngine;

/// <summary>
/// Marks where each stage of preparing a render ends, for a measurement watching the render
/// it started (the memory measurement in the RptEngine tests, #43): the pushed data joined
/// or qualified, the selection probe, the ranks and runs, the data set on the engine, and the
/// engine's fetch, and around each subreport instance's data. The stages run inside
/// <see cref="ReportEngine.LoadAsync"/>, so they cannot be told apart from outside it.
/// The observer flows with the async call that set it, so a render nobody watches pays one
/// null check per mark.
/// </summary>
internal static class RenderStages
{
    private static readonly AsyncLocal<Action<string>?> s_observer = new();

    internal static Action<string>? Observer
    {
        get => s_observer.Value;
        set => s_observer.Value = value;
    }

    internal const string Convert = "convert";
    internal const string Join = "join/qualify";
    internal const string Probe = "probe";
    internal const string Ranks = "ranks";
    internal const string SetData = "SetData";
    internal const string Fetch = "fetch";
    internal const string SubreportDataStart = "subreport SetData start";
    internal const string SubreportDataEnd = "subreport SetData end";

    internal static void Mark(string stage) => s_observer.Value?.Invoke(stage);
}
