namespace LiveTranslate.Core.Speech;

/// <summary>
/// Online speaker labelling: each utterance's voice embedding is matched against the voices heard so
/// far. Speaker numbers start at 1; 0 means "not sure".
/// </summary>
public sealed class SpeakerTracker(Func<float[], float[]> embed, double threshold = 0.45, int maxSpeakers = 8)
{
    private const int Rate = 16000;

    private readonly List<float[]> _sums = [];
    private int _last;

    public int Count => _sums.Count;

    public int Identify(float[] samples)
    {
        var seconds = samples.Length / (double)Rate;
        if (seconds < 0.6) return _last;

        var voice = Normalize(embed(samples));
        var (best, score) = Best(voice);

        if (best >= 0 && score >= threshold)
        {
            // Longer utterances say more about a voice, so they weigh more.
            Add(_sums[best], voice, (float)Math.Min(seconds, 6));
            return _last = best + 1;
        }

        // Short clips give noisy embeddings; only a longer one may introduce a new voice.
        if (_sums.Count < maxSpeakers && (seconds >= 1.5 || _sums.Count == 0))
        {
            var sum = new float[voice.Length];
            Add(sum, voice, (float)Math.Min(seconds, 6));
            _sums.Add(sum);
            return _last = _sums.Count;
        }

        return best >= 0 && score >= threshold * 0.6 ? _last = best + 1 : 0;
    }

    /// <summary>Like <see cref="Identify"/> but without learning; used for unfinished utterances.</summary>
    public int Peek(float[] samples)
    {
        if (_sums.Count == 0 || samples.Length < Rate) return 0;
        var (best, score) = Best(Normalize(embed(samples)));
        return score >= threshold ? best + 1 : 0;
    }

    /// <summary>
    /// Splits an utterance where one person takes over from another without a real pause.
    /// Only short dips in volume are considered, which keeps the cost to a few embeddings.
    /// </summary>
    public IReadOnlyList<float[]> SplitTurns(float[] samples, int depth = 0)
    {
        const int MinPart = Rate * 6 / 5;
        if (depth >= 2 || samples.Length < MinPart * 2) return [samples];

        var worst = double.MaxValue;
        var cut = 0;
        foreach (var point in Dips(samples, MinPart))
        {
            var left = Normalize(embed(samples[Math.Max(0, point - Rate * 3)..point]));
            var right = Normalize(embed(samples[point..Math.Min(samples.Length, point + Rate * 3)]));
            var similarity = Dot(left, right);
            if (similarity < worst)
            {
                worst = similarity;
                cut = point;
            }
        }

        if (cut == 0 || worst >= threshold * 0.6) return [samples];
        return [.. SplitTurns(samples[..cut], depth + 1), .. SplitTurns(samples[cut..], depth + 1)];
    }

    /// <summary>Up to four of the quietest points, at least half a second apart.</summary>
    private static IEnumerable<int> Dips(float[] samples, int margin)
    {
        const int Frame = Rate / 20;
        var frames = new List<(double Energy, int Centre)>();
        for (var start = margin; start + Frame <= samples.Length - margin; start += Frame)
        {
            double energy = 0;
            for (var i = start; i < start + Frame; i++) energy += samples[i] * samples[i];
            frames.Add((energy, start + Frame / 2));
        }
        if (frames.Count == 0) return [];

        var typical = frames.Select(f => f.Energy).Order().ElementAt(frames.Count / 2);
        var picked = new List<int>();
        foreach (var (energy, centre) in frames.OrderBy(f => f.Energy))
        {
            if (energy > typical * 0.25 || picked.Count == 4) break;
            if (picked.All(p => Math.Abs(p - centre) >= Rate / 2)) picked.Add(centre);
        }
        return picked;
    }

    private (int Index, double Score) Best(float[] voice)
    {
        var best = -1;
        var score = double.MinValue;
        for (var i = 0; i < _sums.Count; i++)
        {
            var s = Dot(voice, Normalize(_sums[i]));
            if (s > score)
            {
                score = s;
                best = i;
            }
        }
        return (best, score);
    }

    private static void Add(float[] sum, float[] voice, float weight)
    {
        for (var i = 0; i < sum.Length; i++) sum[i] += voice[i] * weight;
    }

    private static float[] Normalize(float[] v)
    {
        double norm = 0;
        foreach (var x in v) norm += x * x;
        var scale = norm > 0 ? (float)(1 / Math.Sqrt(norm)) : 0;
        var result = new float[v.Length];
        for (var i = 0; i < v.Length; i++) result[i] = v[i] * scale;
        return result;
    }

    private static double Dot(float[] a, float[] b)
    {
        double sum = 0;
        for (var i = 0; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }
}
