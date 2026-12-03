using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using SqlHarness.Core;
using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;

namespace SqlHarness.Mcp;

/// <summary>
/// Local stdio host for one profile-scoped MCP server process (spec
/// section 2): stdout carries only protocol frames, while operator diagnostics go to
/// stderr with resolved credential redaction. T2 starts
/// the transport with a frozen scope and clean shutdown; the explicit T3
/// tool catalog registers exactly 9 tools on the frozen scope.
/// </summary>
public static class McpHost
{
    public const string ServerName = "sqlharness-mcp";

    /// <summary>Tested revisions SQLHarness offers, newest last.</summary>
    public static readonly IReadOnlyList<string> SupportedProtocolVersions = ["2025-06-18", "2025-11-25", "2026-07-28"];

    /// <summary>Offered revisions that use the initialize handshake.</summary>
    public static readonly IReadOnlyList<string> HandshakeProtocolVersions = ["2025-06-18", "2025-11-25"];

    /// <summary>Answer to an initialize for a revision SQLHarness does not offer.</summary>
    public const string FallbackProtocolVersion = "2025-11-25";

    public static readonly string ServerVersion =
        typeof(McpHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>
    /// SDK server options shared by the host and protocol tests. Historical
    /// initialize revisions are normalized by the transport input wrapper before
    /// SDK parsing. Tool-call identity is recorded from the request-scoped server.
    /// </summary>
    public static ModelContextProtocol.Server.McpServerOptions CreateServerOptions(McpClientIdentity? identity = null)
    {
        var options = new ModelContextProtocol.Server.McpServerOptions
        {
            ServerInfo = new ModelContextProtocol.Protocol.Implementation
            {
                Name = ServerName,
                Version = ServerVersion,
            },
            ProtocolVersion = null,
        };
        if (identity is not null)
        {
            options.Filters.Request.CallToolFilters.Add(next => (context, ct) =>
            {
                identity.Record(context.Server?.ClientInfo);
                identity.RecordProtocolVersion(context.Server?.NegotiatedProtocolVersion);
                return next(context, ct);
            });
        }
        return options;
    }

    /// <summary>
    /// Serves the frozen startup scope over process stdio.
    /// Returns 0 on clean shutdown (EOF/cancellation), 2 on startup
    /// validation failure, 1 on an unexpected transport failure.
    /// Startup errors go to stderr and never echo values or secrets.
    /// </summary>
    public static Task<int> RunAsync(McpServerOptions options, CancellationToken ct = default) =>
        RunAsync(
            options,
            Console.OpenStandardInput(),
            Console.OpenStandardOutput(),
            Console.Error,
            () => ProfileStore.Load(),
            ct);

    /// <summary>
    /// Hosting seam for embedding and tests: the same startup path with
    /// explicit streams, log writer, and profile loader. <paramref name="started"/>
    /// runs once, only after startup validation succeeded and before the
    /// transport starts, with the loaded config; it must not write to stdout,
    /// and an exception from it is swallowed so it never fails the server.
    /// </summary>
    public static async Task<int> RunAsync(
        McpServerOptions options,
        Stream input,
        Stream output,
        TextWriter log,
        Func<IReadOnlyDictionary<string, TargetProfile>> loadProfiles,
        CancellationToken ct = default,
        Action<SqlHarnessConfig>? started = null,
        IMutationBrokerClient? mutationBroker = null,
        string? mutationSessionKey = null,
        Func<bool>? dashboardReachability = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(loadProfiles);

        // SDK events can arrive from several transport and handler tasks. The
        // caller may supply a StringWriter, whose StringBuilder is not safe for
        // concurrent writes.
        log = TextWriter.Synchronized(log);

        McpProcessContext process;
        var config = SqlHarnessConfigLoader.Load();
        IReadOnlyList<string> knownSecrets = Array.Empty<string>();
        try
        {
            var profiles = loadProfiles();
            knownSecrets = ResolveKnownSecrets(options, profiles);
            process = McpProcessContext.Create(options, () => profiles, config.Config.Compare, config.Config, dashboardReachability);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Pre-handshake failures are useful to the operator. Keep them on
            // stderr and redact the password values held by the selected profile(s).
            log.WriteLine($"sqlharness-mcp: {SecretRedactor.Redact(exception, knownSecrets)}");
            return (int)SqlHarnessExitCode.Safety;
        }

        // Composition reads only the frozen profile snapshot and opens no
        // database connection.

        var loggerFactory = new McpStderrLoggerFactory(log, knownSecrets);
        var clientIdentity = new McpClientIdentity();
        var serverOptions = CreateServerOptions(clientIdentity);
        // Explicit EOF binding (T5 fix R1): the SDK does not propagate stdin
        // EOF to in-flight handler tokens, so the host watches the
        // transport's own reads and folds EOF into the shutdown token every
        // handler already observes. No thread, no polling.
        using var eofShutdown = new CancellationTokenSource();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, eofShutdown.Token);
        using var eofInput = new EofShutdownInput(input, eofShutdown);
        using var guardedInput = process.RequestScope ? new McpDuplicateJsonFieldGuardInput(eofInput) : null;
        using var rewrittenInput = new McpProtocolVersionRewriteInput((Stream?)guardedInput ?? eofInput);
        // Activity journal: content-free stderr diagnostics only; stdout stays protocol-only.
        if (config.Warning is not null)
            log.WriteLine(config.Warning);
        var journal = new Lazy<IActivityJournal>(
            () => ActivityJournal.Open(config.Config.Journal, log),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var sessionKey = mutationSessionKey ?? process.MutationSessionKey;
        var mcpMode = process.RequestScope ? "request" : "fixed";
        ModelContextProtocol.Server.McpServer? running = null;
        // The session key stays fixed for this serve process, while client info can first
        // arrive on a later request (2026-07-28 has no initialize handshake).
        // Resolve each journaled call so ActivityJournal can fill its first non-null fields.
        // Process facts do not change during a serve process, so the tree is walked once.
        var processIdentity = new Lazy<SessionIdentity>(
            () => SessionIdentities.Mcp(ProcessInfo.Current, sessionKey, null, null, mcpMode),
            LazyThreadSafetyMode.ExecutionAndPublication);
        Func<SessionIdentity> identity = () => SessionIdentities.WithMcpClient(
                processIdentity.Value,
                clientIdentity.Name ?? running?.ClientInfo?.Name,
                clientIdentity.Version ?? running?.ClientInfo?.Version,
                clientIdentity.Title ?? running?.ClientInfo?.Title)
            with
        { ProtocolVersion = clientIdentity.ProtocolVersion ?? running?.NegotiatedProtocolVersion };
        // Handshake revisions only: 2026-07-28 has no initialized notification, and its
        // request-scoped roots/list answers only while the tool call awaits it, so roots
        // stay NULL there rather than blocking a call.
#pragma warning disable MCP9005 // Roots is deprecated as of 2026-07-28; handshake revisions still use it.
        var roots = new McpRootsTracker(log, lifetime.Token);
        void RefreshRoots(bool listChanged)
        {
            // Roots are recorded only; they never widen --input-root.
            var server = running;
            var capability = server?.ClientCapabilities?.Roots;
            if (server is null || capability is null || (listChanged && capability.ListChanged != true))
                return;
            _ = roots.Refresh(token => server.RequestRootsAsync(new ModelContextProtocol.Protocol.ListRootsRequestParams(), token));
        }

        serverOptions.Handlers ??= new ModelContextProtocol.Server.McpServerHandlers();
        serverOptions.Handlers.NotificationHandlers =
        [
            new(ModelContextProtocol.Protocol.NotificationMethods.InitializedNotification,
                (_, _) => { RefreshRoots(listChanged: false); return ValueTask.CompletedTask; }),
            new(ModelContextProtocol.Protocol.NotificationMethods.RootsListChangedNotification,
                (_, _) => { RefreshRoots(listChanged: true); return ValueTask.CompletedTask; }),
        ];
#pragma warning restore MCP9005
        process.DecorateModules(module => new JournalingModule(
            module,
            () => journal.Value,
            identity,
            McpCallRegistry.Classify,
            () => roots.Current,
            McpCallRegistry.Metadata,
            config.Config.Diagnostics));
        var continuations = new Tools.McpMutationContinuations();
        Tools.McpToolCatalog.Wire(serverOptions, process, hostShutdown: lifetime.Token,
            mutationBroker: mutationBroker, mutationSessionKey: sessionKey, continuations: continuations, diagnosticLog: log);
        try
        {
            started?.Invoke(config.Config);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Startup side effects (dashboard autostart, retention) are best-effort.
        }

        try
        {
            // Tools come only from the explicit catalog wired above.
            await using var server = ModelContextProtocol.Server.McpServer.Create(
                new ModelContextProtocol.Server.StreamServerTransport(rewrittenInput, output, ServerName, loggerFactory),
                serverOptions,
                loggerFactory,
                serviceProvider: null);
            running = server;
            await server.RunAsync(lifetime.Token);
            return (int)SqlHarnessExitCode.Success;
        }
        catch (OperationCanceledException)
        {
            return (int)SqlHarnessExitCode.Success;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            log.WriteLine($"sqlharness-mcp: {SecretRedactor.Redact(exception, knownSecrets)}");
            return 1;
        }
        finally
        {
            continuations.Close();
            await lifetime.CancelAsync();
            if (!await continuations.DrainAsync(TimeSpan.FromSeconds(5)))
                log.WriteLine("sqlharness-mcp: pending approval cancellation did not finish before shutdown.");
        }
    }

    private static IReadOnlyList<string> ResolveKnownSecrets(
        McpServerOptions options,
        IReadOnlyDictionary<string, TargetProfile> profiles)
    {
        var selectedProfiles = options.RequestScope
            ? options.AllowedProfiles ?? Array.Empty<string>()
            : string.IsNullOrWhiteSpace(options.Profile) ? Array.Empty<string>() : [options.Profile];
        var knownSecrets = new List<string>();
        foreach (var name in selectedProfiles)
        {
            if (name is null || !profiles.TryGetValue(name, out var profile) || profile is null ||
                string.IsNullOrWhiteSpace(profile.PasswordEnvVar))
                continue;

            if (Environment.GetEnvironmentVariable(profile.PasswordEnvVar) is { Length: > 0 } password)
                knownSecrets.Add(password);
        }
        return knownSecrets;
    }

    internal sealed class McpStderrLoggerFactory(TextWriter writer, IReadOnlyList<string> knownSecrets) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }

        public ILogger CreateLogger(string categoryName) => new McpStderrLogger(writer, categoryName, knownSecrets);

        public void Dispose() { }

        internal sealed class McpStderrLogger(TextWriter writer, string category, IReadOnlyList<string> knownSecrets) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            // Noise reduction only: SDK Trace/Debug/Information events fill
            // client logs but do not help the operator diagnose this process.
            public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Warning or LogLevel.Error or LogLevel.Critical;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                    return;

                var message = SecretRedactor.Redact(formatter(state, exception), knownSecrets);
                writer.WriteLine($"sqlharness-mcp[{category}]: {logLevel} (event {eventId.Id}) {message}");
                if (exception is not null)
                    writer.WriteLine($"sqlharness-mcp[{category}]: {SecretRedactor.Redact(exception, knownSecrets)}");
            }
        }
    }
}