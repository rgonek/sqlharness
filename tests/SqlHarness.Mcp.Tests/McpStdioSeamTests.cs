using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using SqlHarness.Core;
using SqlHarness.Core.Mutations;
using SqlHarness.Mcp;

namespace SqlHarness.Mcp.Tests;

/// <summary>
/// The in-process half of the stdout boundary proof. It lives in McpScopeHome rather
/// than beside the child-process smoke because it redirects the process-wide
/// SQLHARNESS_HOME, which is a global every parallel collection would share.
/// </summary>
[Collection("McpScopeHome")]
public sealed class McpStdioSeamTests : IDisposable
{
    private readonly string? _savedHome = Environment.GetEnvironmentVariable("SQLHARNESS_HOME");
    private readonly string _home = Path.Combine(Path.GetTempPath(), "sqlharness-mcp-stdio-" + Guid.NewGuid().ToString("N"));

    public McpStdioSeamTests()
    {
        Directory.CreateDirectory(_home);
        // The host journals module calls; keep any journal rows out of the real home.
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _savedHome);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_home, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Theory]
    [InlineData("2025-06-18")]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task Host_stdio_routes_form_approval_to_synthetic_broker_once(string version)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var broker = new SyntheticFormBroker();
        var host = McpHost.RunAsync(new McpServerOptions { Targets = ["test/mcp-t3"] },
            clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), new StringWriter(),
            McpStdioProcessTests.SeamProfiles, cts.Token, mutationBroker: broker);
        await using (var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance),
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "synthetic-stdio", Version = "1" },
                ProtocolVersion = version,
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = (_, _) => ValueTask.FromResult(new ElicitResult
                    {
                        Action = "accept",
                        Content = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement("approve") },
                    }),
                },
            }, NullLoggerFactory.Instance, cts.Token))
        {
            var result = await client.CallToolAsync("sqlharness_mutation", new Dictionary<string, object?> { ["target"] = "test/mcp-t3", ["sql"] = "INSERT INTO dbo.T VALUES (1)" }, cancellationToken: cts.Token);
            using var envelope = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
            Assert.Equal("success", envelope.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, broker.BeginCount);
            Assert.Equal(1, broker.ExecutionCount);
            Assert.Equal(0, broker.SubmitCount);
        }
        await clientToServer.Writer.CompleteAsync();
        Assert.Equal(0, await host.WaitAsync(cts.Token));
    }

    [Fact]
    public async Task Deadline_remains_bound_across_the_prompt_and_prevents_late_approval()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var input = new Pipe();
        var output = new Pipe();
        var broker = new SyntheticFormBroker();
        var host = McpHost.RunAsync(new McpServerOptions { Targets = ["test/mcp-t3"] }, input.Reader.AsStream(), output.Writer.AsStream(), new StringWriter(), McpStdioProcessTests.SeamProfiles, cts.Token, mutationBroker: broker);
        await using (var client = await McpClient.CreateAsync(
            new StreamClientTransport(input.Writer.AsStream(), output.Reader.AsStream(), NullLoggerFactory.Instance),
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "deadline-test", Version = "1" },
                ProtocolVersion = "2026-07-28",
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = async (_, _) =>
                    {
                        await broker.Cancelled.Task.WaitAsync(cts.Token);
                        return new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement("approve") } };
                    },
                },
            }, NullLoggerFactory.Instance, cts.Token))
        {
            var response = await client.CallToolAsync("sqlharness_mutation", new Dictionary<string, object?> { ["target"] = "test/mcp-t3", ["sql"] = "INSERT INTO dbo.T VALUES (1)", ["maxOperationSeconds"] = 1 }, cancellationToken: cts.Token);
            Assert.True(response.IsError == true);
            Assert.Equal(1, broker.BeginCount);
            Assert.Equal(0, broker.ExecutionCount);
            Assert.Equal(0, broker.SubmitCount);
        }
        await input.Writer.CompleteAsync();
        Assert.Equal(0, await host.WaitAsync(cts.Token));
    }

    [Fact]
    public async Task File_change_during_prompt_cannot_change_the_admitted_mutation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var file = Path.Combine(_home, "change.sql");
        await File.WriteAllTextAsync(file, "INSERT INTO dbo.T VALUES (1)", cts.Token);
        var input = new Pipe();
        var output = new Pipe();
        var broker = new SyntheticFormBroker();
        var host = McpHost.RunAsync(new McpServerOptions { Targets = ["test/mcp-t3"], InputRoots = [_home] }, input.Reader.AsStream(), output.Writer.AsStream(), new StringWriter(), McpStdioProcessTests.SeamProfiles, cts.Token, mutationBroker: broker);
        await using (var client = await McpClient.CreateAsync(
            new StreamClientTransport(input.Writer.AsStream(), output.Reader.AsStream(), NullLoggerFactory.Instance),
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "file-test", Version = "1" },
                ProtocolVersion = "2026-07-28",
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = async (_, token) =>
                    {
                        await File.WriteAllTextAsync(file, "INSERT INTO dbo.T VALUES (2)", token);
                        return new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement("approve") } };
                    },
                },
            }, NullLoggerFactory.Instance, cts.Token))
        {
            var response = await client.CallToolAsync("sqlharness_mutation", new Dictionary<string, object?> { ["target"] = "test/mcp-t3", ["file"] = file }, cancellationToken: cts.Token);
            Assert.False(response.IsError == true);
            Assert.Equal("INSERT INTO dbo.T VALUES (1)", broker.Request?.Sql);
            Assert.Equal(1, broker.ExecutionCount);
        }
        await input.Writer.CompleteAsync();
        Assert.Equal(0, await host.WaitAsync(cts.Token));
    }

    [Fact]
    public async Task Raw_mrtr_binds_arguments_and_consumes_concurrent_replay_once()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var input = new Pipe();
        var output = new Pipe();
        var broker = new SyntheticFormBroker();
        var host = McpHost.RunAsync(new McpServerOptions { Targets = ["test/mcp-t3"] }, input.Reader.AsStream(), output.Writer.AsStream(), new StringWriter(), McpStdioProcessTests.SeamProfiles, cts.Token, mutationBroker: broker);
        using var writer = new StreamWriter(input.Writer.AsStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(output.Reader.AsStream(), Encoding.UTF8, leaveOpen: true);
        static async Task Send(StreamWriter destination, int id, string sql, string? state = null)
        {
            var args = new JsonObject { ["target"] = "test/mcp-t3", ["sql"] = sql };
            var parameters = new JsonObject
            {
                ["name"] = "sqlharness_mutation",
                ["arguments"] = args,
                ["_meta"] = new JsonObject
                {
                    ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                    ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "raw-test", ["version"] = "1" },
                    ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } },
                },
            };
            if (state is not null)
            {
                parameters["requestState"] = state;
                parameters["inputResponses"] = new JsonObject { ["approval"] = new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["decision"] = "approve" } } };
            }
            await destination.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = parameters }.ToJsonString());
        }
        const string sql = "INSERT INTO dbo.T VALUES (1)";
        await Send(writer, 1, sql);
        using var first = JsonDocument.Parse((await reader.ReadLineAsync(cts.Token))!);
        var result = first.RootElement.GetProperty("result");
        Assert.Equal("input_required", result.GetProperty("resultType").GetString());
        var state = result.GetProperty("requestState").GetString()!;
        await Send(writer, 2, "INSERT INTO dbo.T VALUES (2)", state);
        using var changed = JsonDocument.Parse((await reader.ReadLineAsync(cts.Token))!);
        Assert.True(changed.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(0, broker.ExecutionCount);
        var otherInput = new Pipe();
        var otherOutput = new Pipe();
        var otherBroker = new SyntheticFormBroker();
        var otherHost = McpHost.RunAsync(new McpServerOptions { Targets = ["test/mcp-t3"] }, otherInput.Reader.AsStream(), otherOutput.Writer.AsStream(), new StringWriter(), McpStdioProcessTests.SeamProfiles, cts.Token, mutationBroker: otherBroker);
        using var otherWriter = new StreamWriter(otherInput.Writer.AsStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var otherReader = new StreamReader(otherOutput.Reader.AsStream(), Encoding.UTF8, leaveOpen: true);
        await Send(otherWriter, 9, sql, state);
        using var foreign = JsonDocument.Parse((await otherReader.ReadLineAsync(cts.Token))!);
        Assert.True(foreign.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(0, otherBroker.BeginCount);
        Assert.Equal(0, otherBroker.ExecutionCount);
        await otherInput.Writer.CompleteAsync();
        Assert.Equal(0, await otherHost.WaitAsync(cts.Token));
        await Send(writer, 3, sql, state);
        await Send(writer, 4, sql, state);
        using var answer1 = JsonDocument.Parse((await reader.ReadLineAsync(cts.Token))!);
        using var answer2 = JsonDocument.Parse((await reader.ReadLineAsync(cts.Token))!);
        var results = new[] { answer1.RootElement.GetProperty("result"), answer2.RootElement.GetProperty("result") };
        Assert.Single(results, result => result.TryGetProperty("isError", out var error) && error.GetBoolean());
        var success = Assert.Single(results, result => !result.TryGetProperty("isError", out var error) || !error.GetBoolean());
        using var envelope = JsonDocument.Parse(success.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal(3, envelope.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("success", envelope.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, broker.BeginCount);
        Assert.Equal(1, broker.ExecutionCount);
        broker.BlockCancellation = true;
        await Send(writer, 5, sql);
        using var pending = JsonDocument.Parse((await reader.ReadLineAsync(cts.Token))!);
        Assert.Equal("input_required", pending.RootElement.GetProperty("result").GetProperty("resultType").GetString());
        await input.Writer.CompleteAsync();
        await broker.CancellationStarted.Task.WaitAsync(cts.Token);
        Assert.NotSame(host, await Task.WhenAny(host, Task.Delay(250, cts.Token)));
        broker.ReleaseCancellation.TrySetResult();
        Assert.Equal(0, await host.WaitAsync(cts.Token));
        await broker.Cancelled.Task.WaitAsync(cts.Token);
        Assert.Equal(1, broker.ExecutionCount);
    }

    [Fact]
    public async Task Raw_mrtr_cancellation_reports_safe_structural_diagnostics_without_values()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var input = new Pipe();
        var output = new Pipe();
        var log = new StringWriter();
        var broker = new SyntheticFormBroker();
        var host = McpHost.RunAsync(new McpServerOptions { Targets = ["test/mcp-t3"] }, input.Reader.AsStream(), output.Writer.AsStream(), log, McpStdioProcessTests.SeamProfiles, cts.Token, mutationBroker: broker);
        using var writer = new StreamWriter(input.Writer.AsStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(output.Reader.AsStream(), Encoding.UTF8, leaveOpen: true);

        const string sql = "INSERT INTO dbo.T VALUES (1)";
        static JsonObject BaseParams(string sqlText) => new()
        {
            ["name"] = "sqlharness_mutation",
            ["arguments"] = new JsonObject { ["target"] = "test/mcp-t3", ["sql"] = sqlText },
            ["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "raw-test", ["version"] = "1" },
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } },
            },
        };

        await writer.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = BaseParams(sql) }.ToJsonString());
        using var first = JsonDocument.Parse((await reader.ReadLineAsync(cts.Token))!);
        var state = first.RootElement.GetProperty("result").GetProperty("requestState").GetString()!;

        var secondParams = BaseParams(sql);
        secondParams["requestState"] = state;
        secondParams["inputResponses"] = new JsonObject
        {
            ["approval"] = new JsonObject
            {
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "SECRET_CLIENT_VALUE" },
            },
        };
        await writer.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/call", ["params"] = secondParams }.ToJsonString());
        using var second = JsonDocument.Parse((await reader.ReadLineAsync(cts.Token))!);
        var envelopeText = second.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        using var envelope = JsonDocument.Parse(envelopeText);

        Assert.Equal("cancelled", envelope.RootElement.GetProperty("status").GetString());
        var errorMessage = envelope.RootElement.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("mrtr=true", errorMessage, StringComparison.Ordinal);
        Assert.Contains("keys=[error]", errorMessage, StringComparison.Ordinal);
        Assert.Contains("rawAction=missing", errorMessage, StringComparison.Ordinal);
        Assert.Contains("parsedAction=cancel", errorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_CLIENT_VALUE", errorMessage, StringComparison.Ordinal);

        await input.Writer.CompleteAsync();
        Assert.Equal(0, await host.WaitAsync(cts.Token));

        var stderr = log.ToString();
        Assert.Contains("mutation elicitation cancelled", stderr, StringComparison.Ordinal);
        Assert.Contains("keys=[error]", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_CLIENT_VALUE", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Raw_mrtr_answer_after_the_approval_window_reports_approval_timeout_once()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var input = new Pipe();
        var output = new Pipe();
        var broker = new SyntheticFormBroker { ApprovalWindow = TimeSpan.FromMilliseconds(200) };
        var host = McpHost.RunAsync(new McpServerOptions { Targets = ["test/mcp-t3"] }, input.Reader.AsStream(), output.Writer.AsStream(), new StringWriter(), McpStdioProcessTests.SeamProfiles, cts.Token, mutationBroker: broker);
        using var writer = new StreamWriter(input.Writer.AsStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(output.Reader.AsStream(), Encoding.UTF8, leaveOpen: true);

        async Task<JsonElement> Call(int id, string sql, string? state = null)
        {
            var parameters = new JsonObject
            {
                ["name"] = "sqlharness_mutation",
                ["arguments"] = new JsonObject { ["target"] = "test/mcp-t3", ["sql"] = sql },
                ["_meta"] = new JsonObject
                {
                    ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                    ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "raw-test", ["version"] = "1" },
                    ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } },
                },
            };
            if (state is not null)
            {
                parameters["requestState"] = state;
                parameters["inputResponses"] = new JsonObject { ["approval"] = new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["decision"] = "approve" } } };
            }
            await writer.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = parameters }.ToJsonString());
            using var response = JsonDocument.Parse((await reader.ReadLineAsync(cts.Token))!);
            return response.RootElement.GetProperty("result").Clone();
        }

        static JsonElement Envelope(JsonElement result)
        {
            using var envelope = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            return envelope.RootElement.Clone();
        }

        const string sql = "INSERT INTO dbo.T VALUES (1)";
        var state = (await Call(1, sql)).GetProperty("requestState").GetString()!;
        await broker.Cancelled.Task.WaitAsync(cts.Token);

        var changed = Envelope(await Call(2, "INSERT INTO dbo.T VALUES (2)", state)).GetProperty("error");
        Assert.Equal("safety_rejected", changed.GetProperty("code").GetString());
        var late = Envelope(await Call(3, sql, state)).GetProperty("error");
        Assert.Equal(MutationStatus.Timeout, late.GetProperty("code").GetString());
        Assert.Contains("No SQL was executed", late.GetProperty("message").GetString(), StringComparison.Ordinal);
        var replayed = Envelope(await Call(4, sql, state)).GetProperty("error");
        Assert.Equal("safety_rejected", replayed.GetProperty("code").GetString());
        Assert.Equal(1, broker.BeginCount);
        Assert.Equal(0, broker.ExecutionCount);

        await input.Writer.CompleteAsync();
        Assert.Equal(0, await host.WaitAsync(cts.Token));
    }

    private sealed class SyntheticFormBroker : IMutationBrokerClient, IMcpMutationBrokerClient
    {
        public TimeSpan ApprovalWindow { get; init; } = TimeSpan.FromMinutes(1);
        public int BeginCount, ExecutionCount, SubmitCount;
        public MutationRequest? Request { get; private set; }
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCancellation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockCancellation { get; set; }
        public Task<MutationBrokerResult> SubmitAsync(MutationRequest request, IProgress<string>? progress, CancellationToken ct)
        {
            SubmitCount++;
            return Task.FromResult(new MutationBrokerResult(MutationStatus.Unavailable, null, null));
        }
        public Task<McpMutationBeginResult> BeginAsync(MutationRequest request, DateTimeOffset deadline, CancellationToken ct)
        {
            BeginCount++;
            Request = request;
            return Task.FromResult(new McpMutationBeginResult(new McpMutationReview("fake", request, "synthetic", false, DateTimeOffset.UtcNow + ApprovalWindow), null));
        }
        public Task<MutationBrokerResult> DecideAsync(string handle, bool approve, CancellationToken ct)
        {
            if (approve) ExecutionCount++;
            return Task.FromResult(new MutationBrokerResult(approve ? MutationStatus.Success : MutationStatus.Denied, null, null));
        }
        public Task<MutationBrokerResult> HandoffToDashboardAsync(string handle, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected dashboard handoff.");

        public async Task<MutationBrokerResult> CancelAsync(string handle, CancellationToken ct)
        {
            CancellationStarted.TrySetResult();
            if (BlockCancellation) await ReleaseCancellation.Task.WaitAsync(ct);
            Cancelled.TrySetResult();
            return new MutationBrokerResult("cancelled", null, null);
        }
    }

    /// <summary>
    /// 001/T3 stdout boundary over the host seam: a full handshake plus an
    /// offline validate call emits only JSON-RPC frames on stdout (every
    /// recorded byte parses as a frame), and stdin EOF then exits 0.
    /// No database is opened; the profile is synthetic and unreachable.
    /// </summary>
    [Fact]
    public async Task Inprocess_session_keeps_stdout_pure_protocol_and_exits_zero_on_eof()
    {
        var budget = McpStdioProcessTests.SeamBudget;
        using var cts = new CancellationTokenSource(budget);
        var ct = cts.Token;
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var recording = new RecordingStream(serverToClient.Reader.AsStream());
        var log = new StringWriter();

        Task<int> hostTask = McpHost.RunAsync(
            new McpServerOptions { Targets = ["test/mcp-t3"] },
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            log,
            McpStdioProcessTests.SeamProfiles,
            ct);

        await using (var client = await McpClient.CreateAsync(
            new StreamClientTransport(
                clientToServer.Writer.AsStream(),
                recording,
                NullLoggerFactory.Instance),
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "sqlharness-mcp-tests", Version = "1.0.0" },
                ProtocolVersion = McpStdioProcessHarness.DefaultProtocolVersion,
            },
            NullLoggerFactory.Instance,
            ct))
        {
            Assert.Equal(McpStdioProcessHarness.DefaultProtocolVersion, client.NegotiatedProtocolVersion);
            var validate = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["target"] = "test/mcp-t3", ["dryRun"] = true, ["sql"] = "SELECT 1" },
                cancellationToken: ct);
            McpStdioProcessTests.AssertValidateSuccess(validate, "sqlharness_query");
            await clientToServer.Writer.CompleteAsync();
            Assert.Equal((int)SqlHarnessExitCode.Success, await hostTask.WaitAsync(budget, ct));
            await serverToClient.Writer.CompleteAsync();
        }

        // Drain shutdown-phase bytes the client never read before judging
        // purity; every emitted byte must still be a protocol frame.
        await recording.DrainRemainingAsync(TimeSpan.FromSeconds(10), ct);
        McpStdioProcessHarness.AssertStdoutIsPureProtocol(recording.Recorded);
    }
}