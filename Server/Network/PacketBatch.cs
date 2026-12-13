using System.Buffers;

namespace Server;

public class PacketBatch
{
    private readonly ArrayBufferWriter<byte> _buffer = new();

    public void Add(ReadOnlyMemory<byte> packet)
    {
        // 여기서 바이트를 즉시 복사한다 (ArrayBufferWriter.Write).
        // 따라서 호출자가 넘긴 버퍼(룸의 재사용 직렬화 버퍼 등)는 이 호출이 끝난 뒤 덮어써도 안전하다.
        // 주의: BroadCastForce처럼 Session.SendAsync로 바로 넘기는 경로에는 재사용 버퍼를 넘기면 안 된다.
        _buffer.Write(packet.Span);
    }

    public ReadOnlyMemory<byte> Build()
    {
        return _buffer.WrittenMemory;
    }

    // 현재 누적된 바이트 수 (백프레셔 상한 판정용)
    public int WrittenCount => _buffer.WrittenCount;

    // 내부 버퍼의 현재 용량 (스페어 배치 재사용 상한 판정용)
    public int Capacity => _buffer.Capacity;

    public void Clear()
    {
        _buffer.Clear();
    }
}
