using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using SqlHarness.Core;
using SqlHarness.Core.Journal;
using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;

namespace SqlHarness.Dashboard.Mutations;

internal sealed class MutationEndpointServices(
    MutationBroker broker,
    ISqlHarnessModule module,
    Func<IReadOnlyDictionary<string, TargetProfile>> loadProfiles,
    Func<SqlHarnessConfigLoadResult> loadConfigResult,
    IActivityJournal journal,
    TimeProvider time,
    DashboardActivity activity,
    CancellationToken stopping,
    JsonSerializerOptions json)
{
    internal MutationBroker Broker { get; } = broker;
    internal ISqlHarnessModule Module { get; } = module;
    internal Func<IReadOnlyDictionary<string, TargetProfile>> LoadProfiles { get; } = loadProfiles;
    internal Func<SqlHarnessConfigLoadResult> LoadConfigResult { get; } = loadConfigResult;
    internal IActivityJournal Journal { get; } = journal;
    internal TimeProvider Time { get; } = time;
    internal DashboardActivity Activity { get; } = activity;
    internal CancellationToken Stopping { get; } = stopping;
    internal JsonSerializerOptions Json { get; } = json;
}

internal static class MutationEndpoints
{
    internal static void Map(IEndpointRouteBuilder routes, MutationEndpointServices services, JournalReader reader)
    {
        routes.MapMethods("/mutations", [HttpMethods.Post], (Delegate)((HttpContext context) => SubmitAsync(context, services, false)));
        routes.MapMethods("/mutations/mcp", [HttpMethods.Post], (Delegate)((HttpContext context) => SubmitAsync(context, services, true)));
        routes.MapMethods("/mutations/mcp/{id}/decide", [HttpMethods.Post], (Delegate)((HttpContext context, string id) => DecideMcpAsync(context, id, false, services)));
        routes.MapMethods("/mutations/mcp/{id}/cancel", [HttpMethods.Post], (Delegate)((HttpContext context, string id) => DecideMcpAsync(context, id, true, services)));
        routes.MapMethods("/mutations/mcp/{id}/handoff", [HttpMethods.Post], (Delegate)((HttpContext context, string id) => HandoffToDashboardAsync(context, id, services)));
        routes.MapMethods("/mutations/events", [HttpMethods.Get], (Delegate)((HttpContext context) => EventsAsync(context, services, reader)));
        routes.MapMethods("/mutations/{id}/approve", [HttpMethods.Post], (Delegate)((HttpContext context, string id) => DecideAsync(context, id, true, services)));
        routes.MapMethods("/mutations/{id}/deny", [HttpMethods.Post], (Delegate)((HttpContext context, string id) => DecideAsync(context, id, false, services)));
        routes.MapMethods("/mutations", [HttpMethods.Get, HttpMethods.Head], (Delegate)((long? cursor, int? limit) =>
            Results.Json(reader.MutationRequests(cursor, limit ?? JournalReader.MutationHistoryPageLimit), services.Json)));
    }

    private static async Task<IResult> SubmitAsync(HttpContext context, MutationEndpointServices services, bool mcp)
    {
        MutationRequest? request;
        string? preparationToken;
        DateTimeOffset? mcpDeadline = null;
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            request = document.RootElement.Deserialize<MutationRequest>(services.Json);
            preparationToken = document.RootElement.TryGetProperty("preparationToken", out var tokenElement)
                && tokenElement.ValueKind == JsonValueKind.String ? tokenElement.GetString() : null;
            ValidateRequest(request);
            if (mcp)
            {
                if (request?.RollbackBenchmark is not null)
                    return Error(StatusCodes.Status400BadRequest, "rollback_benchmark_requires_dashboard");
                if (!document.RootElement.TryGetProperty("mcpDeadline", out var deadlineElement) ||
                    deadlineElement.ValueKind != JsonValueKind.String || !deadlineElement.TryGetDateTimeOffset(out var deadline))
                    return Error(StatusCodes.Status400BadRequest, "invalid_request");
                mcpDeadline = deadline;
            }
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException or NullReferenceException)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        }

        var configResult = services.LoadConfigResult();
        if (!IsSupportedConfiguration(configResult))
            return ConfigurationUnavailable();
        var config = configResult.Config;
        IReadOnlyDictionary<string, TargetProfile> profiles;
        ResolvedTarget target;
        TargetProfile profile;
        try
        {
            profiles = services.LoadProfiles();
            if (!profiles.TryGetValue(request!.Profile, out profile!))
                return Error(StatusCodes.Status400BadRequest, MutationStatus.DatabaseMismatch);
            target = TargetResolver.Resolve(new SqlTargetRequest(request.Profile, request.Vars), profiles);
        }
        catch (Exception)
        {
            return Error(StatusCodes.Status400BadRequest, MutationStatus.DatabaseMismatch);
        }

        if (!IdentityMatches(request!, target))
            return Error(StatusCodes.Status400BadRequest, MutationStatus.DatabaseMismatch);

        var operationRef = request!.OperationRef;
        if (request.RollbackBenchmark is { } benchmark)
        {
            MutationRequest validated;
            try
            {
                var targetRequest = new SqlTargetRequest(request.Profile, request.Vars);
                TargetPolicyGate.AdmitRollbackBenchmark(targetRequest, profiles, benchmark.CandidateSql is not null, request.TimeoutSeconds);
                RollbackBenchmarkPolicy.RequireTarget(targetRequest, target, request.Database);
                _ = RollbackBenchmarkPolicy.RequireWriter(target, profile);
                if (!Guid.TryParseExact(benchmark.RunId, "N", out _))
                    return Error(StatusCodes.Status400BadRequest, "invalid_request");
                validated = RollbackBenchmarkPolicy.Prepare(
                    targetRequest, target, request.Sql, benchmark.CandidateSql, request.Parameters,
                    request.TimeoutSeconds, benchmark.Repeat, request.SessionKey, benchmark.RunId);
            }
            catch (DescribedSafetyException exception) when (exception.Code == TargetPolicyGate.Denied)
            {
                return Disabled(services, mcp, exception.Message);
            }
            catch (Exception exception) when (exception is SqlHarnessSafetyException or ArgumentException)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_rollback_benchmark");
            }
            if (!string.Equals(validated.Digest, request.Digest, StringComparison.Ordinal))
                return Error(StatusCodes.Status400BadRequest, "request_mismatch");
            request = validated;
        }
        else
        {
            var preflight = await PrepareMutationAsync(context, services, request, mcp).ConfigureAwait(false);
            if (preflight.Error is not null)
                return preflight.Error;
            request = preflight.Request!;
        }

        EffectiveMutationPolicy policy;
        try { policy = MutationPolicyResolver.Resolve(profile, config.Mutations); }
        catch (SqlHarnessSafetyException)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_mutation_mode");
        }
        if (policy.ProductionAcknowledgementRequired && string.Equals(request.Tier, "dml", StringComparison.OrdinalIgnoreCase))
            return Error(StatusCodes.Status400BadRequest, "production_yolo_acknowledgement_required");
        var mode = Enum.Parse<MutationMode>(policy.EffectiveMode, true);

        var decision = MutationPolicy.Decide(mode, ParseTier(request.Tier));
        var id = Guid.NewGuid().ToString("N");
        var view = new PendingMutationView(id, request, profile.Environment ?? "unknown",
            profile.Mutations?.Writer?.SameAsReader ?? false, services.Time.GetUtcNow() + TimeSpan.FromSeconds(config.Mutations.ApprovalTimeoutSeconds));
        services.Journal.RecordMutation(new MutationJournalRecord(
            id, request.SessionKey, request.Profile, request.Engine, request.Server, request.Database,
            request.Tier, mode.ToString().ToLowerInvariant(), request.Digest,
            request.Sql, JsonSerializer.Serialize(request.Parameters, services.Json), services.Time.GetUtcNow(), profile.Environment));

        if (mcp)
        {
            if (decision.Kind == MutationDecisionKind.AskOperator)
                services.Journal.UpdateMutation(id, "pending", null, "mcp", services.Time.GetUtcNow());
            McpBrokerBegin begin;
            try
            {
                begin = services.Broker.BeginMcp(request, decision.Kind,
                    TimeSpan.FromSeconds(config.Mutations.ApprovalTimeoutSeconds), view, services.Stopping,
                    () => services.Journal.LinkMutation(id, operationRef, request.Digest, preparationToken), mcpDeadline,
                    context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                services.Journal.UpdateMutation(id, "cancelled", null, null, services.Time.GetUtcNow());
                throw;
            }
            if (begin.Pending is { } pending)
            {
                var registration = context.RequestAborted.Register(() => _ = services.Broker.CancelMcpAsync(pending.RequestId));
                context.Response.OnCompleted(() => { registration.Dispose(); return Task.CompletedTask; });
                return Results.Json(new McpMutationBeginResult(new McpMutationReview(pending.RequestId, pending.Request,
                    pending.Environment, pending.WriterSameAsReader, pending.ExpiresAt), null), services.Json);
            }
            var terminal = await begin.Result!.ConfigureAwait(false);
            PersistTerminal(services, id, terminal.Status);
            return Results.Json(new McpMutationBeginResult(null, terminal), services.Json);
        }

        MutationBrokerResult brokerResult;
        try
        {
            brokerResult = await services.Broker.SubmitAsync(request, decision.Kind,
                TimeSpan.FromSeconds(config.Mutations.ApprovalTimeoutSeconds), view, context.RequestAborted,
                () => services.Journal.LinkMutation(id, operationRef, request.Digest, preparationToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            services.Journal.UpdateMutation(id, "cancelled", null, null, services.Time.GetUtcNow());
            throw;
        }
        PersistTerminal(services, id, brokerResult.Status);
        return Results.Json(brokerResult, services.Json);
    }

    /// <summary>A policy refusal is a terminal broker result, not a malformed request. The text names the target and the rule.</summary>
    private static IResult Disabled(MutationEndpointServices services, bool mcp, string? message)
    {
        var result = new MutationBrokerResult(MutationStatus.Disabled, message, null);
        return mcp ? Results.Json(new McpMutationBeginResult(null, result), services.Json) : Results.Json(result, services.Json);
    }

    private static async Task<(MutationRequest? Request, IResult? Error)> PrepareMutationAsync(
        HttpContext context, MutationEndpointServices services, MutationRequest request, bool mcp)
    {
        var dryRun = new SqlHarnessMutationOperation(
            new SqlTargetRequest(request.Profile, request.Vars), request.Sql, request.Parameters,
            request.TimeoutSeconds, request.MaxRows, request.Database)
        {
            SessionKey = request.SessionKey,
            DryRun = true,
        };
        SqlHarnessOutcome outcome;
        try
        {
            outcome = await services.Module.ExecuteAsync(dryRun, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, Error(StatusCodes.Status400BadRequest, "invalid_request"));
        }

        if (outcome.Error?.Code == TargetPolicyGate.Denied)
            return (null, Disabled(services, mcp, outcome.SafeError));
        if (outcome.Report is not SqlHarnessDryRunReport report || outcome.ExitCode != SqlHarnessExitCode.Success)
            return (null, Error(StatusCodes.Status400BadRequest,
                outcome.Report is MutationBrokerResult { Status: MutationStatus.NotAMutation } ? MutationStatus.NotAMutation : "invalid_request"));
        if (!string.Equals(report.Tier, request.Tier, StringComparison.OrdinalIgnoreCase))
            return (null, Error(StatusCodes.Status400BadRequest, "tier_mismatch"));

        var preparedOutcome = await services.Module.ExecuteAsync(dryRun with { DryRun = false }, context.RequestAborted).ConfigureAwait(false);
        if (preparedOutcome.Error?.Code == TargetPolicyGate.Denied)
            return (null, Disabled(services, mcp, preparedOutcome.SafeError));
        if (preparedOutcome.ExitCode != SqlHarnessExitCode.Success || preparedOutcome.Report is not SqlHarnessMutationPrepared prepared ||
            !string.Equals(prepared.Request.Digest, request.Digest, StringComparison.Ordinal))
            return (null, Error(StatusCodes.Status400BadRequest, "request_mismatch"));
        return (prepared.Request, null);
    }

    private static async Task<IResult> DecideMcpAsync(HttpContext context, string id, bool cancel, MutationEndpointServices services)
    {
        if (id.Length != 32 || id.Any(character => !Uri.IsHexDigit(character)) || id != id.ToLowerInvariant())
            return Error(StatusCodes.Status400BadRequest, "invalid_request_id");
        bool approve = false;
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            if (body.RootElement.ValueKind != JsonValueKind.Object) return Error(StatusCodes.Status400BadRequest, "invalid_decision");
            var properties = body.RootElement.EnumerateObject().ToArray();
            if (cancel ? properties.Length != 0 : properties.Length != 1 || properties[0].Name != "approve" ||
                properties[0].Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Error(StatusCodes.Status400BadRequest, "invalid_decision");
            if (!cancel) approve = properties[0].Value.GetBoolean();
        }
        catch (JsonException) { return Error(StatusCodes.Status400BadRequest, "invalid_decision"); }
        var result = cancel ? await services.Broker.CancelMcpAsync(id).ConfigureAwait(false)
            : await services.Broker.DecideMcpAsync(id, approve).ConfigureAwait(false);
        if (result is null) return Results.Conflict(new { error = "request_not_pending" });
        if (result.Status != "cancelled") PersistTerminal(services, id, result.Status);
        return Results.Json(result, services.Json);
    }

    private static async Task<IResult> HandoffToDashboardAsync(HttpContext context, string id, MutationEndpointServices services)
    {
        var result = await services.Broker.HandoffToDashboardAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (result is null) return Results.Conflict(new { error = "request_not_pending" });
        if (result.Status != "cancelled") PersistTerminal(services, id, result.Status);
        return Results.Json(result, services.Json);
    }

    private static async Task<IResult> DecideAsync(HttpContext context, string id, bool approve, MutationEndpointServices services)
    {
        if (id.Length != 32 || id.Any(character => !Uri.IsHexDigit(character)) || id != id.ToLowerInvariant())
            return Error(StatusCodes.Status400BadRequest, "invalid_request_id");
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            if (body.RootElement.ValueKind != JsonValueKind.Object || body.RootElement.EnumerateObject().Any())
                return Error(StatusCodes.Status400BadRequest, "invalid_verification");
        }
        catch (JsonException)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_verification");
        }

        if (!IsSupportedConfiguration(services.LoadConfigResult()))
            return ConfigurationUnavailable();

        if (approve)
        {
            var result = services.Broker.TryApproveWithResult(id, "click");
            return result switch
            {
                MutationApprovalResult.Accepted => Results.Ok(),
                MutationApprovalResult.Busy => Results.Conflict(new { status = MutationStatus.Busy, error = "profile_execution_busy" }),
                _ => Results.Conflict(new { error = "request_not_pending" }),
            };
        }
        return services.Broker.TryDeny(id) ? Results.Ok() : Results.Conflict(new { error = "request_not_pending" });
    }

    private static async Task EventsAsync(HttpContext context, MutationEndpointServices services, JournalReader reader)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, services.Stopping);
        using var subscription = services.Broker.Subscribe();
        services.Activity.StreamOpened();
        try
        {
            await WriteEvent(context, "snapshot", subscription.Sequence, subscription.Snapshot.Select(view => WithRequester(view, reader)), services.Json, stream.Token).ConfigureAwait(false);
            await foreach (var envelope in subscription.Events.ReadAllAsync(stream.Token).ConfigureAwait(false))
            {
                switch (envelope.Event)
                {
                    case MutationAdded added:
                        await WriteEvent(context, "added", envelope.Sequence, WithRequester(added.View, reader), services.Json, stream.Token).ConfigureAwait(false);
                        break;
                    case MutationRemoved removed when removed.Channel == MutationChannel.Dashboard:
                        await WriteEvent(context, "removed", envelope.Sequence,
                            new { requestId = removed.RequestId, state = StateName(removed.State) }, services.Json, stream.Token).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (stream.IsCancellationRequested)
        {
        }
        finally
        {
            services.Activity.StreamClosed();
        }
    }

    private static object WithRequester(PendingMutationView view, JournalReader reader) => new
    {
        view.RequestId,
        view.Request,
        view.Environment,
        view.WriterSameAsReader,
        view.ExpiresAt,
        Requester = reader.MutationRequesterByRequestId(view.RequestId),
    };

    internal static void PersistEvent(MutationEndpointServices services, BrokerEvent change)
    {
        if (change is MutationAdded { TransferredFromMcp: true } added)
            services.Journal.UpdateMutation(added.View.RequestId, "pending", null, "click", services.Time.GetUtcNow());
        else if (change is MutationRemoved removed)
        {
            var status = removed.State switch
            {
                MutationState.Approved => null,
                MutationState.Denied => MutationStatus.Denied,
                MutationState.Expired => MutationStatus.Timeout,
                MutationState.Cancelled => null,
                _ => null,
            };
            var verification = removed.Channel == MutationChannel.Mcp ? "mcp" :
                removed.State is MutationState.Approved or MutationState.Denied ? "click" : null;
            services.Journal.UpdateMutation(removed.RequestId, StateName(removed.State), status, verification, services.Time.GetUtcNow());
        }
    }

    private static void PersistTerminal(MutationEndpointServices services, string id, string status)
    {
        var state = status switch
        {
            MutationStatus.Success => "succeeded",
            RollbackBenchmarkPolicy.Approved => "approved",
            MutationStatus.OutcomeUnknown => "outcome_unknown",
            MutationStatus.Timeout => "expired",
            MutationStatus.Denied => "denied",
            MutationStatus.Busy => "failed",
            _ => "failed",
        };
        services.Journal.UpdateMutation(id, state, status, null, services.Time.GetUtcNow());
    }

    private static async Task WriteEvent(HttpContext context, string name, long sequence, object data, JsonSerializerOptions json, CancellationToken ct)
    {
        await context.Response.WriteAsync($"id: {sequence}\nevent: {name}\ndata: {JsonSerializer.Serialize(data, json)}\n\n", ct).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void ValidateRequest(MutationRequest? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Profile) || request.Vars is null ||
            string.IsNullOrWhiteSpace(request.Engine) || string.IsNullOrWhiteSpace(request.Server) ||
            string.IsNullOrWhiteSpace(request.Database) || string.IsNullOrWhiteSpace(request.Sql) ||
            request.Parameters is null || request.Parameters.Any(parameter => parameter is null) ||
            request.Grantees is null || request.Grantees.Any(string.IsNullOrWhiteSpace) ||
            string.IsNullOrWhiteSpace(request.SessionKey) || request.TimeoutSeconds < 1 ||
            request.TimeoutSeconds > (request.RollbackBenchmark is null ? 600 : OperationLimits.CliQueryTimeoutSecondsMax) ||
            request.MaxRows < 1)
            throw new ArgumentException("The mutation request is incomplete.");
    }

    private static bool IdentityMatches(MutationRequest request, ResolvedTarget target) =>
        string.Equals(request.Engine, SqlEngineNames.Format(target.Engine), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(request.Server, target.Server, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(request.Database, target.Database, StringComparison.OrdinalIgnoreCase);

    private static SqlRiskTier ParseTier(string tier) => tier.ToLowerInvariant() switch
    {
        "dml" => SqlRiskTier.Dml,
        "schema" => SqlRiskTier.Schema,
        "privilege" => SqlRiskTier.Privilege,
        "opaque" => SqlRiskTier.Opaque,
        _ => SqlRiskTier.ReadOnly,
    };

    private static string StateName(MutationState state) => state switch
    {
        MutationState.Pending => "pending",
        MutationState.Approved => "approved",
        MutationState.Denied => "denied",
        MutationState.Expired => "expired",
        MutationState.Cancelled => "cancelled",
        MutationState.Executing => "executing",
        MutationState.Succeeded => "succeeded",
        MutationState.OutcomeUnknown => "outcome_unknown",
        _ => "failed",
    };

    private static IResult Error(int httpStatus, string error)
    {
        var wireStatus = error is MutationStatus.Unavailable or MutationStatus.DatabaseMismatch or
            MutationStatus.NotAMutation or MutationStatus.PrincipalProtected ? error : null;
        return Results.Json(new { status = wireStatus, error }, statusCode: httpStatus);
    }

    private static IResult ConfigurationUnavailable() => Results.Json(new
    {
        status = MutationStatus.Unavailable,
        error = "invalid_mutation_configuration",
        message = "Mutation configuration is invalid; click is the only supported verification method.",
    }, statusCode: StatusCodes.Status400BadRequest);

    private static bool IsSupportedConfiguration(SqlHarnessConfigLoadResult result) =>
        result.Status != SqlHarnessConfigStatus.Invalid &&
        string.Equals(result.Config.Mutations.Verification, "click", StringComparison.OrdinalIgnoreCase);
}