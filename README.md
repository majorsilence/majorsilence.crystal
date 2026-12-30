# Majorsilence.Crystal

A .NET library for reading Crystal Reports `.rpt` files and converting them to
SSRS RDL without requiring the SAP Crystal Reports runtime or SDK.

## Overview

Crystal Reports `.rpt` files use a proprietary binary format (OLE Compound
Document containing a TSLV stream). This library reads that format to extract
report structure, fields, formulas, groups, and layout, then generates SSRS 2005
RDL XML that can be loaded by SQL Server Reporting Services or Majorsilence
Reporting, and can render a report with data you push to PDF, CSV, Excel or RTF.

## Status

The current release is **v0.9.1**, on Majorsilence.Reporting 27.0.0-alpha.24. `main` has
moved on to 27.0.0-alpha.25; what has changed since the release is under Unreleased in
[CHANGELOG.md](CHANGELOG.md), with every earlier release.

Fidelity is measured, not judged by eye: a report is rendered by Crystal and by this
library from the same data, and the score is the share of inked pixels on page 1 that line
up between the two ("ink agreement", 0 to 100).

- **The public visual suite** (`tests/Majorsilence.Crystal.VisualRegression.Tests`) checks
  14 pages of public reports against real Crystal renders, and is run on every change. Ten
  score 96 or more (CustomerList and SalesByCustomer-Grouped 99.7, Country-Region-Sort 99.5,
  SampleReport 99.5). The lowest are a pie chart (80.0), a cross-tab (64.7) and the first
  page of a top-5 report with a subreport (50.9); charts and cross-tabs are under Known
  Limitations.
- **A private corpus of about 2,300 real-world reports**, each rendered by Crystal from
  made-up rows: of 2,054 that both render, the mean is 97.5 and 1,848 score 95 or more;
  none scores under 75. [BACKLOG.md](BACKLOG.md) records what each change measured.

[ROADMAP.md](ROADMAP.md) has what comes next; open work is in the
[issue tracker](https://github.com/majorsilence/majorsilence.crystal/issues).

## Projects

| Project | Purpose |
|---|---|
| `Majorsilence.Crystal.Model` | Neutral AST — `ReportDefinition`, sections, fields, objects |
| `Majorsilence.Crystal.Parser` | OLE reader, TSLV parser, AES-CFB128 decryptor, zlib inflate |
| `Majorsilence.Crystal.Converter` | RDL emitter and Crystal formula transpiler (Irony grammar) |
| `Majorsilence.Crystal.Runtime` | Runtime overrides (data, parameters, formulas, object suppress/resize/move), applied to the parsed model before conversion; engine-agnostic |
| `Majorsilence.Crystal.RptEngine` | Renders an `.rpt` with pushed data to PDF, CSV, Excel or RTF on the Majorsilence.Reporting engine, with no database access |
| `Majorsilence.Crystal.Cli` | `dotnet tool` for converting files and verifying a corpus |
| `Majorsilence.Crystal.UI` | Interactive viewer with a Crystal-Reports-like API, Majorsilence.Reporting's Majorsilence.Forms viewer hosted in Avalonia |

## Packages

Each project above ships as a NuGet package of the same name. A tag
`vX.Y.Z` builds and tests them at version `X.Y.Z` and drafts a GitHub release holding them;
publishing that release pushes them to nuget.org (`publish-nuget.yml`, Trusted Publishing,
no stored key). Which to reference:

- **To render an `.rpt` with your own data**, reference `Majorsilence.Crystal.RptEngine`; it
  brings the others and the cross-platform (SkiaSharp) build of the engine with it.
- **To convert an `.rpt` to RDL** for another engine or for editing, reference
  `Majorsilence.Crystal.Converter` (which brings `Parser` and `Model`).
- **To read the structure only** (fields, parameters, subreports, object positions),
  `Majorsilence.Crystal.Parser`.
- **To show an `.rpt` on screen** with page navigation, zoom, find, print and export,
  `Majorsilence.Crystal.UI`; it brings `RptEngine`.

```csharp
using System.Data;
using Majorsilence.Crystal.RptEngine;
using Majorsilence.Crystal.Runtime;

ReportEngine.Init();   // once per process

var data = new DataTable();
data.Columns.Add("Customer Name", typeof(string));   // the report's own column names
data.Rows.Add("Alice");

var overrides = new RuntimeOverrides
{
    Data = data,
    Parameters = { ["Region"] = "West" },   // read by the parameter's declared type
    Suppress = { ["Text3"] = true },        // object names, matched case-insensitively
};

using var rpt = File.OpenRead("report.rpt");
var result = await new ReportEngine().ExportWithWarningsAsync(rpt, overrides, ExportFormat.Pdf);
File.WriteAllBytes($"report.{result.Extension}", result.Bytes);
foreach (var warning in result.Warnings)   // an override that named nothing, never a failure
    Console.WriteLine(warning);
```

The engine never opens the connection a template names: data comes only from
`RuntimeOverrides.Data` and, for a subreport, `RuntimeOverrides.SubreportData` (a table per
subreport name), and a dataset given none renders empty. A report or subreport that reads
several tables can instead take one table per Crystal table, by the name the report uses for
it, and the engine joins them with that report's own links:

```csharp
var overrides = new RuntimeOverrides
{
    TableData = { ["Customer"] = customers, ["Orders"] = orders },
    SubreportTableData = { ["Shipping.rpt"] = new() { ["Orders"] = orders, ["Carrier"] = carriers } },
};
```

As in Crystal, tables no link joins are combined row by row, so an empty one that the report
reads leaves it no rows. Push every table: one that is missing is reported and left out, where
Crystal fails the report.

`ReportEngine.Analyze` lists the tables, their columns, and the links it will join them on. Formats are `Pdf`, `Csv`,
`Excel` (`.xlsx`, laid out as the page), `ExcelDataOnly` and `Rtf`. What the engine cannot do
yet is listed under [Known Limitations](#known-limitations); [ROADMAP.md](ROADMAP.md) says
what is planned and [BACKLOG.md](BACKLOG.md) what was measured.

## Report Viewer / Compat Layer

`Majorsilence.Crystal.UI` provides an interactive viewer with a
Crystal-Reports-like API (report document in, `ReportLoaded` event out),
backed by push-model in-memory data. It loads a report as
`Majorsilence.Crystal.RptEngine` does for an export (overrides, parameters, data,
subreports), so the screen shows the pages an export prints, and shows them in
Majorsilence.Reporting's Majorsilence.Forms report viewer (`RdlViewer` and its toolstrip),
hosted in Avalonia 12. `RptReportViewer.FormsViewer` is that viewer, for what the wrapper
does not surface itself:

```mermaid
flowchart TB
    RPT[".rpt file"] & Data["Pushed DataTable\n(RuntimeOverrides)"] --> Doc["RptReportDocument"]

    subgraph UI["Majorsilence.Crystal.UI — compat layer"]
        Doc --> Viewer["RptReportViewer\n(Avalonia control)"]
        Manager["RptReportManager"] -.shows window with.-> Viewer
    end

    subgraph Core["Majorsilence.Crystal.*"]
        Viewer --> Prepare["RptEngine.ReportEngine.PrepareAsync"]
        Prepare -->|"RDL + PreparedReport"| Viewer
    end

    subgraph Reporting["Majorsilence.Reporting.* on Majorsilence.Forms"]
        Viewer -->|"SourceRdl, PushDataAsync, Rebuild"| RdlViewer["RdlViewer + ViewerToolstrip\n(pages, zoom, find, print, export)"]
    end

    RdlViewer --> Screen["Rendered pages on screen"]
```

## Requirements

- .NET 10 or .NET 11 SDK (the libraries, CLI and tests target both)

## Build

The repository holds two solutions, so name the one to build:

```
dotnet build Majorsilence.Crystal.slnx
```

The viewer is in `Majorsilence.Crystal.slnx`; `Majorsilence.Crystal.UI.slnx` adds its demo
and the visual regression tests.

## Usage

```csharp
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Converter;

var result = RptParser.Parse("report.rpt");
if (result.Success)
{
    string rdl = new RdlConverter().Convert(result.Report!);
    File.WriteAllText("report.rdl", rdl);
}
```

The `Majorsilence.Crystal.Cli` package installs `crystalcli`
(`dotnet tool install -g Majorsilence.Crystal.Cli`):

- `crystalcli convert <file-or-dir> [-o <outdir>] [-r]` writes the converted `.rdl` for each
  `.rpt`;
- `crystalcli scan <dir>` batch-parses a folder and reports failures, a record histogram and
  which files use features not handled yet;
- `crystalcli tags <file.rpt> [--hex <tag>] [--strings <tag>]` dumps a file's record
  sequence;
- `crystalcli verify <dir>` loads every converted `.rdl` under a folder with the
  Majorsilence.Reporting engine and reports its parse and expression errors;
- `crystalcli ole <file.rpt>` dumps a file's OLE compound-document tree.

### Native AOT

The packages work in an application published with Native AOT, except the viewer,
`Majorsilence.Crystal.UI`. To build `crystalcli` as a native program, which needs no .NET
installed where it runs (building it needs the .NET 11 SDK):

```bash
dotnet publish src/Majorsilence.Crystal.Cli -c Release -f net11.0 --use-current-runtime -p:PublishAot=true
```

The publish needs the platform's C++ linker, and prints trim and AOT warnings (IL2104, IL3053)
for the render engine, Irony and `System.Data`, which use reflection. `scripts/compare-aot.sh`
looks for harm from it: it converts and renders the public corpus on a native build and on the
normal runtime, and fails when the output differs. It covers what those reports use, renders
them without the date and time they print, and allows small differences of shade in charts.

## Running the Tests

Run the three test projects one at a time (a bare `dotnet test` at the root fails, because
of the two solutions):

```
dotnet test tests/Majorsilence.Crystal.Tests
dotnet test tests/Majorsilence.Crystal.RptEngine.Tests
dotnet test tests/Majorsilence.Crystal.VisualRegression.Tests
```

Many tests read public `.rpt` files that are not committed, for licensing reasons. Fetch
them first:

```
bash scripts/download-test-rpts.sh --download-only
```

That puts 88 reports in `tests/rpt-corpus/`, from
[benbrahim777/Crystal-Reports](https://github.com/benbrahim777/Crystal-Reports), Boyum IT's
SAP Business One samples and
[souvikduttachoudhury/Crystal-Reports](https://github.com/souvikduttachoudhury/Crystal-Reports).
`--with-rpt-rs` also fetches 114 more into `tests/rpt-corpus-external/` (see
[Other implementations](#other-implementations)). Without them the tests that need them are
skipped and the rest run; with both, the three projects run about 2,700, 310 and 15 tests.

## What is Converted

- Every section type, several sections to an area (one table row per Details band),
  Suppress, Suppress Blank Section, Keep Together, Keep Group Together, New Page
  Before/After (on an area, or on one section of a group footer), Underlay Following
  Sections, and the section and area formulas that control them.
- Database, formula, parameter, running total, summary, group name and special fields
  (page numbers, print date and time, ...), with Crystal's number, currency, date and
  Boolean formats, and text objects with embedded fields.
- Groups, including specified order, top N and groups in original order; record and group
  selection; sorting.
- Subreports, linked or not, in any section including the page footer, with their own
  parameters and data.
- Lines (including those extended to the bottom of their section), boxes with their borders
  and drop shadows, pictures from the file or a database field, charts and cross-tabs.
- Crystal and Basic syntax formulas, transpiled to RDL expressions: functions, `Sum(x, {G})`
  style summaries, straight-line variables and statements, string comparison with or
  without case as the report sets it, and print-time variables that build a list or total
  in one section and show it in another.
- Text laid out at Crystal's line pitch and line breaks, on the report's own page size,
  orientation and margins.

## Known Limitations

- **Connection strings**: The file records the driver and the database (a DSN,
  file path or server name) but no credentials. The generated RDL's query and
  data provider are the report's own, and its `<ConnectString/>` is empty; fill
  it in for an engine that should run the query. `RptEngine` never does: it
  renders from pushed data only.
- **Printer paper**: A template that names no paper prints, in Crystal, on the
  default paper of whichever printer it is formatted against. With no printer to
  ask, it is laid out on the page its designer's printer held;
  `RuntimeOverrides.PrinterPaper` supplies the host printer's paper instead.
- **Formulas that carry a value from one record to the next**: a Shared or Global
  variable added to as the records print, read in a way RDL cannot follow, a
  `For` loop or an array prints nothing. Straight-line variables, `if`
  statements, padding `While` loops and the common print-time list and total
  shapes are converted. In the private corpus nearly one formula in five with
  text still converts to empty (#19).
- **Charts and cross-tabs**: bar charts have Crystal's bar widths, depth, second
  value axis, group colours and title places, but pie and line charts, value labels
  and legends still differ from Crystal's (#16); a cross-tab prints totals Crystal
  puts first at the end, and clips columns past the page edge where Crystal
  moves them to another page.
- **Large pushed data**: a render copies the pushed tables several times, and a
  subreport in a repeated section copies its whole table for each instance;
  BACKLOG.md has the measurements (#43), and #44-#46 the plan to remove the
  copies.
- **Native AOT and trimming**: supported by every package but the viewer,
  `Majorsilence.Crystal.UI` (#39). See [Native AOT](#native-aot).

## Other implementations

[**MrSrsen/rpt-rs**](https://github.com/MrSrsen/rpt-rs) is an independent project with the
same goal — reading and rendering Crystal Reports `.rpt` files without the SAP runtime —
written in Rust rather than C#, under MPL-2.0. Worth knowing about if you are comparing
approaches or want a second opinion on what a given file contains.

Its `tests/fixtures/reports` tree also carries roughly 160 reports beyond the public
benbrahim777 set this project already uses, which makes it a useful extra corpus to check
a parser against. `scripts/download-test-rpts.sh --with-rpt-rs` fetches those into
`tests/rpt-corpus-external/`. They are **not committed here** — they are that project's
own test assets, and the directory is git-ignored.

## License

Tri-licensed under your choice of MIT, Apache 2.0, or BSD 3-Clause.
See [LICENSE](LICENSE) for the full text of all three licenses.
