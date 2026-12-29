using System.Net.Http.Headers;
using System.Text.Json;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Engines;
using LiveTranslate.Core.Models;
using SherpaOnnx;

namespace LiveTranslate.Core.Asr;

public sealed record AsrResult(string Text, string Language, double NoSpeechProbability = 0, double AverageLogProbability = 0);

public interface IAsrEngine : IDisposable
{
    /// <summary>True when the engine can turn speech in other languages directly into English.</summary>
    bool CanTranslateToEnglish { get; }

    Task<AsrResult> TranscribeAsync(float[] samples, string language, bool translate, CancellationToken ct);
}

public sealed class WhisperEngine : IAsrEngine
{
    private readonly ServerProcess _server;
    private readonly HttpClient _http;
    private readonly bool _englishOnly;

    private WhisperEngine(ServerProcess server, bool englishOnly)
    {
        _server = server;
        _englishOnly = englishOnly;
        // Generous because the first request on a new GPU compiles kernels.
        _http = new HttpClient { BaseAddress = server.BaseAddress, Timeout = TimeSpan.FromMinutes(5) };
    }

    public bool CanTranslateToEnglish => !_englishOnly;

    public static async Task<WhisperEngine> StartAsync(string serverExe, string modelPath, CancellationToken ct)
    {
        var file = Path.GetFileName(modelPath);
        // The model is named relative to its folder because whisper.cpp cannot open non-ASCII paths.
        var server = await ServerProcess.StartAsync(serverExe, ["-m", file, "-t", "4", "-nlp", "-sns"],
            "whisper-server", TimeSpan.FromMinutes(3), ct,
            // Room for the compiled GPU kernels, so they are not evicted and rebuilt.
            environment: new Dictionary<string, string> { ["CUDA_CACHE_MAXSIZE"] = "4294967296" },
            workingDirectory: Path.GetDirectoryName(modelPath)).ConfigureAwait(false);
        var engine = new WhisperEngine(server, file.Contains(".en"));
        try
        {
            await engine.WarmUpAsync(ct).ConfigureAwait(false);
            return engine;
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The CUDA build has no ready-made kernels for the newest GPUs (RTX 50), so the driver compiles
    /// them on first use. That takes a while once; better here than on the first spoken sentence.
    /// </summary>
    private async Task WarmUpAsync(CancellationToken ct)
    {
        var noise = new float[ProcessAudioCapture.SampleRate * 2];
        var random = new Random(1);
        for (var i = 0; i < noise.Length; i++) noise[i] = (float)(random.NextDouble() - 0.5) * 0.02f;
        await TranscribeAsync(noise, "auto", false, ct).ConfigureAwait(false);
    }

    public async Task<AsrResult> TranscribeAsync(float[] samples, string language, bool translate, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent(Wav.Encode(samples));
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "audio.wav");
        form.Add(new StringContent(_englishOnly ? "en" : language), "language");
        form.Add(new StringContent(translate ? "true" : "false"), "translate");
        form.Add(new StringContent("verbose_json"), "response_format");

        using var response = await _http.PostAsync("inference", form, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    internal static AsrResult Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var language = root.TryGetProperty("language", out var l) ? Languages.CodeOf(l.GetString() ?? "") : "";

        double noSpeech = 0, logProbability = 0;
        var count = 0;
        if (root.TryGetProperty("segments", out var segments))
            foreach (var segment in segments.EnumerateArray())
            {
                if (segment.TryGetProperty("no_speech_prob", out var n)) noSpeech += n.GetDouble();
                if (segment.TryGetProperty("avg_logprob", out var a)) logProbability += a.GetDouble();
                count++;
            }
        if (count > 0)
        {
            noSpeech /= count;
            logProbability /= count;
        }

        // whisper.cpp separates segments with newlines; subtitles want one line.
        text = string.Join(' ', text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return new AsrResult(text, language, noSpeech, logProbability);
    }

    public void Dispose()
    {
        _http.Dispose();
        _server.Dispose();
    }
}

/// <summary>CPU speech models run in process through sherpa-onnx. They leave the GPU to the game.</summary>
public sealed class SherpaEngine : IAsrEngine
{
    private readonly OfflineRecognizer _recognizer;
    private readonly SpeechBackend _backend;
    private readonly Lock _gate = new();
    private bool _disposed;

    public SherpaEngine(ModelStore store, ModelInfo model, string language)
    {
        _backend = model.Backend;
        var config = new OfflineRecognizerConfig();
        config.ModelConfig.NumThreads = 4;
        config.ModelConfig.Provider = "cpu";

        switch (model.Backend)
        {
            case SpeechBackend.SenseVoice:
                config.ModelConfig.Tokens = store.FindFile(model, "tokens.txt");
                config.ModelConfig.SenseVoice.Model = store.FindFile(model, "model*.onnx");
                config.ModelConfig.SenseVoice.Language = language is "zh" or "en" or "ja" or "ko" or "yue" ? language : "auto";
                config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
                break;
            case SpeechBackend.NemoTransducer:
                config.ModelConfig.Tokens = store.FindFile(model, "tokens.txt");
                config.ModelConfig.Transducer.Encoder = store.FindFile(model, "encoder*.onnx");
                config.ModelConfig.Transducer.Decoder = store.FindFile(model, "decoder*.onnx");
                config.ModelConfig.Transducer.Joiner = store.FindFile(model, "joiner*.onnx");
                config.ModelConfig.ModelType = "nemo_transducer";
                break;
            case SpeechBackend.Qwen3:
                config.ModelConfig.Qwen3Asr.ConvFrontend = store.FindFile(model, "conv_frontend*.onnx");
                config.ModelConfig.Qwen3Asr.Encoder = store.FindFile(model, "encoder*.onnx");
                config.ModelConfig.Qwen3Asr.Decoder = store.FindFile(model, "decoder*.onnx");
                config.ModelConfig.Qwen3Asr.Tokenizer = Path.GetDirectoryName(store.FindFile(model, "vocab.json"))!;
                break;
            default:
                throw new InvalidOperationException($"{model.Name} is not a sherpa-onnx model.");
        }

        _recognizer = new OfflineRecognizer(config);
    }

    public bool CanTranslateToEnglish => false;

    public Task<AsrResult> TranscribeAsync(float[] samples, string language, bool translate, CancellationToken ct) => Task.Run(() =>
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var stream = _recognizer.CreateStream();
            stream.AcceptWaveform(16000, samples);
            _recognizer.Decode(stream);
            var text = stream.Result.Text.Trim();

            var detected = language != "auto" ? language
                : _backend == SpeechBackend.SenseVoice ? Text.TextFilters.GuessCjkOrEnglish(text)
                : "";
            return new AsrResult(text, detected);
        }
    }, ct);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _recognizer.Dispose();
        }
    }
}
