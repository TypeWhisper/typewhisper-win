# Shared plugin sources

Portable plugins never reference each other and share no runtime assembly besides the SDK.
The files in this directory keep that rule: a plugin links them as *source* and compiles them
into its own assembly, so two plugins that link the same file still ship two independent
copies of the code.

Link a file from a plugin project like this:

```xml
<Compile Include="../shared/PortableLocalization.cs" Link="Shared/PortableLocalization.cs" />
<Using Include="TypeWhisper.Plugin.Shared" />
```

Test projects link test sources the same way (`../../shared/tests/<file>`).

`PluginLocalization.Get(host, english, german)` reads the package's translations through
the host, with the supplied bilingual strings as a fallback on older hosts. Link this
helper into settings providers; it needs no new SDK entry point. Resources belong to
each plugin's `Localization` folder and must be copied to the staged package.

`ModelCatalogAutoRefresh` refreshes a fetched model list in the background once the saved copy
is a day old. The plugin keeps the list, its fetch date and the request; the helper decides when
the list is stale and runs one refresh at a time. The plugin runs its staleness check on
activation and passes the same check to `StartRechecks`, which repeats it every hour while the
plugin stays active, and calls `StopRechecks` on deactivation. Tests drive the rechecks with
`RecheckTestClock` from the shared test file. Only the public constructor enables it, by passing
`ModelCatalogAutoRefresh.AllowedInThisProcess`; the internal test constructor leaves it off. Link
`tests/ModelCatalogAutoRefreshTests.cs` into the plugin's test project and set the switch there, so
package tests that load the built plugin through its public constructor stay offline as well:

```xml
<RuntimeHostConfigurationOption Include="TypeWhisper.Plugins.DisableAutomaticModelRefresh" Value="true" />
```

`ConnectionWarmup.OpenAsync(http, endpoint, ct)` implements `ITranscriptionEnginePlugin.PrepareConnectionAsync`: it opens
the connection that the transcription after a dictation uses, through the same `HttpClient`. Pass the server the
dictation's request goes to. The client must not follow redirects to other servers. Link
`tests/ConnectionWarmupCheck.cs` into the plugin's test project and check that server there.

`StalledDownloadHandler` ends a download when the server sends nothing for a minute. Create the `HttpClient` that
downloads models or runtimes with it: `new HttpClient(new StalledDownloadHandler())`. `HttpClient.Timeout` does not
cover a streamed body. Link `tests/StalledDownloadTests.cs` where `ResumableModelDownloader` is linked too.

## Rules

- A shared file must not depend on any plugin: no plugin types, no plugin namespaces, no
  assumptions about a plugin's manifest, settings or files. The SDK and the base class library
  are the only dependencies.
- Types stay namespace-neutral: `namespace TypeWhisper.Plugin.Shared;` with `internal` types.
  Each consumer gets its own private copy of the type; the plugin's `InternalsVisibleTo` for its
  test project covers it.
- Behaviour that differs between plugins is a variation point, not a branch on the plugin name.
  `ProviderConnection` uses `partial` methods for this: every linking plugin implements them in
  its own `ProviderConnection.<Plugin>.cs` and keeps its provider-specific calls there.
- A change here is a change to every plugin that links the file. Find the consumers before
  editing:

  ```sh
  grep -l "shared/<file>" plugins/*/*.csproj plugins/*/Tests/*.csproj
  ```

  Build and test each of them. CI does the same: `eng/Get-ChangedPluginProjects.ps1` selects
  every package whose project links a changed file under `plugins/shared/`.
- Plugin versions follow behaviour, not file moves. Bump a plugin only when a change alters what
  it does.

## Not shared on purpose

- `TypeWhisper.Plugin.Script` keeps its own `PortableLocalization`: it falls back to the
  package's JSON strings when the host has no localization, which the shared helper does not.
- `TypeWhisper.Plugin.CloudflareAsr` keeps its own `ProviderConnection`: OAuth changes how the
  secret is loaded, cleared and replaced, so its activation flow is not the shared one.
