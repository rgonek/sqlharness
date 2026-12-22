using Microsoft.Data.SqlClient;

using SqlHarness.Core;
using SqlHarness.Core.Auth;
using SqlHarness.Core.Targets;

namespace SqlHarness.Tests;

public sealed class FabricEndpointTests
{
    [Theory]
    [InlineData("example.datawarehouse.fabric.microsoft.com")]
    [InlineData("EXAMPLE.DATAWAREHOUSE.FABRIC.MICROSOFT.COM")]
    [InlineData("sub.example-1.datawarehouse.fabric.microsoft.com")]
    [InlineData("example.datawarehouse.fabric.microsoft.com,1433")]
    [InlineData("tcp:example.datawarehouse.fabric.microsoft.com,1433")]
    [InlineData("TCP:example.datawarehouse.fabric.microsoft.com")]
    [InlineData("example.datawarehouse.fabric.microsoft.com.")]
    [InlineData("  example.datawarehouse.fabric.microsoft.com  ")]
    public void Detects_valid_fabric_sql_endpoints(string server)
    {
        Assert.True(FabricEndpoint.IsFabricSqlEndpoint(server));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("x.datawarehouse.fabric.microsoft.com.example.org")]
    [InlineData("datawarehouse.fabric.microsoft.com")]
    [InlineData(".datawarehouse.fabric.microsoft.com")]
    [InlineData("notdatawarehouse.fabric.microsoft.com")]
    [InlineData("a..b.datawarehouse.fabric.microsoft.com")]
    [InlineData("tcp:evil:1433.datawarehouse.fabric.microsoft.com")]
    [InlineData("user@host.datawarehouse.fabric.microsoft.com")]
    [InlineData("host;extra.datawarehouse.fabric.microsoft.com")]
    [InlineData("-bad.datawarehouse.fabric.microsoft.com")]
    [InlineData("bad-.datawarehouse.fabric.microsoft.com")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.datawarehouse.fabric.microsoft.com")]
    [InlineData("example.datawarehouse.fabric.microsoft.com\\sqlexpress")]
    [InlineData("np:example.datawarehouse.fabric.microsoft.com")]
    [InlineData("example.datawarehouse.fabric.microsoft.com,0")]
    [InlineData("example.datawarehouse.fabric.microsoft.com,65536")]
    [InlineData("example.datawarehouse.fabric.microsoft.com,999999")]
    [InlineData("example.datawarehouse.fabric.microsoft.com,notaport")]
    [InlineData("example.datawarehouse.fabric.microsoft.com,")]
    [InlineData("example.database.windows.net")]
    [InlineData("localhost,1433")]
    public void Rejects_lookalike_and_non_fabric_endpoints(string? server)
    {
        Assert.False(FabricEndpoint.IsFabricSqlEndpoint(server));
    }

    [Fact]
    public void Resolved_target_detection_applies_only_to_sql_server_engine()
    {
        var fabricSql = new ResolvedTarget(
            "example.datawarehouse.fabric.microsoft.com",
            "AnalyticsDb",
            AuthSpec.Parse("ad-default", null, null, false),
            "profile",
            SqlEngine.SqlServer);
        var postgresWithSameHost = new ResolvedTarget(
            "example.datawarehouse.fabric.microsoft.com",
            "AnalyticsDb",
            AuthSpec.Parse("sql", "u", "P", false),
            "profile",
            SqlEngine.Postgres);

        Assert.True(FabricEndpoint.IsFabricSqlEndpoint(fabricSql));
        Assert.False(FabricEndpoint.IsFabricSqlEndpoint(postgresWithSameHost));
    }

    [Theory]
    [InlineData("example.datawarehouse.fabric.microsoft.com")]
    [InlineData("tcp:example.datawarehouse.fabric.microsoft.com,1433")]
    public async Task Production_wiring_disables_pooling_and_selects_fabric_cleanup(string server)
    {
        var auth = AuthSpec.Parse("ad-default", null, null, false);
        var connectionString = auth.BuildConnectionString(server, "SampleLakehouse", 30);
        var builder = new SqlConnectionStringBuilder(connectionString);
        Assert.False(builder.Pooling);

        var cleanupSql = string.Empty;
        var clearPoolCalls = 0;
        var connection = new SqlConnection(connectionString);
        await using (var session = SqlClientSessionFactory.CreateSession(
            connection,
            new SessionMessageBuffer(),
            (_, _) => { },
            cleanupOverride: (sql, _) =>
            {
                cleanupSql = sql;
                return Task.FromResult(false);
            },
            clearPool: _ => clearPoolCalls++))
        {
            var warnings = await session.EndLogicalBatchAsync(CancellationToken.None);
            Assert.Empty(warnings);
            Assert.Equal(0, clearPoolCalls);
        }

        Assert.Equal(1, clearPoolCalls);
        Assert.Equal(SqlClientSession.FabricCleanupSql, cleanupSql);
    }

    [Fact]
    public async Task Production_wiring_keeps_pooling_and_sql_server_cleanup_for_non_fabric()
    {
        var auth = AuthSpec.Parse("integrated", null, null, false);
        var connectionString = auth.BuildConnectionString("example.database.windows.net,1433", "AppDb", 30);
        var builder = new SqlConnectionStringBuilder(connectionString);
        Assert.True(builder.Pooling);

        var cleanupSql = string.Empty;
        var clearPoolCalls = 0;
        var connection = new SqlConnection(connectionString);
        await using (var session = SqlClientSessionFactory.CreateSession(
            connection,
            new SessionMessageBuffer(),
            (_, _) => { },
            cleanupOverride: (sql, _) =>
            {
                cleanupSql = sql;
                return Task.FromResult(false);
            },
            clearPool: _ => clearPoolCalls++))
        {
            var warnings = await session.EndLogicalBatchAsync(CancellationToken.None);
            Assert.Empty(warnings);
        }

        Assert.Equal(0, clearPoolCalls);
        Assert.Contains("sys.sp_cursor_list", cleanupSql, StringComparison.Ordinal);
        Assert.Contains("@@FETCH_STATUS", cleanupSql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fabric_cleanup_avoids_cursor_syntax_and_discards_connection_on_disposal()
    {
        var cleanupSql = string.Empty;
        var clearPoolCalls = 0;
        await using (var session = CreateSession(
            isFabric: true,
            cleanup: (sql, _) =>
            {
                cleanupSql = sql;
                return Task.FromResult(false);
            },
            clearPool: _ => clearPoolCalls++))
        {
            var warnings = await session.EndLogicalBatchAsync(CancellationToken.None);

            Assert.Empty(warnings);
            Assert.Equal(0, clearPoolCalls);
        }

        Assert.Equal(1, clearPoolCalls);
        Assert.Contains("@@TRANCOUNT", cleanupSql, StringComparison.Ordinal);
        Assert.Contains("ROLLBACK TRANSACTION", cleanupSql, StringComparison.Ordinal);
        Assert.DoesNotContain("@@FETCH_STATUS", cleanupSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sp_cursor_list", cleanupSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CURSOR", cleanupSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("XACT_STATE", cleanupSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Fabric_cleanup_rolls_back_open_transaction_with_warning_and_discards_connection()
    {
        var clearPoolCalls = 0;
        await using (var session = CreateSession(
            isFabric: true,
            cleanup: (_, _) => Task.FromResult(true),
            clearPool: _ => clearPoolCalls++))
        {
            var warnings = await session.EndLogicalBatchAsync(CancellationToken.None);

            Assert.Equal([SqlSessionLogicalBatch.OpenTransactionRolledBack], warnings);
        }

        Assert.Equal(1, clearPoolCalls);
    }

    [Fact]
    public async Task Fabric_cleanup_failure_is_never_swallowed_and_discards_connection()
    {
        var clearPoolCalls = 0;
        await using var session = CreateSession(
            isFabric: true,
            cleanup: (_, _) => Task.FromException<bool>(new InvalidOperationException("rollback failed")),
            clearPool: _ => clearPoolCalls++);

        var exception = await Assert.ThrowsAsync<SessionCleanupException>(() =>
            session.EndLogicalBatchAsync(CancellationToken.None));

        Assert.Equal("open transaction could not be rolled back; connection discarded", exception.Message);
        Assert.Equal([SqlClientSession.ConnectionDiscardedWarning], exception.Warnings);
        Assert.Equal(1, clearPoolCalls);
    }

    [Fact]
    public async Task Fabric_timeout_discards_connection_with_timeout_and_discard_warnings()
    {
        var clearPoolCalls = 0;
        await using var session = CreateSession(
            isFabric: true,
            execute: (_, _) => Task.FromException<ISqlReader>(new TimeoutException("command timed out")),
            cleanup: (_, _) => Task.FromResult(false),
            clearPool: _ => clearPoolCalls++);

        var exception = await Assert.ThrowsAsync<SessionCleanupException>(() =>
            BenchmarkRunner.ExecuteRawAsync(
                session,
                new SqlExecutionCommand("SELECT 1", [], 1),
                null,
                CancellationToken.None));

        Assert.Equal("open transaction could not be rolled back; connection discarded", exception.Message);
        Assert.Equal(
            [SqlClientSession.BatchTimeoutWarning, SqlClientSession.ConnectionDiscardedWarning],
            exception.Warnings);
        Assert.Equal(1, clearPoolCalls);
    }

    [Fact]
    public async Task Fabric_session_disposal_discards_connection_even_without_batch_cleanup()
    {
        var clearPoolCalls = 0;
        var session = CreateSession(
            isFabric: true,
            clearPool: _ => clearPoolCalls++);

        await session.DisposeAsync();

        Assert.Equal(1, clearPoolCalls);
    }

    [Fact]
    public async Task Fabric_session_allows_multiple_batches_within_same_session_and_clears_pool_on_disposal()
    {
        var clearPoolCalls = 0;
        var cleanupCalls = 0;
        var session = CreateSession(
            isFabric: true,
            cleanup: (_, _) =>
            {
                cleanupCalls++;
                return Task.FromResult(false);
            },
            clearPool: _ => clearPoolCalls++);

        await session.EndLogicalBatchAsync(CancellationToken.None);
        await session.EndLogicalBatchAsync(CancellationToken.None);
        Assert.Equal(0, clearPoolCalls);
        await session.DisposeAsync();

        Assert.Equal(2, cleanupCalls);
        Assert.Equal(1, clearPoolCalls);
    }

    [Fact]
    public async Task Sql_server_cleanup_remains_unchanged_and_does_not_clear_pool_on_success()
    {
        var cleanupSql = string.Empty;
        var clearPoolCalls = 0;
        var session = CreateSession(
            isFabric: false,
            cleanup: (sql, _) =>
            {
                cleanupSql = sql;
                return Task.FromResult(false);
            },
            clearPool: _ => clearPoolCalls++);

        var warnings = await session.EndLogicalBatchAsync(CancellationToken.None);
        await session.DisposeAsync();

        Assert.Empty(warnings);
        Assert.Equal(0, clearPoolCalls);
        Assert.Contains("sys.sp_cursor_list", cleanupSql, StringComparison.Ordinal);
        Assert.Contains("@@FETCH_STATUS", cleanupSql, StringComparison.Ordinal);
        Assert.Contains("IF @@TRANCOUNT > 0", cleanupSql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Measure_on_fabric_fails_with_clear_error_before_connecting(bool dryRun)
    {
        var factory = new TrackingSessionFactory();
        var module = new SqlHarnessModule(factory, FabricProfiles);
        var operation = new SqlHarnessMeasureOperation(
            new SqlTargetRequest("fabric-sample", new Dictionary<string, string>()),
            SetupSql: null,
            QuerySql: "SELECT 1 AS x;",
            Parameters: [],
            TimeoutSeconds: 30,
            Repeat: 2)
        {
            DryRun = dryRun,
        };

        var outcome = await module.ExecuteAsync(operation);

        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal(0, factory.ConnectCalls);
        Assert.Contains("not supported", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fabric", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Measure_with_parameter_sets_and_unsafe_direct_on_fabric_fail_before_connecting()
    {
        var factory = new TrackingSessionFactory();
        var module = new SqlHarnessModule(factory, FabricProfiles);
        var operation = new SqlHarnessMeasureOperation(
            new SqlTargetRequest(
                Profile: null,
                Vars: new Dictionary<string, string>(),
                UnsafeDirect: true,
                Server: "example.datawarehouse.fabric.microsoft.com",
                Database: "SampleLakehouse",
                Auth: "ad-default"),
            SetupSql: null,
            QuerySql: "SELECT @n AS x;",
            Parameters: [],
            TimeoutSeconds: 30,
            Repeat: 2)
        {
            ParameterSets =
            [
                new SqlHarnessParameterSetInput("small", ["n:int=1"]),
                new SqlHarnessParameterSetInput("large", ["n:int=100"]),
            ],
        };

        var outcome = await module.ExecuteAsync(operation);

        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal(0, factory.ConnectCalls);
        Assert.Contains("not supported", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fabric", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compare_on_fabric_fails_with_clear_error_before_connecting(bool dryRun)
    {
        var factory = new TrackingSessionFactory();
        var module = new SqlHarnessModule(factory, FabricProfiles);
        var operation = new SqlHarnessCompareOperation(
            new SqlTargetRequest("fabric-sample", new Dictionary<string, string>()),
            SetupSql: null,
            BaselineSql: "SELECT 1 AS x;",
            CandidateSql: "SELECT 1 AS x;",
            Parameters: [],
            TimeoutSeconds: 30,
            Repeat: 2,
            CompareResults: ResultComparisonMode.Ordered)
        {
            Context = new CompareContext("fabric-check", "whole"),
            DryRun = dryRun,
        };

        var outcome = await module.ExecuteAsync(operation);

        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal(0, factory.ConnectCalls);
        Assert.Contains("not supported", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fabric", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Compare_matrix_on_fabric_fails_with_clear_error_before_connecting()
    {
        var factory = new TrackingSessionFactory();
        var module = new SqlHarnessModule(factory, FabricProfiles);
        var operation = new SqlHarnessCompareMatrixOperation(
            new SqlTargetRequest("fabric-sample", new Dictionary<string, string>()),
            SetupSql: null,
            BaselineSql: "SELECT @n AS x;",
            CandidateSql: "SELECT @n AS x;",
            Parameters: [],
            Matrix: "n:int=1,2",
            TimeoutSeconds: 30,
            Repeat: 2,
            CompareResults: ResultComparisonMode.Ordered)
        {
            Context = new CompareContext("fabric-check", "whole"),
        };

        var outcome = await module.ExecuteAsync(operation);

        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal(0, factory.ConnectCalls);
        Assert.Contains("not supported", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fabric", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Query_on_fabric_succeeds_with_parameters_row_limit_and_batch_cleanup()
    {
        var factory = new TrackingSessionFactory(rowCount: 3);
        var module = new SqlHarnessModule(factory, FabricProfiles);
        var operation = new SqlHarnessQueryOperation(
            new SqlTargetRequest("fabric-sample", new Dictionary<string, string>()),
            Sql: "SELECT @x AS x;",
            Parameters: ["x:int=42"],
            TimeoutSeconds: 30,
            MaxRows: 2,
            AllowMutation: false,
            ConfirmDatabase: null);

        var outcome = await module.ExecuteAsync(operation);

        Assert.Equal(SqlHarnessExitCode.Success, outcome.ExitCode);
        Assert.Equal(1, factory.ConnectCalls);
        Assert.Equal(1, factory.LastSession!.EndLogicalBatchCalls);
        var report = Assert.IsType<SqlHarnessQueryReport>(outcome.Report);
        Assert.Single(report.ResultSets);
        Assert.Equal(3, report.ResultSets[0].RowCount);
        Assert.Equal(2, report.ResultSets[0].Rows.Count);
        Assert.Equal(1, report.ResultSets[0].OmittedRowCount);
        Assert.Equal(42, report.ResultSets[0].Rows[0][0]);
    }

    [Fact]
    public async Task Query_on_fabric_still_enforces_read_only_safety_before_connecting()
    {
        var factory = new TrackingSessionFactory();
        var module = new SqlHarnessModule(factory, FabricProfiles);
        var operation = new SqlHarnessQueryOperation(
            new SqlTargetRequest("fabric-sample", new Dictionary<string, string>()),
            Sql: "DELETE FROM dbo.Events;",
            Parameters: [],
            TimeoutSeconds: 30,
            MaxRows: 10,
            AllowMutation: false,
            ConfirmDatabase: null);

        var outcome = await module.ExecuteAsync(operation);

        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal(0, factory.ConnectCalls);
    }

    [Fact]
    public async Task Tvp_parameters_on_fabric_fail_before_connecting_across_query_snapshot_and_watch()
    {
        var tvp = new SqlHarnessParameterInput("Ids", "dbo.IdList", null) { Kind = "tvp", Rows = [["1"]] };
        var factory = new TrackingSessionFactory();
        var module = new SqlHarnessModule(factory, FabricProfiles, snapshotStore: new InMemorySnapshotStore());
        var target = new SqlTargetRequest("fabric-sample", new Dictionary<string, string>());

        var queryOutcome = await module.ExecuteAsync(new SqlHarnessQueryOperation(
            target, "SELECT * FROM @Ids;", [], 30, 10, false, null)
        {
            TypedParameters = [tvp],
        });
        var snapshotOutcome = await module.ExecuteAsync(new SqlHarnessSnapshotOperation(
            target, "SELECT * FROM @Ids;", [], 30, 10, "snap-1", Diff: false, Force: true)
        {
            TypedParameters = [tvp],
        });
        var watchOp = new SqlHarnessWatchOperation(
            target, "SELECT * FROM @Ids;", [], 30, 10, Until: null, UntilUnchanged: 2,
            Interval: TimeSpan.FromSeconds(1), MaxDuration: TimeSpan.FromSeconds(10), HistoryLimit: 10)
        {
            TypedParameters = [tvp],
        };
        var watchOutcome = await module.ExecuteAsync(watchOp);
        using var ndjsonWriter = new StringWriter();
        var watchNdjsonOutcome = await module.ExecuteWatchNdjsonAsync(watchOp, ndjsonWriter);

        foreach (var outcome in new[] { queryOutcome, snapshotOutcome, watchOutcome, watchNdjsonOutcome })
        {
            Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
            Assert.Contains("Table-valued parameters", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Fabric", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(0, factory.ConnectCalls);
    }

    [Fact]
    public async Task Snapshot_and_watch_succeed_on_fabric_profile()
    {
        var factory = new TrackingSessionFactory();
        var store = new InMemorySnapshotStore();
        var module = new SqlHarnessModule(factory, FabricProfiles, watchClock: new InstantWatchClock(), snapshotStore: store);
        var target = new SqlTargetRequest("fabric-sample", new Dictionary<string, string>());

        var snapshotOutcome = await module.ExecuteAsync(new SqlHarnessSnapshotOperation(
            target, "SELECT 1 AS x;", [], 30, 10, "fabric-snap", Diff: false, Force: true));
        Assert.Equal(SqlHarnessExitCode.Success, snapshotOutcome.ExitCode);
        Assert.Equal(1, factory.LastSession!.EndLogicalBatchCalls);

        var watchOutcome = await module.ExecuteAsync(new SqlHarnessWatchOperation(
            target, "SELECT 1 AS x;", [], 30, 10, Until: null, UntilUnchanged: 2,
            Interval: TimeSpan.FromSeconds(1), MaxDuration: TimeSpan.FromSeconds(10), HistoryLimit: 10));
        Assert.Equal(SqlHarnessExitCode.Success, watchOutcome.ExitCode);
        var watchReport = Assert.IsType<SqlHarnessWatchReport>(watchOutcome.Report);
        Assert.Equal(3, watchReport.PollCount);
        Assert.Equal(3, factory.LastSession!.EndLogicalBatchCalls);
    }

    [Fact]
    public void Capabilities_mentions_fabric_limits_in_sql_server_summary_and_guidance()
    {
        var capabilities = SqlHarnessCapabilitiesProvider.Get(SqlEngine.SqlServer, "fabric-sample");
        Assert.Contains("Fabric", capabilities.Engines[0].Summary, StringComparison.Ordinal);
        Assert.Contains("TVPs", capabilities.Engines[0].Summary, StringComparison.Ordinal);
        Assert.Contains("Fabric", capabilities.EngineGuidance!.Fabric, StringComparison.Ordinal);
        Assert.Contains("TVPs", capabilities.EngineGuidance!.Fabric, StringComparison.Ordinal);

        var postgres = SqlHarnessCapabilitiesProvider.Get(SqlEngine.Postgres, "pg-sample");
        Assert.Null(postgres.EngineGuidance!.Fabric);
    }

    private static IReadOnlyDictionary<string, TargetProfile> FabricProfiles() =>
        new Dictionary<string, TargetProfile>(StringComparer.Ordinal)
        {
            ["fabric-sample"] = new TargetProfile(
                Server: "example.datawarehouse.fabric.microsoft.com",
                Database: "SampleLakehouse",
                Vars: new Dictionary<string, string>(),
                Auth: "ad-default"),
        };

    private static SqlClientSession CreateSession(
        bool isFabric,
        Func<SqlExecutionCommand, CancellationToken, Task<ISqlReader>>? execute = null,
        Func<string, CancellationToken, Task<bool>>? cleanup = null,
        Action<SqlConnection>? clearPool = null) =>
        new(
            new SqlConnection(),
            new SessionMessageBuffer(),
            (_, _) => { },
            execute,
            cleanup,
            clearPool,
            isFabric);

    private sealed class TrackingSessionFactory(int rowCount = 1) : ISqlSessionFactory
    {
        public int ConnectCalls { get; private set; }
        public ScalarSession? LastSession { get; private set; }

        public Task<ISqlSession> ConnectAsync(ResolvedTarget target, CancellationToken ct)
        {
            ConnectCalls++;
            LastSession = new ScalarSession(target, rowCount);
            return Task.FromResult<ISqlSession>(LastSession);
        }
    }

    private sealed class ScalarSession(ResolvedTarget target, int rowCount) : ISqlSession
    {
        public int EndLogicalBatchCalls { get; private set; }
        public IReadOnlyList<SessionMessage> Messages => [];
        public SqlHarnessTargetIdentityReport Identity { get; set; } =
            new(target.Server, target.Database, target.Server, target.Database, target.Mode);

        public Task<ISqlReader> ExecuteReaderAsync(SqlExecutionCommand command, CancellationToken ct)
        {
            object value = command.Parameters.Count > 0 ? command.Parameters[0].Value : 1;
            return Task.FromResult<ISqlReader>(new MultiRowScalarReader(value, rowCount));
        }

        public Task<IReadOnlyList<string>> EndLogicalBatchAsync(CancellationToken ct)
        {
            EndLogicalBatchCalls++;
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MultiRowScalarReader(object value, int rowCount) : ISqlReader
    {
        private int _reads;
        public int FieldCount => 1;
        public int RecordsAffected => -1;
        public string GetName(int ordinal) => "x";
        public Type GetFieldType(int ordinal) => value.GetType();
        public bool GetAllowNull(int ordinal) => false;
        public object GetValue(int ordinal) => value;
        public Task<bool> ReadAsync(CancellationToken ct) => Task.FromResult(_reads++ < rowCount);
        public Task<bool> NextResultAsync(CancellationToken ct) => Task.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InMemorySnapshotStore : ISnapshotStore
    {
        private readonly Dictionary<string, SnapshotDocument> _docs = new(StringComparer.Ordinal);
        public SnapshotDocument Load(string name) =>
            _docs.TryGetValue(name, out var doc) ? doc : throw new FileNotFoundException(name);
        public void Save(string name, SnapshotDocument document, bool force) => _docs[name] = document;
    }

    private sealed class InstantWatchClock : IWatchClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;
        public IWatchBudget StartBudget(TimeSpan budget, CancellationToken ct) => new UnlimitedBudget(ct);

        private sealed class UnlimitedBudget(CancellationToken ct) : IWatchBudget
        {
            public TimeSpan Remaining => TimeSpan.FromMinutes(1);
            public bool IsExpired => false;
            public CancellationToken Token => ct;
            public void Dispose() { }
        }
    }
}