using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SqlHarness.Core.Targets;

public sealed record MigratedTarget(string Profile, string Address);
public sealed record RefusedProfile(string Profile, string Reason);

/// <summary>
/// Result of converting a legacy profile file. <see cref="Document"/> is null when any profile was
/// refused: a partial file would silently drop targets.
/// </summary>
public sealed record TargetsMigrationResult(
    byte[]? Document,
    IReadOnlyList<MigratedTarget> Migrated,
    IReadOnlyList<RefusedProfile> Refused,
    IReadOnlyList<string> Notes);

/// <summary>One-shot conversion of the legacy profile map to connections, environments and targets.</summary>
public static partial class TargetsMigration
{
    private static readonly string[] EnvironmentWords =
    [
        "dev", "development", "test", "tst", "testing", "qa", "sit", "uat", "int", "integration", "stage", "staging", "stg",
        "preprod", "pre-prod", "prod", "prd", "production", "live", "sandbox", "demo",
    ];

    private static readonly string[] GuardedEnvironments = ["prod", "prd", "production", "live", "staging", "stage", "stg", "preprod", "pre-prod"];

    [GeneratedRegex("(^|[_-])(env|environment|stage|tier)([_-]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentVariableName();

    [GeneratedRegex("[^A-Za-z0-9._-]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeCharacters();

    private static readonly JsonSerializerOptions LegacyOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly JsonSerializerOptions WriteOptions = new(TargetsDocument.Options) { WriteIndented = true };

    private sealed record LegacyProfile(
        string? Server,
        string? Database,
        IReadOnlyDictionary<string, string>? Vars,
        string? Auth,
        string? SqlUser = null,
        string? PasswordEnvVar = null,
        bool TrustServerCertificate = false,
        string? Engine = null,
        string? SslMode = null,
        string? RootCertificate = null,
        string? Environment = null,
        ProfileMutations? Mutations = null);

    /// <param name="legacy">The legacy targets.json content.</param>
    /// <param name="environments">Environment per profile name, for profiles that do not declare one.</param>
    public static TargetsMigrationResult Convert(ReadOnlyMemory<byte> legacy, IReadOnlyDictionary<string, string> environments)
    {
        ArgumentNullException.ThrowIfNull(environments);
        var profiles = ReadLegacy(legacy);
        if (environments.Keys.FirstOrDefault(name => !profiles.ContainsKey(name)) is { } unknown)
            throw new SqlHarnessSafetyException($"No legacy profile is named '{unknown}'.");

        var migrated = new List<MigratedTarget>();
        var refused = new List<RefusedProfile>();
        var notes = new List<string>();
        var connections = new Dictionary<string, ConnectionDefinition>(StringComparer.OrdinalIgnoreCase);
        var environmentEntries = new Dictionary<string, EnvironmentDefinition>(StringComparer.OrdinalIgnoreCase);
        var targets = new Dictionary<string, TargetDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, profile) in profiles)
        {
            if (Refusal(name, profile, environments, out var environment) is { } reason)
            {
                refused.Add(new RefusedProfile(name, reason));
                continue;
            }

            // One spelling per environment: names differing only by case would be rejected as duplicates.
            environment = environmentEntries.Keys.FirstOrDefault(key => key.Equals(environment, StringComparison.OrdinalIgnoreCase)) ?? environment;
            var guarded = GuardedEnvironments.Contains(environment, StringComparer.OrdinalIgnoreCase);
            if (environmentEntries.TryAdd(environment, new EnvironmentDefinition(guarded ? TargetProtectionNames.Guarded : TargetProtectionNames.Open)) && guarded)
                notes.Add($"Environment '{environment}' is guarded: measure and compare are denied, mutations default to never, and timeouts are shorter. Set a policy to loosen it.");

            var vars = profile.Vars ?? new Dictionary<string, string>();
            var address = string.Join('/', new[] { environment, ShortName(name, environment) }.Concat(vars.Keys.Select(variable => $"{{{variable}}}")));
            if (targets.ContainsKey(address) || TargetAddress.TemplateError(address) is not null)
                address = string.Join('/', new[] { environment, Clean(name) }.Concat(vars.Keys.Select(variable => $"{{{variable}}}")));
            if (TargetAddress.TemplateError(address) is { } error)
            {
                refused.Add(new RefusedProfile(name, $"The address '{address}' {error}. Rename the profile or its variables."));
                continue;
            }
            if (!targets.TryAdd(address, new TargetDefinition(
                ConnectionFor(profile, connections), profile.Database!, vars.Count == 0 ? null : vars,
                profile.Mutations is null ? null : new TargetPolicy(profile.Mutations))))
            {
                refused.Add(new RefusedProfile(name, $"The address '{address}' is already used by another profile. Rename one of them."));
                continue;
            }
            migrated.Add(new MigratedTarget(name, address));
            foreach (var (variable, rule) in vars.Where(pair => EnvironmentWords.Any(word => TargetResolver.VariableMatches(pair.Value, word))))
                notes.Add($"Rule '{rule}' of variable '{variable}' in '{address}' is broad enough to accept an environment name. Check that it cannot select one.");
        }

        if (refused.Count != 0)
            return new TargetsMigrationResult(null, migrated, refused, notes);

        var document = JsonSerializer.SerializeToUtf8Bytes(new TargetsDocument(connections, environmentEntries, targets), WriteOptions);
        try
        {
            ProfileStore.Parse(document);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new SqlHarnessSafetyException($"The converted file is not valid.{ProfileStore.SafeDetail(exception)}");
        }
        return new TargetsMigrationResult(document, migrated, refused, notes);
    }

    /// <summary>
    /// Replaces the file and keeps the original next to it. Returns the backup path. The caller passes
    /// the bytes it converted, so an edit made in between is never lost.
    /// </summary>
    public static string Replace(string path, ReadOnlyMemory<byte> converted, byte[] original)
    {
        ArgumentNullException.ThrowIfNull(original);
        var full = Path.GetFullPath(path);
        var backup = $"{full}.legacy.bak";
        if (File.Exists(backup))
            throw new SqlHarnessSafetyException($"The backup '{backup}' already exists. Move it away before migrating again.");
        var temp = Path.Combine(Path.GetDirectoryName(full)!, $".sqlharness-{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = File.GetUnixFileMode(full);
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(converted.Span);
                stream.Flush(true);
            }
            if (!File.ReadAllBytes(full).AsSpan().SequenceEqual(original))
                throw new SqlHarnessSafetyException("The targets file changed during the migration. Run it again.");
            // Replace keeps the permissions of the original on Windows.
            File.Replace(temp, full, backup);
            return backup;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static Dictionary<string, LegacyProfile> ReadLegacy(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            ProfileStore.RejectDuplicateProperties(document.RootElement);
            if (!TargetsDocument.IsLegacy(document.RootElement))
                throw new SqlHarnessSafetyException("The file is not in the legacy profile format; there is nothing to migrate.");
            return document.RootElement.Deserialize<Dictionary<string, LegacyProfile>>(LegacyOptions)!;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new SqlHarnessSafetyException("The legacy targets file is not valid JSON in the profile format.");
        }
    }

    private static string? Refusal(string name, LegacyProfile? profile, IReadOnlyDictionary<string, string> environments, out string environment)
    {
        environment = string.Empty;
        if (profile is null || string.IsNullOrWhiteSpace(profile.Server) || string.IsNullOrWhiteSpace(profile.Database) || string.IsNullOrWhiteSpace(profile.Auth))
            return "The profile is incomplete.";
        foreach (var (variable, rule) in profile.Vars ?? new Dictionary<string, string>())
            if (SelectsEnvironment(variable, rule))
                return $"Variable '{variable}' selects an environment. Split the profile into one profile per environment, each with a fixed environment, then migrate again.";
        environment = environments.TryGetValue(name, out var supplied) ? supplied : profile.Environment ?? string.Empty;
        if (string.IsNullOrWhiteSpace(environment))
            return $"The profile has no environment. Pass --environment {name}=<environment>.";
        return TargetAddress.IsEnvironmentName(environment)
            ? null
            : $"Environment '{environment}' cannot be an address segment. Pass --environment {name}=<environment> with letters, digits, '.', '_' or '-'.";
    }

    /// <summary>
    /// A variable selects an environment when its name says so or when its rule lists environment
    /// names. A rule that also accepts a meaningless word of the same length is a general pattern,
    /// not a list, and is only reported.
    /// </summary>
    private static bool SelectsEnvironment(string variable, string? rule) =>
        EnvironmentVariableName().IsMatch(variable) ||
        (rule is not null && EnvironmentWords.Any(word =>
            new[] { word, word.ToUpperInvariant() }.Any(form =>
                TargetResolver.VariableMatches(rule, form) &&
                !TargetResolver.VariableMatches(rule, new string(char.IsUpper(form[0]) ? 'Z' : 'z', form.Length)))));

    private static string ConnectionFor(LegacyProfile profile, Dictionary<string, ConnectionDefinition> connections)
    {
        var engine = SqlEngineNames.Parse(profile.Engine);
        var definition = new ConnectionDefinition(
            TargetPlatformNames.Format(FabricEndpoint.PlatformOf(engine, profile.Server)), profile.Server!, profile.Auth!,
            profile.SqlUser, profile.PasswordEnvVar, profile.TrustServerCertificate, profile.SslMode, profile.RootCertificate);
        foreach (var (existing, value) in connections)
            if (value == definition)
                return existing;

        var host = profile.Server!.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ? profile.Server[4..] : profile.Server;
        var baseName = Clean(host.Split('.', ',', '\\', ':')[0]);
        var name = baseName;
        for (var suffix = 2; connections.ContainsKey(name); suffix++)
            name = $"{baseName}-{suffix}";
        connections[name] = definition;
        return name;
    }

    /// <summary>Drops an environment prefix or suffix the address already states: uat-epic in uat becomes epic.</summary>
    private static string ShortName(string profile, string environment)
    {
        var name = Clean(profile);
        foreach (var separator in new[] { '-', '_', '.' })
        {
            if (name.StartsWith(environment + separator, StringComparison.OrdinalIgnoreCase) && name.Length > environment.Length + 1)
                return name[(environment.Length + 1)..];
            if (name.EndsWith(separator + environment, StringComparison.OrdinalIgnoreCase) && name.Length > environment.Length + 1)
                return name[..^(environment.Length + 1)];
        }
        return name;
    }

    private static string Clean(string value)
    {
        var name = UnsafeCharacters().Replace(value, "-").Trim('-', '.', '_');
        return name.Length == 0 ? "target" : name.Length > 40 ? name[..40] : name;
    }
}