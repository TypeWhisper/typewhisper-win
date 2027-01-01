# Qwen3 ASR (Local) — portable V2 plugin

Offline CPU transcription with Qwen3-ASR 0.6B or 1.7B INT8, or Reson8's Rumble-2-Flash INT8, running on the
sherpa-onnx 2.0.0 runtime. Plugin ID: `com.typewhisper.qwen3-local`.

## Models

| Model | Tier | Download | Installed | Working memory |
| --- | --- | ---: | ---: | ---: |
| Qwen3-ASR 0.6B INT8 (recommended) | | 990 MB | 990 MB | ~2.5 GB |
| Qwen3-ASR 1.7B INT8 | Higher accuracy, slower | 2.4 GB | 2.4 GB | ~3.8 GB |
| Rumble-2-Flash INT8 | Higher accuracy, fast | 658 MB | 658 MB | ~1.6 GB |

All models run on the CPU only; no GPU execution provider is used. The settings page shows the tier, if there is one, at the start of a model's size line. Working memory varies by device and recording.

The macOS plugin offers MLX models at 4, 5, 6 and 8 bit and BF16. Windows has no
validated sherpa-onnx artifact for those precisions, so its tiers are the two INT8
models above; the names state the ONNX precision and are not byte-equivalent to
the MLX models. On macOS the quick picks are low memory (0.6B 6-bit), balanced
(1.7B 6-bit) and high quality (1.7B 8-bit). On Windows, 1.7B INT8 covers
higher accuracy, and Rumble-2-Flash needs the least memory.

## Use

Enable **Qwen3 ASR (Local)** in the WinUI host, download a model, then choose
**Use model**. Downloading does not change the active model. The host provides
download progress, cancellation and removal controls. No credentials, Python
installation, server or GPU are required. Internet access is used only to
download models; recognition runs in the process on the CPU.

Before downloading, the plugin removes staging folders left by an interrupted
download and checks that the drive has room for the model and a 256 MB reserve.
If it does not, the download stops immediately and names the required and
available space.

Only one model is loaded at a time; selecting the other model unloads the first
before loading the new one. Each downloaded model's row has a **Remove** button,
also for the selected or loaded model. Removal drains processing, unloads the
model if it is loaded, deletes its files and clears the saved selection if it
was selected.
Qwen reports ready only while a supported model is selected and its downloaded
files pass the readiness check.

The package contains Windows x64 and ARM64 CPU runtimes; real execution has been
validated on x64 only.

The models support 30 language codes, including German and English. Leaving the
language unset uses automatic recognition; explicit language choices become
per-stream hints. The .NET backend does not return a detected-language field,
so the plugin leaves that result field empty. Translation, live preview,
streaming and dictionary prompts are not advertised.

Long audio is split into windows of at most ten seconds, preferring a low-energy
boundary in the final three seconds. A rest of less than a second stays with the window before it, which then lasts
up to eleven seconds. Any window after the first is skipped when less than 0.2 seconds of it are louder than a tenth of
the recording's loud level (90th percentile of its 20 ms levels), because the models invent words for such windows.
Speech that quiet is skipped with it. Segments represent these decoding windows,
not word-aligned timestamps. Text after `<|endoftext|>` in a window is dropped, and the models' other control
tokens are removed from the text. Quiet input is raised to the 0.707 peak the recorder
uses for dictation, so files and API audio are decoded at the same level; the
1.7B model drops whole windows of quiet speech otherwise. A `language X<asr_text>`
marker that the 1.7B model sometimes emits as plain text is removed, and so is the
`language X.` (or `language X。`) that Rumble-2-Flash writes at the start of a window when no language is set.
If a window holds only that marker, with or without punctuation, it is decoded once more with the reported language as a hint.
On clips of a second or two the model can report the wrong language and then transcribes in that language; setting the
language avoids this. Native
decoding is drained before cancellation is reported; cancellation does not return
a partial transcript. Unload, removal, download, load and transcription share an
operation lock.

## Model provenance and installation

TypeWhisper publishes the files of all three models. They are known sherpa-onnx exports whose encoder and decoder
TypeWhisper quantized again; `conv_frontend.onnx` and the tokenizer are unchanged. The plugin pins each repository to a
revision and each file to its size and SHA-256 in `QwenModelAssets.cs`.

| Model | Files | Made from |
| --- | --- | --- |
| Qwen3-ASR 0.6B | [TypeWhisper/Qwen3-ASR-0.6B-sherpa-onnx-int8](https://huggingface.co/TypeWhisper/Qwen3-ASR-0.6B-sherpa-onnx-int8) at `35a2aa26` | [Qwen/Qwen3-ASR-0.6B](https://huggingface.co/Qwen/Qwen3-ASR-0.6B), ONNX files from the [sherpa-onnx project](https://k2-fsa.github.io/sherpa/onnx/qwen3-asr/pretrained.html) |
| Qwen3-ASR 1.7B | [TypeWhisper/Qwen3-ASR-1.7B-sherpa-onnx-int8](https://huggingface.co/TypeWhisper/Qwen3-ASR-1.7B-sherpa-onnx-int8) at `267b0791` | [Qwen/Qwen3-ASR-1.7B](https://huggingface.co/Qwen/Qwen3-ASR-1.7B), ONNX files by [thieunv-asilla](https://huggingface.co/thieunv-asilla/sherpa-onnx-qwen3-asr-1.7B-int8) |
| Rumble-2-Flash | [TypeWhisper/Rumble-2-Flash-sherpa-onnx-int8](https://huggingface.co/TypeWhisper/Rumble-2-Flash-sherpa-onnx-int8) at `f7fe1517` | [Reson8/Rumble-2-Flash](https://huggingface.co/Reson8/Rumble-2-Flash), converted by TypeWhisper |

All are licensed under Apache-2.0. Measured on a Ryzen 7 7800X3D, CPU only, against the files of plugin 1.2.5:

| Model | Word error rate | Computing time | Memory |
| --- | --- | --- | --- |
| Rumble-2-Flash | 7.9 to 4.7 % | about 10 % more | 1.3 to 1.6 GB |
| Qwen3-ASR 0.6B | 13.2 to 9.4 % | about 13 % more | 1.9 to 2.5 GB |
| Qwen3-ASR 1.7B | 9.7 to 7.1 % | about 7 % more | 3.2 to 3.8 GB |

Rumble-2-Flash has a 14-layer decoder. It was trained with control tokens such as `<digits>` at the start of the system
prompt; sherpa-onnx would split them into text, so the plugin runs it without them.

Each file must match its size and SHA-256. A completion receipt is written only for a verified complete set; readiness
checks verify the receipt's identity and the file sizes. Failed or cancelled downloads remain unavailable and can be
retried. The files live under the host's plugin asset directory in `Models/<model ID>.v2`.

Plugin versions up to 1.2.5 installed other files in `Models/<model ID>`. Such a set stays usable, also without internet.
Downloading the model again through the plugin installs the new set beside it and deletes the older one only after the
new one is complete. A model is always loaded from one folder, so files of the two sets never mix.

The plugin owns all native dependencies. Its packaged sherpa DLL imports a
private `qwenort.dll` to avoid another plugin's ONNX Runtime being selected.
The host does not reference this provider's assembly. `portable.proj` supplies
the standard portable package; the existing plugin smoke and headless workflows
discover the project and its tests.

## Recognition limits

Evaluate both models on representative recordings before choosing. Dictation can contain substitutions, omissions, unrelated text or unexpected language changes. See the [benchmark procedure](../../tools/TypeWhisper.Benchmarks/README.md) for comparable accuracy and timing measurements.

## Validation

```powershell
dotnet test plugins/TypeWhisper.Plugin.Qwen3Local/Tests/TypeWhisper.Plugin.Qwen3Local.Tests.csproj
```

The default suite requires no model or network and explicitly skips the real
inference tests. It covers per-file downloads, checksum and size
failures, cancellation/retry, abandoned staging cleanup, corrupt assets, the
pinned file sets, the replacement of files from earlier plugin versions, independent download, selection, loading and removal of
both models, peak normalization, marker removal, WAV validation, long-audio
coverage, native-operation draining, and installing, loading, restarting and
removing the actual portable package.

To run real inference, extract `test_wavs` from the
[sherpa-onnx archive of the 0.6B model](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25.tar.bz2).
Use FFmpeg to convert `de.wav` and `f1_noise.wav` to PCM16 mono
16 kHz into a separate directory (`-ar 16000 -ac 1 -c:a pcm_s16le`). Download the
six pinned files of a model into one directory, keeping `tokenizer/`. Then set:

```powershell
$env:QWEN_LOCAL_TEST_FILES = 'C:/Tests/qwen3-asr-0.6b-int8'
$env:QWEN_LOCAL_TEST_LARGE_FILES = 'C:/Tests/qwen3-asr-1.7b-int8'
$env:QWEN_LOCAL_TEST_RUMBLE_FILES = 'C:/Tests/rumble-2-flash-int8'
$env:QWEN_LOCAL_TEST_ASSETS = 'C:/Tests/qwen-assets'
$env:QWEN_LOCAL_TEST_WAVS = 'C:/Tests/audio-16k'
dotnet test plugins/TypeWhisper.Plugin.Qwen3Local/Tests/TypeWhisper.Plugin.Qwen3Local.Tests.csproj --logger 'console;verbosity=detailed'
```

Each model test runs only when its file variable is set. It installs
the local files through the production download path, including every size and
hash check, loads the staged package through the portable host, transcribes
German, English and 36 seconds of repeated speech, then checks silence,
cancellation and unload/reload. It retains model files for repeat runs and
writes measured results to `qwen-local-validation-<model>.json` under the chosen
asset directory.

Model selection is persisted through the host and restored after reactivation or restart; removing assets clears it. After first enablement, use **Refresh models** if downloaded models are not yet shown.

Check physical microphone-to-paste delivery separately from file transcription. See the [settings and microphone screenshots](../../docs/screenshots/qwen3-local/README.md).
