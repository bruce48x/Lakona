using System.Xml.Linq;
using Xunit;

namespace Lakona.RepositoryGuards.Tests;

public sealed class TemporaryGitRepositoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nested_fixtures_preserve_partial_staging_and_all_caller_files(bool exportRepository)
    {
        using var caller = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
        using var scratch = new TemporaryDirectory();
        caller.WriteFile("user.txt", "original\n");
        caller.Commit("Initial", TestContext.Current.CancellationToken);
        var alternate = Path.Combine(caller.Root, ".git", "alternate.index");
        caller.Stage("user.txt", "alternate\n");
        File.Copy(Path.Combine(caller.Root, ".git", "index"), alternate);
        caller.Stage("user.txt", "staged\n");
        caller.WriteFile("user.txt", "unstaged\n");
        // Keep two distinct indices so that touching either is observable.
        var before = Snapshot(caller.Root);
        var child = caller.CreateProcess("dotnet");
        child.WorkingDirectory = scratch.Root;
        child.Environment["GIT_INDEX_FILE"] = exportRepository ? alternate : Path.Combine(caller.Root, ".git", "index");
        if (exportRepository)
        {
            var git = Path.Combine(caller.Root, ".git");
            child.Environment["GIT_DIR"] = git;
            child.Environment["GIT_WORK_TREE"] = caller.Root;
            child.Environment["GIT_COMMON_DIR"] = git;
            child.Environment["GIT_OBJECT_DIRECTORY"] = Path.Combine(git, "objects");
        }
        var method = $"{typeof(TemporaryGitRepositoryTests).FullName}.{nameof(Independent_fixtures_handle_failure_and_cancellation)}";
        var report = Path.Combine(scratch.Root, "child.xml");
        foreach (var arg in new[] { typeof(TemporaryGitRepositoryTests).Assembly.Location, "-method", method, "-xml", report })
            child.ArgumentList.Add(arg);

        var result = FixtureProcess.Run(child, TestContext.Current.CancellationToken);

        Assert.Equal(before, Snapshot(caller.Root));
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        var test = Assert.Single(XDocument.Load(report).Descendants("test"));
        Assert.Equal(method, (string?)test.Attribute("name"));
        Assert.Equal("Pass", (string?)test.Attribute("result"));
    }

    [Fact]
    public async Task Independent_fixtures_handle_failure_and_cancellation()
    {
        var token = TestContext.Current.CancellationToken;
        using var first = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
        using var second = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
        first.WriteFile("first", "one");
        second.WriteFile("second", "two");

        await Task.WhenAll(
            Task.Run(() => first.Commit("first", TestContext.Current.CancellationToken), token),
            Task.Run(() => second.Commit("second", TestContext.Current.CancellationToken), token));

        Assert.Equal(["first"], first.Reader.TrackedFiles("*"));
        Assert.Equal(["second"], second.Reader.TrackedFiles("*"));
        Assert.NotEqual(first.Head, second.Head);
        var nested = first.CreateProcess("pwsh");
        nested.ArgumentList.Add("-NoProfile");
        nested.ArgumentList.Add("-Command");
        nested.ArgumentList.Add("git config --local fixture.owner first; git rev-parse HEAD");
        var result = FixtureProcess.Run(nested, token);
        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Equal(first.Head, result.StandardOutput.Trim());

        // An empty commit must really fail in the owned repository.
        Assert.Throws<InvalidOperationException>(() => first.Commit("empty", TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => first.Stage("../outside", "no"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => TemporaryGitRepository.Create(cancellation.Token));

        var original = second.Head;
        second.WriteFile("second", "waiting for commit");
        var hook = Path.Combine(second.Root, ".git", "hooks", "pre-commit");
        second.WriteFile(".git/hooks/pre-commit", "#!/bin/sh\necho ready > .git/started\nexec sleep 60\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var gate = CancellationTokenSource.CreateLinkedTokenSource(token);
        gate.CancelAfter(TimeSpan.FromSeconds(20));
        using var active = CancellationTokenSource.CreateLinkedTokenSource(token);
        var commit = Task.Run(() => second.Commit("cancelled", active.Token), token);
        try
        {
            while (!File.Exists(Path.Combine(second.Root, ".git", "started")) && !commit.IsCompleted)
                await Task.Delay(20, gate.Token);
            Assert.False(commit.IsCompleted);
        }
        finally
        {
            active.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commit);
        }
        Assert.Equal(original, second.Head);
    }

    private static SortedDictionary<string, string> Snapshot(string root) =>
        new(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(root, path), path => Convert.ToBase64String(File.ReadAllBytes(path))));
}
