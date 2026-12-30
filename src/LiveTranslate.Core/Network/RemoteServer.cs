using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Pipeline;

namespace LiveTranslate.Core.Network;

/// <summary>
/// The server side: an audio source fed by one other PC, which gets the subtitles back.
/// Only the address given here may connect.
/// </summary>
public sealed class RemoteServer(IPAddress client, int port = Remote.Port) : IAudioSource
{
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private Task _accepting = Task.CompletedTask;
    private Connection? _current;

    public event Action<float[]>? SamplesAvailable;
    public event Action<string>? Failed;

    /// <summary>The client coming and going.</summary>
    public event Action<string>? Status;

    public int Port => ((IPEndPoint)_listener!.LocalEndpoint).Port;

    public bool IsConnected => _current is not null;

    public Task StartAsync(CancellationToken ct)
    {
        _listener = new TcpListener(IPAddress.IsLoopback(client) ? IPAddress.Loopback : IPAddress.Any, port);
        _listener.Start();
        _accepting = Task.Run(AcceptLoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public void Send(SubtitleLine line) => _current?.Post(MessageType.Line, JsonSerializer.SerializeToUtf8Bytes(line));

    public void SendStatus(string text) => _current?.Post(MessageType.Status, Encoding.UTF8.GetBytes(text));

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var tcp = await _listener!.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    var address = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
                    if (!address.Equals(client))
                    {
                        tcp.Dispose();
                        Status?.Invoke($"Refused a connection from {address}. The client address here is {client}.");
                        continue;
                    }

                    // A new connection replaces the old one, which may be left over from a PC that went to sleep.
                    var connection = new Connection(tcp, backlog: 256);
                    connection.Post(MessageType.Hello, [Remote.Version]);
                    Interlocked.Exchange(ref _current, connection)?.Dispose();
                    Status?.Invoke("Client connected.");
                    _ = ReceiveAsync(connection);
                }
                catch (SocketException)
                {
                    tcp.Dispose(); // It hung up while being accepted.
                }
            }
        }
        catch (Exception ex) when (Connection.IsClosed(ex))
        {
            if (!_stop.IsCancellationRequested) Failed?.Invoke(ex.Message);
        }
    }

    private async Task ReceiveAsync(Connection connection)
    {
        try
        {
            while (true)
            {
                var (type, payload) = await connection.ReadAsync(_stop.Token).ConfigureAwait(false);
                if (type == MessageType.Audio && connection == _current) SamplesAvailable?.Invoke(Connection.DecodeAudio(payload));
            }
        }
        catch (Exception ex) when (Connection.IsClosed(ex)) { }

        connection.Dispose();
        if (Interlocked.CompareExchange(ref _current, null, connection) == connection && !_stop.IsCancellationRequested)
            Status?.Invoke("Client disconnected. Waiting for it to come back…");
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        await _accepting.ConfigureAwait(false);
        Interlocked.Exchange(ref _current, null)?.Dispose();
    }
}
