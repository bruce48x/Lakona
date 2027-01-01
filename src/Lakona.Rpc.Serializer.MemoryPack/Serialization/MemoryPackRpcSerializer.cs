using System;
using System.Buffers;
using MemoryPack;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Serializer.MemoryPack
{
    public sealed class MemoryPackRpcSerializer : IRpcSerializer
    {
        private readonly MemoryPackSerializerOptions _options;

        public MemoryPackRpcSerializer()
            : this(MemoryPackSerializerOptions.Default)
        {
        }

        public MemoryPackRpcSerializer(MemoryPackSerializerOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public void Serialize<T>(IBufferWriter<byte> destination, T value)
        {
            if (destination is null) throw new ArgumentNullException(nameof(destination));
            MemoryPackSerializer.Serialize(destination, value, _options);
        }

        public T Deserialize<T>(ReadOnlySpan<byte> data)
        {
            T? value = default;
            var consumed = MemoryPackSerializer.Deserialize(data, ref value, _options);
            if (consumed != data.Length)
                throw new MemoryPackSerializationException("The RPC payload contains trailing bytes after the MemoryPack value.");
            return value!;
        }

        public T Deserialize<T>(ReadOnlyMemory<byte> data)
        {
            return Deserialize<T>(data.Span);
        }
    }
}
