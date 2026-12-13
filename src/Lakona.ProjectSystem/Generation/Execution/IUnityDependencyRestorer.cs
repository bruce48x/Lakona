using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;

namespace Lakona.ProjectSystem.Generation.Execution;

internal sealed record UnityRestoreInputs(UnityEditorInstallation Editor, IReadOnlyList<UnityPackage> Packages);

internal interface IUnityDependencyRestorer
{
    Task<UnityRestoreInputs> PrepareAsync(
        LakonaProjectSpec spec,
        CancellationToken cancellationToken);

    Task<RestoredUnityDependencies> RestoreAsync(
        GenerationPlan plan,
        UnityRestoreInputs inputs,
        CancellationToken cancellationToken);
}
