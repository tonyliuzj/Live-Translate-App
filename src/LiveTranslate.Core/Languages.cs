namespace LiveTranslate.Core;

public sealed record Language(string Code, string Name)
{
    public override string ToString() => Name;
}

public static class Languages
{
    private static readonly (string Code, string Name)[] Table =
    [
        ("en", "English"), ("zh", "Chinese"), ("ja", "Japanese"), ("ko", "Korean"), ("es", "Spanish"),
        ("fr", "French"), ("de", "German"), ("ru", "Russian"), ("pt", "Portuguese"), ("it", "Italian"),
        ("af", "Afrikaans"), ("am", "Amharic"), ("ar", "Arabic"), ("as", "Assamese"), ("az", "Azerbaijani"),
        ("ba", "Bashkir"), ("be", "Belarusian"), ("bg", "Bulgarian"), ("bn", "Bengali"), ("bo", "Tibetan"),
        ("br", "Breton"), ("bs", "Bosnian"), ("ca", "Catalan"), ("cs", "Czech"), ("cy", "Welsh"),
        ("da", "Danish"), ("el", "Greek"), ("et", "Estonian"), ("eu", "Basque"), ("fa", "Persian"),
        ("fi", "Finnish"), ("fo", "Faroese"), ("gl", "Galician"), ("gu", "Gujarati"), ("ha", "Hausa"),
        ("haw", "Hawaiian"), ("he", "Hebrew"), ("hi", "Hindi"), ("hr", "Croatian"), ("ht", "Haitian Creole"),
        ("hu", "Hungarian"), ("hy", "Armenian"), ("id", "Indonesian"), ("is", "Icelandic"), ("jw", "Javanese"),
        ("ka", "Georgian"), ("kk", "Kazakh"), ("km", "Khmer"), ("kn", "Kannada"), ("la", "Latin"),
        ("lb", "Luxembourgish"), ("ln", "Lingala"), ("lo", "Lao"), ("lt", "Lithuanian"), ("lv", "Latvian"),
        ("mg", "Malagasy"), ("mi", "Maori"), ("mk", "Macedonian"), ("ml", "Malayalam"), ("mn", "Mongolian"),
        ("mr", "Marathi"), ("ms", "Malay"), ("mt", "Maltese"), ("my", "Burmese"), ("ne", "Nepali"),
        ("nl", "Dutch"), ("nn", "Norwegian Nynorsk"), ("no", "Norwegian"), ("oc", "Occitan"), ("pa", "Punjabi"),
        ("pl", "Polish"), ("ps", "Pashto"), ("ro", "Romanian"), ("sa", "Sanskrit"), ("sd", "Sindhi"),
        ("si", "Sinhala"), ("sk", "Slovak"), ("sl", "Slovenian"), ("sn", "Shona"), ("so", "Somali"),
        ("sq", "Albanian"), ("sr", "Serbian"), ("su", "Sundanese"), ("sv", "Swedish"), ("sw", "Swahili"),
        ("ta", "Tamil"), ("te", "Telugu"), ("tg", "Tajik"), ("th", "Thai"), ("tk", "Turkmen"),
        ("tl", "Filipino"), ("tr", "Turkish"), ("tt", "Tatar"), ("uk", "Ukrainian"), ("ur", "Urdu"),
        ("uz", "Uzbek"), ("vi", "Vietnamese"), ("yi", "Yiddish"), ("yo", "Yoruba"), ("yue", "Cantonese"),
    ];

    public static IReadOnlyList<Language> All { get; } = [.. Table.Select(t => new Language(t.Code, t.Name))];

    public static IReadOnlyList<Language> Sources { get; } = [new Language("auto", "Auto detect"), .. All];

    public static string NameOf(string code) =>
        All.FirstOrDefault(l => l.Code.Equals(code, StringComparison.OrdinalIgnoreCase))?.Name ?? code;

    /// <summary>Whisper reports either a code ("ja") or a full name ("japanese").</summary>
    public static string CodeOf(string codeOrName)
    {
        if (string.IsNullOrWhiteSpace(codeOrName)) return "";
        var match = All.FirstOrDefault(l =>
            l.Code.Equals(codeOrName, StringComparison.OrdinalIgnoreCase) ||
            l.Name.Equals(codeOrName, StringComparison.OrdinalIgnoreCase));
        return match?.Code ?? codeOrName.ToLowerInvariant();
    }
}
