using SherpaOnnx;

namespace LiveTranslate.Core.Speech;

/// <summary>Silero voice detection (CPU).</summary>
public sealed class SileroDetector : IDisposable
{
    private readonly VoiceActivityDetector _vad;

    public SileroDetector(string modelPath, double threshold)
    {
        var config = new VadModelConfig { SampleRate = 16000, NumThreads = 1, Provider = "cpu" };
        config.SileroVad.Model = modelPath;
        config.SileroVad.Threshold = (float)threshold;
        config.SileroVad.MinSilenceDuration = 0.1f;
        config.SileroVad.MinSpeechDuration = 0.1f;
        config.SileroVad.WindowSize = SpeechSegmenter.Window;
        config.SileroVad.MaxSpeechDuration = 30f;
        _vad = new VoiceActivityDetector(config, 60);
    }

    public bool IsSpeech(float[] window)
    {
        _vad.AcceptWaveform(window);
        var speech = _vad.IsSpeechDetected();
        while (!_vad.IsEmpty()) _vad.Pop();
        return speech;
    }

    public void Dispose() => _vad.Dispose();
}

/// <summary>Voice "fingerprints" used to tell speakers apart (CPU).</summary>
public sealed class VoiceEmbedder : IDisposable
{
    private readonly SpeakerEmbeddingExtractor _extractor;
    private readonly Lock _gate = new();
    private bool _disposed;

    public VoiceEmbedder(string modelPath)
    {
        var config = new SpeakerEmbeddingExtractorConfig { Model = modelPath, NumThreads = 2, Provider = "cpu" };
        _extractor = new SpeakerEmbeddingExtractor(config);
    }

    public float[] Embed(float[] samples)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var stream = _extractor.CreateStream();
            stream.AcceptWaveform(16000, samples);
            stream.InputFinished();
            return _extractor.Compute(stream);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _extractor.Dispose();
        }
    }
}
