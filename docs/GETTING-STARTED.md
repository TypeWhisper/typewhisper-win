# Getting started with Windows 1.1

## Install

Choose the Windows installer for your architecture from
[GitHub Releases](https://github.com/TypeWhisper/typewhisper-win/releases).
Daily builds are prereleases. Application releases and plugin releases share the
repository, so select an application installer rather than a plugin ZIP.

Setup installs the .NET Runtime when needed: .NET 11 from TypeWhisper 1.3, .NET 10 for
1.2.x. The portable ZIP requires that runtime separately. The current source and the Store packages configure Windows build
19041 as their minimum; native acceptance on older Windows is still pending.
TypeWhisper is built for x64 only; Windows 11 on Arm can
run it through emulation, which is untested. Check the notes accompanying your actual package.

Existing 1.0 installations and early 1.1 installations have different package
identities. The [upgrade guide](DAILY-1.1-CANDIDATE.md) explains which update feed
applies, what is copied and what remains in the previous profile.

### Keep your data with the portable ZIP

Like the installed app, the portable ZIP stores its profile in
`%LOCALAPPDATA%\TypeWhisper-WinUI`. To keep settings, history, dictionary, snippets,
workflows, plugins and downloaded models with the app instead, for example on a USB
drive, create a folder named `Data` next to `TypeWhisper.exe` in the extracted folder:

```text
TypeWhisper/
├── TypeWhisper.exe
├── Update.exe
├── current/
└── Data/
```

TypeWhisper uses that folder from its next start. App updates replace only `current`,
so `Data` stays. Installed copies (Setup, MSI and Microsoft Store) ignore it. The
update component (Velopack) still writes a small log of its own to
`%LOCALAPPDATA%\velopack` on each computer.

- A new `Data` folder starts an empty profile. To take your existing profile along,
  quit TypeWhisper, copy the contents of `%LOCALAPPDATA%\TypeWhisper-WinUI` into
  `Data`, then start the portable copy.
- API keys, licenses and your account sign-in are encrypted for your Windows user
  account. On another computer or user account, TypeWhisper cannot read them, so
  enter them again there.
- Start with Windows and the command line tool apply to the computer where you turn
  them on.
- Run one TypeWhisper at a time: quit an installed copy before you start the
  portable one.
- Drives formatted with exFAT or FAT32, as most USB drives are, have no Windows file
  permissions. Anyone who can open the drive can read your history and settings,
  and while the HTTP API is on, its access token. FAT32 also cannot hold files
  larger than 4 GB, which some local models need.

## Complete your first dictation

1. Follow setup. Choose the language you speak, then download the recommended
   speech recognition; one button installs, downloads and turns it on. Other local
   models and cloud services are under **Use other speech recognition**. A cloud
   service needs its own configuration.
2. Select a microphone and check the recording shortcut. New profiles default to
   **Ctrl+Shift**; existing profiles keep their saved shortcut. Any key except
   Esc, Tab and Enter also works without Ctrl, Alt or Shift. A key that types or
   edits text then no longer does so in any app; the shortcut editor warns about it.
3. Focus a text field in another application. Start and stop dictation using the
   selected recording mode and shortcut.
4. Wait for processing. With automatic insertion enabled, TypeWhisper attempts
   to insert the completed text into the target application.

If a result window opens, its heading explains why. See
[dictation results](DICTATION-RESULTS.md) for the next step.

## Find the main workspaces

Click the tray icon to open the small TypeWhisper window, and click it again to
close it. It shows whether you can dictate, the workflow for the next dictation,
the language, the microphone and your latest dictations. Type to search your
dictations, the settings and commands. With a dictation selected, Enter inserts
it into the app you were using, Ctrl+C copies it and Ctrl+Enter opens it in
History. Ctrl+1 to Ctrl+9 insert the numbered dictations.

The small window also opens when you start TypeWhisper yourself. A start with
Windows and the restart after an app update stay quiet. If the icon is hidden,
start TypeWhisper again, use the **Recent transcriptions** shortcut, or press
Win+B and Enter on the icon.

**Open TypeWhisper** in the small window, or **Settings** in the menu of the tray
icon, opens the start page of the large window. **Small** in its title bar leads back.
The bar at the left leads to every page:

- **History** shows everything you said. The blue area above it says whether you
  can dictate and with which shortcut; if something is missing, its button takes
  you through that one step. Dictate while History is open and the text appears
  there instead of in another app.
- **Workflows** says in sentences what happens to your text.
- **Words**: Dictionary and Snippets.
- **Recordings**: Recorder, File transcription and Recovery.
- **Statistics** says how much you dictated and shows your activity.
- **Models** says which model understands you and which one writes for your
  workflows. Click a blue word to change it. Below are all models: one button
  downloads a model, uses it or asks for the key of a cloud service.
- **Plugins** and **Settings** are at the bottom too. The settings of an
  installed plugin are on the Plugins page. A red dot marks what needs you.

The search field in the title bar searches the open page: everything you said,
your workflows, your words, the models, or the settings.

The window opens again at the size and place where you left it. Right-click the tray icon for quick actions: start or stop a
Recorder session, open Settings or History, pause dictation shortcuts,
transcribe a file, and insert, copy or read back the last transcription. Recovery
and diagnostics are commands in the small window.

| Workspace | Use it to |
| --- | --- |
| History | Read every entry in full, as inserted and as spoken, with the changes marked. Listen, copy, run another workflow or teach TypeWhisper a word. **Everything** above the list opens the Inbox, entries with audio, failed entries and entries per device and source; the menu beside it filters by app and date and sorts. Select several entries with Ctrl or Shift to copy, export or delete them. |
| Workflow palette | Run a workflow on the text selected in any app. The result replaces the selection; if that is not possible, it is copied. Assign the shortcut in **Settings → Shortcuts**. |
| Recorder | Record microphone/system audio and manage saved recordings. Click the underlined words above the clock to choose what is recorded. |
| File transcription | Queue audio/video files and export completed transcripts. |
| Workflows | Say when TypeWhisper does what with your text. Click a blue word to change it. |
| Dictionary | Manage terms, corrections and term packs. |
| Snippets | Expand spoken triggers into reusable text. |

The **Recent transcriptions** shortcut opens the small window for the app in
front. Without selected or copied text, the workflow palette offers your latest
transcriptions too.

While you dictate, a small overlay shows the time, the level and, if your model
supports it, your words. It never takes the focus. **Settings → Display while
dictating** changes its style, design and place, or hides it.

Messages that need your attention, such as a shortcut that could not be
registered, appear in a card at the position of the recording overlay. The card
does not take focus from the app you are using and closes on its own.

Use Plugins to manage installed plugins and their settings, and Models to
download and choose the models they bring. While no speech recognition is ready,
a speech model you download on the Models page is used right away. Otherwise
choose it there. Save edited plugin settings before running its actions.

Switching from Wispr Flow or Handy? Use the optional import link below the setup
wizard's welcome introduction. You can also use **Import → From another app…**
in Dictionary or Snippets to review and add your existing entries. See the
[import guide](IMPORT-FROM-OTHER-APPS.md) for supported content and formats.

## Suggest dictionary aliases

In Dictionary, choose **Suggest aliases…**, or use a word's or correction group's
context menu to start with its spelling. Enter the correct term, choose German
or English as the spoken language, and generate suggestions with a loaded local
language model. For example, enable Local LLM in Plugins and download a Gemma 4,
Qwen3.5 or LFM2.5 model under Models first. Choose the model there if it is not
loaded after the download. This feature only uses local LLMs, even if your default workflow
provider is a cloud service.

Select the misheard variants you want to replace, then choose **Save aliases**.
The correct spelling is added under Words when needed; selected aliases are
saved under Corrections and apply to subsequent dictations. Existing corrections
are kept, including disabled entries. Review suggestions carefully because each
saved alias becomes an automatic replacement. Canceling adds no entries.

## Sync History with your Mac

Cloud-folder sync requires a commercial license. In **Settings → Sync & backup**,
choose the same folder that TypeWhisper on your Mac uses, for example in iCloud
Drive, OneDrive, Dropbox or a network share. Both apps create a
`typewhisper-sync` folder inside it. If you pick that `typewhisper-sync` folder
itself, Windows uses the folder that contains it.

Turn on **Sync History & Inbox** to exchange the text and Inbox state of your
entries. History then lists your Mac and iPhone as separate devices. Deleting an
entry in History removes it on every device. An entry that is merely missing on
another device is not deleted. **Sync Audio for New Entries** also copies audio for entries created after
you turn it on, and requires **Keep dictation audio**.

## Workflows and automation

Every workflow reads as a sentence, such as *When I dictate in Outlook, write an
email reply and insert it.* Click a blue word to change that part: the apps, what
is done with the text, or where it goes. The open sentence shows what the
workflow last made of your words. **Edit…** opens every setting of the workflow,
and Enter on a sentence does the same.

A workflow can choose transcription options, process text with an explicitly
configured LLM, and send output to an enabled action plugin. A workflow that
requires an unavailable provider reports that problem rather than choosing
another service silently. Memory context is explicitly selected per workflow.

To switch between normal dictation and native English translation with separate
shortcuts, create two **Dictation Only** workflows. Set both to **Shortcut ·
dictation**, assign different shortcuts, and select **Transcribe** for one and
**Translate to English** for the other under **Transcription task**. Press a
workflow shortcut once to start recording and again to stop.

The task applies only to that recording. **Use global setting** keeps the task
selected in **Settings → Speech recognition**; existing workflows use this default. App, Website and
Global fallback workflows can also select a recording task.

Native translation produces English directly with the selected transcription
model, without an LLM. Local models work offline after download. Choose a
translation-capable model: Whisper's English-only and Large V3 Turbo models
(including quantized Turbo) cannot translate. An incompatible model stops the
workflow with an explanation. The **Translation** template instead translates
text through a configured LLM and can target other languages.

For scripts and external tools, start with the [CLI guide](WINDOWS-CLI.md).
It explains how to enable the local HTTP API and install the bundled command.
