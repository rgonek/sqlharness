namespace SqlHarness.Core;

/// <summary>Identifies recovery from the projection selected for output.</summary>
public sealed record AgentArtifactContinuation(string ArtifactId, string Section, int Cursor)
{
    public static AgentArtifactContinuation? From(object? projected) => projected switch
    {
        ArtifactOperatorsSection p when p.Continuation is int next && next > p.Cursor =>
            new(p.ArtifactId, ArtifactReader.OperatorsSection, next),
        ArtifactPlanSection p when p.Continuation is int next && next > p.Cursor =>
            new(p.ArtifactId, ArtifactReader.PlanSection, next),
        ArtifactStatementsSection p when p.Continuation is int next && next > p.Cursor =>
            new(p.ArtifactId, ArtifactReader.StatementsSection, next),
        ArtifactStatementSummarySection p when p.Continuation is int next && next > p.Cursor =>
            new(p.ArtifactId, ArtifactReader.StatementSummarySection, next),
        ArtifactMatrixCellsSection p when p.Continuation is int next && next > p.Cursor =>
            new(p.ArtifactId, ArtifactReader.MatrixCellsSection, next),
        CompareMatrixBenchmarkSummary { MatrixArtifactId: { } id, Continuation: int next } =>
            new(id, ArtifactReader.MatrixCellsSection, next),
        AgentMatrixOutput { MatrixArtifactId: { } id, Continuation: int next } =>
            new(id, ArtifactReader.MatrixCellsSection, next),
        _ => null,
    };
}

public static class AgentOutputRecovery
{
    public static string? QueryRowLimitHelp(object? projected, string option) =>
        projected is AgentCompactQuery query && query.ResultSets.Any(set => set.SourceOmittedRowCount > 0)
            ? $"Rows were omitted by {option}. Raise the row limit up to 500 or narrow the query."
            : null;
}