namespace TypeWhisper.WinUI;

// Which provider dictation uses while the provider the user chose is a module's engine that cannot transcribe now,
// for example while the hardware or driver it needs is missing. Nothing is saved: the user's choice stays as it is, and
// dictation returns to that engine as soon as it can transcribe again.
internal static class ModuleEngineFallback
{
    /// <summary>
    /// The provider to use for <paramref name="saved"/>, the provider the user chose: that provider itself unless it
    /// is unavailable, else the first ready provider that runs on this PC, is not refused by the managed settings and
    /// is available. Audio never moves to a cloud service this way. With no such provider the choice stays, and the
    /// transcription reports why the engine is unavailable.
    /// </summary>
    /// <param name="unavailableReason">Why a provider cannot transcribe now, or null; non-null only for a module's engine.</param>
    internal static string Choose(string saved, Func<string, string?> unavailableReason, IReadOnlyList<DictationProviderOption> providers)
    {
        if (unavailableReason(saved) is null) return saved;
        return providers.FirstOrDefault(provider => provider.Id != saved && !provider.Cloud && provider.Ready
            && provider.Refusal is null && unavailableReason(provider.Id) is null)?.Id ?? saved;
    }
}
