using System.Security.AccessControl;
using System.Text.Json;

using SqlHarness.Cli;
using SqlHarness.Core;
using SqlHarness.Core.Targets;

namespace SqlHarness.Tests.Cli;

[Collection(SqlHarnessHomeCollection.Name)]
public sealed class TargetsCommandTests : IDisposable
{
    private const string Legacy = """
        {
          "epic-uat": { "server": "tcp:uat.example,1433", "database": "epic_{country}", "vars": { "country": "pl|ro" }, "auth": "azure-cli", "environment": "uat" },
          "logs": { "server": "tcp:uat.example,1433", "database": "logs", "vars": {}, "auth": "azure-cli" },
          "pg-prod": { "engine": "postgres", "server": "pg.example", "database": "app", "vars": {}, "auth": "sql", "sqlUser": "u", "passwordEnvVar": "P",
                       "sslMode": "verify-full", "environment": "Production", "mutations": { "mode": "operator", "writer": { "sameAsReader": true } } },
          "fabric": { "server": "x.datawarehouse.fabric.microsoft.com", "database": "sales", "vars": {}, "auth": "ad-default", "environment": "uat" }
        }
        """;

    private readonly string? _originalHome = Environment.GetEnvironmentVariable("SQLHARNESS_HOME");
    private readonly string _home = Directory.CreateTempSubdirectory("sqlharness-targets-").FullName;

    public TargetsCommandTests() => Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _home);

    private string TargetsPath => Path.Combine(_home, "targets.json");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _originalHome);
        Directory.Delete(_home, true);
    }

    [Fact]
    public async Task Migrate_converts_every_profile_and_keeps_a_backup()
    {
        File.WriteAllText(TargetsPath, Legacy);

        var (exitCode, output) = await Run("targets", "migrate", "--environment", "logs=uat");

        Assert.True(exitCode == 0, output);
        Assert.Contains("epic-uat -> uat/epic/{country}", output, StringComparison.Ordinal);
        Assert.Contains("Environment 'Production' is guarded", output, StringComparison.Ordinal);
        Assert.Equal(Legacy, File.ReadAllText(TargetsPath + ".legacy.bak"));
        var profiles = ProfileStore.Load(TargetsPath);
        Assert.Equal(["Production/pg-prod", "uat/epic/{country}", "uat/fabric", "uat/logs"], profiles.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(profiles["uat/logs"].Connection, profiles["uat/epic/{country}"].Connection);
        Assert.Equal(TargetPlatform.Fabric, profiles["uat/fabric"].Platform);
        Assert.Equal("operator", profiles["Production/pg-prod"].Mutations!.Mode);
        Assert.DoesNotContain("measure", profiles["Production/pg-prod"].Policy!.Can);

        (exitCode, output) = await Run("targets", "migrate");
        Assert.Equal((int)SqlHarnessExitCode.Safety, exitCode);
        Assert.Contains("nothing to migrate", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"database\": \"app-{env}\", \"vars\": { \"env\": \"[a-z]+\" }", "Variable 'env' selects an environment. Split the profile")]
    [InlineData("\"database\": \"app-{slot}\", \"vars\": { \"slot\": \"^(uat|prod)$\" }", "Variable 'slot' selects an environment. Split the profile")]
    [InlineData("\"database\": \"app-{slot}\", \"vars\": { \"slot\": \"Uat|Prod\" }", "Variable 'slot' selects an environment. Split the profile")]
    [InlineData("\"database\": \"app-{slot}\", \"vars\": { \"slot\": \"uat-pl|prod-pl\" }", "Variable 'slot' selects an environment. Split the profile")]
    [InlineData("\"database\": \"app-{slot}\", \"vars\": { \"slot\": \"uat1|prod1\" }", "Variable 'slot' selects an environment. Split the profile")]
    [InlineData("\"database\": \"app-{slot}\", \"vars\": { \"slot\": \"pl_(?:UAT|x)\\\\.db\" }", "Variable 'slot' selects an environment. Split the profile")]
    [InlineData("\"database\": \"app-{slot}\", \"vars\": { \"slot\": \"[Uu]at-pl\" }", "Variable 'slot' selects an environment. Split the profile")]
    [InlineData("\"database\": \"app-{slot}\", \"vars\": { \"slot\": \"p(rod|rd)\" }", "Variable 'slot' selects an environment. Split the profile")]
    [InlineData("\"database\": \"app\", \"vars\": {}", "--environment p=")]
    public async Task Migrate_refuses_the_whole_file_when_one_profile_is_ambiguous(string fields, string reason)
    {
        var environment = fields.Contains("{}", StringComparison.Ordinal) ? string.Empty : ", \"environment\": \"uat\"";
        var legacy = $$"""
            { "good": { "server": "s", "database": "d", "vars": {}, "auth": "integrated", "environment": "uat" },
              "p": { "server": "s", {{fields}}, "auth": "integrated"{{environment}} } }
            """;
        File.WriteAllText(TargetsPath, legacy);

        var (exitCode, output) = await Run("targets", "migrate");

        Assert.Equal((int)SqlHarnessExitCode.Safety, exitCode);
        Assert.Contains("refused p", output, StringComparison.Ordinal);
        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.Equal(legacy, File.ReadAllText(TargetsPath));
        Assert.Single(Directory.GetFiles(_home));
    }

    [Theory]
    [InlineData("pl|ro|attest")]
    [InlineData("(?!prod)[a-z]{3}")]
    [InlineData("(?<test>[a-z]{2})[0-9]")]
    public void Migrate_accepts_a_rule_whose_text_names_no_environment(string rule)
    {
        var result = TargetsMigration.Convert(System.Text.Encoding.UTF8.GetBytes($$"""
            { "p": { "server": "s", "database": "d-{slot}", "vars": { "slot": "{{rule}}" }, "auth": "integrated", "environment": "uat" } }
            """), new Dictionary<string, string>());

        Assert.Empty(result.Refused);
    }

    [Theory]
    [InlineData("prod-eu", "guarded")]
    [InlineData("prod1", "guarded")]
    [InlineData("EU_Live", "guarded")]
    [InlineData("pre-prod", "guarded")]
    [InlineData("uat", "open")]
    [InlineData("product", "open")]
    public async Task Migrate_prints_the_protection_it_chose_for_every_environment(string environment, string protection)
    {
        File.WriteAllText(TargetsPath, $$"""
            { "p": { "server": "s", "database": "d", "vars": {}, "auth": "integrated", "environment": "{{environment}}" } }
            """);

        var (exitCode, output) = await Run("targets", "migrate");

        Assert.Equal(0, exitCode);
        Assert.Contains($"note: Environment '{environment}' is {protection}:", output, StringComparison.Ordinal);
        Assert.Equal(protection, TargetProtectionNames.Format(Assert.Single(ProfileStore.Load(TargetsPath)).Value.Protection));
    }

    [Fact]
    public void Migrate_separates_addresses_that_differ_only_in_variable_names()
    {
        static string Profile(string name, string variable) =>
            $$""" "{{name}}": { "server": "s", "database": "d-{{{variable}}}", "vars": { "{{variable}}": "[0-9]" }, "auth": "integrated", "environment": "uat" } """;
        static TargetsMigrationResult Convert(params string[] profiles) => TargetsMigration.Convert(
            System.Text.Encoding.UTF8.GetBytes("{" + string.Join(',', profiles) + "}"), new Dictionary<string, string>());

        var renamed = Convert(Profile("uat-epic", "country"), Profile("epic-uat", "tenant"));
        Assert.Equal(["uat/epic/{country}", "uat/epic-uat/{tenant}"], renamed.Migrated.Select(target => target.Address));

        var refused = Convert(Profile("epic app", "country"), Profile("epic-app", "tenant"));
        Assert.Null(refused.Document);
        Assert.Contains("same shape", Assert.Single(refused.Refused).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Migrate_never_writes_a_temporary_file_that_is_less_private_than_the_original()
    {
        File.WriteAllText(TargetsPath, Legacy);
        if (OperatingSystem.IsWindows())
        {
            var security = new FileInfo(TargetsPath).GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(TargetsPath).SetAccessControl(security);
        }
        else
            File.SetUnixFileMode(TargetsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var expected = Permissions(TargetsPath);
        string? temporary = null;

        TargetsMigration.Replace(TargetsPath, "{}"u8.ToArray(), File.ReadAllBytes(TargetsPath), temp => temporary = Permissions(temp));

        Assert.Equal(expected, temporary);
        Assert.Equal(expected, Permissions(TargetsPath));

        static string Permissions(string path) => OperatingSystem.IsWindows()
            // AI only records how the list was written; protection (P) and the entries decide who has access.
            ? new FileInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access).Replace("D:PAI", "D:P", StringComparison.Ordinal)
            : File.GetUnixFileMode(path).ToString();
    }

    [Fact]
    public async Task Migrate_reports_a_rule_that_is_only_broad_enough_for_an_environment()
    {
        File.WriteAllText(TargetsPath, """
            { "p": { "server": "s", "database": "d-{tenant}", "vars": { "tenant": "[a-z]{3,20}" }, "auth": "integrated", "environment": "uat" } }
            """);

        var (exitCode, output) = await Run("targets", "migrate", "--dry-run");

        Assert.Equal(0, exitCode);
        Assert.Contains("broad enough to accept an environment name", output, StringComparison.Ordinal);
        Assert.Contains("\"uat/p/{tenant}\"", output, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(_home));
    }

    [Fact]
    public async Task List_shows_addresses_and_policy_without_connection_details()
    {
        File.WriteAllText(TargetsPath, TestTargets.Document("""
            { "uat/{country}": { "server": "secret-host", "database": "d", "auth": "integrated", "vars": { "country": "secret-rule" } },
              "prod/logs": { "server": "secret-host", "database": "d", "auth": "integrated", "protection": "guarded" } }
            """));

        var (exitCode, text) = await Run("targets", "list");
        var (_, json) = await Run("targets", "list", "--json");

        Assert.Equal(0, exitCode);
        Assert.Contains("prod/logs  [guarded, sqlserver]  query, snapshot, watch", text, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        var targets = document.RootElement.GetProperty("targets").EnumerateArray().ToArray();
        Assert.Equal("prod/logs", targets[0].GetProperty("address").GetString());
        Assert.Equal("uat/{country}", targets[1].GetProperty("template").GetString());
        Assert.DoesNotContain("secret-", text + json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_of_a_legacy_file_names_the_migrate_command()
    {
        File.WriteAllText(TargetsPath, Legacy);

        var (exitCode, output) = await Run("targets", "list");

        Assert.Equal((int)SqlHarnessExitCode.Safety, exitCode);
        Assert.Contains("sqlharness targets migrate", output, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Output)> Run(params string[] arguments)
    {
        var output = new StringWriter();
        var exitCode = await SqlHarnessCli.Create(new UnusedModule(), output).RunAsync(arguments);
        return (exitCode, output.ToString());
    }

    private sealed class UnusedModule : ISqlHarnessModule
    {
        public Task<SqlHarnessOutcome> ExecuteAsync(SqlHarnessOperation operation, CancellationToken ct = default) =>
            throw new InvalidOperationException("targets commands are offline.");
    }
}