using SqlHarness.Core.Journal;
using SqlHarness.Core.Targets;

namespace SqlHarness.Core;

/// <summary>Every slot of the connection stayed in use for the whole queue time. Nothing was sent to the database.</summary>
internal sealed class ConnectionBusyException(string connection, int limit, int queuedSeconds)
    : DescribedSafetyException(
        "busy",
        $"Connection '{connection}' already runs {limit} operation(s), its configured limit. Waited {queuedSeconds} seconds.",
        "Nothing was executed. Retry after a running operation finishes, or run calls to this connection one at a time.");

/// <summary>
/// Optional cross-process concurrency limit per configured connection. A slot is a file held open with
/// <see cref="FileShare.None"/>, the same pattern as the dashboard lock, so CLI and MCP processes share
/// one limit and the operating system releases a slot when its process dies.
/// </summary>
internal static class ConnectionSlots
{
    internal const string DirectoryName = "slots";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Returns null when no limit applies. Direct targets have no connection entry and are not limited.</summary>
    internal static async Task<IDisposable?> AcquireAsync(ResolvedTarget target, ConcurrencyConfig config, CancellationToken ct)
    {
        var limit = target.Policy?.MaxConcurrency ?? (config.MaxPerConnection > 0 ? config.MaxPerConnection : null);
        if (limit is not { } count || target.Connection is not { } connection)
            return null;

        var directory = Path.Combine(SqlHarnessPaths.Home, DirectoryName);
        try
        {
            SqlHarnessPaths.EnsureHomeFor(directory);
            Directory.CreateDirectory(directory);
            OwnerOnlyFiles.Directory(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A limit the operator asked for must not silently disappear.
            throw new SqlHarnessSafetyException("The concurrency limit cannot be enforced because the slots directory is unavailable.");
        }

        var queued = TimeProvider.System.GetTimestamp();
        while (true)
        {
            // From the top down: a target with a lower limit on the same connection finds slot 0 free longest.
            for (var index = count - 1; index >= 0; index--)
                if (TryOpen(Path.Combine(directory, $"{connection}.{index}")) is { } slot)
                    return slot;
            if (TimeProvider.System.GetElapsedTime(queued) >= TimeSpan.FromSeconds(config.QueueSeconds))
                throw new ConnectionBusyException(connection, count, config.QueueSeconds);
            await Task.Delay(RetryDelay, ct);
        }
    }

    private static FileStream? TryOpen(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            return new FileStream(path, options);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}