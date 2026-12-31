namespace Lakona.VersionGuard;

internal enum GuardMode { Staged, Development, Worktree, Commits }

internal sealed record GuardRange
{
    private GuardRange(GuardMode mode, string? baseline = null, string? head = null)
    {
        Mode = mode;
        Base = baseline;
        Head = head;
    }

    public GuardMode Mode { get; }
    public string? Base { get; }
    public string? Head { get; }

    public static GuardRange Staged { get; } = new(GuardMode.Staged);
    public static GuardRange Development { get; } = new(GuardMode.Development);
    public static GuardRange Worktree { get; } = new(GuardMode.Worktree);

    public static GuardRange Commits(string baseline, string head)
    {
        if (InvalidRef(baseline) || InvalidRef(head))
            throw new ArgumentException("Provide both valid base and head revisions.");
        return head == "WORKTREE" ? new(GuardMode.Worktree, baseline) : new(GuardMode.Commits, baseline, head);
    }

    private static bool InvalidRef(string revision) =>
        string.IsNullOrWhiteSpace(revision) || revision.StartsWith('-') || revision.All(c => c == '0');

    public static GuardRange FromEnvironment(string prefix)
    {
        var baseline = Environment.GetEnvironmentVariable(prefix + "_BASE");
        var head = Environment.GetEnvironmentVariable(prefix + "_HEAD");
        return string.IsNullOrEmpty(baseline) && string.IsNullOrEmpty(head)
            ? Development
            : Commits(baseline ?? "", head ?? "");
    }
}
