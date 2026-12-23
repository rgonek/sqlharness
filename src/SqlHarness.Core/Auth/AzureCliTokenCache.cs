using System.Globalization;
using System.Text.Json;

namespace SqlHarness.Core.Auth;

/// <summary>
/// Keeps Azure CLI access tokens in memory for the life of the process, one per resource, so a
/// long-lived MCP server does not start <c>az</c> for every query. Tokens are never written or logged;
/// callers still register each token for redaction. A response without a readable expiry is not cached.
/// The CLI account is process-wide, so the resource is the whole key: after <c>az login</c> or
/// <c>az account set</c> the old token stays in use until it nears expiry or the process restarts.
/// </summary>
internal sealed class AzureCliTokenCache(IAzureCli azureCli, TimeProvider? timeProvider = null)
{
    /// <summary>A token this close to expiry is refreshed, so it cannot lapse between login and use.</summary>
    internal static readonly TimeSpan SafetyMargin = TimeSpan.FromMinutes(5);

    /// <summary>One cache per process: MCP composes a module per call, so a per-module cache would never hit.</summary>
    internal static AzureCliTokenCache Shared { get; } = new(new AzureCli());

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (string Token, DateTimeOffset ExpiresAt)> _tokens = new(StringComparer.Ordinal);

    internal async Task<string> GetAsync(string resource, CancellationToken ct)
    {
        // One refresh at a time: concurrent calls wait for the same az process instead of starting more.
        await _gate.WaitAsync(ct);
        try
        {
            if (_tokens.TryGetValue(resource, out var cached) && cached.ExpiresAt - SafetyMargin > _time.GetUtcNow())
                return cached.Token;
            _tokens.Remove(resource);
            var response = await azureCli.RunJsonAsync(["account", "get-access-token", "--resource", resource], ct);
            var token = ReadToken(response);
            if (ReadExpiry(response) is { } expiresAt)
                _tokens[resource] = (token, expiresAt);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token after a failed login, so a revoked token is not offered again.</summary>
    internal async Task InvalidateAsync(string resource, string token)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            if (_tokens.TryGetValue(resource, out var cached) && string.Equals(cached.Token, token, StringComparison.Ordinal))
                _tokens.Remove(resource);
        }
        finally
        {
            _gate.Release();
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