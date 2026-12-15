using System.IO.Pipelines;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using SqlHarness.Core;
using SqlHarness.Core.Targets;
using SqlHarness.Mcp.Tools;

namespace SqlHarness.Mcp.Tests;

/// <summary>
/// T3 mapping contract: MCP arguments become the same Core operations the CLI
/// builds, parameters and matrix values travel as the typed Core model
/// (null, decimal, Unicode, '=', ',' and empty text preserved whole;
/// duplicates and unknown types left to Core), PG
/// gates fire before any connection, Core safety stays authoritative offline,
/// and plan results keep bounded statement text and predicates unless includeText is false. Only synthetic
/// HOME directories and an unreachable profile target are used; no test opens
/// a real database connection.
/// </summary>
[Collection("McpScopeHome")]
public sealed class McpMappingTests : IDisposable
{
    private const string ProfileName = "mcp-t3-map";
    private const string PgProfileName = "mcp-t3-map-pg";
    private const string CrossDatabaseSql = "SELECT * FROM [otherdb].dbo.T";
    private const string UnicodeValue = "zażółć gęślą jaźń €";
    private const string SecretValue = "t0p-s3cret-value";

    private readonly string _home;
    private readonly string? _savedHome;
    private readonly string _targetsFile;

    private static string TextOf(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(content => content.Text));

    public McpMappingTests()
    {
        _savedHome = Environment.GetEnvironmentVariable("SQLHARNESS_HOME");
        _home = Path.Combine(Path.GetTempPath(), "sqlharness-mcp-t3-map-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _home);
        _targetsFile = Path.Combine(_home, "targets.json");
        File.WriteAllText(
            _targetsFile,
            "{\""
            + ProfileName
            + "\": {\"server\": \"mcp-unreachable.invalid\", \"database\": \"reportdb\", "
            + "\"vars\": {\"tenant\": \"^frozen$\"}, \"auth\": \"integrated\"}, \""
            + PgProfileName
            + "\": {\"server\": \"mcp-unreachable.invalid\", \"database\": \"pgdb\", "
            + "\"vars\": {\"tenant\": \"^frozen$\"}, \"auth\": \"sql\", "
            + "\"sqlUser\": \"mcp\", \"passwordEnvVar\": \"SQLHARNESS_MCP_TEST_PW\", \"engine\": \"postgres\"}}");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _savedHome);
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private McpScope Scope(string? profile = null) => McpScope.Create(
        new McpServerOptions
        {
            Profile = profile ?? ProfileName,
            Vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["tenant"] = "frozen" },
        },
        ProfileStore.Load(_targetsFile));

    [Fact]
    public void Request_capabilities_only_exposes_operator_allowlist_and_process_limits()
    {
        var fixedScope = Scope();
        var process = McpProcessContext.Create(new McpServerOptions
        {
            RequestScope = true,
            AllowedProfiles = [ProfileName],
            MaxResultBytes = 8192,
            MaxOperationSeconds = 30,
        }, () => fixedScope.Profiles);

        var document = McpOperationMapper.BuildCapabilities(process, includeDiagnostics: false);
        var json = JsonSerializer.Serialize(document);

        Assert.Equal("request", document.ScopeMode);
        Assert.Equal([ProfileName], document.AllowedProfiles);
        Assert.Equal(["sqlserver"], document.Engines);
        Assert.Equal(new McpProcessLimits(8192, 30, 30), document.ProcessLimits);
        Assert.Equal(new McpArtifactPageLimits(1, 512, 32, 32, 128, 128, 128), document.ArtifactPages);
        Assert.DoesNotContain("frozen", json, StringComparison.Ordinal);
        Assert.DoesNotContain(PgProfileName, json, StringComparison.Ordinal);
        using var capabilityJson = JsonDocument.Parse(JsonSerializer.Serialize(document, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal("never", capabilityJson.RootElement.GetProperty("mutations").GetProperty("defaultMode").GetString());
        var policy = Assert.Single(capabilityJson.RootElement.GetProperty("allowedProfileMutations").EnumerateArray());
        Assert.Equal(ProfileName, policy.GetProperty("profile").GetString());
        Assert.Equal("never", policy.GetProperty("mode").GetString());
        Assert.False(policy.GetProperty("writerConfigured").GetBoolean());
        Assert.DoesNotContain("passwordEnvVar", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Request_capabilities_reports_live_global_mutation_policy_and_only_allowlisted_profile_modes()
    {
        var process = McpProcessContext.Create(new McpServerOptions
        {
            RequestScope = true,
            AllowedProfiles = [ProfileName],
        }, () => ProfileStore.Load(_targetsFile), config: new SqlHarnessConfig
        {
            Mutations = new MutationsConfig { DefaultMode = "operator", Verification = "click", ApprovalTimeoutSeconds = 240 },
            Connection = new ConnectionConfig { TimeoutSeconds = 75 },
        }, dashboardReachability: () => true);

        var document = JsonSerializer.SerializeToElement(McpOperationMapper.BuildCapabilities(process, includeDiagnostics: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal("operator", document.GetProperty("mutations").GetProperty("defaultMode").GetString());
        Assert.Equal(240, document.GetProperty("mutations").GetProperty("approvalTimeoutSeconds").GetInt32());
        Assert.True(document.GetProperty("mutations").GetProperty("dashboardReachable").GetBoolean());
        Assert.Equal(75, document.GetProperty("connectionTimeoutSeconds").GetInt32());
        Assert.Equal([ProfileName], document.GetProperty("allowedProfiles").EnumerateArray().Select(item => item.GetString()));
        var profile = Assert.Single(document.GetProperty("allowedProfileMutations").EnumerateArray());
        Assert.Equal(ProfileName, profile.GetProperty("profile").GetString());
        Assert.Equal("operator", profile.GetProperty("mode").GetString());
        Assert.False(profile.GetProperty("writerConfigured").GetBoolean());
        Assert.False(document.TryGetProperty("profileMutations", out _));
        Assert.DoesNotContain("passwordEnvVar", document.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var fixedProcess = McpProcessContext.Create(new McpServerOptions
        {
            Profile = ProfileName,
            Vars = new Dictionary<string, string> { ["tenant"] = "frozen" },
        }, () => ProfileStore.Load(_targetsFile), config: new SqlHarnessConfig
        {
            Mutations = new MutationsConfig { DefaultMode = "operator" },
        }, dashboardReachability: () => false);
        var fixedDocument = JsonSerializer.SerializeToElement(McpOperationMapper.BuildCapabilities(fixedProcess, includeDiagnostics: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var activeProfile = fixedDocument.GetProperty("profileMutations");
        Assert.Equal(ProfileName, activeProfile.GetProperty("name").GetString());
        Assert.Equal("operator", activeProfile.GetProperty("mutationMode").GetString());
        Assert.False(activeProfile.GetProperty("writerConfigured").GetBoolean());
    }

    [Fact]
    public void Capabilities_inherit_global_mode_with_writer_only_profile()
    {
        var profiles = ProfileStore.Load(_targetsFile).ToDictionary(pair => pair.Key, pair => pair.Value);
        profiles[ProfileName] = profiles[ProfileName] with { Mutations = new ProfileMutations(null, new MutationWriter(SameAsReader: true)) };
        var process = McpProcessContext.Create(new McpServerOptions { RequestScope = true, AllowedProfiles = [ProfileName] },
            () => profiles, config: new SqlHarnessConfig { Mutations = new MutationsConfig { DefaultMode = "yolo" } });
        var document = JsonSerializer.SerializeToElement(McpOperationMapper.BuildCapabilities(process, includeDiagnostics: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var profile = Assert.Single(document.GetProperty("allowedProfileMutations").EnumerateArray());
        Assert.Equal("yolo", profile.GetProperty("mode").GetString());
        Assert.True(profile.GetProperty("writerConfigured").GetBoolean());
    }

    [Fact]
    public void Running_process_keeps_inherited_policy_and_writer_from_startup()
    {
        var profiles = ProfileStore.Load(_targetsFile).ToDictionary(pair => pair.Key, pair => pair.Value);
        profiles[ProfileName] = profiles[ProfileName] with { Mutations = new ProfileMutations(null, new MutationWriter(SameAsReader: true)) };
        var process = McpProcessContext.Create(new McpServerOptions { RequestScope = true, AllowedProfiles = [ProfileName] },
            () => profiles, config: new SqlHarnessConfig { Mutations = new MutationsConfig { DefaultMode = "operator" } });
        profiles[ProfileName] = profiles[ProfileName] with { Mutations = new ProfileMutations("never", null) };

        var document = JsonSerializer.SerializeToElement(McpOperationMapper.BuildCapabilities(process, includeDiagnostics: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var profile = Assert.Single(document.GetProperty("allowedProfileMutations").EnumerateArray());
        Assert.Equal("operator", profile.GetProperty("mode").GetString());
        Assert.True(profile.GetProperty("writerConfigured").GetBoolean());
    }

    private static readonly string[] BroadFieldNames =
    [
        "tools", "supportedProtocolVersions", "protocolVersion", "server", "serverVersion",
        "limits", "safetyAnalysis", "queryStoreAvailable", "indexesAvailable", "maxTools",
    ];

    private McpProcessContext RequestProcess() =>
        McpProcessContext.Create(
            new McpServerOptions { RequestScope = true, AllowedProfiles = [ProfileName] },
            () => ProfileStore.Load(_targetsFile));

    [Fact]
    public void Default_capabilities_are_runtime_configuration_only_in_both_modes()
    {
        var fixedDocument = JsonSerializer.SerializeToElement(McpOperationMapper.BuildCapabilities(Scope(), includeDiagnostics: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var requestDocument = JsonSerializer.SerializeToElement(McpOperationMapper.BuildCapabilities(RequestProcess(), includeDiagnostics: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        foreach (var document in new[] { fixedDocument, requestDocument })
        {
            foreach (var name in BroadFieldNames)
                Assert.False(document.TryGetProperty(name, out _), name);
            Assert.False(document.TryGetProperty("diagnostics", out _));
            Assert.StartsWith("cfg_", document.GetProperty("configurationRef").GetString(), StringComparison.Ordinal);
            Assert.True(document.GetProperty("processLimits").GetProperty("maxResultBytes").GetInt32() > 0);
            Assert.True(document.GetProperty("processLimits").GetProperty("maxOperationSeconds").GetInt32() > 0);
            Assert.True(document.TryGetProperty("inputRoots", out _));
        }

        Assert.Equal("fixed", fixedDocument.GetProperty("scopeMode").GetString());
        Assert.True(fixedDocument.GetProperty("compareContext").GetProperty("requireContext").GetBoolean());
        Assert.Equal("whole", fixedDocument.GetProperty("compareContext").GetProperty("wholeScope").GetString());
        Assert.False(fixedDocument.TryGetProperty("allowedProfiles", out _));
        Assert.Equal("request", requestDocument.GetProperty("scopeMode").GetString());
        Assert.True(requestDocument.GetProperty("compareContext").GetProperty("requireContext").GetBoolean());
        Assert.Equal([ProfileName], requestDocument.GetProperty("allowedProfiles").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal([ProfileName], requestDocument.GetProperty("allowedProfileMutations").EnumerateArray().Select(item => item.GetProperty("profile").GetString()));
        Assert.False(requestDocument.TryGetProperty("profileMutations", out _));
    }

    [Fact]
    public void Capabilities_omit_versioning_instructions_when_compare_context_is_disabled()
    {
        var document = JsonSerializer.SerializeToElement(
            McpOperationMapper.BuildCapabilities(Scope(), includeDiagnostics: false, compareConfig: new CompareConfig { RequireContext = false }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var context = document.GetProperty("compareContext");

        Assert.False(context.GetProperty("requireContext").GetBoolean());
        Assert.Single(context.EnumerateObject());
    }

    [Fact]
    public void Diagnostics_add_only_the_nonsecret_local_fields()
    {
        var plain = JsonSerializer.SerializeToElement(McpOperationMapper.BuildCapabilities(Scope(), includeDiagnostics: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var diagnosed = JsonSerializer.SerializeToElement(McpOperationMapper.BuildCapabilities(Scope(), includeDiagnostics: true), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var added = diagnosed.EnumerateObject().Select(property => property.Name)
            .Except(plain.EnumerateObject().Select(property => property.Name)).ToArray();
        Assert.Equal(["diagnostics"], added);
        foreach (var name in BroadFieldNames)
            Assert.False(diagnosed.TryGetProperty(name, out _), name);
        Assert.False(diagnosed.GetProperty("diagnostics").TryGetProperty("tools", out _));
    }

    [Fact]
    public void Configuration_ref_is_stable_per_context_distinct_across_contexts_and_opaque()
    {
        var root = CreateRoot("ref-root-" + Guid.NewGuid().ToString("N"));
        var process = RequestProcessWithRoots([root]);
        var scope = ScopeWithRoots([root]);

        var first = McpOperationMapper.BuildCapabilities(process, includeDiagnostics: false).ConfigurationRef;
        var again = McpOperationMapper.BuildCapabilities(process, includeDiagnostics: true, inputRootCursor: 1).ConfigurationRef;
        Assert.Equal(first, again);
        Assert.NotEqual(first, McpOperationMapper.BuildCapabilities(RequestProcessWithRoots([root]), includeDiagnostics: false).ConfigurationRef);
        Assert.Equal(
            McpOperationMapper.BuildCapabilities(scope, includeDiagnostics: false).ConfigurationRef,
            McpOperationMapper.BuildCapabilities(scope, includeDiagnostics: false, inputRootCursor: 1).ConfigurationRef);
        Assert.NotEqual(
            scope.ConfigurationRef,
            ScopeWithRoots([root]).ConfigurationRef);
        Assert.Equal(first, process.ResolveScope(new McpRequestScope(ProfileName, new Dictionary<string, string> { ["tenant"] = "frozen" })).ConfigurationRef);

        foreach (var value in new[] { first, scope.ConfigurationRef })
        {
            Assert.DoesNotContain(Path.GetFileName(root), value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(ProfileName, value, StringComparison.OrdinalIgnoreCase);
            Assert.Matches("^cfg_[0-9a-f]{24}$", value);
        }

        var fixedViaProcess = McpProcessContext.Create(
            new McpServerOptions { Profile = ProfileName, Vars = new Dictionary<string, string> { ["tenant"] = "frozen" } },
            () => ProfileStore.Load(_targetsFile));
        Assert.Equal(fixedViaProcess.FixedScope!.ConfigurationRef, McpOperationMapper.BuildCapabilities(fixedViaProcess, includeDiagnostics: false).ConfigurationRef);
    }

    [Fact]
    public async Task Configuration_ref_is_the_same_on_every_input_root_page()
    {
        var roots = CreateRoots(6, 60);
        const int budget = McpLimits.MinCallToolResultBudgetBytes;
        foreach (var requestMode in new[] { false, true })
        {
            var pages = await CollectRootPagesAsync(CapabilitiesCall(requestMode, roots, budget), budget);
            Assert.True(pages.Count >= 1);
            Assert.Single(pages.Select(page => page.GetProperty("configurationRef").GetString()).Distinct());
        }
    }

    [Fact]
    public void Mutation_capabilities_fit_the_minimum_call_result_budget()
    {
        var scope = Scope();
        var compact = McpOperationMapper.BuildCapabilities(scope, includeDiagnostics: false, compareConfig: new CompareConfig { RequireContext = false });
        var result = McpResultAdapter.Adapt(
            new SqlHarnessOutcome(SqlHarnessExitCode.Success, compact, null),
            "sqlharness_capabilities",
            new McpResultBudget(McpLimits.MinCallToolResultBudgetBytes));

        Assert.False(result.IsError);
        Assert.True(McpResultAdapter.MeasureBytes(result) <= McpLimits.MinCallToolResultBudgetBytes);
    }

    private McpScope ScopeWithRoots(IReadOnlyList<string> roots, int maxResultBytes = McpLimits.DefaultProcessResultCeilingBytes) =>
        McpScope.Create(
            new McpServerOptions
            {
                Profile = ProfileName,
                Vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["tenant"] = "frozen" },
                InputRoots = roots,
                MaxResultBytes = maxResultBytes,
            },
            ProfileStore.Load(_targetsFile));

    private McpProcessContext RequestProcessWithRoots(IReadOnlyList<string> roots, int maxResultBytes = McpLimits.DefaultProcessResultCeilingBytes) =>
        McpProcessContext.Create(
            new McpServerOptions
            {
                RequestScope = true,
                AllowedProfiles = [ProfileName],
                InputRoots = roots,
                MaxResultBytes = maxResultBytes,
            },
            () => ProfileStore.Load(_targetsFile));

    private string CreateRoot(string name)
    {
        var path = Path.Combine(_home, "input-roots", name);
        Directory.CreateDirectory(path);
        return path;
    }

    private string[] CreateRoots(int count, int nameLength) =>
        Enumerable.Range(0, count)
            .Select(index => CreateRoot(index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture) + new string('r', nameLength)))
            .ToArray();

    private Func<int, Task<CallToolResult>> CapabilitiesCall(bool requestMode, IReadOnlyList<string> roots, int maxResultBytes)
    {
        if (requestMode)
        {
            var handlers = new McpRequestToolHandlers(RequestProcessWithRoots(roots, maxResultBytes));
            return cursor => handlers.CapabilitiesAsync(null!, includeDiagnostics: true, inputRootCursor: cursor);
        }

        var scope = ScopeWithRoots(roots, maxResultBytes);
        var fixedHandlers = new McpToolHandlers(scope, scope.CreateModule());
        return cursor => fixedHandlers.CapabilitiesAsync(null!, includeDiagnostics: true, inputRootCursor: cursor);
    }

    private static JsonElement EnvelopeOf(CallToolResult result)
    {
        using var document = JsonDocument.Parse(TextOf(result));
        return document.RootElement.Clone();
    }

    private static int? NextCursorOf(JsonElement page) =>
        page.GetProperty("inputRootsNextCursor").ValueKind == JsonValueKind.Null
            ? null
            : page.GetProperty("inputRootsNextCursor").GetInt32();

    private static string[] RootsOf(JsonElement page) =>
        page.GetProperty("inputRoots").EnumerateArray().Select(item => item.GetString()!).ToArray();

    /// <summary>Follows inputRootsNextCursor from 0, asserting every page fits the budget and carries the raw document.</summary>
    private static async Task<List<JsonElement>> CollectRootPagesAsync(Func<int, Task<CallToolResult>> call, int maxResultBytes)
    {
        var pages = new List<JsonElement>();
        int? cursor = 0;
        while (cursor is not null)
        {
            Assert.True(pages.Count < 1000, "Input root paging did not terminate.");
            var result = await call(cursor.Value);
            Assert.False(result.IsError == true, TextOf(result));
            Assert.True(McpResultAdapter.MeasureBytes(result) <= maxResultBytes, "A capabilities page exceeded the result budget.");
            var envelope = EnvelopeOf(result);
            Assert.False(envelope.TryGetProperty("truncation", out _));
            var page = envelope.GetProperty("result");
            pages.Add(page);
            var next = NextCursorOf(page);
            if (next is not null)
                Assert.True(next > cursor, "The input root cursor did not advance.");
            cursor = next;
        }

        return pages;
    }

    [Fact]
    public void Fixed_capabilities_disclose_exactly_the_enforced_input_roots()
    {
        var first = CreateRoot("alpha");
        var second = CreateRoot("beta");
        var scope = ScopeWithRoots([second + Path.DirectorySeparatorChar, first]);

        var document = McpOperationMapper.BuildCapabilities(scope, includeDiagnostics: false);

        Assert.Equal(scope.InputRoots, document.InputRoots);
        Assert.Equal([second, first], document.InputRoots);
        Assert.Equal(2, document.InputRootCount);
        Assert.True(document.InputRootsComplete);
        Assert.Null(document.InputRootsNextCursor);
        Assert.Equal(0, document.InputRootsOmitted);
    }

    [Fact]
    public void Request_capabilities_disclose_exactly_the_enforced_input_roots()
    {
        var first = CreateRoot("gamma");
        var second = CreateRoot("delta");
        var process = RequestProcessWithRoots([first, second + Path.DirectorySeparatorChar]);

        var document = McpOperationMapper.BuildCapabilities(process, includeDiagnostics: true);

        Assert.Equal(process.InputRoots, document.InputRoots);
        Assert.Equal([first, second], document.InputRoots);
        Assert.Equal(2, document.InputRootCount);
        Assert.True(document.InputRootsComplete);
        Assert.Null(document.InputRootsNextCursor);
        Assert.Equal(0, document.InputRootsOmitted);
        Assert.Equal("2", document.Diagnostics!["inputRootCount"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capabilities_without_input_roots_report_an_empty_complete_inventory(bool requestMode)
    {
        var call = CapabilitiesCall(requestMode, [], McpLimits.MinCallToolResultBudgetBytes);

        var page = EnvelopeOf(await call(0)).GetProperty("result");

        Assert.Empty(RootsOf(page));
        Assert.Equal(0, page.GetProperty("inputRootCount").GetInt32());
        Assert.True(page.GetProperty("inputRootsComplete").GetBoolean());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("inputRootsNextCursor").ValueKind);
        Assert.Equal(0, page.GetProperty("inputRootsOmitted").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capabilities_return_several_short_input_roots_on_one_complete_page(bool requestMode)
    {
        var roots = CreateRoots(3, 4);

        var pages = await CollectRootPagesAsync(CapabilitiesCall(requestMode, roots, McpLimits.MinCallToolResultBudgetBytes), McpLimits.MinCallToolResultBudgetBytes);

        var page = Assert.Single(pages);
        Assert.Equal(roots, RootsOf(page));
        Assert.Equal(3, page.GetProperty("inputRootCount").GetInt32());
        Assert.True(page.GetProperty("inputRootsComplete").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capabilities_page_many_long_input_roots_within_the_minimum_budget(bool requestMode)
    {
        var roots = CreateRoots(30, 120);

        var pages = await CollectRootPagesAsync(CapabilitiesCall(requestMode, roots, McpLimits.MinCallToolResultBudgetBytes), McpLimits.MinCallToolResultBudgetBytes);

        Assert.True(pages.Count > 1, "Thirty long roots must not fit one 4096 B page.");
        Assert.Equal(roots, pages.SelectMany(RootsOf).ToArray());
        Assert.All(pages, page =>
        {
            Assert.NotEmpty(RootsOf(page));
            Assert.Equal(30, page.GetProperty("inputRootCount").GetInt32());
            Assert.Equal(0, page.GetProperty("inputRootsOmitted").GetInt32());
            Assert.False(page.GetProperty("inputRootsComplete").GetBoolean());
        });
        Assert.NotNull(NextCursorOf(pages[0]));
        Assert.Null(NextCursorOf(pages[^1]));
    }

    [Fact]
    public async Task Capabilities_omit_an_input_root_that_cannot_fit_any_page_and_still_terminate()
    {
        var shortBefore = CreateRoot("before");
        var longRootName = Path.Combine(Enumerable.Range(0, 8)
            .Select(index => index.ToString(System.Globalization.CultureInfo.InvariantCulture) + new string('é', 90))
            .ToArray());
        var longRoot = CreateRoot(longRootName);
        var serializedRoot = JsonSerializer.Serialize(longRoot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.True(Encoding.UTF8.GetByteCount(serializedRoot) > McpLimits.MinCallToolResultBudgetBytes,
            "The root must exceed the minimum response budget even by itself.");
        var shortAfter = CreateRoot("after");
        var call = CapabilitiesCall(requestMode: false, [shortBefore, longRoot, shortAfter], McpLimits.MinCallToolResultBudgetBytes);

        var pages = await CollectRootPagesAsync(call, McpLimits.MinCallToolResultBudgetBytes);

        Assert.Equal([shortBefore, shortAfter], pages.SelectMany(RootsOf).ToArray());
        Assert.Equal(1, pages.Sum(page => page.GetProperty("inputRootsOmitted").GetInt32()));
        Assert.All(pages, page => Assert.False(page.GetProperty("inputRootsComplete").GetBoolean()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capabilities_cursor_at_the_end_returns_an_empty_incomplete_page(bool requestMode)
    {
        var roots = CreateRoots(2, 4);
        var call = CapabilitiesCall(requestMode, roots, (int)McpLimits.DefaultCallToolResultBudgetBytes);

        var page = EnvelopeOf(await call(2)).GetProperty("result");

        Assert.Empty(RootsOf(page));
        Assert.Equal(2, page.GetProperty("inputRootCount").GetInt32());
        Assert.False(page.GetProperty("inputRootsComplete").GetBoolean());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("inputRootsNextCursor").ValueKind);

        var tail = EnvelopeOf(await call(1)).GetProperty("result");
        Assert.Equal(roots[1..], RootsOf(tail));
        Assert.False(tail.GetProperty("inputRootsComplete").GetBoolean());
    }

    [Theory]
    [InlineData(false, -1)]
    [InlineData(false, 3)]
    [InlineData(true, -1)]
    [InlineData(true, 3)]
    public async Task Capabilities_reject_an_input_root_cursor_outside_the_inventory(bool requestMode, int cursor)
    {
        var call = CapabilitiesCall(requestMode, CreateRoots(2, 4), (int)McpLimits.DefaultCallToolResultBudgetBytes);

        var result = await call(cursor);

        Assert.True(result.IsError == true);
        var envelope = EnvelopeOf(result);
        Assert.Equal("error", envelope.GetProperty("status").GetString());
        Assert.False(envelope.TryGetProperty("exitCode", out _));
        Assert.Equal("safety_rejected", envelope.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("The input root cursor is invalid.", envelope.GetProperty("error").GetProperty("message").GetString());
    }

    private sealed class RecordingModule : ISqlHarnessModule
    {
        public List<SqlHarnessOperation> Operations { get; } = [];

        public Task<SqlHarnessOutcome> ExecuteAsync(SqlHarnessOperation operation, CancellationToken ct = default)
        {
            Operations.Add(operation);
            return Task.FromResult(new SqlHarnessOutcome(SqlHarnessExitCode.Success, null, null));
        }
    }

    private static McpParameterArgument P(string name, string? type = null, string? value = null) =>
        new() { Name = name, Type = type, Value = value };

    private static void AssertQueryOperation(
        SqlHarnessQueryOperation actual,
        SqlTargetRequest target,
        string sql,
        SqlHarnessParameterInput[] parameters,
        int timeout,
        int maxRows)
    {
        Assert.Same(target, actual.Target);
        Assert.Equal(sql, actual.Sql);
        Assert.Empty(actual.Parameters);
        Assert.Equal(parameters, actual.TypedParameters);
        Assert.Equal(timeout, actual.TimeoutSeconds);
        Assert.Equal(maxRows, actual.MaxRows);
        Assert.False(actual.AllowMutation);
        Assert.Null(actual.ConfirmDatabase);
    }

    [Fact]
    public async Task Query_mapping_matches_cli_operation_and_never_mutates()
    {
        var scope = Scope();
        var operation = await McpOperationMapper.MapQueryAsync(
            scope, "SELECT 1", null, [P("customerId", "int", "42")], 30, 50, CancellationToken.None, dryRun: true);
        AssertQueryOperation(
            operation, scope.TargetRequest, "SELECT 1", [new("customerId", "int", "42")], 30, 50);
        Assert.True(operation.DryRun);
    }

    [Fact]
    public async Task Query_handler_records_the_same_operation_on_a_recording_module()
    {
        var scope = Scope();
        var recording = new RecordingModule();
        var handlers = new McpToolHandlers(scope, recording);
        var result = await handlers.QueryAsync(null!, "SELECT 1", null, [P("customerId", "int", "42")], 30, 50, dryRun: true);
        Assert.False(result.IsError == true);
        var operation = Assert.IsType<SqlHarnessQueryOperation>(Assert.Single(recording.Operations));
        AssertQueryOperation(
            operation, scope.TargetRequest, "SELECT 1", [new("customerId", "int", "42")], 30, 50);
        Assert.True(operation.DryRun);
    }

    [Theory]
    [InlineData(null, 47)]
    [InlineData(30, 30)]
    [InlineData(61, 61)]
    public async Task Query_handler_uses_configured_timeout_only_when_option_is_omitted(int? timeout, int expected)
    {
        var scope = Scope();
        var recording = new RecordingModule();
        var handlers = new McpToolHandlers(scope, recording, defaultExecutionTimeoutSeconds: 47);

        var result = await handlers.QueryAsync(null!, "SELECT 1", timeout: timeout);

        Assert.False(result.IsError == true);
        Assert.Equal(expected, Assert.IsType<SqlHarnessQueryOperation>(Assert.Single(recording.Operations)).TimeoutSeconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public async Task Query_handler_rejects_explicit_timeout_outside_safety_bounds(int timeout)
    {
        var scope = Scope();
        var recording = new RecordingModule();
        var handlers = new McpToolHandlers(scope, recording, defaultExecutionTimeoutSeconds: 47);

        var result = await handlers.QueryAsync(null!, "SELECT 1", timeout: timeout);

        Assert.True(result.IsError == true);
        Assert.Empty(recording.Operations);
    }

    [Fact]
    public async Task Every_timeout_tool_uses_the_configured_default_when_timeout_is_omitted()
    {
        var scope = Scope();
        var recording = new RecordingModule();
        var handlers = new McpToolHandlers(scope, recording, defaultExecutionTimeoutSeconds: 47);
        var source = new McpSqlSourceArgument { Sql = "SELECT 1" };

        await handlers.QueryAsync(null!, "SELECT 1");
        await handlers.MutationAsync(null!, "DELETE FROM dbo.T", dryRun: true);
        await handlers.MeasureAsync(null!, source, timeout: null);
        await handlers.CompareAsync(null!, source, source, "timeout-test", "whole", timeout: null);
        await handlers.CompareWithoutContextAsync(null!, source, source, timeout: null);
        await handlers.WatchAsync(null!, "SELECT 1");
        await handlers.SnapshotAsync(null!, "capture", "timeout-test", "SELECT 1");

        Assert.Equal(7, recording.Operations.Count);
        Assert.All(recording.Operations, operation => Assert.Equal(47, operation switch
        {
            SqlHarnessQueryOperation value => value.TimeoutSeconds,
            SqlHarnessMutationOperation value => value.TimeoutSeconds,
            SqlHarnessMeasureOperation value => value.TimeoutSeconds,
            SqlHarnessCompareOperation value => value.TimeoutSeconds,
            SqlHarnessCompareMatrixOperation value => value.TimeoutSeconds,
            SqlHarnessWatchOperation value => value.TimeoutSeconds,
            SqlHarnessSnapshotOperation value => value.TimeoutSeconds,
            _ => -1,
        }));
    }

    [Theory]
    [InlineData("10", 10)]
    [InlineData("90m", 5400)]
    [InlineData("24h", 86400)]
    public void Watch_duration_parsing_matches_shared_core_cap(string text, long seconds)
    {
        var duration = McpOperationMapper.ParseWatchDuration(text, TimeSpan.FromSeconds(30), "interval");
        Assert.Equal(TimeSpan.FromSeconds(seconds), duration);
        Assert.True(OperationLimits.IsWatchDuration(duration));
    }

    [Fact]
    public void Watch_duration_default_stays_in_adapter()
    {
        var fallback = TimeSpan.FromSeconds(30);
        Assert.Equal(fallback, McpOperationMapper.ParseWatchDuration(null, fallback, "interval"));
        Assert.Equal(fallback, McpOperationMapper.ParseWatchDuration("  ", fallback, "maxDuration"));
    }

    [Theory]
    [InlineData("25h", "maxDuration", "must not exceed 24 hours")]
    [InlineData("0", "interval", "positive integral value")]
    [InlineData("10d", "interval", "positive integral value")]
    public void Watch_duration_rejections_keep_adapter_messages(string text, string label, string fragment)
    {
        var exception = Assert.Throws<McpMappingException>(
            () => McpOperationMapper.ParseWatchDuration(text, TimeSpan.FromSeconds(30), label));
        Assert.Contains(fragment, exception.Message, StringComparison.Ordinal);
        Assert.Contains(label, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Measure_mapping_matches_cli_operation_with_setup_and_param_sets()
    {
        var scope = Scope();
        var root = Path.Combine(_home, "inputs");
        Directory.CreateDirectory(root);
        var queryFile = Path.Combine(root, "q.sql");
        var setupFile = Path.Combine(root, "s.sql");
        File.WriteAllText(queryFile, "SELECT @id;");
        File.WriteAllText(setupFile, "SELECT 1;");
        var setA = Path.Combine(root, "a.sqljson");
        var setB = Path.Combine(root, "b.sqljson");
        File.WriteAllText(setA, "{\"name\":\"a\",\"parameters\":[\"id:int=1\"]}");
        File.WriteAllText(setB, "{\"name\":\"b\",\"parameters\":[\"id:int=2\"]}");
        var rooted = McpScope.Create(
            new McpServerOptions
            {
                Profile = ProfileName,
                Vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["tenant"] = "frozen" },
                InputRoots = [root],
            },
            ProfileStore.Load(_targetsFile));
        var operation = await McpOperationMapper.MapMeasureAsync(
            rooted,
            new McpSqlSourceArgument { File = queryFile },
            new McpSqlSourceArgument { File = setupFile },
            [P("tenant", "nvarchar", "frozen")],
            [setA, setB],
            5,
            null,
            CancellationToken.None,
            dryRun: true);
        Assert.Same(rooted.TargetRequest, operation.Target);
        Assert.Equal("SELECT @id;", operation.QuerySql);
        Assert.Equal("SELECT 1;", operation.SetupSql);
        Assert.Empty(operation.Parameters);
        Assert.Equal([new SqlHarnessParameterInput("tenant", "nvarchar", "frozen")], operation.TypedParameters);
        Assert.Equal(5, operation.Repeat);
        Assert.Equal(30, operation.TimeoutSeconds);
        Assert.True(operation.DryRun);
        Assert.NotNull(operation.ParameterSets);
        Assert.Equal(["a", "b"], operation.ParameterSets.Select(set => set.Name).ToArray());
    }

    [Fact]
    public async Task Measure_mapping_accepts_optional_context_even_when_compare_context_is_required()
    {
        var scope = Scope();
        var operation = await McpOperationMapper.MapMeasureAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT 1" },
            null,
            null,
            null,
            5,
            null,
            CancellationToken.None,
            subject: "orders-report",
            optimizationScope: "whole");

        Assert.Equal(new CompareContext("orders-report", "whole"), operation.Context);

        var withoutContext = await McpOperationMapper.MapMeasureAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT 1" },
            null,
            null,
            null,
            5,
            null,
            CancellationToken.None);

        Assert.Null(withoutContext.Context);
    }

    [Fact]
    public async Task Measure_handler_forwards_context_even_when_compare_context_is_required()
    {
        var scope = Scope();
        var recording = new RecordingModule();
        var handlers = new McpToolHandlers(scope, recording, compareConfig: new CompareConfig { RequireContext = true });

        var result = await handlers.MeasureAsync(
            null!,
            new McpSqlSourceArgument { Sql = "SELECT 1" },
            subject: "orders-report",
            scope: "whole");

        Assert.False(result.IsError == true, TextOf(result));
        var operation = Assert.IsType<SqlHarnessMeasureOperation>(Assert.Single(recording.Operations));
        Assert.Equal(new CompareContext("orders-report", "whole"), operation.Context);
    }

    [Fact]
    public async Task Measure_mapping_rejects_invalid_context_labels()
    {
        var exception = await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapMeasureAsync(
            Scope(),
            new McpSqlSourceArgument { Sql = "SELECT 1" },
            null,
            null,
            null,
            5,
            null,
            CancellationToken.None,
            subject: "Orders Report",
            optimizationScope: "whole"));

        Assert.Contains("Compare context labels", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Measure_matrix_dry_run_uses_core_resolution_for_typed_nulls_and_indexes()
    {
        var scope = Scope();
        var operation = await McpOperationMapper.MapMeasureAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT @n" },
            null,
            null,
            null,
            5,
            null,
            CancellationToken.None,
            dryRun: true,
            matrix: new McpMatrixArgument { Name = "n", Type = "int", Values = ["1", null] });

        Assert.Empty(operation.ParameterSets ?? []);
        Assert.Equal("n", operation.TypedMatrix!.Name);
        Assert.Equal("int", operation.TypedMatrix.Type);
        Assert.Equal(new string?[] { "1", null }, operation.TypedMatrix.Values.ToArray());

        var outcome = await scope.CreateModule().ExecuteAsync(operation);
        Assert.Equal(SqlHarnessExitCode.Success, outcome.ExitCode);
        Assert.Equal(2, Assert.IsType<SqlHarnessDryRunReport>(outcome.Report).ParameterSets);
    }

    [Fact]
    public async Task Measure_matrix_uses_distinct_sessions_and_reports_zero_based_set_names()
    {
        var scope = Scope();
        var sessions = new CoreSessionFactory(blockFirstSession: false);
        var module = new SqlHarnessModule(sessions, scope.ProfileProvider);
        var operation = await McpOperationMapper.MapMeasureAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT @n" },
            null,
            null,
            null,
            1,
            null,
            CancellationToken.None,
            matrix: new McpMatrixArgument { Name = "n", Type = "int", Values = ["1", null] });

        var outcome = await module.ExecuteAsync(operation);
        Assert.Equal(SqlHarnessExitCode.Success, outcome.ExitCode);
        var report = Assert.IsType<SqlHarnessMeasureSetReport>(outcome.Report);
        Assert.Equal(["0", "1"], report.Sets.Select(set => set.Name).ToArray());
        Assert.Equal(2, sessions.ConnectedSessions);
    }

    [Fact]
    public async Task Measure_matrix_reuses_compare_matrix_duplicate_validation_before_connecting()
    {
        var scope = Scope();
        var sessions = new CoreSessionFactory(blockFirstSession: false);
        var module = new SqlHarnessModule(sessions, scope.ProfileProvider);
        var matrix = new McpMatrixArgument { Name = "n", Type = "int", Values = ["1", "01"] };
        var measure = await McpOperationMapper.MapMeasureAsync(
            scope, new McpSqlSourceArgument { Sql = "SELECT @n" }, null, null, null,
            1, null, CancellationToken.None, matrix: matrix);
        var compare = await McpOperationMapper.MapCompareAsync(
            scope, new McpSqlSourceArgument { Sql = "SELECT @n" }, new McpSqlSourceArgument { Sql = "SELECT @n" },
            null, null, 1, null, "ordered", matrix, CancellationToken.None, subject: "mapping-test", optimizationScope: "whole");

        var measureOutcome = await module.ExecuteAsync(measure);
        var compareOutcome = await module.ExecuteAsync(compare);
        var expected = "The --matrix option for SQL parameter '@n' contains a duplicate value.";
        Assert.Equal(SqlHarnessExitCode.Safety, measureOutcome.ExitCode);
        Assert.Equal(expected, measureOutcome.SafeError);
        Assert.Equal(expected, compareOutcome.SafeError);

        var tooManyValues = new McpMatrixArgument
        {
            Name = "n",
            Type = "int",
            Values = Enumerable.Range(0, 33).Select(value => value.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray(),
        };
        var overLimit = await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapMeasureAsync(
            scope, new McpSqlSourceArgument { Sql = "SELECT @n" }, null, null, null,
            1, null, CancellationToken.None, matrix: tooManyValues));
        Assert.Contains("Split into calls of at most 32 cases", overLimit.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("singleton remainder", overLimit.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, sessions.ConnectedSessions);
    }

    [Fact]
    public async Task Measure_matrix_reuses_compare_matrix_value_and_fixed_overlap_validation()
    {
        var scope = Scope();
        var module = scope.CreateModule();
        var cases = new[]
        {
            (new McpMatrixArgument { Name = "n", Type = "int", Values = ["1", "bad"] }, (IReadOnlyList<McpParameterArgument>?)null),
            (new McpMatrixArgument { Name = "n", Type = "int", Values = ["1", "2"] }, (IReadOnlyList<McpParameterArgument>)[P("n", "int", "9")]),
        };

        foreach (var (matrix, fixedParameters) in cases)
        {
            var measure = await McpOperationMapper.MapMeasureAsync(
                scope, new McpSqlSourceArgument { Sql = "SELECT @n" }, null, fixedParameters, null,
                1, null, CancellationToken.None, dryRun: true, matrix: matrix);
            var compare = await McpOperationMapper.MapCompareAsync(
                scope, new McpSqlSourceArgument { Sql = "SELECT @n" }, new McpSqlSourceArgument { Sql = "SELECT @n" },
                null, fixedParameters, 1, null, "ordered", matrix, CancellationToken.None, dryRun: true, subject: "mapping-test", optimizationScope: "whole");

            var measureOutcome = await module.ExecuteAsync(measure);
            var compareOutcome = await module.ExecuteAsync(compare);
            Assert.Equal(SqlHarnessExitCode.Safety, measureOutcome.ExitCode);
            Assert.Equal(compareOutcome.SafeError, measureOutcome.SafeError);
        }
    }

    [Fact]
    public async Task Compare_mapping_accepts_inline_parameter_sets_as_typed_core_sets()
    {
        var sets = new[]
        {
            new McpParameterSetArgument { Name = "small", Parameters = [P("id", "int", "1")] },
            new McpParameterSetArgument { Name = "large", Parameters = [P("id", "int", "20")] },
        };

        var operation = Assert.IsType<SqlHarnessCompareMatrixOperation>(await McpOperationMapper.MapCompareAsync(
            Scope(),
            new McpSqlSourceArgument { Sql = "SELECT @id" },
            new McpSqlSourceArgument { Sql = "SELECT @id" },
            null,
            null,
            5,
            null,
            "ordered",
            null,
            CancellationToken.None,
            parameterSets: sets,
            subject: "mapping-test",
            optimizationScope: "whole"));

        // Inline sets use the Core resolver directly; matrix metadata remains absent.

        Assert.Null(operation.TypedMatrix);
        var mappedSets = operation.ParameterSets!;
        Assert.Equal(["small", "large"], mappedSets.Select(set => set.Name).ToArray());
        Assert.Equal(
            [new SqlHarnessParameterInput("id", "int", "1"), new SqlHarnessParameterInput("id", "int", "20")],
            mappedSets.SelectMany(set => set.TypedParameters!).ToArray());
    }

    [Fact]
    public async Task Measure_and_compare_mapping_reject_multiple_parameter_set_sources()
    {
        var scope = Scope();
        var sets = new[]
        {
            new McpParameterSetArgument { Name = "a", Parameters = [P("id", "int", "1")] },
            new McpParameterSetArgument { Name = "b", Parameters = [P("id", "int", "2")] },
        };
        var matrix = new McpMatrixArgument { Name = "id", Type = "int", Values = ["1", "2"] };
        var query = new McpSqlSourceArgument { Sql = "SELECT @id" };

        var measure = await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapMeasureAsync(
            scope, query, null, null, null, 5, null, CancellationToken.None,
            parameterSets: sets, matrix: matrix));
        Assert.Equal("Use one of parameterSets, parameterSetFiles or matrix.", measure.Message);

        var compare = await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapCompareAsync(
            scope, query, query, null, null, 5, null, "ordered", matrix, CancellationToken.None,
            parameterSets: sets));
        Assert.Equal("Use one of parameterSets, parameterSetFiles or matrix.", compare.Message);

        var emptyInlineSets = await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapMeasureAsync(
            scope, query, null, null, null, 5, null, CancellationToken.None,
            parameterSets: Array.Empty<McpParameterSetArgument>()));
        Assert.Equal("Parameter sets must contain between 1 and 32 sets. Split into calls of at most 32 cases; a singleton remainder is supported.", emptyInlineSets.Message);

        var emptyFileList = await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapCompareAsync(
            scope, query, query, null, null, 5, null, "ordered", null, CancellationToken.None,
            parameterSetFiles: Array.Empty<string>()));
        Assert.Equal("Parameter sets must contain between 1 and 32 sets. Split into calls of at most 32 cases; a singleton remainder is supported.", emptyFileList.Message);
    }

    [Fact]
    public async Task Compare_mapping_builds_plain_and_matrix_variants_like_cli()
    {
        var scope = Scope();
        var plain = await McpOperationMapper.MapCompareAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT 1" },
            new McpSqlSourceArgument { Sql = "SELECT 2" },
            null, [P("tenant", "nvarchar", "frozen")], 5, 30, "multiset", null, CancellationToken.None, dryRun: true, subject: "mapping-test", optimizationScope: "whole");
        var compare = Assert.IsType<SqlHarnessCompareOperation>(plain);
        Assert.Equal("SELECT 1", compare.BaselineSql);
        Assert.Equal("SELECT 2", compare.CandidateSql);
        Assert.Equal(ResultComparisonMode.Multiset, compare.CompareResults);
        Assert.Empty(compare.Parameters);
        Assert.Equal([new SqlHarnessParameterInput("tenant", "nvarchar", "frozen")], compare.TypedParameters);
        Assert.True(compare.DryRun);

        var matrix = await McpOperationMapper.MapCompareAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT @n" },
            new McpSqlSourceArgument { Sql = "SELECT @n" },
            null, null, 5, 30, "ordered",
            new McpMatrixArgument { Name = "BatchSize", Type = "int", Values = ["1", "20", "100"] },
            CancellationToken.None,
            dryRun: true,
            subject: "mapping-test",
            optimizationScope: "whole");
        var matrixOperation = Assert.IsType<SqlHarnessCompareMatrixOperation>(matrix);
        Assert.Equal(string.Empty, matrixOperation.Matrix);
        Assert.Empty(matrixOperation.Parameters);
        Assert.Equal([], matrixOperation.TypedParameters);
        Assert.NotNull(matrixOperation.TypedMatrix);
        Assert.Equal("BatchSize", matrixOperation.TypedMatrix.Name);
        Assert.Equal("int", matrixOperation.TypedMatrix.Type);
        Assert.Equal(new string?[] { "1", "20", "100" }, matrixOperation.TypedMatrix.Values.ToArray());
        Assert.True(matrixOperation.DryRun);

        // Shape checks stay in the mapper; value checks belong to Core.
        foreach (var malformed in new[]
        {
            new McpMatrixArgument { Name = " ", Type = "int", Values = ["1", "2"] },
            new McpMatrixArgument { Name = "BatchSize", Type = "", Values = ["1", "2"] },
        })
        {
            await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapCompareAsync(
                scope,
                new McpSqlSourceArgument { Sql = "SELECT @n" },
                new McpSqlSourceArgument { Sql = "SELECT @n" },
                null, null, 5, 30, "ordered", malformed, CancellationToken.None, subject: "mapping-test", optimizationScope: "whole"));
        }

        await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapCompareAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT @n" },
            new McpSqlSourceArgument { Sql = "SELECT @n" },
            null, null, 5, 30, "bogus", null, CancellationToken.None, subject: "mapping-test", optimizationScope: "whole"));
    }

    [Fact]
    public async Task Compare_mapping_carries_compare_nullability_and_rejects_it_with_off()
    {
        var scope = Scope();
        McpSqlSourceArgument a = new() { Sql = "SELECT 1" }, b = new() { Sql = "SELECT 2" };
        var matrixArgument = new McpMatrixArgument { Name = "N", Type = "int", Values = ["1", "2"] };

        var defaults = Assert.IsType<SqlHarnessCompareOperation>(
            await McpOperationMapper.MapCompareAsync(scope, a, b, null, null, 5, 30, "ordered", null, CancellationToken.None, subject: "mapping-test", optimizationScope: "whole"));
        Assert.False(defaults.CompareNullability);

        var strict = Assert.IsType<SqlHarnessCompareOperation>(
            await McpOperationMapper.MapCompareAsync(scope, a, b, null, null, 5, 30, "set", null, CancellationToken.None, compareNullability: true, subject: "mapping-test", optimizationScope: "whole"));
        Assert.True(strict.CompareNullability);

        var strictMatrix = Assert.IsType<SqlHarnessCompareMatrixOperation>(
            await McpOperationMapper.MapCompareAsync(scope, a, b, null, null, 5, 30, "multiset", matrixArgument, CancellationToken.None, compareNullability: true, subject: "mapping-test", optimizationScope: "whole"));
        Assert.True(strictMatrix.CompareNullability);

        foreach (var matrix in new McpMatrixArgument?[] { null, matrixArgument })
        {
            var ex = await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapCompareAsync(
                scope, a, b, null, null, 5, 30, "off", matrix, CancellationToken.None, compareNullability: true, subject: "mapping-test", optimizationScope: "whole"));
            Assert.Equal("compareNullability requires compareResults ordered, multiset, or set.", ex.Message);
        }
    }

    // 012/T2 regression: the old text bridge rejected a comma and an empty
    // string in the mapper and could not carry a JSON null at all. The values
    // must now reach Core as structure, in caller order, with no text matrix.
    [Theory]
    [InlineData("[\"a,b\",\"c\"]")]
    [InlineData("[\"\",\"c\"]")]
    [InlineData("[null,\"c\"]")]
    [InlineData("[\"a,b\",\"\",null,\"null\"]")]
    public async Task Matrix_values_with_comma_empty_and_null_reach_core_as_structure(string valuesJson)
    {
        var scope = Scope();
        var recording = new RecordingModule();
        var handlers = new McpToolHandlers(scope, recording);
        var matrix = JsonSerializer.Deserialize<McpMatrixArgument>(
            "{\"name\":\"Label\",\"type\":\"nvarchar(20)\",\"values\":" + valuesJson + "}")!;

        var result = await handlers.CompareAsync(
            null!,
            new McpSqlSourceArgument { Sql = "SELECT @Label" },
            new McpSqlSourceArgument { Sql = "SELECT @Label" },
            "label-query",
            "whole",
            matrix: matrix);

        Assert.False(result.IsError == true);
        var operation = Assert.IsType<SqlHarnessCompareMatrixOperation>(Assert.Single(recording.Operations));
        Assert.Equal(string.Empty, operation.Matrix);
        Assert.NotNull(operation.TypedMatrix);
        Assert.Equal("Label", operation.TypedMatrix.Name);
        Assert.Equal("nvarchar(20)", operation.TypedMatrix.Type);
        Assert.Equal(JsonSerializer.Deserialize<string?[]>(valuesJson), operation.TypedMatrix.Values.ToArray());
    }

    [Fact]
    public async Task Compare_setup_table_variable_diagnostic_is_generic_and_survives_mcp_redaction()
    {
        const string variableName = "requestPrivateTableSentinel";
        const string typeName = "PrivateTableTypeSentinel";
        const string value = "privateValueSentinel9384";
        var scope = Scope();
        var handlers = new McpToolHandlers(scope, scope.CreateModule(new CompareConfig { RequireContext = false }));

        var result = await handlers.CompareWithoutContextAsync(
            null!,
            new McpSqlSourceArgument { Sql = "SELECT 1" },
            new McpSqlSourceArgument { Sql = "SELECT 1" },
            setup: new McpSqlSourceArgument
            {
                Sql = $"DECLARE @{variableName} dbo.{typeName}; INSERT @{variableName} (Id) VALUES ('{value}')",
            });

        Assert.True(result.IsError == true);
        var output = TextOf(result);
        Assert.Contains("Table-position variables require an earlier inline TABLE declaration in the same batch.", output, StringComparison.Ordinal);
        Assert.Contains("Named user-defined types are not proven as table variables.", output, StringComparison.Ordinal);
        Assert.Contains("Setup variables do not cross into benchmark batches.", output, StringComparison.Ordinal);
        Assert.DoesNotContain(variableName, output, StringComparison.Ordinal);
        Assert.DoesNotContain(typeName, output, StringComparison.Ordinal);
        Assert.DoesNotContain(value, output, StringComparison.Ordinal);
        Assert.DoesNotContain("INSERT", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compare_rejects_setup_only_variable_reference_before_connection_without_echoing_input()
    {
        const string variableName = "requestVariableScopeSentinel";
        const string value = "valueScopeSentinel9384";
        var scope = Scope();
        var handlers = new McpToolHandlers(scope, scope.CreateModule(new CompareConfig { RequireContext = false }));

        var result = await handlers.CompareWithoutContextAsync(
            null!,
            new McpSqlSourceArgument { Sql = $"SELECT @{variableName}" },
            new McpSqlSourceArgument { Sql = "SELECT 1" },
            setup: new McpSqlSourceArgument { Sql = $"DECLARE @{variableName} int = 47913; SELECT '{value}'" });

        Assert.True(result.IsError == true);
        var output = TextOf(result);
        Assert.Contains(
            "A variable declared in setup is referenced by a benchmark batch. Setup variables do not cross into benchmark batches.",
            output,
            StringComparison.Ordinal);
        Assert.DoesNotContain(variableName, output, StringComparison.Ordinal);
        Assert.DoesNotContain(value, output, StringComparison.Ordinal);
        Assert.DoesNotContain("47913", output, StringComparison.Ordinal);
    }

    // The fixed-name clash is the last matrix check in Core and runs only
    // after every value is bound, so reaching it offline proves the Core
    // binder accepted the comma, the empty string, the typed NULL and the
    // text "null" as four distinct values.
    [Fact]
    public async Task Matrix_comma_empty_null_and_null_text_bind_in_core_as_distinct_values()
    {
        var scope = Scope();
        var operation = await McpOperationMapper.MapCompareAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT @Label" },
            new McpSqlSourceArgument { Sql = "SELECT @Label" },
            null, [P("label", "int", "7")], 5, 30, "ordered",
            JsonSerializer.Deserialize<McpMatrixArgument>(
                "{\"name\":\"Label\",\"type\":\"nvarchar(20)\",\"values\":[\"a,b\",\"\",null,\"null\"]}"),
                CancellationToken.None,
                subject: "mapping-test",
                optimizationScope: "whole");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var outcome = await scope.CreateModule().ExecuteAsync(operation, cts.Token);
        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal("The --matrix option for SQL parameter '@Label' duplicates a fixed parameter.", outcome.SafeError);
    }

    [Theory]
    [InlineData("nvarchar(20)", "[null,null]", "The --matrix option for SQL parameter '@Label' contains a duplicate value.")]
    [InlineData("nvarchar(20)", "[\"\",\"\"]", "The --matrix option for SQL parameter '@Label' contains a duplicate value.")]
    [InlineData("int", "[\"1\",\"\"]", "The --matrix option for SQL parameter '@Label' of type 'int' with value '' is invalid.")]
    [InlineData("int", "[\"1\",\"2,3\"]", "The --matrix option for SQL parameter '@Label' of type 'int' with value '2,3' is invalid.")]
    public async Task Matrix_value_rejections_come_from_the_core_binder(string type, string valuesJson, string expected)
    {
        var scope = Scope();
        var operation = await McpOperationMapper.MapCompareAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT @Label" },
            new McpSqlSourceArgument { Sql = "SELECT @Label" },
            null, null, 5, 30, "ordered",
            JsonSerializer.Deserialize<McpMatrixArgument>(
                "{\"name\":\"Label\",\"type\":\"" + type + "\",\"values\":" + valuesJson + "}"),
            CancellationToken.None,
            subject: "mapping-test",
            optimizationScope: "whole");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var outcome = await scope.CreateModule().ExecuteAsync(operation, cts.Token);
        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal(expected, outcome.SafeError);
    }

    [Fact]
    public async Task Watch_mapping_applies_cli_defaults_and_exclusive_stop()
    {
        var scope = Scope();
        var operation = await McpOperationMapper.MapWatchAsync(
            scope, "SELECT 1", null, null, 30, 50, null, null, null, null, CancellationToken.None);
        Assert.Null(operation.Until);
        Assert.Equal(3, operation.UntilUnchanged);
        Assert.Equal(TimeSpan.FromSeconds(30), operation.Interval);
        Assert.Equal(TimeSpan.FromMinutes(15), operation.MaxDuration);

        var until = await McpOperationMapper.MapWatchAsync(
            scope, "SELECT 1", null, null, 30, 50, "Imported >= 1000", null, "10s", "5m", CancellationToken.None);
        Assert.Equal("Imported >= 1000", until.Until);
        Assert.Null(until.UntilUnchanged);

        await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapWatchAsync(
            scope, "SELECT 1", null, null, 30, 50, "x > 1", 2, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapWatchAsync(
            scope, "SELECT 1", null, null, 30, 50, null, null, "25h", null, CancellationToken.None));
    }

    [Fact]
    public async Task Snapshot_mapping_never_sets_force()
    {
        var scope = Scope();
        var capture = await McpOperationMapper.MapSnapshotAsync(
            scope, "capture", "before-import", "SELECT 1", null, null, 30, 50, CancellationToken.None);
        Assert.False(capture.Diff);
        Assert.False(capture.Force);
        Assert.Equal("before-import", capture.Name);
        var diff = await McpOperationMapper.MapSnapshotAsync(
            scope, "diff", "before-import", "SELECT 1", null, null, 30, 50, CancellationToken.None);
        Assert.True(diff.Diff);
        Assert.False(diff.Force);
        await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapSnapshotAsync(
            scope, "capture", "not a name!", "SELECT 1", null, null, 30, 50, CancellationToken.None));
        await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapSnapshotAsync(
            scope, "overwrite", "before-import", "SELECT 1", null, null, 30, 50, CancellationToken.None));
    }

    [Fact]
    public async Task Plan_mapping_carries_text_and_footprint()
    {
        var scope = Scope();
        var operation = await McpOperationMapper.MapPlanAsync(scope, "<a/>", null, CancellationToken.None);
        Assert.Equal("<a/>", operation.ShowplanXml);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("<a/>"), operation.RawFootprint.Bytes);
        Assert.Equal(1, operation.RawFootprint.Lines);
    }

    [Fact]
    public void Parameter_mapping_preserves_null_decimal_unicode_and_separator_characters()
    {
        Assert.Empty(McpOperationMapper.MapParameters(null));
        Assert.Equal([new SqlHarnessParameterInput("a", null, null)], McpOperationMapper.MapParameters([P("a")]));
        Assert.Equal([new SqlHarnessParameterInput("a", "int", null)], McpOperationMapper.MapParameters([P("a", "int")]));
        Assert.Equal(
            [new SqlHarnessParameterInput("amount", "decimal(19,4)", "1234.5600")],
            McpOperationMapper.MapParameters([P("amount", "decimal(19,4)", "1234.5600")]));
        Assert.Equal(
            [new SqlHarnessParameterInput("note", "nvarchar", UnicodeValue)],
            McpOperationMapper.MapParameters([P("note", "nvarchar", UnicodeValue)]));
        foreach (var value in new[] { "a=b", "a,b", "a:b", "", "null" })
        {
            Assert.Equal(
                [new SqlHarnessParameterInput("note", "nvarchar", value)],
                McpOperationMapper.MapParameters([P("note", "nvarchar", value)]));
        }

        Assert.Throws<McpMappingException>(() => McpOperationMapper.MapParameters([P("  ")]));
    }

    [Fact]
    public void Parameter_mapping_preserves_table_and_list_sources_and_values()
    {
        var mapped = McpOperationMapper.MapParameters(
        [
            new McpParameterArgument
            {
                Name = "Ids",
                Type = "dbo.IdList",
                Kind = "tvp",
                Rows = [["1"], ["2"]],
            },
            new McpParameterArgument
            {
                Name = "Filter",
                Type = "int",
                Kind = "list",
                Values = ["3", "4"],
            },
        ]);

        Assert.Equal("tvp", mapped[0].Kind);
        Assert.Equal("dbo.IdList", mapped[0].Type);
        Assert.Equal(
            new IReadOnlyList<string?>[] { new string?[] { "1" }, new string?[] { "2" } },
            mapped[0].Rows);
        Assert.Equal("list", mapped[1].Kind);
        Assert.Equal(["3", "4"], mapped[1].Values);
        Assert.DoesNotContain("1", mapped[0].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Parameter_mapping_rejects_inline_and_file_table_sources_together()
    {
        var exception = Assert.Throws<McpMappingException>(() => McpOperationMapper.MapParameters(
        [
            new McpParameterArgument
            {
                Name = "Ids",
                Type = "dbo.IdList",
                Kind = "tvp",
                Rows = [["1"]],
                RowsFrom = "SELECT Id FROM dbo.Source",
            },
        ]));

        Assert.Contains("Ids", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parameter_mapping_rejects_source_fields_from_the_other_kind_and_accepts_empty_list()
    {
        Assert.Throws<McpMappingException>(() => McpOperationMapper.MapParameters(
        [
            new McpParameterArgument
            {
                Name = "Ids",
                Type = "dbo.IdList",
                Kind = "tvp",
                ValuesFrom = "SELECT Id FROM dbo.Source",
            },
        ]));
        Assert.Throws<McpMappingException>(() => McpOperationMapper.MapParameters(
        [
            new McpParameterArgument
            {
                Name = "Ids",
                Type = "int",
                Kind = "list",
                RowsFrom = "SELECT Id FROM dbo.Source",
            },
        ]));

        var emptyList = Assert.Single(McpOperationMapper.MapParameters(
        [new McpParameterArgument { Name = "Ids", Type = "int", Kind = "list", Values = [] }]));
        Assert.Empty(emptyList.Values!);
    }

    [Fact]
    public async Task Mutation_mapping_rejects_table_and_list_parameters_with_the_contract_message()
    {
        var exception = await Assert.ThrowsAsync<McpMappingException>(() => McpOperationMapper.MapMutationAsync(
            Scope(),
            "UPDATE dbo.Target SET Enabled = 0",
            null,
            [new McpParameterArgument { Name = "Ids", Kind = "tvp", Type = "dbo.IdList", Rows = [["1"]] }],
            30,
            50,
            "db",
            "session",
            CancellationToken.None));

        Assert.Equal("table-valued and list parameters are not supported by mutation", exception.Message);
    }

    [Fact]
    public async Task Watch_and_snapshot_mapping_carry_typed_parameters()
    {
        var scope = Scope();
        SqlHarnessParameterInput[] expected = [new("note", "nvarchar", "a,b")];
        var watch = await McpOperationMapper.MapWatchAsync(
            scope, "SELECT @note", null, [P("note", "nvarchar", "a,b")], 30, 50, null, null, null, null, CancellationToken.None);
        Assert.Empty(watch.Parameters);
        Assert.Equal(expected, watch.TypedParameters);
        var snapshot = await McpOperationMapper.MapSnapshotAsync(
            scope, "capture", "before-import", "SELECT @note", null, [P("note", "nvarchar", "a,b")], 30, 50, CancellationToken.None);
        Assert.Empty(snapshot.Parameters);
        Assert.Equal(expected, snapshot.TypedParameters);
    }

    [Fact]
    public async Task Duplicate_and_unknown_type_parameters_fail_in_core_without_value_echo()
    {
        var scope = Scope();
        var module = scope.CreateModule();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var duplicate = await McpOperationMapper.MapQueryAsync(
            scope, "SELECT @a;", null, [P("a", "int", "1"), P("a", "int", "2")], 30, 50, CancellationToken.None);
        Assert.Equal(
            [new SqlHarnessParameterInput("a", "int", "1"), new SqlHarnessParameterInput("a", "int", "2")],
            duplicate.TypedParameters);
        var duplicateOutcome = await module.ExecuteAsync(duplicate, cts.Token);
        Assert.Equal(SqlHarnessExitCode.Safety, duplicateOutcome.ExitCode);

        var unknown = await McpOperationMapper.MapQueryAsync(
            scope, "SELECT @a;", null, [P("a", "frobnicate", SecretValue)], 30, 50, CancellationToken.None);
        var unknownOutcome = await module.ExecuteAsync(unknown, cts.Token);
        Assert.Equal(SqlHarnessExitCode.Safety, unknownOutcome.ExitCode);
        Assert.DoesNotContain(SecretValue, unknownOutcome.SafeError ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disallowed_sql_never_opens_a_session()
    {
        var scope = Scope();
        var operation = await McpOperationMapper.MapQueryAsync(
            scope, CrossDatabaseSql, null, null, 5, 50, CancellationToken.None);
        Assert.Equal(CrossDatabaseSql, operation.Sql);
        var outcome = await scope.CreateModule().ExecuteAsync(
            operation, new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Contains("safety rejection", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Invalid_matrix_values_fail_in_core_with_a_specific_diagnostic()
    {
        var scope = Scope();
        var operation = await McpOperationMapper.MapCompareAsync(
            scope,
            new McpSqlSourceArgument { Sql = "SELECT @n" },
            new McpSqlSourceArgument { Sql = "SELECT @n" },
            null, null, 5, 30, "ordered",
            new McpMatrixArgument { Name = "n", Type = "int", Values = ["1", SecretValue] },
            CancellationToken.None,
            subject: "mapping-test",
            optimizationScope: "whole");
        var outcome = await scope.CreateModule().ExecuteAsync(
            operation, new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal(
            $"The --matrix option for SQL parameter '@n' of type 'int' with value '{SecretValue}' is invalid.",
            outcome.SafeError);
    }

    [Fact]
    public void Capabilities_report_engine_availability_without_connecting()
    {
        var pg = Scope(PgProfileName);
        Assert.Equal(SqlEngine.Postgres, pg.ResolvedTarget.Engine);
        var capabilities = McpOperationMapper.BuildCapabilities(pg, includeDiagnostics: false);
        Assert.Equal(["postgres"], capabilities.Engines);
        Assert.Equal("fixed", capabilities.ScopeMode);

        var sqlserver = McpOperationMapper.BuildCapabilities(Scope(), includeDiagnostics: false);
        Assert.Equal(["sqlserver"], sqlserver.Engines);
    }

    [Fact]
    public void Plan_text_policy_keeps_statement_text_and_predicates_unchanged_when_included()
    {
        var child = new PlanNode("Index Seek", "Index Seek", "dbo.T", "IX_T", 1, 1, 1, 0.1, "[Id]=(42) AND [Note]='x' AND password='hunter2-synthetic'", [], []);
        var root = new PlanNode("Nested Loops", "Inner Join", null, null, 2, 2, 1, 0.9, "OuterRefs", [], [child]);
        var plan = new DistilledPlan([new PlanStatement("SELECT * FROM dbo.T WHERE Id = 42 AND access_token=tok-synthetic", root, [])]);

        var kept = Assert.IsType<DistilledPlan>(McpPlanTextPolicy.Apply(plan, includeText: true));

        Assert.Contains("Id = 42", kept.Statements[0].StatementText, StringComparison.Ordinal);
        Assert.Contains("tok-synthetic", kept.Statements[0].StatementText, StringComparison.Ordinal);
        Assert.Equal("OuterRefs", kept.Statements[0].Root.Predicate);
        var keptChild = kept.Statements[0].Root.Children[0];
        Assert.Contains("[Id]=(42)", keptChild.Predicate, StringComparison.Ordinal);
        Assert.Contains("[Note]='x'", keptChild.Predicate, StringComparison.Ordinal);
        Assert.Contains("hunter2-synthetic", keptChild.Predicate, StringComparison.Ordinal);
        Assert.Equal("dbo.T", keptChild.ObjectName);
        Assert.Equal(plan.Statements[0].Root.EstimatedRows, kept.Statements[0].Root.EstimatedRows);
    }

    [Fact]
    public void Plan_text_policy_returns_password_predicate_unchanged_when_text_is_included()
    {
        const string predicate = "[Password]=N'x'";
        var node = new PlanNode("Index Seek", null, null, null, 1, 1, 1, 0.1, predicate, [], []);
        var plan = new DistilledPlan([new PlanStatement(null, node, [])]);

        var kept = Assert.IsType<DistilledPlan>(McpPlanTextPolicy.Apply(plan, includeText: true));

        Assert.Equal(predicate, kept.Statements[0].Root.Predicate);
    }

    [Fact]
    public void Plan_text_policy_omits_text_when_excluded_and_passes_other_reports_through()
    {
        var child = new PlanNode("Index Seek", "Index Seek", "dbo.T", "IX_T", 1, 1, 1, 0.1, "[Id]=@id", [], []);
        var root = new PlanNode("Nested Loops", "Inner Join", null, null, 2, 2, 1, 0.9, "OuterRefs", [], [child]);
        var plan = new DistilledPlan([new PlanStatement("SELECT * FROM dbo.T WHERE Id = 1", root, [])]);
        var stripped = Assert.IsType<DistilledPlan>(McpPlanTextPolicy.Apply(plan, includeText: false));
        Assert.Null(stripped.Statements[0].StatementText);
        Assert.Null(stripped.Statements[0].Root.Predicate);
        Assert.Null(stripped.Statements[0].Root.Children[0].Predicate);
        Assert.Equal("Index Seek", stripped.Statements[0].Root.Children[0].PhysicalOp);
        Assert.Equal("dbo.T", stripped.Statements[0].Root.Children[0].ObjectName);
        Assert.Null(McpPlanTextPolicy.Apply(null, includeText: true));
        var passthrough = new object();
        Assert.Same(passthrough, McpPlanTextPolicy.Apply(passthrough, includeText: false));
    }

    [Fact]
    public void Adapter_does_not_strip_plan_text_that_the_tool_policy_kept()
    {
        var node = new PlanNode("Index Seek", "Index Seek", "dbo.T", "IX_T", 1, 1, 1, 0.1, "[Id]=(42)", [], []);
        var plan = new DistilledPlan([new PlanStatement("SELECT 42", node, [])]);
        var text = Assert.Single(McpResultAdapter.Adapt(
            new SqlHarnessOutcome(SqlHarnessExitCode.Success, plan, null), "sqlharness_plan").Content.OfType<TextContentBlock>()).Text;
        Assert.Contains("[Id]=(42)", text, StringComparison.Ordinal);
        Assert.Contains("SELECT 42", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snapshot_handler_records_no_force_and_rejects_before_execution()
    {
        var scope = Scope();
        var recording = new RecordingModule();
        var handlers = new McpToolHandlers(scope, recording);
        var capture = await handlers.SnapshotAsync(null!, "capture", "n1", "SELECT 1");
        Assert.False(capture.IsError == true);
        var operation = Assert.IsType<SqlHarnessSnapshotOperation>(Assert.Single(recording.Operations));
        Assert.False(operation.Force);
        Assert.False(operation.Diff);

        var rejected = await handlers.SnapshotAsync(null!, "capture", "bad name!");
        Assert.True(rejected.IsError == true);
        Assert.Single(recording.Operations);
    }

    [Fact]
    public async Task Artifact_handler_rejects_unsafe_sections_before_any_read()
    {
        var scope = Scope();
        var recording = new RecordingModule();
        var handlers = new McpToolHandlers(scope, recording);
        var result = await handlers.ArtifactAsync(null!, "anything", "raw");
        Assert.True(result.IsError == true);
        Assert.Empty(recording.Operations);
    }

    // 003/T2 RED: the artifact tool envelope must refuse foreign and legacy
    // artifacts with isError=true before any projection. The old path serves
    // them with isError=false, so refusal tests fail until T3 enforces the
    // manifest owner from the frozen scope in Core.

    private const string ArtifactScopeProfile = "mcp-artifact-own";
    private const string ArtifactForeignProfile = "mcp-artifact-foreign";

    private void WriteArtifactTargetsFile() => File.WriteAllText(
        _targetsFile,
        "{\""
        + ArtifactScopeProfile + "\": {\"server\": \"artifact-own.invalid\", \"database\": \"artifactdb\", \"vars\": {\"tenant\": \"^frozen$\"}, \"auth\": \"integrated\"}, \""
        + ArtifactForeignProfile + "\": {\"server\": \"artifact-foreign.invalid\", \"database\": \"artifactdb\", \"vars\": {\"tenant\": \"^frozen$\"}, \"auth\": \"integrated\"}}");

    private McpScope ArtifactScope(string profile) => McpScope.Create(
        new McpServerOptions
        {
            Profile = profile,
            Vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["tenant"] = "frozen" },
        },
        ProfileStore.Load(_targetsFile));

    private static string ArtifactOwnerJson(McpScope scope) =>
        "{\"profile\": " + JsonSerializer.Serialize(scope.TargetRequest.Profile)
        + ", \"vars\": {\"tenant\": \"frozen\"}"
        + ", \"engine\": \"sqlserver\""
        + ", \"server\": " + JsonSerializer.Serialize(scope.ResolvedTarget.Server)
        + ", \"database\": " + JsonSerializer.Serialize(scope.ResolvedTarget.Database) + "}";

    private static string WriteMappingArtifact(string id, string? ownerJson)
    {
        var root = SqlHarnessPaths.CompareDir;
        Directory.CreateDirectory(root);
        var directory = Path.Combine(root, id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "manifest.json"),
            "{\"manifestVersion\": 1, \"artifactKind\": \"compare\", \"reportFile\": \"report.json\", \"sections\": [\"summary\", \"metrics\", \"operators\", \"statements\"]"
            + ", \"producerOperationRef\": \"producer-root\""
            + (ownerJson is null ? string.Empty : ", \"owner\": " + ownerJson) + "}");
        var report = new SqlHarnessCompareReport(
            new SqlHarnessTargetIdentityReport("artifact-own.invalid", "artifactdb", "artifact-own.invalid", "artifactdb", "profile"),
            5, 10, true,
            new CompareVariantReport(
                "baseline",
                new CompareDistribution(1, 2, 3),
                new CompareDistribution(10, 20, 30),
                new CompareDistribution(3, 4, 5),
                new Dictionary<string, long>(),
                [new CompareOperatorReport(1, "Index Seek", "Clients", false, false, false)],
                []),
            new CompareVariantReport(
                "candidate",
                new CompareDistribution(1, 2, 3),
                new CompareDistribution(4, 5, 6),
                new CompareDistribution(3, 4, 5),
                new Dictionary<string, long>(),
                [new CompareOperatorReport(1, "Index Seek", "Clients", false, false, false)],
                []),
            null);
        File.WriteAllText(
            Path.Combine(directory, "report.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(directory, ArtifactReader.StatementsFileName),
            "{\"artifactId\":\"fixture\",\"artifactKind\":\"compare\",\"statements\":[{\"variant\":\"baseline\",\"statementOrdinal\":0,\"statementHash\":\"" + new string('a', 64) + "\",\"cpuTimeMilliseconds\":10,\"elapsedTimeMilliseconds\":15,\"degreeOfParallelism\":2,\"topOperators\":[{\"nodeId\":0,\"physicalOp\":\"Index Seek\",\"object\":\"[dbo].[T]\",\"index\":\"[IX_T]\",\"estimatedRows\":2,\"actualRows\":4,\"executions\":1}]}],\"omittedStatements\":0}");
        return id;
    }

    [Fact]
    public async Task Artifact_handler_returns_projection_for_own_scope()
    {
        WriteArtifactTargetsFile();
        var scope = ArtifactScope(ArtifactScopeProfile);
        var id = WriteMappingArtifact("handler-own-artifact", ArtifactOwnerJson(scope));
        var handlers = new McpToolHandlers(scope, new SqlHarnessModule());

        var result = await handlers.ArtifactAsync(null!, id, "summary");

        Assert.False(result.IsError == true);
    }

    [Fact]
    public async Task Artifact_handler_returns_safe_statements_projection_for_own_scope()
    {
        WriteArtifactTargetsFile();
        var scope = ArtifactScope(ArtifactScopeProfile);
        var id = WriteMappingArtifact("handler-own-statements-artifact", ArtifactOwnerJson(scope));
        var handlers = new McpToolHandlers(scope, new SqlHarnessModule());

        var result = await handlers.ArtifactAsync(null!, id, "statements");
        var payload = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));

        Assert.False(result.IsError == true);
        Assert.Contains("statementHash", payload, StringComparison.Ordinal);
        Assert.Contains("Index Seek", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("StatementText", payload, StringComparison.Ordinal);
        using var envelope = JsonDocument.Parse(payload);
        Assert.False(envelope.RootElement.TryGetProperty("operationRef", out _));
        Assert.False(envelope.RootElement.TryGetProperty("parentOperationRef", out _));
        Assert.DoesNotContain("producer-root", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Artifact_handler_maps_plan_selectors_and_rejects_them_for_other_sections()
    {
        WriteArtifactTargetsFile();
        var scope = ArtifactScope(ArtifactScopeProfile);
        var id = WriteMappingArtifact("handler-own-plan-artifact", ArtifactOwnerJson(scope));
        var directory = Path.Combine(SqlHarnessPaths.CompareDir, id);
        Directory.CreateDirectory(Path.Combine(directory, "plans"));
        const string planName = "baseline-001-000-000.plan.json";
        File.WriteAllText(Path.Combine(directory, "plans", planName),
            "{\"statements\":[{\"sql\":\"SELECT plan\",\"root\":{\"physicalOp\":\"Seek\",\"predicate\":\"knownpred\"}}]}");
        File.WriteAllText(Path.Combine(directory, "runs.jsonl"), JsonSerializer.Serialize(new
        {
            variant = "baseline",
            repetition = 1,
            planJsonFiles = new[] { planName },
        }));
        var handlers = new McpToolHandlers(scope, new SqlHarnessModule());

        var result = await handlers.ArtifactAsync(null!, id, "plan", variant: "baseline", statement: 0,
            repetition: 1, includeText: true);
        var payload = TextOf(result);
        Assert.False(result.IsError == true);
        Assert.Contains("explicit", payload, StringComparison.Ordinal);
        Assert.Contains("knownpred", payload, StringComparison.Ordinal);
        Assert.Contains("SELECT plan", payload, StringComparison.Ordinal);

        var invalid = await handlers.ArtifactAsync(null!, id, "summary", variant: "baseline");
        Assert.True(invalid.IsError == true);
    }

    [Fact]
    public async Task Artifact_handler_reports_error_for_foreign_scope()
    {
        WriteArtifactTargetsFile();
        var owner = ArtifactScope(ArtifactScopeProfile);
        var foreign = ArtifactScope(ArtifactForeignProfile);
        var id = WriteMappingArtifact("handler-foreign-artifact", ArtifactOwnerJson(owner));
        var handlers = new McpToolHandlers(foreign, new SqlHarnessModule());

        var result = await handlers.ArtifactAsync(null!, id, "summary");

        Assert.True(result.IsError == true);
        var foreignPayload = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.DoesNotContain("Index Seek", foreignPayload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Artifact_handler_reports_error_for_legacy_artifact_while_cli_reads_it()
    {
        WriteArtifactTargetsFile();
        var scope = ArtifactScope(ArtifactScopeProfile);
        var id = WriteMappingArtifact("handler-legacy-artifact", ownerJson: null);
        var handlers = new McpToolHandlers(scope, new SqlHarnessModule());

        var result = await handlers.ArtifactAsync(null!, id, "metrics");

        Assert.True(result.IsError == true);
        var legacyPayload = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.DoesNotContain("Index Seek", legacyPayload, StringComparison.Ordinal);
        Assert.NotNull(ArtifactReader.ReadSection(SqlHarnessPaths.CompareDir, id, "metrics"));
    }

    [Fact]
    public async Task Artifact_plan_section_carries_overlap()
    {
        WriteArtifactTargetsFile();
        var scope = ArtifactScope(ArtifactScopeProfile);
        const string id = "served-overlap-plan";
        var directory = Path.Combine(SqlHarnessPaths.CompareDir, id);
        Directory.CreateDirectory(Path.Combine(directory, "plans"));
        File.WriteAllText(
            Path.Combine(directory, "manifest.json"),
            "{\"manifestVersion\":1,\"artifactKind\":\"compare\",\"reportFile\":\"report.json\",\"sections\":[\"plan\"],\"owner\":"
            + ArtifactOwnerJson(scope) + "}");
        const string planName = "baseline-001-000-000.plan.json";
        File.WriteAllText(
            Path.Combine(directory, "plans", planName),
            "{\"statements\":[{\"root\":{\"physicalOp\":\"Scan\"},\"missingIndexes\":[{\"schema\":\"dbo\",\"table\":\"Orders\",\"equalityColumns\":[\"CustomerId\"],\"inequalityColumns\":[],\"includeColumns\":[\"Total\"],\"impact\":87.5}]}]}");
        File.WriteAllText(
            Path.Combine(directory, "runs.jsonl"),
            "{\"variant\":\"baseline\",\"repetition\":1,\"planJsonFiles\":[\"" + planName + "\"]}");
        File.WriteAllText(
            Path.Combine(directory, "index-inventory.json"),
            JsonSerializer.Serialize(
                new IndexInventory(
                    "AdventureWorks",
                    DateTimeOffset.UnixEpoch,
                    [new InventoryTable("dbo", "Orders", true, [new InventoryIndex(2, "IX_C", "NONCLUSTERED", ["CustomerId"], ["Status"], false, false, false, false, false)], false)],
                    []),
                ArtifactDirectoryPublisher.JsonOptions));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var serverOptions = new ModelContextProtocol.Server.McpServerOptions
        {
            ServerInfo = new Implementation { Name = McpHost.ServerName, Version = "overlap-test" },
            ProtocolVersion = McpHost.FallbackProtocolVersion,
        };
        McpToolCatalog.Wire(serverOptions, scope, scope.CreateModule());
        await using var server = McpServer.Create(
            new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), "overlap-server", NullLoggerFactory.Instance),
            serverOptions,
            NullLoggerFactory.Instance,
            serviceProvider: null);
        var serverTask = server.RunAsync(cts.Token);
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance),
                new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "sqlharness-mcp-tests", Version = "1.0.0" },
                    ProtocolVersion = McpHost.FallbackProtocolVersion,
                },
                NullLoggerFactory.Instance,
                cts.Token);
            var result = await client.CallToolAsync(
                "sqlharness_artifact",
                new Dictionary<string, object?>
                {
                    ["id"] = id,
                    ["section"] = "plan",
                    ["variant"] = "baseline",
                },
                cancellationToken: cts.Token);
            var text = TextOf(result);
            Assert.False(result.IsError == true, text);
            using var document = JsonDocument.Parse(text);
            var overlap = document.RootElement.GetProperty("result").GetProperty("missingIndexes")[0].GetProperty("overlap");
            Assert.Equal("include-gap", overlap.GetProperty("verdict").GetString());
            Assert.Equal("IX_C", overlap.GetProperty("index").GetProperty("name").GetString());
            Assert.Equal("Total", Assert.Single(overlap.GetProperty("missingIncludeColumns").EnumerateArray()).GetString());
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await serverTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}