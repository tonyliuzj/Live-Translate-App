namespace LiveTranslate.Core;

public static class Log
{
    private static readonly Lock Gate = new();
    private static readonly string File = Path.Combine(AppPaths.Logs, "app.log");

    static Log()
    {
        try
        {
            var info = new FileInfo(File);
            if (info.Exists && info.Length > 2_000_000) info.Delete();
        }
        catch (IOException) { }
    }

    public static void Write(string message)
    {
        lock (Gate)
        {
            try { System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}"); }
            catch (IOException) { }
        }
    }
}
