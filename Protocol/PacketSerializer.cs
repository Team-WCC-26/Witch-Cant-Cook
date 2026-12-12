using MemoryPack;
using System.Buffers;

namespace Protocol;

public static class PacketSerializer
{
    public static byte[] Serialize<T>(T packet, bool isServerPacket = false) where T : class
    {
        // byte[] 반환 API는 기존 호출부 호환용이다. 프레임 생성 자체는 Writer 경로를 공유한다.
        PacketFrameWriter writer = new();
        Serialize(writer, packet, isServerPacket);

        return writer.WrittenSpan.ToArray();
    }

    // 호출자가 PacketFrameWriter를 재사용하면 패킷당 중간 버퍼 할당 없이 프레임을 만들 수 있다.
    public static void Serialize<T>(PacketFrameWriter writer, T packet, bool isServerPacket = false) where T : class
    {
        writer.Clear();

        // 헤더 자리를 먼저 확보하고 본문을 같은 버퍼에 직렬화한다
        writer.Advance(PacketFrameWriter.HeaderSize);

        MemoryPackSerializer.Serialize(writer, packet);

        ushort ushortId = (ushort)PacketTypeRegistry.GetId(packet.GetType(), isServerPacket);

        // 본문 길이는 직렬화가 끝난 뒤에만 알 수 있으므로 헤더를 제자리에서 패치한다
        writer.PatchHeader(writer.WrittenCount - PacketFrameWriter.HeaderSize, ushortId);
    }

    public static T Deserialize<T>(byte[] buffer)
    {
        return MemoryPackSerializer.Deserialize<T>(buffer);
    }

    public static T Deserialize<T>(ReadOnlySpan<byte> buffer)
    {
        return MemoryPackSerializer.Deserialize<T>(buffer);
    }

    public static T Deserialize<T>(ReadOnlyMemory<byte> buffer)
    {
        return MemoryPackSerializer.Deserialize<T>(buffer.Span);
    }

    public static T Deserialize<T>(ReadOnlySequence<byte> buffer)
    {
        return MemoryPackSerializer.Deserialize<T>(buffer);
    }
}
