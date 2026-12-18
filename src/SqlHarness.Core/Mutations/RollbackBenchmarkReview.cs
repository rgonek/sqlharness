namespace SqlHarness.Core.Mutations;

/// <summary>One warmup and Repeat measured executions of each supplied variant.</summary>
public sealed record RollbackBenchmarkReview(int Repeat, string? CandidateSql, string RunId);

public sealed record SqlHarnessRollbackDmlOptions(
    string? ExpectDatabase,
    IMutationBrokerClient? ApprovalBroker,
    string SessionKey);