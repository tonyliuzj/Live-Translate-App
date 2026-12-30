using System.Threading.Channels;
using LiveTranslate.Core.Asr;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Engines;
using LiveTranslate.Core.Models;
using LiveTranslate.Core.Speech;
using LiveTranslate.Core.Text;
using LiveTranslate.Core.Translation;

namespace LiveTranslate.Core.Pipeline;

/// <summary>
/// One subtitle. The same Id is raised again as it improves: partial text, final text, then the
/// translation. While the translation is pending, a Translation that is already set belongs to
/// earlier, shorter text. An empty Original withdraws the line.
/// </summary>
public sealed record SubtitleLine(
    long Id, int Speaker, string Language, string Original, string Translation,
    bool IsPartial, bool TranslationPending, DateTime Time);

/// <summary>Something that turns an audio source into subtitles: on this PC, or through a server.</summary>
public interface ISubtitleSession : IAsyncDisposable
{
    event Action<SubtitleLine>? LineChanged;

    /// <summary>Non-fatal problems and progress, for a status line.</summary>
    event Action<string>? Status;

    /// <summary>The session cannot continue.</summary>
    event Action<string>? Faulted;

    Task StartAsync(IAudioSource source, CancellationToken ct);
}

/// <summary>Audio in, subtitles out. Create one per session; settings are fixed for its lifetime.</summary>
public sealed class TranslationPipeline(ModelStore store, Settings settings) : ISubtitleSession
{
    private const int MaxBacklog = 4;

    private readonly Settings _settings = settings.Clone();
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<float[]> _audio = Channel.CreateUnbounded<float[]>(new() { SingleReader = true });
    private readonly Channel<SubtitleLine> _toTranslate = Channel.CreateBounded<SubtitleLine>(
        new BoundedChannelOptions(MaxBacklog + 2) { FullMode = BoundedChannelFullMode.DropOldest });
    // Holds only the newest unfinished text, so a slow translator skips versions instead of falling behind.
    private readonly Channel<SubtitleLine> _partialToTranslate = Channel.CreateBounded<SubtitleLine>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Lock _publishGate = new();
    /// <summary>Lines still waiting for a translation.</summary>
    private readonly Dictionary<long, SubtitleLine> _open = [];

    private readonly Lock _gate = new();
    private readonly Queue<Utterance> _finished = new();
    private SpeechSegmenter _segmenter = null!;

    private IAudioSource? _source;
    private IAsrEngine? _asr;
    private LlamaTranslator? _translator;
    private SileroDetector? _detector;
    private VoiceEmbedder? _embedder;
    private SpeakerTracker? _speakers;
    private Task[] _workers = [];
    private long _extraId = 1L << 40;

    public event Action<SubtitleLine>? LineChanged;
    public event Action<string>? Status;
    public event Action<string>? Faulted;

    /// <summary>Models and engines that must be installed for the given settings.</summary>
    public static IReadOnlyList<ModelInfo> RequiredModels(ModelStore store, Settings settings)
    {
        var asr = store.Get(settings.AsrModelId);
        List<ModelInfo> required = [store.Get(Catalog.VadId), asr];
        if (asr.Backend == SpeechBackend.WhisperCpp) required.Add(store.Get(Catalog.WhisperEngineId));
        if (settings.Translation == TranslationMode.Llm)
        {
            required.Add(store.Get(Gpu.LlamaEngineId));
            required.Add(store.Get(settings.TranslatorModelId));
        }
        if (settings.SpeakerLabels) required.Add(store.Get(settings.SpeakerModelId));
        return required;
    }

    public async Task StartAsync(IAudioSource source, CancellationToken ct)
    {
        var asrModel = store.Get(_settings.AsrModelId);
        if (_settings.Translation == TranslationMode.WhisperToEnglish)
        {
            if (asrModel.Backend != SpeechBackend.WhisperCpp || asrModel.Id.Contains(".en"))
                throw new InvalidOperationException("'Whisper translates to English' needs a multilingual Whisper model.");
            if (_settings.TargetLanguage != "en")
                throw new InvalidOperationException("Whisper can only translate into English. Choose an LLM translator for other languages.");
        }

        var missing = RequiredModels(store, _settings).Where(m => !store.IsInstalled(m)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException("Not downloaded yet: " + string.Join(", ", missing.Select(m => m.Name)));

        var steps = _settings.Translation == TranslationMode.Llm ? 2 : 1;
        if (asrModel.Backend == SpeechBackend.WhisperCpp)
        {
            Status?.Invoke($"Loading speech model, 1 of {steps}… (the first time can take a minute while it is prepared for your GPU)");
            var engine = store.Get(Catalog.WhisperEngineId);
            _asr = await WhisperEngine.StartAsync(store.FindFile(engine, "whisper-server.exe"), store.FindFile(asrModel, "*.bin"), ct).ConfigureAwait(false);
        }
        else
        {
            Status?.Invoke($"Loading speech model (CPU), 1 of {steps}…");
            _asr = await Task.Run(() => new SherpaEngine(store, asrModel, _settings.SourceLanguage), ct).ConfigureAwait(false);
        }

        if (_settings.Translation == TranslationMode.Llm)
        {
            Status?.Invoke($"Loading translation model, 2 of {steps}…");
            var engine = store.Get(Gpu.LlamaEngineId);
            var model = store.Get(_settings.TranslatorModelId);
            _translator = await LlamaTranslator.StartAsync(store.FindFile(engine, "llama-server.exe"),
                store.FindFile(model, "*.gguf"), model.Prompt, _settings.TranslatorOnCpu, ct).ConfigureAwait(false);
        }

        _detector = new SileroDetector(store.FindFile(store.Get(Catalog.VadId), "*.onnx"), _settings.VadThreshold);
        _segmenter = new SpeechSegmenter(_detector.IsSpeech, _settings.PauseSeconds);

        if (_settings.SpeakerLabels)
        {
            _embedder = new VoiceEmbedder(store.FindFile(store.Get(_settings.SpeakerModelId), "*.onnx"));
            _speakers = new SpeakerTracker(_embedder.Embed, _settings.SpeakerThreshold, _settings.MaxSpeakers);
        }

        _workers =
        [
            Task.Run(() => Guard(SegmentLoopAsync), CancellationToken.None),
            Task.Run(() => Guard(RecognizeLoopAsync), CancellationToken.None),
            Task.Run(() => Guard(TranslateLoopAsync), CancellationToken.None),
        ];

        _source = source;
        _source.SamplesAvailable += OnSamples;
        _source.Failed += OnSourceFailed;
        await _source.StartAsync(ct).ConfigureAwait(false);
        Status?.Invoke("Listening…");
    }

    private void OnSamples(float[] samples) => _audio.Writer.TryWrite(samples);

    private void OnSourceFailed(string message) => Faulted?.Invoke("Audio capture stopped: " + message);

    private async Task Guard(Func<CancellationToken, Task> loop)
    {
        try { await loop(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Write($"Pipeline stopped: {ex}");
            Faulted?.Invoke(ex.Message);
        }
    }

    private async Task SegmentLoopAsync(CancellationToken ct)
    {
        const int Rate = ProcessAudioCapture.SampleRate;
        var completed = new List<Utterance>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var lastAudio = TimeSpan.Zero;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var received = false;
            while (_audio.Reader.TryRead(out var samples))
            {
                lock (_gate) _segmenter.Feed(samples, completed);
                received = true;
            }

            var now = clock.Elapsed;
            if (received) lastAudio = now;
            else if (now - lastAudio > TimeSpan.FromMilliseconds(200))
            {
                // Loopback delivers nothing while the app is silent, so supply the silence that ends a sentence.
                var quiet = new float[(int)((now - lastAudio).TotalSeconds * Rate)];
                lock (_gate)
                    if (_segmenter.InSpeech) _segmenter.Feed(quiet, completed);
                lastAudio = now;
            }

            if (completed.Count > 0)
            {
                lock (_gate)
                {
                    foreach (var utterance in completed) _finished.Enqueue(utterance);
                    while (_finished.Count > MaxBacklog)
                    {
                        var dropped = _finished.Dequeue();
                        Publish(Withdraw(dropped.Id));
                        Status?.Invoke("Running behind: skipped some speech. Try a smaller model.");
                    }
                }
                completed.Clear();
            }

            await Task.Delay(30, ct).ConfigureAwait(false);
        }
    }

    private async Task RecognizeLoopAsync(CancellationToken ct)
    {
        var lastPartial = DateTime.MinValue;
        var shownPartial = 0L;
        var requested = (Id: 0L, Text: "");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Utterance? final = null;
            float[]? partial = null;
            long partialId = 0;

            lock (_gate)
            {
                if (_finished.Count > 0) final = _finished.Dequeue();
                else if (_settings.LivePartials && _segmenter.InSpeech
                    && _segmenter.CurrentLength >= ProcessAudioCapture.SampleRate
                    && (DateTime.UtcNow - lastPartial).TotalSeconds >= _settings.LiveUpdateSeconds)
                {
                    partial = _segmenter.Snapshot();
                    partialId = _segmenter.CurrentId;
                }
            }

            try
            {
                if (final is not null)
                {
                    await RecognizeFinalAsync(final, shownPartial == final.Id, ct).ConfigureAwait(false);
                }
                else if (partial is not null)
                {
                    lastPartial = DateTime.UtcNow;
                    var result = await _asr!.TranscribeAsync(partial, _settings.SourceLanguage, false, ct).ConfigureAwait(false);
                    var text = TextFilters.Clean(result.Text, result.NoSpeechProbability, result.AverageLogProbability, Seconds(partial));
                    if (text.Length > 0)
                    {
                        shownPartial = partialId;
                        var translate = NeedsTranslation(result.Language);
                        var line = new SubtitleLine(partialId, _speakers?.Peek(partial) ?? 0, result.Language, text, "", true, translate, DateTime.Now);
                        Publish(line);

                        if (translate && requested != (partialId, text))
                        {
                            requested = (partialId, text);
                            if (_settings.Translation == TranslationMode.Llm)
                            {
                                _partialToTranslate.Writer.TryWrite(line);
                            }
                            else
                            {
                                var english = await _asr.TranscribeAsync(partial, _settings.SourceLanguage, true, ct).ConfigureAwait(false);
                                Publish(line with { Translation = Distinct(english.Text, text) });
                            }
                        }
                    }
                }
                else
                {
                    await Task.Delay(60, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // One slow or failed request is not fatal; a dead engine is.
                Log.Write($"Speech recognition request failed: {ex.Message}");
                Status?.Invoke("Speech engine did not answer.");
                await Task.Delay(1000, ct).ConfigureAwait(false);
                if (++_failures >= 5) throw new InvalidOperationException("The speech engine stopped responding. See the logs.");
            }
        }
    }

    private int _failures;

    private async Task RecognizeFinalAsync(Utterance utterance, bool hadPartial, CancellationToken ct)
    {
        var id = utterance.Id;
        var published = false;

        if (utterance.Samples.Length > 0)
        {
            var parts = _speakers?.SplitTurns(utterance.Samples) ?? [utterance.Samples];
            foreach (var samples in parts)
            {
                var result = await _asr!.TranscribeAsync(samples, _settings.SourceLanguage, false, ct).ConfigureAwait(false);
                _failures = 0;
                var text = TextFilters.Clean(result.Text, result.NoSpeechProbability, result.AverageLogProbability, Seconds(samples));
                if (text.Length == 0) continue;

                var speaker = _speakers?.Identify(samples) ?? 0;
                var line = new SubtitleLine(published ? _extraId++ : id, speaker, result.Language, text, "", false, false, DateTime.Now);
                published = true;

                if (!NeedsTranslation(result.Language))
                {
                    Publish(line);
                }
                else if (_settings.Translation == TranslationMode.WhisperToEnglish)
                {
                    Publish(line with { TranslationPending = true });
                    var english = await _asr.TranscribeAsync(samples, _settings.SourceLanguage, true, ct).ConfigureAwait(false);
                    Publish(line with { Translation = Distinct(english.Text, text), TranslationPending = false });
                }
                else
                {
                    line = line with { TranslationPending = true };
                    Publish(line);
                    _toTranslate.Writer.TryWrite(line);
                }
            }
        }

        if (!published && hadPartial) Publish(Withdraw(id));
    }

    private async Task TranslateLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Finished sentences first, otherwise the newest unfinished text.
            if (!_toTranslate.Reader.TryRead(out var line) && !_partialToTranslate.Reader.TryRead(out line))
            {
                await Task.Delay(30, ct).ConfigureAwait(false);
                continue;
            }
            // The sentence may have been finished and translated while its partial waited.
            if (line.IsPartial && !IsOpen(line.Id)) continue;

            var translation = "";
            try
            {
                translation = await _translator!.TranslateAsync(line.Original, _settings.TargetLanguage, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                Log.Write($"Translation request failed: {ex.Message}");
                Status?.Invoke("Translation engine did not answer.");
            }
            translation = Distinct(translation, line.Original);

            if (line.IsPartial) AttachTranslation(line.Id, translation);
            else Publish(line with { Translation = translation, TranslationPending = false });
        }
    }

    private bool NeedsTranslation(string language) =>
        _settings.Translation != TranslationMode.Off && (language.Length == 0 || language != _settings.TargetLanguage);

    private bool IsOpen(long id)
    {
        lock (_publishGate) return _open.ContainsKey(id);
    }

    /// <summary>Adds the translation of a partial to whatever the line says by now.</summary>
    private void AttachTranslation(long id, string translation)
    {
        lock (_publishGate)
            if (translation.Length > 0 && _open.TryGetValue(id, out var current))
                Publish(current with { Translation = translation });
    }

    /// <summary>Hides a "translation" that only repeats the original.</summary>
    private static string Distinct(string translation, string original) =>
        TextFilters.Normalize(translation) == TextFilters.Normalize(original) ? "" : translation.Trim();

    private static double Seconds(float[] samples) => samples.Length / (double)ProcessAudioCapture.SampleRate;

    private static SubtitleLine Withdraw(long id) => new(id, 0, "", "", "", false, false, DateTime.Now);

    private void Publish(SubtitleLine line)
    {
        // Both loops publish; the lock keeps the events in the order the state changed.
        lock (_publishGate)
        {
            // Keep the previous translation on screen until a newer one replaces it, so it does not flicker.
            if (line.TranslationPending && line.Translation.Length == 0 && _open.TryGetValue(line.Id, out var previous))
                line = line with { Translation = previous.Translation };

            if (line.TranslationPending) _open[line.Id] = line;
            else _open.Remove(line.Id);

            LineChanged?.Invoke(line);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        if (_source is not null)
        {
            _source.SamplesAvailable -= OnSamples;
            _source.Failed -= OnSourceFailed;
            await _source.DisposeAsync().ConfigureAwait(false);
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_workers).ConfigureAwait(false);
        _asr?.Dispose();
        _translator?.Dispose();
        _detector?.Dispose();
        _embedder?.Dispose();
        _stop.Dispose();
    }
}
