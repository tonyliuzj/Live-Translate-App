using System.Text.Json;

namespace LiveTranslate.Core;

public enum TranslationMode
{
    /// <summary>Translate the transcript with a small local LLM (any target language).</summary>
    Llm,
    /// <summary>Let Whisper translate the audio itself (English only, no extra model).</summary>
    WhisperToEnglish,
    /// <summary>Transcribe only.</summary>
    Off,
}

public enum RunMode
{
    /// <summary>Capture, AI and subtitles on this PC.</summary>
    Local,
    /// <summary>Run the AI on sound sent by another PC.</summary>
    Server,
    /// <summary>Send this PC's sound to a server and show the subtitles.</summary>
    Client,
}

public sealed class Settings
{
    // Two PCs
    public RunMode Mode { get; set; } = RunMode.Local;
    /// <summary>The other PC: the server's address on a client, the client's address on a server.</summary>
    public string PeerAddress { get; set; } = "";

    // Models
    public string AsrModelId { get; set; } = "whisper:large-v3-turbo-q5_0";
    public string TranslatorModelId { get; set; } = "mt:hy-mt3-1.8b-q4";
    public string SpeakerModelId { get; set; } = "spk:wespeaker-resnet34";
    public TranslationMode Translation { get; set; } = TranslationMode.Llm;

    // Languages ("auto" = detect per utterance)
    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "en";

    // Audio source: executable name of the captured app, empty = all system audio
    public string SourceProcessName { get; set; } = "";

    // Performance
    public bool LivePartials { get; set; } = true;
    public double LiveUpdateSeconds { get; set; } = 0.5;
    public bool TranslatorOnCpu { get; set; }
    public bool SpeakerLabels { get; set; } = true;
    public int MaxSpeakers { get; set; } = 8;
    public double SpeakerThreshold { get; set; } = 0.45;
    public double PauseSeconds { get; set; } = 0.5;
    public double VadThreshold { get; set; } = 0.5;

    // Overlay
    public string MonitorDevice { get; set; } = "";
    public bool ShowOverlay { get; set; } = true;
    public bool ShowOriginal { get; set; } = true;
    public bool ShowTranslation { get; set; } = true;
    public bool OverlayAtTop { get; set; }
    public double FontSize { get; set; } = 26;
    public double BackgroundOpacity { get; set; } = 0.65;
    public double OverlayWidthPercent { get; set; } = 70;
    public double OverlayMarginPercent { get; set; } = 6;
    public int MaxLines { get; set; } = 3;
    public double LineLifetimeSeconds { get; set; } = 8;

    // Updates
    public bool AutoCheckUpdates { get; set; } = true;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Settings Load(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new Settings();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            Log.Write($"Settings could not be read, using defaults: {ex.Message}");
        }
        return new Settings();
    }

    public void Save(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        try
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException ex) { Log.Write($"Settings could not be saved: {ex.Message}"); }
    }

    public Settings Clone() => (Settings)MemberwiseClone();
}
