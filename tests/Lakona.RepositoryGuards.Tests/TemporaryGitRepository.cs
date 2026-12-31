using System.Diagnostics;
using Lakona.VersionGuard.PackageVersions;
using Xunit;

namespace Lakona.RepositoryGuards.Tests;

// Write capabilities exist only on a directory allocated by this instance.
internal sealed class TemporaryGitRepository : TemporaryDirectory
{
    private TemporaryGitRepository() { }

    public static TemporaryGitRepository Create(CancellationToken cancellationToken)
    {
        var repository = new TemporaryGitRepository();
        try
        {
            repository.Git(cancellationToken, "init", "--quiet", "--template=");
            repository.Git(cancellationToken, "config", "--local", "user.name", "Lakona Tests");
            repository.Git(cancellationToken, "config", "--local", "user.email", "lakona-tests@example.invalid");
            return repository;
        }
        catch
        {
            repository.Dispose();
            throw;
        }
    }

    public GitRepositoryReader Reader => new(Root, CreateProcess("git").Environment.AsReadOnly());
    public string Head => Git(TestContext.Current.CancellationToken, "rev-parse", "HEAD").Trim();
    public string HooksPath => Git(TestContext.Current.CancellationToken, "config", "--local", "--get", "core.hooksPath").Trim();

    public ProcessStartInfo CreateProcess(string executable)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // Also isolate grandchildren (pwsh -> git). This covers every --local-env-vars
        // entry, injected config and namespace, without changing the test host's environment.
        foreach (var name in info.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(name);

        info.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, ".git", "empty-global");
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_CEILING_DIRECTORIES"] = Directory.GetParent(Root)!.FullName;
        return info;
    }

    public void Stage(string path, string content)
    {
        WriteFile(path, content);
        Git(TestContext.Current.CancellationToken, "add", "--", path);
    }

    public void RegisterIntentToAdd(string path)
    {
        Resolve(path);
        Git(TestContext.Current.CancellationToken, "add", "--intent-to-add", "--", path);
    }

    public string WriteTree() => Git(TestContext.Current.CancellationToken, "write-tree").Trim();

    public string CommitTree(params string[] parents)
    {
        var args = new List<string> { "commit-tree", WriteTree(), "-m", "Fixture tree" };
        foreach (var parent in parents) args.AddRange(["-p", parent]);
        return Git(TestContext.Current.CancellationToken, args.ToArray()).Trim();
    }

    public string AnnotateHead(string tag)
    {
        Git(TestContext.Current.CancellationToken, "tag", "-a", tag, "-m", "Fixture tag");
        return Git(TestContext.Current.CancellationToken, "rev-parse", "--verify", $"refs/tags/{tag}").Trim();
    }

    public void Remove(string path)
    {
        Resolve(path);
        Git(TestContext.Current.CancellationToken, "rm", "--", path);
    }

    public string Commit(string message, CancellationToken cancellationToken)
    {
        Git(cancellationToken, "add", "--", ".");
        Git(cancellationToken, "commit", "-m", message);
        return Head;
    }

    private string Git(CancellationToken cancellationToken, params string[] arguments)
    {
        var info = CreateProcess("git");
        info.ArgumentList.Add("--git-dir=" + Path.Combine(Root, ".git"));
        info.ArgumentList.Add("--work-tree=" + Root);
        info.ArgumentList.Add("--literal-pathspecs");
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        var result = FixtureProcess.Run(info, cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"git {arguments[0]} failed ({result.ExitCode}): {result.StandardError}{result.StandardOutput}");
        return result.StandardOutput;
    }
}

internal sealed record FixtureProcess(int ExitCode, string StandardOutput, string StandardError)
{
    public static FixtureProcess Run(ProcessStartInfo info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Failed to start {info.FileName}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var registration = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* Already exited. */ }
        });
        process.WaitForExit();
        var result = new FixtureProcess(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
}
