using SqlHarness.Core.Targets;

namespace SqlHarness.Core;

/// <summary>Target facts echoed to the caller once an operation resolved its target.</summary>
public sealed record SqlHarnessTargetEcho(string? Address, string? Environment, string Protection, string Database)
{
    public static SqlHarnessTargetEcho? From(ResolvedTarget? target) => target?.Address is null
        ? null
        : new SqlHarnessTargetEcho(target.Address, target.Environment, TargetProtectionNames.Format(target.Protection), target.Database);
}

/// <summary>
/// State of one running operation: the resolved target, its wall-clock limit and the concurrency slot
/// it holds. The limit starts at the first connection, so operator approval and slot queueing do not
/// consume it. The slot belongs to the operation, not to a session: an operation that opens several
/// sessions can never wait for a slot it already holds.
/// </summary>
internal sealed class OperationScope : IDisposable
{
    private static readonly AsyncLocal<OperationScope?> Ambient = new();

    private readonly OperationScope? _outer = Ambient.Value;
    private readonly CancellationTokenSource _limit;
    private readonly CancellationToken _caller;
    private IDisposable? _slot;
    private bool _started;

    private OperationScope(CancellationToken caller)
    {
        _caller = caller;
        _limit = CancellationTokenSource.CreateLinkedTokenSource(caller);
    }

    internal static OperationScope? Current => Ambient.Value;

    internal CancellationToken Token => _limit.Token;
    internal ResolvedTarget? Target { get; set; }

    /// <summary>A watch ends normally at its clamped duration instead of being cancelled.</summary>
    internal bool EndsItself { get; set; }

    internal bool LimitReached => _started && _limit.IsCancellationRequested && !_caller.IsCancellationRequested;

    internal static OperationScope Begin(CancellationToken caller)
    {
        var scope = new OperationScope(caller);
        Ambient.Value = scope;
        return scope;
    }

    internal async Task EnterConnectionAsync(ResolvedTarget target, ConcurrencyConfig concurrency, CancellationToken ct)
    {
        if (_started)
            return;
        _slot = await ConnectionSlots.AcquireAsync(target, concurrency, ct);
        _started = true;
        if (!EndsItself && target.Policy?.MaxOperationSeconds is { } seconds)
            _limit.CancelAfter(TimeSpan.FromSeconds(seconds));
    }

    /// <summary>Adds the target echo and names the time limit when it is what stopped the operation.</summary>
    internal SqlHarnessOutcome Complete(SqlHarnessOutcome outcome)
    {
        if (outcome.Report is not null || outcome.ExitCode == SqlHarnessExitCode.Success || !LimitReached)
            return outcome with { Target = SqlHarnessTargetEcho.From(Target) };

        var message = $"The operation exceeded the {Target!.Policy!.MaxOperationSeconds} second limit of target '{Target.Address}'.";
        return outcome with
        {
            ExitCode = SqlHarnessExitCode.SqlExecution,
            SafeError = message,
            Error = new SqlHarnessError("operation_time_limit", "sql", message, "Reduce the work per call. Only the operator can raise the limit.")
            {
                MatrixStop = outcome.Error?.MatrixStop,
            },
            Target = SqlHarnessTargetEcho.From(Target),
        };
    }

    public void Dispose()
    {
        Ambient.Value = _outer;
        _slot?.Dispose();
        _limit.Dispose();
    }
}

/// <summary>Outermost factory: takes the operation's concurrency slot before the first real connection.</summary>
internal sealed class AdmittedSessionFactory(ISqlSessionFactory inner, Func<ConcurrencyConfig> concurrency) : ISqlSessionFactory
{
    public async Task<ISqlSession> ConnectAsync(ResolvedTarget target, CancellationToken ct)
    {
        await AdmitAsync(target, ct);
        return await inner.ConnectAsync(target, ct);
    }

    public async Task<ISqlSession> ConnectAsync(ResolvedTarget target, CancellationToken ct, List<string> knownSecrets)
    {
        await AdmitAsync(target, ct);
        return await inner.ConnectAsync(target, ct, knownSecrets);
    }

    private Task AdmitAsync(ResolvedTarget target, CancellationToken ct) =>
        OperationScope.Current?.EnterConnectionAsync(target, concurrency(), ct) ?? Task.CompletedTask;
}