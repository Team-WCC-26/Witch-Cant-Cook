// [DISCARDED] 데디케이티드 서버(SuperSocket) 레거시 — Steam P2P 전환으로 미사용
//
// using SuperSocket.ProtoBase;
// using System.Buffers;
//
// namespace Server;
//
// public class PacketPipelineFilter : FixedHeaderPipelineFilter<PacketPackageInfo>
// {
//     public PacketPipelineFilter() : base(6) // Length : 4 + Id : 2
//     {
//     }
//
//     protected override int GetBodyLengthFromHeader(ref ReadOnlySequence<byte> buffer)
//     {
//         var reader = new SequenceReader<byte>(buffer);
//         reader.TryReadLittleEndian(out int len);
//
//         return len;
//     }
// }
