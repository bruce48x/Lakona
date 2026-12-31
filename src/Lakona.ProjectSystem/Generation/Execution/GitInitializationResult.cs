namespace Lakona.ProjectSystem.Generation.Execution;

internal enum GitInitializationStatus
{
    InitializedAndCommitted,
    InitializedNoCommitMissingIdentity,
    InitializedNoCommitNoFiles,
    SkippedParentWorktree,
    SkippedAlreadyCommitted,
    SkippedGitUnavailable,
    InitializationFailed,
    CommitFailed,
    CanceledAfterPublication
}

internal sealed record GitInitializationResult(
    GitInitializationStatus Status,
    string? Reason = null);
