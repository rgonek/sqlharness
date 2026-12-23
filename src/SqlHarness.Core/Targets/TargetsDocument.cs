using System.Text.Json;
using System.Text.Json.Serialization;

using SqlHarness.Core.Mutations;
using SqlHarness.Core.Postgres;

namespace SqlHarness.Core.Targets;

public sealed record ConnectionDefinition(
    string Platform,
    string Server,
    string Auth,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SqlUser = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PasswordEnvVar = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool TrustServerCertificate = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SslMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RootCertificate = null);

public sealed record EnvironmentDefinition(
    string Protection,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TargetPolicy? Policy = null);

public sealed record TargetDefinition(
    string Connection,
    string Database,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Vars = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TargetPolicy? Policy = null);

/// <summary>
/// A targets.json rule violation. The message is written for the operator and holds only entry and
/// field names, so callers may show it. <see cref="Field"/> names the failing part of a target entry.
/// </summary>
internal sealed class TargetsFormatException(string message, string field = "$") : JsonException(message)
{
    internal string Field { get; } = field;
}

/// <summary>The targets.json document: connections, environments and targets keyed by address template.</summary>
public sealed record TargetsDocument(
    IReadOnlyDictionary<string, ConnectionDefinition>? Connections,
    IReadOnlyDictionary<string, EnvironmentDefinition>? Environments,
    IReadOnlyDictionary<string, TargetDefinition>? Targets)
{
    internal const string LegacyMessage =
        "The file uses the legacy profile format. Run `sqlharness targets migrate` to convert it.";

    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static TargetsDocument Parse(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        ProfileStore.RejectDuplicateProperties(document.RootElement);
        if (IsLegacy(document.RootElement))
            throw new TargetsFormatException(LegacyMessage);
        return document.RootElement.Deserialize<TargetsDocument>(Options)
            ?? throw new TargetsFormatException("The targets document is null.");
    }

    /// <summary>A legacy file maps profile names directly to objects that carry a server string.</summary>
    internal static bool IsLegacy(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Any(entry =>
            entry.Value.ValueKind == JsonValueKind.Object && entry.Value.EnumerateObject().Any(field =>
                field.Name.Equals("server", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.String));

    /// <summary>Validates every entry and merges each target with its connection and environment.</summary>
    internal IReadOnlyDictionary<string, TargetProfile> Compile()
    {
        foreach (var (name, connection) in Connections ?? new Dictionary<string, ConnectionDefinition>())
            ValidateConnection(name, connection);
        foreach (var (name, environment) in Environments ?? new Dictionary<string, EnvironmentDefinition>())
            ValidateEnvironment(name, environment);

        var compiled = new Dictionary<string, TargetProfile>(StringComparer.Ordinal);
        var shapes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (address, target) in Targets ?? new Dictionary<string, TargetDefinition>())
        {
            compiled[address] = CompileTarget(address, target);
            if (!shapes.Add(TargetAddress.ShapeOf(address)))
                throw new TargetsFormatException($"Target '{address}' has the same address shape as another target.");
        }
        return compiled;
    }

    internal TargetProfile CompileTarget(string address, TargetDefinition? target)
    {
        TargetsFormatException Invalid(string reason, string field) => new($"Target '{address}' {reason}.", field);

        if (TargetAddress.TemplateError(address) is { } addressError)
            throw Invalid(addressError, "address");
        if (target is null)
            throw Invalid("is empty", "$");
        var environmentName = TargetAddress.EnvironmentOf(address)!;
        if (Environments is null || !Environments.TryGetValue(environmentName, out var environment))
            throw Invalid("starts with an environment that is not defined in environments", "address");
        if (string.IsNullOrWhiteSpace(target.Connection) || Connections is null || !Connections.TryGetValue(target.Connection, out var connection))
            throw Invalid("references a connection that is not defined in connections", "connection");
        if (string.IsNullOrWhiteSpace(target.Database))
            throw Invalid("needs a database", "database");

        var vars = target.Vars ?? new Dictionary<string, string>();
        if (!TargetAddress.VariablesOf(address).ToHashSet(StringComparer.Ordinal).SetEquals(vars.Keys))
            throw Invalid("must define one vars rule for each variable in its address and no others", "vars");
        var database = target.Database;
        foreach (var (name, rule) in vars)
        {
            if (string.IsNullOrEmpty(rule))
                throw Invalid($"has no rule for variable '{name}'", "vars");
            try
            {
                _ = TargetResolver.CompileVariableRule(rule);
            }
            catch (ArgumentException)
            {
                throw Invalid($"has an invalid rule for variable '{name}'", "vars");
            }
            database = database.Replace($"{{{name}}}", string.Empty, StringComparison.Ordinal);
        }
        if (TargetResolver.HasUnresolvedPlaceholder(database))
            throw Invalid("uses a database variable that is not in its address", "database");
        ValidatePolicy(target.Policy, reason => Invalid(reason, "policy"));

        TargetPlatformNames.TryParse(connection.Platform, out var platform);
        if (platform == TargetPlatform.SqlServer)
            platform = FabricEndpoint.PlatformOf(SqlEngine.SqlServer, connection.Server);
        TargetProtectionNames.TryParse(environment.Protection, out var protection);
        var mutations = EffectiveTargetPolicy.MergeMutations(protection, environment.Policy?.Mutations, target.Policy?.Mutations);
        // Only the entry that turns writes on must name a writer; an environment default stays inert without one.
        if (target.Policy?.Mutations?.Mode is { } mode && !mode.Equals("never", StringComparison.OrdinalIgnoreCase) && mutations?.Writer is null)
            throw Invalid("allows mutations but has no mutations.writer", "policy");
        if (string.Equals(mutations?.Mode, "yolo", StringComparison.OrdinalIgnoreCase) &&
            MutationPolicyResolver.IsProtected(environmentName, protection) && !mutations!.AcknowledgeProductionYolo)
            throw Invalid("uses yolo in a protected environment and needs mutations.acknowledgeProductionYolo: true", "policy");

        return new TargetProfile(
            connection.Server, target.Database, vars, connection.Auth, connection.SqlUser, connection.PasswordEnvVar,
            connection.TrustServerCertificate, SqlEngineNames.Format(TargetPlatformNames.Engine(platform)),
            connection.SslMode, connection.RootCertificate, environmentName, mutations)
        {
            Platform = platform,
            Connection = target.Connection,
            Protection = protection,
            Policy = EffectiveTargetPolicy.Merge(platform, protection, environment.Policy, target.Policy),
        };
    }

    private static void ValidateConnection(string name, ConnectionDefinition? connection)
    {
        TargetsFormatException Invalid(string reason) => new($"Connection '{name}' {reason}.");

        // The name also becomes a slot file name.
        if (!TargetAddress.IsEnvironmentName(name))
            throw Invalid("needs a name of letters, digits, '.', '_' or '-'");
        if (connection is null || string.IsNullOrWhiteSpace(connection.Server) || string.IsNullOrWhiteSpace(connection.Auth))
            throw Invalid("needs platform, server and auth");
        if (!TargetPlatformNames.TryParse(connection.Platform, out var platform))
            throw Invalid("needs platform sqlserver, fabric or postgres");
        try
        {
            PostgresTransportPolicy.Resolve(
                TargetPlatformNames.Engine(platform), connection.TrustServerCertificate, connection.SslMode, connection.RootCertificate);
        }
        catch (SqlHarnessSafetyException)
        {
            throw Invalid("has invalid TLS settings");
        }
    }

    private static void ValidateEnvironment(string name, EnvironmentDefinition? environment)
    {
        TargetsFormatException Invalid(string reason) => new($"Environment '{name}' {reason}.");

        if (!TargetAddress.IsEnvironmentName(name))
            throw Invalid("needs a name of letters, digits, '.', '_' or '-'");
        if (environment is null || !TargetProtectionNames.TryParse(environment.Protection, out _))
            throw Invalid("needs protection open or guarded");
        ValidatePolicy(environment.Policy, Invalid);
    }

    private static void ValidatePolicy(TargetPolicy? policy, Func<string, TargetsFormatException> invalid)
    {
        if (policy is null)
            return;
        void Range(int? value, int maximum, string name)
        {
            if (value is { } actual && (actual < 1 || actual > maximum))
                throw invalid($"needs {name} between 1 and {maximum}");
        }
        Range(policy.MaxQueryTimeoutSeconds, OperationLimits.ConfigurableQueryTimeoutSecondsMax, "maxQueryTimeoutSeconds");
        Range(policy.MaxOperationSeconds, OperationLimits.ConfigurableQueryTimeoutSecondsMax, "maxOperationSeconds");
        Range(policy.MaxConcurrency, EffectiveTargetPolicy.MaximumConcurrency, "maxConcurrency");
        foreach (var operation in (policy.AllowedOperations ?? []).Concat(policy.DeniedOperations ?? []))
            if (!TargetOperations.All.Contains(operation, StringComparer.Ordinal))
                throw invalid($"names an unknown operation; use {string.Join(", ", TargetOperations.All)}");

        if (policy.Mutations is not { } mutations)
            return;
        if (mutations.Mode is not null && !Enum.GetNames<MutationMode>().Contains(mutations.Mode, StringComparer.OrdinalIgnoreCase))
            throw invalid("needs mutations never, operator or yolo");
        if (mutations.Writer is { } writer)
        {
            var user = !string.IsNullOrWhiteSpace(writer.SqlUser);
            var password = !string.IsNullOrWhiteSpace(writer.PasswordEnvVar);
            if (writer.SameAsReader ? user || password : !(user && password))
                throw invalid("needs mutations.writer with sqlUser and passwordEnvVar, or sameAsReader");
        }
    }
}