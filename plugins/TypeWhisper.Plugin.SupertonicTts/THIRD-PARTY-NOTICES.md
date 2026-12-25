# Third-Party Notices

This plugin adapts the public Supertonic ONNX inference approach from:

- https://github.com/supertone-inc/supertonic
- https://huggingface.co/Supertone/supertonic-3

Supertonic sample code is released under the MIT License by Supertone Inc.

The portable package includes full license texts in `Licenses/` for the Supertonic sample code, NAudio 3.1.0 (NAudio.Core and NAudio.Wasapi), ONNX Runtime 1.31.0, and System.Numerics.Tensors 9.0.0. Upstream ONNX Runtime and .NET third-party notices are included alongside those licenses.

The Microsoft Visual C++ runtime files next to ONNX Runtime (`msvcp140.dll`, `msvcp140_1.dll`, `vcruntime140.dll`, `vcruntime140_1.dll`), which it needs on PCs without the redistributable, are from Microsoft Corporation, redistributable under the Microsoft Visual Studio license terms.

Supertonic 3 model weights are not bundled with this plugin. When downloaded by the user, the model weights are licensed separately under OpenRAIL-M by Supertone Inc. The plugin stores the upstream model license/source metadata next to the downloaded assets.
