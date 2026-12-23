using System.Text;
using System.Text.Json;

using ModelContextProtocol.Protocol;

using SqlHarness.Core;
using SqlHarness.Core.Targets;
using SqlHarness.Mcp.Tools;
using SqlHarness.Tests;

namespace SqlHarness.Mcp.Tests;

/// <summary>The allowlist is frozen at startup, while targets.json and config.json are read for every call.</summary>
[Collection("McpScopeHome")]
public sealed class McpLivePolicyTests : IDisposable
{
    private const string PasswordVariable = "SQLHARNESS_LIVE_POLICY_TEST_PW";
    private const string Password = "live-policy-secret-7";
    private const string App = """{"server":"app.invalid","database":"appdb","auth":"integrated"}""";
    private const string Other = """{"server":"other.invalid","database":"otherdb","auth":"integrated"}""";

    private readonly string? _savedHome = Environment.GetEnvironmentVariable("SQLHARNESS_HOME");
    private readonly string _home = Path.Combine(Path.GetTempPath(), "sqlharness-live-policy-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingModule _module = new();

    public McpLivePolicyTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _home);
        Environment.SetEnvironmentVariable(PasswordVariable, Password);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _savedHome);
        Environment.SetEnvironmentVariable(PasswordVariable, null);
        Directory.Delete(_home, recursive: true);
    }

    [Theory]
    [InlineData(null, "At least one --targets")]
    [InlineData("**", "environment")]
    [InlineData("uat/missing", "Target pattern 'uat/missing' matches no configured target.")]
    public void Startup_refuses_an_allowlist_that_cannot_be_used(string? pattern, string expected)
    {
        WriteTargets($$"""{"uat/app":{{App}}}""");

        var error = Assert.Throws<McpStartupException>(() => Create(pattern is null ? [] : [pattern]));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_target_outside_the_allowlist_is_answered_like_a_missing_one_with_same_environment_suggestions()
    {
        WriteTargets($$"""{"uat/reports":{{App}},"prod/reports":{{Other}},"prod/logs":{{Other}},"prod/report-archive":{{Other}}}""");
        var process = Create(["uat/**", "prod/logs"]);

        var hidden = await RefusedAsync(process, "prod/reports", "unknown_target");
        var missing = await RefusedAsync(process, "prod/nothing", "unknown_target");
        var typo = await RefusedAsync(process, "uat/report", "unknown_target");

        Assert.Equal(missing.Replace("prod/nothing", "X", StringComparison.Ordinal), hidden.Replace("prod/reports", "X", StringComparison.Ordinal));
        Assert.DoesNotContain("report-archive", hidden, StringComparison.Ordinal);
        Assert.Contains("uat/reports", typo, StringComparison.Ordinal);
        Assert.DoesNotContain("prod/", typo, StringComparison.Ordinal);
        Assert.Empty(_module.Operations);
    }

    [Fact]
    public async Task A_target_added_later_is_usable_only_when_the_frozen_allowlist_covers_it()
    {
        WriteTargets($$"""{"uat/app":{{App}},"prod/app":{{Other}}}""");
        var process = Create(["uat/**"]);
        await RefusedAsync(process, "uat/new", "unknown_target");

        WriteTargets($$"""{"uat/app":{{App}},"uat/new":{{Other}},"prod/app":{{Other}}}""");

        Assert.False((await QueryAsync(process, "uat/new")).IsError == true);
        await RefusedAsync(process, "prod/app", "unknown_target");
        Assert.Equal(["uat/**"], process.TargetPatterns);
    }

    [Fact]
    public async Task Policy_edits_apply_to_the_next_call()
    {
        WriteTargets("""{"uat/app":{"server":"app.invalid","database":"appdb","auth":"integrated","policy":{"maxQueryTimeoutSeconds":60}}}""");
        var process = Create(["uat/app"]);
        // The real Core module enforces target limits; a dry run stays offline.
        var handlers = new McpToolHandlers(process);
        Assert.False((await handlers.QueryAsync(null!, "uat/app", "SELECT 1", timeout: 45, dryRun: true)).IsError == true);

        WriteTargets("""{"uat/app":{"server":"app.invalid","database":"appdb","auth":"integrated","policy":{"maxQueryTimeoutSeconds":20}}}""");

        var result = await handlers.QueryAsync(null!, "uat/app", "SELECT 1", timeout: 45, dryRun: true);
        Assert.True(result.IsError == true);
        Assert.Contains("20", Error(result).GetProperty("message").GetString(), StringComparison.Ordinal);
        AssertEcho(result, "uat/app", "uat", "open", "appdb");
    }

    [Fact]
    public async Task An_invalid_targets_file_refuses_every_call_until_it_is_repaired()
    {
        WriteTargets($$"""{"uat/app":{{App}}}""");
        var process = Create(["uat/app"]);
        Assert.False((await QueryAsync(process, "uat/app")).IsError == true);

        File.WriteAllText(Path.Combine(_home, "targets.json"), "{ not json");
        await RefusedAsync(process, "uat/app", "targets_invalid");
        Assert.Equal("targets_invalid", Error(await Handlers(process).CapabilitiesAsync(null!)).GetProperty("code").GetString());

        File.Delete(Path.Combine(_home, "targets.json"));
        Assert.True((await QueryAsync(process, "uat/app")).IsError == true);

        WriteTargets($$"""{"uat/app":{{App}}}""");
        Assert.False((await QueryAsync(process, "uat/app")).IsError == true);
        Assert.Equal(2, _module.Operations.Count);
    }

    [Fact]
    public async Task An_invalid_config_file_refuses_every_call_until_it_is_repaired()
    {
        WriteTargets($$"""{"uat/app":{{App}}}""");
        var process = Create(["uat/app"]);
        var config = Path.Combine(_home, "config.json");

        File.WriteAllText(config, "{ not json");
        await RefusedAsync(process, "uat/app", "config_invalid");

        File.WriteAllText(config, """{"execution":{"defaultTimeoutSeconds":11}}""");
        Assert.False((await QueryAsync(process, "uat/app")).IsError == true);
        Assert.Equal(11, Assert.IsType<SqlHarnessQueryOperation>(Assert.Single(_module.Operations)).TimeoutSeconds);
    }

    [Theory]
    [InlineData("""{"server":"moved.invalid","database":"appdb","auth":"integrated"}""")]
    [InlineData("""{"server":"app.invalid","database":"moveddb","auth":"integrated"}""")]
    [InlineData("""{"server":"app.invalid","database":"appdb","auth":"ad-default"}""")]
    public async Task A_used_address_that_now_points_elsewhere_stops_until_reconnect(string changed)
    {
        WriteTargets($$"""{"uat/app":{{App}},"uat/other":{{Other}}}""");
        var process = Create(["uat/**"]);
        Assert.False((await QueryAsync(process, "uat/app")).IsError == true);

        WriteTargets($$"""{"uat/app":{{changed}},"uat/other":{{Other}}}""");
        var refused = await QueryAsync(process, "uat/app");

        Assert.Equal("target_changed", Error(refused).GetProperty("code").GetString());
        Assert.Equal("uat/app", Envelope(refused).GetProperty("target").GetProperty("address").GetString());
        Assert.Single(_module.Operations);
        Assert.False((await QueryAsync(process, "uat/other")).IsError == true);
        Assert.False((await QueryAsync(Create(["uat/**"]), "uat/app")).IsError == true);

        WriteTargets($$"""{"uat/app":{{App}},"uat/other":{{Other}}}""");
        Assert.False((await QueryAsync(process, "uat/app")).IsError == true);
    }

    [Theory]
    [InlineData("""{"sqlUser":"other","passwordEnvVar":"W"}""", true)]
    [InlineData("""{"sameAsReader":true}""", true)]
    [InlineData("""{"sqlUser":"writer","passwordEnvVar":"W"}""", false)]
    public async Task A_changed_mutation_writer_stops_a_used_address_while_a_mode_change_applies_live(string writer, bool refused)
    {
        static string Target(string mode, string writer) => $$"""
            {"uat/app":{"server":"app.invalid","database":"appdb","auth":"integrated","mutations":{"mode":"{{mode}}","writer":{{writer}} } } }
            """;
        WriteTargets(Target("operator", """{"sqlUser":"writer","passwordEnvVar":"W"}"""));
        var process = Create(["uat/app"]);
        Assert.False((await QueryAsync(process, "uat/app")).IsError == true);

        WriteTargets(Target("yolo", writer));
        var result = await QueryAsync(process, "uat/app");

        Assert.Equal(refused, result.IsError == true);
        if (refused)
            Assert.Equal("target_changed", Error(result).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_timeout_above_the_target_operation_limit_is_refused_before_core()
    {
        WriteTargets("""{"uat/app":{"server":"app.invalid","database":"appdb","auth":"integrated","policy":{"maxOperationSeconds":20}}}""");
        var handlers = Handlers(Create(["uat/app"]));
        var source = new McpSqlSourceArgument { Sql = "SELECT 1" };

        foreach (var result in new[]
        {
            await handlers.QueryAsync(null!, "uat/app", "SELECT 1", timeout: 21),
            await handlers.MeasureAsync(null!, "uat/app", source, timeout: 21),
            await handlers.CompareAsync(null!, "uat/app", source, source, "s", "whole", timeout: 21),
            await handlers.CompareWithoutContextAsync(null!, "uat/app", source, source, timeout: 21),
        })
            Assert.Contains("between 1 and 20 seconds", Error(result).GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Empty(_module.Operations);

        await handlers.QueryAsync(null!, "uat/app", "SELECT 1");
        Assert.Equal(20, Assert.IsType<SqlHarnessQueryOperation>(Assert.Single(_module.Operations)).TimeoutSeconds);
    }

    [Fact]
    public void Capabilities_reserve_budget_for_input_roots_only_when_there_are_any()
    {
        WriteTargets("{" + string.Join(",", Enumerable.Range(0, 60).Select(index => $"\"uat/app{index:00}\":{App}")) + "}");
        static int Listed(params string[] roots) => McpOperationMapper.BuildCapabilities(McpProcessContext.Create(
            new McpServerOptions { Targets = ["uat/**"], InputRoots = roots, MaxResultBytes = 8192 }, () => ProfileStore.Load())).Targets.Count;

        Assert.True(Listed() > Listed(_home));
    }

    [Fact]
    public async Task An_address_that_was_never_used_may_change()
    {
        WriteTargets($$"""{"uat/app":{{App}}}""");
        var process = Create(["uat/app"]);

        WriteTargets($$"""{"uat/app":{{Other}}}""");

        var result = await QueryAsync(process, "uat/app");
        Assert.False(result.IsError == true);
        AssertEcho(result, "uat/app", "uat", "open", "otherdb");
    }

    [Fact]
    public async Task A_guarded_target_denies_benchmarks_and_writes()
    {
        WriteTargets("""{"prod/app":{"server":"app.invalid","database":"appdb","auth":"integrated","protection":"guarded"}}""");
        var process = Create(["prod/app"]);
        var handlers = new McpToolHandlers(process);

        var measure = await handlers.MeasureAsync(null!, "prod/app", new McpSqlSourceArgument { Sql = "SELECT 1" });

        Assert.Equal("target_policy_denied", Error(measure).GetProperty("code").GetString());
        var mutation = await handlers.MutationAsync(null!, "prod/app", "UPDATE dbo.T SET x = 1", expectDatabase: "appdb", dryRun: true);
        Assert.Equal("target_policy_denied", Error(mutation).GetProperty("code").GetString());
        AssertEcho(measure, "prod/app", "prod", "guarded", "appdb");
        var target = Assert.Single(Envelope(await handlers.CapabilitiesAsync(null!)).GetProperty("result").GetProperty("targets").EnumerateArray());
        var can = target.GetProperty("can").EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.Contains("query", can);
        Assert.DoesNotContain("measure", can);
        Assert.DoesNotContain("compare", can);
        Assert.DoesNotContain("mutation", can);
        Assert.Equal("never", target.GetProperty("mutationMode").GetString());
    }

    [Fact]
    public async Task The_target_echo_survives_the_minimum_budget_for_success_errors_and_cancellation()
    {
        WriteTargets($$"""{"uat/app":{{App}}}""");
        var process = Create(["uat/app"]);

        _module.Outcome = new SqlHarnessOutcome(SqlHarnessExitCode.SqlExecution, null, new string('x', 50_000));
        var failed = await QueryAsync(process, "uat/app", maxResultBytes: McpLimits.MinCallToolResultBudgetBytes);
        _module.Outcome = new SqlHarnessOutcome(SqlHarnessExitCode.Success, new { text = new string('y', 50_000) }, null);
        var succeeded = await QueryAsync(process, "uat/app", maxResultBytes: McpLimits.MinCallToolResultBudgetBytes);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var stopped = await QueryAsync(process, "uat/app", maxResultBytes: McpLimits.MinCallToolResultBudgetBytes, ct: cancelled.Token);

        foreach (var result in new[] { failed, succeeded, stopped })
        {
            Assert.InRange(Encoding.UTF8.GetByteCount(Text(result)), 1, McpLimits.MinCallToolResultBudgetBytes);
            AssertEcho(result, "uat/app", "uat", "open", "appdb");
        }
        Assert.Equal("cancelled", Error(stopped).GetProperty("code").GetString());
    }

    [Fact]
    public void Known_secrets_keep_a_replaced_password_variable_and_ignore_hidden_targets()
    {
        WriteTargets($$"""{"uat/app":{"server":"app.invalid","database":"appdb","auth":"sql","sqlUser":"reader","passwordEnvVar":"{{PasswordVariable}}"},"prod/app":{{Other}}}""");
        var process = Create(["uat/**"]);
        Assert.Equal([Password], process.KnownSecrets);
        Assert.Empty(Create(["prod/**"]).KnownSecrets);

        WriteTargets($$"""{"uat/app":{{App}},"prod/app":{{Other}}}""");
        process.LoadPolicy();

        Assert.Equal([Password], process.KnownSecrets);
    }

    [Fact]
    public async Task Capabilities_page_all_targets_and_filter_by_target_or_platform()
    {
        var entries = Enumerable.Range(0, 400).Select(index => $$"""
            "uat/app{{index:000}}/{tenant}":{"server":"app.invalid","database":"db_{tenant}","auth":"integrated","vars":{"tenant":"^t[0-9]$"} }
            """).Append("""
            "uat/pg":{"platform":"postgres","server":"pg.invalid","database":"pgdb","auth":"sql","sqlUser":"reader","passwordEnvVar":"SQLHARNESS_LIVE_POLICY_TEST_PW","trustServerCertificate":true}
            """);
        WriteTargets("{" + string.Join(",", entries) + "}");
        var handlers = Handlers(Create(["uat/**"]));

        var seen = new List<string>();
        int? cursor = 0;
        var pages = 0;
        while (cursor is { } offset)
        {
            var page = Envelope(await handlers.CapabilitiesAsync(null!, targetCursor: offset)).GetProperty("result");
            seen.AddRange(page.GetProperty("targets").EnumerateArray().Select(target =>
                (target.TryGetProperty("template", out var template) ? template : target.GetProperty("address")).GetString()!));
            Assert.Equal(401, page.GetProperty("targetCount").GetInt32());
            cursor = page.GetProperty("targetsNextCursor") is { ValueKind: JsonValueKind.Number } next ? next.GetInt32() : null;
            pages++;
        }
        Assert.True(pages > 1);
        Assert.Equal(401, seen.Distinct(StringComparer.Ordinal).Count());

        var postgres = Envelope(await handlers.CapabilitiesAsync(null!, platform: "postgres")).GetProperty("result");
        Assert.Equal("uat/pg", Assert.Single(postgres.GetProperty("targets").EnumerateArray()).GetProperty("address").GetString());
        Assert.True(postgres.TryGetProperty("engineGuidance", out _));

        var one = await handlers.CapabilitiesAsync(null!, target: "uat/app007/t1");
        var described = Assert.Single(Envelope(one).GetProperty("result").GetProperty("targets").EnumerateArray());
        Assert.Equal("uat/app007/t1", described.GetProperty("address").GetString());
        Assert.False(described.TryGetProperty("vars", out _));
        Assert.DoesNotContain("app.invalid", Text(one), StringComparison.Ordinal);
        Assert.True((await handlers.CapabilitiesAsync(null!, target: "uat/pg", platform: "postgres")).IsError == true);
        Assert.True((await handlers.CapabilitiesAsync(null!, targetCursor: 402)).IsError == true);
    }

    [Fact]
    public void Server_instructions_name_environments_with_protection_and_stay_bounded()
    {
        var entries = Enumerable.Range(0, 40).SelectMany(environment => Enumerable.Range(0, 10).Select(index =>
            $$"""
            "env{{environment:00}}/application-{{index}}":{"server":"app.invalid","database":"appdb","auth":"integrated","protection":"{{Protection(environment)}}" }
            """));
        WriteTargets("{" + string.Join(",", entries) + "}");

        var text = McpServerInstructions.Build(Create(Enumerable.Range(0, 40).Select(environment => $"env{environment:00}/**").ToArray()));

        Assert.InRange(text.Length, 1, McpServerInstructions.MaximumCharacters + 50);
        Assert.Contains("sqlharness_capabilities before the first use", text, StringComparison.Ordinal);
        Assert.Contains("env00 (guarded): env00/application-0,", text, StringComparison.Ordinal);
        Assert.Contains("env01 (open)", text, StringComparison.Ordinal);
        Assert.Contains("and 4 more", text, StringComparison.Ordinal);
        Assert.EndsWith("More targets: sqlharness_capabilities.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("app.invalid", text, StringComparison.Ordinal);
    }

    private static string Protection(int environment) => environment == 0 ? "guarded" : "open";

    private void WriteTargets(string flat) => File.WriteAllText(Path.Combine(_home, "targets.json"), TestTargets.Document(flat));

    private static McpProcessContext Create(IReadOnlyList<string> targets) => McpProcessContext.Create(
        new McpServerOptions { Targets = targets }, () => ProfileStore.Load(), loadConfig: () => SqlHarnessConfigLoader.Load());

    private McpToolHandlers Handlers(McpProcessContext process) => new(process, moduleFactory: _ => _module);

    private Task<CallToolResult> QueryAsync(
        McpProcessContext process, string target, int? timeout = null, int? maxResultBytes = null, CancellationToken ct = default) =>
        Handlers(process).QueryAsync(null!, target, "SELECT 1", timeout: timeout, maxResultBytes: maxResultBytes, ct: ct);

    private async Task<string> RefusedAsync(McpProcessContext process, string target, string code)
    {
        var before = _module.Operations.Count;
        var result = await QueryAsync(process, target);
        Assert.True(result.IsError == true, Text(result));
        Assert.Equal(code, Error(result).GetProperty("code").GetString());
        Assert.False(Envelope(result).TryGetProperty("target", out _));
        Assert.Equal(before, _module.Operations.Count);
        return Error(result).GetProperty("message").GetString()!;
    }

    private static void AssertEcho(CallToolResult result, string address, string environment, string protection, string database)
    {
        var echo = Envelope(result).GetProperty("target");
        Assert.Equal(address, echo.GetProperty("address").GetString());
        Assert.Equal(environment, echo.GetProperty("environment").GetString());
        Assert.Equal(protection, echo.GetProperty("protection").GetString());
        Assert.Equal(database, echo.GetProperty("database").GetString());
    }

    private static string Text(CallToolResult result) => Assert.Single(result.Content.OfType<TextContentBlock>()).Text;

    private static JsonElement Envelope(CallToolResult result) => JsonDocument.Parse(Text(result)).RootElement;

    private static JsonElement Error(CallToolResult result) => Envelope(result).GetProperty("error");

    private sealed class RecordingModule : ISqlHarnessModule
    {
        public List<SqlHarnessOperation> Operations { get; } = [];
        public SqlHarnessOutcome Outcome { get; set; } = new(SqlHarnessExitCode.Success, null, null);

        public Task<SqlHarnessOutcome> ExecuteAsync(SqlHarnessOperation operation, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Operations.Add(operation);
            return Task.FromResult(Outcome);
        }
    }
}