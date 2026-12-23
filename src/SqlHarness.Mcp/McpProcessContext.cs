using System.Collections.Concurrent;

using SqlHarness.Core;
using SqlHarness.Core.Auth;
using SqlHarness.Core.Targets;

namespace SqlHarness.Mcp;

/// <summary>One consistent version of the operator files, limited to the targets this process exposes.</summary>
public sealed record McpPolicy(
    IReadOnlyDictionary<string, TargetProfile> Profiles,
    IReadOnlyDictionary<string, TargetProfile> Exposed,
    SqlHarnessConfig Config);

/// <summary>
/// State shared by all MCP requests. Frozen at startup: the target allowlist, input roots, process
/// limits and the settings that shape the tool list. Read again for each call: targets.json and
/// config.json, where unreadable content refuses the call. An address keeps the server, database,
/// authentication and mutation writer of its first use until the client reconnects.
/// </summary>
public sealed class McpProcessContext
{
    private readonly record struct TargetIdentity(
        string Server, string Database, TargetPlatform Platform, AuthSpec Auth, PostgresTransport? Transport, MutationWriter? Writer);

    private readonly IReadOnlyList<TargetGlob> _targets;
    private readonly Func<IReadOnlyDictionary<string, TargetProfile>> _loadProfiles;
    private readonly Func<SqlHarnessConfigLoadResult> _loadConfig;
    private readonly Func<bool> _dashboardReachability;
    private readonly ConcurrentDictionary<string, TargetIdentity> _used = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _secrets = new(StringComparer.Ordinal);
    private Func<ISqlHarnessModule, ISqlHarnessModule> _decorator = static module => module;

    private McpProcessContext(
        McpServerOptions options,
        IReadOnlyList<TargetGlob> targets,
        SqlHarnessConfig config,
        Func<IReadOnlyDictionary<string, TargetProfile>> loadProfiles,
        Func<SqlHarnessConfigLoadResult> loadConfig,
        Func<bool> dashboardReachability)
    {
        ConfigurationRef = "cfg_" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        MutationSessionKey = "mcp:" + Guid.NewGuid().ToString("N");
        _targets = targets;
        MaxResultBytes = options.MaxResultBytes;
        MaxOperationSeconds = options.MaxOperationSeconds;
        MaxQueryTimeoutSeconds = options.EffectiveMaxQueryTimeoutSeconds;
        StartupConfig = config;
        _loadProfiles = loadProfiles;
        _loadConfig = loadConfig;
        _dashboardReachability = dashboardReachability;
    }

    /// <summary>
    /// Opaque random identity of this process. Not derived from configuration content; not authorization.
    /// </summary>
    public string ConfigurationRef { get; }

    /// <summary>Stable caller identity for mutation deduplication within this MCP process.</summary>
    public string MutationSessionKey { get; }

    /// <summary>Frozen allowlist, as the operator wrote it.</summary>
    public IReadOnlyList<string> TargetPatterns => _targets.Select(target => target.Text).ToArray();

    public IReadOnlyList<string> InputRoots { get; private set; } = [];
    public int MaxResultBytes { get; }
    public int MaxOperationSeconds { get; }
    public int MaxQueryTimeoutSeconds { get; }

    /// <summary>Settings read at startup. Tool schemas and the activity journal depend on them, so they stay fixed.</summary>
    public SqlHarnessConfig StartupConfig { get; }

    public CompareConfig CompareConfig => StartupConfig.Compare;
    public bool OperationAnnotations => StartupConfig.Journal.OperationAnnotations;
    public bool IsDashboardReachable() => _dashboardReachability();

    /// <summary>
    /// Password values of every exposed target seen so far. It only grows: a password replaced in
    /// targets.json can still appear in a late error.
    /// </summary>
    public IReadOnlyList<string> KnownSecrets => _secrets.Keys.ToArray();

    /// <summary>
    /// Validates the options against the current targets. A pattern that reaches no target is a
    /// startup error, so a typo cannot silently expose nothing.
    /// </summary>
    public static McpProcessContext Create(
        McpServerOptions options,
        Func<IReadOnlyDictionary<string, TargetProfile>> loadProfiles,
        SqlHarnessConfig? config = null,
        Func<SqlHarnessConfigLoadResult>? loadConfig = null,
        Func<bool>? dashboardReachability = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loadProfiles);
        var startup = config ?? SqlHarnessConfig.Default;
        if (startup.Journal.OperationAnnotations && !startup.Journal.Enabled)
            throw new McpStartupException("Operation annotations require the activity journal to be enabled.");
        var context = new McpProcessContext(
            options,
            ParseTargets(options.Targets),
            startup,
            loadProfiles,
            loadConfig ?? (() => new SqlHarnessConfigLoadResult(startup, SqlHarnessConfigStatus.Valid, null)),
            dashboardReachability ?? (static () => false));

        IReadOnlyDictionary<string, TargetProfile> profiles;
        try
        {
            profiles = context.LoadProfiles();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new McpStartupException(
                exception is SqlHarnessSafetyException ? exception.Message : "The targets file is unavailable.", exception);
        }
        foreach (var target in context._targets)
            if (!profiles.Any(entry => target.Overlaps(entry.Key, entry.Value.Vars)))
                throw new McpStartupException($"Target pattern '{target.Text}' matches no configured target.");
        try
        {
            context.InputRoots = McpScope.ValidateOptions(options);
        }
        catch (McpStartupException exception)
        {
            // The message names the rejected path, which can contain a target's password.
            throw new McpStartupException(SecretRedactor.Redact(exception.Message, context.KnownSecrets));
        }
        return context;
    }

    /// <summary>Reads the operator files for one call. Unreadable content refuses the call and never falls back.</summary>
    public McpPolicy LoadPolicy()
    {
        IReadOnlyDictionary<string, TargetProfile> profiles;
        try
        {
            profiles = LoadProfiles();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var message = exception is SqlHarnessSafetyException ? exception.Message : "The targets file is unavailable.";
            throw Refused("targets_invalid", message, "The operator must fix targets.json. No reconnect is needed afterwards.");
        }
        var config = _loadConfig();
        if (config.Status == SqlHarnessConfigStatus.Invalid)
            throw Refused("config_invalid", "The SQLHarness config.json is invalid, so no target can be used.",
                "The operator must fix config.json. No reconnect is needed afterwards.");
        return new McpPolicy(profiles, Exposed(profiles), config.Config);
    }

    /// <summary>Resolves the target of one call against the current operator files.</summary>
    public McpScope ResolveScope(string? address)
    {
        var policy = LoadPolicy();
        SqlTargetRequest request;
        ResolvedTarget target;
        try
        {
            // A target outside the allowlist gets the same answer as one that does not exist.
            if (!TargetAddress.IsWellFormed(address) || !_targets.Any(pattern => pattern.Matches(address!)))
                throw new UnknownTargetException(TargetAddress.UnknownMessage(address, policy.Exposed.Keys));
            request = new SqlTargetRequest(address, new Dictionary<string, string>());
            if (!TargetAddress.TryMatch(address!, policy.Profiles.Keys, out var template, out var vars))
                throw new UnknownTargetException(TargetAddress.UnknownMessage(address, policy.Exposed.Keys));
            request = request with { Profile = template, Vars = vars };
            target = TargetResolver.Resolve(request, policy.Profiles);
        }
        catch (DescribedSafetyException exception)
        {
            throw Refused(exception.Code, exception.Message, exception.Hint);
        }
        catch (SqlHarnessSafetyException exception)
        {
            throw Refused("invalid_target", exception.Message, null);
        }

        var identity = new TargetIdentity(target.Server, target.Database, target.Platform, target.Auth, target.Transport,
            policy.Profiles[request.Profile!].Mutations?.Writer);
        if (_used.GetOrAdd(target.Address!, identity) != identity)
            throw new McpTargetException(
                new SqlHarnessError("target_changed", "validation",
                    $"The server, database, authentication or mutation writer behind target '{target.Address}' changed during this session.",
                    "Stop and tell the user. The target works again after the MCP client reconnects."),
                SqlHarnessTargetEcho.From(target));
        return new McpScope(request, target, policy.Profiles, policy.Config, InputRoots, MaxOperationSeconds, MaxQueryTimeoutSeconds);
    }

    /// <summary>Installs the host's module decorator (activity journal); call before wiring tools.</summary>
    public void DecorateModules(Func<ISqlHarnessModule, ISqlHarnessModule> decorator) =>
        _decorator = decorator ?? throw new ArgumentNullException(nameof(decorator));

    /// <summary>Core composition for one call. Construction opens no connection and performs no authentication.</summary>
    public ISqlHarnessModule CreateModule(McpScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return _decorator(new SqlHarnessModule(() => scope.Profiles, CompareConfig, scope.Config.Connection, MaxQueryTimeoutSeconds)
        {
            LoadConcurrency = () => scope.Config.Concurrency,
        });
    }

    /// <summary>Composition for target-free tools; it performs no connection.</summary>
    public ISqlHarnessModule CreateModule() =>
        _decorator(new SqlHarnessModule(static () => new Dictionary<string, TargetProfile>(), CompareConfig));

    private IReadOnlyDictionary<string, TargetProfile> LoadProfiles()
    {
        var profiles = _loadProfiles() ?? throw new InvalidOperationException("The profile loader returned nothing.");
        foreach (var profile in Exposed(profiles).Values)
            foreach (var variable in new[] { profile.PasswordEnvVar, profile.Mutations?.Writer?.PasswordEnvVar })
                if (!string.IsNullOrWhiteSpace(variable) && Environment.GetEnvironmentVariable(variable) is { Length: > 0 } password)
                    _secrets.TryAdd(password, 0);
        return profiles;
    }

    private IReadOnlyDictionary<string, TargetProfile> Exposed(IReadOnlyDictionary<string, TargetProfile> profiles) =>
        profiles.Where(entry => _targets.Any(target => target.Overlaps(entry.Key, entry.Value.Vars)))
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    private McpTargetException Refused(string code, string message, string? hint) =>
        new(new SqlHarnessError(code, "validation", SecretRedactor.Redact(message, KnownSecrets), hint));

    private static IReadOnlyList<TargetGlob> ParseTargets(IReadOnlyList<string>? targets)
    {
        if (targets is null || targets.Count == 0)
            throw new McpStartupException("At least one --targets address or glob is required, for example --targets \"uat/**\".");
        try
        {
            return targets.Distinct(StringComparer.Ordinal).Select(TargetGlob.Parse).ToArray();
        }
        catch (SqlHarnessSafetyException exception)
        {
            throw new McpStartupException(exception.Message, exception);
        }
    }
}