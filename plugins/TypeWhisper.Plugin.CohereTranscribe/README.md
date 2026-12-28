# Cohere Transcribe (Local) portable plugin

Local CrispASR transcription with managed runtime and model downloads.

Version `1.3.3`; plugin ID `com.typewhisper.cohere-transcribe`; minimum host `1.3.2`.

## Setup

Select the engine and download a model and runtime. Cohere Transcribe 2 (Q5_K) is the recommended default for new installations. The selected model loads automatically on the first transcription, including after an app restart. Choose a processing device and save the settings together with the shared Save button.

The model files are public, so downloads need no account. An optional Hugging Face token can help when Hugging Face rate-limits downloads. The settings page has one masked field for it (plugin API 1.3.2, hence minimum host 1.3.2): the token is checked against Hugging Face before it is saved, stored encrypted with Windows DPAPI and sent only to huggingface.co. An empty field keeps the saved token; **Remove Hugging Face token** deletes it. A token saved by an earlier version stays.

## Models

All models are Apache 2.0 and transcribe the same 14 languages (ar, de, el, en, es, fr, it, ja, ko, nl, pl, pt, vi, zh).

| Model | File | Notes |
| --- | --- | --- |
| Cohere Transcribe 2 (Q5_K) | `cohere-transcribe-2-q5_k.gguf`, 1.52 GB | Recommended. As accurate as the full-precision reference in our benchmark. |
| Cohere Transcribe 2 (Q8_0) | `cohere-transcribe-2-q8_0.gguf`, 2.31 GB | Same accuracy, larger. |
| Cohere Transcribe 2 Nano (Q8_0) | `cohere-transcribe-2-nano-q8_0.gguf`, 0.50 GB | Smallest, slightly less accurate. |
| Cohere Transcribe 03-2026 (Q4_K, Q5_0, Q6_K, Q8_0) | `cohere-transcribe-q*.gguf`, 1.5 to 2.4 GB | The previous generation. |

A model chosen before 1.3.0 stays selected and nothing new is downloaded until you choose another model.

Transcribe 2 runs on the CrispASR `cohere_v2` backend in clean transcript mode, which drops fillers such as "um" and repeated words. It detects the language itself (`language=auto`); with Automatic the result reports no detected language. It runs without voice activity detection, because the VAD chain made it less accurate and slower, while silence and background noise already return no text. It downloads only its weights. Its answers include word times (`segments[].words` of `verbose_json`), which the plugin reports as token timings.

Cohere Transcribe 03-2026 keeps its pipeline: VAD, the ECAPA language-ID model for Automatic, and verbatim transcripts.

Each model generation uses its own CrispASR release, installed into its own folder under `Runtimes/CrispASR/<version>/<backend>`: Transcribe 2 runs on CrispASR 0.8.57, 03-2026 keeps CrispASR 0.8.24. Installing Transcribe 2 never replaces the runtime that 03-2026 uses.

While the host refuses model downloads (managed setting `AllowModelDownloads`), the plugin downloads nothing and deletes nothing, also while it loads or repairs a model. It asks the host before every request, so a running download ends too and keeps its partial file. Verified files keep working. If the runtime of the chosen graphics card is missing or damaged, another installed runtime takes its place, and the processing device setting says so. If none is left, loading fails with the host's reason. This needs a host with the reserved setting `$host.modelDownloadRefusal`; with an older host the plugin behaves like 1.3.2.

Before each download the plugin checks that the drive has room for the files still missing plus a 256 MB reserve. Partial model downloads are kept and count toward that amount, so an interrupted download still resumes. Abandoned runtime staging folders are removed first, and the runtime archive's extracted size is checked again before unpacking. A full drive stops the download immediately with the required and available space, and is not retried.

The plugin supports local live preview through the host PCM transcription path. It transcribes growing audio snapshots while recording and produces the final result after stopping. No audio is sent to a cloud provider. The provider icon appears in the settings sidebar and provider selector.

To choose a processing device, the plugin checks for the NVIDIA driver (`nvcuda.dll`) and the Vulkan loader (`vulkan-1.dll`) in the Windows system directory only.

With Vulkan, CrispASR uses the first GPU in its device list, which is often the integrated GPU, for example when it drives the display. Since 1.3.1 the plugin asks the runtime (`crispasr --diagnostics`) for its Vulkan devices before starting it. When the first one is integrated and a discrete GPU is present, the server starts with `--device N` for the discrete GPU. Both runtimes turn `--device N` into `GGML_VK_VISIBLE_DEVICES=N`, an index into the Vulkan loader's list, which can differ from the `VulkanN` names, so the plugin confirms the index with one more diagnostics run before using it. The result is kept per runtime until the plugin is unloaded, so only the first Vulkan start after launching the app takes the extra half second or so. If `GGML_VK_VISIBLE_DEVICES` is already set, or the devices cannot be read, the runtime keeps its own choice.

The Microsoft Store app stores the files it creates under `%LOCALAPPDATA%`, including this plugin's runtime and models, in its package's `LocalCache` folder, and only the app's own processes see them at the original path. CrispASR starts through `cmd.exe`, which needs the physical path, so the plugin reads where the runtime executable is actually stored and starts CrispASR with the runtime, models and cache from that folder. Before 1.3.2 the plugin asked Windows Runtime's `ApplicationData` for that folder, which fails in the plugin's own load context, so CrispASR never started in a new Store installation.

## Platform scope

Compared with macOS CohereLocal: this package uses the Windows CrispASR runtime and Windows process isolation, not the macOS runtime assets.

## Build and verification

From the repository root:

```powershell
dotnet msbuild plugins/TypeWhisper.Plugin.CohereTranscribe/portable.proj /t:Build /p:Configuration=Release
dotnet test plugins/TypeWhisper.Plugin.CohereTranscribe/Tests -c Release
```

The complete package is staged under `bin/Release/portable-host/Plugins/com.typewhisper.cohere-transcribe` inside the plugin project. Package that directory as the ZIP root.

Tests cover runtime provisioning, archive/path validation, the optional Hugging Face token, the Vulkan device choice (diagnostics parsing, discrete GPU selection, index confirmation and caching), process contracts, package lifecycle, persisted device settings, cold model loading, and PCM conversion/cancellation. Transcribe 2 tests cover the model catalog and default, kept 03-2026 selections, server arguments and runtime versions per model generation, the request language, and word-time parsing.

Regression coverage also verifies the job-assignment launch gate, uncommitted model loads, persistence failures, canceled download status and unreadable checksum markers.

The CrispASR archives do not include the Visual C++ runtime that `crispasr.exe` needs. The package therefore ships `msvcp140.dll`, `vcruntime140.dll`, `vcruntime140_1.dll` and `vcomp140.dll` under `runtimes/win-x64` and copies them next to `crispasr.exe`. This also applies to runtimes that 1.2.4 or earlier installed. Without these files the runtime does not start on PCs without the redistributable (exit code `0xC0000135`). Building the release package requires the files from a Visual Studio installation; the Windows build fails without them.

Runtime files are rehashed before reuse. Missing or damaged dependencies are repaired from the pinned archive. Preview runtime caches without the per-file manifest are downloaded again once. Automatic device selection prefers an already installed compatible runtime before provisioning another backend.

Model cache markers include the verified file timestamp. Older preview caches may show Download once so their existing weights can be verified locally; matching weights are reused without a network transfer. Changed files are marked unavailable until verified or repaired.
