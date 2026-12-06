using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ResoDrive.Windows;

internal sealed class RcloneControlIdentityException(string message) : IOException(message);

internal static partial class RcloneLoopbackTransport
{
    private const uint InsufficientBuffer = 122;
    private const uint Established = 5;
    private const int TcpRowBytes = 6 * sizeof(uint);
    private const int MaxTableBytes = 16 * 1024 * 1024;
    internal static SocketsHttpHandler CreateHandler(int processId) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        // A handler and its connection pool are bound to one process for their lifetime.
        ConnectCallback = (context, token) => ConnectAsync(context.DnsEndPoint, processId, token),
    };

    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, int processId, CancellationToken token)
    {
        if (processId <= 0 || endpoint.Host != "127.0.0.1")
            throw new RcloneControlIdentityException("The expected IPv4 rclone control process was not specified.");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, endpoint.Port, token).ConfigureAwait(false);
            var local = (IPEndPoint)socket.LocalEndPoint!;
            var remote = (IPEndPoint)socket.RemoteEndPoint!;
            // Verify the connected socket, rather than taking a snapshot of the
            // listener before connecting. A different local process could bind in between.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var owner = FindPeerProcess(local, remote);
                if (owner == (uint)processId) return new NetworkStream(socket, ownsSocket: true);
                if (owner is not null)
                    throw new RcloneControlIdentityException("Windows found a different process ID for the rclone control connection.");
                if (attempt < 2) await Task.Delay(20, token).ConfigureAwait(false);
            }
            throw new RcloneControlIdentityException("Windows could not verify the process that owns the rclone control connection.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static unsafe uint? FindPeerProcess(IPEndPoint client, IPEndPoint server)
    {
        var clientAddress = BinaryPrimitives.ReadUInt32LittleEndian(client.Address.GetAddressBytes());
        var serverAddress = BinaryPrimitives.ReadUInt32LittleEndian(server.Address.GetAddressBytes());
        var clientPort = BinaryPrimitives.ReverseEndianness((ushort)client.Port);
        var serverPort = BinaryPrimitives.ReverseEndianness((ushort)server.Port);
        uint size = 8192;
        for (var attempt = 0; attempt < 3 && size <= MaxTableBytes; attempt++)
        {
            var buffer = ArrayPool<byte>.Shared.Rent((int)size);
            try
            {
                size = (uint)buffer.Length;
                uint result;
                fixed (byte* table = buffer)
                    result = GetExtendedTcpTable(table, ref size, 0, (uint)AddressFamily.InterNetwork, 4, 0);
                if (result == InsufficientBuffer) continue;
                if (result != 0 || size < sizeof(uint) || size > buffer.Length) return null;
                var rows = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                if (rows > (size - sizeof(uint)) / TcpRowBytes) return null;
                for (var index = 0; index < rows; index++)
                {
                    var row = buffer.AsSpan(sizeof(uint) + index * TcpRowBytes, TcpRowBytes);
                    // The peer row has the opposite local/remote endpoints.
                    if (BinaryPrimitives.ReadUInt32LittleEndian(row) == Established &&
                        BinaryPrimitives.ReadUInt32LittleEndian(row[4..]) == serverAddress &&
                        BinaryPrimitives.ReadUInt16LittleEndian(row[8..]) == serverPort &&
                        BinaryPrimitives.ReadUInt32LittleEndian(row[12..]) == clientAddress &&
                        BinaryPrimitives.ReadUInt16LittleEndian(row[16..]) == clientPort)
                        return BinaryPrimitives.ReadUInt32LittleEndian(row[20..]);
                }
                return null;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        return null;
    }

    [LibraryImport("iphlpapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial uint GetExtendedTcpTable(byte* table, ref uint bytes, int ordered,
        uint addressFamily, int tableClass, uint reserved);
}
