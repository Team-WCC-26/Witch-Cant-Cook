using System.Buffers;
using System.Buffers.Binary;
using Protocol;

namespace Server;

/// <summary>
/// 메시지 프레임 전송(Steam SDR / Loopback)으로 수신된 단일 메시지 버퍼에서
/// 1..N개의 [int32 bodyLen LE][uint16 packetId LE][body] 프레임을 파싱한다.
/// </summary>
public static class PacketFrameParser
{
    public const int HeaderSize = PacketFrameWriter.HeaderSize;

    // Steam SDR 단일 메시지 상한(512 KiB)과 일치하는 기본 최대 패킷 본문 크기
    public const int DefaultMaxPacketSize = 512 * 1024;

    /// <summary>
    /// 메시지 전체의 프레임 경계와 크기를 검증한 뒤 파싱 결과를 frames에 채운다.
    /// 일부 프레임이라도 손상되었으면 frames를 비우고 false를 반환한다 (부분 디스패치 방지).
    /// </summary>
    public static bool TryParseFrames(
        ReadOnlyMemory<byte> message,
        List<PacketPackageInfo> frames,
        int maxPacketSize = DefaultMaxPacketSize)
    {
        frames.Clear();

        ReadOnlySpan<byte> span = message.Span;
        int totalLength = span.Length;

        if (totalLength == 0) return true;

        int offset = 0;

        // 1단계: 전체 메시지 프레임 경계 선검증 (손상된 메시지의 부분 실행 및 int 오버플로우 방지)
        while (offset < totalLength)
        {
            if (offset + HeaderSize > totalLength) return false;

            int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            int remainingAfterHeader = totalLength - offset - HeaderSize;

            if (bodyLength < 0 || bodyLength > maxPacketSize || bodyLength > remainingAfterHeader) return false;

            offset += HeaderSize + bodyLength;
        }

        // 2단계: 검증된 경계에 따라 PacketPackageInfo 목록 생성 (메시지 슬라이스 무복사)
        offset = 0;

        while (offset < totalLength)
        {
            int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            ushort packetId = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset + 4, 2));

            ReadOnlyMemory<byte> bodyMemory = message.Slice(offset + HeaderSize, bodyLength);

            frames.Add(new PacketPackageInfo
            {
                Id = packetId,
                Body = new ReadOnlySequence<byte>(bodyMemory),
            });

            offset += HeaderSize + bodyLength;
        }

        return true;
    }
}
