using SqlHarness.Core;
using SqlHarness.Core.Targets;
using SqlHarness.Mcp.Tools;

using Xunit;

namespace SqlHarness.Mcp.Tests;

public sealed class McpOperationAnnotationWiringTests
{
    private sealed class CaptureModule : ISqlHarnessModule
    {
        public SqlHarnessOperation? Operation { get; private set; }

        public Task<SqlHarnessOutcome> ExecuteAsync(SqlHarnessOperation operation, CancellationToken ct = default)
        {
            Operation = operation;
            return Task.FromResult(new SqlHarnessOutcome(SqlHarnessExitCode.Success, null, null));
        }
    }

    private static IReadOnlyDictionary<string, TargetProfile> Profiles() => new Dictionary<string, TargetProfile>(StringComparer.Ordinal)
    {
        ["test/profile"] = new("server.invalid", "db", new Dictionary<string, string>(), "integrated"),
    };

    private static SqlHarnessConfig EnabledConfig() => new()
    {
        Journal = new JournalConfig { OperationAnnotations = true },
    };

    [Fact]
    public async Task Fixed_scope_query_forwards_call_time_annotations()
    {
        var scope = McpTest.Scope(new McpServerOptions { Targets = ["test/profile"] }, Profiles());
        var module = new CaptureModule();
        var handlers = McpTest.Handlers(scope, module, annotations: true);

        await handlers.QueryAsync(null!, "test/profile", sql: "SELECT 1", label: "fixed label", keep: true);

        var query = Assert.IsType<SqlHarnessQueryOperation>(module.Operation);
        Assert.Equal("fixed label", query.AgentLabel);
        Assert.True(query.AgentKeep);
        Assert.True(query.OperationAnnotationsEnabled);
    }

    [Fact]
    public async Task Request_scope_query_forwards_call_time_annotations()
    {
        var process = McpProcessContext.Create(new McpServerOptions { Targets = ["test/profile"] }, Profiles, config: EnabledConfig());
        var module = new CaptureModule();
        var handlers = new McpToolHandlers(process, moduleFactory: _ => module);

        await handlers.QueryAsync(null!, "test/profile",
            "SELECT 1", label: "request label", keep: false);

        var query = Assert.IsType<SqlHarnessQueryOperation>(module.Operation);
        Assert.Equal("request label", query.AgentLabel);
        Assert.False(query.AgentKeep);
        Assert.True(query.OperationAnnotationsEnabled);
    }
}