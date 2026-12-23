using System.Text.Json;

using SqlHarness.Core;
using SqlHarness.Core.Targets;
using SqlHarness.Tests;

namespace SqlHarness.Mcp.Tests;

[CollectionDefinition("McpScopeHome", DisableParallelization = true)]
public sealed class McpScopeHomeCollection;

/// <summary>
/// Per-call scope contract: one call uses one version of the target definitions, input roots are
/// validated at startup, and artifact reads are limited to the owning target. Tests redirect
/// SQLHARNESS_HOME to a synthetic directory; user targets are never touched.
/// </summary>
[Collection("McpScopeHome")]
public sealed class McpScopeTests : IDisposable
{
    private const string ProfileName = "test/mcp-t2/{tenant}";
    private const string Target = "test/mcp-t2/frozen";
    private const string FrozenDatabase = "report-frozen";
    private const string ChangedDatabase = "report-changed";
    private const string CrossDatabaseSql = "SELECT * FROM [otherdb].dbo.T";

    private readonly string _home;
    private readonly string? _savedHome;
    private readonly string _targetsFile;

    public McpScopeTests()
    {
        _savedHome = Environment.GetEnvironmentVariable("SQLHARNESS_HOME");
        _home = Path.Combine(Path.GetTempPath(), "sqlharness-mcp-t2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _home);
        _targetsFile = Path.Combine(_home, "targets.json");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _savedHome);
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static McpServerOptions Options() => new()
    {
        Targets = [Target],
    };

    private void WriteTargetsFile(string database, string tenantPattern) =>
        File.WriteAllText(_targetsFile, TargetsJson(database, tenantPattern));

    private static string TargetsJson(string database, string tenantPattern) =>
        TestTargets.Document("{\"" + ProfileName + "\": {\"server\": \"mcp-unreachable.invalid\", \"database\": \"" + database + "\", \"vars\": {\"tenant\": \"" + tenantPattern + "\"}, \"auth\": \"integrated\"}}");

    [Fact]
    public async Task One_call_keeps_the_definitions_it_was_resolved_from()
    {
        WriteTargetsFile(FrozenDatabase, "^frozen$");
        var process = McpProcessContext.Create(Options(), () => ProfileStore.Load(_targetsFile));
        var scope = process.ResolveScope(Target);
        WriteTargetsFile(ChangedDatabase, "^changed$");

        // The cross-database SQL is rejected before any connection attempt. With the changed file
        // the same request would fail variable validation, so the outcome tells which version ran.
        var module = process.CreateModule(scope);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var outcome = await module.ExecuteAsync(
            new SqlHarnessQueryOperation(scope.TargetRequest, CrossDatabaseSql, [], 5, 50, false, null),
            cts.Token);

        Assert.Equal(FrozenDatabase, scope.ResolvedTarget.Database);
        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Contains("safety rejection", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("validation rule", outcome.SafeError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Input_roots_default_to_empty_and_reject_non_absolute_or_missing_dirs()
    {
        WriteTargetsFile(FrozenDatabase, "^frozen$");
        var frozen = ProfileStore.Load(_targetsFile);

        Assert.Empty(McpTest.Scope(Options(), frozen).InputRoots);

        var relativeRoot = Assert.Throws<McpStartupException>(() => McpTest.Scope(
            new McpServerOptions { Targets = [Target], InputRoots = ["relative/dir"] },
            frozen));
        Assert.Contains("relative/dir", relativeRoot.Message, StringComparison.Ordinal);
        Assert.Contains("absolute", relativeRoot.Message, StringComparison.OrdinalIgnoreCase);
        var missingRoot = Path.Combine(_home, "no-such-dir");
        var missingRootError = Assert.Throws<McpStartupException>(() => McpTest.Scope(
            new McpServerOptions
            {
                Targets = [Target],
                InputRoots = [missingRoot],
            },
            frozen));
        Assert.Contains(missingRoot, missingRootError.Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", missingRootError.Message, StringComparison.OrdinalIgnoreCase);

        var existing = Path.Combine(_home, "inputs");
        Directory.CreateDirectory(existing);
        var scoped = McpTest.Scope(
            new McpServerOptions
            {
                Targets = [Target],
                InputRoots = [existing],
            },
            frozen);
        Assert.Equal([Path.GetFullPath(existing)], scoped.InputRoots);
    }

    [Fact]
    public void Rejected_input_root_masks_embedded_url_user_info()
    {
        WriteTargetsFile(FrozenDatabase, "^frozen$");
        var frozen = ProfileStore.Load(_targetsFile);
        const string password = "root-path-password-8c4e";
        var root = $"\\\\operator:{password}@server\\missing-root";

        var failure = Assert.Throws<McpStartupException>(() => McpTest.Scope(
            new McpServerOptions { Targets = [Target], InputRoots = [root] },
            frozen));

        Assert.Contains("[REDACTED]@server", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(password, failure.Message, StringComparison.Ordinal);
    }

    // Artifact ownership: the manifest owner is {target, platform, server, database}, and Core
    // compares all of it before projecting the report.

    private const string ScopeProfileA = "test/scope-a/{tenant}";
    private const string ScopeProfileB = "test/scope-b/{tenant}";
    private const string ScopeProfileSameDb = "test/scope-samedb/{tenant}";
    private const string ScopeProfileOtherVars = "test/scope-othervars/{tenant}";
    private const string ScopeProfileSameTarget = "test/scope-sametarget/{tenant}";
    private const string ScopeServerA = "scope-a.invalid";
    private const string ScopeServerB = "scope-b.invalid";
    private const string ScopeServerOther = "scope-other.invalid";
    private const string SharedDatabase = "sharedb";
    private const string ScopeMarker = "scope-marker-7f3a-synthetic";

    private void WriteScopeTargetsFile() => File.WriteAllText(
        _targetsFile,
        TestTargets.Document("{\""
        + ScopeProfileA + "\": {\"server\": \"" + ScopeServerA + "\", \"database\": \"" + SharedDatabase + "\", \"vars\": {\"tenant\": \"^frozen$\"}, \"auth\": \"integrated\"}, \""
        + ScopeProfileB + "\": {\"server\": \"" + ScopeServerB + "\", \"database\": \"otherdb\", \"vars\": {\"tenant\": \"^frozen$\"}, \"auth\": \"integrated\"}, \""
        + ScopeProfileSameDb + "\": {\"server\": \"" + ScopeServerOther + "\", \"database\": \"" + SharedDatabase + "\", \"vars\": {\"tenant\": \"^frozen$\"}, \"auth\": \"integrated\"}, \""
        + ScopeProfileOtherVars + "\": {\"server\": \"" + ScopeServerA + "\", \"database\": \"" + SharedDatabase + "\", \"vars\": {\"tenant\": \"^other$\"}, \"auth\": \"integrated\"}, \""
        + ScopeProfileSameTarget + "\": {\"server\": \"" + ScopeServerA + "\", \"database\": \"" + SharedDatabase + "\", \"vars\": {\"tenant\": \"^frozen$\"}, \"auth\": \"integrated\"}}"));

    private McpScope ScopeFor(string profile, string tenant) => McpTest.Scope(
        new McpServerOptions
        {
            Targets = [profile.Replace("{tenant}", tenant, StringComparison.Ordinal)],
        },
        ProfileStore.Load(_targetsFile));

    private static string ScopeOwnerJson(McpScope scope) =>
        "{\"target\": " + JsonSerializer.Serialize(scope.Echo.Address)
        + ", \"platform\": " + JsonSerializer.Serialize(TargetPlatformNames.Format(scope.ResolvedTarget.Platform))
        + ", \"server\": " + JsonSerializer.Serialize(scope.ResolvedTarget.Server)
        + ", \"database\": " + JsonSerializer.Serialize(scope.ResolvedTarget.Database) + "}";

    private static SqlHarnessCompareReport ScopeFixtureReport() => new(
        new SqlHarnessTargetIdentityReport(ScopeServerA, SharedDatabase, ScopeServerA, SharedDatabase, "profile"),
        5, 10, true,
        new CompareVariantReport(
            "baseline",
            new CompareDistribution(1, 2, 3),
            new CompareDistribution(10, 20, 30),
            new CompareDistribution(3, 4, 5),
            new Dictionary<string, long>(),
            [new CompareOperatorReport(1, "Index Seek", "Clients", false, false, false)],
            [ScopeMarker]),
        new CompareVariantReport(
            "candidate",
            new CompareDistribution(1, 2, 3),
            new CompareDistribution(4, 5, 6),
            new CompareDistribution(3, 4, 5),
            new Dictionary<string, long>(),
            [new CompareOperatorReport(1, "Index Seek", "Clients", false, false, false)],
            []),
        null);

    private static string WriteScopedArtifact(string id, string? ownerJson)
    {
        var root = SqlHarnessPaths.CompareDir;
        Directory.CreateDirectory(root);
        var directory = Path.Combine(root, id);
        Directory.CreateDirectory(directory);
        var manifest = "{\"manifestVersion\": 1, \"artifactKind\": \"compare\", \"reportFile\": \"report.json\", \"sections\": [\"summary\", \"metrics\", \"operators\"]"
            + (ownerJson is null ? string.Empty : ", \"owner\": " + ownerJson) + "}";
        File.WriteAllText(Path.Combine(directory, "manifest.json"), manifest);
        File.WriteAllText(
            Path.Combine(directory, "report.json"),
            JsonSerializer.Serialize(ScopeFixtureReport(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return id;
    }

    private static Exception AssertRefusedBeforeProjection(Func<object> read)
    {
        var refused = Assert.ThrowsAny<Exception>(read);
        Assert.DoesNotContain(ScopeMarker, refused.Message, StringComparison.Ordinal);
        return refused;
    }

    [Fact]
    public void Own_scope_reads_own_artifact()
    {
        WriteScopeTargetsFile();
        var scope = ScopeFor(ScopeProfileA, "frozen");
        var id = WriteScopedArtifact("own-scope-artifact", ScopeOwnerJson(scope));

        Assert.NotNull(McpOperationMapper.ReadArtifactSection(scope, id, "summary"));
        Assert.NotNull(McpOperationMapper.ReadArtifactSection(scope, id, "metrics"));
    }

    [Fact]
    public void Foreign_scope_is_refused_before_projection()
    {
        WriteScopeTargetsFile();
        var owner = ScopeFor(ScopeProfileA, "frozen");
        var foreign = ScopeFor(ScopeProfileB, "frozen");
        var id = WriteScopedArtifact("foreign-scope-artifact", ScopeOwnerJson(owner));

        AssertRefusedBeforeProjection(() => McpOperationMapper.ReadArtifactSection(foreign, id, "summary"));
    }

    [Fact]
    public void Same_database_name_on_another_server_is_refused()
    {
        WriteScopeTargetsFile();
        var owner = ScopeFor(ScopeProfileA, "frozen");
        var sameDb = ScopeFor(ScopeProfileSameDb, "frozen");
        Assert.Equal(SharedDatabase, sameDb.ResolvedTarget.Database);
        Assert.NotEqual(owner.ResolvedTarget.Server, sameDb.ResolvedTarget.Server);
        var id = WriteScopedArtifact("same-db-other-server", ScopeOwnerJson(owner));

        AssertRefusedBeforeProjection(() => McpOperationMapper.ReadArtifactSection(sameDb, id, "metrics"));
    }

    [Fact]
    public void Different_variable_values_are_refused()
    {
        WriteScopeTargetsFile();
        var owner = ScopeFor(ScopeProfileA, "frozen");
        var otherVars = ScopeFor(ScopeProfileOtherVars, "other");
        Assert.Equal(owner.ResolvedTarget.Server, otherVars.ResolvedTarget.Server);
        Assert.Equal(owner.ResolvedTarget.Database, otherVars.ResolvedTarget.Database);
        var id = WriteScopedArtifact("other-vars-artifact", ScopeOwnerJson(owner));

        AssertRefusedBeforeProjection(() => McpOperationMapper.ReadArtifactSection(otherVars, id, "summary"));
    }

    [Fact]
    public void Different_address_only_is_refused()
    {
        WriteScopeTargetsFile();
        var owner = ScopeFor(ScopeProfileA, "frozen");
        var sameTarget = ScopeFor(ScopeProfileSameTarget, "frozen");
        Assert.Equal(owner.ResolvedTarget.Server, sameTarget.ResolvedTarget.Server);
        Assert.Equal(owner.ResolvedTarget.Database, sameTarget.ResolvedTarget.Database);
        var id = WriteScopedArtifact("same-target-other-profile", ScopeOwnerJson(owner));

        AssertRefusedBeforeProjection(() => McpOperationMapper.ReadArtifactSection(sameTarget, id, "summary"));
    }

    [Fact]
    public void Legacy_artifact_without_owner_is_refused_by_mapper_but_readable_via_cli()
    {
        WriteScopeTargetsFile();
        var scope = ScopeFor(ScopeProfileA, "frozen");
        var id = WriteScopedArtifact("legacy-no-owner", ownerJson: null);

        AssertRefusedBeforeProjection(() => McpOperationMapper.ReadArtifactSection(scope, id, "summary"));
        Assert.NotNull(ArtifactReader.ReadSection(SqlHarnessPaths.CompareDir, id, "summary"));
    }

    [Fact]
    public void Mapper_does_not_self_grant_access_by_name()
    {
        WriteScopeTargetsFile();
        var scope = ScopeFor(ScopeProfileA, "frozen");
        // The report itself names the scope database and the id is known, yet
        // without owner metadata the mapper must still refuse: names and ids
        // are not authority.
        var id = WriteScopedArtifact("named-legacy-artifact", ownerJson: null);

        AssertRefusedBeforeProjection(() => McpOperationMapper.ReadArtifactSection(scope, id, "operators"));
        Assert.NotNull(ArtifactReader.ReadSection(SqlHarnessPaths.CompareDir, id, "operators"));
    }
}