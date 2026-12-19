# Testing TypeWhisper for Windows

## Choose the right check

| Change | Start with |
| --- | --- |
| Application behavior | Relevant `tests/TypeWhisper.Presentation.Tests` cases |
| Persistence or text processing | `tests/TypeWhisper.Core.Tests` |
| Package lifecycle or portable contracts | `tests/TypeWhisper.PluginSDK.Portable.Tests` |
| A provider | Its `plugins/<provider>/Tests` suites |
| Windows platform services | `tests/TypeWhisper.Platform.Tests` on Windows |
| Microphone capture and audio devices | `tests/TypeWhisper.Dictation.AudioTests` on Windows |
| CLI or HTTP API | CLI/Presentation tests, then applicable `tests/native` probes |
| UI | Native build and focused visual/keyboard acceptance in the development host |
| Installer/update | Package checks and an isolated installed-upgrade VM |

Fake-provider tests establish application logic, not real provider quality or
hardware compatibility. Live provider calls and audio checks are separate,
opt-in validation.

## Automated suites

```powershell
./eng/Test-WinUIHeadless.ps1 -Configuration Release
```

This runs Core, plugin host/SDK, CLI and Presentation suites, Windows platform
and dictation audio tests on Windows, and discovered plugin-owned .NET tests. The
audio suite replays PCM through the capture service without opening a microphone;
its Parakeet and provider-startup cases skip unless their `TYPEWHISPER_TEST_PARAKEET_*`
or `TYPEWHISPER_STARTUP_*` variables are set. Results are written to
`artifacts/test-results/winui-headless`, including `summary.json`. It does not run
provider Python tests or the browser experiment automatically.

Use `-Suite App` for application, plugin host/SDK and Windows platform tests, or
`-Suite Plugins` for plugin-owned tests only. The default `-Suite All` keeps the
complete local check. CI runs `App` on Windows and Linux; the
Plugins workflow runs `Plugins` on both systems, including after shared SDK or
host changes. These plugin tests use fake providers and local endpoints, not
live services or provider credentials. The runner restores and builds the app
and plugin test projects once each through generated `AppTests.slnx` and
`PluginTests.slnx` files in the results directory, and the tests then reuse that
output with `--no-build`. App projects run one after another. Plugin projects run
together in one `dotnet test` call over `PluginTests.Parallel.slnx`, each writing
`<project>.trx`; suites with short process or socket deadlines (listed in the
script) run alone afterwards. `summary.json` records the builds under `appBuild`
and `pluginBuild` and the parallel run under `pluginTestRun`.

Use `-CollectCoverage` with `-Suite App` to write Cobertura reports for Core and
Presentation alongside the test results. CI collects these reports on both
platforms. Plugin lifecycle tests stay uninstrumented because coverage changes
collectible assembly lifetimes. SDK analyzers run during builds, incorrect
`ValueTask` consumption fails compilation, and CI checks changed whitespace.

App publishes include `THIRD-PARTY-NOTICES.txt` and a `Licenses` directory built
from restored NuGet metadata and upstream notices. Verify that packaging with
`./eng/Write-RuntimeNotices.Tests.ps1`.

For a focused iteration:

```powershell
dotnet test tests/TypeWhisper.Presentation.Tests/TypeWhisper.Presentation.Tests.csproj --filter FullyQualifiedName~DictationOutput
```

For changed release tooling or the retained experiment:

```powershell
./eng/Get-ChangedPluginProjects.Tests.ps1
./eng/Test-WinUIHeadless.Tests.ps1
./eng/Test-WinUIDailyCandidate.Tests.ps1
./eng/Get-ModulesRef.Tests.ps1
./eng/Test-DailyUpgradePackage.Tests.ps1
./eng/Test-WinUILocalAudio.Tests.ps1
python -m unittest discover -s eng/tests -p 'test_*.py' -v
node --test experiments/browser-microphone-extension/tests/field-target.test.cjs
```

Run provider Python suites from their owning `Tests` directories when relevant.
The [plugin release gate](docs/PLUGIN-RELEASES.md) discovers both .NET and Python
package tests. Successful packaging does not imply native model execution.

## Build and launch the native UI

Use Windows with .NET 11 SDK and Windows SDK 26100 or newer for development.
Build prerequisites differ from the configured minimum OS and the validated OS
matrix. See [installation and migration](docs/DAILY-1.1-CANDIDATE.md).

Build the application project from your checkout as described in the
[README](README.md#build) and launch the resulting `TypeWhisper.exe`. Do not use
the installed production app for development validation. The maintainer's helper
script is described in [Maintainer's local setup](#maintainers-local-setup).

Normal Debug data is in `%LOCALAPPDATA%/TypeWhisper-WinUI-DevUserData`.
For isolated first-run or fixture checks, set `TYPEWHISPER_WINUI_TEST_PROFILE` to a
name containing only ASCII letters, digits, hyphens and underscores (1–64 characters)
before launching. The profile lives under
`%TEMP%/TypeWhisper-WinUI-TestProfiles/<name>`. Release ignores this override.

Clear the test environment variables and launch again to return to the normal
development profile. Do not modify the production profile to make a test pass.

## Result-window smoke check

In a named Debug test profile, `TYPEWHISPER_WINUI_REVIEW_FIXTURE=1` opens a synthetic
insertion-failure result. It does not capture audio, contact a provider or write
History. Copying is a real clipboard operation when you click **Copy text**.

Verify the reason, readable retained text, storage note, Copy/Close keyboard access
and copy confirmation. With an action plugin installed, check that **More actions**
starts collapsed and exposes the picker only when expanded. Use a local test
action for execution acceptance; UI inspection alone does not prove external delivery.

Automated output tests cover disabled insertion, processing/action failure,
History/audio save warnings, cancellation and changed output preferences.
A native first-dictation test remains necessary for target capture/paste behavior.

## What's new after an update

The optional news window uses `whats-new.json` and a content version independent
of the application version. Only an ordinary foreground launch with completed
setup can show it. Autostart, `--minimized`, explicit routes, files, protocol
callbacks and redirected activations take priority. Dictation attempts (including
while a model loads), recorder capture, file processing and workflows discard
the startup opportunity. Finishing that activity does not show news later.
Closing, **Skip**, **Got it** and Escape all leave displayed content marked as seen.
Fresh setup baselines the current version without showing another introduction.
Automatic presentation saves its content version before showing the prepared
window. If saving fails, the window stays hidden; if showing fails after saving,
the content remains available manually but is not retried automatically.

**Account & about → What's new in TypeWhisper** reopens the current highlights
on demand and is included in settings search. Manual viewing marks the content
as seen without rearming the startup opportunity. Active recording or processing
shows an inline explanation instead; viewing can be retried after that work ends.
Model downloads alone do not block manual viewing. Returning to an open news
window preserves the selected keyboard focus.
The window has no native title bar. Its upper logo area is draggable, and the
custom close button, Escape and footer actions dismiss it. Screenshots and the
tested scenarios are in [UI evidence](docs/screenshots/whats-new/README.md).

For native acceptance, create a named Debug test profile with
`setup.json` containing `{"Step":4,"Completed":true}`. Set
`TYPEWHISPER_WINUI_WHATS_NEW_FIXTURE=1` and run the development helper with
`--run --profile <name> <checkout-path>`. This Debug-only fixture treats the
helper's initial `--settings` as an ordinary launch; it does not bypass setup,
the saved news version or activity guards. Clear the variable after the launch.

Check the content in light/dark themes, keyboard dismissal and that the previously
focused app keeps focus. Restart the same profile and verify there is no repeat.
With a fresh test profile, press the dictation shortcut while news is visible and
verify it disappears before capture starts. A real capture check needs a configured
provider and microphone. Also exercise a targeted launch without the fixture;
it must preserve unseen news for a later ordinary start.

When changing the curated highlights in `WhatsNewWindow`, increment
`ContentVersion` and update all interface translations. Versions skipped by an
upgrade show only the latest highlights. `WhatsNewTests` covers persistence,
setup, launch priority, activity races, malformed storage and write failures.

## Tray-menu layout regression check

The Debug-only native probe uses the real tray menu in a named test profile,
without initializing recording, providers or the normal application profile.
Set `TYPEWHISPER_WINUI_TEST_PROFILE` to `tray-layout-probe` and
`TYPEWHISPER_WINUI_TRAY_LAYOUT_PROBE` to `1`, launch a Debug build, and clear
both variables afterwards. The maintainer's helper invocation is listed in
[Maintainer's local setup](#maintainers-local-setup).

The probe briefly opens and closes the menu, then exits. It writes
`%TEMP%/TypeWhisper-WinUI-TestProfiles/tray-layout-probe/tray-layout-probe.json`;
check that its timestamp belongs to this run, `passed` is `true` and `failures`
is empty. It checks repeated opens, recovery from a constrained window,
content changes while open, anchor stability and dismissal during a queued
layout update. Run with enough desktop work area to fit the complete menu.
Mixed-DPI monitor transitions and keyboard interaction still need manual checks.
Launch again without the probe flag or test profile to return to the normal
development profile.

## Focused native acceptance

Exercise the changed flow and its most relevant failure case. For release work,
use [release readiness](docs/WINUI-PROGRESS.md): setup, dictation, files, recorder,
plugins, persistence and updates have different acceptance environments.
Installed upgrade tests belong in a disposable VM. [Local audio checks](docs/WINUI-LOCAL-AUDIO-TEST.md) explain microphone
fixtures and their limits.

## CI and packaging

| Workflow | Responsibility |
| --- | --- |
| CI | WinUI solution build and headless application, plugin host/SDK and platform suites |
| PR Description | Title category, screenshots for visible changes and `(perf)` measurement tables |
| Candidate | x64 candidates and gated Daily publication |
| Packaging | Installer/portable-package validation without publication |
| Plugins | All plugin tests on Windows/Linux, release tooling, Python sidecar tests and manifests; changed-provider builds, with all builds on manual runs |
| Release plugins | Tested plugin packages and catalog publication |
| Security | Dependency review and package audits |
| Store | Manual MSIX packaging; separate Store installation/activation acceptance |

Record the exact source/build, environment, scenario, outcome and unresolved
limits in the relevant pull request or release record.

## Pull requests

The `PR description` check (`eng/check_pr_description.py`) applies the same
rules as the macOS app:

- The title starts with its category: `(feature)`, `(bug)`, `(perf)` or `(chore)`.
- Visible changes need screenshots of the final interface in English in the
  description, and changes in motion a short silent clip (5–20 seconds, MP4
  under 10 MB). Visible means XAML, shipped images and fonts, the app's and the
  plugins' `Localization` catalogs, interface text (`Loc.T`, `Loc.GetString`) and
  code that builds WinUI controls. Tick `- [x] No visible UI change` when the
  check flags a change nobody can see.
- A `(perf)` description has a table with the measured metric for `main` and
  the pull request, and how it was measured.

Upload screenshots and clips with GitHub CLI 2.102 or later, for example
`gh pr edit <number> --body-file body.md --attach ./shot.png`; a
`![alt](./shot.png)` reference becomes an attachment URL. The CLI upload needs
push access to the repository; without it, drag the files into the description
in the browser. Never commit them to the repository. `capture-typewhisper-windows-ui.ps1` in the maintainer's dev
tools captures settings pages from a test profile. Editing the description runs
the check again.

Certificate fixtures are restricted to disposable GitHub Actions runners; obtain
their results from CI.

## Maintainer's local setup

These steps apply to the maintainer's development machine, where a helper script
outside this repository publishes the current checkout to a stable development
output and starts that host with a separate development profile. Always pass the
current checkout/worktree:

```powershell
& F:/typewhisper/typewhisper-dev-tools/build-typewhisper-windows-dev.ps1 --run <checkout-path>
```

Do not launch a transient worktree binary or the installed production app.
For isolated profiles, set `TYPEWHISPER_WINUI_TEST_PROFILE` before running the
helper. Clear the test environment variables and run the helper again to return
to the normal development profile.

For the tray-menu layout regression check, the helper selects the test profile:

```powershell
$env:TYPEWHISPER_WINUI_TRAY_LAYOUT_PROBE = '1'
try {
    & F:/typewhisper/typewhisper-dev-tools/build-typewhisper-windows-dev.ps1 --run --profile tray-layout-probe <checkout-path>
} finally {
    Remove-Item Env:TYPEWHISPER_WINUI_TRAY_LAYOUT_PROBE -ErrorAction SilentlyContinue
}
```

Run the helper again without the probe flag or `--profile` to return to the
normal development profile.
