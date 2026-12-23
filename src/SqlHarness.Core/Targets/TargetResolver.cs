using System.Text.RegularExpressions;

using SqlHarness.Core.Auth;
using SqlHarness.Core.Postgres;

namespace SqlHarness.Core.Targets;

public enum PostgresSslMode
{
    VerifyFull,
    VerifyCa,
    Require,
    Disable,
}

public sealed record PostgresTransport(PostgresSslMode Mode, string? RootCertificate);

public sealed record ResolvedTarget(
    string Server,
    string Database,
    AuthSpec Auth,
    string Mode,
    SqlEngine Engine = SqlEngine.SqlServer,
    PostgresTransport? Transport = null)
{
    private readonly TargetPlatform? _platform;

    /// <summary>Configured platform; without one it follows the engine and the Fabric hostname.</summary>
    public TargetPlatform Platform
    {
        get => _platform ?? FabricEndpoint.PlatformOf(Engine, Server);
        init => _platform = value;
    }

    /// <summary>Canonical address; null for a direct target.</summary>
    public string? Address { get; init; }
    public string? Environment { get; init; }
    public TargetProtection Protection { get; init; }
    public EffectiveTargetPolicy? Policy { get; init; }
    public string? Connection { get; init; }
}

/// <summary>The address names no configured target. The message suggests only same-environment matches.</summary>
internal sealed class UnknownTargetException(string message) : DescribedSafetyException(
    "unknown_target", message, "Use an exact address from the target list. Never switch to another environment without the user's request.");

public static class TargetResolver
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex Placeholder = new("\\{[^{}]+\\}", RegexOptions.CultureInvariant, RegexTimeout);

    public static ResolvedTarget Resolve(
        SqlTargetRequest request,
        IReadOnlyDictionary<string, TargetProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(profiles);

        if (request.Vars is null)
            throw new SqlHarnessSafetyException("Target vars cannot be null.");

        var hasProfile = !string.IsNullOrWhiteSpace(request.Profile);
        if (hasProfile && (request.UnsafeDirect || request.HasSuppliedDirectOption))
            throw new SqlHarnessSafetyException("A target address cannot be combined with direct target options.");

        if (hasProfile)
            return ResolveProfile(request, profiles);

        if (!request.UnsafeDirect)
        {
            if (request.HasSuppliedDirectOption)
                throw new SqlHarnessSafetyException("Direct target options require --unsafe-direct.");
            throw new SqlHarnessSafetyException("A target address or an --unsafe-direct target is required.");
        }

        return ResolveDirect(request);
    }

    internal static Regex CompileVariableRule(string pattern)
    {
        var anchored = pattern.StartsWith('^') && pattern.EndsWith('$') ? pattern : $"^(?:{pattern})$";
        return new Regex(anchored, RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
    }

    /// <summary>True when the rule accepts the whole value; an unusable rule accepts nothing.</summary>
    internal static bool VariableMatches(string rule, string value)
    {
        try
        {
            var match = CompileVariableRule(rule).Match(value);
            return match.Success && match.Index == 0 && match.Length == value.Length;
        }
        catch (Exception exception) when (exception is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Turns a canonical address into its template and variable values, the form the journal and the
    /// dashboard aggregate by. A request that already names a template, and a direct one, is unchanged.
    /// </summary>
    public static SqlTargetRequest Bind(SqlTargetRequest request, IReadOnlyDictionary<string, TargetProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(profiles);
        if (string.IsNullOrWhiteSpace(request.Profile) || profiles.ContainsKey(request.Profile))
            return request;
        if (request.Vars is { Count: > 0 } || !TargetAddress.TryMatch(request.Profile, profiles.Keys, out var template, out var vars))
            throw new UnknownTargetException(TargetAddress.UnknownMessage(request.Profile, profiles.Keys));
        return request with { Profile = template, Vars = vars };
    }

    internal static bool HasUnresolvedPlaceholder(string database) => Placeholder.IsMatch(database);

    private static ResolvedTarget ResolveProfile(
        SqlTargetRequest request,
        IReadOnlyDictionary<string, TargetProfile> profiles)
    {
        request = Bind(request, profiles);
        var profile = profiles[request.Profile!];
        var address = TargetAddress.Format(request.Profile!, request.Vars);

        var missing = profile.Vars.Keys.Where(key => !request.Vars.ContainsKey(key)).ToArray();
        if (missing.Length != 0)
            throw new SqlHarnessSafetyException($"Target '{request.Profile}' needs a value for: {string.Join(", ", missing)}.");

        var extra = request.Vars.Keys.Where(key => !profile.Vars.ContainsKey(key)).ToArray();
        if (extra.Length != 0)
            throw new SqlHarnessSafetyException("Target variables that are not in the address are not allowed.");

        var database = profile.Database;
        foreach (var (name, pattern) in profile.Vars)
        {
            if (pattern is null)
                throw new SqlHarnessSafetyException($"Target variable '{name}' has an invalid validation regex.");
            if (request.Vars[name] is null)
                throw new SqlHarnessSafetyException($"Target variable '{name}' cannot be null.");

            Regex validator;
            try
            {
                validator = CompileVariableRule(pattern);
            }
            catch (ArgumentException)
            {
                throw new SqlHarnessSafetyException($"Target variable '{name}' has an invalid validation regex.");
            }

            try
            {
                var match = validator.Match(request.Vars[name]);
                if (!match.Success || match.Index != 0 || match.Length != request.Vars[name].Length)
                    throw new SqlHarnessSafetyException($"Target variable '{name}' does not match its validation rule.");
            }
            catch (RegexMatchTimeoutException)
            {
                throw new SqlHarnessSafetyException($"Validation timed out for target variable '{name}'.");
            }

            database = database.Replace($"{{{name}}}", request.Vars[name], StringComparison.Ordinal);
        }

        // A value holding a separator would make two different targets share one address.
        if (request.Profile!.Contains('/') &&
            (request.Vars.Values.Any(value => value.Contains('/')) || !TargetAddress.IsWellFormed(address)))
            throw new SqlHarnessSafetyException("A target variable value is not valid in an address.");

        if (Placeholder.IsMatch(database))
            throw new SqlHarnessSafetyException("The database template contains an unresolved placeholder.");

        AuthSpec auth;
        try
        {
            auth = AuthSpec.Parse(
                profile.Auth,
                profile.SqlUser,
                profile.PasswordEnvVar,
                profile.TrustServerCertificate);
        }
        catch (SqlHarnessSafetyException)
        {
            var reason = profile.Auth switch
            {
                "azure-cli" or "ad-default" or "integrated" => "the authentication settings are incomplete",
                "sql" => "SQL authentication requires both a user and a password environment variable",
                _ => "the authentication strategy is unknown",
            };
            throw new SqlHarnessSafetyException($"Target '{address}' authentication settings are invalid: {reason}.");
        }

        var engine = SqlEngineNames.Parse(profile.Engine);
        if (engine == SqlEngine.Postgres && auth.Strategy != AuthStrategy.Sql)
            throw new SqlHarnessSafetyException("Postgres targets require sql authentication.");

        var transport = PostgresTransportPolicy.Resolve(
            engine, profile.TrustServerCertificate, profile.SslMode, profile.RootCertificate);
        return new ResolvedTarget(profile.Server, database, auth, "profile", engine, transport)
        {
            Platform = profile.Platform,
            Address = address,
            Environment = profile.Environment,
            Protection = profile.Protection,
            Policy = profile.Policy,
            Connection = profile.Connection,
        };
    }

    private static ResolvedTarget ResolveDirect(SqlTargetRequest request)
    {
        if (request.Vars.Count != 0)
            throw new SqlHarnessSafetyException("Direct mode does not accept vars.");
        if (string.IsNullOrWhiteSpace(request.Server))
            throw new SqlHarnessSafetyException("Direct mode requires --server.");
        if (string.IsNullOrWhiteSpace(request.Database))
            throw new SqlHarnessSafetyException("Direct mode requires --database.");
        if (string.IsNullOrWhiteSpace(request.Auth))
            throw new SqlHarnessSafetyException("Direct mode requires --auth.");

        var engine = SqlEngineNames.Parse(request.Engine);
        var auth = AuthSpec.Parse(
            request.Auth,
            request.SqlUser,
            request.PasswordEnvVar,
            request.TrustServerCertificate);
        if (engine == SqlEngine.Postgres && auth.Strategy != AuthStrategy.Sql)
            throw new SqlHarnessSafetyException("Postgres targets require sql authentication.");

        var transport = PostgresTransportPolicy.Resolve(
            engine, request.TrustServerCertificate, request.SslMode, request.RootCertificate);
        return new ResolvedTarget(
            request.Server,
            request.Database,
            auth,
            "direct",
            engine,
            transport);
    }
}