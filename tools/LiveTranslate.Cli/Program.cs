// Developer harness: exercises downloads and the pipeline without the UI.
//   apps                              list capturable apps
//   download <modelId> ...            download models ("required" = what the settings need)
//   wav <file.wav> [key=value ...]    run a WAV file through the pipeline in real time
//   capture <pid> <seconds> [k=v ...] run the pipeline on a process's audio
//   serve <clientIp> <seconds>        be the server for another PC
//   client <serverIp> <file.wav>      send a WAV file to a server
using System.Diagnostics;
using System.Text;
using LiveTranslate.Core;
using LiveTranslate.Core.Audio;
using System.Net;
using LiveTranslate.Core.Models;
using LiveTranslate.Core.Network;
using LiveTranslate.Core.Pipeline;
using NAudio.Wave;

Console.OutputEncoding = Encoding.UTF8;
var store = new ModelStore();
var settings = new Settings();

foreach (var pair in args.Where(a => a.Contains('=')))
{
    var (key, value) = (pair[..pair.IndexOf('=')], pair[(pair.IndexOf('=') + 1)..]);
    var property = typeof(Settings).GetProperty(key) ?? throw new ArgumentException($"No setting '{key}'.");
    property.SetValue(settings, property.PropertyType.IsEnum
        ? Enum.Parse(property.PropertyType, value, true)
        : Convert.ChangeType(value, property.PropertyType, System.Globalization.CultureInfo.InvariantCulture));
}
var words = args.Where(a => !a.Contains('=')).ToArray();

switch (words.FirstOrDefault())
{
    case "apps":
        foreach (var app in AudioApps.List()) Console.WriteLine($"{app.ProcessId,7}  {app.Display}");
        return 0;

    case "download":
        var models = words.Skip(1).SelectMany(id => id == "required"
            ? TranslationPipeline.RequiredModels(store, settings)
            : [store.Get(id)]).ToList();
        foreach (var model in models)
        {
            var last = 0L;
            await store.InstallAsync(model, new Progress<(double Fraction, string Status)>(p =>
            {
                if (Environment.TickCount64 - last < 3000) return;
                last = Environment.TickCount64;
                Console.WriteLine($"  {model.Id}: {p.Fraction:P0} {p.Status}");
            }), CancellationToken.None);
            Console.WriteLine($"{model.Id}: installed in {store.DirectoryOf(model)}");
        }
        return 0;

    case "wav":
        return await Run(new WavSource(words[1]), null);

    case "capture":
        return await Run(new ProcessAudioCapture(int.Parse(words[1])), TimeSpan.FromSeconds(int.Parse(words[2])));

    case "serve":
        var server = new RemoteServer(IPAddress.Parse(words[1]));
        return await Run(server, TimeSpan.FromSeconds(int.Parse(words[2])), server: server);

    case "client":
        return await Run(new WavSource(words[2]), null, new RemoteClient(words[1]));

    default:
        Console.WriteLine("Usage: apps | download <id|required> | wav <file> | capture <pid> <seconds> | serve <clientIp> <seconds> | client <serverIp> <file>  [Setting=value]");
        return 1;
}

async Task<int> Run(IAudioSource source, TimeSpan? duration, ISubtitleSession? session = null, RemoteServer? server = null)
{
    var clock = Stopwatch.StartNew();
    var failed = false;
    await using var pipeline = session ?? new TranslationPipeline(store, settings);
    if (server is not null)
    {
        pipeline.LineChanged += server.Send;
        pipeline.Status += server.SendStatus;
        server.Status += s => Console.WriteLine($"[{clock.Elapsed.TotalSeconds,6:0.00}] status: {s}");
    }
    pipeline.Status += s => Console.WriteLine($"[{clock.Elapsed.TotalSeconds,6:0.00}] status: {s}");
    pipeline.Faulted += s => { failed = true; Console.WriteLine("FAULT: " + s); };
    pipeline.LineChanged += l => Console.WriteLine(
        $"[{clock.Elapsed.TotalSeconds,6:0.00}] #{(l.Id >= 1L << 40 ? "x" : l.Id.ToString())} " +
        $"{(l.IsPartial ? "partial" : l.TranslationPending ? "heard  " : "final  ")} spk{l.Speaker} {l.Language,-3} {l.Original}" +
        (l.Translation.Length > 0 ? $"\n{"",29}=> {l.Translation}" : ""));

    await pipeline.StartAsync(source, CancellationToken.None);
    if (duration is { } d) await Task.Delay(d);
    else
    {
        await ((WavSource)source).Completed;
        await Task.Delay(TimeSpan.FromSeconds(5));
    }
    return failed ? 1 : 0;
}

/// <summary>Plays a WAV file into the pipeline at real-time speed.</summary>
sealed class WavSource(string path) : IAudioSource
{
    private readonly TaskCompletionSource _done = new();
    private readonly CancellationTokenSource _stop = new();

    public event Action<float[]>? SamplesAvailable;
    public event Action<string>? Failed;

    public Task Completed => _done.Task;

    public Task StartAsync(CancellationToken ct)
    {
        var samples = Read(path);
        _ = Task.Run(async () =>
        {
            try
            {
                var clock = Stopwatch.StartNew();
                for (var i = 0; i < samples.Length && !_stop.IsCancellationRequested; i += 1600)
                {
                    SamplesAvailable?.Invoke(samples[i..Math.Min(i + 1600, samples.Length)]);
                    var due = TimeSpan.FromSeconds((i + 1600) / 16000.0) - clock.Elapsed;
                    if (due > TimeSpan.Zero) await Task.Delay(due);
                }
                _done.TrySetResult();
            }
            catch (Exception ex)
            {
                Failed?.Invoke(ex.Message);
                _done.TrySetException(ex);
            }
        }, ct);
        return Task.CompletedTask;
    }

    /// <summary>Any PCM/float WAV, downmixed and linearly resampled to 16 kHz.</summary>
    public static float[] Read(string path)
    {
        using var reader = new WaveFileReader(path);
        var format = reader.WaveFormat;
        var bytes = new byte[reader.Length];
        reader.ReadExactly(bytes);
        var width = format.BitsPerSample / 8;
        var frames = bytes.Length / (width * format.Channels);
        var mono = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            var sum = 0f;
            for (var c = 0; c < format.Channels; c++)
            {
                var at = (f * format.Channels + c) * width;
                sum += width == 2 ? BitConverter.ToInt16(bytes, at) / 32768f : BitConverter.ToSingle(bytes, at);
            }
            mono[f] = sum / format.Channels;
        }
        if (format.SampleRate == 16000) return mono;
        var result = new float[(long)frames * 16000 / format.SampleRate];
        for (var i = 0; i < result.Length; i++)
        {
            var position = (double)i * format.SampleRate / 16000;
            var a = (int)position;
            var b = Math.Min(a + 1, frames - 1);
            result[i] = (float)(mono[a] + (mono[b] - mono[a]) * (position - a));
        }
        return result;
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        return ValueTask.CompletedTask;
    }
}
