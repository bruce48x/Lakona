using System.Reflection;
using Lakona.Testing.Compilation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Lakona.Game.Server.Hotfix.Generators.Tests;

internal static class GeneratorTestHost
{
    public static GeneratorRunResult Run(
        string source,
        IReadOnlyDictionary<string, string>? globalOptions = null)
    {
        return Run(source, CreateDefaultReferences(), globalOptions);
    }

    public static GeneratorRunResult RunWithReference(
        string appSource,
        string referencedSource,
        IReadOnlyDictionary<string, string>? globalOptions = null,
        string assemblyName = "Shared") =>
        RunWithReferences(appSource, globalOptions, (assemblyName, referencedSource));

    public static GeneratorRunResult RunWithReferences(
        string appSource, IReadOnlyDictionary<string, string>? globalOptions,
        params (string Name, string Source)[] assemblies)
    {
        var references = CreateDefaultReferences();
        var allReferences = references.ToList();
        foreach (var (name, source) in assemblies)
        {
            var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var stream = new MemoryStream();
            var emit = compilation.Emit(stream);
            if (!emit.Success)
                throw new InvalidOperationException(string.Join(Environment.NewLine, emit.Diagnostics));
            stream.Position = 0;
            allReferences.Add(MetadataReference.CreateFromStream(stream));
        }
        return Run(appSource, allReferences, globalOptions);
    }

    public static TwoPhaseGeneratorRunResult RunWithGeneratedAppReference(
        string appSource,
        string hotfixSource,
        string appAssemblyName,
        string hotfixAssemblyName,
        IReadOnlyDictionary<string, string>? appGlobalOptions = null,
        IReadOnlyDictionary<string, string>? hotfixGlobalOptions = null,
        NullableContextOptions nullableContextOptions = NullableContextOptions.Disable)
    {
        var references = CreateDefaultReferences();
        var appTree = CSharpSyntaxTree.ParseText(appSource);
        var appCompilation = CSharpCompilation.Create(
            appAssemblyName,
            new[] { appTree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: nullableContextOptions));

        var generator = new HotfixGenerator();
        CreateDriver(generator, appGlobalOptions).RunGeneratorsAndUpdateCompilation(
            appCompilation,
            out var updatedApp,
            out var appGeneratorDiagnostics);

        var appResult = new GeneratorRunResult(
            string.Join(Environment.NewLine, updatedApp.SyntaxTrees.Skip(1).Select(static tree => tree.ToString())),
            appGeneratorDiagnostics,
            updatedApp.GetDiagnostics());

        using var appStream = new MemoryStream();
        var appEmit = updatedApp.Emit(appStream);
        if (!appEmit.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, appEmit.Diagnostics));
        }

        appStream.Position = 0;
        var hotfixReferences = references.Concat(new[] { MetadataReference.CreateFromStream(appStream) }).ToArray();
        var hotfixTree = CSharpSyntaxTree.ParseText(hotfixSource);
        var hotfixCompilation = CSharpCompilation.Create(
            hotfixAssemblyName,
            new[] { hotfixTree },
            hotfixReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: nullableContextOptions));

        CreateDriver(generator, hotfixGlobalOptions).RunGeneratorsAndUpdateCompilation(
            hotfixCompilation,
            out var updatedHotfix,
            out var hotfixGeneratorDiagnostics);

        var hotfixResult = new GeneratorRunResult(
            string.Join(Environment.NewLine, updatedHotfix.SyntaxTrees.Skip(1).Select(static tree => tree.ToString())),
            hotfixGeneratorDiagnostics,
            updatedHotfix.GetDiagnostics());

        return new TwoPhaseGeneratorRunResult(appResult, hotfixResult);
    }

    public static GeneratorAssemblyRunResult RunHotfixWithGeneratedAppReferenceAndEmit(
        string appSource,
        string hotfixSource,
        string appAssemblyName,
        string hotfixAssemblyName,
        IReadOnlyDictionary<string, string>? appGlobalOptions = null,
        IReadOnlyDictionary<string, string>? hotfixGlobalOptions = null)
    {
        var references = CreateDefaultReferences();
        var appTree = CSharpSyntaxTree.ParseText(appSource);
        var appCompilation = CSharpCompilation.Create(
            appAssemblyName,
            new[] { appTree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new HotfixGenerator();
        CreateDriver(generator, appGlobalOptions).RunGeneratorsAndUpdateCompilation(
            appCompilation,
            out var updatedApp,
            out var appGeneratorDiagnostics);

        using var appStream = new MemoryStream();
        var appEmit = updatedApp.Emit(appStream);
        if (!appEmit.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, appEmit.Diagnostics));
        }

        appStream.Position = 0;
        var hotfixReferences = references.Concat(new[] { MetadataReference.CreateFromStream(appStream) }).ToArray();
        var hotfixTree = CSharpSyntaxTree.ParseText(hotfixSource);
        var hotfixCompilation = CSharpCompilation.Create(
            hotfixAssemblyName,
            new[] { hotfixTree },
            hotfixReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CreateDriver(generator, hotfixGlobalOptions).RunGeneratorsAndUpdateCompilation(
            hotfixCompilation,
            out var updatedHotfix,
            out var hotfixGeneratorDiagnostics);

        var result = new GeneratorRunResult(
            string.Join(Environment.NewLine, updatedHotfix.SyntaxTrees.Skip(1).Select(static tree => tree.ToString())),
            appGeneratorDiagnostics.Concat(hotfixGeneratorDiagnostics).ToArray(),
            updatedHotfix.GetDiagnostics());

        using var hotfixStream = new MemoryStream();
        var hotfixEmit = updatedHotfix.Emit(hotfixStream);
        if (!hotfixEmit.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, hotfixEmit.Diagnostics));
        }

        hotfixStream.Position = 0;
        return new GeneratorAssemblyRunResult(result, Assembly.Load(hotfixStream.ToArray()));
    }

    public static GeneratorAssemblyRunResult RunAndEmit(
        string source,
        IReadOnlyDictionary<string, string>? globalOptions = null,
        string? outputPath = null)
    {
        var references = CreateDefaultReferences();
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "GeneratorTests." + Guid.NewGuid().ToString("N"),
            new[] { syntaxTree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        if (globalOptions?.GetValueOrDefault("build_property.LakonaProjectRole") == "Hotfix")
            compilation = compilation.WithTestApplication();
        var generator = new HotfixGenerator();
        CreateDriver(generator, globalOptions).RunGeneratorsAndUpdateCompilation(
            compilation,
            out var updated,
            out var diagnostics);

        var result = new GeneratorRunResult(
            string.Join(
                Environment.NewLine,
                updated.SyntaxTrees.Skip(1).Select(static tree => tree.ToString())),
            diagnostics,
            updated.GetDiagnostics());

        using var stream = new MemoryStream();
        var emit = updated.Emit(stream);
        if (!emit.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emit.Diagnostics));
        }

        stream.Position = 0;
        var bytes = stream.ToArray();
        if (outputPath is not null) File.WriteAllBytes(outputPath, bytes);
        return new GeneratorAssemblyRunResult(result, Assembly.Load(bytes));
    }

    private static GeneratorRunResult Run(
        string source,
        IReadOnlyList<MetadataReference> references,
        IReadOnlyDictionary<string, string>? globalOptions)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "GeneratorTests",
            new[] { syntaxTree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        if (globalOptions?.GetValueOrDefault("build_property.LakonaProjectRole") == "Hotfix")
            compilation = compilation.WithTestApplication();
        var generator = new HotfixGenerator();
        CreateDriver(generator, globalOptions).RunGeneratorsAndUpdateCompilation(
            compilation,
            out var updated,
            out var diagnostics);

        return new GeneratorRunResult(
            string.Join(
                Environment.NewLine,
                updated.SyntaxTrees.Skip(1).Select(static tree => tree.ToString())),
            diagnostics,
            updated.GetDiagnostics());
    }

    private static MetadataReference[] CreateDefaultReferences()
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => !assembly.IsDynamic && !string.IsNullOrWhiteSpace(assembly.Location))
            .Select(static assembly => TestAssemblyReferences.FromFile(assembly.Location))
            .Concat(new[]
            {
                TestAssemblyReferences.FromFile(typeof(Lakona.Game.Server.Hotfix.Abstractions.HotfixBehaviorOfAttribute).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Lakona.Game.Server.Hotfix.Dispatch.HotfixDispatch).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Lakona.Rpc.Core.RpcServiceAttribute).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Lakona.Game.Server.Hotfix.HotfixServiceCall<>).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(IServiceProvider).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(System.Net.Http.HttpClient).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(System.Net.WebSockets.WebSocket).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(System.Net.WebSockets.ClientWebSocket).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Lakona.Rpc.Server.RpcConnectionInfo).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Microsoft.Extensions.Configuration.IConfiguration).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Lakona.Game.Cluster.NodeId).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Lakona.Game.Server.Actors.Actor<>).Assembly.Location),
                TestAssemblyReferences.FromFile(typeof(Lakona.Game.Server.Hosting.LakonaRpcServiceBinder).Assembly.Location)
            })
            .Distinct(MetadataReferencePathComparer.Instance)
            .ToArray();
        return references;
    }

    private static GeneratorDriver CreateDriver(
        HotfixGenerator generator,
        IReadOnlyDictionary<string, string>? globalOptions)
    {
        return globalOptions is null
            ? CSharpGeneratorDriver.Create(generator)
            : CSharpGeneratorDriver.Create(
                new ISourceGenerator[] { generator.AsSourceGenerator() },
                optionsProvider: new TestAnalyzerConfigOptionsProvider(globalOptions));
    }

    private sealed class TestAnalyzerConfigOptionsProvider : AnalyzerConfigOptionsProvider
    {
        private static readonly AnalyzerConfigOptions EmptyOptions = new TestAnalyzerConfigOptions(
            new Dictionary<string, string>(StringComparer.Ordinal));

        private readonly AnalyzerConfigOptions globalOptions;

        public TestAnalyzerConfigOptionsProvider(IReadOnlyDictionary<string, string> globalOptions)
        {
            this.globalOptions = new TestAnalyzerConfigOptions(globalOptions);
        }

        public override AnalyzerConfigOptions GlobalOptions => globalOptions;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)
        {
            return EmptyOptions;
        }

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)
        {
            return EmptyOptions;
        }
    }

    private sealed class TestAnalyzerConfigOptions : AnalyzerConfigOptions
    {
        private readonly IReadOnlyDictionary<string, string> options;

        public TestAnalyzerConfigOptions(IReadOnlyDictionary<string, string> options)
        {
            this.options = options;
        }

        public override bool TryGetValue(string key, out string value)
        {
            if (options.TryGetValue(key, out var found))
            {
                value = found;
                return true;
            }

            value = string.Empty;
            return false;
        }
    }

    private sealed class MetadataReferencePathComparer : IEqualityComparer<MetadataReference>
    {
        public static readonly MetadataReferencePathComparer Instance = new();

        public bool Equals(MetadataReference? x, MetadataReference? y)
        {
            return string.Equals(x?.Display, y?.Display, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode(MetadataReference obj)
        {
            return StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Display ?? string.Empty);
        }
    }
}

internal sealed record GeneratorRunResult(
    string GeneratedSource,
    IReadOnlyList<Diagnostic> GeneratorDiagnostics,
    IReadOnlyList<Diagnostic> CompilationDiagnostics)
{
    public IReadOnlyList<Diagnostic> ErrorDiagnostics =>
        GeneratorDiagnostics.Concat(CompilationDiagnostics)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
}

internal sealed record TwoPhaseGeneratorRunResult(
    GeneratorRunResult App,
    GeneratorRunResult Hotfix);

internal sealed record GeneratorAssemblyRunResult(
    GeneratorRunResult Result,
    Assembly Assembly);
