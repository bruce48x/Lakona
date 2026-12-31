using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Guardrails;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Hotfix;

namespace Lakona.Game.Server.Health;

public sealed class LakonaGameReadinessEvaluator
{
    private readonly LakonaGameRuntimeOptions _runtime;
    private readonly ClusterOptions _clusterOptions;
    private readonly LakonaHealthReadinessState _readinessState;
    private readonly LakonaGameRuntimeValidator _validator;
    private readonly LakonaServerReadinessState? _serverReadiness;
    private readonly DistributedWorkAdmissionGate? _admissionGate;
    private readonly IHotfixManager? _hotfixManager;

    internal const string DistributedAdmissionClosedCode = "LAKONA10153";

    public LakonaGameReadinessEvaluator(
        LakonaGameRuntimeOptions runtime,
        ClusterOptions clusterOptions,
        LakonaHealthReadinessState readinessState,
        LakonaGameRuntimeValidator validator)
        : this(
            runtime,
            clusterOptions,
            readinessState,
            validator,
            serverReadiness: null,
            admissionGate: null)
    {
    }

    internal LakonaGameReadinessEvaluator(
        LakonaGameRuntimeOptions runtime,
        ClusterOptions clusterOptions,
        LakonaHealthReadinessState readinessState,
        LakonaGameRuntimeValidator validator,
        LakonaServerReadinessState? serverReadiness,
        DistributedWorkAdmissionGate? admissionGate = null,
        IHotfixManager? hotfixManager = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _clusterOptions = clusterOptions ?? throw new ArgumentNullException(nameof(clusterOptions));
        _readinessState = readinessState ?? throw new ArgumentNullException(nameof(readinessState));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _serverReadiness = serverReadiness;
        _admissionGate = admissionGate;
        _hotfixManager = hotfixManager;
    }

    public LakonaGameReadinessSnapshot Evaluate()
    {
        // Current is the published snapshot, even during activation or from
        // inside an older request's leased execution context.
        var assemblyPath = _hotfixManager?.Current.SourcePath ?? _readinessState.HotfixAssemblyPath;
        var result = _validator.Validate(_runtime, _clusterOptions, assemblyPath);
        var diagnostics = result.Diagnostics
            .Concat(_serverReadiness?.Diagnostics ?? [])
            .Concat(_admissionGate is not null && !_admissionGate.IsOpen
                ?
                [
                    new LakonaGameDiagnostic(
                        DistributedAdmissionClosedCode,
                        LakonaGameDiagnosticSeverity.Error,
                        "This node is not accepting new distributed work.",
                        "Route traffic to a ready node.")
                ]
                : [])
            .ToArray();
        return new LakonaGameReadinessSnapshot(
            diagnostics.All(static diagnostic =>
                diagnostic.Severity != LakonaGameDiagnosticSeverity.Error),
            diagnostics);
    }
}

public sealed record LakonaGameReadinessSnapshot(
    bool Succeeded,
    IReadOnlyList<LakonaGameDiagnostic> Diagnostics);

public sealed record LakonaHealthReadinessState(string HotfixAssemblyPath)
{
    public static LakonaHealthReadinessState Defaults()
    {
        return new LakonaHealthReadinessState(
            Path.Combine(AppContext.BaseDirectory, "hotfix", "Server.Hotfix.dll"));
    }
}
