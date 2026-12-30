using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Pipeline;

namespace LiveTranslate.Core.Network;

/// <summary>The client side: sends this PC's sound to a server and receives the subtitles.</summary>
public sealed class RemoteClient(string host, int port = Remote.Port) : ISubtitleSession
{
    private readonly CancellationTokenSource _stop = new();
    private Connection? _connection;
    private IAudioSource? _source;
    private Task _receiving = Task.CompletedTask;

    public event Action<SubtitleLine>? LineChanged;
    public event Action<string>? Status;
    public event Action<string>? Faulted;

    public async Task StartAsync(IAudioSource source, CancellationToken ct)
    {
        _source = source;
        Status?.Invoke($"Connecting to {host}…");
        await ConnectAsync(ct).ConfigureAwait(false);

        source.SamplesAvailable += OnSamples;
        source.Failed += OnSourceFailed;
        await source.StartAsync(ct).ConfigureAwait(false);
        _receiving = Task.Run(ReceiveAsync, CancellationToken.None);
        Status?.Invoke($"Sending sound to {host}…");
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var noAnswer = $"No server answered at {host}. Start the server first and wait until it says it is waiting, "
            + "check the address, and allow Live Translate through the server's firewall.";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        var tcp = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new InvalidOperationException(noAnswer);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        // About five seconds of audio; older audio is dropped if the network stalls.
        _connection = new Connection(tcp, backlog: 500);
        try
        {
            // The server greets only the address it was told to expect, and hangs up on any other.
            var (type, payload) = await _connection.ReadAsync(timeout.Token).ConfigureAwait(false);
            if (type != MessageType.Hello || payload is not [Remote.Version])
                throw new InvalidOperationException("The two PCs run different versions of Live Translate. Update both.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw new InvalidOperationException($"The server at {host} refused the connection. Check that the server has this PC's IP address.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(noAnswer);
        }
    }

    private void OnSamples(float[] samples) => _connection?.Post(MessageType.Audio, Connection.EncodeAudio(samples));

    private void OnSourceFailed(string message) => Faulted?.Invoke("Audio capture stopped: " + message);

    private async Task ReceiveAsync()
    {
        try
        {
            while (true)
            {
                var (type, payload) = await _connection!.ReadAsync(_stop.Token).ConfigureAwait(false);
                if (type == MessageType.Line && JsonSerializer.Deserialize<SubtitleLine>(payload) is { } line)
                    LineChanged?.Invoke(line with { Time = DateTime.Now }); // This PC's clock, not the server's.
                else if (type == MessageType.Status)
                    Status?.Invoke("Server: " + Encoding.UTF8.GetString(payload));
            }
        }
        catch (Exception ex) when (Connection.IsClosed(ex) || ex is JsonException)
        {
            if (!_stop.IsCancellationRequested) Faulted?.Invoke("The server stopped or the connection to it was lost.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_source is not null)
        {
            _source.SamplesAvailable -= OnSamples;
            _source.Failed -= OnSourceFailed;
            await _source.DisposeAsync().ConfigureAwait(false);
        }
        _connection?.Dispose();
        await _receiving.ConfigureAwait(false);
    }
}
