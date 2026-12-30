using LiveTranslate.Core;
using LiveTranslate.Core.Asr;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Models;
using LiveTranslate.Core.Network;
using LiveTranslate.Core.Pipeline;
using LiveTranslate.Core.Speech;
using LiveTranslate.Core.Text;

namespace LiveTranslate.Tests;

public class SegmenterTests
{
    private const int Rate = 16000;

    // Stand-in voice detector: anything loud is speech.
    private static SpeechSegmenter Create(double maxSeconds = 12) => new(w => w.Max() > 0.1f, 0.5, maxSeconds);

    private static float[] Tone(double seconds, float level) => [.. Enumerable.Repeat(level, (int)(seconds * Rate))];

    [Fact]
    public void Pause_ends_an_utterance_and_keeps_the_lead_in()
    {
        var segmenter = Create();
        var done = new List<Utterance>();

        segmenter.Feed(Tone(1, 0), done);
        segmenter.Feed(Tone(2, 0.5f), done);
        Assert.True(segmenter.InSpeech);
        segmenter.Feed(Tone(1, 0), done);

        var utterance = Assert.Single(done);
        Assert.InRange(utterance.Samples.Length / (double)Rate, 2.4, 2.9);
        Assert.False(segmenter.InSpeech);
    }

    [Fact]
    public void Long_speech_is_cut_without_losing_audio()
    {
        var segmenter = Create(maxSeconds: 5);
        var done = new List<Utterance>();

        segmenter.Feed(Tone(12, 0.5f), done);

        Assert.True(done.Count >= 2);
        var total = done.Sum(u => u.Samples.Length) + segmenter.CurrentLength;
        Assert.InRange(total, 12 * Rate - SpeechSegmenter.Window, 12 * Rate);
        Assert.Equal(done.Count, done.Select(u => u.Id).Distinct().Count());
    }

    [Fact]
    public void A_click_is_reported_as_empty()
    {
        var segmenter = Create();
        var done = new List<Utterance>();

        segmenter.Feed(Tone(0.1, 0.5f), done);
        segmenter.Feed(Tone(1, 0), done);

        Assert.Empty(Assert.Single(done).Samples);
    }
}

public class SpeakerTrackerTests
{
    // The first sample says who is "speaking".
    private static float[] Embed(float[] samples) =>
        samples[0] switch { < 0.2f => [1, 0, 0], < 0.4f => [0, 1, 0], _ => [0, 0, 1] };

    private static float[] Voice(float id, double seconds = 2) => [.. Enumerable.Repeat(id, (int)(seconds * 16000))];

    [Fact]
    public void Returning_voices_keep_their_number()
    {
        var tracker = new SpeakerTracker(Embed);

        Assert.Equal(1, tracker.Identify(Voice(0.1f)));
        Assert.Equal(2, tracker.Identify(Voice(0.3f)));
        Assert.Equal(1, tracker.Identify(Voice(0.1f)));
        Assert.Equal(2, tracker.Peek(Voice(0.3f)));
        Assert.Equal(2, tracker.Count);
    }

    [Fact]
    public void Short_clips_do_not_invent_speakers()
    {
        var tracker = new SpeakerTracker(Embed);
        tracker.Identify(Voice(0.1f));

        Assert.Equal(0, tracker.Identify(Voice(0.3f, 0.8)));
        Assert.Equal(1, tracker.Count);
    }

    [Fact]
    public void Speaker_count_is_capped()
    {
        var tracker = new SpeakerTracker(Embed, maxSpeakers: 2);
        tracker.Identify(Voice(0.1f));
        tracker.Identify(Voice(0.3f));
        tracker.Identify(Voice(0.5f));

        Assert.Equal(2, tracker.Count);
    }
}

public class TextTests
{
    [Theory]
    [InlineData("[Music]")]
    [InlineData("♪♪")]
    [InlineData("(applause)")]
    [InlineData("...")]
    public void Sound_descriptions_are_dropped(string text) => Assert.Equal("", TextFilters.Clean(text, 0, 0, 3));

    [Fact]
    public void Stock_phrases_are_dropped_only_when_doubtful()
    {
        Assert.Equal("", TextFilters.Clean("Thank you.", 0.5, -0.9, 2));
        Assert.Equal("Thank you.", TextFilters.Clean("Thank you.", 0.01, -0.1, 2));
    }

    [Fact]
    public void Loops_are_collapsed() =>
        Assert.Equal("はいはい", TextFilters.Clean("はいはいはいはいはいはい", 0, 0, 3));

    [Theory]
    [InlineData("こんにちは", "ja")]
    [InlineData("안녕하세요", "ko")]
    [InlineData("你好", "zh")]
    [InlineData("hello", "en")]
    public void Script_identifies_the_language(string text, string expected) =>
        Assert.Equal(expected, TextFilters.GuessCjkOrEnglish(text));

    [Fact]
    public void Whisper_response_is_parsed()
    {
        var result = WhisperEngine.Parse(
            """{"language":"japanese","text":" こんにちは\n 世界","segments":[{"no_speech_prob":0.2,"avg_logprob":-0.5}]}""");

        Assert.Equal("ja", result.Language);
        Assert.Equal("こんにちは 世界", result.Text);
        Assert.Equal(0.2, result.NoSpeechProbability, 3);
    }
}

public class CatalogTests
{
    [Fact]
    public void Ids_are_unique_and_downloads_use_https()
    {
        Assert.Equal(Catalog.BuiltIn.Count, Catalog.BuiltIn.Select(m => m.Id).Distinct().Count());
        Assert.All(Catalog.BuiltIn.SelectMany(m => m.Files), f => Assert.StartsWith("https://", f.Url));
    }

    [Fact]
    public void Default_settings_name_models_that_exist()
    {
        var settings = new Settings();
        foreach (var id in new[] { settings.AsrModelId, settings.TranslatorModelId, settings.SpeakerModelId })
            Assert.Contains(Catalog.BuiltIn, m => m.Id == id);
    }

    [Fact]
    public void Wav_has_a_44_byte_header_and_16_bit_samples()
    {
        var bytes = Wav.Encode([0f, 1f, -1f]);

        Assert.Equal(50, bytes.Length);
        Assert.Equal(short.MaxValue, BitConverter.ToInt16(bytes, 46));
    }
}

public class RemoteTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private sealed class FakeSource : IAudioSource
    {
        public event Action<float[]>? SamplesAvailable;
        public event Action<string>? Failed { add { } remove { } }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public void Say(params float[] samples) => SamplesAvailable?.Invoke(samples);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static TaskCompletionSource<T> Expect<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Sound_goes_to_the_server_and_subtitles_come_back()
    {
        await using var server = new RemoteServer(System.Net.IPAddress.Loopback, 0);
        var heard = Expect<float[]>();
        server.SamplesAvailable += s => heard.TrySetResult(s);
        await server.StartAsync(default);
        Assert.False(server.IsConnected);

        var microphone = new FakeSource();
        await using var client = new RemoteClient("127.0.0.1", server.Port);
        var shown = Expect<SubtitleLine>();
        var lost = Expect<string>();
        client.LineChanged += l => shown.TrySetResult(l);
        client.Faulted += m => lost.TrySetResult(m);
        await client.StartAsync(microphone, default);

        microphone.Say(0f, 0.5f, -1f);
        var samples = await heard.Task.WaitAsync(Limit);
        Assert.Equal(3, samples.Length);
        Assert.Equal(0.5f, samples[1], 3);
        Assert.True(server.IsConnected);

        var line = new SubtitleLine(7, 2, "ja", "こんにちは", "Hello", false, false, DateTime.Now);
        server.Send(line);
        var received = await shown.Task.WaitAsync(Limit);
        Assert.Equal(line with { Time = received.Time }, received);

        await server.DisposeAsync();
        Assert.Contains("lost", await lost.Task.WaitAsync(Limit));
    }

    [Fact]
    public async Task Another_address_is_refused()
    {
        await using var server = new RemoteServer(System.Net.IPAddress.Parse("127.0.0.2"), 0);
        await server.StartAsync(default);
        await using var client = new RemoteClient("127.0.0.1", server.Port);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartAsync(new FakeSource(), default));
        Assert.Contains("refused", error.Message);
    }
}
