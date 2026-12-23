namespace SqlHarness.Core.Targets;

/// <summary>
/// One target compiled from targets.json: its connection, environment and entry merged into the form
/// every operation resolves against. Vars hold the validation rule of each address variable.
/// </summary>
public sealed record TargetProfile(
    string Server,
    string Database,
    IReadOnlyDictionary<string, string> Vars,
    string Auth,
    string? SqlUser = null,
    string? PasswordEnvVar = null,
    bool TrustServerCertificate = false,
    string? Engine = null,
    string? SslMode = null,
    string? RootCertificate = null,
    string? Environment = null,
    ProfileMutations? Mutations = null)
{
    private readonly TargetPlatform? _platform;

    /// <summary>Configured platform; without one it follows the engine and the Fabric hostname.</summary>
    public TargetPlatform Platform
    {
        get => _platform ?? FabricEndpoint.PlatformOf(SqlEngineNames.Parse(Engine), Server);
        init => _platform = value;
    }

    /// <summary>Name of the connection entry. Concurrency slots are counted per connection.</summary>
    public string? Connection { get; init; }
    public TargetProtection Protection { get; init; }
    public EffectiveTargetPolicy? Policy { get; init; }
}

public sealed record MutationWriter(string? SqlUser = null, string? PasswordEnvVar = null, bool SameAsReader = false);
public sealed record ProfileMutations(string? Mode = null, MutationWriter? Writer = null, bool AcknowledgeProductionYolo = false);