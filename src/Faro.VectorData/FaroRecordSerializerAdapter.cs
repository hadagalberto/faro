using Faro.Payload;

namespace Faro.VectorData;

/// <summary>
/// Stores payloads with a serializer registered for <typeparamref name="TRecord"/>
/// (<see cref="FaroVectorStoreOptions.JsonSerializerContext"/> or
/// <see cref="FaroVectorStoreOptions.RegisterPayloadSerializer{TRecord}"/>), so collections written
/// with it before keep the same bytes on disk.
/// </summary>
internal sealed class FaroRecordSerializerAdapter<TRecord> : IPayloadSerializer<FaroStoredRecord>
    where TRecord : class
{
    private readonly IPayloadSerializer<TRecord> _inner;
    private readonly FaroRecordMapper _mapper;

    public FaroRecordSerializerAdapter(IPayloadSerializer<TRecord> inner, FaroRecordMapper mapper)
    {
        _inner = inner;
        _mapper = mapper;
    }

    public byte[] Serialize(FaroStoredRecord value) =>
        _inner.Serialize(_mapper.ToRecord<TRecord>(value, includeVectors: true));

    public FaroStoredRecord? Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        TRecord? record = _inner.Deserialize(utf8Json);
        return record is null ? null : _mapper.ToStored(record, _mapper.ReadNativeVectors(record));
    }
}
