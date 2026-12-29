// [DISCARDED] 데디케이티드 서버(SuperSocket) 레거시 — Steam P2P 전환으로 미사용
//
// using SuperSocket.ProtoBase;
// using System.Buffers;
//
// namespace Server;
//
// public class PacketPackageDecoder : IPackageDecoder<PacketPackageInfo>
// {
//     public PacketPackageInfo Decode(ref ReadOnlySequence<byte> buffer, object context)
//     {
//         var reader = new SequenceReader<byte>(buffer);
//
//         reader.TryReadLittleEndian(out int len);
//         reader.TryReadLittleEndian(out ushort id);
//
//         return new PacketPackageInfo()
//         {
//             Id = id,
//             Body = buffer.Slice(6, len)
//         };
//     }
// }
