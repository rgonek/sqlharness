using SqlHarness.Core;
using SqlHarness.Core.Auth;
using SqlHarness.Core.Postgres;
using SqlHarness.Core.Targets;
using SqlHarness.Tests.Postgres;

namespace SqlHarness.Tests.Targets;

public sealed class TargetResolverTests
{
    private static readonly IReadOnlyDictionary<string, TargetProfile> Profiles =
        new Dictionary<string, TargetProfile>
        {
            ["prod-eu"] = new(
                "contoso.database.windows.net",
                "contoso-{tenant}-{env}",
                new Dictionary<string, string>
                {
                    ["tenant"] = "^[a-z0-9]{3,20}$",
                    ["env"] = "^(dev|test|uat)$",
                },
                "ad-default"),
        };

    [Fact]
    public void Profile_without_engine_resolves_sqlserver()
    {
        var target = TargetResolver.Resolve(
            new SqlTargetRequest("prod-eu", new Dictionary<string, string>
            {
                ["tenant"] = "acme",
                ["env"] = "uat",
            }),
            Profiles);
        Assert.Equal(SqlEngine.SqlServer, target.Engine);
    }

    [Fact]
    public void Postgres_sql_profile_resolves_postgres_engine()
    {
        var profiles = new Dictionary<string, TargetProfile>
        {
            ["local-pg"] = new(
                "localhost,5432",
                "appdb",
                new Dictionary<string, string>(),
                "sql",
                SqlUser: "sqlharness",
                PasswordEnvVar: "SQLHARNESS_PG_PASSWORD",
                TrustServerCertificate: true,
                Engine: "postgres"),
        };
        var target = TargetResolver.Resolve(new SqlTargetRequest("local-pg", new Dictionary<string, string>()), profiles);
        Assert.Equal(SqlEngine.Postgres, target.Engine);
        Assert.Equal(AuthStrategy.Sql, target.Auth.Strategy);
    }

    [Theory]
    [InlineData("ad-default")]
    [InlineData("azure-cli")]
    [InlineData("integrated")]
    public void Postgres_rejects_non_sql_auth(string auth)
    {
        var profiles = new Dictionary<string, TargetProfile>
        {
            ["pg"] = new("localhost,5432", "appdb", new Dictionary<string, string>(), auth, Engine: "postgres"),
        };
        var error = Assert.Throws<SqlHarnessSafetyException>(
            () => TargetResolver.Resolve(new SqlTargetRequest("pg", new Dictionary<string, string>()), profiles));
        Assert.Contains("sql", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Direct_postgres_requires_engine_postgres()
    {
        var target = TargetResolver.Resolve(
            new SqlTargetRequest(
                null, new Dictionary<string, string>(),
                Server: "localhost,5432", Database: "appdb", Auth: "sql",
                UnsafeDirect: true, SqlUser: "u", PasswordEnvVar: "P",
                TrustServerCertificate: true, Engine: "postgres"),
            new Dictionary<string, TargetProfile>());
        Assert.Equal(SqlEngine.Postgres, target.Engine);
        Assert.Equal("direct", target.Mode);
    }

    [Fact]
    public void Resolves_profile_template_with_validated_vars()
    {
        var request = new SqlTargetRequest("prod-eu", new Dictionary<string, string>
        {
            ["tenant"] = "acme",
            ["env"] = "uat",
        });

        var target = TargetResolver.Resolve(request, Profiles);

        Assert.Equal("contoso.database.windows.net", target.Server);
        Assert.Equal("contoso-acme-uat", target.Database);
        Assert.Equal(AuthStrategy.AdDefault, target.Auth.Strategy);
        Assert.Equal("profile", target.Mode);
    }

    [Theory]
    [InlineData("missing", "Unknown target 'missing'.")]
    public void Rejects_unknown_profile(string profile, string expected) =>
        AssertSafety(new SqlTargetRequest(profile, EmptyVars()), expected);

    [Fact]
    public void Rejects_missing_var()
    {
        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(
            new SqlTargetRequest("prod-eu", new Dictionary<string, string> { ["tenant"] = "acme" }),
            Profiles));

        Assert.Equal("Target 'prod-eu' needs a value for: env.", error.Message);
    }

    [Fact]
    public void Rejects_extra_var() =>
        AssertSafety(new SqlTargetRequest("prod-eu", new Dictionary<string, string>
        {
            ["tenant"] = "acme",
            ["env"] = "uat",
            ["extra"] = "value",
        }), "not in the address");

    [Fact]
    public void Rejects_regex_mismatch() =>
        AssertSafety(new SqlTargetRequest("prod-eu", new Dictionary<string, string>
        {
            ["tenant"] = "ACME",
            ["env"] = "uat",
        }), "tenant");

    [Fact]
    public void Rejects_unresolved_placeholder()
    {
        var profiles = new Dictionary<string, TargetProfile>
        {
            ["broken"] = new("server", "db-{undeclared}", EmptyVars(), "integrated"),
        };

        AssertSafety(new SqlTargetRequest("broken", EmptyVars()), "placeholder", profiles);
    }

    [Fact]
    public void Rejects_invalid_profile_regex_without_echoing_pattern()
    {
        const string secretPattern = "SECRET[";
        var profiles = new Dictionary<string, TargetProfile>
        {
            ["broken"] = new("server", "db-{tenant}", new Dictionary<string, string> { ["tenant"] = secretPattern }, "integrated"),
        };

        var error = Assert.Throws<SqlHarnessSafetyException>(() =>
            TargetResolver.Resolve(new SqlTargetRequest("broken", new Dictionary<string, string> { ["tenant"] = "x" }), profiles));
        Assert.DoesNotContain(secretPattern, error.ToString());
    }

    [Fact]
    public void Invalid_profile_auth_is_rejected_without_echoing_config_value()
    {
        const string secretAuth = "SECRET_AUTH_STRATEGY";
        var profiles = new Dictionary<string, TargetProfile>
        {
            ["broken"] = new("server", "database", EmptyVars(), secretAuth),
        };

        var error = Assert.Throws<SqlHarnessSafetyException>(() =>
            TargetResolver.Resolve(new SqlTargetRequest("broken", EmptyVars()), profiles));

        Assert.Contains("authentication strategy", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretAuth, error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void Regex_timeout_is_sanitized_without_value_or_inner_exception()
    {
        const string secretSuffix = "SECRET_TIMEOUT_VALUE";
        var profiles = new Dictionary<string, TargetProfile>
        {
            ["slow"] = new(
                "server",
                "db-{tenant}",
                new Dictionary<string, string> { ["tenant"] = "^(a+)+$" },
                "integrated"),
        };
        var value = new string('a', 100_000) + secretSuffix;

        var error = Assert.Throws<SqlHarnessSafetyException>(() =>
            TargetResolver.Resolve(
                new SqlTargetRequest("slow", new Dictionary<string, string> { ["tenant"] = value }),
                profiles));

        Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretSuffix, error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void Resolves_direct_target()
    {
        var request = new SqlTargetRequest(null, EmptyVars(), "server", "database", "integrated", true);

        var target = TargetResolver.Resolve(request, Profiles);

        Assert.Equal("server", target.Server);
        Assert.Equal("database", target.Database);
        Assert.Equal(AuthStrategy.Integrated, target.Auth.Strategy);
        Assert.Equal("direct", target.Mode);
    }

    [Theory]
    [InlineData("azure-cli", AuthStrategy.AzureCli)]
    [InlineData("ad-default", AuthStrategy.AdDefault)]
    [InlineData("integrated", AuthStrategy.Integrated)]
    public void Resolves_each_non_sql_direct_auth_strategy(string auth, AuthStrategy expected)
    {
        var request = new SqlTargetRequest(null, EmptyVars(), "server", "database", auth, true);

        Assert.Equal(expected, TargetResolver.Resolve(request, Profiles).Auth.Strategy);
    }

    [Fact]
    public void Resolves_direct_sql_auth_with_password_environment_variable()
    {
        const string passwordVariable = "SQLHARNESS_TEST_PASSWORD";
        Environment.SetEnvironmentVariable(passwordVariable, "test-only-password");
        try
        {
            var request = new SqlTargetRequest(
                null, EmptyVars(), "server", "database", "sql", true,
                SqlUser: "agent", PasswordEnvVar: passwordVariable);

            var target = TargetResolver.Resolve(request, Profiles);

            Assert.Equal(AuthStrategy.Sql, target.Auth.Strategy);
            Assert.Equal("agent", target.Auth.SqlUser);
            Assert.Equal(passwordVariable, target.Auth.PasswordEnvVar);
        }
        finally
        {
            Environment.SetEnvironmentVariable(passwordVariable, null);
        }
    }

    [Theory]
    [InlineData(null, "PASSWORD", "user")]
    [InlineData("agent", null, "password")]
    public void Rejects_direct_sql_auth_with_missing_fields(string? user, string? passwordVariable, string expected)
    {
        var request = new SqlTargetRequest(
            null, EmptyVars(), "server", "database", "sql", true,
            SqlUser: user, PasswordEnvVar: passwordVariable);

        AssertSafety(request, expected);
    }

    [Fact]
    public void Preserves_direct_trust_server_certificate_flag()
    {
        var request = new SqlTargetRequest(
            null, EmptyVars(), "server", "database", "integrated", true,
            TrustServerCertificate: true);

        Assert.True(TargetResolver.Resolve(request, Profiles).Auth.TrustServerCertificate);
    }

    [Theory]
    [InlineData("agent", null, false)]
    [InlineData(null, "PASSWORD", false)]
    [InlineData(null, null, true)]
    [InlineData("", null, false)]
    [InlineData(null, "", false)]
    public void Supplied_direct_auth_without_profile_or_unsafe_direct_requires_unsafe_direct(
        string? user, string? passwordVariable, bool trust)
    {
        var request = new SqlTargetRequest(
            null, EmptyVars(),
            SqlUser: user,
            PasswordEnvVar: passwordVariable,
            TrustServerCertificate: trust);

        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(request, Profiles));
        Assert.Equal("Direct target options require --unsafe-direct.", error.Message);
    }

    [Theory]
    [InlineData("agent", null, false)]
    [InlineData(null, "PASSWORD", false)]
    [InlineData(null, null, true)]
    [InlineData("", null, false)]
    [InlineData(null, "", false)]
    public void Rejects_direct_auth_fields_in_profile_mode(string? user, string? passwordVariable, bool trust)
    {
        var request = new SqlTargetRequest(
            "prod-eu",
            new Dictionary<string, string> { ["tenant"] = "acme", ["env"] = "uat" },
            SqlUser: user,
            PasswordEnvVar: passwordVariable,
            TrustServerCertificate: trust);

        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(request, Profiles));
        Assert.Equal("A target address cannot be combined with direct target options.", error.Message);
    }

    [Fact]
    public void Rejects_direct_without_unsafe_direct() =>
        AssertSafety(new SqlTargetRequest(null, EmptyVars(), "server", "database", "integrated"), "unsafe-direct");

    [Fact]
    public void Rejects_direct_with_vars() =>
        AssertSafety(new SqlTargetRequest(null, new Dictionary<string, string> { ["tenant"] = "acme" }, "server", "database", "integrated", true), "vars");

    [Fact]
    public void Rejects_direct_without_auth() =>
        AssertSafety(new SqlTargetRequest(null, EmptyVars(), "server", "database", null, true), "auth");

    [Fact]
    public void Rejects_profile_combined_with_server() =>
        AssertSafety(new SqlTargetRequest("prod-eu", EmptyVars(), "server"), "target address");

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("not-an-engine")]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_profile_combined_with_supplied_engine(string engine)
    {
        var request = new SqlTargetRequest(
            "prod-eu",
            new Dictionary<string, string> { ["tenant"] = "acme", ["env"] = "uat" },
            Engine: engine);

        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(request, Profiles));

        Assert.Equal("A target address cannot be combined with direct target options.", error.Message);
        if (!string.IsNullOrWhiteSpace(engine))
            Assert.DoesNotContain(engine, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("not-an-engine")]
    [InlineData("")]
    [InlineData("   ")]
    public void Supplied_engine_without_unsafe_direct_requires_unsafe_direct(string engine)
    {
        var request = new SqlTargetRequest(null, EmptyVars(), Engine: engine);

        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(request, Profiles));

        Assert.Equal("Direct target options require --unsafe-direct.", error.Message);
        if (!string.IsNullOrWhiteSpace(engine))
            Assert.DoesNotContain(engine, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unsafe_direct_with_only_an_engine_is_an_incomplete_target() =>
        AssertSafety(new SqlTargetRequest(null, EmptyVars(), UnsafeDirect: true, Engine: "postgres"), "--server");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("sqlserver")]
    public void Blank_or_omitted_direct_engine_resolves_sqlserver(string? engine)
    {
        var request = new SqlTargetRequest(
            null, EmptyVars(), "server", "database", "integrated", true, Engine: engine);

        Assert.Equal(SqlEngine.SqlServer, TargetResolver.Resolve(request, Profiles).Engine);
    }

    [Fact]
    public void Unknown_direct_engine_is_rejected_without_echoing_the_value()
    {
        const string secret = "engine-secret-never-emit";
        var request = new SqlTargetRequest(
            null, EmptyVars(), "server", "database", "integrated", true, Engine: secret);

        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(request, Profiles));

        Assert.Equal("Unknown engine.", error.Message);
        Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Profile_plus_unknown_engine_is_rejected_before_connect()
    {
        const string secret = "engine-secret-never-emit";
        var factory = new CountingSessionFactory();
        var module = new SqlHarnessModule(factory, () => Profiles);
        var request = new SqlTargetRequest(
            "prod-eu",
            new Dictionary<string, string> { ["tenant"] = "acme", ["env"] = "uat" },
            Engine: secret);

        var outcome = await module.ExecuteAsync(
            new SqlHarnessQueryOperation(request, "SELECT 1", [], 30, 50, false, null));

        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal(0, factory.Connects);
        Assert.DoesNotContain(secret, outcome.SafeError ?? string.Empty, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("server", "")]
    [InlineData("server", "   ")]
    [InlineData("database", "")]
    [InlineData("database", "   ")]
    [InlineData("auth", "")]
    [InlineData("auth", "   ")]
    public void Rejects_profile_combined_with_supplied_empty_or_whitespace_direct_field(
        string field,
        string value)
    {
        var request = field switch
        {
            "server" => new SqlTargetRequest("prod-eu", EmptyVars(), Server: value),
            "database" => new SqlTargetRequest("prod-eu", EmptyVars(), Database: value),
            "auth" => new SqlTargetRequest("prod-eu", EmptyVars(), Auth: value),
            _ => throw new InvalidOperationException(),
        };

        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(request, Profiles));
        Assert.Equal("A target address cannot be combined with direct target options.", error.Message);
    }

    [Theory]
    [InlineData("server", "")]
    [InlineData("server", "   ")]
    [InlineData("database", "")]
    [InlineData("database", "   ")]
    [InlineData("auth", "")]
    [InlineData("auth", "   ")]
    public void Classifies_supplied_direct_field_without_unsafe_as_direct_combination(
        string field,
        string value)
    {
        var request = field switch
        {
            "server" => new SqlTargetRequest(null, EmptyVars(), Server: value),
            "database" => new SqlTargetRequest(null, EmptyVars(), Database: value),
            "auth" => new SqlTargetRequest(null, EmptyVars(), Auth: value),
            _ => throw new InvalidOperationException(),
        };

        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(request, Profiles));
        Assert.Equal("Direct target options require --unsafe-direct.", error.Message);
    }

    [Fact]
    public void Rejects_neither_profile_nor_direct_target() =>
        AssertSafety(new SqlTargetRequest(null, EmptyVars()), "target");

    [Fact]
    public void Rejects_terminal_newline_regex_bypass()
    {
        var request = new SqlTargetRequest("prod-eu", new Dictionary<string, string>
        {
            ["tenant"] = "acme\n",
            ["env"] = "uat",
        });

        AssertSafety(request, "tenant");
    }

    [Fact]
    public void Rejects_null_vars_dictionary_without_null_reference_exception()
    {
        var error = Assert.Throws<SqlHarnessSafetyException>(() =>
            TargetResolver.Resolve(new SqlTargetRequest("prod-eu", null!), Profiles));

        Assert.Contains("vars", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rejects_null_var_value_without_null_reference_exception()
    {
        var request = new SqlTargetRequest("prod-eu", new Dictionary<string, string>
        {
            ["tenant"] = null!,
            ["env"] = "uat",
        });

        AssertSafety(request, "tenant");
    }

    [Fact]
    public void Legacy_postgres_profile_has_no_transport_member()
    {
        var profiles = PostgresProfile(trust: true, sslMode: null, root: null);
        var target = TargetResolver.Resolve(new SqlTargetRequest("pg", new Dictionary<string, string>()), profiles);
        Assert.Null(target.Transport);
        Assert.Equal(PostgresTransportPolicy.Legacy, PostgresTransportPolicy.Label(target));
    }

    [Fact]
    public void Explicit_verify_full_profile_maps_onto_resolved_transport()
    {
        var pem = TestCertificates.WritePem();
        try
        {
            var target = TargetResolver.Resolve(
                new SqlTargetRequest("pg", new Dictionary<string, string>()),
                PostgresProfile(trust: false, sslMode: "verify-full", root: pem));
            Assert.NotNull(target.Transport);
            Assert.Equal(PostgresSslMode.VerifyFull, target.Transport.Mode);
            Assert.Equal(pem, target.Transport.RootCertificate);
            Assert.Equal(PostgresTransportPolicy.Explicit, PostgresTransportPolicy.Label(target));
        }
        finally { File.Delete(pem); }
    }

    [Fact]
    public void Profile_ssl_mode_that_contradicts_trust_is_rejected()
    {
        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(
            new SqlTargetRequest("pg", new Dictionary<string, string>()),
            PostgresProfile(trust: false, sslMode: "disable", root: null)));
        Assert.Equal(PostgresTransportPolicy.ContradictsTrust, error.Message);
    }

    [Fact]
    public void Direct_postgres_without_ssl_fields_stays_legacy()
    {
        var target = TargetResolver.Resolve(
            new SqlTargetRequest(
                null, EmptyVars(), "db.example.test", "appdb", "sql", true,
                SqlUser: "u", PasswordEnvVar: "P", Engine: "postgres"),
            new Dictionary<string, TargetProfile>());
        Assert.Null(target.Transport);
        Assert.Equal("direct", target.Mode);
    }

    [Fact]
    public void Direct_postgres_maps_ssl_mode_and_root_certificate()
    {
        var pem = TestCertificates.WritePem();
        try
        {
            var target = TargetResolver.Resolve(
                new SqlTargetRequest(
                    null, EmptyVars(), "db.example.test", "appdb", "sql", true,
                    SqlUser: "u", PasswordEnvVar: "P", TrustServerCertificate: false,
                    Engine: "postgres", SslMode: "verify-ca", RootCertificate: pem),
                new Dictionary<string, TargetProfile>());
            Assert.Equal(PostgresSslMode.VerifyCa, target.Transport!.Mode);
            Assert.Equal(pem, target.Transport.RootCertificate);
        }
        finally { File.Delete(pem); }
    }

    [Fact]
    public void Direct_disable_requires_trust_server_certificate()
    {
        var accepted = TargetResolver.Resolve(
            new SqlTargetRequest(
                null, EmptyVars(), "192.0.2.10", "appdb", "sql", true,
                SqlUser: "u", PasswordEnvVar: "P", TrustServerCertificate: true,
                Engine: "postgres", SslMode: "disable"),
            new Dictionary<string, TargetProfile>());
        Assert.Equal(PostgresSslMode.Disable, accepted.Transport!.Mode);

        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(
            new SqlTargetRequest(
                null, EmptyVars(), "192.0.2.10", "appdb", "sql", true,
                SqlUser: "u", PasswordEnvVar: "P",
                Engine: "postgres", SslMode: "disable"),
            new Dictionary<string, TargetProfile>()));
        Assert.Equal(PostgresTransportPolicy.ContradictsTrust, error.Message);
    }

    [Fact]
    public void Direct_sql_server_rejects_postgres_transport_fields_without_echoing_them()
    {
        const string secret = "ssl-mode-must-not-leak";
        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(
            new SqlTargetRequest(
                null, EmptyVars(), "server", "database", "integrated", true, SslMode: secret),
            new Dictionary<string, TargetProfile>()));
        Assert.Equal(PostgresTransportPolicy.SqlServerFields, error.Message);
        Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Ssl_mode_combined_with_a_profile_is_a_direct_option()
    {
        var error = Assert.Throws<SqlHarnessSafetyException>(() => TargetResolver.Resolve(
            new SqlTargetRequest(
                "prod-eu",
                new Dictionary<string, string> { ["tenant"] = "acme", ["env"] = "uat" },
                SslMode: "require"),
            Profiles));
        Assert.Equal("A target address cannot be combined with direct target options.", error.Message);
    }

    private static Dictionary<string, TargetProfile> PostgresProfile(bool trust, string? sslMode, string? root) =>
        new()
        {
            ["pg"] = new(
                "db.example.test",
                "appdb",
                new Dictionary<string, string>(),
                "sql",
                SqlUser: "u",
                PasswordEnvVar: "P",
                TrustServerCertificate: trust,
                Engine: "postgres",
                SslMode: sslMode,
                RootCertificate: root),
        };

    private static IReadOnlyDictionary<string, string> EmptyVars() => new Dictionary<string, string>();

    private sealed class CountingSessionFactory : ISqlSessionFactory
    {
        public int Connects { get; private set; }

        public Task<ISqlSession> ConnectAsync(ResolvedTarget target, CancellationToken ct)
        {
            Connects++;
            throw new InvalidOperationException("ConnectAsync must not run.");
        }
    }

    private static void AssertSafety(
        SqlTargetRequest request,
        string message,
        IReadOnlyDictionary<string, TargetProfile>? profiles = null) =>
        Assert.Contains(message, Assert.ThrowsAny<SqlHarnessSafetyException>(() =>
            TargetResolver.Resolve(request, profiles ?? Profiles)).Message, StringComparison.OrdinalIgnoreCase);
}