namespace LiveTranslate.Core.Speech;

public sealed record Utterance(long Id, float[] Samples);

/// <summary>
/// Turns a 16 kHz stream into utterances. Voice detection is injected per window; this class decides
/// where an utterance starts, when a pause ends it, and where to cut one that runs too long.
/// Not thread safe.
/// </summary>
public sealed class SpeechSegmenter(Func<float[], bool> isSpeech, double pauseSeconds = 0.5, double maxSeconds = 12)
{
    public const int Window = 512;
    private const int Rate = 16000;
    private const int PreRoll = Rate * 2 / 5;
    private const int TailKept = Rate / 5;
    private const int MinSpeech = Rate / 4;

    private readonly float[] _window = new float[Window];
    private readonly Queue<float[]> _preRoll = new();
    private readonly List<float> _current = [];
    private int _filled;
    private int _speechSamples;
    private int _silenceSamples;
    private long _nextId = 1;

    public bool InSpeech { get; private set; }

    public long CurrentId => _nextId;

    public int CurrentLength => _current.Count;

    public float[] Snapshot() => [.. _current];

    public void Feed(ReadOnlySpan<float> samples, List<Utterance> completed)
    {
        while (samples.Length > 0)
        {
            var take = Math.Min(Window - _filled, samples.Length);
            samples[..take].CopyTo(_window.AsSpan(_filled));
            samples = samples[take..];
            _filled += take;
            if (_filled < Window) return;
            _filled = 0;
            Process((float[])_window.Clone(), completed);
        }
    }

    private void Process(float[] window, List<Utterance> completed)
    {
        var speech = isSpeech(window);

        if (!InSpeech)
        {
            _preRoll.Enqueue(window);
            while (_preRoll.Count * Window > PreRoll) _preRoll.Dequeue();
            if (!speech) return;

            InSpeech = true;
            foreach (var w in _preRoll) _current.AddRange(w);
            _preRoll.Clear();
            _speechSamples = Window;
            _silenceSamples = 0;
            return;
        }

        _current.AddRange(window);
        if (speech)
        {
            _speechSamples += Window;
            _silenceSamples = 0;
        }
        else
        {
            _silenceSamples += Window;
        }

        // Long monologues are cut at much shorter pauses so subtitles keep coming.
        var pause = _current.Count > maxSeconds * Rate * 0.6 ? pauseSeconds * 0.4 : pauseSeconds;
        if (_silenceSamples >= pause * Rate)
            Complete(completed);
        else if (_current.Count >= maxSeconds * Rate)
            CutLong(completed);
    }

    private void Complete(List<Utterance> completed)
    {
        if (_speechSamples >= MinSpeech)
        {
            var keep = _current.Count - Math.Max(0, _silenceSamples - TailKept);
            completed.Add(new Utterance(_nextId, [.. _current.Take(keep)]));
        }
        else
        {
            // Too short to be a word. An empty utterance withdraws any partial subtitle already shown.
            completed.Add(new Utterance(_nextId, []));
        }
        _nextId++;
        Reset();
    }

    private void CutLong(List<Utterance> completed)
    {
        var samples = _current.ToArray();
        var cut = QuietestPoint(samples, samples.Length - Rate * 3, samples.Length - Window);
        completed.Add(new Utterance(_nextId++, samples[..cut]));
        _current.Clear();
        _current.AddRange(samples.AsSpan(cut));
        _speechSamples = _current.Count;
        _silenceSamples = 0;
    }

    private void Reset()
    {
        InSpeech = false;
        _current.Clear();
        _speechSamples = 0;
        _silenceSamples = 0;
    }

    /// <summary>Centre of the lowest-energy 100 ms within the range.</summary>
    public static int QuietestPoint(ReadOnlySpan<float> samples, int from, int to)
    {
        const int Frame = Rate / 10;
        from = Math.Max(0, from);
        to = Math.Min(samples.Length, to);
        var best = (from + to) / 2;
        var bestEnergy = double.MaxValue;
        for (var start = from; start + Frame <= to; start += Frame / 2)
        {
            double energy = 0;
            foreach (var s in samples.Slice(start, Frame)) energy += s * s;
            if (energy < bestEnergy)
            {
                bestEnergy = energy;
                best = start + Frame / 2;
            }
        }
        return best;
    }
}
