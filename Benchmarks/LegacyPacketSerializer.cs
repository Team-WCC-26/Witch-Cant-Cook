using MemoryPack;
using Protocol;

namespace Benchmarks;

// 수정 전 구현. 비교 기준으로만 사용한다 (MemoryStream + BinaryWriter로 헤더를 합성).
public static class LegacyPacketSerializer
{
    public static byte[] Serialize<T>(T packet, bool isServerPacket = false) where T : class
    {
        byte[] data = MemoryPackSerializer.Serialize(packet);

        int size = data.Length;

        using MemoryStream ms = new();
        using BinaryWriter writer = new(ms);

        ushort ushortId = (ushort)PacketTypeRegistry.GetId(packet.GetType(), isServerPacket);

        writer.Write(size);
        writer.Write(ushortId);
        writer.Write(data);

        return ms.ToArray();
    }
}
