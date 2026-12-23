using SqlHarness.Core;
using SqlHarness.Core.Targets;

namespace SqlHarness.Mcp.Tests;

// 003/T4: the MCP snapshot mapper threads the frozen scope owner into the Core
// operation, so the runner can stamp scoped captures and refuse foreign or
// ownerless baselines before touching data. Capture still never sets force.
public sealed class SnapshotScopeMappingTests
{
    private const string ProfileName = "test/snap-scope-t4/{tenant}";
    private const string Target = "test/snap-scope-t4/frozen";

    [Fact]
    public async Task Snapshot_mapping_threads_frozen_scope_owner()
    {
        var scope = Scope();

        var capture = await McpOperationMapper.MapSnapshotAsync(
            scope, "capture", "n1", "SELECT 1", null, null, 30, 50, CancellationToken.None);
        Assert.False(capture.Diff);
        Assert.False(capture.Force);
        Assert.Same(scope.Owner, capture.Owner);
        Assert.True(scope.Owner.Matches(capture.Owner));

        var diff = await McpOperationMapper.MapSnapshotAsync(
            scope, "diff", "n1", "SELECT 1", null, null, 30, 50, CancellationToken.None);
        Assert.True(diff.Diff);
        Assert.False(diff.Force);
        Assert.Same(scope.Owner, diff.Owner);
    }

    [Fact]
    public async Task Snapshot_baseline_and_capture_owners_follow_each_resolved_request_scope()
    {
        var process = McpProcessContext.Create(
            new McpServerOptions { Targets = ["test/sample-a/**", "test/sample-b/**"] },
            () => new Dictionary<string, TargetProfile>(StringComparer.Ordinal)
            {
                ["test/sample-a/{tenant}"] = new("server-a.invalid", "database-a", new Dictionary<string, string> { ["tenant"] = "^a$" }, "integrated"),
                ["test/sample-b/{tenant}"] = new("server-b.invalid", "database-b", new Dictionary<string, string> { ["tenant"] = "^b$" }, "integrated"),
            });
        var a = process.ResolveScope("test/sample-a/a");
        var b = process.ResolveScope("test/sample-b/b");

        var baseline = await McpOperationMapper.MapSnapshotAsync(
            a, "diff", "shared-label", "SELECT 1", null, null, 30, 50, CancellationToken.None);
        var capture = await McpOperationMapper.MapSnapshotAsync(
            b, "capture", "shared-label", "SELECT 1", null, null, 30, 50, CancellationToken.None);

        Assert.Same(a.Owner, baseline.Owner);
        Assert.Same(b.Owner, capture.Owner);
        Assert.True(a.Owner.Matches(baseline.Owner));
        Assert.True(b.Owner.Matches(capture.Owner));
        Assert.False(a.Owner.Matches(capture.Owner));
        Assert.False(b.Owner.Matches(baseline.Owner));
    }

    private static McpScope Scope() => McpTest.Scope(
        new McpServerOptions
        {
            Targets = [Target],
        },
        new Dictionary<string, TargetProfile>
        {
            [ProfileName] = new(
                "mcp-unreachable.invalid",
                "snapdb",
                new Dictionary<string, string> { ["tenant"] = "^frozen$" },
                "integrated"),
        });
}