# Third-party components

- GitHub.Copilot.SDK 1.0.13: https://github.com/github/copilot-sdk/tree/v1.0.13 (MIT).
- The SDK acquires its pinned GitHub Copilot runtime from https://github.com/github/copilot-cli and verifies the release archive checksum. The runtime is a separate GitHub product; the SDK's MIT license does not relicense it. Its bundled notices must accompany the package.
- Microsoft Visual C++ runtime (`vcruntime140.dll`, next to the Copilot programs that need it on PCs without the redistributable): Microsoft Corporation, redistributable under the Microsoft Visual Studio license terms.
- Microsoft.Extensions.AI.Abstractions: https://github.com/dotnet/extensions (MIT; see `Licenses/Microsoft.Extensions.txt`). The .NET 11 runtime provides Microsoft.Extensions.Logging.Abstractions and Microsoft.Extensions.DependencyInjection.Abstractions, so the package no longer bundles them.

GitHub Copilot access and usage are governed by the user's GitHub agreement and Copilot plan. This plugin does not provide a subscription or a shared account.
