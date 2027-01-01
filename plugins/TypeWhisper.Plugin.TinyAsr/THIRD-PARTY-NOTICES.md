# Third-party notices

## Separate program in `Helper/`

`Helper/tinyasr-helper.exe` is a program of its own by TypeWhisper. The plugin starts it as a separate process and talks to it over standard input and output, as `Helper/source/PROTOCOL.md` describes. It is licensed under the GNU General Public License 3.0 or later, `Helper/LICENSE`, and comes without any warranty. It contains:

- TinyASR by Dmytro Karaush and contributors, revision `c2e03f26442ab2e4b9e14c3919a85eede2f86d84`, Apache License 2.0. https://github.com/dkaraush/tinyasr
- The Rust libraries listed in `Helper/THIRD-PARTY-LICENSES.txt`, which also holds the text of the Apache License.
- The MinGW-w64 runtime, `Helper/COPYING.MinGW-w64-runtime.txt`.

Its source code lies in `Helper/source/`. It is `Vendor/TinyASRHelper` of https://github.com/TypeWhisper/typewhisper-mac at the commit `Helper/HELPER-SOURCE.txt` links, without changes. `Helper/build-windows.sh` builds it with Rust 1.101.0 and llvm-mingw 20261215 for `x86_64-pc-windows-gnullvm`.

## Downloaded on first use

The language packs, the voice activity model and the language detector are not part of this package. The plugin downloads them from https://huggingface.co/TelegramMessenger/TinyASR, revision `0b8ad96c026b90e3d47e20fa2b3d7b0c87a68239`, and checks each file against its SHA-256. The packs and the language detector are by the authors of TinyASR, Apache License 2.0; the packs were trained primarily on YODAS v3 (ESPnet, CC BY 3.0, https://huggingface.co/datasets/espnet/yodas3). The voice activity model is Silero VAD by the Silero Team, MIT License, https://github.com/snakers4/silero-vad.
