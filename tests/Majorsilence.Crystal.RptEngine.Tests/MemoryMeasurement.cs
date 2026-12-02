using System.Data;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;

namespace Majorsilence.Crystal.RptEngine.Tests;

/// <summary>
/// What a render costs in memory and time, stage by stage, for large pushed data (#43): made-up
/// rows of (int, string, decimal, DateTime) rendered to PDF for four shapes of report built in
/// code. A measurement, not a check, so it is Explicit and never runs with the suite. Run one
/// shape per process, so that the process's peak working set is that shape's, in Release:
/// <code>
/// $env:MEASURE_ROWS = 100000   # default 100,000
/// $env:MEASURE_OUT = "C:\some\folder\memory.tsv"   # optional: appends one line per stage
/// dotnet test tests/Majorsilence.Crystal.RptEngine.Tests -c Release -f net11.0 `
///   --filter "FullyQualifiedName~MemoryMeasurement&amp;Name~SingleTable" --logger "console;verbosity=detailed"
/// </code>
/// The shapes are SingleTable, TwoTables, TopN and SubreportInGroupHeader; MEASURE_GROUPS (default
/// 100) is how many groups, and so subreport instances, the last one has, and MEASURE_PDF a folder
/// to keep each PDF in. At the end of each stage (<see cref="RenderStages"/>) the garbage is
/// collected and what is still reachable is weighed; the stage's peaks are sampled every few
/// milliseconds while it runs. Times leave out those forced collections.
/// </summary>
[TestFixture, Explicit("A measurement, not a check: run it on its own (see the class comment).")]
[NonParallelizable]
public class MemoryMeasurement
{
    public enum Shape { SingleTable, TwoTables, TopN, SubreportInGroupHeader }

    [OneTimeSetUp]
    public void Init() => ReportEngine.Init();

    private static int Setting(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int value) && value > 0 ? value : fallback;

    [TestCase(Shape.SingleTable)]
    [TestCase(Shape.TwoTables)]
    [TestCase(Shape.TopN)]
    [TestCase(Shape.SubreportInGroupHeader)]
    public async Task Measure(Shape shape)
    {
        int rows = Setting("MEASURE_ROWS", 100_000);
        int groups = Setting("MEASURE_GROUPS", 100);

        using var recorder = new StageRecorder();
        recorder.Start();
        var (report, overrides) = Build(shape, rows, groups);
        recorder.End("input");

        string dir = Path.Combine(Path.GetTempPath(), "rptengine-measure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        byte[] pdf;
        try
        {
            RenderStages.Observer = recorder.Mark;
            try
            {
                using var engineReport = await ReportEngine.LoadAsync(report, overrides, dir, []);
                using (var streamGen = new MemoryStreamGen())
                {
                    await engineReport.RunRender(streamGen, OutputPresentationType.PDF);
                    pdf = ((MemoryStream)streamGen.GetStream()).ToArray();
                }
                recorder.End("render");
            }
            finally
            {
                RenderStages.Observer = null;
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        string? pdfDir = Environment.GetEnvironmentVariable("MEASURE_PDF");
        if (!string.IsNullOrEmpty(pdfDir))
            File.WriteAllBytes(Path.Combine(pdfDir, $"{shape}-{rows}.pdf"), pdf);

        var results = recorder.Finish();
        string table = Table(shape, rows, groups, results, recorder, pdf.Length);
        TestContext.Out.WriteLine(table);
        string? outFile = Environment.GetEnvironmentVariable("MEASURE_OUT");
        if (!string.IsNullOrEmpty(outFile))
            AppendTsv(outFile, shape, rows, groups, results, recorder, pdf.Length);

        Assert.That(Encoding.ASCII.GetString(pdf, 0, 5), Is.EqualTo("%PDF-"));
    }

    // ---- The four shapes, with made-up names and values. ----

    private static readonly DateTime Start = new(2020, 1, 1);

    // A name of `distinct`, a step of a prime apart from row to row, so that each name's rows
    // are spread through the table; an amount from 0 to 999.99, spread the same way.
    private static string Name(int i, int distinct) => $"Name {i * 7919L % distinct:D5}";

    private static decimal Amount(int i) => i * 37L % 100_000 / 100m;

    // One table: Id, Name, Amount, When.
    private static DataTable Rows(int rows, int distinct)
    {
        var table = new DataTable();
        table.Columns.Add("Id", typeof(int));
        table.Columns.Add("Name", typeof(string));
        table.Columns.Add("Amount", typeof(decimal));
        table.Columns.Add("When", typeof(DateTime));
        table.BeginLoadData();
        for (int i = 0; i < rows; i++)
            table.Rows.Add(i, Name(i, distinct), Amount(i), Start.AddMinutes(i));
        table.EndLoadData();
        return table;
    }

    private static List<ReportField> Fields(string t) =>
    [
        new DatabaseField { Name = "Id", TableName = t, ColumnName = "Id", DataType = "Int32" },
        new DatabaseField { Name = "Name", TableName = t, ColumnName = "Name", DataType = "String" },
        new DatabaseField { Name = "Amount", TableName = t, ColumnName = "Amount", DataType = "Currency" },
        new DatabaseField { Name = "When", TableName = t, ColumnName = "When", DataType = "DateTime" },
    ];

    private static FieldObject Show(string field, int column) =>
        new() { Name = "Show" + column + field.Replace(".", ""), FieldName = field, Bounds = new(column * 2160, 0, 2100, 240) };

    private static Section Details(params string[] fields) =>
        new() { Type = SectionType.Details, HeightTwips = 240, Objects = [.. fields.Select(Show)] };

    private static (ReportDefinition Report, RuntimeOverrides Overrides) Build(Shape shape, int rows, int groups) => shape switch
    {
        Shape.SingleTable => (new ReportDefinition
        {
            ReportTitle = "Single table",
            Fields = Fields("T"),
            Sections = [Details("Id", "Name", "Amount", "When")]
        }, new RuntimeOverrides { Data = Rows(rows, 1000) }),

        Shape.TwoTables => TwoTables(rows),

        // The ten names with the largest total, of a thousand, over the rows a record selection
        // keeps, so that the selection probe runs as well as the ranks.
        Shape.TopN => (new ReportDefinition
        {
            ReportTitle = "Top N",
            Fields = Fields("T"),
            RecordSelectionFormula = "{T.Amount} > 10",
            Groups = [new GroupDefinition { Level = 0, TableName = "T", FieldName = "Name",
                TopN = new GroupTopN { Count = 10, Function = AggregateFunction.Sum, TableName = "T", FieldName = "Amount" } }],
            Sections =
            [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 240, Objects = [Show("Name", 0)] },
                Details("Id", "Name", "Amount", "When"),
            ]
        }, new RuntimeOverrides { Data = Rows(rows, 1000) }),

        Shape.SubreportInGroupHeader => SubreportInGroupHeader(rows, groups),
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };

    // Orders joined to their customers, a tenth as many, from one table each.
    private static (ReportDefinition, RuntimeOverrides) TwoTables(int rows)
    {
        int customers = Math.Max(1, rows / 10);
        var customer = new DataTable();
        customer.Columns.Add("CustomerId", typeof(int));
        customer.Columns.Add("Name", typeof(string));
        customer.BeginLoadData();
        for (int i = 0; i < customers; i++)
            customer.Rows.Add(i, Name(i, customers));
        customer.EndLoadData();
        var orders = new DataTable();
        orders.Columns.Add("Id", typeof(int));
        orders.Columns.Add("CustomerId", typeof(int));
        orders.Columns.Add("Amount", typeof(decimal));
        orders.Columns.Add("When", typeof(DateTime));
        orders.BeginLoadData();
        for (int i = 0; i < rows; i++)
            orders.Rows.Add(i, (int)((i * 7919L) % customers), Amount(i), Start.AddMinutes(i));
        orders.EndLoadData();

        var report = new ReportDefinition
        {
            ReportTitle = "Two tables",
            DataSources = [new Model.DataSource { Name = "DataSource1", Tables =
            {
                new TableDefinition { Name = "Customer", Alias = "Customer" },
                new TableDefinition { Name = "Orders", Alias = "Orders" }
            } }],
            TableLinks = [new TableLink { SourceTable = "Orders", SourceColumn = "CustomerId", TargetTable = "Customer", TargetColumn = "CustomerId", JoinType = TableJoinType.Inner }],
            Fields =
            [
                new DatabaseField { Name = "Id", TableName = "Orders", ColumnName = "Id", DataType = "Int32" },
                new DatabaseField { Name = "Name", TableName = "Customer", ColumnName = "Name", DataType = "String" },
                new DatabaseField { Name = "Amount", TableName = "Orders", ColumnName = "Amount", DataType = "Currency" },
                new DatabaseField { Name = "When", TableName = "Orders", ColumnName = "When", DataType = "DateTime" },
            ],
            Sections = [Details("Id", "Name", "Amount", "When")]
        };
        return (report, new RuntimeOverrides { TableData = { ["Customer"] = customer, ["Orders"] = orders } });
    }

    // A group per name, its header holding a subreport linked on the name: each instance is
    // given the whole subreport table, as many rows as the main report's, and its record
    // selection keeps that name's.
    private static (ReportDefinition, RuntimeOverrides) SubreportInGroupHeader(int rows, int groups)
    {
        var child = new ReportDefinition
        {
            ReportTitle = "Lines",
            Fields = [.. Fields("S"), new ParameterField { Name = "Pm-T.Name", DataType = "String" }],
            RecordSelectionFormula = "{S.Name} = {?Pm-T.Name}",
            Sections = [Details("Id", "Name", "Amount", "When")]
        };
        var sub = new SubreportObject { Name = "Lines", SubreportName = "Lines", Bounds = new(0, 240, 8640, 240), Report = child };
        sub.Links["Pm-T.Name"] = "T.Name";
        var report = new ReportDefinition
        {
            ReportTitle = "Subreport in a group header",
            Fields = Fields("T"),
            Groups = [new GroupDefinition { Level = 0, TableName = "T", FieldName = "Name" }],
            Sections =
            [
                new Section { Type = SectionType.GroupHeader, GroupLevel = 0, HeightTwips = 600, Objects = [Show("Name", 0), sub] },
                Details("Id", "Name", "Amount", "When"),
            ]
        };
        var overrides = new RuntimeOverrides { Data = Rows(rows, groups) };
        overrides.SubreportData["Lines"] = Rows(rows, groups);
        return (report, overrides);
    }

    // ---- Recording. ----

    private sealed record StageResult(string Name, TimeSpan Wall, long Allocated, long Retained, long PeakHeap,
        long PeakWorkingSet, TimeSpan Paused, double MaxPauseMs, int Gen0, int Gen1, int Gen2, int GcFrom, int GcTo);

    /// <summary>
    /// Closes a stage at each mark: its wall time, allocations, GC pauses and counts, and the
    /// peaks the sampler saw, then collects and weighs what is reachable, before the next
    /// stage starts. A stage marked more than once (the probe, for a subreport with a top N
    /// as well as the main report) is summed. Each subreport instance's SetData is counted
    /// apart, without collecting, as it happens inside the render.
    /// </summary>
    private sealed class StageRecorder : IDisposable
    {
        private readonly List<StageResult> _stages = [];
        private readonly Stopwatch _clock = new();
        private readonly Thread _sampler;
        private readonly GcPauseListener _pauses = new();
        private volatile bool _stop;
        private long _peakHeap, _peakWorkingSet;
        private long _allocatedAt;
        private TimeSpan _pausedAt;
        private int _gen0At, _gen1At, _gen2At;

        private long _subAllocatedAt;
        private long _subTicksAt;
        public int SubreportInstances { get; private set; }
        public long SubreportAllocated { get; private set; }
        public TimeSpan SubreportWall { get; private set; }

        public StageRecorder()
        {
            _sampler = new Thread(Sample) { IsBackground = true, Name = "memory sampler" };
        }

        public void Start()
        {
            Collect();
            _sampler.Start();
            Reset();
        }

        private void Sample()
        {
            while (!_stop)
            {
                Peak(ref _peakHeap, GC.GetTotalMemory(false));
                Peak(ref _peakWorkingSet, Environment.WorkingSet);
                Thread.Sleep(2);
            }
        }

        private static void Peak(ref long peak, long value)
        {
            long seen;
            while (value > (seen = Interlocked.Read(ref peak)))
                if (Interlocked.CompareExchange(ref peak, value, seen) == seen) break;
        }

        public void Mark(string stage)
        {
            if (stage == RenderStages.SubreportDataStart)
            {
                _subAllocatedAt = GC.GetTotalAllocatedBytes(true);
                _subTicksAt = Stopwatch.GetTimestamp();
            }
            else if (stage == RenderStages.SubreportDataEnd)
            {
                SubreportInstances++;
                SubreportAllocated += GC.GetTotalAllocatedBytes(true) - _subAllocatedAt;
                SubreportWall += Stopwatch.GetElapsedTime(_subTicksAt);
            }
            else
            {
                End(stage);
            }
        }

        public void End(string stage)
        {
            var wall = _clock.Elapsed;
            long allocated = GC.GetTotalAllocatedBytes(true) - _allocatedAt;
            var paused = GC.GetTotalPauseDuration() - _pausedAt;
            int gen0 = GC.CollectionCount(0) - _gen0At, gen1 = GC.CollectionCount(1) - _gen1At, gen2 = GC.CollectionCount(2) - _gen2At;
            Peak(ref _peakHeap, GC.GetTotalMemory(false));
            Peak(ref _peakWorkingSet, Environment.WorkingSet);
            long peakHeap = Interlocked.Read(ref _peakHeap), peakWorkingSet = Interlocked.Read(ref _peakWorkingSet);
            // Every collection counts towards generation 0's count, so the count is the index of
            // the last collection; the stage's are those after its start, not the forced ones.
            int gcFrom = _gen0At, gcTo = _gen0At + gen0;
            long retained = Collect();
            _stages.Add(new StageResult(stage, wall, allocated, retained, peakHeap, peakWorkingSet, paused, 0, gen0, gen1, gen2, gcFrom, gcTo));
            Reset();
        }

        private static long Collect()
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            return GC.GetTotalMemory(false);
        }

        private void Reset()
        {
            _allocatedAt = GC.GetTotalAllocatedBytes(true);
            _pausedAt = GC.GetTotalPauseDuration();
            (_gen0At, _gen1At, _gen2At) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
            Interlocked.Exchange(ref _peakHeap, GC.GetTotalMemory(false));
            Interlocked.Exchange(ref _peakWorkingSet, Environment.WorkingSet);
            _clock.Restart();
        }

        /// <summary>The stages in order, the same name summed, with the longest pause the GC's events reported in each.</summary>
        public List<StageResult> Finish()
        {
            _stop = true;
            _sampler.Join();
            Thread.Sleep(1500);   // the runtime's events reach the listener a little after they happen
            var pauses = _pauses.Pauses();
            var merged = new List<StageResult>();
            foreach (var s in _stages)
            {
                double max = pauses.Where(p => p.Gc > s.GcFrom && p.Gc <= s.GcTo).Select(p => p.Milliseconds).DefaultIfEmpty(0).Max();
                var stage = s with { MaxPauseMs = max };
                int at = merged.FindIndex(m => m.Name == s.Name);
                if (at < 0) { merged.Add(stage); continue; }
                var m = merged[at];
                merged[at] = m with
                {
                    Wall = m.Wall + s.Wall, Allocated = m.Allocated + s.Allocated, Retained = s.Retained,
                    PeakHeap = Math.Max(m.PeakHeap, s.PeakHeap), PeakWorkingSet = Math.Max(m.PeakWorkingSet, s.PeakWorkingSet),
                    Paused = m.Paused + s.Paused, MaxPauseMs = Math.Max(m.MaxPauseMs, max),
                    Gen0 = m.Gen0 + s.Gen0, Gen1 = m.Gen1 + s.Gen1, Gen2 = m.Gen2 + s.Gen2
                };
            }
            return merged;
        }

        public void Dispose()
        {
            _stop = true;
            _pauses.Dispose();
        }
    }

    /// <summary>
    /// Each GC pause, from the runtime's own events: the execution engine suspended for a
    /// collection until it is restarted, with the index of the collection last started.
    /// </summary>
    private sealed class GcPauseListener : EventListener
    {
        private const int GCStart = 1, RestartEEEnd = 3, SuspendEEBegin = 9;
        private readonly List<(long Gc, double Milliseconds)> _pauses = [];
        private DateTime? _suspended;
        private long _gc;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1);   // GC
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            lock (_pauses)
            {
                if (e.EventId == GCStart && e.PayloadNames?.IndexOf("Count") is int at and >= 0)
                    _gc = Convert.ToInt64(e.Payload![at], CultureInfo.InvariantCulture);
                else if (e.EventId == SuspendEEBegin) _suspended = e.TimeStamp;
                else if (e.EventId == RestartEEEnd && _suspended is { } start)
                {
                    _pauses.Add((_gc, (e.TimeStamp - start).TotalMilliseconds));
                    _suspended = null;
                }
            }
        }

        public List<(long Gc, double Milliseconds)> Pauses()
        {
            lock (_pauses) return [.. _pauses];
        }
    }

    // ---- Output. ----

    private static string Mb(long bytes) => (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture);

    private static string Table(Shape shape, int rows, int groups, List<StageResult> stages, StageRecorder recorder, int pdfBytes)
    {
        var text = new StringBuilder();
        text.AppendLine($"{shape}, {rows:N0} rows{(shape == Shape.SubreportInGroupHeader ? $", {groups} groups" : "")}, {Environment.Version}, server GC {System.Runtime.GCSettings.IsServerGC}");
        text.AppendLine("| stage | wall s | allocated MB | live after MB | peak heap MB | peak working set MB | GC pause ms | longest pause ms | GCs 0/1/2 |");
        text.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---|");
        foreach (var s in stages)
            text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {s.Name} | {s.Wall.TotalSeconds:N2} | {Mb(s.Allocated)} | {Mb(s.Retained)} | {Mb(s.PeakHeap)} | {Mb(s.PeakWorkingSet)} | {s.Paused.TotalMilliseconds:N0} | {s.MaxPauseMs:N0} | {s.Gen0}/{s.Gen1}/{s.Gen2} |"));
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| total | {stages.Sum(s => s.Wall.TotalSeconds):N2} | {Mb(stages.Sum(s => s.Allocated))} | | {Mb(stages.Max(s => s.PeakHeap))} | {Mb(Process.GetCurrentProcess().PeakWorkingSet64)} (process) | {stages.Sum(s => s.Paused.TotalMilliseconds):N0} | {stages.Max(s => s.MaxPauseMs):N0} | {stages.Sum(s => s.Gen0)}/{stages.Sum(s => s.Gen1)}/{stages.Sum(s => s.Gen2)} |"));
        if (recorder.SubreportInstances > 0)
            text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"Subreport SetData: {recorder.SubreportInstances} instances, {recorder.SubreportWall.TotalSeconds:N2} s, {Mb(recorder.SubreportAllocated)} MB allocated (inside fetch and render)."));
        text.AppendLine($"PDF: {Mb(pdfBytes)} MB");
        return text.ToString();
    }

    private static void AppendTsv(string path, Shape shape, int rows, int groups, List<StageResult> stages, StageRecorder recorder, int pdfBytes)
    {
        var lines = new List<string>();
        if (!File.Exists(path))
            lines.Add("shape\trows\tgroups\tstage\twall_s\tallocated_mb\tlive_after_mb\tpeak_heap_mb\tpeak_ws_mb\tgc_pause_ms\tmax_pause_ms\tgen0\tgen1\tgen2");
        string Line(string stage, double wall, long allocated, string retained, long peakHeap, long peakWs, double paused, double maxPause, int g0, int g1, int g2) =>
            string.Create(CultureInfo.InvariantCulture,
                $"{shape}\t{rows}\t{groups}\t{stage}\t{wall:F2}\t{Mb(allocated)}\t{retained}\t{Mb(peakHeap)}\t{Mb(peakWs)}\t{paused:F0}\t{maxPause:F0}\t{g0}\t{g1}\t{g2}");
        foreach (var s in stages)
            lines.Add(Line(s.Name, s.Wall.TotalSeconds, s.Allocated, Mb(s.Retained), s.PeakHeap, s.PeakWorkingSet, s.Paused.TotalMilliseconds, s.MaxPauseMs, s.Gen0, s.Gen1, s.Gen2));
        lines.Add(Line("total", stages.Sum(s => s.Wall.TotalSeconds), stages.Sum(s => s.Allocated), "", stages.Max(s => s.PeakHeap),
            Process.GetCurrentProcess().PeakWorkingSet64, stages.Sum(s => s.Paused.TotalMilliseconds), stages.Max(s => s.MaxPauseMs),
            stages.Sum(s => s.Gen0), stages.Sum(s => s.Gen1), stages.Sum(s => s.Gen2)));
        if (recorder.SubreportInstances > 0)
            lines.Add(Line($"subreport SetData x{recorder.SubreportInstances}", recorder.SubreportWall.TotalSeconds, recorder.SubreportAllocated, "", 0, 0, 0, 0, 0, 0, 0));
        lines.Add(Line($"pdf", 0, pdfBytes, "", 0, 0, 0, 0, 0, 0, 0));
        File.AppendAllLines(path, lines);
    }
}
