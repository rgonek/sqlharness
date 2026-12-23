using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using SqlHarness.Core;
using SqlHarness.Core.Targets;
using SqlHarness.Mcp;
using SqlHarness.Mcp.Tools;
using SqlHarness.Tests;

namespace SqlHarness.Mcp.Tests;

/// <summary>
/// Owns the published server binary for this collection. The publish is cached per
/// RID for the whole run and deleted here, once. Individual tests used to delete it,
/// which made each of them pay a fresh 60-80 second self-contained publish.
///
/// This collection does not disable parallelization: every test here either drives a
/// child process with the home passed in that child's environment, or runs the host
/// over in-memory streams without asserting anything about the journal's location.
/// The one test that did redirect the process-wide SQLHARNESS_HOME moved to
/// McpScopeHome, which is where that global belongs.
/// </summary>
[CollectionDefinition("McpStdioProcess")]
public sealed class McpStdioProcessCollection : IDisposable
{
    public void Dispose() => McpStdioProcessHarness.DeleteAllPublishOutput();
}

/// <summary>
/// Shared harness for T6: publish the real single-file CLI and drive it as a
/// child process with the official SDK client. Synthetic SQLHARNESS_HOME only;
/// user profiles are never touched.
/// </summary>
internal static class McpStdioProcessHarness
{
    internal const string DefaultProtocolVersion = "2025-11-25";
    internal const string ProfileName = "test/mcp-stdio/{tenant}";

    internal static string CurrentRid =>
        OperatingSystem.IsWindows() ? "win-x64" :
        OperatingSystem.IsLinux() ? "linux-x64" :
        OperatingSystem.IsMacOS() ? "osx-arm64" :
        throw new PlatformNotSupportedException("No supported release RID for this OS.");

    private static readonly SemaphoreSlim PublishGate = new(1, 1);
    private static readonly Dictionary<string, string> Published = new(StringComparer.OrdinalIgnoreCase);

    internal static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SqlHarness.sln")))
                return directory.FullName;
        }

        throw new FileNotFoundException("Could not locate the repository root (SqlHarness.sln).");
    }

    internal static string FindRepositoryFile(params string[] path)
    {
        var candidate = Path.Combine([FindRepositoryRoot(), .. path]);
        if (File.Exists(candidate))
            return candidate;

        throw new FileNotFoundException($"Could not locate repository file: {string.Join('/', path)}.");
    }

    /// <summary>
    /// Publishes the CLI exactly like the release workflow (self-contained,
    /// single-file, untrimmed) for the given RID. Cached per RID per run.
    /// </summary>
    internal static async Task<string> PublishAsync(string rid, CancellationToken ct)
    {
        lock (Published)
        {
            if (Published.TryGetValue(rid, out var cached) && File.Exists(cached))
                return cached;
        }

        await PublishGate.WaitAsync(ct);
        try
        {
            lock (Published)
            {
                if (Published.TryGetValue(rid, out var cached) && File.Exists(cached))
                    return cached;
            }

            var publishRoot = Path.Combine(Path.GetTempPath(), "sqlharness-mcp-stdio-publish-" + Guid.NewGuid().ToString("N"));
            var output = Path.Combine(publishRoot, rid);
            try
            {
                Directory.CreateDirectory(output);
                var root = FindRepositoryRoot();
                // Keep the release restore and intermediates separate from the gate's debug build.
                var artifacts = Path.Combine(root, "artifacts", "mcp-stdio", rid);
                var publishDirectory = Path.Combine(artifacts, "publish");
                Directory.CreateDirectory(artifacts);
                using var publishLock = await AcquirePublishLockAsync(Path.Combine(artifacts, "publish.lock"), ct);
                var psi = new ProcessStartInfo("dotnet")
                {
                    ArgumentList =
                    {
                        "publish", "src/SqlHarness.Cli", "-c", "Release", "-r", rid, "--self-contained", "true",
                        "--artifacts-path", artifacts, "-o", publishDirectory,
                        "-p:PublishSingleFile=true", "-p:PublishTrimmed=false",
                        "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:DebugType=None", "-p:DebugSymbols=false",
                    },
                    WorkingDirectory = root,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var process = Process.Start(psi) ?? throw new InvalidOperationException("dotnet publish did not start.");
                // Pipe reads use their own token. The caller token also cancels
                // WaitForExitAsync; tying the reads to it makes a finished publish
                // throw from ReadToEndAsync while a descendant still holds the pipe.
                using var pipeReads = new CancellationTokenSource();
                var stdout = process.StandardOutput.ReadToEndAsync(pipeReads.Token);
                var stderr = process.StandardError.ReadToEndAsync(pipeReads.Token);
                using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
                try
                {
                    await process.WaitForExitAsync(linked.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    var (cancelledOut, cancelledErr) = await DrainPipesAsync(stdout, stderr, pipeReads);
                    var reason = ct.IsCancellationRequested
                        ? "the caller cancelled it before the publish process exited"
                        : "it exceeded 10 minutes";
                    throw new InvalidOperationException(
                        $"dotnet publish -r {rid} failed: {reason}.\nSTDOUT:\n{Tail(cancelledOut)}\nSTDERR:\n{Tail(cancelledErr)}");
                }

                var (outText, errText) = await DrainPipesAsync(stdout, stderr, pipeReads);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"dotnet publish -r {rid} failed with exit {process.ExitCode}.\nSTDOUT:\n{Tail(outText)}\nSTDERR:\n{Tail(errText)}");

                var fileName = rid.StartsWith("win-", StringComparison.Ordinal) ? "sqlharness.exe" : "sqlharness";
                var publishedExe = Path.Combine(publishDirectory, fileName);
                if (!File.Exists(publishedExe))
                    throw new InvalidOperationException($"Publish succeeded but the single-file binary is missing: {publishedExe}.");

                // A stable PublishDir lets MSBuild reuse the bundle when its inputs match.
                // Only the standalone executable goes into this run's private smoke-test directory.
                var exe = Path.Combine(output, fileName);
                File.Copy(publishedExe, exe);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(exe, File.GetUnixFileMode(publishedExe));

                lock (Published)
                    Published[rid] = exe;
                return exe;
            }
            catch
            {
                DeletePublishRoot(publishRoot);
                throw;
            }
        }
        finally
        {
            PublishGate.Release();
        }
    }

    private static async Task<FileStream> AcquirePublishLockAsync(string path, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) is 11 or 32 or 33 or 35)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }
        }
    }

    internal static void DeletePublishOutput(string exe)
    {
        var output = Path.GetDirectoryName(exe);
        var publishRoot = output is null ? null : Directory.GetParent(output)?.FullName;
        if (publishRoot is not null)
            DeletePublishRoot(publishRoot);
    }

    /// <summary>
    /// Drops every published binary and the per-run cache. Called once when the
    /// McpStdioProcess collection ends. Individual tests must not delete it: the
    /// publish is cached per RID, and deleting after each test made every test pay a
    /// fresh 60-80 second self-contained publish (five of them, ~350 seconds).
    /// </summary>
    internal static void DeleteAllPublishOutput()
    {
        lock (Published)
        {
            foreach (var exe in Published.Values)
                DeletePublishOutput(exe);
            Published.Clear();
        }
    }

    private static void DeletePublishRoot(string publishRoot)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.Delete(publishRoot, recursive: true);
                return;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            if (attempt < 2)
                Thread.Sleep(TimeSpan.FromMilliseconds(200));
        }
    }

    /// <summary>
    /// After <c>dotnet.exe</c> exits, a descendant can keep the redirected
    /// write end open, so <c>ReadToEndAsync</c> never sees EOF. Wait briefly,
    /// then cancel those reads. The publish result is the exit code and the
    /// single-file binary, not an open pipe.
    /// </summary>
    private static async Task<(string Stdout, string Stderr)> DrainPipesAsync(
        Task<string> stdout,
        Task<string> stderr,
        CancellationTokenSource pipeReads)
    {
        try
        {
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            try { pipeReads.Cancel(); } catch (ObjectDisposedException) { }
        }
        catch (Exception)
        {
            // The pipe already faulted. Capture below keeps the text or returns empty.
        }

        return (await CapturePipeAsync(stdout), await CapturePipeAsync(stderr));
    }

    private static async Task<string> CapturePipeAsync(Task<string> read)
    {
        try
        {
            return await read.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // Cancellation unblocks a pipe a descendant still holds. If it
            // does not, leave the read running but observed so a later fault
            // cannot tear down the test host.
            if (!read.IsCompleted)
            {
                _ = read.ContinueWith(
                    static task => { _ = task.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            return string.Empty;
        }
    }

    private static string Tail(string text) =>
        text.Length <= 4000 ? text : text[^4000..];

    internal static string CreateSyntheticHome(string profileName, string targetsJson)
    {
        var home = Path.Combine(Path.GetTempPath(), "sqlharness-mcp-stdio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "targets.json"), TestTargets.Document(targetsJson));
        return home;
    }

    internal static void DeleteHome(string home)
    {
        try
        {
            Directory.Delete(home, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal sealed record StdioChild(Process Process, RecordingStream StdoutTee, Task<string> Stderr);

    internal static StdioChild StartServer(string exe, string home, string arguments)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["SQLHARNESS_HOME"] = home;
        // The child must not inherit a stray test password; startup never
        // needs one for the synthetic integrated-auth profile.
        psi.Environment.Remove("SQLHARNESS_MCP_STDIO_PROBE_PASSWORD");
        var process = Process.Start(psi) ?? throw new InvalidOperationException("The published MCP server did not start.");
        var tee = new RecordingStream(process.StandardOutput.BaseStream);
        var stderr = process.StandardError.ReadToEndAsync();
        return new StdioChild(process, tee, stderr);
    }

    /// <summary>
    /// The built CLI assembly, which runs as a child process exactly like the
    /// published single-file binary does. Tests that only need a server process
    /// use this; a self-contained publish costs 60-80 seconds and is reserved for
    /// the tests whose subject is the published artifact itself.
    /// </summary>
    internal static string BuiltCliDll()
    {
        // The configuration comes from the built test assembly, so the path matches a
        // Release run too instead of assuming Debug.
        var configuration = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyConfigurationAttribute>(
            typeof(McpStdioProcessHarness).Assembly)!.Configuration;
        var cliDll = Path.Combine(FindRepositoryRoot(), "src", "SqlHarness.Cli", "bin", configuration, "net10.0", "sqlharness.dll");
        if (!File.Exists(cliDll))
        {
            throw new FileNotFoundException(
                $"Expected the built CLI DLL at {cliDll}. Build the solution before the tests.", cliDll);
        }
        return cliDll;
    }

    internal static StdioChild StartDotnetDllServer(string cliDll, string home, string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{cliDll}\" {arguments}")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["SQLHARNESS_HOME"] = home;
        psi.Environment.Remove("SQLHARNESS_MCP_STDIO_PROBE_PASSWORD");
        var process = Process.Start(psi) ?? throw new InvalidOperationException("The built CLI DLL MCP server did not start.");
        var tee = new RecordingStream(process.StandardOutput.BaseStream);
        var stderr = process.StandardError.ReadToEndAsync();
        return new StdioChild(process, tee, stderr);
    }

    internal static async Task<McpClient> ConnectAsync(StdioChild child, Stream stdin, CancellationToken ct, string protocolVersion = DefaultProtocolVersion) =>
        await McpClient.CreateAsync(
            new StreamClientTransport(stdin, child.StdoutTee, NullLoggerFactory.Instance),
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "sqlharness-mcp-stdio-tests", Version = "1.0.0" },
                ProtocolVersion = protocolVersion,
                // This fixture launches a known discovery-capable server. A slow cold start must not
                // be mistaken for an older server; initialization and the caller token still bound it.
                DiscoverProbeTimeout = Timeout.InfiniteTimeSpan,
            },
            NullLoggerFactory.Instance,
            ct);

    internal static JsonElement Envelope(CallToolResult result) =>
        JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text).RootElement;

    /// <summary>
    /// Mutation-gate oracle for MCP v1: the refusal must be the gate itself
    /// (error status with the Safety exit code and a validation-phase
    /// <c>safety_rejected</c> naming <c>MutationNotAllowed</c>), never a bare
    /// <c>IsError</c> that a missing object or a dead connection would also
    /// satisfy.
    /// </summary>
    internal static void AssertMutationGateRefusal(JsonElement envelope)
    {
        Assert.Equal("error", envelope.GetProperty("status").GetString());
        Assert.False(envelope.TryGetProperty("exitCode", out _));
        var error = envelope.GetProperty("error");
        Assert.Equal(JsonValueKind.Object, error.ValueKind);
        Assert.Equal("safety_rejected", error.GetProperty("code").GetString());
        Assert.Equal("validation", error.GetProperty("phase").GetString());
        Assert.Contains(
            "MutationNotAllowed",
            error.GetProperty("message").GetString() ?? string.Empty,
            StringComparison.Ordinal);
    }

    internal static void AssertStdoutIsPureProtocol(byte[] recorded)
    {
        var text = Encoding.UTF8.GetString(recorded);
        var lines = text.Split('\n');
        var frames = 0;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
                continue;
            frames++;
            using var document = JsonDocument.Parse(line);
            Assert.True(document.RootElement.TryGetProperty("jsonrpc", out _), $"Stdout line is not a JSON-RPC frame: {line}");
        }

        Assert.True(frames > 0, "The server wrote no protocol frames to stdout.");
    }
}

/// <summary>
/// Read-only recording wrapper: every byte the SDK reads from the child
/// stdout is kept for the purity assertion. No bytes are ever written here.
/// </summary>
internal sealed class RecordingStream(Stream inner) : Stream
{
    private readonly MemoryStream _record = new();

    public long RecordedLength
    {
        get
        {
            lock (_record)
                return _record.Length;
        }
    }

    public byte[] Recorded
    {
        get
        {
            lock (_record)
                return _record.ToArray();
        }
    }

    /// <summary>
    /// Copies bytes the SDK client never read (for example server output
    /// from the shutdown phase after the last client read) into the
    /// recording. Call only after the child has exited, so EOF is
    /// guaranteed; the budget only bounds a stuck pipe.
    /// </summary>
    public async Task DrainRemainingAsync(TimeSpan budget, CancellationToken ct)
    {
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(budget);
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int read;
            try
            {
                read = await inner.ReadAsync(buffer.AsMemory(), budgetCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                break;
            }

            if (read <= 0)
                break;
            lock (_record)
                _record.Write(buffer, 0, read);
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        if (read > 0)
        {
            lock (_record)
                _record.Write(buffer, offset, read);
        }

        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        var read = await inner.ReadAsync(buffer.AsMemory(offset, count), ct);
        if (read > 0)
        {
            lock (_record)
                _record.Write(buffer, offset, read);
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var read = await inner.ReadAsync(buffer, ct);
        if (read > 0)
        {
            lock (_record)
            {
                var span = buffer.Span[..read];
                foreach (var chunk in span)
                    _record.WriteByte(chunk);
            }
        }

        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// T6 protocol proof over a real process: the official SDK client drives the
/// published single-file <c>sqlharness mcp serve</c> for the current RID
/// (initialize 2025-11-25, tools/list of 8, offline dry-run query + plan,
/// malformed input survival, shutdown). No database tool runs here.
/// </summary>
[Collection("McpStdioProcess")]
public sealed class McpStdioProcessTests
{
    private static readonly TimeSpan SmokeBudget = TimeSpan.FromMinutes(6);
    internal static readonly TimeSpan SeamBudget = TimeSpan.FromSeconds(30);

    internal static IReadOnlyDictionary<string, TargetProfile> SeamProfiles() =>
        new Dictionary<string, TargetProfile>(StringComparer.Ordinal)
        {
            ["test/mcp-t3"] = new TargetProfile(
                "mcp-unreachable.invalid", "reportdb",
                new Dictionary<string, string>(), "integrated"),
        };

    internal static void AssertValidateSuccess(CallToolResult result, string command)
    {
        Assert.False(result.IsError == true, McpStdioProcessHarness.Envelope(result).ToString());
        var envelope = McpStdioProcessHarness.Envelope(result);
        Assert.Equal("success", envelope.GetProperty("status").GetString());
        Assert.False(envelope.TryGetProperty("exitCode", out _));
        Assert.False(envelope.TryGetProperty("command", out _));
        Assert.Empty(McpResultAdapter.ValidateEnvelope(envelope));
        _ = command;
    }

    [Fact]
    public async Task Published_single_file_server_passes_the_stdio_smoke_on_this_rid() =>
        await RunSmokeAsync(McpStdioProcessHarness.CurrentRid);

    [Fact]
    public async Task Published_single_file_request_scoped_server_passes_the_stdio_smoke_on_this_rid()
    {
        using var cts = new CancellationTokenSource(SmokeBudget);
        var ct = cts.Token;
        string? exe = null;
        string? home = null;
        McpStdioProcessHarness.StdioChild? child = null;
        try
        {
            exe = await McpStdioProcessHarness.PublishAsync(McpStdioProcessHarness.CurrentRid, ct);
            home = McpStdioProcessHarness.CreateSyntheticHome(
                "sample-country",
                """{"test/sample-country/{tenant}/{env}":{"server":"country.invalid","database":"countrydb","vars":{"tenant":"^example$","env":"^test$"},"auth":"integrated"},"test/sample-shared/{tenant}/{env}":{"server":"shared.invalid","database":"shareddb","vars":{"tenant":"^example$","env":"^test$"},"auth":"integrated"}}""");
            child = McpStdioProcessHarness.StartServer(
                exe,
                home,
                "mcp serve --targets test/sample-country/** --targets test/sample-shared/**");
            var stdin = child.Process.StandardInput.BaseStream;
            await using var client = await McpStdioProcessHarness.ConnectAsync(child, stdin, ct);

            Assert.Equal(McpStdioProcessHarness.DefaultProtocolVersion, client.NegotiatedProtocolVersion);
            Assert.Equal(McpHost.ServerName, client.ServerInfo.Name);

            var tools = await client.ListToolsAsync(cancellationToken: ct);
            Assert.Equal(9, tools.Count);
            Assert.Equal(
                McpToolCatalog.ToolNames.Order(StringComparer.Ordinal),
                tools.Select(tool => tool.Name).Order(StringComparer.Ordinal).ToArray());
            var querySchema = JsonSerializer.SerializeToElement(
                Assert.Single(tools, tool => tool.Name == "sqlharness_query").ProtocolTool)
                .GetProperty("inputSchema");
            Assert.Contains(
                "target",
                querySchema.GetProperty("required").EnumerateArray().Select(value => value.GetString()));

            static string Scope(string name) => $"test/{name}/example/test";

            foreach (var profile in new[] { "sample-country", "sample-shared" })
            {
                var validate = await client.CallToolAsync(
                    "sqlharness_query",
                    new Dictionary<string, object?>
                    {
                        ["target"] = Scope(profile),
                        ["dryRun"] = true,
                        ["sql"] = "SELECT 1",
                    },
                    cancellationToken: ct);
                AssertValidateSuccess(validate, "sqlharness_query");
            }

            var missingScope = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["dryRun"] = true, ["sql"] = "SELECT 1" },
                cancellationToken: ct);
            Assert.True(missingScope.IsError == true);
            var missingScopeMessage = string.Concat(missingScope.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.Contains("The target argument is required", missingScopeMessage, StringComparison.Ordinal);

            var unsafeArguments = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?>
                {
                    ["target"] = Scope("sample-country"),
                    ["sql"] = "SELECT 1",
                    ["server"] = "raw-target.invalid",
                    ["allowMutation"] = true,
                },
                cancellationToken: ct);
            Assert.True(unsafeArguments.IsError == true);
            var unsafeArgumentsEnvelope = McpStdioProcessHarness.Envelope(unsafeArguments);
            Assert.Equal("error", unsafeArgumentsEnvelope.GetProperty("status").GetString());
            Assert.False(unsafeArgumentsEnvelope.TryGetProperty("command", out _));
            Assert.False(unsafeArgumentsEnvelope.TryGetProperty("exitCode", out _));
            Assert.Equal("safety_rejected", unsafeArgumentsEnvelope.GetProperty("error").GetProperty("code").GetString());
            Assert.StartsWith("Unknown argument 'server'. Supported arguments:", unsafeArgumentsEnvelope.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain("raw-target.invalid", unsafeArgumentsEnvelope.GetRawText(), StringComparison.Ordinal);

            var compareTool = Assert.Single(tools, tool => tool.Name == "sqlharness_compare");
            var requiredCompareArguments = JsonSerializer.SerializeToElement(compareTool.ProtocolTool)
                .GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(value => value.GetString());
            Assert.Contains("target", requiredCompareArguments);
            Assert.Contains("subject", requiredCompareArguments);
            Assert.Contains("scope", requiredCompareArguments);
            var compare = await client.CallToolAsync(
                "sqlharness_compare",
                new Dictionary<string, object?>
                {
                    ["target"] = Scope("sample-country"),
                    ["subject"] = "process-smoke",
                    ["scope"] = "whole",
                    ["baseline"] = new { sql = "SELECT 1" },
                    ["candidate"] = new { sql = "SELECT 1" },
                    ["dryRun"] = true,
                },
                cancellationToken: ct);
            AssertValidateSuccess(compare, "sqlharness_compare");

            var blockedStorage = Path.Combine(home, "compare");
            File.WriteAllText(blockedStorage, "existing file");
            foreach (var toolName in new[] { "sqlharness_measure", "sqlharness_compare" })
            {
                var arguments = new Dictionary<string, object?>
                {
                    ["target"] = Scope("sample-country"),
                    ["repeat"] = 1,
                    ["timeout"] = 1,
                    // 2s expires while the Linux suite saturates the CPU. That
                    // cancellation is exit 5, which hides the storage denial.
                    ["maxOperationSeconds"] = 30,
                };
                if (toolName == "sqlharness_measure")
                    arguments["query"] = new Dictionary<string, object?> { ["sql"] = "SELECT 1" };
                else
                {
                    arguments["baseline"] = new Dictionary<string, object?> { ["sql"] = "SELECT 1" };
                    arguments["candidate"] = new Dictionary<string, object?> { ["sql"] = "SELECT 1" };
                    arguments["subject"] = "process-smoke";
                    arguments["scope"] = "whole";
                }

                var denied = await client.CallToolAsync(toolName, arguments, cancellationToken: ct);
                var envelope = McpStdioProcessHarness.Envelope(denied);
                Assert.True(denied.IsError);
                Assert.Equal("error", envelope.GetProperty("status").GetString());
                Assert.False(envelope.TryGetProperty("exitCode", out _));
                var error = envelope.GetProperty("error");
                Assert.Equal("artifact-preflight", error.GetProperty("phase").GetString());
                Assert.Equal(blockedStorage, error.GetProperty("location").GetProperty("path").GetString());
                Assert.Contains("process account", error.GetProperty("hint").GetString());
                Assert.Equal("existing file", File.ReadAllText(blockedStorage));
            }
            File.Delete(blockedStorage);

            var planXml = File.ReadAllText(McpStdioProcessHarness.FindRepositoryFile(
                "tests", "SqlHarness.Tests", "Fixtures", "distiller-sample.sqlplan"));
            var plan = await client.CallToolAsync(
                "sqlharness_plan",
                new Dictionary<string, object?> { ["content"] = planXml },
                cancellationToken: ct);
            AssertValidateSuccess(plan, "sqlharness_plan");

            child.Process.StandardInput.Close();
            await child.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            await client.DisposeAsync();
            Assert.Equal(0, child.Process.ExitCode);
            await child.StdoutTee.DrainRemainingAsync(TimeSpan.FromSeconds(10), ct);
            McpStdioProcessHarness.AssertStdoutIsPureProtocol(child.StdoutTee.Recorded);
            var stderr = await child.Stderr.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.DoesNotContain("country.invalid", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("shared.invalid", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("countrydb", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("shareddb", stderr, StringComparison.Ordinal);
        }
        finally
        {
            if (child is not null && !child.Process.HasExited)
            {
                try { child.Process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                child.Process.WaitForExit(10_000);
            }

            child?.Process.Dispose();
            if (home is not null)
                McpStdioProcessHarness.DeleteHome(home);
        }
    }

    [Fact]
    public async Task Built_cli_child_process_exposes_compare_policy_and_request_target_over_stdio()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var cliDll = McpStdioProcessHarness.BuiltCliDll();

        const string target = "test/stdio-policy/example";

        string? home = null;
        McpStdioProcessHarness.StdioChild? child = null;
        try
        {
            home = McpStdioProcessHarness.CreateSyntheticHome(
                "stdio-policy",
                "{\"test/stdio-policy/{tenant}\":{\"server\":\"unreachable.invalid\",\"database\":\"stdio-db\",\"vars\":{\"tenant\":\"^example$\"},\"auth\":\"integrated\"}}");
            SqlHarnessConfigWriter.Write(Path.Combine(home, "config.json"), new SqlHarnessConfig
            {
                Compare = new CompareConfig { RequireContext = false },
            });
            child = McpStdioProcessHarness.StartDotnetDllServer(
                cliDll,
                home,
                "mcp serve --targets test/stdio-policy/**");
            var stdin = child.Process.StandardInput.BaseStream;
            await using var client = await McpStdioProcessHarness.ConnectAsync(child, stdin, cts.Token);

            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            Assert.Equal(9, tools.Count);
            var compareSchema = JsonSerializer.SerializeToElement(
                Assert.Single(tools, tool => tool.Name == "sqlharness_compare").ProtocolTool).GetProperty("inputSchema");
            var compareProperties = compareSchema.GetProperty("properties");
            var querySchema = JsonSerializer.SerializeToElement(
                Assert.Single(tools, tool => tool.Name == "sqlharness_query").ProtocolTool).GetProperty("inputSchema");
            Assert.Contains("target", querySchema.GetProperty("required").EnumerateArray().Select(value => value.GetString()));
            Assert.Contains("target", compareSchema.GetProperty("required").EnumerateArray().Select(value => value.GetString()));

            Assert.False(compareProperties.TryGetProperty("subject", out _));
            Assert.False(compareProperties.TryGetProperty("scope", out _));

            var compareArguments = new Dictionary<string, object?>
            {
                ["target"] = target,
                ["baseline"] = new { sql = "SELECT 1" },
                ["candidate"] = new { sql = "SELECT 1" },
                ["dryRun"] = true,
            };

            var validCompare = await client.CallToolAsync("sqlharness_compare", compareArguments, cancellationToken: cts.Token);
            AssertValidateSuccess(validCompare, "sqlharness_compare");

            var legacyQueryTarget = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["target"] = target, ["scope"] = target, ["sql"] = "SELECT 1", ["dryRun"] = true },
                cancellationToken: cts.Token);
            Assert.True(legacyQueryTarget.IsError == true);
            var legacyEnvelope = McpStdioProcessHarness.Envelope(legacyQueryTarget);
            Assert.Equal("error", legacyEnvelope.GetProperty("status").GetString());
            Assert.False(legacyEnvelope.TryGetProperty("exitCode", out _));
            Assert.StartsWith("Unknown argument 'scope'. Supported arguments:", legacyEnvelope.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);

            var hiddenContext = new Dictionary<string, object?>(compareArguments)
            {
                ["subject"] = "hidden",
                ["scope"] = "whole",
            };
            var rejectedHidden = await client.CallToolAsync("sqlharness_compare", hiddenContext, cancellationToken: cts.Token);
            Assert.True(rejectedHidden.IsError == true);
            var hiddenEnvelope = McpStdioProcessHarness.Envelope(rejectedHidden);
            Assert.Equal("error", hiddenEnvelope.GetProperty("status").GetString());
            Assert.False(hiddenEnvelope.TryGetProperty("exitCode", out _));
            Assert.StartsWith("Unknown argument 'subject'. Supported arguments:", hiddenEnvelope.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain("hidden", hiddenEnvelope.GetRawText(), StringComparison.Ordinal);

            child.Process.StandardInput.Close();
            await child.Process.WaitForExitAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            await client.DisposeAsync();
            Assert.Equal(0, child.Process.ExitCode);
            await child.StdoutTee.DrainRemainingAsync(TimeSpan.FromSeconds(5), cts.Token);
            McpStdioProcessHarness.AssertStdoutIsPureProtocol(child.StdoutTee.Recorded);
            var stderr = await child.Stderr.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
            Assert.DoesNotContain("unreachable.invalid", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("stdio-db", stderr, StringComparison.Ordinal);
        }
        finally
        {
            if (child is not null && !child.Process.HasExited)
            {
                try { child.Process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                child.Process.WaitForExit(10_000);
            }

            child?.Process.Dispose();
            if (home is not null)
                McpStdioProcessHarness.DeleteHome(home);
        }
    }

    [NativeRidFact("linux-x64")]
    public async Task Published_single_file_server_passes_the_stdio_smoke_on_linux_x64() =>
        await RunSmokeAsync("linux-x64");

    [NativeRidFact("osx-arm64")]
    public async Task Published_single_file_server_passes_the_stdio_smoke_on_osx_arm64() =>
        await RunSmokeAsync("osx-arm64");

    internal static async Task RunSmokeAsync(string rid)
    {
        using var cts = new CancellationTokenSource(SmokeBudget);
        var ct = cts.Token;
        const string target = "test/mcp-stdio/stdio";
        string? exe = null;
        string? home = null;
        McpStdioProcessHarness.StdioChild? child = null;
        try
        {
            exe = await McpStdioProcessHarness.PublishAsync(rid, ct);
            home = McpStdioProcessHarness.CreateSyntheticHome(
                McpStdioProcessHarness.ProfileName,
                """{"test/mcp-stdio/{tenant}": {"server": "mcp-unreachable.invalid", "database": "mcp-stdio-db", "vars": {"tenant": "^stdio$"}, "auth": "integrated"}}""");
            child = McpStdioProcessHarness.StartServer(exe, home, "mcp serve --targets " + target);
            var stdin = child.Process.StandardInput.BaseStream;
            await using var client = await McpStdioProcessHarness.ConnectAsync(child, stdin, ct);

            Assert.Equal(McpStdioProcessHarness.DefaultProtocolVersion, client.NegotiatedProtocolVersion);
            Assert.Equal(McpHost.ServerName, client.ServerInfo.Name);

            var tools = await client.ListToolsAsync(cancellationToken: ct);
            Assert.Equal(
                McpToolCatalog.ToolNames.Order(StringComparer.Ordinal),
                tools.Select(tool => tool.Name).Order(StringComparer.Ordinal).ToArray());

            var validate = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["target"] = target, ["dryRun"] = true, ["sql"] = "SELECT 1" },
                cancellationToken: ct);
            AssertValidateSuccess(validate, "sqlharness_query");

            var planXml = File.ReadAllText(McpStdioProcessHarness.FindRepositoryFile(
                "tests", "SqlHarness.Tests", "Fixtures", "distiller-sample.sqlplan"));
            var plan = await client.CallToolAsync(
                "sqlharness_plan",
                new Dictionary<string, object?> { ["content"] = planXml },
                cancellationToken: ct);
            AssertValidateSuccess(plan, "sqlharness_plan");

            // Malformed wire input: raw non-JSON bytes straight to stdin. The
            // process must survive and serve the next valid call.
            var garbage = Encoding.UTF8.GetBytes("THIS IS NOT JSON-RPC\r\n");
            await stdin.WriteAsync(garbage, ct);
            await stdin.FlushAsync(ct);
            var afterGarbage = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["target"] = target, ["dryRun"] = true, ["sql"] = "SELECT 2" },
                cancellationToken: ct);
            AssertValidateSuccess(afterGarbage, "sqlharness_query");

            // Unknown tool is a protocol error, not a process failure.
            await Assert.ThrowsAsync<McpProtocolException>(async () => await client.CallToolAsync(
                "sqlharness_nope",
                new Dictionary<string, object?>(),
                cancellationToken: ct));
            Assert.False(child.Process.HasExited, "The published server died after an unknown tool call.");
            var afterUnknown = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["target"] = target, ["dryRun"] = true, ["sql"] = "SELECT 3" },
                cancellationToken: ct);
            AssertValidateSuccess(afterUnknown, "sqlharness_query");

            child.Process.StandardInput.Close();
            await child.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            await client.DisposeAsync();
            Assert.Equal(0, child.Process.ExitCode);

            // Drain what the SDK client never read (shutdown-phase bytes)
            // before judging purity: the child has exited, so EOF is
            // guaranteed and the budget only bounds a stuck pipe.
            await child.StdoutTee.DrainRemainingAsync(TimeSpan.FromSeconds(10), ct);
            McpStdioProcessHarness.AssertStdoutIsPureProtocol(child.StdoutTee.Recorded);

            var stderr = await child.Stderr.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.DoesNotContain("mcp-unreachable.invalid", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("mcp-stdio-db", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("tenant=stdio", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("password", stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (child is not null && !child.Process.HasExited)
            {
                try
                {
                    child.Process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                child.Process.WaitForExit(10_000);
            }

            child?.Process.Dispose();
            if (home is not null)
                McpStdioProcessHarness.DeleteHome(home);
        }
    }

    /// <summary>
    /// 001/T3 normal EOF: immediate stdin EOF (no handshake, no frames)
    /// exits 0 and writes zero stdout bytes — there are no lifecycle lines
    /// on stdout; start/end diagnostics go to stderr only.
    /// </summary>
    [Fact]
    public async Task Inprocess_host_returns_zero_on_immediate_eof_without_stdout_bytes()
    {
        using var cts = new CancellationTokenSource(SeamBudget);
        var ct = cts.Token;
        using var output = new MemoryStream();
        var log = new StringWriter();

        Task<int> hostTask = McpHost.RunAsync(
            new McpServerOptions { Targets = ["test/mcp-t3"] },
            new MemoryStream(),
            output,
            log,
            SeamProfiles,
            ct);

        var exitCode = await hostTask.WaitAsync(SeamBudget, ct);
        Assert.True(exitCode == (int)SqlHarnessExitCode.Success, $"Host exited {exitCode}. {log}");
        Assert.Equal(0, output.Length);
    }

    /// <summary>
    /// 001/T3 cancellation: an already-cancelled host token exits 0 without
    /// writing stdout bytes and without throwing out of the host.
    /// </summary>
    [Fact]
    public async Task Inprocess_host_returns_zero_on_precancelled_token_without_stdout_bytes()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var output = new MemoryStream();
        var log = new StringWriter();

        Task<int> hostTask = McpHost.RunAsync(
            new McpServerOptions { Targets = ["test/mcp-t3"] },
            new MemoryStream(),
            output,
            log,
            SeamProfiles,
            cts.Token);

        Assert.Equal((int)SqlHarnessExitCode.Success, await hostTask.WaitAsync(SeamBudget));
        Assert.Equal(0, output.Length);
    }
}

/// <summary>
/// A same-shape smoke for a foreign RID. It runs only on a native runner of
/// that RID; anywhere else it reports Skip (never Pass), so a foreign binary
/// is never claimed working without native execution.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NativeRidFactAttribute : FactAttribute
{
    public NativeRidFactAttribute(string rid)
    {
        if (!string.Equals(rid, McpStdioProcessHarness.CurrentRid, StringComparison.OrdinalIgnoreCase))
            Skip = $"Requires a native {rid} runner (this host is {McpStdioProcessHarness.CurrentRid}).";
    }
}

/// <summary>
/// Opt-in live scenarios against disposable databases of both engines. Each
/// case needs an explicit JSON profile object and never reads user profiles:
/// SQL Server via <c>SQLHARNESS_MCP_LIVE_SQLSERVER_JSON</c>, PostgreSQL via
/// <c>SQLHARNESS_MCP_LIVE_POSTGRES_JSON</c>, e.g.
/// <c>{"server":".","database":"mcp_probe","auth":"integrated"}</c>. Without
/// the variable the case skips. A SQL-auth profile may name its secret only
/// through <c>passwordEnvVar</c>; values never enter reports.
/// </summary>
[Collection("McpStdioProcess")]
public sealed class McpStdioLiveTests
{
    private static readonly TimeSpan LiveBudget = TimeSpan.FromMinutes(10);

    [McpLiveSqlServerFact]
    public async Task Live_sqlserver_stdio_drive() =>
        await RunLiveAsync(McpLiveSqlServerFactAttribute.Variable, "sqlserver");

    [McpLivePostgresFact]
    public async Task Live_postgres_stdio_drive() =>
        await RunLiveAsync(McpLivePostgresFactAttribute.Variable, "postgres");

    internal static async Task RunLiveAsync(string variable, string engine)
    {
        using var cts = new CancellationTokenSource(LiveBudget);
        var ct = cts.Token;
        const string target = "test/mcp-live";
        var profileJson = Environment.GetEnvironmentVariable(variable)
            ?? throw new InvalidOperationException($"{variable} is not configured.");
        using var profile = JsonDocument.Parse(profileJson);
        Assert.Equal(JsonValueKind.Object, profile.RootElement.ValueKind);

        string? exe = null;
        string? home = null;
        McpStdioProcessHarness.StdioChild? child = null;
        try
        {
            home = McpStdioProcessHarness.CreateSyntheticHome(
                target, "{\"" + target + "\": " + profileJson + "}");
            exe = await McpStdioProcessHarness.PublishAsync(McpStdioProcessHarness.CurrentRid, ct);
            child = McpStdioProcessHarness.StartServer(exe, home, "mcp serve --targets " + target);
            var stdin = child.Process.StandardInput.BaseStream;
            await using var client = await McpStdioProcessHarness.ConnectAsync(child, stdin, ct);
            Assert.Equal(McpStdioProcessHarness.DefaultProtocolVersion, client.NegotiatedProtocolVersion);

            var query = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["target"] = target, ["sql"] = "SELECT 1 AS probe" },
                cancellationToken: ct);
            Assert.False(query.IsError == true, McpStdioProcessHarness.Envelope(query).ToString());

            var measure = await client.CallToolAsync(
                "sqlharness_measure",
                new Dictionary<string, object?>
                {
                    ["target"] = target,
                    ["query"] = new Dictionary<string, object?> { ["sql"] = "SELECT 1 AS probe" },
                    ["repeat"] = 2,
                },
                cancellationToken: ct);
            Assert.False(measure.IsError == true, McpStdioProcessHarness.Envelope(measure).ToString());

            var compare = await client.CallToolAsync(
                "sqlharness_compare",
                new Dictionary<string, object?>
                {
                    ["target"] = target,
                    ["baseline"] = new Dictionary<string, object?> { ["sql"] = "SELECT 1 AS probe" },
                    ["candidate"] = new Dictionary<string, object?> { ["sql"] = "SELECT 1 AS probe" },
                    ["repeat"] = 2,
                    ["compareResults"] = "multiset",
                },
                cancellationToken: ct);
            Assert.False(compare.IsError == true, McpStdioProcessHarness.Envelope(compare).ToString());

            // Persistent mutation is always off in MCP v1: the refusal must
            // arrive as a tool error and leave the process serving.
            var mutation = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["target"] = target, ["sql"] = "DELETE FROM dbo.McpLiveProbe" },
                cancellationToken: ct);
            Assert.True(mutation.IsError == true, "MCP must refuse the persistent mutation.");
            McpStdioProcessHarness.AssertMutationGateRefusal(McpStdioProcessHarness.Envelope(mutation));
            Assert.False(child.Process.HasExited, "The server died while refusing the mutation.");

            // Contrast on the same probe table: a read-only SELECT must not
            // take the mutation-gate path (a missing object and live rows
            // both differ from safety_rejected), so the refusal above cannot
            // pass for the wrong reason.
            var probeRead = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["target"] = target, ["sql"] = "SELECT * FROM dbo.McpLiveProbe" },
                cancellationToken: ct);
            var probeEnvelope = McpStdioProcessHarness.Envelope(probeRead);
            var probeCode = probeEnvelope.TryGetProperty("error", out var probeError) && probeError.ValueKind == JsonValueKind.Object
                ? probeError.GetProperty("code").GetString()
                : null;
            Assert.NotEqual("safety_rejected", probeCode);

            // Cancel a long watch, then prove cleanup: the server survives, the
            // next call succeeds, and EOF still shuts the process down.
            using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watch = client.CallToolAsync(
                "sqlharness_watch",
                new Dictionary<string, object?>
                {
                    ["target"] = target,
                    ["sql"] = "SELECT 1 AS probe",
                    ["untilUnchanged"] = 10_000,
                    ["interval"] = "1s",
                    ["maxDuration"] = "30m",
                },
                cancellationToken: watchCts.Token);
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            await watchCts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await watch);
            Assert.False(child.Process.HasExited, "The server died after watch cancellation.");

            var afterCancel = await client.CallToolAsync(
                "sqlharness_query",
                new Dictionary<string, object?> { ["target"] = target, ["dryRun"] = true, ["sql"] = "SELECT 1" },
                cancellationToken: ct);
            Assert.False(afterCancel.IsError == true, McpStdioProcessHarness.Envelope(afterCancel).ToString());

            await client.DisposeAsync();
            child.Process.StandardInput.Close();
            Assert.True(child.Process.WaitForExit(30_000), $"The {engine} live server did not exit after stdin EOF.");
            Assert.Equal(0, child.Process.ExitCode);
        }
        finally
        {
            if (child is not null && !child.Process.HasExited)
            {
                try
                {
                    child.Process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                child.Process.WaitForExit(10_000);
            }

            child?.Process.Dispose();
            if (home is not null)
                McpStdioProcessHarness.DeleteHome(home);
        }
    }
}

/// <summary>
/// Offline proof for the I-2 oracle (FIX R1): the shared
/// <c>AssertMutationGateRefusal</c> helper passes on a genuine MCP v1
/// mutation-gate refusal produced end to end (the mapper pins
/// <c>AllowMutation: false</c>, the real Core module refuses before any
/// connection, the real adapter builds the envelope) over an unreachable
/// synthetic profile, so no database is needed; a missing-object style
/// envelope fails the same helper. The live drive inherits the helper.
/// </summary>
[Collection("McpStdioProcess")]
public sealed class McpMutationGateOracleTests
{
    private const string ProfileName = "test/mcp-gate-oracle/{tenant}";
    private const string Target = "test/mcp-gate-oracle/frozen";

    [Fact]
    public async Task Genuine_mutation_gate_refusal_passes_the_oracle_without_a_database()
    {
        var home = McpStdioProcessHarness.CreateSyntheticHome(
            ProfileName,
            """{"test/mcp-gate-oracle/{tenant}": {"server": "mcp-unreachable.invalid", "database": "mcp-gate-oracle-db", "vars": {"tenant": "^frozen$"}, "auth": "integrated"}}""");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var profiles = ProfileStore.Load(Path.Combine(home, "targets.json"));
            var scope = McpTest.Scope(
                new McpServerOptions
                {
                    Targets = [Target],
                },
                profiles);
            var handlers = McpTest.Handlers(scope, McpTest.Module(scope));
            var mutation = await handlers.QueryAsync(null!, Target, "DELETE FROM dbo.McpLiveProbe", ct: cts.Token);
            Assert.True(mutation.IsError == true, McpStdioProcessHarness.Envelope(mutation).ToString());
            McpStdioProcessHarness.AssertMutationGateRefusal(McpStdioProcessHarness.Envelope(mutation));
        }
        finally
        {
            McpStdioProcessHarness.DeleteHome(home);
        }
    }

    [Fact]
    public void Missing_object_style_envelope_fails_the_oracle()
    {
        var outcome = new SqlHarnessOutcome(
            SqlHarnessExitCode.SqlExecution,
            null,
            "Invalid object name 'dbo.McpLiveProbe'.");
        var result = McpResultAdapter.Adapt(outcome, "sqlharness_query");
        Assert.True(result.IsError == true);
        var envelope = McpStdioProcessHarness.Envelope(result);
        Assert.Equal("sql_execution_failed", envelope.GetProperty("error").GetProperty("code").GetString());
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            McpStdioProcessHarness.AssertMutationGateRefusal(envelope));
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class McpLiveSqlServerFactAttribute : FactAttribute
{
    internal const string Variable = "SQLHARNESS_MCP_LIVE_SQLSERVER_JSON";

    public McpLiveSqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"{Variable} is not configured. Point it at a disposable SQL Server profile object; user profiles are never used.";
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class McpLivePostgresFactAttribute : FactAttribute
{
    internal const string Variable = "SQLHARNESS_MCP_LIVE_POSTGRES_JSON";

    public McpLivePostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"{Variable} is not configured. Point it at a disposable PostgreSQL profile object; user profiles are never used.";
    }
}