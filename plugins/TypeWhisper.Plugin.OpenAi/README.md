# OpenAI / ChatGPT for Windows 1.1

Portable transcription, text-processing and speech plugin `com.typewhisper.openai`.

## Capabilities and settings

- API-key transcription, including compressed uploads with a narrow WAV fallback, language hints, dictionary terms and translation with Whisper 1.
- Realtime transcription waits for the committed item's final result. Disconnections, provider errors and incomplete completion fail the operation rather than accepting a partial result.
- Text processing with an API key or a ChatGPT plan, account-specific model discovery, compatible reasoning effort and temperature controls. Credentials use the host's protected storage.
- Sign in with ChatGPT follows OpenAI's [flow for open-source apps](https://developers.openai.com/siwc/token-sharing-open-source). The first sign-in registers TypeWhisper with a workspace of the user's ChatGPT account, and requests go to `api.openai.com` with that registration's tokens. Signing out ends the session at OpenAI and keeps the registration, so the next sign-in does not register TypeWhisper again. The browser returns to a temporary port on `127.0.0.1`.
- Until version 1.2.1 the plugin used the login of OpenAI's Codex app. Version 1.3.0 deletes that login from its storage without revoking it, because an imported login is still in use by Codex, and asks the user to sign in once more.
- With an API key, the API model catalog reloads in the background once it is a day old, and a key change reloads it for the new account. A failed reload, or one that would leave no text or no transcription models, keeps the current catalog. An active plugin checks again every hour, so a catalog that ages while the app runs reloads and a failed reload is retried. The ChatGPT catalog reloads only through Refresh models, because that request can renew the sign-in's tokens. It belongs to one ChatGPT account and is not used for another. When a reloaded list lacks the saved model, GPT-5.5 (or the next built-in model the account offers) and GPT Transcribe are used until a later list offers the saved one again.
- Cloud speech synthesis through the Realtime API with `gpt-realtime-2.1-mini`, 10 voices, instructions and request-specific voice/output-device selection. OpenAI shuts down every `/v1/audio/speech` model (`gpt-4o-mini-tts`, `tts-1`, `tts-1-hd`) on 6 January 2027. The realtime model is told to read the text aloud word for word, and the speech instructions change only the delivery. Fable, Nova and Onyx are not available there. A saved one fails with a message to choose another voice and never switches to another voice on its own. The WinUI spoken-feedback consumer holds the plugin lease through playback and cancellation. Selecting a cloud voice is explicit.
- Built-in fallback models: GPT-4.1 Nano and o4-mini (shut down on 23 October 2026) are not offered. Whisper 1, GPT-4o Transcribe and GPT-4o Mini Transcribe leave the built-in list on 26 February 2027, their shutdown date. A fetched catalog still lists whatever the account offers.
- Connection method and credentials appear first, followed by the transcription model selectbox and context, speech settings, then text model selection and generation settings. Transcription model selection activates the chosen dictation model. Local providers retain their download and removal controls.

Dictation and speech require an OpenAI API key even when the ChatGPT plan is selected for text processing. This package requires host contract `1.3.0`; that contract revision is separate from the application's release version. The macOS buffered preview for file-based GPT Transcribe is not implemented here; live preview uses the realtime models.

## Validation

Portable tests cover HTTP/WebSocket requests, completion and cancellation, the ChatGPT sign-in against a local stand-in for OpenAI that signs its ID tokens, stored sign-ins, classified errors, speech output selection, settings ordering and German labels. Package tests cover install, configuration, execution, restart and uninstall/reinstall; same-version replacements are rejected. Validate actual package updates and installed 1.0/1.1 coexistence separately.

Translation requests omit the source-language field. Recognized media-probe failures retain the WAV retry. Every GPT-6 model (Astra, Luna, Sol, Terra and their successors) uses Responses without unsupported temperature parameters and offers only the reasoning levels it accepts: `none` only for GPT-6 Luna, GPT-6 Sol and GPT-6.1 Terra. Chat Completions sends `max_tokens` only to GPT-3.5, GPT-4, ChatGPT-4o and fine-tuned models, and `max_completion_tokens` to everything else; non-chat live/instruct models are excluded from text discovery.

Run the provider tests with `dotnet test plugins/TypeWhisper.Plugin.OpenAi/Tests/TypeWhisper.Plugin.OpenAi.Portable.Tests.csproj -c Release`. `portable.proj` supplies the standard package build/copy contract; package the staged plugin directory, excluding host SDK assemblies and credentials.

Dictionary terms use the structured host contract 1.1.5 or newer, preserving literal commas inside each entry. Older plugin packages keep their original prompt contract.
