# Third-party notices

- Qwen3-ASR 0.6B, Copyright 2026 Alibaba Cloud, licensed under Apache-2.0. ONNX files from the sherpa-onnx project, encoder and decoder changed by TypeWhisper (quantization). Model: https://huggingface.co/Qwen/Qwen3-ASR-0.6B
- Qwen3-ASR 1.7B, Copyright 2026 Alibaba Cloud, licensed under Apache-2.0. ONNX files by thieunv-asilla, encoder and decoder changed by TypeWhisper (quantization). Model: https://huggingface.co/Qwen/Qwen3-ASR-1.7B
- Rumble-2-Flash by Reson8, licensed under Apache-2.0. Converted to ONNX and changed by TypeWhisper (quantization of encoder and decoder). Model: https://huggingface.co/Reson8/Rumble-2-Flash
- sherpa-onnx 2.0.0: Xiaomi Corporation and contributors, Apache-2.0. https://github.com/k2-fsa/sherpa-onnx
- ONNX Runtime (distributed by sherpa-onnx): Microsoft Corporation, MIT. https://github.com/microsoft/onnxruntime

The models are downloaded separately from https://huggingface.co/TypeWhisper/Qwen3-ASR-0.6B-sherpa-onnx-int8 (revision 35a2aa261ebd001d6b543a628be436ab2b6bc20b), https://huggingface.co/TypeWhisper/Qwen3-ASR-1.7B-sherpa-onnx-int8 (revision 267b07914bd08e39c37c6f7c0604bef89c879bea) and https://huggingface.co/TypeWhisper/Rumble-2-Flash-sherpa-onnx-int8 (revision f7fe1517d3defc4b8d4d6158ca1d928f6c826603). Each repository contains the Apache-2.0 license text. The 0.6B export they start from is described at https://k2-fsa.github.io/sherpa/onnx/qwen3-asr/pretrained.html, the 1.7B export at https://huggingface.co/thieunv-asilla/sherpa-onnx-qwen3-asr-1.7B-int8.

The packaged Windows sherpa-onnx import name is changed from `onnxruntime.dll` to `qwenort.dll` to isolate the CPU runtime from other plugins.
