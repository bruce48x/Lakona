namespace Lakona.ProjectSystem;

public sealed class LakonaWebSdkPlan
{
    internal LakonaWebSdkPlan(LakonaProjectInspection project, ClientFileTransaction files, string[] targets,
        bool named, List<string> unconfirmed, List<string> conflicts)
    {
        Project = project;
        Files = files;
        Targets = Array.AsReadOnly(targets);
        Named = named;
        Unconfirmed = unconfirmed.AsReadOnly();
        Conflicts = conflicts.AsReadOnly();
    }

    internal LakonaProjectInspection Project { get; }
    internal ClientFileTransaction Files { get; }
    internal bool Named { get; }
    public string? CleanupNotice { get; internal set; }
    public IReadOnlyList<string> Targets { get; }
    public IReadOnlyList<string> Unconfirmed { get; }
    public IReadOnlyList<string> Conflicts { get; }

    internal void Authorize(bool overwrite)
    {
        if (overwrite && !Named)
            throw new InvalidOperationException("Use --overwrite only with --name and a single Web client.");
        if (Unconfirmed.Count != 0 || (Conflicts.Count != 0 && !overwrite))
        {
            var message = "Select one Web client with --name. Review files before using --overwrite.";
            throw new InvalidOperationException(string.Join(Environment.NewLine,
                Unconfirmed.Select(p => $"Unconfirmed Web directory: {p}")
                    .Concat(Conflicts.Select(p => $"Existing or edited file: {p}")).Append(message)));
        }
    }
}
