using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace SqlHarness.Core.Auth;

/// <summary>
/// Keeps Azure CLI access tokens in memory for the life of the process, one per resource, so a
/// long-lived MCP server does not start <c>az</c> for every query. Tokens are never written or logged;
/// callers still register each token for redaction. A response without a readable expiry is not cached.
/// The CLI account is shared by every process of the OS user. <c>az login</c> and <c>az account set</c> rewrite
/// the CLI profile file, so a token is used only while that file looks the same as before the token was
/// requested. Without a readable profile file the resource is the whole key.
/// </summary>
internal sealed class AzureCliTokenCache(IAzureCli azureCli, TimeProvider? timeProvider = null, Func<string?>? accountFingerprint = null)
{
    /// <summary>A token this close to expiry is refreshed, so it cannot lapse between login and use.</summary>
    internal static readonly TimeSpan SafetyMargin = TimeSpan.FromMinutes(5);

    /// <summary>One cache per process: MCP composes a module per call, so a per-module cache would never hit.</summary>
    internal static AzureCliTokenCache Shared { get; } = new(new AzureCli());

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<string?> _fingerprint = accountFingerprint ?? CliProfileFingerprint;
    private readonly ConcurrentDictionary<string, CachedToken> _tokens = new(StringComparer.Ordinal);

    private sealed record CachedToken(string Token, DateTimeOffset ExpiresAt, string? Account);

    internal async Task<string> GetAsync(string resource, CancellationToken ct)
    {
        // One refresh at a time: concurrent calls wait for the same az process instead of starting more.
        await _gate.WaitAsync(ct);
        try
        {
            // Read before az runs: a login during the call then makes the new entry stale, never the reverse.
            var account = _fingerprint();
            if (_tokens.TryGetValue(resource, out var cached) && cached.Account == account && cached.ExpiresAt - SafetyMargin > _time.GetUtcNow())
                return cached.Token;
            _tokens.TryRemove(resource, out _);
            var response = await azureCli.RunJsonAsync(["account", "get-access-token", "--resource", resource], ct);
            var token = ReadToken(response);
            if (ReadExpiry(response) is { } expiresAt)
                _tokens[resource] = new CachedToken(token, expiresAt, account);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token after a failed login, so a revoked token is not offered again. It never waits for a refresh.</summary>
    internal void Invalidate(string resource, string token)
    {
        if (_tokens.TryGetValue(resource, out var cached) && string.Equals(cached.Token, token, StringComparison.Ordinal))
            _tokens.TryRemove(KeyValuePair.Create(resource, cached));
    }

    /// <summary>Changes when the CLI account changes. Only file metadata is read, never the content.</summary>
    internal static string? CliProfileFingerprint()
    {
        try
        {
            var directory = Environment.GetEnvironmentVariable("AZURE_CONFIG_DIR");
            if (string.IsNullOrWhiteSpace(directory))
                directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".azure");
            var file = new FileInfo(Path.Combine(directory, "azureProfile.json"));
            return file.Exists ? string.Create(CultureInfo.InvariantCulture, $"{file.LastWriteTimeUtc.Ticks}:{file.Length}") : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string ReadToken(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("accessToken", out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new AzureCliException("Azure CLI returned no SQL access token.");
        return value.GetString()!;
    }

    // expires_on is Unix time. expiresOn is local time without an offset and ambiguous around DST
    // changes, so only the first form is trusted; older CLI versions simply do not get a cache.
    private static DateTimeOffset? ReadExpiry(JsonElement response)
    {
        if (!response.TryGetProperty("expires_on", out var value))
            return null;
        long seconds;
        if (value.ValueKind == JsonValueKind.Number ? !value.TryGetInt64(out seconds)
            : !long.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : null, NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
            return null;
        return seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
    }
}