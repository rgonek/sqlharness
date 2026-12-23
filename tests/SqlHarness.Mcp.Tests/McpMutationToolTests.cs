using System.IO.Pipelines;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using SqlHarness.Core;
using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;
using SqlHarness.Mcp.Tools;

namespace SqlHarness.Mcp.Tests;

[Collection("McpScopeHome")]
public sealed class McpMutationToolTests
{
    private const string Profile = "test/mutation-test";
    private const string Sql = "INSERT INTO dbo.Items (Name) VALUES (@name);";

    private static IReadOnlyDictionary<string, TargetProfile> Profiles() => new Dictionary<string, TargetProfile>
    {
        [Profile] = new("localhost", "testdb", new Dictionary<string, string>(), "integrated"),
    };

    [Fact]
    public async Task Mutation_form_shows_target_and_sql_without_decision_instructions()
    {
        var broker = new FormBroker();
        string? message = null;
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker, form: true, decision: "approve", version: "2025-11-25",
            onElicit: prompt => message = prompt?.Message);

        await host.CallMutationAsync(Args());

        Assert.NotNull(message);
        Assert.StartsWith("[test] Data change approval\n\nDatabase: testdb\nServer: localhost\nTarget: test/mutation-test\n", message);
        Assert.Contains("Parameters:\n", message, StringComparison.Ordinal);
        Assert.EndsWith("SQL:\n" + Sql, message);
        Assert.DoesNotContain("Choose Approve or Deny", message, StringComparison.Ordinal);
        Assert.DoesNotContain("SQLHarness dashboard", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Catalog_exposes_nine_tools_with_mutation_within_tools_list_budget()
    {
        var scope = FixedScope();
        var tools = McpTest.Tools(scope, new SqlHarnessModule())
            .Select(tool => tool.ProtocolTool)
            .ToArray();
        var json = JsonSerializer.Serialize(tools);

        Assert.Equal(9, tools.Length);
        var mutation = Assert.Single(tools, tool => tool.Name == "sqlharness_mutation");
        Assert.Contains("form-capable MCP clients", mutation.Description, StringComparison.Ordinal);
        Assert.Contains("assigned channel", mutation.Description, StringComparison.Ordinal);
        Assert.InRange(Encoding.UTF8.GetByteCount(json), 1, McpLimits.ToolsListRegressionTestBudgetBytes);
    }

    [Fact]
    public async Task Mutation_returns_success_with_bounded_query_result_sets()
    {
        var broker = new FakeBroker(_ => Task.FromResult(new MutationBrokerResult(MutationStatus.Success, null, QueryResult())));
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker);
        var result = await host.CallMutationAsync(Args());
        var envelope = Envelope(result);

        Assert.False(result.IsError == true);
        Assert.Equal("success", envelope.RootElement.GetProperty("status").GetString());
        Assert.False(envelope.RootElement.TryGetProperty("command", out _));
        Assert.False(envelope.RootElement.TryGetProperty("exitCode", out _));
        var sets = envelope.RootElement.GetProperty("result").GetProperty("result").GetProperty("resultSets");
        Assert.Equal(JsonValueKind.Array, sets.ValueKind);
        Assert.Equal("saved", sets[0].GetProperty("rows")[0][0].GetString());
        Assert.Equal("mcp:stable-test", Assert.Single(broker.Requests).SessionKey);
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task Form_capable_client_uses_mcp_broker_and_dismissal_cancels_reservation(string version)
    {
        var broker = new FormBroker();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var host = await HostedServer.CreateAsync(
            FixedScope(), broker, form: true, version: version, clock: clock,
            onElicit: _ => clock.Advance(McpToolHandlers.FastCancelFallbackThreshold));
        var result = await host.CallMutationAsync(Args());
        Assert.True(broker.Cancels == 1, string.Join(";", result.Content.OfType<TextContentBlock>().Select(x => x.Text)));
        Assert.Equal(1, broker.Begins);
        Assert.Equal(1, broker.Cancels);
        Assert.Equal(0, broker.Handoffs);
        Assert.Equal(0, broker.Submits);
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task Fast_cancelled_form_waits_for_dashboard_decision(string version)
    {
        var broker = new FormBroker();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var host = await HostedServer.CreateAsync(
            FixedScope(), broker, form: true, version: version, clock: clock,
            onElicit: _ => clock.Advance(TimeSpan.FromMilliseconds(150)));
        var result = await host.CallMutationAsync(Args());
        Assert.Equal("success", Envelope(result).RootElement.GetProperty("status").GetString());
        Assert.Equal(1, broker.Handoffs);
        Assert.Equal(0, broker.Decisions);
        Assert.Equal(0, broker.Cancels);
        Assert.Equal(0, broker.Submits);
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task Declined_form_waits_for_dashboard_decision(string version)
    {
        var broker = new FormBroker();
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker, form: true, decision: "decline", version: version);
        var result = await host.CallMutationAsync(Args());
        Assert.Equal("success", Envelope(result).RootElement.GetProperty("status").GetString());
        Assert.Equal(1, broker.Handoffs);
        Assert.Equal(0, broker.Decisions);
        Assert.Equal(0, broker.Cancels);
        Assert.Equal(0, broker.Submits);
    }

    [Theory]
    [InlineData("2025-06-18", "approve", "success")]
    [InlineData("2025-11-25", "deny", "denied_by_operator")]
    [InlineData("2026-07-28", "approve", "success")]
    public async Task Form_decision_is_sent_once_and_returns_terminal_envelope(string version, string decision, string status)
    {
        var broker = new FormBroker();
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker, form: true, decision: decision, version: version);
        var result = await host.CallMutationAsync(Args());
        Assert.Equal(status, Envelope(result).RootElement.GetProperty("status").GetString());
        Assert.Equal(1, broker.Begins);
        Assert.Equal(1, broker.Decisions);
        Assert.Equal(0, broker.Submits);
    }

    [Fact]
    public async Task Invalid_broker_review_cancels_reserved_mutation()
    {
        var broker = new FormBroker { InvalidReview = true };
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker, form: true);
        var result = await host.CallMutationAsync(Args());
        Assert.True(result.IsError == true);
        Assert.Equal(1, broker.Begins);
        Assert.Equal(1, broker.Cancels);
        Assert.Equal(0, broker.Submits);
    }

    [Fact]
    public async Task Interrupted_automatic_begin_reports_unknown_outcome_after_deadline()
    {
        var broker = new FormBroker { InterruptBegin = true };
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker, form: true);
        var args = Args();
        args["maxOperationSeconds"] = 1;
        var result = await host.CallMutationAsync(args);
        Assert.Equal("outcome_unknown", Envelope(result).RootElement.GetProperty("status").GetString());
        Assert.Equal(1, broker.Begins);
        Assert.Equal(0, broker.Submits);
    }

    [Fact]
    public async Task Interrupted_decision_reports_unknown_outcome_without_resubmission()
    {
        var broker = new FormBroker { InterruptDecision = true };
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker, form: true, decision: "approve", version: "2026-07-28");
        var result = await host.CallMutationAsync(Args());
        Assert.Equal("outcome_unknown", Envelope(result).RootElement.GetProperty("status").GetString());
        Assert.Equal(1, broker.Begins);
        Assert.Equal(1, broker.Decisions);
        Assert.Equal(0, broker.Submits);
    }

    [Fact]
    public async Task Approval_timeout_is_error_and_keeps_the_mutation_status()
    {
        var broker = new FakeBroker(_ => Task.FromResult(new MutationBrokerResult(MutationStatus.Timeout, "Approval expired.", null)));
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker);
        var result = await host.CallMutationAsync(Args());
        var envelope = Envelope(result);

        Assert.True(result.IsError == true);
        Assert.Equal("approval_timeout", envelope.RootElement.GetProperty("status").GetString());
        Assert.Equal("approval_timeout", envelope.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("confirmDatabase")]
    public async Task Caller_approval_arguments_are_rejected_before_module_or_broker(string forbidden)
    {
        var broker = new FakeBroker(_ => throw new Xunit.Sdk.XunitException("The broker must not be called."));
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker);
        var args = Args();
        args[forbidden] = true;

        var result = await host.CallMutationAsync(args);

        Assert.True(result.IsError == true);
        Assert.Empty(broker.Requests);
    }

    [Theory]
    [InlineData("maxResultBytes", 1000)]
    [InlineData("maxOperationSeconds", 0)]
    [InlineData("timeout", 0)]
    [InlineData("maxRows", 501)]
    public async Task Invalid_limits_are_rejected_before_broker_submission(string name, int value)
    {
        var broker = new FakeBroker(_ => throw new Xunit.Sdk.XunitException("The broker must not be called."));
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker);
        var args = Args();
        args[name] = value;

        var result = await host.CallMutationAsync(args);

        Assert.True(result.IsError == true);
        Assert.Empty(broker.Requests);
    }

    [Fact]
    public async Task Expected_database_mismatch_is_reported_without_broker_submission()
    {
        var broker = new FakeBroker(_ => throw new Xunit.Sdk.XunitException("The broker must not be called."));
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker);
        var args = Args();
        args["expectDatabase"] = "another-database";

        var result = await host.CallMutationAsync(args);

        Assert.True(result.IsError == true);
        Assert.Equal("database_mismatch", Envelope(result).RootElement.GetProperty("status").GetString());
        Assert.Empty(broker.Requests);
    }

    [Fact]
    public async Task Dry_run_returns_validation_result_without_broker_submission()
    {
        var broker = new FakeBroker(_ => throw new Xunit.Sdk.XunitException("The broker must not be called."));
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker);
        var args = Args();
        args["dryRun"] = true;

        var result = await host.CallMutationAsync(args);

        Assert.False(result.IsError == true);
        Assert.Equal("success", Envelope(result).RootElement.GetProperty("status").GetString());
        Assert.Empty(broker.Requests);
    }

    [Fact]
    public async Task Progress_reports_awaiting_approval_while_broker_is_waiting()
    {
        var waiting = new TaskCompletionSource<MutationBrokerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var broker = new FakeBroker(_ => waiting.Task);
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker);
        var report = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = host.Client.RegisterNotificationHandler(
            NotificationMethods.ProgressNotification,
            (notification, _) =>
            {
                var message = notification.Params?["message"]?.GetValue<string>();
                if (message == "sqlharness_mutation awaiting_approval")
                    report.TrySetResult(message);
                return ValueTask.CompletedTask;
            });
        var progress = new Progress<ProgressNotificationValue>(_ => { });
        var call = host.MutationTool.CallAsync(Args(), progress, null, host.Token);

        try
        {
            var message = await report.Task.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal("sqlharness_mutation awaiting_approval", message);
        }
        finally
        {
            waiting.TrySetResult(new MutationBrokerResult(MutationStatus.Success, null, QueryResult()));
            await call;
        }
    }

    [Fact]
    public async Task Request_scope_requires_and_validates_target_before_broker_submission()
    {
        var process = McpProcessContext.Create(
            new McpServerOptions { Targets = [Profile] },
            Profiles);
        var broker = new FakeBroker(_ => throw new Xunit.Sdk.XunitException("The broker must not be called."));
        await using var host = await HostedServer.CreateAsync(process, broker);
        var args = Args();
        args["target"] = "test/outside-allowlist";

        var result = await host.CallMutationAsync(args);

        Assert.True(result.IsError == true);
        Assert.Empty(broker.Requests);
    }

    [Fact]
    public async Task Request_scope_mutation_uses_the_validated_target()
    {
        var process = McpProcessContext.Create(
            new McpServerOptions { Targets = [Profile] },
            Profiles);
        var broker = new FakeBroker(_ => Task.FromResult(new MutationBrokerResult(MutationStatus.Success, null, QueryResult())));
        await using var host = await HostedServer.CreateAsync(process, broker);
        var args = Args();
        args["target"] = Profile;

        var result = await host.CallMutationAsync(args);

        Assert.False(result.IsError == true);
        Assert.Equal("success", Envelope(result).RootElement.GetProperty("status").GetString());
        Assert.Equal(Profile, Assert.Single(broker.Requests).Profile);
    }

    [Fact]
    public async Task Table_and_list_parameters_are_refused_before_broker_submission()
    {
        var broker = new FakeBroker(_ => throw new Xunit.Sdk.XunitException("The broker must not be called."));
        await using var host = await HostedServer.CreateAsync(FixedScope(), broker);
        var args = Args();
        args["parameters"] = new[] { new { name = "Ids", kind = "tvp", type = "dbo.IdList", rows = new[] { new[] { "1" } } } };

        var result = await host.CallMutationAsync(args);

        Assert.True(result.IsError == true);
        Assert.Contains("kind", Envelope(result).RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Empty(broker.Requests);
    }

    private static Dictionary<string, object?> Args() => new()
    {
        ["target"] = Profile,
        ["sql"] = Sql,
        ["parameters"] = new[] { new { name = "name", type = "nvarchar", value = "saved" } },
    };

    private static McpScope FixedScope() => McpTest.Scope(
        new McpServerOptions { Targets = [Profile] }, Profiles());

    private static SqlHarnessQueryReport QueryResult() => new(
        new SqlHarnessTargetIdentityReport("req-srv", "req-db", "localhost", "testdb", Profile),
        "dml",
        [new SqlHarnessResultSetReport(
            [new SqlHarnessColumnReport(0, "Name", "nvarchar", false)],
            [["saved"]],
            1,
            0)],
        [],
        1,
        4,
        "hash",
        new OutputFootprint(5, 1));

    private static JsonDocument Envelope(CallToolResult result) =>
        JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);

    private sealed class FakeBroker(Func<MutationRequest, Task<MutationBrokerResult>> execute) : IMutationBrokerClient
    {
        public List<MutationRequest> Requests { get; } = [];

        public Task<MutationBrokerResult> SubmitAsync(MutationRequest request, IProgress<string>? progress, CancellationToken ct)
        {
            Requests.Add(request);
            return execute(request);
        }
    }

    private sealed class FormBroker : IMutationBrokerClient, IMcpMutationBrokerClient
    {
        public int Begins, Cancels, Submits, Decisions, Handoffs;
        public bool InterruptDecision { get; init; }
        public bool InterruptBegin { get; init; }
        public bool InvalidReview { get; init; }
        public Task<MutationBrokerResult> SubmitAsync(MutationRequest request, IProgress<string>? progress, CancellationToken ct)
        {
            Submits++;
            return Task.FromResult(new MutationBrokerResult(MutationStatus.Success, null, QueryResult()));
        }
        public async Task<McpMutationBeginResult> BeginAsync(MutationRequest request, DateTimeOffset deadline, CancellationToken ct)
        {
            Begins++;
            if (InterruptBegin)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) { return new McpMutationBeginResult(null, new MutationBrokerResult(MutationStatus.OutcomeUnknown, null, null)); }
            }
            return new McpMutationBeginResult(new McpMutationReview("opaque", InvalidReview ? null! : request, "test", false, DateTimeOffset.UtcNow.AddMinutes(1)), null);
        }
        public Task<MutationBrokerResult> DecideAsync(string handle, bool approve, CancellationToken ct)
        {
            Decisions++;
            if (InterruptDecision) throw new OperationCanceledException();
            return Task.FromResult(new MutationBrokerResult(approve ? MutationStatus.Success : MutationStatus.Denied, null, approve ? QueryResult() : null));
        }
        public Task<MutationBrokerResult> HandoffToDashboardAsync(string handle, CancellationToken ct)
        {
            Handoffs++;
            return Task.FromResult(new MutationBrokerResult(MutationStatus.Success, null, QueryResult()));
        }

        public Task<MutationBrokerResult> CancelAsync(string handle, CancellationToken ct)
        {
            Cancels++;
            return Task.FromResult(new MutationBrokerResult("cancelled", null, null));
        }
    }

    private sealed class HostedServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly McpServer _server;
        private readonly Task _serverTask;

        public McpClient Client { get; }
        public McpClientTool MutationTool { get; }
        public CancellationToken Token => _cts.Token;

        private HostedServer(McpClient client, McpClientTool mutationTool, McpServer server, Task serverTask, CancellationTokenSource cts)
        {
            Client = client;
            MutationTool = mutationTool;
            _server = server;
            _serverTask = serverTask;
            _cts = cts;
        }

        public static Task<HostedServer> CreateAsync(McpScope scope, IMutationBrokerClient broker, bool form = false, string? decision = null, string? version = null, IMcpClock? clock = null, Action<ElicitRequestParams?>? onElicit = null) =>
            CreateAsync(options => McpTest.Wire(options, scope, McpTest.Module(scope),
                clock: clock, mutationBroker: broker, mutationSessionKey: "mcp:stable-test"), form, decision, version, onElicit);

        public static Task<HostedServer> CreateAsync(McpProcessContext process, IMutationBrokerClient broker) =>
            CreateAsync(options => McpToolCatalog.Wire(options, process,
                mutationBroker: broker, mutationSessionKey: "mcp:stable-test"));

        private static async Task<HostedServer> CreateAsync(Action<ModelContextProtocol.Server.McpServerOptions> wire, bool form = false, string? decision = null, string? version = null, Action<ElicitRequestParams?>? onElicit = null)
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var options = new ModelContextProtocol.Server.McpServerOptions
            {
                ServerInfo = new Implementation { Name = "mutation-test-server", Version = "1" },
                ProtocolVersion = null,
            };
            wire(options);
            var server = McpServer.Create(
                new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), "mutation-test", NullLoggerFactory.Instance),
                options,
                NullLoggerFactory.Instance,
                serviceProvider: null);
            var serverTask = server.RunAsync(cts.Token);
            var client = await McpClient.CreateAsync(
                new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance),
                new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "mutation-tests", Version = "1" },
                    Handlers = form ? new McpClientHandlers
                    {
                        ElicitationHandler = (prompt, _) =>
                        {
                            onElicit?.Invoke(prompt);
                            return ValueTask.FromResult(decision is null or "decline" ? new ElicitResult { Action = decision ?? "cancel" } : new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement(decision) } });
                        },
                    } : new McpClientHandlers(),
                    ProtocolVersion = version ?? McpHost.FallbackProtocolVersion,
                },
                NullLoggerFactory.Instance,
                cts.Token);
            var mutation = (await client.ListToolsAsync(cancellationToken: cts.Token)).Single(tool => tool.Name == "sqlharness_mutation");
            return new HostedServer(client, mutation, server, serverTask, cts);
        }

        public Task<CallToolResult> CallMutationAsync(Dictionary<string, object?> args) =>
            MutationTool.CallAsync(args, null, null, Token).AsTask();

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _cts.CancelAsync();
            try { await _serverTask; }
            catch (OperationCanceledException) { }
            await _server.DisposeAsync();
            _cts.Dispose();
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : IMcpClock
    {
        public DateTimeOffset UtcNow { get; private set; } = start;

        public void Advance(TimeSpan delta) => UtcNow += delta;
    }
}