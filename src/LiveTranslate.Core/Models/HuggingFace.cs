using System.Text.Json;

namespace LiveTranslate.Core.Models;

public sealed record HfFile(string Path, long Size);

public static class HuggingFace
{
    /// <summary>Public, ungated repositories that contain GGUF files, most downloaded first.</summary>
    public static async Task<IReadOnlyList<string>> SearchGgufAsync(string query, CancellationToken ct)
    {
        var url = $"https://huggingface.co/api/models?search={Uri.EscapeDataString(query)}&filter=gguf&sort=downloads&direction=-1&limit=30";
        using var doc = JsonDocument.Parse(await Downloader.Http.GetStringAsync(url, ct).ConfigureAwait(false));
        return [.. doc.RootElement.EnumerateArray()
            .Where(m => !m.TryGetProperty("gated", out var g) || g.ValueKind == JsonValueKind.False)
            .Select(m => m.GetProperty("id").GetString()!)];
    }

    public static async Task<IReadOnlyList<HfFile>> FilesAsync(string repo, CancellationToken ct)
    {
        var url = $"https://huggingface.co/api/models/{repo}/tree/main";
        using var doc = JsonDocument.Parse(await Downloader.Http.GetStringAsync(url, ct).ConfigureAwait(false));
        return [.. doc.RootElement.EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "file")
            .Select(e => new HfFile(e.GetProperty("path").GetString()!, e.GetProperty("size").GetInt64()))];
    }

    public static string DownloadUrl(string repo, string path) => $"https://huggingface.co/{repo}/resolve/main/{path}";
}
