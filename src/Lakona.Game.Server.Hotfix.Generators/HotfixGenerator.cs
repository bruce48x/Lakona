using System.Linq;
using Microsoft.CodeAnalysis;

namespace Lakona.Game.Server.Hotfix.Generators
{
    [Generator]
    public sealed class HotfixGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var options = context.AnalyzerConfigOptionsProvider.Select(static (provider, cancellationToken) =>
            {
                _ = cancellationToken;
                return HotfixGeneratorOptions.From(provider.GlobalOptions);
            });

            HotfixRpcServiceGenerator.Register(context, options);
            context.RegisterSourceOutput(context.CompilationProvider.Combine(options), static (output, input) =>
            {
                var (compilation, settings) = input;
                var manifest = settings.IsHotfixProject ? new HotfixManifestGenerator() : null;
                HotfixActorGenerator.Generate(output, compilation, manifest);
                HotfixTimerGenerator.ValidateActorTimers(output, compilation, manifest);
                HotfixComponentGenerator.GenerateComponentRegistration(output, compilation, manifest);
                if (manifest is null) return;
                HotfixHttpGenerator.ValidateHttpServices(output, compilation, manifest);
                manifest.Emit(output, compilation);
            });
            context.RegisterSourceOutput(options, static (output, value) =>
            {
                if (value.GenerateStableRpcServices || value.IsHotfixProject)
                    output.AddSource("LakonaProjectRole.g.cs",
                        "[assembly: global::System.Reflection.AssemblyMetadataAttribute(\"LakonaProjectRole\", \""
                        + (value.IsHotfixProject ? "Hotfix" : "ServerApp") + "\")]\n");
            });
        }
    }
}
