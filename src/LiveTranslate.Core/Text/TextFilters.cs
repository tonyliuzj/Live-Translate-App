using System.Text.RegularExpressions;

namespace LiveTranslate.Core.Text;

public static partial class TextFilters
{
    // Phrases Whisper tends to invent from music, noise or silence.
    private static readonly string[] Inventions =
    [
        "thank you", "thank you very much", "thanks for watching", "thank you for watching", "you", "bye",
        "please subscribe", "subtitles by the amara org community",
        "ご視聴ありがとうございました", "ご清聴ありがとうございました", "チャンネル登録お願いします",
        "字幕由amara org社区提供", "请不吝点赞订阅转发打赏支持明镜与点点栏目", "謝謝觀看", "谢谢观看", "감사합니다", "시청해주셔서 감사합니다",
    ];

    /// <summary>Returns the cleaned text, or "" when it is probably not speech.</summary>
    public static string Clean(string text, double noSpeechProbability, double averageLogProbability, double seconds)
    {
        text = Annotation().Replace(text, " ");
        text = Repeat().Replace(text, "$1$1");
        text = Spaces().Replace(text, " ").Trim();

        if (!text.Any(char.IsLetterOrDigit)) return "";
        if (noSpeechProbability > 0.6 && averageLogProbability < -0.8) return "";

        var bare = Normalize(text);
        var doubtful = noSpeechProbability > 0.3 || averageLogProbability < -0.6 || seconds < 1.0;
        if (doubtful && Inventions.Contains(bare)) return "";
        return text;
    }

    public static string Normalize(string text) =>
        Spaces().Replace(new string([.. text.ToLowerInvariant().Select(c => char.IsPunctuation(c) || char.IsSymbol(c) ? ' ' : c)]), " ").Trim();

    /// <summary>For models that only know Chinese, Japanese, Korean, Cantonese and English.</summary>
    public static string GuessCjkOrEnglish(string text)
    {
        if (text.Any(c => c is >= '぀' and <= 'ヿ')) return "ja";
        if (text.Any(c => c is >= '가' and <= '힣')) return "ko";
        if (text.Any(c => c is >= '一' and <= '鿿')) return "zh";
        return text.Any(char.IsAsciiLetter) ? "en" : "";
    }

    /// <summary>[Music], (applause), ♪ and the like.</summary>
    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)|（[^）]*）|【[^】]*】|\*[^*]+\*|[♪♫]")]
    private static partial Regex Annotation();

    /// <summary>A word or phrase looped four or more times.</summary>
    [GeneratedRegex(@"(.{2,30}?)\1{3,}")]
    private static partial Regex Repeat();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
