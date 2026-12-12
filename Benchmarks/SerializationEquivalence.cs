using Protocol;

namespace Benchmarks;

// 최적화가 프레임 바이트를 바꾸지 않았는지 먼저 검증한다.
public static class SerializationEquivalence
{
    public static bool Verify()
    {
        WorldStatePacket packet = SamplePackets.Create();

        byte[] legacy = LegacyPacketSerializer.Serialize(packet, true);
        byte[] current = PacketSerializer.Serialize(packet, true);

        bool equal = legacy.AsSpan().SequenceEqual(current);

        Console.WriteLine($"[verify] legacy={legacy.Length}B new={current.Length}B equal={equal}");

        if (!equal)
        {
            int diff = 0;

            while (diff < Math.Min(legacy.Length, current.Length) && legacy[diff] == current[diff])
            {
                diff++;
            }

            Console.WriteLine($"[verify] first diff at offset {diff}");

            return false;
        }

        // 재사용 Writer로 연속 직렬화해도 같은 바이트가 나오는지 확인한다
        PacketFrameWriter writer = new();

        PacketSerializer.Serialize(writer, packet, true);
        byte[] first = writer.WrittenSpan.ToArray();

        PacketSerializer.Serialize(writer, packet, true);
        byte[] second = writer.WrittenSpan.ToArray();

        bool reuseEqual = first.AsSpan().SequenceEqual(second) && second.AsSpan().SequenceEqual(legacy);

        Console.WriteLine($"[verify] reuse equal={reuseEqual}");

        return reuseEqual;
    }
}
