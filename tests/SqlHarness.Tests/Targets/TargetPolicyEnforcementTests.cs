using SqlHarness.Core;
using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;

namespace SqlHarness.Tests.Targets;

/// <summary>Per-target policy and the optional concurrency limit, enforced in Core for every caller.</summary>
[Collection(SqlHarnessHomeCollection.Name)]
public sealed class TargetPolicyEnforcementTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable("SQLHARNESS_HOME");
    private readonly string _home = Directory.CreateTempSubdirectory("sqlharness-policy-").FullName;

    public TargetPolicyEnforcementTests() => Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SQLHARNESS_HOME", _originalHome);
        Directory.Delete(_home, true);
    }

    [Fact]
    public async Task Guarded_target_denies_benchmarks_before_connecting()
    {
        var factory = new BlockingFactory();
        var outcome = await Module(factory, "guarded").ExecuteAsync(new SqlHarnessMeasureOperation(Target, null, "SELECT 1", [], 30, 1));

        Assert.Equal(SqlHarnessExitCode.Safety, outcome.ExitCode);
        Assert.Equal("target_policy_denied", outcome.Error!.Code);
        Assert.Contains("uat/app/pl", outcome.Error.Message, StringComparison.Ordinal);
        Assert.Equal(0, factory.Connections);
        Assert.Equal(new SqlHarnessTargetEcho("uat/app/pl", "uat", "guarded", "db_pl"), outcome.Target);
    }

    [Fact]
    public async Task An_explicit_timeout_above_the_limit_is_denied_and_a_default_one_is_lowered()
    {
        var factory = new BlockingFactory();
        var module = Module(factory, "guarded");

        var denied = await module.ExecuteAsync(Query(timeout: 31));
        Assert.Equal("target_policy_denied", denied.Error!.Code);
        Assert.Equal(0, factory.Connections);

        var profiles = Profiles("guarded", string.Empty);
        Assert.Equal(30, TargetPolicyGate.Admit(Target, profiles, "query", 90, defaultTimeout: true).TimeoutSeconds);
        Assert.Equal(10, TargetPolicyGate.Admit(Target, profiles, "query", 10, defaultTimeout: true).TimeoutSeconds);
    }

    [Fact]
    public async Task Operation_limit_stops_the_operation_and_names_the_target()
    {
        var outcome = await Module(new BlockingFactory(), "open", "\"maxOperationSeconds\": 1").ExecuteAsync(Query());

        Assert.Equal(SqlHarnessExitCode.SqlExecution, outcome.ExitCode);
        Assert.Equal("operation_time_limit", outcome.Error!.Code);
        Assert.Contains("uat/app/pl", outcome.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Full_connection_returns_busy_without_connecting_and_frees_the_slot_afterwards()
    {
        var factory = new BlockingFactory();
        var module = Module(factory, "open", "\"maxConcurrency\": 1", new ConcurrencyConfig { QueueSeconds = 0 });
        using var cancellation = new CancellationTokenSource();
        var running = module.ExecuteAsync(Query(), cancellation.Token);
        await factory.Connected.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var busy = await module.ExecuteAsync(Query());

        Assert.Equal(SqlHarnessExitCode.Busy, busy.ExitCode);
        Assert.Equal("busy", busy.Error!.Code);
        Assert.Contains("Retry", busy.Error.Hint, StringComparison.Ordinal);
        Assert.Equal(1, factory.Connections);

        cancellation.Cancel();
        await Record.ExceptionAsync(() => running);
        using var free = await ConnectionSlots.AcquireAsync(Resolve("\"maxConcurrency\": 1"), new ConcurrencyConfig { QueueSeconds = 0 }, CancellationToken.None);
        Assert.NotNull(free);
    }

    [Fact]
    public async Task Concurrency_is_unlimited_by_default_and_follows_the_global_setting()
    {
        var target = Resolve(string.Empty);
        Assert.Null(await ConnectionSlots.AcquireAsync(target, new ConcurrencyConfig(), CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(_home, ConnectionSlots.DirectoryName)));

        var limited = new ConcurrencyConfig { MaxPerConnection = 2, QueueSeconds = 0 };
        using var first = await ConnectionSlots.AcquireAsync(target, limited, CancellationToken.None);
        using var second = await ConnectionSlots.AcquireAsync(target, limited, CancellationToken.None);
        await Assert.ThrowsAsync<ConnectionBusyException>(() => ConnectionSlots.AcquireAsync(target, limited, CancellationToken.None));
        Assert.Equal(["c1.0", "c1.1"], Directory.GetFiles(Path.Combine(_home, ConnectionSlots.DirectoryName)).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_queued_call_takes_the_slot_when_it_is_released()
    {
        var target = Resolve("\"maxConcurrency\": 1");
        var config = new ConcurrencyConfig { QueueSeconds = 20 };
        var held = await ConnectionSlots.AcquireAsync(target, config, CancellationToken.None);
        var queued = ConnectionSlots.AcquireAsync(target, config, CancellationToken.None);
        Assert.False(queued.IsCompleted);

        held!.Dispose();

        using var slot = await queued.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(slot);
    }

    private static SqlTargetRequest Target { get; } = new("uat/app/pl", new Dictionary<string, string>());

    private static SqlHarnessQueryOperation Query(int timeout = 30) => new(Target, "SELECT 1", [], timeout, 10, false, null);

    private static ResolvedTarget Resolve(string policy) => TargetResolver.Resolve(Target, Profiles("open", policy));

    private static IReadOnlyDictionary<string, TargetProfile> Profiles(string protection, string policy) =>
        ProfileStore.Parse(System.Text.Encoding.UTF8.GetBytes(TestTargets.Document($$"""
            { "uat/app/{country}": { "server": "srv", "database": "db_{country}", "auth": "integrated", "vars": { "country": "pl|ro" },
              "protection": "{{protection}}", "policy": { {{policy}} } } }
            """)));

    private static SqlHarnessModule Module(ISqlSessionFactory factory, string protection, string policy = "", ConcurrencyConfig? concurrency = null)
    {
        var profiles = Profiles(protection, policy);
        return new SqlHarnessModule(factory, () => profiles) { LoadConcurrency = () => concurrency ?? new ConcurrencyConfig() };
    }

    /// <summary>Connects and then waits until the operation is cancelled.</summary>
    private sealed class BlockingFactory : ISqlSessionFactory
    {
        private int _connections;
        public int Connections => _connections;
        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ISqlSession> ConnectAsync(ResolvedTarget target, CancellationToken ct)
        {
            Interlocked.Increment(ref _connections);
            Connected.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }
}