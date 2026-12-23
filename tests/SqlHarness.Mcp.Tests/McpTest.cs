using SqlHarness.Core;
using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;
using SqlHarness.Mcp.Tools;

namespace SqlHarness.Mcp.Tests;

/// <summary>
/// Shortcuts for tests that work with one target. Handlers are built from the same definitions,
/// settings and limits as the given scope, so a call for its address resolves to an equal scope.
/// </summary>
internal static class McpTest
{
    /// <summary>Resolves the single address in <see cref="McpServerOptions.Targets"/>.</summary>
    internal static McpScope Scope(
        McpServerOptions options, IReadOnlyDictionary<string, TargetProfile> profiles, SqlHarnessConfig? config = null) =>
        McpProcessContext.Create(options, () => profiles, config).ResolveScope(Assert.Single(options.Targets));

    internal static McpProcessContext Process(
        McpScope scope,
        CompareConfig? compareConfig = null,
        bool annotations = false,
        int maxResultBytes = McpLimits.DefaultProcessResultCeilingBytes,
        int? defaultTimeoutSeconds = null) =>
        McpProcessContext.Create(
            new McpServerOptions
            {
                Targets = [scope.Echo.Address!],
                InputRoots = scope.InputRoots,
                MaxOperationSeconds = scope.MaxOperationSeconds,
                MaxQueryTimeoutSeconds = scope.MaxQueryTimeoutSeconds,
                MaxResultBytes = maxResultBytes,
            },
            () => scope.Profiles,
            scope.Config with
            {
                Execution = scope.Config.Execution with { DefaultTimeoutSeconds = defaultTimeoutSeconds ?? scope.Config.Execution.DefaultTimeoutSeconds },
                Compare = compareConfig ?? scope.Config.Compare,
                Journal = scope.Config.Journal with { OperationAnnotations = annotations || scope.Config.Journal.OperationAnnotations },
            });

    internal static McpToolHandlers Handlers(
        McpScope scope,
        ISqlHarnessModule module,
        CancellationToken hostShutdown = default,
        string? mutationSessionKey = null,
        CompareConfig? compareConfig = null,
        bool annotations = false,
        int? defaultTimeoutSeconds = null) =>
        new(With(Process(scope, compareConfig, annotations, defaultTimeoutSeconds: defaultTimeoutSeconds), module), hostShutdown: hostShutdown, moduleFactory: _ => module,
            mutationSessionKey: mutationSessionKey);

    internal static ISqlHarnessModule Module(McpScope scope, CompareConfig? compareConfig = null) =>
        Process(scope, compareConfig).CreateModule(scope);

    internal static IReadOnlyList<ModelContextProtocol.Server.McpServerTool> Tools(
        McpScope scope, ISqlHarnessModule? module = null, bool annotations = false) =>
        McpToolCatalog.CreateTools(With(Process(scope, annotations: annotations), module), moduleFactory: module is null ? null : _ => module);

    internal static void Wire(
        ModelContextProtocol.Server.McpServerOptions options,
        McpScope scope,
        ISqlHarnessModule? module = null,
        IMcpClock? clock = null,
        CancellationToken hostShutdown = default,
        CompareConfig? compareConfig = null,
        IMutationBrokerClient? mutationBroker = null,
        string? mutationSessionKey = null,
        int maxResultBytes = McpLimits.DefaultProcessResultCeilingBytes) =>
        McpToolCatalog.Wire(options, With(Process(scope, compareConfig, maxResultBytes: maxResultBytes), module), clock, hostShutdown,
            module is null ? null : _ => module, mutationBroker, mutationSessionKey);

    /// <summary>Tools without a target take their module from the process, not from the module factory.</summary>
    private static McpProcessContext With(McpProcessContext process, ISqlHarnessModule? module)
    {
        if (module is not null)
            process.DecorateModules(_ => module);
        return process;
    }
}