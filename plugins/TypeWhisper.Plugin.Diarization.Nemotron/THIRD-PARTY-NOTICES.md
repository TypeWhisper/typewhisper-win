# Third-Party Notices

This plugin ports the log-mel front end of Transformers' `NemotronAsrStreamingFeatureExtractor` and the streaming
speaker cache of `Nemotron3DiarizationSpeakerCache` (https://github.com/huggingface/transformers, Apache License 2.0)
to C#.

The portable package includes full license texts in `Licenses/`:

- ONNX Runtime 1.32.0 (`Microsoft.ML.OnnxRuntime`), MIT License, with its upstream third-party notices
  (`ONNXRuntime-LICENSE.txt`, `ONNXRuntime-ThirdPartyNotices.txt`).
- `System.Numerics.Tensors`, which ONNX Runtime's managed API depends on, by the .NET Foundation and contributors,
  MIT License, with its upstream third-party notices (`DotNet-LICENSE.txt`, `DotNet-ThirdPartyNotices.txt`).
- The OpenMDW License Agreement 1.1 of the model (`OpenMDW-1.1.txt`).

The Microsoft Visual C++ runtime files next to ONNX Runtime (`msvcp140.dll`, `msvcp140_1.dll`, `vcruntime140.dll`,
`vcruntime140_1.dll`), which it needs on PCs without the redistributable, are from Microsoft Corporation, redistributable
under the Microsoft Visual Studio license terms.

The models are not bundled with this plugin. When the user downloads the diarization model, the ONNX export
[onnx-community/Nemotron-3-Diarization-ONNX](https://huggingface.co/onnx-community/Nemotron-3-Diarization-ONNX) of
[NVIDIA Nemotron 3 Diarization](https://huggingface.co/nvidia/Nemotron-3-Diarization) is licensed separately under the
[OpenMDW License Agreement, version 1.1](https://openmdw.ai/license/1-1/). NVIDIA and Nemotron are trademarks of
NVIDIA Corporation.

When the user lets the app recognize a voice, the plugin downloads
[wespeaker-voxceleb-resnet34-LM](https://huggingface.co/Wespeaker/wespeaker-voxceleb-resnet34-LM) by the
[WeSpeaker](https://github.com/wenet-e2e/wespeaker) project, trained on the VoxCeleb dataset. It is licensed under the
[Creative Commons Attribution 4.0 International License](https://creativecommons.org/licenses/by/4.0/) and is used
unchanged.
