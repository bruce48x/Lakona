using System.Reflection;
using System.Reflection.Emit;
using Lakona.Game.Server.Actors;
using LakonaHttpCall = Lakona.Game.Server.Http.LakonaHttpCall;
using LakonaHttpEndpoint = Lakona.Game.Server.Http.LakonaHttpEndpointAttribute;
using LakonaHttpRequest = Lakona.Game.Server.Http.LakonaHttpRequest;
using LakonaHttpResponse = Lakona.Game.Server.Http.LakonaHttpResponse;
using LakonaHttpService = Lakona.Game.Server.Http.LakonaHttpServiceAttribute;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Scanning;
using Lakona.Rpc.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Hotfix.Tests;

public sealed class HotfixBehaviorScannerTests
{
    [Fact]
    public void Scanner_rejects_caller_cancellation_parameter()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using Lakona.Game.Server.Actors;
            namespace StableGame;
            public sealed class UserActor : Actor<string> { }
            public sealed record PingRequest(string Text);
            """,
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;
            namespace HotfixGame;
            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                public ValueTask PingAsync(UserActor self, PingRequest request, CancellationToken cancellationToken) => default;
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);
        Assert.False(scan.Succeeded);
        Assert.Empty(scan.ActorMethods);
        Assert.Contains(scan.Diagnostics, diagnostic => diagnostic.Contains("no CancellationToken", StringComparison.Ordinal));
    }

    [Fact]
    public void Actor_api_metadata_uses_canonical_key_names()
    {
        Assert.Equal("lakona-game.actor-api.version", HotfixActorApiMetadata.VersionKey);
        Assert.Equal("lakona-game.actor-api.actor-type", HotfixActorApiMetadata.ActorTypeKey);
        Assert.Equal("lakona-game.actor-api.method", HotfixActorApiMetadata.MethodKey);
        Assert.Equal("lakona-game.actor-api.request-type", HotfixActorApiMetadata.RequestTypeKey);
        Assert.Equal("lakona-game.actor-api.result-type", HotfixActorApiMetadata.ResultTypeKey);
        Assert.Equal("lakona-game.actor-api.method-key", HotfixActorApiMetadata.MethodKeyKey);
        Assert.Equal("void", HotfixActorApiMetadata.VoidResultType);
    }

    [Fact]
    public void Scanner_reads_hotfix_startup_actor_registrations()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(StartupScanFixture.HotfixStartup).Assembly,
            [typeof(StartupScanFixture.HotfixStartup)]);

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        var startup = Assert.Single(result.ActorStartups);
        Assert.Equal(typeof(StartupScanFixture.RoomActor), startup.ActorType);
        Assert.Equal(typeof(StartupScanFixture.TenantKey), startup.KeyType);
        var placement = Assert.Single(result.ActorPlacements);
        Assert.Equal(typeof(StartupScanFixture.RoomActor), placement.ActorType);
        Assert.Equal(typeof(ActorId), placement.KeyType);
    }

    [Fact]
    public void Scanner_reads_hotfix_startup_service_registrations()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(StartupScanFixture.HotfixStartup).Assembly,
            [typeof(StartupScanFixture.HotfixStartup)]);

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        var service = Assert.Single(result.StartupServices);
        Assert.Equal(typeof(StartupScanFixture.IMarkerService), service.ServiceType);
        Assert.Equal(typeof(StartupScanFixture.MarkerService), service.ImplementationType);
    }

    [Fact]
    public void Scanner_reads_attributed_hotfix_startup_with_arbitrary_names()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(AttributedStartupFixture.GameStartup).Assembly,
            [typeof(AttributedStartupFixture.GameStartup)]);

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        var startup = Assert.Single(result.ActorStartups);
        Assert.Equal(typeof(AttributedStartupFixture.RoomActor), startup.ActorType);
        Assert.Equal(typeof(string), startup.KeyType);
        var service = Assert.Single(result.StartupServices);
        Assert.Equal(typeof(AttributedStartupFixture.IMarkerService), service.ServiceType);
        Assert.Equal(typeof(AttributedStartupFixture.MarkerService), service.ImplementationType);
    }

    [Fact]
    public void Scanner_rejects_multiple_startup_roots_without_executing_them()
    {
        DuplicateStartupActorFixture.Reset();
        var first = HotfixBehaviorScanner.Scan(
            typeof(DuplicateStartupActorFixture.FirstStartup).Assembly,
            [
                typeof(DuplicateStartupActorFixture.FirstStartup),
                typeof(DuplicateStartupActorFixture.SecondStartup),
            ]);
        var second = HotfixBehaviorScanner.Scan(
            typeof(DuplicateStartupActorFixture.FirstStartup).Assembly,
            [
                typeof(DuplicateStartupActorFixture.SecondStartup),
                typeof(DuplicateStartupActorFixture.FirstStartup),
            ]);

        Assert.False(first.Succeeded);
        Assert.Empty(first.ActorStartups);
        Assert.Empty(first.StartupServices);
        Assert.Equal(0, DuplicateStartupActorFixture.FirstInvocations);
        Assert.Equal(0, DuplicateStartupActorFixture.SecondInvocations);
        Assert.Equal(first.Diagnostics, second.Diagnostics);

        var diagnostic = Assert.Single(first.Diagnostics);
        Assert.Contains("at most one", diagnostic, StringComparison.OrdinalIgnoreCase);
        var firstTypeName = typeof(DuplicateStartupActorFixture.FirstStartup).FullName!;
        var secondTypeName = typeof(DuplicateStartupActorFixture.SecondStartup).FullName!;
        Assert.Contains(firstTypeName, diagnostic, StringComparison.Ordinal);
        Assert.Contains(secondTypeName, diagnostic, StringComparison.Ordinal);
        Assert.True(
            diagnostic.IndexOf(firstTypeName, StringComparison.Ordinal)
            < diagnostic.IndexOf(secondTypeName, StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_ignores_unattributed_legacy_hotfix_startup_convention()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(LegacyStartupConventionFixture.HotfixStartup).Assembly,
            [typeof(LegacyStartupConventionFixture.HotfixStartup)]);

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Empty(result.ActorStartups);
        Assert.Empty(result.StartupServices);
    }

    [Fact]
    public void Scanner_rejects_startup_method_attributes_without_hotfix_startup_type()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(MissingStartupTypeAttributeFixture.GameStartup).Assembly,
            [typeof(MissingStartupTypeAttributeFixture.GameStartup)]);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Contains("HotfixStartup", StringComparison.Ordinal) &&
            diagnostic.Contains("HotfixConfigureActors", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_finds_actor_start_and_stop_methods()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(LifecycleFixture.RoomBehavior).Assembly,
            [typeof(LifecycleFixture.RoomBehavior)]);

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        var lifecycle = Assert.Single(result.ActorLifecycles);
        Assert.Equal(typeof(LifecycleFixture.RoomActor), lifecycle.ActorType);
        Assert.Equal(nameof(LifecycleFixture.RoomBehavior.StartAsync), lifecycle.StartMethodName);
        Assert.Equal(nameof(LifecycleFixture.RoomBehavior.StopAsync), lifecycle.StopMethodName);
    }

    [Fact]
    public void Scanner_rejects_non_static_hotfix_startup()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(NonStaticStartupFixture.HotfixStartup).Assembly,
            [typeof(NonStaticStartupFixture.HotfixStartup)]);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Contains("HotfixStartup", StringComparison.Ordinal) &&
            diagnostic.Contains("public static class", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_non_public_hotfix_startup()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(NonPublicStartupFixture.HotfixStartup).Assembly,
            [typeof(NonPublicStartupFixture.HotfixStartup)]);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Contains("HotfixStartup", StringComparison.Ordinal) &&
            diagnostic.Contains("public static class", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_invalid_hotfix_startup_configure_actors_signature()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(InvalidStartupSignatureFixture.HotfixStartup).Assembly,
            [typeof(InvalidStartupSignatureFixture.HotfixStartup)]);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Contains("HotfixConfigureActors", StringComparison.Ordinal) &&
            diagnostic.Contains(nameof(ActorHostBuilder), StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_invalid_hotfix_startup_configure_services_signature()
    {
        var result = HotfixBehaviorScanner.Scan(
            typeof(InvalidStartupServicesSignatureFixture.HotfixStartup).Assembly,
            [typeof(InvalidStartupServicesSignatureFixture.HotfixStartup)]);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Contains("HotfixConfigureServices", StringComparison.Ordinal) &&
            diagnostic.Contains(nameof(IServiceCollection), StringComparison.Ordinal));
    }

    [Fact]
    public void Metadata_references_follow_a_rebuilt_fixture_at_the_same_path()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Fixture.dll");
            foreach (var assembly in new[] { typeof(RpcServiceAttribute).Assembly, typeof(HotfixBehaviorOfAttribute).Assembly })
            {
                File.Copy(assembly.Location, path, overwrite: true);
                var reference = Assert.Single(HotfixTestMetadataReferences.CreateDefaultReferences([path], []));
                var compilation = CSharpCompilation.Create("Probe", references: [reference]);
                Assert.Equal(assembly.GetName().Name, compilation.GetAssemblyOrModuleSymbol(reference)?.Name);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Metadata_references_ignore_assembly_locations_that_no_longer_exist()
    {
        var missingAssemblyPath = Path.Combine(
            Path.GetTempPath(),
            "LakonaHotfixDeletedReferenceTests",
            Guid.NewGuid().ToString("N"),
            "DeletedReference.dll");

        var references = HotfixTestMetadataReferences.CreateDefaultReferences(
            [missingAssemblyPath],
            [typeof(object)]);

        Assert.DoesNotContain(references, reference =>
            string.Equals(reference.Display, missingAssemblyPath, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(references, reference =>
            string.Equals(reference.Display, typeof(object).Assembly.Location, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scanner_builds_behavior_actor_api_descriptors()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using Lakona.Game.Server.Actors;

            namespace StableGame;

            public sealed class UserActor : Actor<string>
            {
            }

            public sealed record PingRequest(string Text);

            public sealed record PingReply(string Text);
            """,
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                public ValueTask<PingReply> PingAsync(
                    UserActor self,
                    PingRequest request)
                {
                    return new ValueTask<PingReply>(new PingReply(request.Text));
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        var stableAssemblyName = fixture.StableAssembly.GetName().Name;
        var method = Assert.Single(scan.ActorMethods);
        Assert.Equal("StableGame.UserActor", method.ActorType.FullName);
        Assert.Equal("PingAsync", method.MethodName);
        Assert.Equal("StableGame.PingRequest", method.RequestType.FullName);
        var resultType = method.ResultType;
        Assert.NotNull(resultType);
        Assert.Equal("StableGame.PingReply", resultType.FullName);
        Assert.Contains($"actor:StableGame.UserActor, {stableAssemblyName}", method.MethodKey, StringComparison.Ordinal);
        Assert.Contains("|method:PingAsync|", method.MethodKey, StringComparison.Ordinal);
        Assert.Contains($"|request:StableGame.PingRequest, {stableAssemblyName}", method.MethodKey, StringComparison.Ordinal);
        Assert.Contains($"|result:StableGame.PingReply, {stableAssemblyName}", method.MethodKey, StringComparison.Ordinal);
    }

    [Fact]
    public void Scanner_uses_explicit_actor_method_wire_name_for_remote_method_identity()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using Lakona.Game.Server.Actors;

            namespace StableGame;

            public sealed class UserActor : Actor<string> { }
            public sealed record PingRequest(string Text);
            public sealed record PingReply(string Text);
            """,
            """
            using System.Threading.Tasks;
            using Lakona.Game.Server.Actors;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                [ActorMethod("ping")]
                public ValueTask<PingReply> RenamedPingAsync(
                    UserActor self,
                    PingRequest request)
                {
                    return new ValueTask<PingReply>(new PingReply(request.Text));
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        var method = Assert.Single(scan.ActorMethods);
        Assert.Equal("ping", method.MethodName);
        Assert.Contains("|method:ping|", method.MethodKey, StringComparison.Ordinal);
        Assert.DoesNotContain("|method:RenamedPingAsync|", method.MethodKey, StringComparison.Ordinal);
    }

    [Fact]
    public void Scanner_excludes_actor_ignored_public_helpers_before_shape_validation()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using Lakona.Game.Server.Actors;

            namespace StableGame;

            public sealed class UserActor : Actor<string> { }
            public sealed record PingRequest(string Text);
            """,
            """
            using System.Threading.Tasks;
            using Lakona.Game.Server.Actors;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                public ValueTask PingAsync(UserActor self, PingRequest request)
                {
                    return default;
                }

                [ActorIgnore]
                public string NormalizeForComposition(string value)
                {
                    return value.Trim();
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        var method = Assert.Single(scan.ActorMethods);
        Assert.Equal("PingAsync", method.MethodName);
        Assert.DoesNotContain(
            scan.Methods,
            binding => binding.Key.MethodName == "NormalizeForComposition");
    }

    [Fact]
    public void Scanner_rejects_an_empty_actor_method_wire_name()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using Lakona.Game.Server.Actors;

            namespace StableGame;

            public sealed class UserActor : Actor<string> { }
            public sealed record PingRequest(string Text);
            """,
            """
            using System.Threading.Tasks;
            using Lakona.Game.Server.Actors;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                [ActorMethod("")]
                public ValueTask PingAsync(UserActor self, PingRequest request)
                {
                    return default;
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.False(scan.Succeeded);
        Assert.Empty(scan.ActorMethods);
        Assert.Contains(
            scan.Diagnostics,
            diagnostic => diagnostic.Contains("non-empty", StringComparison.OrdinalIgnoreCase)
                && diagnostic.Contains("PingAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_actor_method_and_actor_ignore_on_the_same_method()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using Lakona.Game.Server.Actors;

            namespace StableGame;

            public sealed class UserActor : Actor<string> { }
            public sealed record PingRequest(string Text);
            """,
            """
            using System.Threading.Tasks;
            using Lakona.Game.Server.Actors;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                [ActorMethod("ping")]
                [ActorIgnore]
                public ValueTask PingAsync(UserActor self, PingRequest request)
                {
                    return default;
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.False(scan.Succeeded);
        Assert.Empty(scan.ActorMethods);
        Assert.Contains(
            scan.Diagnostics,
            diagnostic => diagnostic.Contains("both", StringComparison.OrdinalIgnoreCase)
                && diagnostic.Contains("ActorMethod", StringComparison.Ordinal)
                && diagnostic.Contains("ActorIgnore", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_hotfix_local_actor_request_dto()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using Lakona.Game.Server.Actors;

            namespace StableGame;

            public sealed class UserActor : Actor<string>
            {
            }

            public sealed record PingReply(string Text);
            """,
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            public sealed record PingRequest(string Text);

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                public ValueTask<PingReply> PingAsync(
                    UserActor self,
                    PingRequest request)
                {
                    return new ValueTask<PingReply>(new PingReply(request.Text));
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.False(scan.Succeeded);
        Assert.Empty(scan.ActorMethods);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains("request", StringComparison.OrdinalIgnoreCase) &&
            diagnostic.Contains("hotfix", StringComparison.OrdinalIgnoreCase) &&
            diagnostic.Contains("PingRequest", StringComparison.Ordinal) &&
            diagnostic.Contains("behavior", StringComparison.OrdinalIgnoreCase));
    }

    public static class StartupScanFixture
    {
        public sealed class RoomActor : IActor
        {
        }

        public sealed record TenantKey(string Value);

        [HotfixStartup]
        public static class HotfixStartup
        {
            [HotfixConfigureActors]
            public static void ConfigureActors(ActorHostBuilder actors)
            {
                actors.RegisterStartup<RoomActor, TenantKey>(
                    static context => context.Candidates[0]);
                actors.RegisterPlacement<RoomActor, ActorId>(
                    static context => context.Candidates[0]);
            }

            [HotfixConfigureServices]
            public static void ConfigureServices(IServiceCollection services)
            {
                services.AddSingleton<IMarkerService, MarkerService>();
            }
        }

        public interface IMarkerService
        {
        }

        public sealed class MarkerService : IMarkerService
        {
        }
    }

    public static class AttributedStartupFixture
    {
        public sealed class RoomActor : IActor
        {
        }

        [HotfixStartup]
        public static class GameStartup
        {
            [HotfixConfigureActors]
            public static void Actors(ActorHostBuilder actors)
            {
                actors.RegisterStartup<RoomActor, string>(
                    static context => context.Candidates[0]);
            }

            [HotfixConfigureServices]
            public static void Services(IServiceCollection services)
            {
                services.AddSingleton<IMarkerService, MarkerService>();
            }
        }

        public interface IMarkerService
        {
        }

        public sealed class MarkerService : IMarkerService
        {
        }
    }

    public static class DuplicateStartupActorFixture
    {
        public static int FirstInvocations { get; private set; }

        public static int SecondInvocations { get; private set; }

        public static void Reset()
        {
            FirstInvocations = 0;
            SecondInvocations = 0;
        }

        public sealed class RoomActor : IActor
        {
        }

        [HotfixStartup]
        public static class FirstStartup
        {
            [HotfixConfigureActors]
            public static void ConfigureActors(ActorHostBuilder actors)
            {
                FirstInvocations++;
                actors.RegisterStartup<RoomActor, string>(
                    static context => context.Candidates[0]);
            }
        }

        [HotfixStartup]
        public static class SecondStartup
        {
            [HotfixConfigureActors]
            public static void ConfigureActors(ActorHostBuilder actors)
            {
                SecondInvocations++;
                actors.RegisterStartup<RoomActor, int>(
                    static context => context.Candidates[0]);
            }
        }
    }

    public static class LegacyStartupConventionFixture
    {
        public static class HotfixStartup
        {
            public static void ConfigureActors(ActorHostBuilder actors)
            {
                actors.RegisterStartup<DuplicateStartupActorFixture.RoomActor, string>();
            }

            public static void ConfigureServices(IServiceCollection services)
            {
                services.AddSingleton<IMarkerService, MarkerService>();
            }
        }

        public interface IMarkerService
        {
        }

        public sealed class MarkerService : IMarkerService
        {
        }
    }

    public static class MissingStartupTypeAttributeFixture
    {
        public static class GameStartup
        {
            [HotfixConfigureActors]
            public static void Actors(ActorHostBuilder actors)
            {
                actors.RegisterStartup<DuplicateStartupActorFixture.RoomActor, string>();
            }
        }
    }

    public static class NonStaticStartupFixture
    {
        [HotfixStartup]
        public sealed class HotfixStartup
        {
            [HotfixConfigureActors]
            public static void ConfigureActors(ActorHostBuilder actors)
            {
                actors.RegisterStartup<DuplicateStartupActorFixture.RoomActor, string>();
            }
        }
    }

    private static class NonPublicStartupFixture
    {
        [HotfixStartup]
        public static class HotfixStartup
        {
            [HotfixConfigureActors]
            public static void ConfigureActors(ActorHostBuilder actors)
            {
                actors.RegisterStartup<DuplicateStartupActorFixture.RoomActor, string>();
            }
        }
    }

    public static class InvalidStartupSignatureFixture
    {
        [HotfixStartup]
        public static class HotfixStartup
        {
            [HotfixConfigureActors]
            public static void ConfigureActors()
            {
            }
        }
    }

    public static class InvalidStartupServicesSignatureFixture
    {
        [HotfixStartup]
        public static class HotfixStartup
        {
            [HotfixConfigureServices]
            public static void ConfigureServices()
            {
            }
        }
    }

    public static class LifecycleFixture
    {
        public sealed class RoomActor : IActor
        {
        }

        [HotfixBehaviorOf(typeof(RoomActor))]
        public sealed partial class RoomBehavior
        {
            [ActorStart]
            public ValueTask StartAsync(RoomActor self, ActorStartCall call)
            {
                _ = self;
                _ = call;
                return default;
            }

            [ActorStop]
            public ValueTask StopAsync(RoomActor self, ActorStopCall call)
            {
                _ = self;
                _ = call;
                return default;
            }
        }
    }

    [Fact]
    public void Scanner_rejects_hotfix_local_actor_result_dto()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using Lakona.Game.Server.Actors;

            namespace StableGame;

            public sealed class UserActor : Actor<string>
            {
            }

            public sealed record PingRequest(string Text);
            """,
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            public sealed record PingReply(string Text);

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                public ValueTask<PingReply> PingAsync(
                    UserActor self,
                    PingRequest request)
                {
                    return new ValueTask<PingReply>(new PingReply(request.Text));
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.False(scan.Succeeded);
        Assert.Empty(scan.ActorMethods);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains("result", StringComparison.OrdinalIgnoreCase) &&
            diagnostic.Contains("hotfix", StringComparison.OrdinalIgnoreCase) &&
            diagnostic.Contains("PingReply", StringComparison.Ordinal) &&
            diagnostic.Contains("behavior", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scanner_rejects_hotfix_local_actor_dto_nested_in_closed_generic()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using System.Collections.Generic;
            using Lakona.Game.Server.Actors;

            namespace StableGame;

            public sealed class UserActor : Actor<string>
            {
            }

            public sealed record PingReply(string Text);
            """,
            """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            public sealed record PingRequest(string Text);

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                public ValueTask<PingReply> PingAsync(
                    UserActor self,
                    List<PingRequest> request)
                {
                    return new ValueTask<PingReply>(new PingReply(request[0].Text));
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.False(scan.Succeeded);
        Assert.Empty(scan.ActorMethods);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains("request", StringComparison.OrdinalIgnoreCase) &&
            diagnostic.Contains("hotfix", StringComparison.OrdinalIgnoreCase) &&
            diagnostic.Contains("System.Collections.Generic.List", StringComparison.Ordinal) &&
            diagnostic.Contains("behavior", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scanner_does_not_treat_spoofed_lakona_actor_type_as_actor_api()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            namespace Lakona.Game.Server.Actors
            {
                public interface IActor
                {
                }

                public abstract class Actor : IActor
                {
                }

                public abstract class Actor<TKey> : Actor
                {
                }
            }

            namespace StableGame
            {
                public sealed class UserActor : Lakona.Game.Server.Actors.Actor<string>
                {
                }
            }
            """,
            """
            using System.Threading.Tasks;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            public sealed record HotfixLocalRequest(string Text);

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                public ValueTask PingAsync(UserActor self, HotfixLocalRequest request)
                {
                    return default;
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        Assert.Empty(scan.ActorMethods);
        Assert.Single(scan.Methods);
    }

    [Fact]
    public void Scanner_actor_api_descriptors_do_not_expose_generation_local_dispatch_references()
    {
        var fixture = TwoAssemblyHotfixFixture.Create(
            """
            using Lakona.Game.Server.Actors;

            namespace StableGame;

            public sealed class UserActor : Actor<string>
            {
            }

            public sealed record PingRequest(string Text);

            public sealed record PingReply(string Text);
            """,
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using StableGame;

            namespace HotfixGame;

            [HotfixBehaviorOf(typeof(UserActor))]
            public sealed partial class UserBehavior
            {
                public ValueTask<PingReply> PingAsync(
                    UserActor self,
                    PingRequest request)
                {
                    return new ValueTask<PingReply>(new PingReply(request.Text));
                }
            }
            """);

        var scan = HotfixBehaviorScanner.Scan(fixture.HotfixAssembly);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        var descriptor = Assert.Single(scan.ActorMethods);
        var exposedGenerationLocalReferences = descriptor.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(static property =>
                property.PropertyType == typeof(MethodInfo) ||
                typeof(Delegate).IsAssignableFrom(property.PropertyType) ||
                property.Name.Contains("Provider", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Contains("Selector", StringComparison.OrdinalIgnoreCase))
            .Select(static property => property.Name);
        Assert.Empty(exposedGenerationLocalReferences);
    }

    [Fact]
    public void Scan_discovers_hotfix_behavior_methods()
    {
        var assembly = CreateAssembly(nameof(Scan_discovers_hotfix_behavior_methods), module =>
        {
            CreateHotfixBehaviorType(module, "ChatRoomBehavior", typeof(ChatRoomActor), methodName: "JoinAsync");
        });

        var result = HotfixBehaviorScanner.Scan(assembly);

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        var method = Assert.Single(result.Methods);
        Assert.Equal(typeof(ChatRoomActor).FullName, method.Key.StateTypeName);
        Assert.Equal("JoinAsync", method.Key.MethodName);
        Assert.Equal(typeof(int).FullName, method.Key.ReturnTypeName);
        Assert.Equal([typeof(int).FullName!], method.Key.ParameterTypeNames);
    }

    [Fact]
    public void Scan_reports_behavior_name_for_non_static_behavior_type()
    {
        var assembly = CreateAssembly(nameof(Scan_reports_behavior_name_for_non_static_behavior_type), module =>
        {
            DefineBehaviorType(
                    module,
                    "InvalidChatRoomBehavior",
                    typeof(ChatRoomActor),
                    TypeAttributes.Public | TypeAttributes.Class)
                .CreateType();
        });

        var result = HotfixBehaviorScanner.Scan(assembly);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Contains("Hotfix behavior", StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_rejects_duplicate_method_keys()
    {
        var assembly = CreateAssembly(nameof(Scan_rejects_duplicate_method_keys), module =>
        {
            CreateHotfixBehaviorType(module, "DuplicateStateBehaviorA", typeof(DuplicateState), methodName: "Add");
            CreateHotfixBehaviorType(module, "DuplicateStateBehaviorB", typeof(DuplicateState), methodName: "Add");
        });

        var result = HotfixBehaviorScanner.Scan(assembly);

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Contains("Duplicate hotfix method key", StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_rejects_generic_extension_methods()
    {
        var assembly = CreateAssembly(nameof(Scan_rejects_generic_extension_methods), module =>
        {
            CreateGenericHotfixBehaviorType(module, typeof(GenericState));
        });

        var result = HotfixBehaviorScanner.Scan(assembly);

        Assert.Empty(result.Methods);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Contains("must not be generic", StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_rejects_out_parameter_extension_methods()
    {
        var assembly = CreateAssembly(nameof(Scan_rejects_out_parameter_extension_methods), module =>
        {
            CreateOutParameterHotfixBehaviorType(module, typeof(OutParameterState));
        });

        var result = HotfixBehaviorScanner.Scan(assembly);

        Assert.Empty(result.Methods);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Contains("must not use by-ref, out, or pointer parameter types", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_behavior_extension_methods_that_do_not_target_actor_state()
    {
        var result = HotfixBehaviorScanner.Scan(typeof(GeneratedWrapperIgnoredBehavior).Assembly, [typeof(GeneratedWrapperIgnoredBehavior)]);

        Assert.Contains(
            result.Diagnostics,
            diagnostic => diagnostic.Contains(
                "GeneratedWrapperIgnoredBehavior.PingAsync",
                StringComparison.Ordinal));
        Assert.Contains(result.Methods, binding => binding.Method.Name == nameof(GeneratedWrapperIgnoredBehavior.ActorPingAsync));
    }

    [Fact]
    public void Dispatch_table_rejects_null_methods()
    {
        var exception = Assert.Throws<ArgumentNullException>(() => new HotfixDispatchTable(1, null!));

        Assert.Equal("methods", exception.ParamName);
    }

    [Fact]
    public void Dispatch_table_rejects_null_bindings()
    {
        var exception = Assert.Throws<ArgumentException>(() => new HotfixDispatchTable(1, [null!]));

        Assert.Equal("methods", exception.ParamName);
    }

    [Fact]
    public void Scanner_requires_one_hotfix_service_for_declared_rpc_contract()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(MissingHotfixContract).Assembly,
            [typeof(UnrelatedHotfixService)],
            requiredServiceContracts: [typeof(MissingHotfixContract)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains("MissingHotfixContract", StringComparison.Ordinal) &&
            diagnostic.Contains("exactly one", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_discovers_hotfix_lifecycle_methods()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(TestLifecycleContract).Assembly,
            [typeof(TestLifecycleImplementation)],
            requiredServiceContracts: [typeof(TestLifecycleContract)]);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        Assert.Empty(scan.Services);
        var binding = Assert.Single(scan.Lifecycles);
        Assert.Equal(typeof(TestLifecycleContract), binding.ContractType);
    }

    [Fact]
    public void Scanner_rejects_lifecycle_methods_that_use_service_call_wrapper()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(TestLifecycleContract).Assembly,
            [typeof(TestLifecycleWithServiceCallImplementation)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains(nameof(TestLifecycleWithServiceCallImplementation), StringComparison.Ordinal) &&
            diagnostic.Contains("HotfixLifecycleCall<TRequest>", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_service_methods_that_use_lifecycle_call_wrapper()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(TestServiceContract).Assembly,
            [typeof(TestServiceWithLifecycleCallImplementation)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains(nameof(TestServiceWithLifecycleCallImplementation), StringComparison.Ordinal) &&
            diagnostic.Contains("IHotfixServiceCall<TRequest>", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_reports_required_lifecycle_contracts_with_lifecycle_diagnostic_wording()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(TestLifecycleContract).Assembly,
            [],
            requiredServiceContracts: [typeof(TestLifecycleContract)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains(nameof(TestLifecycleContract), StringComparison.Ordinal) &&
            diagnostic.Contains("[HotfixService] or [HotfixLifecycle]", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_duplicate_hotfix_services_for_declared_rpc_contract()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(DuplicateHotfixContract).Assembly,
            [typeof(DuplicateHotfixServiceA), typeof(DuplicateHotfixServiceB)],
            requiredServiceContracts: [typeof(DuplicateHotfixContract)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains("DuplicateHotfixContract", StringComparison.Ordinal) &&
            diagnostic.Contains("2", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_accepts_non_static_service_with_constructor_dependencies()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(ConstructorDependencyServiceContract).Assembly,
            [typeof(ConstructorDependencyService)]);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        var binding = Assert.Single(scan.Services);
        Assert.Equal(typeof(ConstructorDependencyService), binding.ServiceType);
    }

    [Fact]
    public void Scanner_accepts_generated_service_call_context()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(ConstructorDependencyServiceContract).Assembly,
            [typeof(GeneratedServiceCallService)]);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        var binding = Assert.Single(scan.Services);
        Assert.Equal(typeof(GeneratedServiceCall<ConstructorDependencyRequest>), Assert.Single(binding.ParameterTypes));
    }

    [Fact]
    public void Scanner_builds_application_http_manifest_from_hotfix_service()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(TestHttpServiceImplementation).Assembly,
            [typeof(TestHttpServiceImplementation)]);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        var binding = Assert.Single(scan.HttpEndpoints);
        Assert.Equal("test-http", binding.Endpoint.Service);
        Assert.Equal("POST", binding.Endpoint.Method);
        Assert.Equal("/test-http", binding.Endpoint.RoutePattern);
        Assert.Equal(typeof(LakonaHttpCall), binding.ArgumentType);
        Assert.Equal(typeof(LakonaHttpResponse), binding.ResultType);
        Assert.Empty(scan.Services);
    }

    [Fact]
    public async Task Dispatch_table_invokes_application_http_service_with_lakona_http_call()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(TestHttpServiceImplementation).Assembly,
            [typeof(TestHttpServiceImplementation)]);
        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        await using var table = new HotfixDispatchTable(
            1,
            scan.Methods,
            scan.Services,
            scan.ActorMethods,
            scan.ActorLifecycles,
            scan.TimerMethods,
            scan.HttpEndpoints);
        await using var services = new ServiceCollection().BuildServiceProvider();
        table.ValidateModuleActivation(services);
        var request = new LakonaHttpRequest(
            ReadOnlyMemory<byte>.Empty,
            new Dictionary<string, string[]>(),
            new Dictionary<string, string[]>(),
            new Dictionary<string, string>(),
            AuthenticatedName: null,
            RemoteEndpoint: null,
            TraceIdentifier: "http-dispatch");
        var call = new LakonaHttpCall(
            request,
            services,
            TestContext.Current.CancellationToken);

        var response = await new HotfixServiceInvoker(table)
            .InvokeHttpAsync<LakonaHttpCall, LakonaHttpResponse>(
                0,
                call,
                TestContext.Current.CancellationToken);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("http-dispatch", System.Text.Encoding.UTF8.GetString(response.Body.Span));
    }

    [Fact]
    public void Scanner_rejects_application_http_handler_with_mismatched_return_type()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(TestHttpServiceWithWrongReturnType).Assembly,
            [typeof(TestHttpServiceWithWrongReturnType)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(
            scan.Diagnostics,
            diagnostic => diagnostic.Contains(
                "exact ValueTask<LakonaHttpResponse>",
                StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_application_http_service_with_missing_handler()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(TestHttpServiceWithoutHandler).Assembly,
            [typeof(TestHttpServiceWithoutHandler)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(
            scan.Diagnostics,
            diagnostic => diagnostic.Contains(
                "must declare at least one valid endpoint",
                StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_non_static_service_with_raw_dto_parameter()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(ConstructorDependencyServiceContract).Assembly,
            [typeof(InstanceRawDtoService)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains(nameof(InstanceRawDtoService), StringComparison.Ordinal) &&
            diagnostic.Contains("HotfixServiceCall", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_static_service_entry_method()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(ConstructorDependencyServiceContract).Assembly,
            [typeof(StaticRawDtoService)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains(nameof(StaticRawDtoService), StringComparison.Ordinal) &&
            diagnostic.Contains("instance entry methods only", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_open_generic_hotfix_service_type()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(GenericHotfixService<>).Assembly,
            [typeof(GenericHotfixService<>)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains(nameof(GenericHotfixService<object>), StringComparison.Ordinal) ||
            diagnostic.Contains("open generic", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_rejects_service_with_multiple_unmarked_public_constructors()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(MultipleConstructorService).Assembly,
            [typeof(MultipleConstructorService)]);

        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, diagnostic =>
            diagnostic.Contains("multiple public constructors", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scanner_accepts_service_with_activator_utilities_constructor_marker()
    {
        var scan = HotfixBehaviorScanner.Scan(
            typeof(MarkedConstructorService).Assembly,
            [typeof(MarkedConstructorService)]);

        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
    }

    private static Assembly CreateAssembly(string name, Action<ModuleBuilder> build)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName($"{name}_{Guid.NewGuid():N}"),
            AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule($"{name}Module");

        build(module);

        return assembly;
    }

    private static Type CreateHotfixBehaviorType(ModuleBuilder module, string typeName, Type stateType, string methodName)
    {
        var behaviorType = DefineBehaviorType(module, typeName, stateType);
        var method = DefineExtensionMethod(behaviorType, methodName, typeof(int), [stateType, typeof(int)]);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ret);

        return behaviorType.CreateType();
    }

    private static Type CreateGenericHotfixBehaviorType(ModuleBuilder module, Type stateType)
    {
        var behaviorType = DefineBehaviorType(module, "GenericStateBehavior", stateType);
        var method = behaviorType.DefineMethod(
            "Generic",
            MethodAttributes.Public);
        var genericParameter = method.DefineGenericParameters("T")[0];
        method.SetReturnType(genericParameter);
        method.SetParameters(stateType, genericParameter);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ret);

        return behaviorType.CreateType();
    }

    private static Type CreateOutParameterHotfixBehaviorType(ModuleBuilder module, Type stateType)
    {
        var behaviorType = DefineBehaviorType(module, "OutParameterStateBehavior", stateType);
        var method = DefineExtensionMethod(behaviorType, "TryRead", typeof(bool), [stateType, typeof(int).MakeByRefType()]);
        method.DefineParameter(2, ParameterAttributes.Out, "value");

        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stind_I4);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        return behaviorType.CreateType();
    }

    private static TypeBuilder DefineBehaviorType(
        ModuleBuilder module,
        string typeName,
        Type stateType,
        TypeAttributes attributes = TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class)
    {
        var behaviorType = module.DefineType(
            typeName,
            attributes);

        var attributeConstructor = typeof(HotfixBehaviorOfAttribute).GetConstructor([typeof(Type)])!;
        behaviorType.SetCustomAttribute(new CustomAttributeBuilder(attributeConstructor, [stateType]));
        behaviorType.DefineDefaultConstructor(MethodAttributes.Public);

        return behaviorType;
    }

    private static MethodBuilder DefineExtensionMethod(TypeBuilder behaviorType, string name, Type returnType, Type[] parameterTypes)
    {
        var method = behaviorType.DefineMethod(
            name,
            MethodAttributes.Public,
            returnType,
            parameterTypes);

        return method;
    }

    private static void AddExtensionAttribute(MethodBuilder method)
    {
        var attributeConstructor = typeof(System.Runtime.CompilerServices.ExtensionAttribute).GetConstructor(Type.EmptyTypes)!;
        method.SetCustomAttribute(new CustomAttributeBuilder(attributeConstructor, []));
    }

    private sealed record TwoAssemblyHotfixFixture(Assembly StableAssembly, Assembly HotfixAssembly)
    {
        public static TwoAssemblyHotfixFixture Create(string stableSource, string hotfixSource)
        {
            var references = CreateDefaultReferences();
            var stableAssemblyName = "StableGame_" + Guid.NewGuid().ToString("N");
            var hotfixAssemblyName = "HotfixGame_" + Guid.NewGuid().ToString("N");
            var stableBytes = Compile(stableAssemblyName, stableSource, references);
            var stableAssembly = Assembly.Load(stableBytes);
            var hotfixReferences = references
                .Concat([MetadataReference.CreateFromImage(stableBytes)])
                .ToArray();
            var hotfixBytes = Compile(hotfixAssemblyName, hotfixSource, hotfixReferences);

            return new TwoAssemblyHotfixFixture(stableAssembly, Assembly.Load(hotfixBytes));
        }

        private static byte[] Compile(
            string assemblyName,
            string source,
            IReadOnlyList<MetadataReference> references)
        {
            var compilation = CSharpCompilation.Create(
                assemblyName,
                [CSharpSyntaxTree.ParseText(source)],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            using var stream = new MemoryStream();
            var emit = compilation.Emit(stream);
            if (!emit.Success)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, emit.Diagnostics));
            }

            return stream.ToArray();
        }

        private static MetadataReference[] CreateDefaultReferences()
        {
            return HotfixTestMetadataReferences.CreateDefaultReferences(
                typeof(Actor<>),
                typeof(HotfixBehaviorOfAttribute),
                typeof(ValueTask),
                typeof(CancellationToken));
        }
    }

    public sealed class ChatRoomActor
    {
    }

    public sealed class DuplicateState
    {
    }

    public sealed class GenericState
    {
    }

    public sealed class OutParameterState
    {
    }

    [RpcService(201)]
    public interface MissingHotfixContract
    {
        [RpcMethod(1)]
        ValueTask PingAsync(MissingHotfixRequest request);
    }

    public sealed class MissingHotfixRequest
    {
    }

    public interface TestLifecycleContract
    {
        ValueTask ExpiredAsync(HotfixLifecycleCall<TestLifecycleRequest> call);
    }

    public sealed class TestLifecycleRequest
    {
    }

    public interface TestServiceContract
    {
        [RpcMethod(302)]
        ValueTask PingAsync(TestServiceRequest request);
    }

    public sealed class TestServiceRequest
    {
    }

    [LakonaHttpService("test-http")]
    public sealed class TestHttpServiceImplementation
    {
        [LakonaHttpEndpoint("POST", "/test-http")]
        public ValueTask<LakonaHttpResponse> HandleAsync(LakonaHttpCall call)
        {
            return new ValueTask<LakonaHttpResponse>(
                LakonaHttpResponse.Text(call.Request.TraceIdentifier));
        }
    }

    [LakonaHttpService("test-http-wrong-return")]
    public sealed class TestHttpServiceWithWrongReturnType
    {
        [LakonaHttpEndpoint("POST", "/test-http-wrong-return")]
        public ValueTask<string> HandleAsync(LakonaHttpCall call)
        {
            return new ValueTask<string>(call.Request.TraceIdentifier);
        }
    }

    [LakonaHttpService("test-http-missing")]
    public sealed class TestHttpServiceWithoutHandler
    {
    }

    [HotfixLifecycle]
    public sealed class TestLifecycleImplementation : TestLifecycleContract
    {
        public ValueTask ExpiredAsync(HotfixLifecycleCall<TestLifecycleRequest> call)
        {
            return default;
        }
    }

    [HotfixLifecycle]
    public sealed class TestLifecycleWithServiceCallImplementation : InvalidLifecycleContract
    {
        public ValueTask ExpiredAsync(HotfixServiceCall<TestLifecycleRequest> call)
        {
            return default;
        }
    }

    public interface InvalidLifecycleContract
    {
        ValueTask ExpiredAsync(HotfixServiceCall<TestLifecycleRequest> call);
    }

    [HotfixService(typeof(TestServiceContract))]
    public sealed class TestServiceWithLifecycleCallImplementation
    {
        public ValueTask PingAsync(HotfixLifecycleCall<TestServiceRequest> call)
        {
            return default;
        }
    }

    public sealed class UnrelatedHotfixService
    {
    }

    [RpcService(202)]
    public interface DuplicateHotfixContract
    {
        [RpcMethod(1)]
        ValueTask PingAsync(DuplicateHotfixRequest request);
    }

    public sealed class DuplicateHotfixRequest
    {
    }

    [HotfixService(typeof(DuplicateHotfixContract))]
    public sealed class DuplicateHotfixServiceA
    {
        public ValueTask PingAsync(HotfixServiceCall<DuplicateHotfixRequest> call)
        {
            return default;
        }
    }

    [HotfixService(typeof(DuplicateHotfixContract))]
    public sealed class DuplicateHotfixServiceB
    {
        public ValueTask PingAsync(HotfixServiceCall<DuplicateHotfixRequest> call)
        {
            return default;
        }
    }

    [RpcService(303)]
    public interface ConstructorDependencyServiceContract
    {
        [RpcMethod(1)]
        ValueTask PingAsync(ConstructorDependencyRequest request);
    }

    public sealed class ConstructorDependencyRequest
    {
    }

    public sealed class ConstructorDependency
    {
    }

    public readonly struct GeneratedServiceCall<TRequest> : IHotfixServiceCall<TRequest>
    {
        public TRequest Request => default!;

        public IServiceProvider Services => null!;
    }

    [HotfixService(typeof(ConstructorDependencyServiceContract))]
    public sealed class GeneratedServiceCallService
    {
        public ValueTask PingAsync(GeneratedServiceCall<ConstructorDependencyRequest> call)
        {
            return default;
        }
    }

    [HotfixService(typeof(ConstructorDependencyServiceContract))]
    public sealed class ConstructorDependencyService
    {
        public ConstructorDependencyService(ConstructorDependency dependency)
        {
        }

        public ValueTask PingAsync(HotfixServiceCall<ConstructorDependencyRequest> call)
        {
            return default;
        }
    }

    [HotfixService(typeof(ConstructorDependencyServiceContract))]
    public sealed class InstanceRawDtoService
    {
        public ValueTask PingAsync(ConstructorDependencyRequest request)
        {
            return default;
        }
    }

    [HotfixService(typeof(ConstructorDependencyServiceContract))]
    public sealed class StaticRawDtoService
    {
        public static ValueTask PingAsync(ConstructorDependencyRequest request)
        {
            return default;
        }
    }

    [HotfixService(typeof(ConstructorDependencyServiceContract))]
    public sealed class GenericHotfixService<T>
    {
        public ValueTask PingAsync(HotfixServiceCall<ConstructorDependencyRequest> call)
        {
            return default;
        }
    }

    [HotfixService(typeof(ConstructorDependencyServiceContract))]
    public sealed class MultipleConstructorService
    {
        public MultipleConstructorService(ConstructorDependency dependency)
        {
        }

        public MultipleConstructorService(string value)
        {
        }

        public ValueTask PingAsync(HotfixServiceCall<ConstructorDependencyRequest> call)
        {
            return default;
        }
    }

    [HotfixService(typeof(ConstructorDependencyServiceContract))]
    public sealed class MarkedConstructorService
    {
        public MarkedConstructorService(string value)
        {
        }

        [ActivatorUtilitiesConstructor]
        public MarkedConstructorService(ConstructorDependency dependency)
        {
        }

        public ValueTask PingAsync(HotfixServiceCall<ConstructorDependencyRequest> call)
        {
            return default;
        }
    }
}

public sealed class GeneratedWrapperIgnoredState
{
}

public readonly struct GeneratedWrapperIgnoredRef
{
}

[HotfixBehaviorOf(typeof(GeneratedWrapperIgnoredState))]
public sealed partial class GeneratedWrapperIgnoredBehavior
{
    public int ActorPingAsync(GeneratedWrapperIgnoredState self)
    {
        return 1;
    }

    public int PingAsync(GeneratedWrapperIgnoredRef self)
    {
        return 2;
    }
}
