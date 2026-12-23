using System.Text.Json;

using SqlHarness.Core;
using SqlHarness.Core.Auth;
using SqlHarness.Core.Targets;
using SqlHarness.Tests.Postgres;

namespace SqlHarness.Tests.Targets;

public sealed class TargetsDocumentTests
{
    private const string Integrated = "\"server\": \"s\", \"database\": \"d\", \"auth\": \"integrated\"";

    [Fact]
    public void Merges_connection_environment_and_target()
    {
        var profile = Assert.Single(Load("""
            {
              "connections": { "main": { "platform": "sqlserver", "server": "contoso.database.windows.net", "auth": "ad-default" } },
              "environments": { "uat": { "protection": "guarded", "policy": { "maxConcurrency": 2, "maxQueryTimeoutSeconds": 20 } } },
              "targets": {
                "uat/epic/{country}/{epic}": {
                  "connection": "main", "database": "epic-{country}-{epic}",
                  "vars": { "country": "pl|ro", "epic": "[0-9]{4}" }, "policy": { "maxQueryTimeoutSeconds": 45 }
                }
              }
            }
            """)).Value;

        Assert.Equal("contoso.database.windows.net", profile.Server);
        Assert.Equal("epic-{country}-{epic}", profile.Database);
        Assert.Equal("[0-9]{4}", profile.Vars["epic"]);
        Assert.Equal("uat", profile.Environment);
        Assert.Equal("main", profile.Connection);
        Assert.Equal(TargetProtection.Guarded, profile.Protection);
        Assert.Equal(TargetPlatform.SqlServer, profile.Platform);
        Assert.Equal(45, profile.Policy!.MaxQueryTimeoutSeconds);
        Assert.Equal(EffectiveTargetPolicy.GuardedMaxOperationSeconds, profile.Policy.MaxOperationSeconds);
        Assert.Equal(2, profile.Policy.MaxConcurrency);
        Assert.Equal(AuthStrategy.AdDefault, AuthSpec.Parse(profile.Auth, profile.SqlUser, profile.PasswordEnvVar, profile.TrustServerCertificate).Strategy);
    }

    [Fact]
    public void Missing_file_returns_empty_set() =>
        Assert.Empty(ProfileStore.Load(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json")));

    [Fact]
    public void Legacy_file_is_refused_with_the_migrate_command() =>
        Assert.Contains("sqlharness targets migrate", LoadError("""{ "p": { "server": "s", "database": "d", "auth": "integrated", "vars": {} } }""").Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("{env}/logs", "must start with a literal environment name")]
    [InlineData("uat", "must have an environment")]
    [InlineData("prod/logs", "environment that is not defined")]
    [InlineData("uat/a{x}", "")]
    [InlineData("uat//logs", "")]
    public void Address_must_name_a_defined_literal_environment(string address, string reason)
    {
        var error = LoadError($$"""
            { "connections": { "c": { "platform": "sqlserver", "server": "s", "auth": "integrated" } },
              "environments": { "uat": { "protection": "open" } },
              "targets": { "{{address}}": { "connection": "c", "database": "d" } } }
            """);

        Assert.Contains(address, error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_templates_with_one_shape_are_refused() =>
        Assert.Contains("same address shape", LoadError(TestTargets.Document($$"""
            { "uat/{a}": { {{Integrated}}, "vars": { "a": "x" } }, "uat/{b}": { {{Integrated}}, "vars": { "b": "y" } } }
            """)).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("\"vars\": { \"other\": \"x\" }", "one vars rule for each variable")]
    [InlineData("\"vars\": { \"v\": \"[\" }", "invalid rule for variable 'v'")]
    [InlineData("\"vars\": { \"v\": null }", "no rule for variable 'v'")]
    public void Vars_must_match_the_address(string vars, string reason) =>
        Assert.Contains(reason, LoadError(TestTargets.Document($$"""{ "uat/{v}": { {{Integrated}}, {{vars}} } }""")).Message, StringComparison.Ordinal);

    [Fact]
    public void Database_placeholder_must_be_in_the_address() =>
        Assert.Contains("database variable that is not in its address", LoadError(TestTargets.Document("""
            { "uat/a": { "server": "s", "database": "d_{missing}", "auth": "integrated" } }
            """)).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("\"maxQueryTimeoutSeconds\": 0")]
    [InlineData("\"maxConcurrency\": 65")]
    [InlineData("\"allowedOperations\": [\"drop\"]")]
    [InlineData("\"mutations\": \"2\"")]
    [InlineData("\"mutations\": { \"mode\": \"2\", \"writer\": { \"sameAsReader\": true } }")]
    public void Invalid_policy_is_refused(string policy) =>
        Assert.Contains("Target 'uat/a'", LoadError(TestTargets.Document($$"""{ "uat/a": { {{Integrated}}, "policy": { {{policy}} } } }""")).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("prod", "open")]
    [InlineData("uat", "guarded")]
    public void Yolo_in_a_protected_environment_requires_acknowledgement(string environment, string protection)
    {
        string Document(string acknowledgement) => TestTargets.Document($$"""
            { "{{environment}}/p": { {{Integrated}}, "protection": "{{protection}}", "mutations": { "mode": "yolo", "writer": { "sameAsReader": true }{{acknowledgement}} } } }
            """);

        Assert.Contains("acknowledgeProductionYolo: true", LoadError(Document(string.Empty)).Message, StringComparison.Ordinal);
        Assert.True(Load(Document(", \"acknowledgeProductionYolo\": true"))[$"{environment}/p"].Mutations!.AcknowledgeProductionYolo);
    }

    [Fact]
    public void Mutation_mode_requires_a_writer() =>
        Assert.Contains("no mutations.writer", LoadError(TestTargets.Document($$"""{ "dev/p": { {{Integrated}}, "mutations": "operator" } }""")).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("{ \"sameAsReader\": true, \"sqlUser\": \"writer\" }")]
    [InlineData("{ \"sameAsReader\": true, \"passwordEnvVar\": \"SQLH_WRITER_PASSWORD\" }")]
    [InlineData("{ \"sqlUser\": \"writer\" }")]
    [InlineData("{ \"passwordEnvVar\": \"SQLH_WRITER_PASSWORD\" }")]
    [InlineData("{ \"sqlUser\": \"writer\", \"passwordEnvVar\": \"SQLH_WRITER_PASSWORD\", \"sameAsReader\": true }")]
    public void Mutation_writer_rejects_mixed_or_partial_credential_forms(string writer) =>
        Assert.Contains("sqlUser and passwordEnvVar, or sameAsReader", LoadError(TestTargets.Document($$"""
            { "dev/p": { {{Integrated}}, "mutations": { "mode": "operator", "writer": {{writer}} } } }
            """)).Message, StringComparison.Ordinal);

    [Fact]
    public void Writer_without_a_mode_inherits_the_global_mode()
    {
        var mutations = Load(TestTargets.Document($$"""{ "dev/p": { {{Integrated}}, "mutations": { "writer": { "sameAsReader": true } } } }"""))["dev/p"].Mutations!;

        Assert.Null(mutations.Mode);
        Assert.True(mutations.Writer!.SameAsReader);
        Assert.Null(Load(TestTargets.Document($$"""{ "dev/p": { {{Integrated}} } }"""))["dev/p"].Mutations);
    }

    [Theory]
    [InlineData("{SUPER_SECRET")]
    [InlineData("""{ "connections": {}, "environments": {}, "targets": {}, "SUPER_SECRET": 1 }""")]
    [InlineData("""{ "connections": { "c": { "platform": "sqlserver", "server": "s", "auth": "integrated", "SUPER_SECRET": true } }, "environments": {}, "targets": {} }""")]
    [InlineData("""{ "connections": { "c": { "platform": "sqlserver", "server": "SUPER_SECRET", "server": "t", "auth": "integrated" } } }""")]
    public void Unreadable_file_names_its_path_but_not_its_content(string content)
    {
        var path = WriteTemp(content);
        try
        {
            var error = Assert.Throws<SqlHarnessSafetyException>(() => ProfileStore.Load(path));
            Assert.Contains(path, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("SUPER_SECRET", error.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("sqlserver", "\"sslMode\": \"verify-full\"")]
    [InlineData("sqlserver", "\"rootCertificate\": \"ca.pem\"")]
    [InlineData("postgres", "\"sslMode\": \"verify-full\", \"trustServerCertificate\": true")]
    [InlineData("postgres", "\"sslMode\": \"must-not-leak\"")]
    [InlineData("postgres", "\"rootCertificate\": \"must-not-leak\"")]
    public void Invalid_tls_settings_are_refused(string platform, string fields)
    {
        var error = LoadError(TestTargets.Document($$"""
            { "dev/p": { "platform": "{{platform}}", "server": "s", "database": "d", "auth": "sql", "sqlUser": "u", "passwordEnvVar": "P", {{fields}} } }
            """));

        Assert.Contains("Connection 'c1' has invalid TLS settings", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-leak", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Postgres_loads_verify_full_and_a_readable_root()
    {
        var pem = TestCertificates.WritePem();
        try
        {
            var profile = Load(TestTargets.Document($$"""
                { "dev/pg": { "platform": "postgres", "server": "db.example.test", "database": "appdb", "auth": "sql", "sqlUser": "u",
                  "passwordEnvVar": "P", "sslMode": "verify-full", "rootCertificate": {{JsonSerializer.Serialize(pem)}} } }
                """))["dev/pg"];
            Assert.Equal("postgres", profile.Engine);
            Assert.Equal("verify-full", profile.SslMode);
            Assert.Equal(pem, profile.RootCertificate);
        }
        finally { File.Delete(pem); }
    }

    [Fact]
    public void Fabric_hostname_overrides_a_sqlserver_platform()
    {
        var profile = Load(TestTargets.Document("""
            { "dev/f": { "server": "abc.datawarehouse.fabric.microsoft.com", "database": "d", "auth": "ad-default" } }
            """))["dev/f"];

        Assert.Equal(TargetPlatform.Fabric, profile.Platform);
        Assert.Equal(["query", "snapshot", "watch", "mutation"], profile.Policy!.Can);
    }

    [Theory]
    [InlineData("open", "", "query,snapshot,watch,measure,compare,mutation")]
    [InlineData("guarded", "", "query,snapshot,watch")]
    [InlineData("guarded", "\"mutations\": { \"mode\": \"operator\", \"writer\": { \"sameAsReader\": true } }", "query,snapshot,watch,mutation")]
    [InlineData("guarded", "\"allowedOperations\": [\"query\", \"mutation\"]", "query")]
    [InlineData("open", "\"mutations\": \"Never\"", "query,snapshot,watch,measure,compare")]
    [InlineData("guarded", "\"allowedOperations\": [\"measure\", \"query\"]", "query,measure")]
    [InlineData("open", "\"deniedOperations\": [\"mutation\", \"watch\"]", "query,snapshot,measure,compare")]
    public void Operations_are_platform_support_reduced_by_policy(string protection, string policy, string expected) =>
        Assert.Equal(expected, string.Join(',', Load(TestTargets.Document($$"""
            { "uat/a": { {{Integrated}}, "protection": "{{protection}}", "policy": { {{policy}} } } }
            """))["uat/a"].Policy!.Can));

    [Fact]
    public void Guarded_target_never_inherits_the_global_mutation_mode()
    {
        var profile = Load(TestTargets.Document($$"""
            { "uat/a": { {{Integrated}}, "protection": "guarded", "mutations": { "writer": { "sameAsReader": true } } } }
            """))["uat/a"];

        Assert.Equal("never", profile.Mutations!.Mode);
    }

    [Fact]
    public void Example_targets_file_loads()
    {
        var profiles = ProfileStore.Load(FindRepositoryFile("docs", "example-targets.json"));

        Assert.Contains(profiles, pair => pair.Value.Platform == TargetPlatform.SqlServer && pair.Value.Vars.Count > 0);
        Assert.Contains(profiles, pair => pair.Value.Platform == TargetPlatform.Fabric);
        Assert.Contains(profiles, pair => pair.Value.Protection == TargetProtection.Guarded);
        var remote = Assert.Single(profiles.Values, profile => profile.SslMode is not null);
        Assert.Equal(TargetPlatform.Postgres, remote.Platform);
        Assert.Equal("verify-full", remote.SslMode);
        Assert.False(remote.TrustServerCertificate);
    }

    private static string FindRepositoryFile(params string[] path)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine([directory.FullName, .. path]);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"Could not locate repository file: {string.Join('/', path)}");
    }

    private static string WriteTemp(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"targets-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, content);
        return path;
    }

    private static SqlHarnessSafetyException LoadError(string content) =>
        Assert.Throws<SqlHarnessSafetyException>(() => Load(content));

    private static IReadOnlyDictionary<string, TargetProfile> Load(string content)
    {
        var path = WriteTemp(content);
        try { return ProfileStore.Load(path); }
        finally { File.Delete(path); }
    }
}