namespace SqlHarness.Core.Mutations;

public interface IMutationBrokerClient
{
    /// <summary>Submits and waits for the terminal result, reporting brief progress periodically.</summary>
    Task<MutationBrokerResult> SubmitAsync(MutationRequest request, IProgress<string>? progress, CancellationToken ct);
}

public sealed record MutationBrokerResult(string Status, string? Message, SqlHarnessQueryReport? Result);

/// <summary>Module result for an unapproved, non-dry-run mutation.</summary>
public sealed record SqlHarnessMutationPrepared(MutationRequest Request);
/// <summary>Local authenticated, broker-owned MCP approval channel.</summary>
public interface IMcpMutationBrokerClient
{
    Task<McpMutationBeginResult> BeginAsync(MutationRequest request, DateTimeOffset deadline, CancellationToken ct);
    Task<MutationBrokerResult> DecideAsync(string handle, bool approve, CancellationToken ct);
    Task<MutationBrokerResult> HandoffToDashboardAsync(string handle, CancellationToken ct);
    Task<MutationBrokerResult> CancelAsync(string handle, CancellationToken ct);
}

public sealed record McpMutationReview(string Handle, MutationRequest Request, string Environment,
    bool WriterSameAsReader, DateTimeOffset ExpiresAt);
public sealed record McpMutationBeginResult(McpMutationReview? Review, MutationBrokerResult? Result);