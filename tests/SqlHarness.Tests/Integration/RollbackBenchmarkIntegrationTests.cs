using Microsoft.Data.SqlClient;

using SqlHarness.Core;
using SqlHarness.Core.Auth;
using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;
using SqlHarness.Tests.Dashboard;

namespace SqlHarness.Tests.Integration;

public sealed class RollbackBenchmarkIntegrationTests
{
    [SqlServerIntegrationFact]
    [Trait("Category", "SqlServerIntegration")]
    public async Task Measure_and_compare_roll_back_every_insert_and_trigger_write()
    {
        await using var fixture = await Fixture.CreateAsync();
        var measure = await fixture.Module.ExecuteAsync(fixture.Measure(fixture.Insert, 10));
        Assert.True(measure.ExitCode == SqlHarnessExitCode.Success, measure.SafeError);
        var measureReport = Assert.IsType<SqlHarnessMeasureReport>(measure.Report);
        Assert.Equal(2, measureReport.MeasuredRunCount);
        var evidence = ArtifactStatementProjector.Project("measure", measure.BenchmarkRuns!);
        Assert.Equal(2, evidence.Statements.Select(statement => statement.Repetition).Distinct().Count());
        Assert.Contains(evidence.Statements, statement => statement.ShowplanLogicalReads > 0
            && statement.ShowplanPhysicalReads.HasValue && statement.CpuTimeMilliseconds.HasValue
            && statement.ElapsedTimeMilliseconds.HasValue);
        await fixture.AssertUnchangedAsync();

        var compare = await fixture.Module.ExecuteAsync(
            fixture.Compare(fixture.Insert, 10, baseline: fixture.Insert.Replace("@id", "2", StringComparison.Ordinal)));
        Assert.True(compare.ExitCode == SqlHarnessExitCode.Success, compare.SafeError);
        var compareReport = Assert.IsType<SqlHarnessCompareReport>(compare.Report);
        Assert.Equal(4, compareReport.MeasuredRunCount);
        Assert.Equal(ResultComparisonMode.Off, compareReport.Equivalence.Mode);
        await fixture.AssertUnchangedAsync();
    }

    [SqlServerIntegrationFact]
    [Trait("Category", "SqlServerIntegration")]
    public async Task Error_after_a_write_rolls_back_the_batch()
    {
        await using var fixture = await Fixture.CreateAsync();
        var outcome = await fixture.Module.ExecuteAsync(
            fixture.Measure(fixture.Insert + " THROW 51000, 'stop benchmark', 1;", 10));
        Assert.Equal(SqlHarnessExitCode.SqlExecution, outcome.ExitCode);
        Assert.Contains("stop benchmark", outcome.SafeError);
        await fixture.AssertUnchangedAsync();

        var compare = await fixture.Module.ExecuteAsync(
            fixture.Compare(fixture.Insert + " THROW 51000, 'stop benchmark', 1;", 10));
        Assert.Equal(SqlHarnessExitCode.SqlExecution, compare.ExitCode);
        Assert.Contains("stop benchmark", compare.SafeError);
        await fixture.AssertUnchangedAsync();
    }

    [SqlServerIntegrationFact]
    [Trait("Category", "SqlServerIntegration")]
    public async Task Timeout_after_a_write_rolls_back_the_batch()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync($"""
            ALTER TRIGGER {fixture.Trigger} ON {fixture.Table} AFTER INSERT AS
            IF EXISTS (SELECT 1 FROM inserted WHERE Id = 2) WAITFOR DELAY '00:00:04';
            """);
        var outcome = await fixture.Module.ExecuteAsync(fixture.Measure(fixture.Insert, 1));
        Assert.Equal(SqlHarnessExitCode.SqlExecution, outcome.ExitCode);
        Assert.Contains("timeout", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        await fixture.AssertUnchangedAsync();

        var compare = await fixture.Module.ExecuteAsync(
            fixture.Compare(fixture.Insert, 1, baseline: fixture.Insert.Replace("@id", "1", StringComparison.Ordinal)));
        Assert.Equal(SqlHarnessExitCode.SqlExecution, compare.ExitCode);
        Assert.Contains("timeout", compare.SafeError, StringComparison.OrdinalIgnoreCase);
        await fixture.AssertUnchangedAsync();
    }

    [SqlServerIntegrationFact]
    [Trait("Category", "SqlServerIntegration")]
    public async Task Cancellation_after_a_write_rolls_back_the_batch()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync($"ALTER TRIGGER {fixture.Trigger} ON {fixture.Table} AFTER INSERT AS WAITFOR DELAY '00:00:10';");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var outcome = await fixture.Module.ExecuteAsync(fixture.Measure(fixture.Insert, 15), cancellation.Token);
        Assert.Equal(SqlHarnessExitCode.SqlExecution, outcome.ExitCode);
        Assert.Contains("cancel", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        await fixture.AssertUnchangedAsync();
    }

    [SqlServerIntegrationFact]
    [Trait("Category", "SqlServerIntegration")]
    public async Task Trigger_cannot_commit_the_harness_transaction()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync($"ALTER TRIGGER {fixture.Trigger} ON {fixture.Table} AFTER INSERT AS BEGIN COMMIT; COMMIT; END;");
        var outcome = await fixture.Module.ExecuteAsync(fixture.Measure(fixture.Insert, 10));
        Assert.Equal(SqlHarnessExitCode.SqlExecution, outcome.ExitCode);
        Assert.Contains("COMMIT", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        await fixture.AssertUnchangedAsync();
    }

    [SqlServerIntegrationFact]
    [Trait("Category", "SqlServerIntegration")]
    public async Task Trigger_cannot_rollback_and_continue_outside_the_transaction()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync($"ALTER TRIGGER {fixture.Trigger} ON {fixture.Table} AFTER INSERT AS BEGIN ROLLBACK; INSERT {fixture.Audit} VALUES (9); END;");
        var outcome = await fixture.Module.ExecuteAsync(fixture.Measure(fixture.Insert, 10));
        Assert.Equal(SqlHarnessExitCode.SqlExecution, outcome.ExitCode);
        Assert.Contains("ROLLBACK", outcome.SafeError, StringComparison.OrdinalIgnoreCase);
        await fixture.AssertUnchangedAsync();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqlConnection _connection;
        private readonly TempHome _temp = new();
        private readonly string _suffix = Guid.NewGuid().ToString("N");
        private string Parent => $"dbo.Parent_{_suffix}";
        internal string Table => $"dbo.Sample_{_suffix}";
        internal string Audit => $"dbo.Audit_{_suffix}";
        internal string Trigger => $"dbo.SampleTrigger_{_suffix}";
        internal string Insert => $"INSERT {Table} (Id, ParentId) VALUES (@id, 1);";
        internal SqlTargetRequest Target { get; } = new("integration", new Dictionary<string, string>());
        internal SqlHarnessModule Module { get; }
        internal SqlHarnessRollbackDmlOptions Options { get; }

        private Fixture(string connectionString)
        {
            _connection = new SqlConnection(connectionString);
            var connection = new SqlConnectionStringBuilder(connectionString);
            var profile = new TargetProfile(connection.DataSource, connection.InitialCatalog,
                new Dictionary<string, string>(), "integrated",
                TrustServerCertificate: connection.TrustServerCertificate,
                Mutations: new ProfileMutations("operator", new MutationWriter(SameAsReader: true)));
            Options = new SqlHarnessRollbackDmlOptions(connection.InitialCatalog, new TestApprovalBroker(), "integration");
            Module = new SqlHarnessModule(new ConnectionFactory(connectionString),
                new CompareArtifactWriter(_temp.Path, () => DateTimeOffset.UtcNow),
                () => new Dictionary<string, TargetProfile> { ["integration"] = profile });
        }

        internal static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture(Environment.GetEnvironmentVariable(SqlServerIntegrationFactAttribute.Variable)!);
            await fixture._connection.OpenAsync();
            try
            {
                await fixture.ExecuteAsync($"""
                    CREATE TABLE {fixture.Parent} (Id int NOT NULL PRIMARY KEY);
                    INSERT {fixture.Parent} VALUES (1);
                    CREATE TABLE {fixture.Table} (Id int NOT NULL PRIMARY KEY, ParentId int NOT NULL REFERENCES {fixture.Parent}(Id));
                    CREATE TABLE {fixture.Audit} (Id int NOT NULL);
                    """);
                await fixture.ExecuteAsync($"""
                    CREATE TRIGGER {fixture.Trigger} ON {fixture.Table} AFTER INSERT AS
                    BEGIN
                        SET NOCOUNT ON;
                        INSERT {fixture.Audit} SELECT Id FROM inserted;
                    END;
                    """);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        internal SqlHarnessMeasureOperation Measure(string sql, int timeout) =>
            new(Target, null, sql, ["id:int=2"], timeout, 2) { RollbackDml = Options };

        internal SqlHarnessCompareOperation Compare(string candidate, int timeout, string? baseline = null) =>
            new(Target, null, baseline ?? Insert, candidate, ["id:int=2"], timeout, 2)
            {
                Context = new CompareContext("rolled-back-dml", "whole"),
                RollbackDml = Options,
            };

        internal async Task ExecuteAsync(string sql)
        {
            await using var command = new SqlCommand(sql, _connection);
            await command.ExecuteNonQueryAsync();
        }

        internal async Task AssertUnchangedAsync()
        {
            await using var command = new SqlCommand(
                $"SELECT (SELECT COUNT(*) FROM {Table}) + (SELECT COUNT(*) FROM {Audit});", _connection);
            Assert.Equal(0, await command.ExecuteScalarAsync());
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await ExecuteAsync($"DROP TABLE IF EXISTS {Table}, {Parent}, {Audit};");
            }
            finally
            {
                await _connection.DisposeAsync();
                _temp.Dispose();
            }
        }
    }

    private sealed class TestApprovalBroker : IMutationBrokerClient
    {
        public Task<MutationBrokerResult> SubmitAsync(MutationRequest request, IProgress<string>? progress, CancellationToken ct)
        {
            Assert.Equal("opaque", request.Tier);
            Assert.Equal(2, request.RollbackBenchmark?.Repeat);
            return Task.FromResult(new MutationBrokerResult(RollbackBenchmarkPolicy.Approved, null, null));
        }
    }

    private sealed class ConnectionFactory(string connectionString) : ISqlSessionFactory
    {
        public async Task<ISqlSession> ConnectAsync(ResolvedTarget target, CancellationToken ct)
        {
            var connection = new SqlConnection(connectionString);
            var messages = new SessionMessageBuffer();
            SqlInfoMessageEventHandler handler = (_, args) =>
            {
                foreach (SqlError error in args.Errors)
                    messages.Add(error.Number, error.Message);
            };
            connection.InfoMessage += handler;
            try
            {
                await connection.OpenAsync(ct);
                return new SqlClientSession(connection, messages, handler)
                {
                    Identity = new SqlHarnessTargetIdentityReport(
                        target.Server, target.Database, connection.DataSource, connection.Database, target.Mode),
                };
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
    }
}