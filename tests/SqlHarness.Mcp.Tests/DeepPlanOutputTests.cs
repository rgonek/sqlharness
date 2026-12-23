using System.Text;
using System.Text.Json;

using ModelContextProtocol.Protocol;

using SqlHarness.Core;

namespace SqlHarness.Mcp.Tests;

public sealed class DeepPlanOutputTests
{
    [Fact]
    public void Artifact_plan_section_returns_every_node_of_a_deep_saved_plan()
    {
        var root = Directory.CreateTempSubdirectory("sqlharness-mcp-deep-plan-").FullName;
        try
        {
            var run = new CompareRunArtifact("measure", 1, 1, 2, 3, new Dictionary<string, long>(), "hash", [Showplan(60)], 0);
            var directory = new CompareArtifactWriter(root, () => DateTimeOffset.UnixEpoch).Write(Report([]), [run], "Table1");
            var section = ArtifactReader.ReadSection(root, ArtifactIds.FromDirectory(directory)!, "plan");

            using var json = Adapt(section, "sqlharness_artifact");

            var result = json.RootElement.GetProperty("result");
            Assert.Equal(60, result.GetProperty("nodeCount").GetInt32());
            Assert.Equal(60, result.GetProperty("nodes").GetArrayLength());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Measure_result_shows_the_plan_evidence_gap()
    {
        using var json = Adapt(Report([StoredPlan.OmittedWarning]), "sqlharness_measure");

        Assert.Equal("success", json.RootElement.GetProperty("status").GetString());
        Assert.Contains("Plan evidence gap", json.RootElement.GetProperty("result").GetRawText(), StringComparison.Ordinal);
    }

    private static JsonDocument Adapt(object report, string command)
    {
        var result = McpResultAdapter.Adapt(new SqlHarnessOutcome(SqlHarnessExitCode.Success, report, null), command, new McpResultBudget(65536));
        Assert.NotEqual(true, result.IsError);
        return JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private static SqlHarnessMeasureReport Report(IReadOnlyList<string> warnings)
    {
        var one = new CompareDistribution(1, 1, 1);
        return new SqlHarnessMeasureReport(
            new SqlHarnessTargetIdentityReport("server", "db", "server", "db", "profile"), 1, 1, true,
            new CompareVariantReport("measure", one, one, one, new Dictionary<string, long>(), [], warnings), null);
    }

    private static string Showplan(int operators)
    {
        var xml = new StringBuilder(
            "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements><StmtSimple><QueryPlan>");
        for (var index = 1; index < operators; index++)
            xml.Append("<RelOp PhysicalOp=\"Nested Loops\"><NestedLoops>");
        xml.Append("<RelOp PhysicalOp=\"Table Scan\" />");
        for (var index = 1; index < operators; index++)
            xml.Append("</NestedLoops></RelOp>");
        return xml.Append("</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>").ToString();
    }
}