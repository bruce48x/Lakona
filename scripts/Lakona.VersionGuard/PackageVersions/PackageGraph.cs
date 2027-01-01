namespace Lakona.VersionGuard.PackageVersions;

internal sealed class PackageGraph
{
    private readonly Dictionary<string, PackageProject> byPath;
    private readonly Dictionary<string, List<string>> reverseEdges = new(StringComparer.Ordinal);

    private PackageGraph(Dictionary<string, PackageProject> byPath)
    {
        this.byPath = byPath;
    }

    public static PackageGraph Create(IReadOnlyList<PackageProject> projects)
    {
        var byPath = projects.ToDictionary(project => project.ProjectPath, StringComparer.Ordinal);
        var graph = new PackageGraph(byPath);
        foreach (var project in projects)
        {
            foreach (var dependencyPath in project.ProjectReferences.Union(project.VersionSourceReferences, StringComparer.Ordinal))
            {
                if (!byPath.ContainsKey(dependencyPath))
                    continue;

                if (!graph.reverseEdges.TryGetValue(dependencyPath, out var consumers))
                {
                    consumers = [];
                    graph.reverseEdges.Add(dependencyPath, consumers);
                }

                consumers.Add(project.ProjectPath);
            }
        }

        return graph;
    }

    public PackageProject this[string projectPath] => byPath[projectPath];

    public IEnumerable<string> ConsumersOf(string dependencyPath)
    {
        return reverseEdges.TryGetValue(dependencyPath, out var consumers) ? consumers : [];
    }

    public IEnumerable<(string Path, string Root)> PropagateFrom(IEnumerable<string> roots)
    {
        var scheduled = new HashSet<string>(StringComparer.Ordinal);
        var work = new Queue<(string Path, string Root)>();
        foreach (var root in roots)
            if (scheduled.Add(root)) work.Enqueue((root, root));

        while (work.TryDequeue(out var current))
        {
            yield return current;
            foreach (var consumer in ConsumersOf(current.Path))
                if (scheduled.Add(consumer)) work.Enqueue((consumer, current.Root));
        }
    }

    public string DescribeRequirement(string path, string root)
    {
        var reason = path == root
            ? $"{byPath[path].PackageId} changed its packed inputs."
            : $"{FindPath(path, root)} requires a new consumer package version because {byPath[root].PackageId} changed.";
        return FindPath(path, path) is { } cycle ? $"{reason} Dependency cycle: {cycle}." : reason;
    }

    // Require at least one edge. A path back to the start identifies a real
    // cycle, unlike a second arrival at a shared consumer in a diamond.
    private string? FindPath(string consumerPath, string dependencyPath)
    {
        var queue = new Queue<string>();
        var parent = new Dictionary<string, string?>(StringComparer.Ordinal) { [consumerPath] = null };
        queue.Enqueue(consumerPath);

        while (queue.TryDequeue(out var current))
        {
            foreach (var next in byPath[current].ProjectReferences.Concat(byPath[current].VersionSourceReferences))
            {
                if (next == dependencyPath)
                {
                    var chain = new Stack<string>();
                    chain.Push(byPath[next].PackageId);
                    for (string? path = current; path is not null; path = parent[path])
                        chain.Push(byPath[path].PackageId);
                    return string.Join(" -> ", chain);
                }
                if (byPath.ContainsKey(next) && parent.TryAdd(next, current))
                    queue.Enqueue(next);
            }
        }

        return null;
    }
}
