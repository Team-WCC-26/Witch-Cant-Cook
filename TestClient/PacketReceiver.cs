using System.Net.Sockets;
using Protocol;

namespace TestClient;

public class PacketReceiver
{
    private const int HEADER_SIZE = 6;
    private const int DEFAULT_SIZE = 4096;
    private const int MAX_PACKET_SIZE = 65536;

    private byte[] _buffer = new byte[DEFAULT_SIZE];
    private int _readPos = 0;
    private int _writePos = 0;

    // 파싱된 서버 패킷 콜백 (수신 루프 스레드에서 동기 호출된다, body는 콜백 실행 중에만 유효)
    public Action<PacketId, ReadOnlySpan<byte>>? OnPacket;

    // 서버가 연결을 닫으면 정상 복귀, 패킷 크기 오류 등은 예외로 종료한다
    public async Task StartAsync(NetworkStream stream)
    {
        while (true)
        {
            EnsureCapacity(1024);

            int bytesRead = await stream.ReadAsync(_buffer, _writePos, _buffer.Length - _writePos);

            if (bytesRead == 0) break;

            _writePos += bytesRead;

            Parse();
        }
    }

    private void Parse()
    {
        while (true)
        {
            int dataSize = _writePos - _readPos;

            if (dataSize < HEADER_SIZE) return;

            int length = BitConverter.ToInt32(_buffer, _readPos);
            ushort id = BitConverter.ToUInt16(_buffer, _readPos + 4);

            if (length < 0 || length > MAX_PACKET_SIZE)
            {
                throw new Exception($"Invalid Packet Size: {length}");
            }

            if (dataSize < length + HEADER_SIZE) return;

            var body = new ReadOnlySpan<byte>(_buffer, _readPos + HEADER_SIZE, length);

            OnPacket?.Invoke((PacketId)id, body);

            _readPos += length + HEADER_SIZE;
        }
    }

    private void EnsureCapacity(int requiredSize)
    {
        int freeSize = _buffer.Length - _writePos;

        if (freeSize >= requiredSize) return;

        int dataSize = _writePos - _readPos;

        if (dataSize > 0)
        {
            Buffer.BlockCopy(_buffer, _readPos, _buffer, 0, dataSize);
        }

        _readPos = 0;
        _writePos = dataSize;

        freeSize = _buffer.Length - _writePos;

        if (freeSize >= requiredSize) return;

        int newSize = _buffer.Length * 2;

        while (newSize < dataSize + requiredSize)
        {
            newSize *= 2;
        }

        if (newSize > MAX_PACKET_SIZE)
        {
            throw new Exception("Buffer overflow (too large)");
        }

        byte[] newBuffer = new byte[newSize];
        Buffer.BlockCopy(_buffer, 0, newBuffer, 0, dataSize);

        _buffer = newBuffer;
    }
}
