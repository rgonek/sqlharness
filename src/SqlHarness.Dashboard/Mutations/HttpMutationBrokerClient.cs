using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using SqlHarness.Core;
using SqlHarness.Core.Mutations;

namespace SqlHarness.Dashboard.Mutations;

/// <summary>Submits a prepared mutation to the local dashboard and waits for its terminal broker result.</summary>
public sealed class HttpMutationBrokerClient : IMutationBrokerClient, IMcpMutationBrokerClient
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartupPoll = TimeSpan.FromMilliseconds(100);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Func<SqlHarnessConfig> _loadConfig;
    private readonly string _home;
    private readonly IProcessInfo _processes;
    private readonly IDashboardLauncher _launcher;
    private readonly DashboardLaunchCommand _command;
    private readonly Func<HttpMessageHandler> _handlerFactory;

    public HttpMutationBrokerClient()
        : this(() => SqlHarnessConfigLoader.Load().Config, SqlHarnessPaths.Home, ProcessInfo.Current,
            new DetachedDashboardLauncher(), DashboardLaunchCommand.Current(), () => new SocketsHttpHandler())
    {
    }

    internal HttpMutationBrokerClient(
        Func<SqlHarnessConfig> loadConfig,
        string home,
        IProcessInfo processes,
        IDashboardLauncher launcher,
        DashboardLaunchCommand? command = null,
        Func<HttpMessageHandler>? handlerFactory = null)
    {
        _loadConfig = loadConfig;
        _home = home;
        _processes = processes;
        _launcher = launcher;
        _command = command ?? new DashboardLaunchCommand("sqlharness", ["dashboard", "--background"]);
        _handlerFactory = handlerFactory ?? (() => new SocketsHttpHandler());
    }

    public async Task<MutationBrokerResult> SubmitAsync(MutationRequest request, IProgress<string>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var config = _loadConfig();
        var endpoint = DashboardLock.ReadRunning(_home, _processes);
        if (endpoint is null && config.Dashboard.AutoStart)
        {
            try
            {
                SqlHarnessPaths.EnsureHomeFor(_home);
                Directory.CreateDirectory(_home);
                _launcher.Launch(_command, _home);
            }
            catch (Exception)
            {
                return Result(MutationStatus.Unavailable, null);
            }
            endpoint = await WaitForDashboardAsync(ct).ConfigureAwait(false);
        }
        if (endpoint is null)
            return Result(MutationStatus.Unavailable, null);
        string token;
        try
        {
            token = DashboardToken.LoadOrCreate(_home);
        }
        catch (Exception)
        {
            return Result(MutationStatus.Unavailable, null);
        }
        if (!TokenMatches(endpoint.Token, token))
            return Result(MutationStatus.Unavailable, null);

        using var handler = _handlerFactory();
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(config.Mutations.ApprovalTimeoutSeconds + request.TimeoutSeconds + 30),
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.OpenUri, "/api/mutations"));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        message.Content = new TrackedJsonContent(request);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var content = (TrackedJsonContent)message.Content;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var send = client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        try
        {
            while (!send.IsCompleted)
            {
                var tick = Task.Delay(TimeSpan.FromSeconds(5), ct);
                if (await Task.WhenAny(send, tick).ConfigureAwait(false) == send) break;
                progress?.Report("Waiting for mutation approval or execution.");
            }

            using var response = await send.ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var error = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable)
                    return Result(MutationStatus.Unavailable, null);
                var code = ReadErrorCode(error);
                return code is not null
                    ? Result(code, null)
                    : Result(MutationStatus.Failed, error.Length <= 512 ? error : error[..512]);
            }
            try
            {
                return await response.Content.ReadFromJsonAsync<MutationBrokerResult>(Json, ct).ConfigureAwait(false)
                    ?? Result(MutationStatus.OutcomeUnknown, "The dashboard returned an invalid result.");
            }
            catch (JsonException)
            {
                return Result(MutationStatus.OutcomeUnknown, "The dashboard returned an invalid result.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
        {
            return Result(content.SerializationStarted ? MutationStatus.OutcomeUnknown : MutationStatus.Unavailable,
                content.SerializationStarted ? "The dashboard connection ended after submission; check mutation history before retrying." : null);
        }
    }

    public async Task<McpMutationBeginResult> BeginAsync(MutationRequest request, DateTimeOffset deadline, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (response, failure) = await SendMcpAsync("/api/mutations/mcp", new TrackedJsonContent(request, deadline), ct, begin: true).ConfigureAwait(false);
        if (failure is not null) return new(null, failure);
        try
        {
            var value = JsonSerializer.Deserialize<McpMutationBeginResult>(response!, Json);
            if (value is not null && ((value.Review is not null && value.Result is null && ValidReview(value.Review)) ||
                (value.Review is null && ValidResult(value.Result)))) return value;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException or NullReferenceException) { }
        return new(null, Result(MutationStatus.OutcomeUnknown, null));
    }

    public Task<MutationBrokerResult> DecideAsync(string handle, bool approve, CancellationToken ct) =>
        SendMcpDecisionAsync(handle, "decide", JsonContent.Create(new { approve }), ct);

    public Task<MutationBrokerResult> HandoffToDashboardAsync(string handle, CancellationToken ct) =>
        SendMcpDecisionAsync(handle, "handoff", JsonContent.Create(new { }), ct);

    public Task<MutationBrokerResult> CancelAsync(string handle, CancellationToken ct) =>
        SendMcpDecisionAsync(handle, "cancel", JsonContent.Create(new { }), ct);

    private async Task<MutationBrokerResult> SendMcpDecisionAsync(string handle, string action, HttpContent content, CancellationToken ct)
    {
        if (handle.Length != 32 || handle.Any(c => !Uri.IsHexDigit(c)) || handle != handle.ToLowerInvariant())
        {
            content.Dispose();
            return Result(MutationStatus.Unavailable, null);
        }
        var (response, failure) = await SendMcpAsync($"/api/mutations/mcp/{handle}/{action}", content, ct).ConfigureAwait(false);
        if (failure is not null) return failure;
        try
        {
            var result = JsonSerializer.Deserialize<MutationBrokerResult>(response!, Json);
            if (ValidResult(result)) return result!;
        }
        catch (JsonException) { }
        return Result(MutationStatus.OutcomeUnknown, null);
    }

    private async Task<(string? Response, MutationBrokerResult? Failure)> SendMcpAsync(string path, HttpContent content, CancellationToken ct, bool begin = false)
    {
        using (content)
        {
            ct.ThrowIfCancellationRequested();
            var config = _loadConfig();
            var endpoint = DashboardLock.ReadRunning(_home, _processes);
            if (endpoint is null && config.Dashboard.AutoStart)
            {
                try
                {
                    SqlHarnessPaths.EnsureHomeFor(_home);
                    Directory.CreateDirectory(_home);
                    _launcher.Launch(_command, _home);
                    endpoint = await WaitForDashboardAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { return (null, Result(MutationStatus.Unavailable, null)); }
            }
            if (endpoint is null) return (null, Result(MutationStatus.Unavailable, null));
            string token;
            try { token = DashboardToken.LoadOrCreate(_home); }
            catch (Exception) { return (null, Result(MutationStatus.Unavailable, null)); }
            if (!TokenMatches(endpoint.Token, token)) return (null, Result(MutationStatus.Unavailable, null));
            using var handler = _handlerFactory();
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(config.Mutations.ApprovalTimeoutSeconds + 630) };
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.OpenUri, path));
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            message.Content = content;
            try
            {
                using var response = await client.SendAsync(message, ct).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var knownRejection = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound ||
                        (response.StatusCode == HttpStatusCode.BadRequest && IsKnownBadRequest(body)) ||
                        (response.StatusCode == HttpStatusCode.Conflict && IsNotPending(body));
                    return (null, Result(knownRejection ? ReadErrorCode(body) ?? MutationStatus.Unavailable : MutationStatus.OutcomeUnknown, null));
                }
                return (body, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (begin && content is TrackedJsonContent { SerializationStarted: true })
                    return (null, Result(MutationStatus.OutcomeUnknown, "The dashboard connection ended; check mutation history before retrying."));
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
            {
                return (null, Result(MutationStatus.OutcomeUnknown, "The dashboard connection ended; check mutation history before retrying."));
            }
        }
    }

    private static bool ValidReview(McpMutationReview review) => review.Request is not null &&
        !string.IsNullOrWhiteSpace(review.Request.Profile) && !string.IsNullOrWhiteSpace(review.Request.Engine) &&
        !string.IsNullOrWhiteSpace(review.Request.Server) && !string.IsNullOrWhiteSpace(review.Request.Database) &&
        !string.IsNullOrWhiteSpace(review.Request.Sql) && !string.IsNullOrWhiteSpace(review.Request.Tier) &&
        !string.IsNullOrWhiteSpace(review.Request.SessionKey) && review.Request.Parameters is not null &&
        review.Handle is { Length: 32 } && review.Handle.All(Uri.IsHexDigit) &&
        review.Handle == review.Handle.ToLowerInvariant() && review.ExpiresAt != default &&
        !string.IsNullOrWhiteSpace(review.Environment);

    private static bool ValidResult(MutationBrokerResult? result) => result is not null &&
        (result.Status == MutationStatus.Success ? result.Result is not null : result.Status is
            MutationStatus.Disabled or MutationStatus.Unavailable or MutationStatus.Timeout or
            MutationStatus.Denied or MutationStatus.Busy or MutationStatus.NotAMutation or MutationStatus.DatabaseMismatch or
            MutationStatus.PrincipalProtected or MutationStatus.Failed or MutationStatus.OutcomeUnknown or "cancelled");

    private static bool IsKnownBadRequest(string body)
    {
        if (ReadErrorCode(body) is not null) return true;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
                error.GetString() is "invalid_request_id" or "invalid_decision" or "invalid_request" or
                    "invalid_mutation_configuration" or "invalid_mutation_mode" or "production_yolo_acknowledgement_required" or
                    "tier_mismatch" or "request_mismatch";
        }
        catch (JsonException) { return false; }
    }

    private static bool IsNotPending(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
                error.GetString() == "request_not_pending";
        }
        catch (JsonException) { return false; }
    }

    private async Task<DashboardEndpoint?> WaitForDashboardAsync(CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < StartupTimeout)
        {
            ct.ThrowIfCancellationRequested();
            if (DashboardLock.ReadRunning(_home, _processes) is { } endpoint)
                return endpoint;
            var remaining = StartupTimeout - timer.Elapsed;
            await Task.Delay(remaining < StartupPoll ? remaining : StartupPoll, ct).ConfigureAwait(false);
        }
        return null;
    }

    private static MutationBrokerResult Result(string status, string? message) => new(status, message, null);

    private static bool TokenMatches(string left, string right) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private static string? ReadErrorCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
            {
                var wireStatus = status.GetString();
                if (wireStatus is MutationStatus.Unavailable or MutationStatus.DatabaseMismatch or MutationStatus.NotAMutation or MutationStatus.PrincipalProtected)
                    return wireStatus;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class TrackedJsonContent(MutationRequest request, DateTimeOffset? deadline = null) : HttpContent
    {
        private readonly byte[] _json = SerializeRequest(request, deadline);

        private static byte[] SerializeRequest(MutationRequest request, DateTimeOffset? deadline)
        {
            var json = JsonSerializer.SerializeToNode(request, Json)!.AsObject();
            if (request.PreparationToken is { } token) json["preparationToken"] = token;
            if (deadline is { } limit) json["mcpDeadline"] = limit;
            return JsonSerializer.SerializeToUtf8Bytes(json, Json);
        }
        private int _serializationStarted;
        internal bool SerializationStarted => Volatile.Read(ref _serializationStarted) != 0;

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Interlocked.Exchange(ref _serializationStarted, 1);
            await stream.WriteAsync(_json).ConfigureAwait(false);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Interlocked.Exchange(ref _serializationStarted, 1);
            return stream.WriteAsync(_json, cancellationToken).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _json.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Array.Clear(_json);
            base.Dispose(disposing);
        }
    }
}