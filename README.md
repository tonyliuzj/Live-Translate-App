# Live Translate

Live subtitles and translation for the audio of one Windows app, using open models that run on your own PC.

Text and translation appear while someone is still speaking, and are corrected as the sentence goes on.

## Requirements

- Windows 10 version 2004 or later, 64-bit
- NVIDIA GPU with a recent driver (580 or later is best)

## Use it

1. Run `LiveTranslate-win-Setup.exe` from the [Releases](../../releases) page. Windows may warn that the publisher is unknown because the installer is not code signed.
2. The app ships with no models. On first start, press **Download recommended set** (about 3.1 GB, including the GPU engines), or choose your own on the **Models** tab.
3. Pick the app to capture, the monitor for subtitles and the target language (English by default), then press **Start**.

The first start with a Whisper model can take up to a minute while it is prepared for your GPU.

For subtitles over a game, set the game to borderless windowed. Exclusive fullscreen hides overlays, but subtitles on a second monitor always work.

## Two PCs

One PC can do the AI work for another, for example to keep a gaming PC's graphics card free. Install the app on both, and under **This PC** choose:

- **Server** on the PC with the NVIDIA GPU. Enter the client's IP address, press **Start**, and allow the app if Windows Firewall asks.
- **Client** on the PC with the sound. Enter the server's IP address, pick the app to capture and press **Start**. It needs no GPU and no models.

While running, a sound meter on the **Translate** tab shows whether sound is arriving: on the server it says whether the client is connected and sending anything.

The app shows each PC's own IP address. Languages and models are chosen on the server, and the subtitle look on the client.

The connection uses TCP port 47800 and is not encrypted, so use it on your own network or over a VPN. The server accepts only the client address you entered.

## Models

| Purpose | Default | Alternatives in the app |
|---|---|---|
| Speech recognition | Whisper large-v3-turbo q5 | every ggml Whisper model; SenseVoice, Parakeet and Qwen3-ASR (CPU) |
| Translation | Hy-MT3 1.8B | Hy-MT, Qwen, Gemma, or any GGUF model from Hugging Face |
| Speaker labels | WeSpeaker ResNet34 | CAM++, TitaNet, ERes2NetV2 |

Models are stored in `%LOCALAPPDATA%\LiveTranslateData`, so updates keep them. Uninstalling the app does not delete that folder.

To go easier on the GPU: turn off live text while someone is speaking, choose **Whisper translates to English** (no translation model), use a CPU speech model, or run the translation model on the CPU.

## Limits

- People talking over each other are not separated.
- Speaker labels are a best guess from each voice and reset every time you press Start.

## Releases and updates

Every push to `main` builds an installer with GitHub Actions and publishes it as a release. Installed copies download it in the background and apply it when you restart or close the app.

The repository that holds the releases must be public. If your code is private, create a public repository for releases, then set the Actions variable `RELEASES_REPO` (`owner/name`) and the secret `RELEASES_TOKEN` (a token with write access to it).

## Develop

Needs the .NET 10 SDK.

```powershell
dotnet run --project src/LiveTranslate.App
dotnet test tests/LiveTranslate.Tests
dotnet run --project tools/LiveTranslate.Cli -- wav sample.wav TargetLanguage=en
```
