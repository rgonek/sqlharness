using System.Text;

using SqlHarness.Cli.Commands;
using SqlHarness.Cli.Infrastructure;
using SqlHarness.Core;
using SqlHarness.Core.Postgres;
using SqlHarness.Core.Targets;

namespace SqlHarness.Tests;

/// <summary>Deeply nested plans must round-trip, and plans over the limit must not discard the measurement.</summary>
public sealed class DeepPlanEvidenceTests
{
    private const int DeepOperators = 60;
    private const int OverLimitOperators = 300;
    private const string GapText = "was not saved";

    [Theory]
    [InlineData(DeepOperators)]
    [InlineData(PlanDepthLimits.MaximumOperators)]
    public async Task Measure_saves_and_reads_back_a_deep_plan(int operators)
    {
        using var temp = new TempDirectory();
        var outcome = await MeasureAsync(temp.Path, Showplan(operators));

        Assert.True(outcome.ExitCode == SqlHarnessExitCode.Success, outcome.SafeError);
        var report = Assert.IsType<SqlHarnessMeasureReport>(outcome.Report);
        Assert.DoesNotContain(report.Query.Warnings, warning => warning.Contains(GapText, StringComparison.Ordinal));
        AssertPlanRoundTrips(temp.Path, report.ArtifactDirectory, "query", operators);
    }

    [Fact]
    public async Task Compare_saves_and_reads_back_a_deep_plan_for_both_variants()
    {
        using var temp = new TempDirectory();
        var outcome = await CompareAsync(temp.Path, Showplan(DeepOperators));

        Assert.True(outcome.ExitCode == SqlHarnessExitCode.Success, outcome.SafeError);
        var report = Assert.IsType<SqlHarnessCompareReport>(outcome.Report);
        AssertPlanRoundTrips(temp.Path, report.ArtifactDirectory, "baseline", DeepOperators);
        AssertPlanRoundTrips(temp.Path, report.ArtifactDirectory, "candidate", DeepOperators);
    }

    [Fact]
    public async Task Measure_keeps_metrics_and_reports_the_gap_when_the_plan_is_over_the_limit()
    {
        using var temp = new TempDirectory();
        var outcome = await MeasureAsync(temp.Path, Showplan(OverLimitOperators));

        Assert.True(outcome.ExitCode == SqlHarnessExitCode.Success, outcome.SafeError);
        Assert.Null(outcome.Error);
        var report = Assert.IsType<SqlHarnessMeasureReport>(outcome.Report);
        Assert.Equal(new CompareDistribution(10, 15, 20), report.Query.CpuTimeMilliseconds);
        Assert.Equal(new CompareDistribution(12, 17, 22), report.Query.ElapsedTimeMilliseconds);
        Assert.Equal(new CompareDistribution(5, 7, 10), report.Query.LogicalReads);
        Assert.True(report.ResultsStable);
        Assert.Contains(report.Query.Warnings, warning => warning.Contains(GapText, StringComparison.Ordinal));

        var id = ArtifactIds.FromDirectory(report.ArtifactDirectory)!;
        Assert.Empty(Directory.GetFiles(Path.Combine(report.ArtifactDirectory!, "plans")));
        var metrics = Assert.IsType<ArtifactMetricsSection>(ArtifactReader.ReadSection(temp.Path, id, "metrics"));
        Assert.NotNull(metrics);
        var error = Assert.Throws<ArtifactReadException>(() => ReadPlan(temp.Path, id, "query"));
        Assert.Contains(GapText, error.Message, StringComparison.Ordinal);

        Assert.Contains(GapText, Render(outcome, OutputMode.Agent), StringComparison.Ordinal);
        Assert.Contains(GapText, Render(outcome, OutputMode.Json), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compare_keeps_metrics_and_equivalence_and_reports_the_gap_when_the_plan_is_over_the_limit()
    {
        using var temp = new TempDirectory();
        var outcome = await CompareAsync(temp.Path, Showplan(OverLimitOperators));

        Assert.True(outcome.ExitCode == SqlHarnessExitCode.Success, outcome.SafeError);
        var report = Assert.IsType<SqlHarnessCompareReport>(outcome.Report);
        Assert.True(report.ResultsEquivalent);
        Assert.True(report.Equivalence.Equivalent);
        foreach (var variant in new[] { report.Baseline, report.Candidate })
        {
            Assert.Equal(new CompareDistribution(10, 15, 20), variant.CpuTimeMilliseconds);
            Assert.Equal(new CompareDistribution(12, 17, 22), variant.ElapsedTimeMilliseconds);
            Assert.Equal(new CompareDistribution(5, 7, 10), variant.LogicalReads);
            Assert.Contains(variant.Warnings, warning => warning.Contains(GapText, StringComparison.Ordinal));
        }
        Assert.Contains(GapText, Render(outcome, OutputMode.Agent), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Storage_failure_with_an_over_limit_plan_still_fails()
    {
        using var temp = new TempDirectory();
        var session = SqlHarnessMeasureTests.FakeMeasureSession.Create(plan: Showplan(OverLimitOperators));
        var writer = new CompareArtifactWriter(temp.Path, () => DateTimeOffset.UnixEpoch,
            (path, text, encoding) =>
            {
                if (path.EndsWith("runs.jsonl", StringComparison.Ordinal))
                    throw new IOException("synthetic disk failure");
                File.WriteAllText(path, text, encoding);
            });

        var outcome = await new SqlHarnessModule(session, writer, Profiles).ExecuteAsync(Measure());

        Assert.Equal(SqlHarnessExitCode.LocalStorage, outcome.ExitCode);
    }

    [Fact]
    public void Omitted_plan_keeps_the_statement_ordinals_of_the_plans_after_it()
    {
        using var temp = new TempDirectory();
        var run = new CompareRunArtifact("measure", 1, 1, 2, 3, new Dictionary<string, long>(), "hash",
            [Showplan(OverLimitOperators), Showplan(2)], 0);
        var directory = new CompareArtifactWriter(temp.Path, () => DateTimeOffset.UnixEpoch)
            .Write(EmptyMeasureReport(), [run], "Table1");
        var id = ArtifactIds.FromDirectory(directory)!;

        var saved = Assert.IsType<ArtifactPlanSection>(ReadPlan(temp.Path, id, "query", statement: 1));
        Assert.Equal(2, saved.NodeCount);
        Assert.Equal(2, saved.StatementCount);
        var error = Assert.Throws<ArtifactReadException>(() => ReadPlan(temp.Path, id, "query", statement: 0));
        Assert.Contains(GapText, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DeepOperators)]
    [InlineData(PlanDepthLimits.MaximumOperators)]
    public void Deep_explain_json_round_trips(int operators)
    {
        var stored = StoredPlan.Prepare(Explain(operators));

        Assert.NotNull(stored.Json);
        Assert.Equal(operators, Depth(Assert.Single(StoredPlanReader.Read(stored.Json).Statements).Root));
    }

    [Fact]
    public void Over_limit_explain_json_keeps_its_measurements_and_becomes_a_gap()
    {
        var explain = Explain(OverLimitOperators);

        Assert.Equal(3, PostgresBenchmark.ParseStats(explain).ElapsedTimeMs);
        Assert.Equal(OverLimitOperators, ExecutionPlanParser.Parse(explain).Operators.Count);
        var stored = StoredPlan.Prepare(explain);
        Assert.Null(stored.Json);
        Assert.Equal(1, stored.StatementCount);
    }

    [Fact]
    public void Explain_plan_hash_ignores_runtime_counters_in_deep_plans()
    {
        Assert.Equal(
            PlanIdentity.Hash(Explain(OverLimitOperators, actualRows: 1)),
            PlanIdentity.Hash(Explain(OverLimitOperators, actualRows: 2)));
    }

    [Theory]
    [InlineData(OutputMode.Json)]
    [InlineData(OutputMode.JsonSummary)]
    [InlineData(OutputMode.Agent)]
    [InlineData(OutputMode.Toon)]
    [InlineData(OutputMode.Text)]
    public async Task Plan_command_renders_the_deepest_supported_plan(OutputMode mode)
    {
        var module = new SqlHarnessModule(
            SqlHarnessMeasureTests.FakeMeasureSession.Create(), new CompareArtifactWriter(Path.GetTempPath(), () => DateTimeOffset.UnixEpoch), Profiles);
        var outcome = await module.ExecuteAsync(
            new SqlHarnessPlanOperation(Showplan(PlanDepthLimits.MaximumOperators), new OutputFootprint(0, 0)));

        Assert.True(outcome.ExitCode == SqlHarnessExitCode.Success, outcome.SafeError);
        Assert.Contains("Nested Loops", Render(outcome, mode), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plan_command_rejects_an_over_limit_plan_with_a_safety_error()
    {
        var module = new SqlHarnessModule(
            SqlHarnessMeasureTests.FakeMeasureSession.Create(), new CompareArtifactWriter(Path.GetTempPath(), () => DateTimeOffset.UnixEpoch), Profiles);

        var outcome = await module.ExecuteAsync(
            new SqlHarnessPlanOperation(Showplan(OverLimitOperators), new OutputFootprint(0, 0)));

        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Null(outcome.Report);
    }

    [Fact]
    public void Malformed_plan_is_not_treated_as_a_gap()
    {
        Assert.Throws<SqlHarnessSafetyException>(() => StoredPlan.Prepare("<ShowPlanXML />"));
        Assert.Throws<SqlHarnessSafetyException>(() => StoredPlan.Prepare("[{\"Plan\":"));
    }

    private static void AssertPlanRoundTrips(string root, string? directory, string variant, int operators)
    {
        var id = ArtifactIds.FromDirectory(directory)!;
        var section = Assert.IsType<ArtifactPlanSection>(ReadPlan(root, id, variant));
        Assert.Equal(operators, section.NodeCount);
        Assert.Equal(operators, section.Nodes.Count);
        Assert.Equal("Table1", section.Nodes[^1].Operator.ObjectName);
        Assert.True(section.PlanShapeStable);
        Assert.Empty(section.EvidenceGaps);

        var outcome = new SqlHarnessOutcome(SqlHarnessExitCode.Success, section, null);
        Assert.Contains("Table1", Render(outcome, OutputMode.Json), StringComparison.Ordinal);
        Assert.Contains("Nested Loops", Render(outcome, OutputMode.Agent), StringComparison.Ordinal);
    }

    private static object ReadPlan(string root, string id, string variant, int statement = 0) =>
        ArtifactReader.ReadSection(root, id, "plan",
            planSelector: new ArtifactPlanSelector(variant, statement), pageSize: 512);

    private static Task<SqlHarnessOutcome> MeasureAsync(string root, string plan) =>
        new SqlHarnessModule(
            SqlHarnessMeasureTests.FakeMeasureSession.Create(plan: plan),
            new CompareArtifactWriter(root, () => DateTimeOffset.UnixEpoch),
            Profiles).ExecuteAsync(Measure());

    private static Task<SqlHarnessOutcome> CompareAsync(string root, string plan) =>
        new SqlHarnessModule(
            SqlHarnessCompareTests.FakeCompareSession.Create(plan: plan),
            new CompareArtifactWriter(root, () => DateTimeOffset.UnixEpoch),
            Profiles).ExecuteAsync(
                new SqlHarnessCompareOperation(Target(), null, "SELECT Value FROM Table1",
                    "SELECT Value FROM Table1 -- candidate", [], 30, 2)
                { Context = new CompareContext("deep-plan", "whole") });

    private static SqlHarnessMeasureOperation Measure() =>
        new(Target(), null, "SELECT Value FROM Table1", [], 30, 2);

    private static SqlTargetRequest Target() => new("System1", new Dictionary<string, string>());

    private static IReadOnlyDictionary<string, TargetProfile> Profiles() =>
        new Dictionary<string, TargetProfile>
        {
            ["System1"] = new("test-server", "testdb-a", new Dictionary<string, string>(), "integrated"),
        };

    private static SqlHarnessMeasureReport EmptyMeasureReport()
    {
        var zero = new CompareDistribution(0, 0, 0);
        return new SqlHarnessMeasureReport(
            new SqlHarnessTargetIdentityReport("server", "db", "server", "db", "profile"), 1, 1, true,
            new CompareVariantReport("measure", zero, zero, zero, new Dictionary<string, long>(), [], []), null);
    }

    private static string Render(SqlHarnessOutcome outcome, OutputMode mode)
    {
        var writer = new StringWriter();
        new Renderer().Render(outcome, mode, new OutputCaptureWriter(writer));
        return writer.ToString();
    }

    private static int Depth(PlanNode node) =>
        1 + (node.Children.Count == 0 ? 0 : node.Children.Max(Depth));

    // A chain of nested loops over one scan, with a warning and a nested predicate on the deepest operator.
    private static string Showplan(int operators)
    {
        var xml = new StringBuilder(
            "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements>"
            + "<StmtSimple StatementText=\"SELECT Value FROM Table1\"><QueryPlan>");
        for (var index = 0; index < operators - 1; index++)
            xml.Append($"<RelOp NodeId=\"{index}\" PhysicalOp=\"Nested Loops\" LogicalOp=\"Inner Join\" EstimateRows=\"1\"><NestedLoops>");
        xml.Append($"<RelOp NodeId=\"{operators - 1}\" PhysicalOp=\"Table Scan\" LogicalOp=\"Table Scan\" EstimateRows=\"1\">"
            + "<Warnings NoJoinPredicate=\"1\" /><TableScan><Object Table=\"Table1\" /><Predicate>"
            + "<ScalarOperator ScalarString=\"[Value]=(1)\"><Compare CompareOp=\"EQ\"><ScalarOperator><Identifier>"
            + "<ColumnReference Column=\"Value\" /></Identifier></ScalarOperator></Compare></ScalarOperator>"
            + "</Predicate></TableScan></RelOp>");
        for (var index = 0; index < operators - 1; index++)
            xml.Append("</NestedLoops></RelOp>");
        return xml.Append("</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>").ToString();
    }

    private static string Explain(int operators, int actualRows = 1)
    {
        var json = new StringBuilder("[{\"Plan\":");
        for (var index = 0; index < operators - 1; index++)
            json.Append($"{{\"Node Type\":\"Nested Loop\",\"Actual Rows\":{actualRows},\"Plans\":[");
        json.Append($"{{\"Node Type\":\"Seq Scan\",\"Relation Name\":\"Table1\",\"Actual Rows\":{actualRows},\"Workers\":[{{\"Worker Number\":0}}]}}");
        for (var index = 0; index < operators - 1; index++)
            json.Append("]}");
        return json.Append(",\"Planning Time\":1.0,\"Execution Time\":2.0}]").ToString();
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("sqlharness-deep-plan-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}