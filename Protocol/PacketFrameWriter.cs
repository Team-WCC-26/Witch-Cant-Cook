using System.Buffers;
using System.Buffers.Binary;

namespace Protocol;

/// <summary>
/// 패킷 프레임([본문 길이 4][패킷 ID 2][본문])을 연속 버퍼에 직접 쓰는 IBufferWriter 구현.
/// <para/> 헤더 6바이트를 먼저 예약하고 MemoryPack이 본문을 같은 버퍼에 직렬화한 뒤,
/// 본문 길이를 알게 된 시점에 헤더를 제자리에서 패치한다. (중간 MemoryStream/BinaryWriter 불필요)
/// </summary>
public sealed class PacketFrameWriter : IBufferWriter<byte>
{
    public const int HeaderSize = 6;

    private byte[] _buffer;
    private int _length;

    public PacketFrameWriter(int initialCapacity = 512)
    {
        _buffer = new byte[Math.Max(HeaderSize, initialCapacity)];
    }

    // 현재 프레임의 전체 길이 (헤더 + 본문)
    public int WrittenCount => _length;

    public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _length);

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _length);

    // 다음 프레임을 쓰기 전에 길이만 초기화한다 (버퍼 용량은 유지)
    public void Clear() => _length = 0;

    public void Advance(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (_length + count > _buffer.Length) throw new InvalidOperationException("Advance가 버퍼 용량을 초과했습니다.");

        _length += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);

        return _buffer.AsMemory(_length);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);

        return _buffer.AsSpan(_length);
    }

    // 본문 직렬화 후 프레임 헤더를 기록한다 (헤더는 항상 버퍼 선두)
    public void PatchHeader(int bodyLength, ushort packetId)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(0, 4), bodyLength);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(4, 2), packetId);
    }

    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint <= 0) sizeHint = 1;

        int required = _length + sizeHint;

        if (required <= _buffer.Length) return;

        int newSize = _buffer.Length * 2;

        if (newSize < required) newSize = required;

        byte[] newBuffer = new byte[newSize];

        _buffer.AsSpan(0, _length).CopyTo(newBuffer);
        _buffer = newBuffer;
    }
}
