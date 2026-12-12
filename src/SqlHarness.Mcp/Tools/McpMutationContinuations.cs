using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using SqlHarness.Core;
using SqlHarness.Core.Mutations;

namespace SqlHarness.Mcp.Tools;

// State is scoped to a server connection, never to a caller-supplied identifier.
public sealed class McpMutationContinuations
{
    private const int MaxExpired = 64;
    private readonly ConcurrentDictionary<string, Pending> _entries = new();
    // Continuations that outlived their approval window, kept so a late answer is told it was too late.
    private readonly Dictionary<string, Pending> _expired = [];
    private readonly Queue<string> _expiredOrder = new();
    private readonly object _gate = new();
    private readonly HashSet<Task> _cleanup = [];
    private bool _closed;

    internal void Close()
    {
        lock (_gate) _closed = true;
    }

    internal async Task<bool> DrainAsync(TimeSpan timeout)
    {
        Task[] tasks;
        lock (_gate) tasks = [.. _cleanup];
        try { await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
    }

    internal sealed class Pending
    {
        internal required IMcpMutationBrokerClient Broker { get; init; }
        internal required McpMutationReview Review { get; init; }
        internal required SqlHarnessOutcome Outcome { get; init; }
        internal required JsonNode? Arguments { get; init; }
        internal required DateTimeOffset Deadline { get; init; }
        internal required DateTimeOffset OperationDeadline { get; init; }
        internal required DateTimeOffset PromptedAt { get; init; }
        internal required CancellationTokenSource Lifetime { get; init; }
    }

    internal string Add(RequestContext<CallToolRequestParams> context, IMcpMutationBrokerClient broker,
        McpMutationReview review, SqlHarnessOutcome outcome, DateTimeOffset deadline, DateTimeOffset promptedAt, CancellationToken hostShutdown, CancellationToken requestCancellation)
    {
        var entries = _entries;
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(hostShutdown, requestCancellation);
        var pending = new Pending
        {
            Broker = broker,
            Review = review,
            Outcome = outcome,
            Arguments = JsonSerializer.SerializeToNode(context.Params!.Arguments),
            Deadline = deadline < review.ExpiresAt ? deadline : review.ExpiresAt,
            OperationDeadline = deadline,
            PromptedAt = promptedAt,
            Lifetime = lifetime,
        };
        lock (_gate)
        {
            if (_closed)
            {
                lifetime.Dispose();
                throw new OperationCanceledException("MCP host is shutting down.");
            }
            if (!entries.TryAdd(key, pending)) throw new InvalidOperationException("Continuation collision.");
            var cleanup = ExpireAsync(entries, key, pending);
            _cleanup.Add(cleanup);
            _ = cleanup.ContinueWith(completed => { lock (_gate) _cleanup.Remove(completed); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return key;
    }

    private async Task ExpireAsync(ConcurrentDictionary<string, Pending> entries, string key, Pending pending)
    {
        var expired = true;
        try
        {
            var remaining = pending.Deadline - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, pending.Lifetime.Token);
        }
        catch (OperationCanceledException) { expired = false; }
        if (entries.TryRemove(new KeyValuePair<string, Pending>(key, pending)))
        {
            if (expired) RememberExpired(key, pending);
            try { await pending.Broker.CancelAsync(pending.Review.Handle, CancellationToken.None); }
            catch (Exception) { }
            pending.Lifetime.Dispose();
        }
    }

    private void RememberExpired(string key, Pending pending)
    {
        lock (_gate)
        {
            _expired[key] = pending;
            _expiredOrder.Enqueue(key);
            if (_expiredOrder.Count > MaxExpired) _expired.Remove(_expiredOrder.Dequeue());
        }
    }

    /// <summary>Returns, once, a continuation whose approval window closed, when the arguments still match.</summary>
    internal Pending? TakeExpired(RequestContext<CallToolRequestParams> context)
    {
        if (context.Params?.RequestState is not { } key) return null;
        var args = JsonSerializer.SerializeToNode(context.Params.Arguments);
        lock (_gate)
        {
            if (!_expired.TryGetValue(key, out var pending) || !JsonNode.DeepEquals(args, pending.Arguments)) return null;
            _expired.Remove(key);
            return pending;
        }
    }

    internal Pending? Take(RequestContext<CallToolRequestParams> context)
    {
        var key = context.Params?.RequestState;
        var entries = _entries;
        if (key is null || !entries.TryGetValue(key, out var pending))
            return null;
        var args = JsonSerializer.SerializeToNode(context.Params!.Arguments);
        if (!JsonNode.DeepEquals(args, pending.Arguments)) return null;
        if (!entries.TryRemove(new KeyValuePair<string, Pending>(key, pending))) return null;
        pending.Lifetime.Cancel();
        pending.Lifetime.Dispose();
        return pending;
    }
}