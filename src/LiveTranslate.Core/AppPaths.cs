namespace LiveTranslate.Core;

/// <summary>
/// Downloaded models and settings live outside the install folder
/// (%LOCALAPPDATA%\LiveTranslate), which the updater replaces on every update.
/// </summary>
public static class AppPaths
{
    public static string Data { get; } = CreateDir(
        Environment.GetEnvironmentVariable("LIVETRANSLATE_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiveTranslateData"));

    public static string Models => CreateDir(Path.Combine(Data, "models"));
    public static string Logs => CreateDir(Path.Combine(Data, "logs"));
    public static string SettingsFile => Path.Combine(Data, "settings.json");
    public static string CustomModelsFile => Path.Combine(Data, "custom-models.json");

    private static string CreateDir(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }
}
