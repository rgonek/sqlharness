using System.Text.Json;

using SqlHarness.Core;

namespace SqlHarness.Tests;

public class CardinalityMismatchTests
{
    [Fact]
    public void Large_seek_error_is_saved_even_with_many_other_operators()
    {
        var otherOperators = string.Concat(Enumerable.Range(1, 12).Select(id =>
            $"""<RelOp NodeId="{id}" PhysicalOp="Index Scan"><Warnings /><IndexScan><Object Table="[Table{id}]" /></IndexScan></RelOp>"""));
        var xml = $"""
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <StmtSimple><QueryPlan>
                <RelOp NodeId="0" PhysicalOp="Index Seek" EstimateRows="100.5">
                  <Warnings />
                  <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="50000" ActualExecutions="1" /></RunTimeInformation>
                  <IndexScan><Object Table="[Table0]" />{otherOperators}</IndexScan>
                </RelOp>
              </QueryPlan></StmtSimple>
            </ShowPlanXML>
            """;
        var variant = Report(xml);
        using var saved = JsonDocument.Parse(JsonSerializer.Serialize(variant, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.True(saved.RootElement.TryGetProperty("cardinalityMismatches", out var mismatches));
        var entry = Assert.Single(mismatches.EnumerateArray());
        Assert.Equal("Table0", entry.GetProperty("object").GetString());
        Assert.Equal(100.5, entry.GetProperty("estimatedRowsPerExecution").GetDouble());
        Assert.Equal(50000, entry.GetProperty("actualRowsPerExecution").GetDouble());
        Assert.Equal(1, entry.GetProperty("executions").GetInt64());
        Assert.Equal("underestimate", entry.GetProperty("direction").GetString());
        Assert.Equal(0, entry.GetProperty("statement").GetInt32());
        Assert.Equal("0", entry.GetProperty("nodePath").GetString());

        var target = new SqlHarnessTargetIdentityReport("server", "db", "server", "db", "direct");
        var restored = JsonSerializer.Deserialize<CompareVariantReport>(saved.RootElement, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var measure = new SqlHarnessMeasureReport(target, 3, 3, true, restored, null);
        var compare = new SqlHarnessCompareReport(target, 3, 6, true,
            restored with { CardinalityMismatches = null }, Report(xml, "candidate"), null);

        var cli = Assert.IsType<MeasureBenchmarkSummary>(AgentOutputProjection.Project(measure, 128, 10, out _));
        var mcp = Assert.IsType<AgentCompareOutput>(AgentOutputProjection.Project(compare, 128, 10, out _,
            profile: AgentProjectionProfile.Mcp));
        Assert.DoesNotContain(cli.NoteworthyOperators, item => item.Object == "Table0");
        Assert.Equal(10, cli.NoteworthyOperators.Count);
        Assert.Equal("Table0", Assert.Single(cli.CardinalityMismatches!).Object);
        var candidate = Assert.Single(mcp.CardinalityMismatches!);
        Assert.Equal("Table0", candidate.Object);
        Assert.Equal("candidate", candidate.Variant);
        Assert.Null(mcp.Regression);
    }

    [Theory]
    [InlineData(10, 2000, 200, null, null, null)]
    [InlineData(1, 2000, 20, null, null, 100)]
    [InlineData(1, 800, 1, 800, 1, 1600)]
    [InlineData(1, 800, 2, 800, 2, null)]
    [InlineData(1000, 0, 1, null, null, 0)]
    [InlineData(1000, 0, 0, null, null, null)]
    [InlineData(1000, null, 1, null, null, null)]
    [InlineData(1, 99, 1, null, null, null)]
    public void Showplan_uses_comparable_output_rows(
        int estimate, int? rows, int loops, int? workerRows, int? workerLoops, int? expectedActual)
    {
        var rowAttribute = rows is null ? "" : $"ActualRows=\"{rows}\"";
        var secondWorker = workerLoops is null ? "" :
            $"""<RunTimeCountersPerThread Thread="1" ActualRows="{workerRows}" ActualExecutions="{workerLoops}" />""";
        var xml = $"""
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <StmtSimple><QueryPlan>
                <RelOp NodeId="0" PhysicalOp="Index Seek" EstimateRows="{estimate}">
                  <RunTimeInformation>
                    <RunTimeCountersPerThread Thread="0" {rowAttribute} ActualExecutions="{loops}" />
                    {secondWorker}
                  </RunTimeInformation>
                </RelOp>
              </QueryPlan></StmtSimple>
            </ShowPlanXML>
            """;
        var mismatches = Report(xml).CardinalityMismatches;
        if (expectedActual is null)
        {
            Assert.Null(mismatches);
            return;
        }

        var mismatch = Assert.Single(mismatches!);
        Assert.Equal(expectedActual.Value, mismatch.ActualRowsPerExecution);
        Assert.Equal(loops, mismatch.Executions);
        if (expectedActual == 0)
        {
            Assert.Equal("overestimate", mismatch.Direction);
            Assert.Null(mismatch.Factor);
        }
    }

    [Fact]
    public void Postgres_keeps_largest_three_and_ignores_worker_details()
    {
        const string plan = """
            [{"Plan":{"Node Type":"Append","Plans":[
              {"Node Type":"Index Scan","Plan Rows":1,"Actual Rows":100.5,"Actual Loops":20,
               "Workers":[{"Actual Rows":30000,"Actual Loops":1}]},
              {"Node Type":"Index Scan","Plan Rows":0,"Actual Rows":9000,"Actual Loops":1},
              {"Node Type":"Index Scan","Plan Rows":1,"Actual Rows":5000,"Actual Loops":1},
              {"Node Type":"Index Scan","Plan Rows":1,"Actual Rows":3000,"Actual Loops":1},
              {"Node Type":"Index Scan","Plan Rows":1,"Actual Rows":90000,"Actual Loops":0}
            ]}}]
            """;
        var variant = Report(plan);
        Assert.Equal([9000d, 5000d, 3000d], variant.CardinalityMismatches!.Select(item => item.ActualRowsPerExecution));

        const string parallel = """
            [{"Plan":{"Node Type":"Index Scan","Plan Rows":1,"Actual Rows":100.5,"Actual Loops":20,
              "Workers":[{"Actual Rows":30000,"Actual Loops":1}]}}]
            """;
        var mismatch = Assert.Single(Report(parallel).CardinalityMismatches!);
        Assert.Equal(100.5, mismatch.ActualRowsPerExecution);
        Assert.Equal(20, mismatch.Executions);
    }

    private static CompareVariantReport Report(string plan, string variant = "query")
    {
        var parsed = ExecutionPlanParser.Parse(plan);
        return BenchmarkReports.CreateVariantReport(variant, Enumerable.Range(1, 3).Select(repetition =>
            new CollectedBenchmarkRun(
                new CompareRunArtifact(variant, repetition, 0, 0, 0, new Dictionary<string, long>(), "", [plan], 0),
                [parsed], [])).ToArray());
    }
}