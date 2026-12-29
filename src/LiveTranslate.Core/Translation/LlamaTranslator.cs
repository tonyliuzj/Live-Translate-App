using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiveTranslate.Core.Engines;
using LiveTranslate.Core.Models;

namespace LiveTranslate.Core.Translation;

public sealed partial class LlamaTranslator : IDisposable
{
    private readonly ServerProcess _server;
    private readonly HttpClient _http;
    private readonly PromptStyle _style;

    private LlamaTranslator(ServerProcess server, string key, PromptStyle style)
    {
        _server = server;
        _style = style;
        _http = new HttpClient { BaseAddress = server.BaseAddress, Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    public static async Task<LlamaTranslator> StartAsync(string serverExe, string modelPath, PromptStyle style, bool onCpu, CancellationToken ct)
    {
        // Keeps web pages open in a browser from using the local server.
        var key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

        List<string> args =
        [
            "-m", Path.GetFileName(modelPath), "-c", "2048", "-np", "1", "-t", "4",
            "--no-ui", "--reasoning", "off", "--cache-ram", "0",
        ];
        args.AddRange(onCpu ? ["-ngl", "0", "--device", "none"] : ["-ngl", "99"]);

        var server = await ServerProcess.StartAsync(serverExe, args, "llama-server", TimeSpan.FromMinutes(3), ct,
            new Dictionary<string, string> { ["LLAMA_API_KEY"] = key }, Path.GetDirectoryName(modelPath)).ConfigureAwait(false);
        return new LlamaTranslator(server, key, style);
    }

    public async Task<string> TranslateAsync(string text, string targetLanguage, CancellationToken ct)
    {
        var language = Languages.NameOf(targetLanguage);
        object[] messages = _style == PromptStyle.HunyuanMt
            ? [new { role = "user", content = $"Translate the following text into {language}. Note that you should only output the translated result without any additional explanation:\n\n{text}" }]
            :
            [
                new { role = "system", content = $"You translate live subtitles into {language}. Reply with the translation only, without notes or quotes. If the text is already {language}, repeat it unchanged." },
                new { role = "user", content = text },
            ];

        var body = new
        {
            messages,
            temperature = 0.1,
            top_p = 0.9,
            // Caps a runaway generation without clipping real translations.
            max_tokens = Math.Clamp(text.Length * 3 + 32, 64, 512),
        };

        using var response = await _http.PostAsJsonAsync("v1/chat/completions", body, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var reply = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        return Tidy(reply);
    }

    internal static string Tidy(string reply) =>
        Spaces().Replace(Thinking().Replace(reply, ""), " ").Trim();

    [GeneratedRegex(@"<think>[\s\S]*?(</think>|$)")]
    private static partial Regex Thinking();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public void Dispose()
    {
        _http.Dispose();
        _server.Dispose();
    }
}
