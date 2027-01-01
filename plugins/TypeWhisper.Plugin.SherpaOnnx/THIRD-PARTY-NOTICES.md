# Third-party notices

## CPU

- sherpa-onnx (NuGet `org.k2fsa.sherpa.onnx`, bundled): Xiaomi Corporation and the k2-fsa authors, Apache-2.0. https://github.com/k2-fsa/sherpa-onnx
- ONNX Runtime (bundled with sherpa-onnx as `sherpaort.dll`): Microsoft Corporation, MIT. https://github.com/microsoft/onnxruntime
- Dictionary boosting (`Dependencies/com.typewhisper.parakeet-ctc`): see that folder's THIRD-PARTY-NOTICES.md for its ONNX Runtime, the bundled Microsoft Visual C++ runtime files and the model references.
- The ONNX models are downloaded on demand, pinned to a revision and a SHA-256 each:
  - Parakeet TDT 0.6B v3: NVIDIA Corporation, CC-BY-4.0, in csukuangfj's sherpa-onnx int8 export.
  - Parakeet Ultra 0.6B: Parakeet Ultra by Moondream (https://huggingface.co/moondream/parakeet-ultra), derived from
    parakeet-tdt-0.6b-v3 by NVIDIA. Converted to ONNX by csukuangfj
    (https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-ultra, revision
    1d936c63c376fa961b228d9b58705624cf5e2c1f), encoder quantized to int8 by TypeWhisper. Licensed under CC BY 4.0:
    https://creativecommons.org/licenses/by/4.0/. The decoder, joiner and `tokens.txt` are unchanged from TypeWhisper's
    earlier export with `eng/export_parakeet_sherpa.py`.
  - Fluid Speech Pro: Fluid Speech Pro by FluidVoice. Built on NVIDIA Parakeet TDT 0.6B v3 and Moondream Parakeet
    Ultra. CC-BY-4.0 (https://huggingface.co/FluidVoice-Labs/fluid-speech-pro-onnx, revision
    fa588e9f87f1b9ad0ca2e2d8f7eaf84dc3803581). TypeWhisper quantized FluidVoice's fp32 ONNX files to int8 with
    `eng/quantize_fluid_speech_pro.py`.
  - Canary 180M Flash: NVIDIA Corporation, CC-BY-4.0, in csukuangfj's sherpa-onnx int8 export.

## GPU (Vulkan)

Neither the native runtime nor the GPU models are part of this package. When the GPU is chosen as the processing
device, the plugin downloads them and verifies each against a pinned SHA-256 before it is installed.

- Microsoft Visual C++ runtime (`msvcp140.dll`, `vcruntime140.dll`, `vcruntime140_1.dll` in `runtimes/win-x64/native`,
  bundled), which the native runtime needs on PCs without the redistributable: Microsoft Corporation, redistributable
  under the Microsoft Visual Studio license terms.

- transcribe.cpp 0.3.1: the transcribe.cpp authors, MIT. https://github.com/handy-computer/transcribe.cpp
  The plugin downloads the `transcribe-native-0.3.1-windows-x86_64-cpu-vulkan` release archive and keeps its DLLs,
  `contract.json` and the license texts in its `licenses` folder.
- ggml (vendored in transcribe.cpp): the ggml authors, MIT. https://github.com/ggml-org/ggml
- miniz (vendored in transcribe.cpp): Rich Geldreich, Tenacious Software LLC, RAD Game Tools and Valve Software, MIT. https://github.com/richgel999/miniz
- Parakeet TDT 0.6B v3 GGUF: NVIDIA's parakeet-tdt-0.6b-v3, CC-BY-4.0, converted to GGUF and quantized to Q8_0 by the
  transcribe.cpp project (https://huggingface.co/handy-computer/parakeet-tdt-0.6b-v3-gguf, revision
  90f082450fcbacdb54e5900c44ef697c9ea59622).
- Parakeet Ultra 0.6B GGUF: Moondream's parakeet-ultra, CC-BY-4.0, converted by TypeWhisper from the same checkpoint
  as the ONNX export with transcribe.cpp 0.3.1's `scripts/convert-parakeet.py` and quantized to Q8_0 with its
  `transcribe-quantize`.

Apart from the conversions and quantizations named above, TypeWhisper does not modify the model weights.
