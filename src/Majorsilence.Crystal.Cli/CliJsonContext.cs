using System.Text.Json.Serialization;
using Majorsilence.Crystal.Cli.Scanning;

namespace Majorsilence.Crystal.Cli;

/// <summary>The --json output of <c>verify</c>.</summary>
internal sealed record VerifyReport(
    int Total, int Clean, int WithErrors, int Crashed, Dictionary<string, List<string>> Buckets);

/// <summary>
/// The JSON writers for the --json reports, generated at compile time: a Native AOT build
/// has no reflection-based serializer.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ScanReport))]
[JsonSerializable(typeof(VerifyReport))]
internal sealed partial class CliJsonContext : JsonSerializerContext;
