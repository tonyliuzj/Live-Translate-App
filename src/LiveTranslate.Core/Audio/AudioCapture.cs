using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LiveTranslate.Core.Audio;

public interface IAudioSource : IAsyncDisposable
{
    /// <summary>16 kHz mono float samples. Raised on the capture thread.</summary>
    event Action<float[]>? SamplesAvailable;

    /// <summary>Raised when capture stops on its own (device lost, access denied, ...).</summary>
    event Action<string>? Failed;

    Task StartAsync(CancellationToken ct);
}

/// <summary>
/// Captures the audio of one process tree using Windows process loopback, so game sounds and other
/// apps are not heard. A process id of 0 captures everything except this app.
/// </summary>
public sealed class ProcessAudioCapture(int processId) : IAudioSource
{
    public const int SampleRate = 16000;

    private WasapiRecorder? _recorder;

    public event Action<float[]>? SamplesAvailable;
    public event Action<string>? Failed;

    public async Task StartAsync(CancellationToken ct)
    {
        var target = processId == 0 ? Environment.ProcessId : processId;
        var mode = processId == 0 ? ProcessLoopbackMode.ExcludeTargetProcessTree : ProcessLoopbackMode.IncludeTargetProcessTree;

        _recorder = await new WasapiRecorderBuilder()
            .WithProcessLoopback((uint)target, mode)
            .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1))
            .WithEventSync()
            .BuildAsync().ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        _recorder.DataAvailable += OnData;
        _recorder.RecordingStopped += OnStopped;
        _recorder.StartRecording();
    }

    private void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        var floats = MemoryMarshal.Cast<byte, float>(buffer);
        if (floats.Length == 0) return;
        var samples = flags.HasFlag(AudioClientBufferFlags.Silent) ? new float[floats.Length] : floats.ToArray();
        SamplesAvailable?.Invoke(samples);
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null) Failed?.Invoke(e.Exception.Message);
    }

    public async ValueTask DisposeAsync()
    {
        if (_recorder is null) return;
        _recorder.DataAvailable -= OnData;
        _recorder.RecordingStopped -= OnStopped;
        await _recorder.DisposeAsync().ConfigureAwait(false);
        _recorder = null;
    }
}
