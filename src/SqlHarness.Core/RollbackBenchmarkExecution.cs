using System.Data;

using SqlHarness.Core.Dialect;
using SqlHarness.Core.Journal;
using SqlHarness.Core.Mutations;

namespace SqlHarness.Core;

internal static class RollbackBenchmarkExecution
{
    private const int CleanupTimeoutSeconds = 30;

    internal static async Task<T> RunAsync<T>(
        SqlServerDialect dialect, ISqlSession session, SessionState? state,
        Func<CancellationToken, Task<T>> execute, CancellationToken ct)
    {
        if (session is not SqlClientSession sqlSession || state is null)
            throw new InvalidOperationException("Rollback benchmarks require a SQL Server session with captured options.");

        var begin = FormattableString.Invariant($"""
            IF @@TRANCOUNT <> 0 THROW 50000, 'Expected a session without an active transaction.', 1;
            SET LOCK_TIMEOUT {RollbackBenchmarkPolicy.LockTimeoutMilliseconds};
            SET DEADLOCK_PRIORITY LOW;
            BEGIN TRANSACTION;
            SELECT CURRENT_TRANSACTION_ID();
            """);

        long transactionId;
        try
        {
            await using var reader = await session.ExecuteReaderAsync(new SqlExecutionCommand(begin, [], 5), ct);
            if (!await reader.ReadAsync(ct) || reader.GetValue(0) is not long id)
                throw new InvalidOperationException("SQL Server returned no benchmark transaction ID.");
            transactionId = id;
            while (await reader.NextResultAsync(ct))
                while (await reader.ReadAsync(ct)) { }
            _ = session.ConsumeMessages(0);
        }
        catch (Exception exception)
        {
            // SQL Server may have started the transaction before the client saw the error.
            throw sqlSession.DiscardConnection(exception);
        }

        Exception? executionFailure = null;
        try
        {
            return await execute(ct);
        }
        catch (Exception exception)
        {
            executionFailure = exception;
            throw;
        }
        finally
        {
            // A SQL Server ATTENTION can leave the transaction open.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(CleanupTimeoutSeconds));
            // An unparameterized control batch avoids sp_executesql's transaction-count
            // mismatch error when the child batch deliberately closes its caller's transaction.
            var rollback = FormattableString.Invariant($"""
                IF @@TRANCOUNT = 0 OR CURRENT_TRANSACTION_ID() <> {transactionId}
                    THROW 50000, 'The benchmark transaction is missing or changed.', 1;
                ROLLBACK TRANSACTION;
                IF @@TRANCOUNT <> 0 THROW 50000, 'The benchmark transaction is still active.', 1;
                """);
            try
            {
                await BenchmarkCollector.ExecuteAndDrainAsync(
                    session, new SqlExecutionCommand(rollback, [], CleanupTimeoutSeconds), cleanup.Token);
                await dialect.RestoreSessionStateAsync(session, state, cleanup.Token);
            }
            catch (Exception exception)
            {
                throw sqlSession.DiscardConnection(exception, executionFailure);
            }
        }
    }

    internal static SqlExecutionCommand GuardedCommand(
        string sql, IReadOnlyList<SqlHarnessParameter> parameters, int timeoutSeconds)
    {
        // SQL Server blocks transaction-ending COMMIT and ROLLBACK inside INSERT EXEC.
        // Statistics enabled in the inner batch exclude the wrapper's cost.
        var names = parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bodyName = UniqueName(names, "@__sqlharness_body");
        var sinkName = UniqueName(names, "@__sqlharness_sink");
        var declarations = string.Join(", ", parameters.Select(parameter => $"{parameter.Name} {SqlTypes.Effective(parameter)}"));
        var arguments = parameters.Count == 0 ? string.Empty
            : $", N'{declarations}', " + string.Join(", ", parameters.Select(parameter => $"{parameter.Name} = {parameter.Name}"));
        var guard = $"""
            DECLARE {sinkName} TABLE (UnexpectedResult nvarchar(max));
            INSERT INTO {sinkName} EXEC sys.sp_executesql {bodyName}{arguments};
            IF EXISTS (SELECT 1 FROM {sinkName}) THROW 50000, 'A trigger returned rows during the rollback benchmark.', 1;
            """;
        var body = $"{SqlServerDialect.EnableStatistics}\n{sql}\n";
        return new SqlExecutionCommand(guard,
            [.. parameters, new SqlHarnessParameter(bodyName, SqlDbType.NVarChar, body, -1)], timeoutSeconds);
    }

    private static string UniqueName(HashSet<string> names, string name)
    {
        while (!names.Add(name))
            name += "_";
        return name;
    }
}