using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Channels;

namespace LiveTranslate.Core.Network;

internal enum MessageType : byte { Hello = 1, Audio, Line, Status }

public static class Remote
{
    public const int Port = 47800;

    /// <summary>Raise when the messages change, so two different releases do not talk past each other.</summary>
    internal const byte Version = 1;

    /// <summary>This PC's IPv4 addresses, the one most likely to be on the home network first.</summary>
    public static IReadOnlyList<string> LocalAddresses() =>
    [
        .. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => (n.Name, Properties: n.GetIPProperties()))
            .OrderByDescending(n => n.Properties.GatewayAddresses.Count > 0)
            .SelectMany(n => n.Properties.UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."))
                .Select(a => $"{a.Address} ({n.Name})")),
    ];
}

/// <summary>One TCP connection carrying frames of [type][length][payload]. Sending never blocks the caller.</summary>
internal sealed class Connection : IDisposable
{
    private const int MaxLength = 1 << 20;

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly Channel<(MessageType Type, byte[] Payload)> _outbox;

    public Connection(TcpClient tcp, int backlog)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        // Notices a PC that vanished (sleep, cable) even while nothing is being said.
        _tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        _tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
        _tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
        _tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        _stream = tcp.GetStream();
        _outbox = Channel.CreateBounded<(MessageType, byte[])>(
            new BoundedChannelOptions(backlog) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        _ = Task.Run(WriteLoopAsync);
    }

    public void Post(MessageType type, byte[] payload) => _outbox.Writer.TryWrite((type, payload));

    public async Task<(MessageType Type, byte[] Payload)> ReadAsync(CancellationToken ct)
    {
        var header = new byte[5];
        await _stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length is < 0 or > MaxLength) throw new InvalidDataException("Not a Live Translate connection.");
        var payload = new byte[length];
        await _stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return ((MessageType)header[0], payload);
    }

    /// <summary>The ways a read or write ends when the other side or this side hangs up.</summary>
    public static bool IsClosed(Exception ex) =>
        ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or InvalidDataException;

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var (type, payload) in _outbox.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var frame = new byte[5 + payload.Length];
                frame[0] = (byte)type;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), payload.Length);
                payload.CopyTo(frame, 5);
                await _stream.WriteAsync(frame).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsClosed(ex))
        {
            Dispose();
        }
    }

    /// <summary>16-bit PCM, half the size of floats and all the speech models need.</summary>
    public static byte[] EncodeAudio(float[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), (short)(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue));
        return bytes;
    }

    public static float[] DecodeAudio(byte[] bytes)
    {
        var samples = new float[bytes.Length / 2];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2)) / (float)short.MaxValue;
        return samples;
    }

    public void Dispose()
    {
        _outbox.Writer.TryComplete();
        _tcp.Dispose();
    }
}
