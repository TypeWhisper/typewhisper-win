# NVIDIA Nemotron Diarization portable plugin

Local speaker diarization: tells who spoke when in a recording, for up to 8 speakers. Plugin ID
`com.typewhisper.nemotron-diarization`, version `1.0.4`, minimum host `1.3.0`, manifest category `diarization`,
locality `local`. It implements `IAudioDiarizationProvider` (see
[Speaker diarization](../../docs/PLUGIN-PACKAGES-1.1.md#speaker-diarization-plugin-api-130)); the audio never
leaves the PC.

## Model

[NVIDIA Nemotron 3 Diarization](https://huggingface.co/nvidia/Nemotron-3-Diarization) (Streaming Sortformer, 8
speaker outputs) in the fp32 ONNX export
[onnx-community/Nemotron-3-Diarization-ONNX](https://huggingface.co/onnx-community/Nemotron-3-Diarization-ONNX),
pinned to revision `353b6f8ad2cac3580e982d7fbdf0a010786b0406`. The model is not bundled; the host's model card in
the plugin settings downloads it on request, subject to the model download policy:

| File | Size | SHA-256 |
|---|---|---|
| `onnx/model.onnx` | 303,466 bytes | `12a7c98fc1ee6ec98ea728c7ffd9fcf6b245f3c9c1ea9f7c2a7cc47c023e3f9d` |
| `onnx/model.onnx_data` | 398,184,448 bytes | `c293d9b5930eb9f6172f095ced052c0d1bbdbeb2594a115497583ca209b1dbd6` |

Downloads resume, and every file is checked by size and SHA-256 before it is used. The files live in the plugin's
asset directory under `Models/nemotron-3-diarization-353b6f8ad2ca/`. The model is licensed under the
[OpenMDW License Agreement 1.1](https://openmdw.ai/license/1-1/).

## How it runs

The ONNX graph is one stateless step: chunk features and cached embeddings in, 10 ms speaker logits, the chunk's
pre-encoded embeddings and the learned silence embedding out. The plugin keeps the rest:

- `MelFrontend` ports Transformers' `NemotronAsrStreamingFeatureExtractor`: pre-emphasis 0.97, 25 ms Hann window in a
  512-point FFT, 10 ms hop, 128 Slaney mel bands, log with a 2^-24 guard. It computes each chunk's frames on demand,
  so a long recording is never held as features in memory.
- `NemotronStreamingDiarizer` ports the Arrival-Order Speaker Cache and FIFO queue of Transformers'
  `Nemotron3DiarizationSpeakerCache`, including its compression.
- `SpeakerTurns` turns probabilities into turns as FluidAudio does for the macOS app: a speaker is active above 0.5
  in a 10 ms frame, turns shorter than 0.2 s are dropped, and speakers are labelled `S1`, `S2`, … in the order they
  first speak. Each turn's confidence is its mean probability.

The plugin has no settings. It reads finished recordings with the model card's 30.4 s profile (in 80 ms encoder frames:
chunk 340, right context 40, FIFO 40, speaker cache 264, update period 300) and runs on the CPU with half of the cores
and at most four threads, which sleep while they wait. On four cores a meeting of 49 minutes takes 68 s.

Versions up to 1.0.3 offered FluidAudio's `fast32` profile and DirectML graphics cards. `fast32` was about five times
slower on the CPU and gave more words to the wrong person. It needed about 100 MB less memory (490 instead of 597 MB)
for long recordings and the same for short ones.

## Validation

```powershell
dotnet msbuild plugins/TypeWhisper.Plugin.Diarization.Nemotron/portable.proj -t:Build -p:Configuration=Release
dotnet test plugins/TypeWhisper.Plugin.Diarization.Nemotron/Tests -c Release
```

The tests cover the mel front end against reference values of the Transformers feature extractor, the speaker cache
and FIFO on a stand-in graph (update periods, compression, progress and cancellation), turn extraction, downloads with
size and SHA-256 checks, and installing the package into the plugin runtime. One test needs the pinned model files and
is skipped without them; set `TYPEWHISPER_NEMOTRON_MODEL_DIR` to a folder with `model.onnx` and `model.onnx_data` to
run it, and optionally `TYPEWHISPER_DIARIZATION_AUDIO` to a 16 kHz mono 16-bit WAV file.
