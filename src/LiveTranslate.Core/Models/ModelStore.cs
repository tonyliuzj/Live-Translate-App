using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

namespace LiveTranslate.Core.Models;

public sealed class ModelStore
{
    private const string Marker = ".complete";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ModelInfo> _models = new(StringComparer.OrdinalIgnoreCase);

    public ModelStore()
    {
        foreach (var model in Catalog.BuiltIn) _models[model.Id] = model;
        foreach (var model in LoadCustom()) _models[model.Id] = model;
    }

    public IReadOnlyList<ModelInfo> All
    {
        get { lock (_gate) return [.. _models.Values]; }
    }

    public ModelInfo? Find(string id)
    {
        lock (_gate) return _models.GetValueOrDefault(id);
    }

    public ModelInfo Get(string id) => Find(id) ?? throw new InvalidOperationException($"Unknown model '{id}'.");

    public string DirectoryOf(ModelInfo model) =>
        Path.Combine(AppPaths.Models, string.Concat(model.Id.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')));

    public bool IsInstalled(ModelInfo model) => File.Exists(Path.Combine(DirectoryOf(model), Marker));

    /// <summary>Returns the first file matching the pattern anywhere inside the model's folder.</summary>
    public string FindFile(ModelInfo model, string pattern) =>
        Directory.EnumerateFiles(DirectoryOf(model), pattern, SearchOption.AllDirectories)
            .OrderBy(f => f.Length).FirstOrDefault()
        ?? throw new FileNotFoundException($"{model.Name}: '{pattern}' is missing. Delete the model and download it again.");

    public async Task InstallAsync(ModelInfo model, IProgress<(double Fraction, string Status)>? progress, CancellationToken ct)
    {
        if (IsInstalled(model)) return;
        var dir = DirectoryOf(model);
        Directory.CreateDirectory(dir);

        for (var i = 0; i < model.Files.Count; i++)
        {
            var file = model.Files[i];
            var path = Path.Combine(dir, file.Name);
            var index = i;
            if (!File.Exists(path))
            {
                var download = new SyncProgress<(long Done, long Total)>(p =>
                {
                    var part = p.Total > 0 ? (double)p.Done / p.Total : 0;
                    progress?.Report(((index + part) / model.Files.Count, $"Downloading {p.Done / 1_048_576} MB"));
                });
                await Downloader.DownloadAsync(file.Url, path, download, ct).ConfigureAwait(false);
            }

            if (file.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(((index + 1.0) / model.Files.Count, "Extracting"));
                await Task.Run(() => ZipFile.ExtractToDirectory(path, dir, overwriteFiles: true), ct).ConfigureAwait(false);
                File.Delete(path);
            }
            else if (file.Name.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(((index + 1.0) / model.Files.Count, "Extracting"));
                await ExtractTarAsync(path, dir, ct).ConfigureAwait(false);
                File.Delete(path);
            }
        }

        await File.WriteAllTextAsync(Path.Combine(dir, Marker), DateTime.UtcNow.ToString("O"), ct).ConfigureAwait(false);
        progress?.Report((1, "Installed"));
    }

    public void Delete(ModelInfo model)
    {
        var dir = DirectoryOf(model);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    /// <summary>Windows ships bsdtar, which handles bzip2.</summary>
    private static async Task ExtractTarAsync(string archive, string destination, CancellationToken ct)
    {
        var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
        var info = new ProcessStartInfo(tar) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true };
        info.ArgumentList.Add("-xf");
        info.ArgumentList.Add(archive);
        info.ArgumentList.Add("-C");
        info.ArgumentList.Add(destination);
        using var process = Process.Start(info) ?? throw new IOException("Could not start tar.exe.");
        var error = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
        if (process.ExitCode != 0) throw new IOException($"Extraction failed: {await error.ConfigureAwait(false)}");
    }

    /// <summary>Adds any GGUF translation model or ggml Whisper model by URL.</summary>
    public ModelInfo AddCustom(ModelKind kind, string url, long sizeMb = 0)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Enter a full https:// download link.");

        // Turn a Hugging Face "view file" link into a download link.
        var link = uri.Host == "huggingface.co" ? uri.GetLeftPart(UriPartial.Path).Replace("/blob/", "/resolve/") : uri.AbsoluteUri;
        var name = Uri.UnescapeDataString(new Uri(link).Segments[^1]);

        var expected = kind switch
        {
            ModelKind.Translator => ".gguf",
            ModelKind.Speech => ".bin",
            _ => throw new ArgumentException("Only translation and Whisper models can be added."),
        };
        if (!name.EndsWith(expected, StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException($"The link must point to a {expected} file.");

        var model = new ModelInfo
        {
            Id = $"custom-{kind}:{name}".ToLowerInvariant(),
            Kind = kind,
            Name = Path.GetFileNameWithoutExtension(name),
            Description = "Added by you.",
            SizeMb = sizeMb,
            Backend = kind == ModelKind.Speech ? SpeechBackend.WhisperCpp : SpeechBackend.None,
            Prompt = name.Contains("hy-mt", StringComparison.OrdinalIgnoreCase) || name.Contains("hunyuan-mt", StringComparison.OrdinalIgnoreCase)
                ? PromptStyle.HunyuanMt : PromptStyle.Generic,
            Files = [new ModelFile(link, name)],
            IsCustom = true,
        };
        lock (_gate)
        {
            _models[model.Id] = model;
            SaveCustom();
        }
        return model;
    }

    public void RemoveCustom(ModelInfo model)
    {
        if (!model.IsCustom) return;
        Delete(model);
        lock (_gate)
        {
            _models.Remove(model.Id);
            SaveCustom();
        }
    }

    /// <summary>Adds Whisper models published after this build.</summary>
    public async Task<int> RefreshWhisperListAsync(CancellationToken ct)
    {
        var added = 0;
        foreach (var file in await HuggingFace.FilesAsync(Catalog.WhisperRepo, ct).ConfigureAwait(false))
        {
            if (!file.Path.StartsWith("ggml-") || !file.Path.EndsWith(".bin")) continue;
            var model = Catalog.Whisper(file.Path["ggml-".Length..^".bin".Length], file.Size / 1_048_576);
            lock (_gate)
                if (_models.TryAdd(model.Id, model)) added++;
        }
        return added;
    }

    private static List<ModelInfo> LoadCustom()
    {
        try
        {
            if (File.Exists(AppPaths.CustomModelsFile))
                return JsonSerializer.Deserialize<List<ModelInfo>>(File.ReadAllText(AppPaths.CustomModelsFile)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException) { Log.Write($"Custom model list unreadable: {ex.Message}"); }
        return [];
    }

    private void SaveCustom() =>
        File.WriteAllText(AppPaths.CustomModelsFile, JsonSerializer.Serialize(_models.Values.Where(m => m.IsCustom).ToList()));

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
