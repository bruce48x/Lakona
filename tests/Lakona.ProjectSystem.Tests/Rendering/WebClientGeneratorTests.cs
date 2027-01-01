using System.Runtime.Loader;
using System.Text.Json;
using Lakona.Rpc.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Lakona.ProjectSystem.Tests.Rendering;

public sealed class WebClientGeneratorTests
{
    private const string Contract = """
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;
        [assembly: System.Reflection.AssemblyMetadata("LakonaProjectRole", "Shared")]
        namespace Contracts;

        [RpcService(37, ApiGroup = "Social", ApiName = "Channel", NotificationContract = typeof(IEvents))]
        public interface IChatService
        {
            [RpcMethod(5)] ValueTask<Message> SendAsync(Message message);
        }

        [RpcNotificationContract]
        public interface IEvents
        {
            [RpcNotification(9)] void Received(Message message);
        }

        public class Message
        {
            public long Id;
            public string? Body { get; set; }
            public int[] Tags { get; set; } = [];
        }
        """;

    [Fact]
    public void InheritedContractsDoNotPublishPartialWebClients()
    {
        var result = Generate(Contract.Replace("interface IChatService", "interface IChatService : System.IDisposable"));
        Assert.Empty(result.GeneratedSources);
        Assert.Contains("without base interfaces", Assert.Single(result.Diagnostics).GetMessage());
    }

    [Fact]
    public void WebRequestsRequireAValueAndPreserveNullableResultsNotificationsAndMembers()
    {
        var result = Generate(Contract.Replace("ValueTask<Message> SendAsync(Message message);", """
            ValueTask<Message?> SendAsync(Message? message);
            [RpcMethod(6)] ValueTask<int?> Count(int? number);
            """).Replace("Received(Message message)", "Received(Message? message)"));
        Assert.Empty(result.Diagnostics);
        var assets = Assets(result);
        Assert.Contains("\"SendAsync\"(request: Message, options?: CallOptions): Promise<Message | null>", assets);
        Assert.Contains("\"Count\"(request: number, options?: CallOptions): Promise<number | null>", assets);
        Assert.Contains("\"Received\"?(value: Message | null)", assets);
        Assert.Contains("\"Body\": string | null", assets);
    }

    [Fact]
    public void ThirdPartyAttributesCannotRegisterServicesOrShadowCoreMethods()
    {
        var result = Generate(Contract + """

            public static class Other
            {
                public sealed class RpcServiceAttribute(int id) : System.Attribute { }
                public sealed class RpcMethodAttribute(int id) : System.Attribute { }
            }
            [Other.RpcService(37)]
            public interface IExternal
            {
                [Other.RpcMethod(5)] ValueTask<Message> SendAsync(Message message);
            }
            """);
        Assert.Empty(result.Diagnostics);
        var assets = Assets(result);
        Assert.Contains("call(37, 5, request, false, options)", assets);
        Assert.DoesNotContain("IExternal", assets);
    }

    [Fact]
    public void SharedChangesReachTheModuleAndDeclarationsWithoutExposingLocalServices()
    {
        var original = Generate(Contract);
        Assert.Empty(original.Diagnostics);
        var assets = Assets(original);
        Assert.Contains("[\"Social\"]", assets);
        Assert.Contains("[\"Channel\"]", assets);
        Assert.Contains("call(37, 5, request, false, options)", assets);
        Assert.Contains("[\"37/9\", { scope: \"Channel\", name: \"Received\", flat: true }]", assets);
        Assert.Contains("\"Id\": string", assets);
        Assert.Contains("\"Body\": string | null", assets);
        Assert.Contains("\"Tags\": Array<number>", assets);
        Assert.DoesNotContain("PrivateAsync", assets);

        var updated = Assets(Generate(Contract.Replace("SendAsync", "PublishAsync")
            .Replace("long Id", "uint Sequence")));
        Assert.DoesNotContain("SendAsync", updated);
        Assert.Contains("\"PublishAsync\"(request: Message, options?: CallOptions): Promise<Message>", updated);
        Assert.Contains("\"Sequence\": number", updated);
    }

    [Fact]
    public void UnsupportedFieldFailsGenerationWithMemberName()
    {
        var result = Generate(Contract.Replace("long Id", "object Price"));
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("LAKONA41001", diagnostic.Id);
        Assert.Contains("Message.Price", diagnostic.GetMessage());
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void ClosedGenericsEnumsAndNullableDictionaryValuesKeepTheirWireShape()
    {
        var contract = Contract.Replace("public long Id;", """
            public decimal Price;
            public Page<string?>? Names;
            public Page<int> Scores = new();
            public System.Collections.Generic.Dictionary<long, Page<Message?>?>? Links;
            public System.Collections.Generic.Dictionary<Slot, Item?>? Slots;
            public Huge HugeValue;
            """) + """

            public class Page<T> { public T[] Items = []; }
            public enum Slot { Left = -1, Right = 8 }
            public enum Huge : ulong { All = ulong.MaxValue }
            public record Item(int Count);
            """;
        var result = Generate(contract);
        Assert.Empty(result.Diagnostics);
        var assets = Assets(result);
        Assert.Contains("\"Price\": string", assets);
        Assert.Contains("Array<string | null>", assets);
        Assert.Contains("Array<Message | null>", assets);
        Assert.Contains("\"Links\": Record<string,", assets);
        Assert.Contains("\"Slots\": Record<number, Item | null> | null", assets);
        Assert.Contains("[\"Left\"]: -1", assets);
        Assert.Contains("[\"All\"]: \"18446744073709551615\"", assets);
    }

    [Fact]
    public void GeneratedJsonProfileRoundTripsNumericKeysAndRejectsPrecisionLoss()
    {
        var contract = Contract.Replace("public long Id;", """
            public decimal Price { get; set; }
            public System.Collections.Generic.Dictionary<long, Token>? Tokens { get; set; }
            public System.Collections.Generic.Dictionary<Token, decimal>? Balances { get; set; }
            public System.Collections.Generic.Dictionary<Slot, ulong>? Counts { get; set; }
            public Numbers Values { get; set; }
            public Slot[] States { get; set; }
            public Mask Permissions { get; set; }
            public Token Unknown { get; set; }
            """) + """

            public enum Token : ulong { Max = ulong.MaxValue }
            public enum Slot : short { Left = -1, Alias = -1, Right = 1 }
            [System.Flags] public enum Mask { Read = 1, Write = 2 }
            [System.Text.Json.Serialization.JsonNumberHandling(
                System.Text.Json.Serialization.JsonNumberHandling.WriteAsString |
                System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)]
            public class Numbers
            {
                public int Scalar { get; set; }
                public int?[] Slots { get; set; }
                public int[][] Rows { get; set; }
                public System.Collections.Generic.List<int> List { get; set; }
                public System.Collections.Generic.Dictionary<int, int> Points { get; set; }
                [System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.Strict)]
                public int[] Strict { get; set; }
                public Child Nested { get; set; }
            }
            public record Child(int Score);
            """;
        var generated = Generate(contract);
        Assert.Empty(generated.Diagnostics);
        var declarations = Assets(generated);
        Assert.Contains("\"Scalar\": string", declarations);
        Assert.Contains("\"Slots\": Array<string | null>", declarations);
        Assert.Contains("\"Rows\": Array<Array<number>>", declarations);
        Assert.Contains("\"List\": Array<string>", declarations);
        Assert.Contains("\"Points\": Record<number, string>", declarations);
        Assert.Contains("\"Strict\": Array<number>", declarations);
        Assert.Contains("\"Score\": number", declarations);
        Assert.Contains("export type Slot = number", declarations);
        Assert.Contains("export type Mask = number", declarations);
        Assert.Contains("export type Token = string", declarations);
        Assert.Contains("readonly \"Alias\": -1", declarations);
        var sources = generated.GeneratedSources.Select(s => s.SyntaxTree);
        var syntax = CSharpSyntaxTree.ParseText(contract, cancellationToken: TestContext.Current.CancellationToken);
        var profile = CSharpCompilation.Create("WebProfile", [syntax, .. sources],
            References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var result = profile.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("WebProfile", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(stream);
            var type = assembly.GetType("Contracts.Message")!;
            var assets = assembly.GetType("Lakona.Game.Web.WebAssets")!;
            VerifyAssetPublication(assets);
            var options = (JsonSerializerOptions)assets.GetMethod("JsonOptions")!.Invoke(null, null)!;
            const string json = """
                {
                  "Price": "79228162514264337593543950335",
                  "Tokens": { "-9223372036854775808": "18446744073709551615" },
                  "Balances": { "18446744073709551615": "0.0000000000000000000000000001" },
                  "Counts": { "-1": "18446744073709551615" },
                  "States": [-1, 0, 1, 7],
                  "Permissions": 3,
                  "Unknown": "18446744073709551614",
                  "Values": {
                    "Scalar": "8", "Slots": ["1", null], "List": ["2"], "Rows": [[9]],
                    "Points": { "4": "5" }, "Strict": [6], "Nested": { "Score": 7 }
                  },
                  "Body": null,
                  "Tags": []
                }
                """;
            var value = JsonSerializer.Deserialize(json, type, options);
            var roundTrip = JsonSerializer.SerializeToElement(value, type, options);
            Assert.True(JsonElement.DeepEquals(JsonElement.Parse(json), roundTrip));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<decimal>(
                "\"0.00000000000000000000000000001\"", options));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<decimal>("1.01", options));
        }
        finally { context.Unload(); }
    }

    private static void VerifyAssetPublication(Type assets)
    {
        var directory = Directory.CreateTempSubdirectory("Lakona-Direct-Web-");
        try
        {
            var write = assets.GetMethod("WriteTo", [typeof(string)])!.CreateDelegate<Action<string>>();
            var path = directory.FullName;
            write(path);
            var js = Path.Combine(path, "lakona.js");
            var types = Path.Combine(path, "lakona.d.ts");
            var oldJs = Game.Web.WebSdkFile.Generated("lakona.js", "old");
            var oldTypes = Game.Web.WebSdkFile.Generated("lakona.d.ts", "old");
            var expected = File.ReadAllText(types);
            var modified = File.GetLastWriteTimeUtc(types);
            write(path);
            Assert.Equal(modified, File.GetLastWriteTimeUtc(types));
            File.WriteAllText(types, oldTypes);
            File.WriteAllText(js, "handwritten");
            Assert.Throws<IOException>(() => write(path));
            Assert.Equal(oldTypes, File.ReadAllText(types));
            File.WriteAllText(js, oldJs);
            if (OperatingSystem.IsWindows())
            {
                using var hold = File.Open(js, FileMode.Open, FileAccess.Read, FileShare.Read);
                Assert.ThrowsAny<IOException>(() => write(path));
                Assert.Equal(oldTypes, File.ReadAllText(types));
                Assert.Equal(oldJs, File.ReadAllText(js));
            }
            write(path);
            Assert.Equal(expected, File.ReadAllText(types));
            Assert.NotEqual(oldJs, File.ReadAllText(js));
            Assert.Equal(2, directory.GetFileSystemInfos().Length);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void DuplicateDtoAndCallbackNamesAreScopedAndJsonAttributesAreRespected()
    {
        var contract = Contract.Replace("namespace Contracts;", "namespace Contracts {") + """

            }
            namespace Other
            {
                using System.Text.Json.Serialization;
                [RpcService(41, NotificationContract = typeof(IUpdates))]
                public interface IMailService
                {
                    [RpcMethod(1)] ValueTask<Message> FetchAsync(Message request);
                }
                [RpcNotificationContract]
                public interface IUpdates { [RpcNotification(2)] void Received(Message value); }
                public class Message
                {
                    [JsonIgnore] public object? Hidden;
                    [JsonPropertyName("body-text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                    public string? Content { get; set; }
                    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public bool Flag;
                    [JsonExtensionData] public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? Extra;
                }
            }
            """;
        var result = Generate(contract);
        Assert.Empty(result.Diagnostics);
        var assets = Assets(result);
        Assert.Contains("interface Contracts_Message", assets);
        Assert.Contains("interface Other_Message", assets);
        Assert.Contains("\"body-text\"?: string | null", assets);
        Assert.Contains("\"Flag\": boolean", assets);
        Assert.Contains("[key: string]: unknown", assets);
        Assert.DoesNotContain("\"Hidden\"", assets);
        Assert.Contains("scope: \"Channel\", name: \"Received\", flat: false", assets);
        Assert.Contains("scope: \"Mail\", name: \"Received\", flat: false", assets);
    }

    [Fact]
    public void PolymorphicContractsProduceTaggedUnionsAndCustomConvertersExposeTheirWireTypeSlot()
    {
        var contract = Contract.Replace("public long Id;", """
            public Pet? Animal { get; set; }
            [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
            public System.DayOfWeek Day { get; set; }
            """) + """

            [System.Text.Json.Serialization.JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [System.Text.Json.Serialization.JsonDerivedType(typeof(Fox), "fox")]
            [System.Text.Json.Serialization.JsonDerivedType(typeof(Bird), 2)]
            public abstract class Pet { public string Name { get; set; } = ""; }
            public class Fox : Pet { public int Tails { get; set; } }
            public class Bird : Pet { public int Wings { get; set; } }
            """;
        var assets = Assets(Generate(contract));
        Assert.Contains("export type Pet = (Fox & { \"kind\": \"fox\" }) | (Bird & { \"kind\": 2 })", assets);
        Assert.Contains("\"Animal\": Pet | null", assets);
        Assert.Contains("\"Day\": WireValue<\"Contracts.Message.Day\">", assets);
        var duplicate = Generate(contract.Replace("typeof(Bird), 2", "typeof(Bird), \"fox\""));
        Assert.Contains("Duplicate discriminator", Assert.Single(duplicate.Diagnostics).GetMessage());
    }

    [Theory]
    [InlineData("Shared")]
    [InlineData("Hotfix")]
    [InlineData("")]
    public void OtherCompilationRolesDoNotGenerateWebAssets(string role)
    {
        var result = Generate(Contract, role);
        Assert.Empty(result.GeneratedSources);
        Assert.Empty(result.Diagnostics);
    }

    private static string Assets(GeneratorRunResult result) =>
        string.Join("\n", Assert.Single(result.GeneratedSources, s => s.HintName == "LakonaWebAssets.g.cs").SyntaxTree.GetRoot().DescendantTokens()
            .Where(token => token.IsKind(SyntaxKind.StringLiteralToken)).Select(token => token.ValueText));

    private static MetadataReference[] References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    private static GeneratorRunResult Generate(string contract, string role = "ServerApp")
    {
        var references = References();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: NullableContextOptions.Enable);
        var shared = CSharpCompilation.Create("Shared", [CSharpSyntaxTree.ParseText(contract)], references, options);
        Assert.Empty(shared.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var app = CSharpCompilation.Create("App", [CSharpSyntaxTree.ParseText("""
            using Lakona.Rpc.Core;
            [RpcService(88)]
            public interface ILocalService
            {
                [RpcMethod(1)] System.Threading.Tasks.ValueTask PrivateAsync(Contracts.Message message);
            }
            """)], [..references, shared.ToMetadataReference()], options);
        var driver = CSharpGeneratorDriver.Create([new WebClientGenerator()], optionsProvider: new OptionsProvider(role));
        return Assert.Single(driver.RunGenerators(app).GetRunResult().Results);
    }

    private sealed class OptionsProvider(string role) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(role);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    private sealed class Options(string role) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            value = role;
            return key == "build_property.LakonaProjectRole";
        }
    }
}
