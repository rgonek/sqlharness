using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using SqlHarness.Core.Journal;

using JournalOperationPhase = SqlHarness.Core.Journal.OperationPhase;

namespace SqlHarness.Core;

/// <summary>
/// Opaque benchmark artifact directory names accepted by the reader, writer and
/// projector. An unusable name is unavailable evidence; it is never clipped into
/// a different valid id.
/// </summary>
public static partial class ArtifactIds
{
    public const int MaxLength = 128;

    public static bool IsValid(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= MaxLength && Pattern().IsMatch(id);

    public static string? FromDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var id = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return IsValid(id) ? id : null;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

public sealed record SqlHarnessTargetIdentityReport(
    string RequestedServer, string RequestedDatabase, string ActualServer, string ActualDatabase, string Mode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Engine = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TransportPolicy = null);

public sealed record CompareDistribution(long Min, long Median, long Max);

public sealed record FractionalMilliseconds(decimal Min, decimal Median, decimal Max);

public static class BenchmarkMetricText
{
    public const string PostgresLogicalReadsSource =
        "logicalReads is the root plan node's Shared Hit Blocks + Shared Read Blocks + Local Hit Blocks + Local Read Blocks. Child plans and the Workers array are not added.";

    public const string PostgresRelationBufferSource =
        "Per-relation counts are that node's shared and local hit and read blocks minus its child plans. Workers are not added. The name is schema-qualified when the plan has a schema. These counts are not additive with logicalReads.";

    public const string PostgresCpuUnavailable =
        "PostgreSQL CPU time is unavailable. cpuTimeMilliseconds 0 is not a measured zero.";

    public const string PostgresBuffersMissing =
        "Root plan buffer counters are missing. logicalReads 0 is not a measured zero.";

    public const string PostgresTimingMissing =
        "Planning Time or Execution Time is missing. Whole-millisecond elapsed fields are not an exact measurement.";

    public const string PostgresSubMillisecond =
        "A positive elapsed time is below one millisecond. Whole-millisecond elapsed fields are rounded and are not an exact 0.";

    public const string PostgresRelationBuffersMissing =
        "A relation node is missing buffer counters, so it was left out of the per-relation diagnostics.";

    public const string PostgresRelationChildBuffersMissing =
        "A relation node's child plan is missing buffer counters, so that relation was left out of the per-relation diagnostics.";

    public const string PostgresRelationBuffersExceedParent =
        "A child plan reported more shared and local hit and read blocks than its parent. The negative remainder was not added.";

    public const string SidecarRows =
        "Result rows come from the unmeasured statement sidecar. EXPLAIN does not return those rows.";

    public const string StatementRows =
        "Result rows come from the measured statement.";

    public const string RowsNotCaptured =
        "Statement rows were not read. EXPLAIN does not return result rows.";
}

public sealed record BenchmarkMetricReport(
    string CpuTimeAvailability,
    string ElapsedTimeAvailability,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FractionalMilliseconds? ElapsedTimeMillisecondsExact,
    bool ElapsedWholeMillisecondsAreExact,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FractionalMilliseconds? PlanningTimeMilliseconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FractionalMilliseconds? ExecutionTimeMilliseconds,
    string LogicalReadsAvailability,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LogicalReadsSource,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RelationBufferSource,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? RelationBuffersAreAdditive,
    string ResultRowSource,
    string ResultRowSourceDescription,
    IReadOnlyList<string> Warnings)
{
    public const string Measured = "measured";
    public const string Unavailable = "unavailable";
    public const string ResultStatement = "statement";
    public const string ResultUnmeasuredSidecar = "unmeasured-sidecar";
    public const string ResultNotCaptured = "not-captured";

    internal static BenchmarkMetricReport FromArtifacts(IReadOnlyList<CompareRunArtifact> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0)
            throw new ArgumentException("At least one run is required.", nameof(runs));

        if (runs.All(run => run.Metrics is null))
            return FromWholeMilliseconds(runs);

        return FromRunMetrics(runs.Select(run => run.Metrics ?? WholeMillisecondRun(run)).ToArray());
    }

    // Legacy STATISTICS TIME values are already whole milliseconds. Mirror that distribution,
    // including its truncated even-count median, so the exact field does not disagree with it.
    private static BenchmarkMetricReport FromWholeMilliseconds(IReadOnlyList<CompareRunArtifact> runs)
    {
        var elapsed = Distribution.From(runs.Select(run => run.ElapsedTimeMilliseconds));
        return new BenchmarkMetricReport(
            Measured,
            Measured,
            new FractionalMilliseconds(elapsed.Min, elapsed.Median, elapsed.Max),
            true,
            null,
            null,
            Measured,
            null,
            null,
            null,
            ResultStatement,
            BenchmarkMetricText.StatementRows,
            []);
    }

    private static BenchmarkRunMetrics WholeMillisecondRun(CompareRunArtifact run) =>
        new(
            Measured,
            Measured,
            run.ElapsedTimeMilliseconds,
            true,
            null,
            null,
            Measured,
            null,
            null,
            null,
            ResultStatement,
            BenchmarkMetricText.StatementRows,
            []);

    private static BenchmarkMetricReport FromRunMetrics(IReadOnlyList<BenchmarkRunMetrics> metrics)
    {
        var elapsedUnavailable = metrics.Any(metric => metric.ElapsedTimeAvailability == Unavailable);
        var exact = elapsedUnavailable
            ? null
            : Fractional(metrics.Select(metric => metric.ElapsedTimeMillisecondsExact).ToArray());
        var source = metrics.Select(metric => metric.ResultRowSource).Distinct(StringComparer.Ordinal).ToArray();
        var resultSource = source.Length == 1
            ? source[0]
            : source.Contains(ResultUnmeasuredSidecar, StringComparer.Ordinal) ? ResultUnmeasuredSidecar
            : source.Contains(ResultStatement, StringComparer.Ordinal) ? ResultStatement
            : ResultNotCaptured;
        bool? additive = null;
        foreach (var metric in metrics)
        {
            if (metric.RelationBuffersAreAdditive is false)
                additive = false;
            else if (metric.RelationBuffersAreAdditive is true && additive is null)
                additive = true;
        }

        return new BenchmarkMetricReport(
            metrics.Any(metric => metric.CpuTimeAvailability == Unavailable) ? Unavailable : Measured,
            elapsedUnavailable ? Unavailable : Measured,
            exact,
            !elapsedUnavailable && metrics.All(metric => metric.ElapsedWholeMillisecondsAreExact),
            Fractional(metrics.Select(metric => metric.PlanningTimeMilliseconds).ToArray()),
            Fractional(metrics.Select(metric => metric.ExecutionTimeMilliseconds).ToArray()),
            metrics.Any(metric => metric.LogicalReadsAvailability == Unavailable) ? Unavailable : Measured,
            metrics.Select(metric => metric.LogicalReadsSource).FirstOrDefault(value => value is not null),
            metrics.Select(metric => metric.RelationBufferSource).FirstOrDefault(value => value is not null),
            additive,
            resultSource,
            DescribeRows(resultSource),
            metrics.SelectMany(metric => metric.Warnings).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    private static string DescribeRows(string source) => source switch
    {
        ResultUnmeasuredSidecar => BenchmarkMetricText.SidecarRows,
        ResultNotCaptured => BenchmarkMetricText.RowsNotCaptured,
        _ => BenchmarkMetricText.StatementRows,
    };

    private static FractionalMilliseconds? Fractional(IReadOnlyList<decimal?> samples)
    {
        if (samples.Count == 0 || samples.Any(sample => sample is null))
            return null;

        var ordered = samples.Select(sample => sample!.Value).OrderBy(value => value).ToArray();
        var middle = ordered.Length / 2;
        var median = ordered.Length % 2 == 0
            ? (ordered[middle - 1] + ordered[middle]) / 2m
            : ordered[middle];
        return new FractionalMilliseconds(ordered[0], median, ordered[^1]);
    }
}

internal sealed record BenchmarkRunMetrics(
    string CpuTimeAvailability,
    string ElapsedTimeAvailability,
    decimal? ElapsedTimeMillisecondsExact,
    bool ElapsedWholeMillisecondsAreExact,
    decimal? PlanningTimeMilliseconds,
    decimal? ExecutionTimeMilliseconds,
    string LogicalReadsAvailability,
    string? LogicalReadsSource,
    string? RelationBufferSource,
    bool? RelationBuffersAreAdditive,
    string ResultRowSource,
    string ResultRowSourceDescription,
    IReadOnlyList<string> Warnings);

public sealed record CompareOperatorReport(
    int NodeId, string PhysicalOp, string? Object,
    bool HasWarnings, bool HasSpill, bool HasImplicitConversion)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Statement { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Repetition { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NodePath { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Cursor { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParameterSet { get; init; }
}

public sealed record CompareVariantReport(
    string Name,
    CompareDistribution CpuTimeMilliseconds,
    CompareDistribution ElapsedTimeMilliseconds,
    CompareDistribution LogicalReads,
    IReadOnlyDictionary<string, long> TotalLogicalReadsByTable,
    IReadOnlyList<CompareOperatorReport> Operators,
    IReadOnlyList<string> Warnings)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CardinalityMismatch>? CardinalityMismatches { get; init; }

    public IReadOnlyDictionary<string, CompareDistribution> LogicalReadsByTable { get; init; }
        = new Dictionary<string, CompareDistribution>();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BenchmarkMetricReport? MetricReport { get; init; }
}

public sealed record BenchmarkClassificationReport(string Setup, string Query);

public sealed record CompareClassificationReport(string Setup, string Baseline, string Candidate);

public sealed record BenchmarkParameterReport(string Name, string Type, int? Size, byte? Precision, byte? Scale);

public sealed record SqlHarnessCompareReport(
    SqlHarnessTargetIdentityReport Target,
    int Repetitions,
    int MeasuredRunCount,
    bool? ResultsEquivalent,
    CompareVariantReport Baseline,
    CompareVariantReport Candidate,
    string? ArtifactDirectory)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public ResultEquivalenceReport Equivalence { get; init; } =
        new(ResultComparisonMode.Ordered, ResultsEquivalent, 0, 0, 0);

    public CompareClassificationReport Classification { get; init; } =
        new("none", "read-only", "read-only");

    public IReadOnlyList<BenchmarkParameterReport> Parameters { get; init; } = [];

    /// <summary>Latency regression verdict. Absent in artifacts written before it existed; readers never infer one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RegressionReport? Regression { get; init; }
}

public sealed record SqlHarnessMeasureReport(
    SqlHarnessTargetIdentityReport Target, int Repetitions, int MeasuredRunCount,
    bool ResultsStable, CompareVariantReport Query, string? ArtifactDirectory)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public BenchmarkClassificationReport Classification { get; init; } =
        new("none", "read-only");

    public IReadOnlyList<BenchmarkParameterReport> Parameters { get; init; } = [];
}

public sealed record MeasureParameterSetReport(
    string Name,
    IReadOnlyList<MeasureParameterMetadata> Parameters,
    string? ValueHash,
    int Repetitions,
    bool ResultsStable,
    string? ResultHash,
    CompareVariantReport Metrics,
    IReadOnlyList<string> PlanHashes);

public sealed record MeasureCrossSetSummary(
    string? MinimumMedianElapsedSet,
    long MinimumMedianElapsedMilliseconds,
    string? MaximumMedianElapsedSet,
    long MaximumMedianElapsedMilliseconds,
    string? MinimumMedianCpuSet,
    long MinimumMedianCpuMilliseconds,
    string? MaximumMedianCpuSet,
    long MaximumMedianCpuMilliseconds,
    string? MinimumMedianReadsSet,
    long MinimumMedianLogicalReads,
    string? MaximumMedianReadsSet,
    long MaximumMedianLogicalReads)
{
    public string CpuTimeAvailability { get; init; } = BenchmarkMetricReport.Measured;

    public string ElapsedTimeAvailability { get; init; } = BenchmarkMetricReport.Measured;

    public string LogicalReadsAvailability { get; init; } = BenchmarkMetricReport.Measured;

    public bool ElapsedWholeMillisecondsAreExact { get; init; } = true;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MinimumMedianElapsedMillisecondsExact { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaximumMedianElapsedMillisecondsExact { get; init; }
}

public sealed record SqlHarnessMeasureSetReport(
    SqlHarnessTargetIdentityReport Target,
    int Repeat,
    int MeasuredRunCount,
    int SetupExecutionCount,
    IReadOnlyList<string> WarmupOrder,
    string MeasuredOrderRule,
    string PlanCacheWarning,
    IReadOnlyList<MeasureParameterSetReport> Sets,
    MeasureCrossSetSummary CrossSetSummary,
    string? ArtifactDirectory)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// The per-run metric fields (CpuTimeMilliseconds, ElapsedTimeMilliseconds,
/// LogicalReads) are authoritative only when the corresponding
/// <see cref="BenchmarkRunMetrics"/> availability is "measured". When
/// "unavailable", the stored numbers are preserved parsed diagnostics (for
/// example trailing STATISTICS output), not measurements.
/// </summary>
internal sealed record CompareRunArtifact(
    string Variant, int Repetition, long CpuTimeMilliseconds, long ElapsedTimeMilliseconds,
    long LogicalReads, IReadOnlyDictionary<string, long> LogicalReadsByTable,
    string ResultHash, IReadOnlyList<string> PlanXmls, int MessageCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParameterSet = null,
    BenchmarkRunMetrics? Metrics = null)
{
    /// <summary>Per-table STATISTICS IO detail counters (SQL Server; see <see cref="StatisticsIoDetailParser"/>). Journal only; never serialized.</summary>
    [JsonIgnore]
    public IReadOnlyList<TableIoCounters> TableIo { get; init; } = [];

    [JsonIgnore]
    public IReadOnlyList<long>? ResultRowCounts { get; init; }

    /// <summary>Producer-derived SQL Server IO identity; journal-only and never serialized.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<StatisticsIoTableIdentity, long>? LogicalReadsByTableIdentity { get; init; }

    /// <summary>Whether the SQL Server table IO detail was fully parsed; journal-only and never serialized.</summary>
    [JsonIgnore]
    public bool? TableIoComplete { get; init; }

    /// <summary>Zero-based compare --matrix cell index; never the matrix value. Journal only; never serialized.</summary>
    [JsonIgnore]
    public int? MatrixCell { get; init; }

    [JsonIgnore]
    public bool RollbackDml { get; init; }

    /// <summary>Distilled <see cref="PlanXmls"/>, one per document; the writer distills them itself when null. Never serialized.</summary>
    [JsonIgnore]
    public IReadOnlyList<StoredPlan>? StoredPlans { get; init; }

    /// <summary>Measured SQL text before provider wrapping; journal-only sensitive source for plan pairing.</summary>
    [JsonIgnore]
    public string? ExecutedSql { get; init; }
}

internal interface ICompareArtifactWriter
{
    void CheckStorage();

    string Write(object report, IReadOnlyList<CompareRunArtifact> runs, string target);

    // Owner-aware publish. The default keeps existing fakes compiling
    // with their behavior unchanged; the production writer overrides it
    // to stamp the manifest and, when present, index-inventory.json.
    // Callers always use this overload.
    string Write(object report, IReadOnlyList<CompareRunArtifact> runs, string target, ArtifactOwner? owner, string? operationRef = null, IndexInventory? inventory = null) =>
        Write(report, runs, target);

    void WriteMatrixIndex(IReadOnlyList<CompareMatrixCellReport> cells, MatrixExecutionCoverage? coverage = null) { }
}

internal sealed partial class CompareArtifactWriter : ICompareArtifactWriter
{
    private readonly ArtifactDirectoryPublisher _publisher;
    private readonly string _root;

    internal CompareArtifactWriter() : this(SqlHarnessPaths.CompareDir, () => DateTimeOffset.UtcNow) { }

    internal CompareArtifactWriter(string root, Func<DateTimeOffset> utcNow)
        : this(root, utcNow, File.WriteAllText, File.Delete, Directory.Delete) { }

    internal CompareArtifactWriter(string root, Func<DateTimeOffset> utcNow, Action<string, string, Encoding> writeText)
        : this(root, utcNow, writeText, File.Delete, Directory.Delete) { }

    internal CompareArtifactWriter(
        string root,
        Func<DateTimeOffset> utcNow,
        Action<string, string, Encoding> writeText,
        Action<string> deleteFile,
        Action<string, bool> deleteDirectory,
        Action<string, string>? moveDirectory = null,
        Action<string, string>? moveFile = null)
    {
        _root = Path.GetFullPath(root);
        _publisher = new ArtifactDirectoryPublisher(
            root, utcNow, writeText, moveDirectory, moveFile, deleteFile, deleteDirectory);
    }

    public void CheckStorage() => _publisher.CheckStorage();

    public void WriteMatrixIndex(IReadOnlyList<CompareMatrixCellReport> cells, MatrixExecutionCoverage? coverage = null)
    {
        ArgumentNullException.ThrowIfNull(cells);
        var orderedCells = cells.OrderBy(cell => cell.Index).ToArray();
        if (orderedCells.Length == 0 || orderedCells.Any(cell => string.IsNullOrWhiteSpace(cell.Compare.ArtifactDirectory)))
            return;

        var phaseScope = OperationPhaseRecorder.Current is { } matrixRecorder
            ? matrixRecorder.Start(JournalOperationPhase.Artifact)
            : default;
        try
        {
            var directories = orderedCells.Select(cell => Path.GetFullPath(cell.Compare.ArtifactDirectory!)).ToArray();
            foreach (var directory in directories)
            {
                if (!string.Equals(Path.GetDirectoryName(directory), _root, StringComparison.Ordinal)
                    || !Directory.Exists(directory)
                    || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Matrix artifact storage is unavailable.");
            }

            var firstDirectory = directories[0];
            var manifestPath = Path.Combine(firstDirectory, "manifest.json");
            var manifest = JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllText(manifestPath), ArtifactDirectoryPublisher.JsonOptions)
                ?? throw new IOException("Matrix artifact storage is unavailable.");
            var updatedManifest = manifest with
            {
                Sections = manifest.Sections.Append(ArtifactReader.MatrixCellsSection).Distinct(StringComparer.Ordinal).ToArray(),
            };
            object index = coverage is null
                ? new
                {
                    cases = orderedCells.Select((cell, position) => BenchmarkSummaryProjector.ProjectCase(
                        cell.Index, ArtifactIds.FromDirectory(directories[position]), cell.Compare, cell.ParameterValue,
                        string.IsNullOrEmpty(cell.SetName) ? null : cell.SetName)).ToArray(),
                }
                : new
                {
                    cases = orderedCells.Select((cell, position) => BenchmarkSummaryProjector.ProjectCase(
                        cell.Index, ArtifactIds.FromDirectory(directories[position]), cell.Compare, cell.ParameterValue,
                        string.IsNullOrEmpty(cell.SetName) ? null : cell.SetName)).ToArray(),
                    coverage,
                };

            var indexPath = Path.Combine(firstDirectory, "matrix-cells.json");
            var indexTemp = indexPath + ".tmp";
            var manifestTemp = manifestPath + ".tmp";
            try
            {
                _publisher.WriteText(indexTemp, JsonSerializer.Serialize(index, ArtifactDirectoryPublisher.JsonOptions), new UTF8Encoding(false));
                _publisher.WriteText(manifestTemp, JsonSerializer.Serialize(updatedManifest, ArtifactDirectoryPublisher.JsonOptions), new UTF8Encoding(false));
                File.Move(indexTemp, indexPath, overwrite: true);
                File.Move(manifestTemp, manifestPath, overwrite: true);
            }
            finally
            {
                try { File.Delete(indexTemp); } catch (IOException) { }
                try { File.Delete(manifestTemp); } catch (IOException) { }
            }
            if (OperationPhaseRecorder.Current?.CapturesEvents == true)
            {
                var fileCount = TryGetFileCount(firstDirectory);
                if (fileCount is not null)
                    phaseScope.Detail(JsonSerializer.Serialize(new { fileCount }));
            }
        }
        catch
        {
            phaseScope.Fail(null);
            if (OperationPhaseRecorder.Current?.CapturesEvents == true)
            {
                var fileCount = 0;
                try
                {
                    var firstDirectory = Path.GetFullPath(orderedCells[0].Compare.ArtifactDirectory!);
                    if (Directory.Exists(firstDirectory))
                        fileCount = Directory.GetFiles(firstDirectory, "*", SearchOption.AllDirectories).Length;
                }
                catch { }
                phaseScope.Detail(JsonSerializer.Serialize(new { fileCount }));
            }
            throw;
        }
        finally
        {
            phaseScope.Dispose();
        }
    }

    public string Write(object report, IReadOnlyList<CompareRunArtifact> runs, string target) =>
        Write(report, runs, target, owner: null, operationRef: null);

    public string Write(object report, IReadOnlyList<CompareRunArtifact> runs, string target, ArtifactOwner? owner, string? operationRef = null, IndexInventory? inventory = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(runs);
        var storedPlans = runs.Select(run => run.StoredPlans ?? run.PlanXmls.Select(StoredPlan.Prepare).ToArray()).ToArray();
        // Rejects unsupported report types before any directory is reserved.
        var persistedReport = WithArtifactDirectory(report, null);

        var phaseScope = OperationPhaseRecorder.Current is { } recorder
            ? recorder.Start(JournalOperationPhase.Artifact)
            : default;
        try
        {
            var directory = _publisher.Publish(target, (staging, directory) =>
            {
                persistedReport = WithArtifactDirectory(persistedReport, directory);
                var plansDirectory = Path.Combine(staging, "plans");
                Directory.CreateDirectory(plansDirectory);
                _publisher.WriteText(Path.Combine(staging, "report.json"),
                    JsonSerializer.Serialize(persistedReport, ArtifactDirectoryPublisher.JsonOptions), new UTF8Encoding(false));
                _publisher.WriteText(Path.Combine(staging, "manifest.json"),
                    JsonSerializer.Serialize(ArtifactManifest.ForReport(persistedReport, owner, operationRef), ArtifactDirectoryPublisher.JsonOptions), new UTF8Encoding(false));
                var artifactKind = persistedReport switch
                {
                    SqlHarnessCompareReport => ArtifactReader.CompareKind,
                    SqlHarnessMeasureReport => ArtifactReader.MeasureKind,
                    SqlHarnessMeasureSetReport => ArtifactReader.MeasureSetKind,
                    _ => throw new ArgumentOutOfRangeException(nameof(persistedReport)),
                };
                var statements = ArtifactStatementProjector.Project(artifactKind, runs);
                _publisher.WriteText(Path.Combine(staging, ArtifactReader.StatementsFileName),
                    JsonSerializer.Serialize(statements, ArtifactDirectoryPublisher.JsonOptions), new UTF8Encoding(false));
                for (var index = 0; index < runs.Count; index++)
                {
                    var run = runs[index];
                    for (var planIndex = 0; planIndex < storedPlans[index].Count; planIndex++)
                    {
                        if (storedPlans[index][planIndex].Json is { } planJson)
                            WritePair(plansDirectory, run, index, planIndex, run.PlanXmls[planIndex], planJson);
                    }
                }

                var lines = new StringBuilder();
                for (var index = 0; index < runs.Count; index++)
                {
                    var run = runs[index];
                    var plans = storedPlans[index];
                    var savedPlans = Enumerable.Range(0, plans.Count).Where(planIndex => plans[planIndex].Json is not null).ToArray();
                    var omittedPlans = Enumerable.Range(0, plans.Count).Where(planIndex => plans[planIndex].Json is null)
                        .Select(planIndex => new OmittedPlan(planIndex, plans[planIndex].StatementCount)).ToArray();
                    // A null set is omitted so legacy measure and compare runs.jsonl bytes stay the same.
                    lines.AppendLine(JsonSerializer.Serialize(new RunMetadata(
                        run.Variant,
                        run.ParameterSet is null ? null : SanitizeSetLabel(run.ParameterSet),
                        run.Repetition,
                        run.CpuTimeMilliseconds,
                        run.ElapsedTimeMilliseconds,
                        run.LogicalReads,
                        run.LogicalReadsByTable,
                        run.ResultHash,
                        run.MessageCount,
                        savedPlans.Select(planIndex => PlanFileName(run, index, planIndex, run.PlanXmls[planIndex])).ToArray(),
                        savedPlans.Select(planIndex => PlanJsonFileName(run, index, planIndex)).ToArray(),
                        omittedPlans.Length == 0 ? null : omittedPlans), ArtifactDirectoryPublisher.JsonLineOptions));
                }
                _publisher.WriteText(Path.Combine(staging, "runs.jsonl"), lines.ToString(), new UTF8Encoding(false));
                if (inventory is not null)
                {
                    _publisher.WriteText(
                        Path.Combine(staging, "index-inventory.json"),
                        JsonSerializer.Serialize(inventory, ArtifactDirectoryPublisher.JsonOptions),
                        new UTF8Encoding(false));
                }
            });
            if (OperationPhaseRecorder.Current?.CapturesEvents == true)
            {
                var fileCount = TryGetFileCount(directory);
                if (fileCount is not null)
                    phaseScope.Detail(JsonSerializer.Serialize(new { fileCount }));
            }
            return directory;
        }
        catch
        {
            phaseScope.Fail(null);
            if (OperationPhaseRecorder.Current?.CapturesEvents == true)
                phaseScope.Detail("{\"fileCount\":0}");
            throw;
        }
        finally
        {
            phaseScope.Dispose();
        }
    }

    private void WritePair(string directory, CompareRunArtifact run, int runIndex, int planIndex, string document, string json)
    {
        var xmlPath = CombineChild(directory, PlanFileName(run, runIndex, planIndex, document));
        var jsonPath = CombineChild(directory, PlanJsonFileName(run, runIndex, planIndex));
        var xmlTemp = xmlPath + ".tmp";
        var jsonTemp = jsonPath + ".tmp";
        _publisher.WriteText(xmlTemp, document, new UTF8Encoding(false));
        _publisher.WriteText(jsonTemp, json, new UTF8Encoding(false));
        _publisher.MoveFile(xmlTemp, xmlPath);
        _publisher.MoveFile(jsonTemp, jsonPath);
    }

    private static string CombineChild(string directory, string name)
    {
        if (!string.Equals(name, Path.GetFileName(name), StringComparison.Ordinal))
            throw new IOException("Plan filename escaped the artifact directory.");

        var path = Path.Combine(directory, name);
        var fullDirectory = Path.GetFullPath(directory);
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(fullPath), fullDirectory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Plan filename escaped the artifact directory.");

        return path;
    }

    internal static int? TryGetFileCount(string directory)
    {
        try
        {
            return Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length;
        }
        catch
        {
            return null;
        }
    }

    // ParameterSet stays null for measure and compare, and is left out of the JSON line.
    // OmittedPlans is left out unless a plan exceeded the supported limits.
    private sealed record RunMetadata(
        string Variant,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParameterSet,
        int Repetition,
        long CpuTimeMilliseconds,
        long ElapsedTimeMilliseconds,
        long LogicalReads,
        IReadOnlyDictionary<string, long> LogicalReadsByTable,
        string ResultHash,
        int MessageCount,
        IReadOnlyList<string> PlanFiles,
        IReadOnlyList<string> PlanJsonFiles,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<OmittedPlan>? OmittedPlans);

    private sealed record OmittedPlan(int PlanIndex, int StatementCount);

    private static object WithArtifactDirectory(object report, string? directory) => report switch
    {
        SqlHarnessCompareReport compare => compare with { ArtifactDirectory = directory },
        SqlHarnessMeasureReport measure => measure with { ArtifactDirectory = directory },
        SqlHarnessMeasureSetReport measureSet => measureSet with { ArtifactDirectory = directory },
        _ => throw new ArgumentOutOfRangeException(nameof(report), report.GetType(), "Unsupported benchmark report type."),
    };

    private static string PlanFileName(CompareRunArtifact run, int runIndex, int planIndex, string document)
    {
        var extension = StoredPlan.IsJson(document) ? ".explain.json" : ".sqlplan";
        return PlanStem(run, runIndex, planIndex) + extension;
    }

    private static string PlanStem(CompareRunArtifact run, int runIndex, int planIndex)
    {
        var stem = $"{run.Variant}-{run.Repetition:D3}-{runIndex:D3}-{planIndex:D3}";
        if (run.ParameterSet is null)
            return stem;

        return SanitizeSetLabel(run.ParameterSet) + "-" + stem;
    }

    // Accepted labels are already one path segment. Anything else is reduced so it cannot escape.
    private static string SanitizeSetLabel(string label)
    {
        // '$' matches before a trailing newline; the label must be the entire string.
        var match = SafeSetLabel().Match(label);
        if (label.Length is > 0 and <= 64 && match.Success && match.Length == label.Length)
            return label;

        var sanitized = ArtifactDirectoryPublisher.SanitizePathSegment(label);
        if (sanitized.Length > 64)
            sanitized = sanitized[..64].Trim('-');
        if (sanitized.Length == 0)
            return "set";

        return sanitized;
    }

    private static string PlanJsonFileName(CompareRunArtifact run, int runIndex, int planIndex) =>
        PlanStem(run, runIndex, planIndex) + ".plan.json";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeSetLabel();
}