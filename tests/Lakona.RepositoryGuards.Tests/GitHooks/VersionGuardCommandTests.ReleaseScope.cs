using Lakona.VersionGuard;
using Lakona.VersionGuard.PackageVersions;
using Lakona.VersionGuard.ProjectSystemConsumers;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.GitHooks;

public sealed partial class VersionGuardCommandTests
{
    [Fact]
    public void A_zero_base_requires_a_proven_root_and_a_missing_base_never_means_no_change()
    {
        using var repository = CreateRepository();
        var reader = repository.Reader;
        var initial = repository.CommitTree();
        var zero = new string('0', initial.Length);
        Assert.Equal("all", ReleaseScope.Resolve(reader, zero, initial));
        Assert.Throws<InvalidDataException>(() => ReleaseScope.Resolve(reader, "", initial));

        repository.Stage("docs/note.md", "note");
        var first = repository.CommitTree(initial);
        repository.Stage("src/Lakona.Hub/feature.cs", "change");
        var second = repository.CommitTree(initial);
        var merge = repository.CommitTree(first, second);
        Assert.Equal("none", ReleaseScope.Resolve(reader, second, merge));
        Assert.Equal("all", ReleaseScope.Resolve(reader, first, merge));
        Assert.Equal("all", ReleaseScope.Resolve(reader, initial, merge));
        foreach (var unknown in new[] { "", zero, new string('1', merge.Length) })
        {
            var error = Assert.Throws<InvalidDataException>(() => ReleaseScope.Resolve(reader, unknown, merge));
            Assert.Contains("base", error.Message);
        }
    }

    [Theory]
    [InlineData("src/Lakona.Hub/界面 [1].cs", "all")]
    [InlineData("src/Lakona.Tool/it's 中文.cs", "nuget")]
    [InlineData("src/Lakona.ProjectSystem/模板.cs", "all")]
    [InlineData("skills/中文/说明.md", "all")]
    [InlineData("scripts/hub/工具.ps1", "all")]
    [InlineData("build/共通/组件.targets", "all")]
    [InlineData("docs/仅文档.md", "none")]
    public void Release_scope_classifies_the_same_literal_paths_as_the_guards(string path, string expected)
    {
        Assert.Equal(expected, ReleaseScope.Select([path], ProjectSystemReleaseInputs.Create()));
    }

    [Fact]
    public void Release_scope_reads_literal_names_from_the_selected_commits()
    {
        using var repository = CreateRepository();
        var baseline = repository.Head;
        repository.Stage("src/Lakona.Tool/it's 中文 [1].cs", "new");
        var tip = repository.Commit("Literal name", TestContext.Current.CancellationToken);
        repository.Stage("src/Lakona.Hub/unrelated.cs", "later");

        Assert.Equal("nuget", ReleaseScope.Resolve(repository.Reader, baseline, tip));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_release_input_cannot_disappear_through_a_move_or_deletion(bool move)
    {
        using var repository = CreateRepository();
        var baseline = repository.Head;
        repository.Remove("src/Lakona.Hub/旧名.cs");
        if (move) repository.Stage("docs/new.cs", "unchanged");
        var tip = repository.Commit("Remove Hub source", TestContext.Current.CancellationToken);

        var changes = new GitChangeSetReader(repository.Reader, GuardRange.Commits(baseline, tip));
        Assert.Contains("旧名.cs", Assert.Single(ReleaseVersionGuard.Hub(changes).Failures));
        Assert.Equal("all", ReleaseScope.Resolve(repository.Reader, baseline, tip));
        Assert.Equal("all", ReleaseScope.Resolve(repository.Reader, tip, baseline));
    }

    [Fact]
    public void Untracked_names_are_literal_in_the_working_tree_and_absent_from_the_release()
    {
        using var repository = CreateRepository();
        var tip = repository.Head;
        var file = OperatingSystem.IsWindows() ? "新名称 [1].cs" : "新名称\t\"test\"\n.cs";
        repository.WriteFile("src/Lakona.Hub/" + file, "untracked");
        var changes = new GitChangeSetReader(repository.Reader, GuardRange.Commits(tip, "WORKTREE"));
        Assert.Contains(file, Assert.Single(ReleaseVersionGuard.Hub(changes).Failures));
        Assert.Equal("none", ReleaseScope.Resolve(repository.Reader, tip, tip));
    }
}
