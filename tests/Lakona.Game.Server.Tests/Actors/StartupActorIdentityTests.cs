using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lakona.Game.Server.Actors;
using Xunit;

namespace Lakona.Game.Server.Tests.Actors;

public sealed class StartupActorIdentityTests
{
    [Fact]
    public void Supported_keys_preserve_existing_ids_and_use_only_the_business_value()
    {
        Check("value");
        Check(25);
        Check(new Key("zone", "first"));
        Assert.Equal(Identity(new Key("zone", "first")), Identity(new Key("zone", "second")));
        Assert.NotEqual(Identity(new Key("zone", "first")), Identity(new Key("other", "first")));

        static void Check<T>(T key)
        {
            var v1 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(key)));
            Assert.Equal($"@startup-affinity/test/policy/{v1}", Identity(key).Value);
        }
    }

    [Theory]
    [InlineData(typeof(WithExtraField))]
    [InlineData(typeof(HiddenValue))]
    [InlineData(typeof(ReplacedValue))]
    [InlineData(typeof(CompositeKey))]
    public void Ambiguous_old_representations_are_rejected_before_advertising_affinity(Type key)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            StartupActorIdentity.CreatePolicyHash(typeof(StartupActorIdentityTests), key));
        Assert.Contains("Value", error.Message);
        Assert.Contains("migration", error.Message);
    }

    [Fact]
    public void Direct_affinity_calls_cannot_split_or_merge_an_existing_key_silently()
    {
        Assert.Throws<InvalidOperationException>(() => Identity(new WithExtraField("a", "one")));
        Assert.Throws<InvalidOperationException>(() => Identity(new WithExtraField("a", "two")));
        Assert.Throws<InvalidOperationException>(() => Identity(new HiddenValue("a")));
        Assert.Throws<InvalidOperationException>(() => Identity(new HiddenValue("b")));
        Assert.Throws<ArgumentException>(() => Identity(new Key(null!, "ignored")));
    }

    private static ActorId Identity<T>(T value) => StartupActorIdentity.CreateAffinityId("test", "policy", value);

    private sealed record Key(string Value, [property: JsonIgnore] string Note);
    private sealed record WithExtraField(string Value, string Note);
    private sealed record HiddenValue([property: JsonIgnore] string Value);
    private sealed record ReplacedValue([property: JsonIgnore] string Value)
    {
        [JsonPropertyName("Value")] public string Alias => "constant";
    }
    private sealed record CompositeKey(string Region, string Id);
}
