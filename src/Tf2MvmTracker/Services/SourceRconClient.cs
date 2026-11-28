using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tf2MvmTracker.Services;

public sealed class SourceRconClient
{
    private const int AuthId = 1;
    private const int StatusId = 2;
    private const int EndId = 3;
    private const int MaxResponseBytes = 512 * 1024;

    public async Task<string> ReadStatusAsync(int port, string password, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        var token = deadline.Token;
        try
        {
            using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, port, token);
            using var stream = tcp.GetStream();
            await WritePacketAsync(stream, AuthId, 3, password, token);
            while (true)
            {
                var auth = await ReadPacketAsync(stream, token);
                if (auth.Type == 2 && auth.Id == -1)
                    throw new UnauthorizedAccessException("RCON 密码不匹配。");
                if (auth.Type == 2 && auth.Id == AuthId)
                    break;
            }

            await WritePacketAsync(stream, StatusId, 2, "status", token);
            // Source mirrors this empty packet after all command fragments.
            await WritePacketAsync(stream, EndId, 0, "", token);
            return await ReadResponseAsync(stream, token, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("本机 RCON 响应超时。");
        }
    }

    private static async Task<string> ReadResponseAsync(NetworkStream stream, CancellationToken deadline, CancellationToken cancellationToken)
    {
        using var response = new MemoryStream();
        try
        {
            while (true)
            {
                var packet = await ReadPacketAsync(stream, deadline);
                if (packet.Id == EndId && packet.Type == 0)
                    break;

                if (packet.Id == StatusId && packet.Type == 0)
                {
                    if (response.Length + packet.Body.Length > MaxResponseBytes)
                        throw new InvalidDataException("RCON 响应过长。");
                    response.Write(packet.Body.Span);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && response.Length > 0)
        {
            // Older implementations may omit the marker. Only accept a complete status block.
            var text = Decode(response);
            if (!text.EndsWith('\n') || StatusParser.Parse(text) is null)
                throw;
            return text;
        }

        return Decode(response);
    }

    private static string Decode(MemoryStream response) =>
        Encoding.UTF8.GetString(response.GetBuffer(), 0, (int)response.Length);

    private static async Task<(int Id, int Type, ReadOnlyMemory<byte> Body)> ReadPacketAsync(
        NetworkStream stream, CancellationToken token)
    {
        var size = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(size, token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length is < 10 or > 65536)
            throw new InvalidDataException("RCON 数据包长度无效。");

        var packet = new byte[length];
        await stream.ReadExactlyAsync(packet, token);
        if (packet[^2] != 0 || packet[^1] != 0)
            throw new InvalidDataException("RCON 数据包结束符无效。");

        return (BinaryPrimitives.ReadInt32LittleEndian(packet),
            BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(4)), packet.AsMemory(8, length - 10));
    }

    private static Task WritePacketAsync(NetworkStream stream, int id, int type, string body, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var packet = new byte[14 + bytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length - 4);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), id);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), type);
        bytes.CopyTo(packet, 12);
        return stream.WriteAsync(packet, 0, packet.Length, token);
    }
}
