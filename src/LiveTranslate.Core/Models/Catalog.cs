namespace LiveTranslate.Core.Models;

public enum ModelKind { Engine, Vad, Speech, Translator, Speaker }

public enum SpeechBackend { None, WhisperCpp, SenseVoice, NemoTransducer, Qwen3 }

public enum PromptStyle { Generic, HunyuanMt }

public sealed record ModelFile(string Url, string Name);

public sealed record ModelInfo
{
    public required string Id { get; init; }
    public required ModelKind Kind { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public long SizeMb { get; init; }
    public required IReadOnlyList<ModelFile> Files { get; init; }
    public SpeechBackend Backend { get; init; }
    public PromptStyle Prompt { get; init; }
    public bool IsCustom { get; init; }
}

public static class Catalog
{
    // Engine builds are pinned. Bump them here and push; the app updates itself and fetches the new build.
    private const string WhisperRelease = "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/";
    private const string LlamaRelease = "https://github.com/ggml-org/llama.cpp/releases/download/b13805/";
    private const string Sherpa = "https://github.com/k2-fsa/sherpa-onnx/releases/download/";

    public const string WhisperEngineId = "engine:whisper-b5907-cuda12";
    public const string LlamaCuda13EngineId = "engine:llama-b13805-cuda13";
    public const string LlamaCuda12EngineId = "engine:llama-b13805-cuda12";
    public const string VadId = "vad:silero";

    public const string WhisperRepo = "ggerganov/whisper.cpp";

    private static string Hf(string repo, string file) => $"https://huggingface.co/{repo}/resolve/main/{file}";

    private static ModelFile File(string url) => new(url, url[(url.LastIndexOf('/') + 1)..]);

    public static IReadOnlyList<ModelInfo> Engines { get; } =
    [
        Engine(WhisperEngineId, "Speech engine (whisper.cpp, CUDA)", 701,
            WhisperRelease + "whisper-bin-win-cuda-12.4.0-x64.zip"),
        Engine(LlamaCuda13EngineId, "Translation engine (llama.cpp, CUDA 13)", 627,
            LlamaRelease + "llama-b13805-bin-win-cuda-13.5-x64.zip",
            LlamaRelease + "cudart-llama-bin-win-cuda-13.5-x64.zip"),
        Engine(LlamaCuda12EngineId, "Translation engine (llama.cpp, CUDA 12, older drivers)", 748,
            LlamaRelease + "llama-b13805-bin-win-cuda-12.4-x64.zip",
            LlamaRelease + "cudart-llama-bin-win-cuda-12.4-x64.zip"),
    ];

    private static ModelInfo Engine(string id, string name, long sizeMb, params string[] urls) => new()
    {
        Id = id, Kind = ModelKind.Engine, Name = name, SizeMb = sizeMb,
        Description = "GPU runtime, downloaded once.",
        Files = [.. urls.Select(File)],
    };

    /// <summary>Whisper models offered before (or without) the live list from Hugging Face.</summary>
    private static readonly (string Variant, long Mb)[] WhisperVariants =
    [
        ("large-v3-turbo-q5_0", 547), ("large-v3-turbo-q8_0", 834), ("large-v3-turbo", 1549),
        ("large-v3-q5_0", 1031), ("large-v3", 2952), ("large-v2-q5_0", 1031), ("large-v2-q8_0", 1579),
        ("large-v2", 2951), ("large-v1", 2951),
        ("medium", 1463), ("medium-q5_0", 514), ("medium-q8_0", 785),
        ("medium.en", 1463), ("medium.en-q5_0", 514), ("medium.en-q8_0", 785),
        ("small", 465), ("small-q5_1", 181), ("small-q8_0", 252),
        ("small.en", 465), ("small.en-q5_1", 181), ("small.en-q8_0", 252),
        ("base", 141), ("base-q5_1", 57), ("base-q8_0", 78),
        ("base.en", 141), ("base.en-q5_1", 57), ("base.en-q8_0", 78),
        ("tiny", 74), ("tiny-q5_1", 31), ("tiny-q8_0", 42),
        ("tiny.en", 74), ("tiny.en-q5_1", 31), ("tiny.en-q8_0", 42),
    ];

    public static ModelInfo Whisper(string variant, long sizeMb)
    {
        var note = variant switch
        {
            "large-v3-turbo-q5_0" => "Recommended. Accurate and fast, small VRAM footprint.",
            _ when variant.Contains(".en") => "English audio only.",
            _ when variant.StartsWith("large-v3-turbo") => "Accurate and fast. Use an LLM to translate (its own translate mode is weak).",
            _ when variant.StartsWith("large") => "Most accurate, heavier on the GPU.",
            _ when variant.StartsWith("medium") => "Good accuracy. Works with 'Whisper translates to English'.",
            _ when variant.StartsWith("small") => "Light. Works with 'Whisper translates to English'.",
            _ => "Very light, lower accuracy.",
        };
        var file = $"ggml-{variant}.bin";
        return new ModelInfo
        {
            Id = "whisper:" + variant, Kind = ModelKind.Speech, Backend = SpeechBackend.WhisperCpp,
            Name = "Whisper " + variant, SizeMb = sizeMb, Description = note,
            Files = [new ModelFile(Hf(WhisperRepo, file), file)],
        };
    }

    private static ModelInfo SherpaAsr(string id, string name, SpeechBackend backend, long mb, string note, string archive) => new()
    {
        Id = id, Kind = ModelKind.Speech, Backend = backend, Name = name, SizeMb = mb, Description = note,
        Files = [File(Sherpa + "asr-models/" + archive)],
    };

    private static ModelInfo Mt(string id, string name, long mb, string note, string repo, string file, PromptStyle style) => new()
    {
        Id = id, Kind = ModelKind.Translator, Name = name, SizeMb = mb, Description = note, Prompt = style,
        Files = [new ModelFile(Hf(repo, file), file)],
    };

    private static ModelInfo Spk(string id, string name, long mb, string note, string file) => new()
    {
        Id = id, Kind = ModelKind.Speaker, Name = name, SizeMb = mb, Description = note,
        Files = [File(Sherpa + "speaker-recongition-models/" + file)],
    };

    public static IReadOnlyList<ModelInfo> BuiltIn { get; } =
    [
        .. Engines,

        new ModelInfo
        {
            Id = VadId, Kind = ModelKind.Vad, Name = "Silero voice detector", SizeMb = 1,
            Description = "Finds where speech starts and stops (CPU). Required.",
            Files = [File(Sherpa + "asr-models/silero_vad.onnx")],
        },

        .. WhisperVariants.Select(v => Whisper(v.Variant, v.Mb)),

        SherpaAsr("sherpa:sensevoice-2024", "SenseVoice int8 (2024)", SpeechBackend.SenseVoice, 155,
            "Runs on CPU, uses no VRAM. Chinese, English, Japanese, Korean, Cantonese.",
            "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17.tar.bz2"),
        SherpaAsr("sherpa:sensevoice-2025", "SenseVoice int8 (2025, Cantonese)", SpeechBackend.SenseVoice, 158,
            "Runs on CPU, uses no VRAM. Favors Cantonese; for other languages use the 2024 one.",
            "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2025-09-09.tar.bz2"),
        SherpaAsr("sherpa:parakeet-v3", "NVIDIA Parakeet TDT 0.6B v3 int8", SpeechBackend.NemoTransducer, 466,
            "Runs on CPU, uses no VRAM. 25 European languages.",
            "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8.tar.bz2"),
        SherpaAsr("sherpa:qwen3-asr-0.6b", "Qwen3-ASR 0.6B int8", SpeechBackend.Qwen3, 838,
            "Runs on CPU, uses no VRAM. 30 languages, heavier on the CPU.",
            "sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25.tar.bz2"),

        Mt("mt:hy-mt3-1.8b-q4", "Hy-MT3 1.8B (Q4)", 1286, "Recommended. Small dedicated translator, 100+ languages.",
            "tencent/Hy-MT3-1.8B-GGUF", "Hy-MT3-1.8B-Q4_K_M.gguf", PromptStyle.HunyuanMt),
        Mt("mt:hy-mt3-1.8b-q8", "Hy-MT3 1.8B (Q8)", 1820, "Slightly better quality, a bit more VRAM.",
            "tencent/Hy-MT3-1.8B-GGUF", "Hy-MT3-1.8B-Q8_0.gguf", PromptStyle.HunyuanMt),
        Mt("mt:hy-mt3-7b-q4", "Hy-MT3 7B (Q4)", 4907, "Better quality, about 6 GB VRAM.",
            "tencent/Hy-MT3-7B-GGUF", "Hy-MT3-7B-Q4_K_M.gguf", PromptStyle.HunyuanMt),
        Mt("mt:hy-mt3-30b-q4", "Hy-MT3 30B-A3B (Q4)", 18599, "Best quality. Needs about 20 GB VRAM; not for gaming.",
            "tencent/Hy-MT3-30B-A3B-GGUF", "Hy-MT3-30B-A3B-Q4_K_M.gguf", PromptStyle.HunyuanMt),
        Mt("mt:hy-mt2-1.8b-q4", "Hy-MT2 1.8B (Q4)", 1081, "Previous generation, smallest.",
            "tencent/Hy-MT2-1.8B-GGUF", "Hy-MT2-1.8B-Q4_K_M.gguf", PromptStyle.HunyuanMt),
        Mt("mt:hy-mt15-1.8b-q4", "HY-MT1.5 1.8B (Q4)", 1081, "Older generation.",
            "tencent/HY-MT1.5-1.8B-GGUF", "HY-MT1.5-1.8B-Q4_K_M.gguf", PromptStyle.HunyuanMt),
        Mt("mt:qwen3.5-2b-q4", "Qwen3.5 2B (Q4)", 1222, "General-purpose model.",
            "unsloth/Qwen3.5-2B-GGUF", "Qwen3.5-2B-Q4_K_M.gguf", PromptStyle.Generic),
        Mt("mt:qwen3.5-4b-q4", "Qwen3.5 4B (Q4)", 2614, "General-purpose model, better quality.",
            "unsloth/Qwen3.5-4B-GGUF", "Qwen3.5-4B-Q4_K_M.gguf", PromptStyle.Generic),
        Mt("mt:gemma4-e2b-q4", "Gemma 4 E2B (Q4)", 2963, "General-purpose model.",
            "unsloth/gemma-4-E2B-it-GGUF", "gemma-4-E2B-it-Q4_K_M.gguf", PromptStyle.Generic),
        Mt("mt:gemma4-e4b-q4", "Gemma 4 E4B (Q4)", 4747, "General-purpose model, about 6 GB VRAM.",
            "unsloth/gemma-4-E4B-it-GGUF", "gemma-4-E4B-it-Q4_K_M.gguf", PromptStyle.Generic),

        Spk("spk:wespeaker-resnet34", "WeSpeaker ResNet34", 25, "Recommended. Tells speakers apart (CPU).",
            "wespeaker_en_voxceleb_resnet34_LM.onnx"),
        Spk("spk:campplus-zh-en", "CAM++ Chinese + English", 27, "Alternative, tuned on Chinese and English.",
            "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx"),
        Spk("spk:titanet-small", "NeMo TitaNet small", 38, "Alternative.", "nemo_en_titanet_small.onnx"),
        Spk("spk:titanet-large", "NeMo TitaNet large", 97, "Alternative, heavier.", "nemo_en_titanet_large.onnx"),
        Spk("spk:eres2netv2", "ERes2NetV2 Chinese", 68, "Alternative, tuned on Chinese.",
            "3dspeaker_speech_eres2netv2_sv_zh-cn_16k-common.onnx"),
    ];
}
