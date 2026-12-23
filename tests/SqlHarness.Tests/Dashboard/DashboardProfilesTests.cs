using System.Net;
using System.Text;
using System.Text.Json;

using SqlHarness.Dashboard;

namespace SqlHarness.Tests.Dashboard;

public sealed class DashboardProfilesTests
{
    private static string TargetsPath(TempHome home) => Path.Combine(home.Path, "targets.json");

    [WindowsFact]
    public async Task Put_requires_guard_and_rejects_duplicate_members_and_stale_revision()
    {
        using var home = new TempHome();
        var path = TargetsPath(home);
        File.WriteAllText(path, TestTargets.Document("""{ "dev/p": { "server": "s", "database": "d", "auth": "integrated" } }"""));
        await using var dashboard = await DashboardServerTests.StartAuthenticated(home);
        var (server, client) = dashboard;
        var revision = JsonDocument.Parse(await client.GetStringAsync("/api/profiles")).RootElement.GetProperty("revision").GetString();
        using var noHeader = new HttpRequestMessage(HttpMethod.Put, "/api/profiles") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(noHeader)).StatusCode);
        using var anonymous = new HttpClient { BaseAddress = server.BaseUri };
        using var noCookie = Request("{}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(noCookie)).StatusCode);
        using var foreign = Request("{}");
        foreign.Headers.Add("Origin", "http://attacker.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(foreign)).StatusCode);
        using var badHost = Request("{}");
        badHost.Headers.Host = $"attacker.example:{server.Port}";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badHost)).StatusCode);
        using var oversized = Request(new string('x', 1024 * 1024 + 1));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(oversized)).StatusCode);
        using var unknown = Request("{\"name\":\"p\",\"expectedRevision\":\"x\",\"target\":{},\"path\":\"elsewhere\"}");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(unknown)).StatusCode);
        using var nestedDuplicate = Request("{\"name\":\"p\",\"expectedRevision\":\"x\",\"target\":{\"connection\":\"s\",\"CONNECTION\":\"t\"}}");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(nestedDuplicate)).StatusCode);
        using var duplicate = Request("{\"name\":\"p\",\"name\":\"p\"}");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(duplicate)).StatusCode);
        var body = JsonSerializer.Serialize(new { name = "dev/p", expectedRevision = revision, target = new { connection = "c1", database = "new" } });
        var invalidConnection = JsonSerializer.Serialize(new { name = "dev/p", expectedRevision = revision, target = new { connection = "missing", database = "d" } });
        using var invalid = Request(invalidConnection);
        var invalidResponse = await client.SendAsync(invalid);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
        Assert.Equal("connection", JsonDocument.Parse(await invalidResponse.Content.ReadAsStringAsync()).RootElement.GetProperty("errors")[0].GetProperty("field").GetString());
        using var valid = Request(body);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(valid)).StatusCode);
        using var stale = Request(body);
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(stale)).StatusCode);
        Assert.Contains("\"database\":\"new\"", File.ReadAllText(path));
    }

    [Fact]
    public async Task Guard_rejects_before_attempting_to_read_locked_file()
    {
        using var home = new TempHome();
        var path = TargetsPath(home);
        File.WriteAllText(path, "secret marker");
        await using var dashboard = await DashboardServerTests.StartAuthenticated(home);
        var (server, client) = dashboard;
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var anonymous = new HttpClient { BaseAddress = server.BaseUri };
        using var rejected = Request("{}");
        var response = await anonymous.SendAsync(rejected);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("secret marker", await response.Content.ReadAsStringAsync());
        using var guarded = Request("{\"name\":\"p\",\"expectedRevision\":\"x\",\"target\":{\"connection\":\"c1\",\"database\":\"d\"}}");
        var failure = await client.SendAsync(guarded);
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        Assert.DoesNotContain("secret marker", await failure.Content.ReadAsStringAsync());
    }

    private static HttpRequestMessage Request(string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/profiles") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-SqlHarness-Dashboard", "1");
        return request;
    }

    [Fact]
    public async Task Profiles_report_inherited_policy_and_follow_global_changes()
    {
        using var home = new TempHome();
        File.WriteAllText(TargetsPath(home), TestTargets.Document("""
            { "staging/p": { "server": "s", "database": "d", "auth": "integrated",
              "mutations": { "writer": { "sameAsReader": true } } } }
            """));
        var config = Path.Combine(home.Path, "config.json");
        File.WriteAllText(config, """{ "mutations": { "defaultMode": "operator" } }""");
        await using var dashboard = await DashboardServerTests.StartAuthenticated(home);
        var (_, client) = dashboard;
        var profile = JsonDocument.Parse(await client.GetStringAsync("/api/profiles")).RootElement.GetProperty("profiles")[0];
        Assert.Equal("operator", profile.GetProperty("mutationMode").GetString());
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("configuredMode").ValueKind);
        Assert.Equal("global", profile.GetProperty("modeSource").GetString());
        Assert.Equal("operator", profile.GetProperty("inheritedMode").GetString());
        Assert.False(profile.GetProperty("inheritedWriterConfigured").GetBoolean());
        Assert.True(profile.GetProperty("writerConfigured").GetBoolean());
        File.WriteAllText(config, """{ "mutations": { "defaultMode": "yolo" } }""");
        profile = JsonDocument.Parse(await client.GetStringAsync("/api/profiles")).RootElement.GetProperty("profiles")[0];
        Assert.Equal("yolo", profile.GetProperty("effectiveMode").GetString());
        Assert.True(profile.GetProperty("productionAcknowledgementRequired").GetBoolean());
    }

    [Fact]
    public async Task Profiles_list_names_templates_and_auth_metadata()
    {
        using var home = new TempHome();
        File.WriteAllText(TargetsPath(home), TestTargets.Document("""
            {
              "uat/zeta": { "server": "localhost,1433", "database": "db", "auth": "integrated", "protection": "guarded", "policy": { "maxConcurrency": 2 } },
              "uat/pg/{country}": { "engine": "postgres", "server": "pg.example", "database": "app_{country}", "auth": "sql",
                      "sqlUser": "reader", "passwordEnvVar": "SQLH_TEST_PG_PASSWORD", "sslMode": "verify-full",
                      "vars": { "country": "pl|ro" } }
            }
            """));
        await using var dashboard = await DashboardServerTests.StartAuthenticated(home);
        var (_, client) = dashboard;

        var body = JsonDocument.Parse(await client.GetStringAsync("/api/profiles")).RootElement;

        Assert.Equal("valid", body.GetProperty("status").GetString());
        Assert.Equal(OperatingSystem.IsWindows(), body.GetProperty("editingSupported").GetBoolean());
        Assert.Equal(OperatingSystem.IsWindows() ? JsonValueKind.Null : JsonValueKind.String, body.GetProperty("editingUnavailableReason").ValueKind);
        var profiles = body.GetProperty("profiles").EnumerateArray().ToArray();
        Assert.Equal(["uat/pg/{country}", "uat/zeta"], profiles.Select(p => p.GetProperty("name").GetString()));
        Assert.Equal("postgres", profiles[0].GetProperty("engine").GetString());
        Assert.Equal("app_{country}", profiles[0].GetProperty("database").GetString());
        Assert.Equal("SQLH_TEST_PG_PASSWORD", profiles[0].GetProperty("passwordEnvVar").GetString());
        Assert.Equal("country", profiles[0].GetProperty("vars")[0].GetProperty("name").GetString());
        Assert.Equal("pl|ro", profiles[0].GetProperty("vars")[0].GetProperty("rule").GetString());
        Assert.Equal("sqlserver", profiles[1].GetProperty("platform").GetString());
        Assert.Equal("c1", profiles[1].GetProperty("connection").GetString());
        Assert.Equal("guarded", profiles[1].GetProperty("protection").GetString());
        Assert.Equal(["query", "snapshot", "watch"], profiles[1].GetProperty("can").EnumerateArray().Select(item => item.GetString()!));
        Assert.Equal(30, profiles[1].GetProperty("maxQueryTimeoutSeconds").GetInt32());
        Assert.Equal(2, profiles[1].GetProperty("maxConcurrency").GetInt32());
        Assert.Equal("never", profiles[1].GetProperty("inheritedMode").GetString());
    }

    [Theory]
    [InlineData("\"engine\": \"postgres\", \"sslMode\": \"verify-full\"", "verify-full")]
    [InlineData("\"engine\": \"postgres\", \"trustServerCertificate\": false", "require (legacy)")]
    [InlineData("\"engine\": \"postgres\", \"trustServerCertificate\": true", "disable (legacy)")]
    [InlineData("\"trustServerCertificate\": true", "trust server certificate")]
    [InlineData("\"trustServerCertificate\": false", "verify")]
    public async Task Profiles_report_the_effective_tls_label(string fields, string expected)
    {
        using var home = new TempHome();
        File.WriteAllText(TargetsPath(home), TestTargets.Document($$"""
            { "dev/p": { {{fields}}, "server": "s", "database": "d", "auth": "sql", "sqlUser": "u", "passwordEnvVar": "SQLH_TEST_TLS_PW" } }
            """));
        await using var dashboard = await DashboardServerTests.StartAuthenticated(home);
        var (_, client) = dashboard;

        var body = JsonDocument.Parse(await client.GetStringAsync("/api/profiles")).RootElement;

        Assert.Equal("valid", body.GetProperty("status").GetString());
        Assert.Equal(expected, body.GetProperty("profiles")[0].GetProperty("tls").GetString());
    }

    [Fact]
    public async Task Profiles_expose_mutation_policy_without_writer_environment_values()
    {
        using var home = new TempHome();
        File.WriteAllText(TargetsPath(home), TestTargets.Document("""
            { "staging/p": { "server": "s", "database": "d", "auth": "integrated",
                     "mutations": { "mode": "yolo", "acknowledgeProductionYolo": true,
                                    "writer": { "sqlUser": "writer", "passwordEnvVar": "SQLH_WRITER_PASSWORD" } } } }
            """));
        await using var dashboard = await DashboardServerTests.StartAuthenticated(home);
        var (_, client) = dashboard;

        var text = await client.GetStringAsync("/api/profiles");
        var profile = JsonDocument.Parse(text).RootElement.GetProperty("profiles")[0];

        Assert.Equal("staging", profile.GetProperty("environment").GetString());
        Assert.Equal("yolo", profile.GetProperty("mutationMode").GetString());
        Assert.Equal("separate", profile.GetProperty("mutationWriterKind").GetString());
        Assert.True(profile.GetProperty("acknowledgeProductionYolo").GetBoolean());
        Assert.Equal("SQLH_WRITER_PASSWORD", profile.GetProperty("editableTarget").GetProperty("policy").GetProperty("mutations").GetProperty("writer").GetProperty("passwordEnvVar").GetString());
    }

    [Fact]
    public async Task Profiles_never_contain_password_values()
    {
        using var home = new TempHome();
        var variable = "SQLH_TEST_PW_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "SQLH_PASSWORD_VALUE_MARKER");
        try
        {
            File.WriteAllText(TargetsPath(home), TestTargets.Document($$"""
                { "dev/p": { "server": "s", "database": "d", "auth": "sql", "sqlUser": "u", "passwordEnvVar": "{{variable}}" } }
                """));
            await using var dashboard = await DashboardServerTests.StartAuthenticated(home);
            var (_, client) = dashboard;

            var text = await client.GetStringAsync("/api/profiles");

            Assert.Contains(variable, text);
            Assert.DoesNotContain("SQLH_PASSWORD_VALUE_MARKER", text);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task Legacy_file_is_invalid_and_names_the_migrate_command()
    {
        using var home = new TempHome();
        File.WriteAllText(TargetsPath(home), "{\"p\":{\"server\":\"s\",\"database\":\"d\",\"auth\":\"integrated\",\"vars\":{}}}");
        await using var dashboard = await DashboardServerTests.StartAuthenticated(home);
        var (_, client) = dashboard;
        var response = JsonDocument.Parse(await client.GetStringAsync("/api/profiles")).RootElement;
        Assert.Equal("invalid", response.GetProperty("status").GetString());
        Assert.Contains("sqlharness targets migrate", response.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, response.GetProperty("revision").ValueKind);
        Assert.Empty(response.GetProperty("profiles").EnumerateArray());
    }

    [Fact]
    public async Task Missing_and_invalid_files_return_empty_lists_without_file_content()
    {
        using var home = new TempHome();
        await using var dashboard = await DashboardServerTests.StartAuthenticated(home);
        var (_, client) = dashboard;

        var missing = JsonDocument.Parse(await client.GetStringAsync("/api/profiles")).RootElement;
        Assert.Equal("missing", missing.GetProperty("status").GetString());
        Assert.Empty(missing.GetProperty("profiles").EnumerateArray());

        File.WriteAllText(TargetsPath(home), "{ \"SQLH_TARGET_MARKER\": ");
        var text = await client.GetStringAsync("/api/profiles");
        Assert.Contains("\"status\":\"invalid\"", text);
        Assert.DoesNotContain("SQLH_TARGET_MARKER", text);
        Assert.DoesNotContain(home.Path.Replace("\\", "\\\\"), text);
    }

    [Fact]
    public void Inherited_writer_is_reported_apart_from_the_writer_of_the_target()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                { "connections": { "c": { "platform": "sqlserver", "server": "s", "auth": "integrated" } },
                  "environments": { "dev": { "protection": "open", "policy": { "mutations": { "writer": { "sameAsReader": true } } } }, "uat": { "protection": "open" } },
                  "targets": { "dev/own": { "connection": "c", "database": "d", "policy": { "mutations": { "mode": "operator", "writer": { "sqlUser": "w", "passwordEnvVar": "P" } } } },
                               "uat/own": { "connection": "c", "database": "d", "policy": { "mutations": { "mode": "operator", "writer": { "sameAsReader": true } } } } } }
                """);

            var profiles = DashboardProfiles.Read(path).Profiles.ToDictionary(profile => profile.Name, StringComparer.Ordinal);

            Assert.True(profiles["dev/own"].InheritedWriterConfigured);
            Assert.True(profiles["uat/own"].WriterConfigured);
            Assert.False(profiles["uat/own"].InheritedWriterConfigured);
        }
        finally { File.Delete(path); }
    }
}