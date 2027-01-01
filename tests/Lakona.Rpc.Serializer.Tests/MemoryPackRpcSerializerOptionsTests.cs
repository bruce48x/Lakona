using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.MemoryPack;
using MemoryPack;

namespace Lakona.Rpc.Serializer.Tests;

public class MemoryPackRpcSerializerOptionsTests
{
    [Fact]
    public void Both_entry_points_require_one_complete_value()
    {
        var serializer = new MemoryPackRpcSerializer(MemoryPackSerializerOptions.Default);
        using var bytes = serializer.SerializeFrame((1L << 32) + 1);
        Assert.Throws<MemoryPackSerializationException>(() => serializer.Deserialize<int>(bytes.Memory));
        Assert.Throws<MemoryPackSerializationException>(() => serializer.Deserialize<int>(bytes.Span));
        Assert.Equal((1L << 32) + 1, serializer.Deserialize<long>(bytes.Memory));
        Assert.Equal((1L << 32) + 1, serializer.Deserialize<long>(bytes.Span));
    }

    [Fact]
    public void An_unknown_version_tolerant_member_is_inside_the_value()
    {
        var serializer = new MemoryPackRpcSerializer();
        using var bytes = serializer.SerializeFrame(new NewPayload { Number = 9, Message = "extra" });
        Assert.Equal(9, serializer.Deserialize<OldPayload>(bytes.Span).Number);
        Assert.Equal(9, serializer.Deserialize<OldPayload>(bytes.Memory).Number);
    }

    [Fact]
    public void Constructor_rejects_null_options()
    {
        Assert.Throws<ArgumentNullException>(() => new MemoryPackRpcSerializer(null!));
    }

    [Fact]
    public void Default_constructor_roundtrips_memorypackable_payload()
    {
        var serializer = new MemoryPackRpcSerializer();
        var input = new MemoryPackOptionsPayload
        {
            Name = "default",
            Value = 42
        };

        using var bytes = serializer.SerializeFrame(input);
        var output = serializer.Deserialize<MemoryPackOptionsPayload>(bytes.Memory);

        Assert.Equal(input.Name, output.Name);
        Assert.Equal(input.Value, output.Value);
    }

    [Fact]
    public void Configured_constructor_roundtrips_memorypackable_payload()
    {
        var serializer = new MemoryPackRpcSerializer(MemoryPackSerializerOptions.Default);
        var input = new MemoryPackOptionsPayload
        {
            Name = "configured",
            Value = 99
        };

        using var bytes = serializer.SerializeFrame(input);
        var output = serializer.Deserialize<MemoryPackOptionsPayload>(bytes.Span);

        Assert.Equal(input.Name, output.Name);
        Assert.Equal(input.Value, output.Value);
    }
}

[MemoryPackable]
public partial class MemoryPackOptionsPayload
{
    public string Name { get; set; } = string.Empty;

    public int Value { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class OldPayload
{
    [MemoryPackOrder(0)] public int Number { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class NewPayload
{
    [MemoryPackOrder(0)] public int Number { get; set; }
    [MemoryPackOrder(1)] public string Message { get; set; } = "";
}
