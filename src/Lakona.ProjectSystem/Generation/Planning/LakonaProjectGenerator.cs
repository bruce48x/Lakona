using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Execution;

namespace Lakona.ProjectSystem.Generation.Planning;

internal sealed class LakonaProjectGenerator(
    LakonaProjectPlanBuilder planBuilder,
    GenerationExecutor executor,
    GitInitializer gitInitializer,
    IUnityDependencyRestorer? unityDependencyRestorer = null)
{
    public Task<LakonaProjectGenerationResult> GenerateAsync(
        LakonaProjectSpec spec,
        CancellationToken cancellationToken) =>
        GenerateAsync(spec, progress: null, cancellationToken);

    public async Task<LakonaProjectGenerationResult> GenerateAsync(
        LakonaProjectSpec spec,
        IProgress<LakonaProjectCreationProgress>? progress,
        CancellationToken cancellationToken)
    {
        UnityRestoreInputs? inputs = null;
        if (ClientEnginePolicy.IsUnityCompatible(spec.ClientEngine))
        {
            progress?.Report(new LakonaProjectCreationProgress(LakonaProjectCreationStage.RestoringClientDependencies));
            if (unityDependencyRestorer is not null)
            {
                inputs = await unityDependencyRestorer.PrepareAsync(spec, cancellationToken).ConfigureAwait(false);
                spec = spec with
                {
                    ClientEditorVersion = inputs.Editor.Version,
                    ClientEditorRevision = inputs.Editor.Revision,
                    UnityPackages = inputs.Packages
                };
            }
        }

        var plan = planBuilder.Build(spec);
        var restoredDependencies = unityDependencyRestorer is null || inputs is null
            ? null
            : await unityDependencyRestorer.RestoreAsync(plan, inputs, cancellationToken).ConfigureAwait(false);
        string? publicationNotice;
        using (restoredDependencies)
        {
            progress?.Report(new LakonaProjectCreationProgress(LakonaProjectCreationStage.WritingProject));
            publicationNotice = await executor.ExecuteAsync(plan, restoredDependencies?.RootPath, cancellationToken,
                spec.ClientEngine == ClientEngine.Web ? GenerateWebSdkAsync : null).ConfigureAwait(false);
        }

        async Task GenerateWebSdkAsync(string stage, CancellationToken token)
        {
            progress?.Report(new LakonaProjectCreationProgress(LakonaProjectCreationStage.GeneratingWebSdk));
            var artifacts = Path.Combine(stage, "_artifacts");
            var existing = Directory.Exists(artifacts);
            await LakonaWebSdkGenerator.ExportAsync(stage, Path.Combine(stage, "Shared"), Path.Combine(stage, "Server"),
                Path.Combine(stage, "Client"), spec.DotNetExecutablePath, token).ConfigureAwait(false);
            // Shared build paths contain the staging directory. Publish only the template and SDK.
            if (!existing && Directory.Exists(artifacts)) Directory.Delete(artifacts, recursive: true);
        }

        // Publication has completed. Retry Git inside this project, never recreate it.
        GitInitializationResult gitResult;
        try
        {
            progress?.Report(new LakonaProjectCreationProgress(LakonaProjectCreationStage.InitializingGit));
            cancellationToken.ThrowIfCancellationRequested();
            gitResult = await gitInitializer.InitializeAsync(plan.RootPath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            gitResult = new(GitInitializationStatus.CanceledAfterPublication, "Git canceled. Review the existing repository before continuing.");
        }
        catch (Exception ex)
        {
            gitResult = new(GitInitializationStatus.InitializationFailed, ex.Message);
        }

        var notice = restoredDependencies?.CleanupNotice;
        if (publicationNotice is not null) notice = $"{notice} {publicationNotice}".Trim();
        try { progress?.Report(new LakonaProjectCreationProgress(LakonaProjectCreationStage.Completed)); }
        catch (Exception ex) { notice = $"{notice} Completion notification failed. {ex.Message}".Trim(); }
        return new LakonaProjectGenerationResult(plan.RootPath, gitResult, notice);
    }
}
