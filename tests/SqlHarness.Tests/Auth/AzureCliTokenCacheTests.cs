using System.Reflection;
using System.Text.Json;

using SqlHarness.Core;
using SqlHarness.Core.Auth;
using SqlHarness.Core.Targets;
using SqlHarness.Tests.Journal;

namespace SqlHarness.Tests.Auth;

public sealed class AzureCliTokenCacheTests
{
    private const string Resource = "https://database.windows.net/";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Token_is_reused_until_the_safety_margin_before_expiry()
    {
        var time = new FixedTimeProvider(Now);
        var cli = new StubCli(call => Token($"token-{call}", Now.AddHours(call).ToUnixTimeSeconds()));
        var cache = new AzureCliTokenCache(cli, time);

        Assert.Equal("token-1", await cache.GetAsync(Resource, CancellationToken.None));
        time.Now = Now.AddHours(1) - AzureCliTokenCache.SafetyMargin - TimeSpan.FromSeconds(1);
        Assert.Equal("token-1", await cache.GetAsync(Resource, CancellationToken.None));
        time.Now += TimeSpan.FromSeconds(1);
        Assert.Equal("token-2", await cache.GetAsync(Resource, CancellationToken.None));
        Assert.Equal(2, cli.Calls);
    }

    [Theory]
    [InlineData("""{ "accessToken": "t" }""")]
    [InlineData("""{ "accessToken": "t", "expiresOn": "2099-01-01 00:00:00.000000" }""")]
    [InlineData("""{ "accessToken": "t", "expires_on": "soon" }""")]
    public async Task Token_without_an_unambiguous_expiry_is_not_cached(string response)
    {
        var cli = new StubCli(_ => response);
        var cache = new AzureCliTokenCache(cli, new FixedTimeProvider(Now));

        await cache.GetAsync(Resource, CancellationToken.None);
        await cache.GetAsync(Resource, CancellationToken.None);

        Assert.Equal(2, cli.Calls);
    }

    [Fact]
    public async Task Tokens_are_kept_per_resource_and_dropped_only_by_their_own_failure()
    {
        var cli = new StubCli(call => Token($"token-{call}", Now.AddHours(1).ToUnixTimeSeconds()));
        var cache = new AzureCliTokenCache(cli, new FixedTimeProvider(Now));

        Assert.Equal("token-1", await cache.GetAsync(Resource, CancellationToken.None));
        Assert.Equal("token-2", await cache.GetAsync("https://other/", CancellationToken.None));
        await cache.InvalidateAsync(Resource, "an older token");
        Assert.Equal("token-1", await cache.GetAsync(Resource, CancellationToken.None));
        await cache.InvalidateAsync(Resource, "token-1");
        Assert.Equal("token-3", await cache.GetAsync(Resource, CancellationToken.None));
    }

    [Fact]
    public async Task Concurrent_callers_share_one_cli_call()
    {
        var cli = new StubCli(_ => Token("t", Now.AddHours(1).ToUnixTimeSeconds()), TimeSpan.FromMilliseconds(50));
        var cache = new AzureCliTokenCache(cli, new FixedTimeProvider(Now));

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetAsync(Resource, CancellationToken.None)));

        Assert.Equal(1, cli.Calls);
    }

    [Fact]
    public async Task A_response_without_a_token_fails_without_echoing_it()
    {
        var cache = new AzureCliTokenCache(new StubCli(_ => """{ "marker": "must-not-leak" }"""), new FixedTimeProvider(Now));

        var error = await Assert.ThrowsAsync<AzureCliException>(() => cache.GetAsync(Resource, CancellationToken.None));

        Assert.DoesNotContain("must-not-leak", error.ToString(), StringComparison.Ordinal);
    }

    // MCP builds a module per call, so a cache owned by the module would never be hit.
    [Fact]
    public void Production_modules_share_the_process_cache()
    {
        var caches = Enumerable.Range(0, 2).Select(_ =>
        {
            var module = new SqlHarnessModule(() => new Dictionary<string, TargetProfile>());
            object current = module;
            foreach (var field in new[] { "_sessionFactory", "_inner", "_inner", "_sqlServer", "_tokens" })
                current = Field(current, field);
            return current;
        }).ToArray();

        Assert.All(caches, cache => Assert.Same(AzureCliTokenCache.Shared, cache));
    }

    // Primary-constructor captures have compiler names such as <inner>P.
    private static object Field(object instance, string name) =>
        instance.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(field => field.Name == name || field.Name == $"<{name.TrimStart('_')}>P").GetValue(instance)!;

    private static string Token(string token, long expiresOn) => JsonSerializer.Serialize(new { accessToken = token, expires_on = expiresOn });

    private sealed class StubCli(Func<int, string> respond, TimeSpan delay = default) : IAzureCli
    {
        private int _calls;
        public int Calls => _calls;

        public Task<bool> IsLoggedInAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public async Task<JsonElement> RunJsonAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            await Task.Delay(delay, cancellationToken);
            using var document = JsonDocument.Parse(respond(call));
            return document.RootElement.Clone();
        }
    }
}