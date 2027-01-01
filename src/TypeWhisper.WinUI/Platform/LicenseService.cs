using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TypeWhisper.Core;
using Loc = TypeWhisper.WinUI.LicenseText;

namespace TypeWhisper.WinUI.Platform;

/// <summary>
/// Manages commercial and supporter licenses via Polar.sh.
/// Mirrors the macOS split between business/commercial licensing and supporter status.
/// </summary>
public sealed class LicenseService
{
    private const string BaseUrl = "https://api.polar.sh/v1/customer-portal/license-keys";
    // Polar answers a removed version with a bare 404, so this pin must move before Polar drops it.
    // 2026-10 is served until Polar's April 2027 release. See docs/POLAR-API-VERSION-MAINTENANCE.md before changing it.
    private const string PolarApiVersion = "2026-10";
    private const string OrganizationId = "96de503c-3c8b-4d08-9ded-c7f6e20fdde4";
    private const string CredentialStoreFileName = "licenses.dat";
    private const string LegacyCredentialFileName = "license.json";
    private static readonly byte[] Entropy = "TypeWhisper.License.v2"u8.ToArray();
    private static readonly TimeSpan CommercialValidationInterval = TimeSpan.FromDays(7);
    private static readonly TimeSpan SupporterValidationInterval = TimeSpan.FromDays(30);
    // A check time this far ahead of the clock is not trusted and counts as never checked.
    internal static readonly TimeSpan ValidationClockSkew = TimeSpan.FromMinutes(5);
    // How long after its check became due a license stays active while the licensing service cannot be reached:
    // up to 37 days without a successful check for a commercial license and 60 days for a supporter license.
    internal static readonly TimeSpan OfflineAllowance = TimeSpan.FromDays(30);
    private static readonly Regex IndividualDeviceCountPattern = new(
        @"(?<!\d)3 devices?\b",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));
    private static readonly Dictionary<string, CommercialLicenseTier> KnownCommercialBenefitIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a4c0b152-0b91-4588-b8f8-779870affba9"] = CommercialLicenseTier.Individual,
        ["4eb5fa60-ed43-475d-a9b1-c837e67307e5"] = CommercialLicenseTier.Individual,
        ["5138b20a-57ba-48aa-a664-2139cd6df0de"] = CommercialLicenseTier.Team,
        ["afc8fac1-0e8f-4bb7-a1bc-60c8250b9923"] = CommercialLicenseTier.Team,
        ["40b82917-f74e-4cc3-8165-937f1f47b294"] = CommercialLicenseTier.Enterprise,
        ["1857c2ed-3f80-4a8a-93c7-c1d67e02db2e"] = CommercialLicenseTier.Enterprise,
    };

    private static readonly Dictionary<string, SupporterTier> KnownSupporterBenefitIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["d3eef5ed-bc8c-469d-809b-79fdfe5fc8e8"] = global::TypeWhisper.WinUI.Platform.SupporterTier.Bronze,
        ["9ca12e41-b407-4368-9745-76b72ff2c7c2"] = global::TypeWhisper.WinUI.Platform.SupporterTier.Silver,
        ["0c695b7a-2f3a-4797-81c7-1410dbb76cc2"] = global::TypeWhisper.WinUI.Platform.SupporterTier.Gold,
    };

    private readonly HttpClient _http;
    private readonly Action<string, Exception>? _reportFailure;
    private readonly string _credentialPath;
    private readonly string _legacyCredentialPath;
    private readonly AppDistributionKind _distributionKind;
    private readonly string _appVersion;
    private readonly Func<bool>? _automaticChecksAllowed;

    /// <summary>The label Polar shows for an activation: the computer name, without the Windows user name.</summary>
    public static string ActivationLabel => LabelFor(Environment.MachineName);

    // Windows names have at most 15 characters and Polar sets no limit. It does require a label.
    internal static string LabelFor(string? computerName) => string.IsNullOrWhiteSpace(computerName) ? "Windows PC" : computerName.Trim();

    /// <summary>Describes a local credential write failure without exposing the license key.</summary>
    public string? StorageError { get; private set; }

    private bool _suppressPersistence;
    private string? _commercialLicenseKey;
    private string? _commercialActivationId;
    private DateTime? _commercialLastValidated;
    private string? _supporterLicenseKey;
    private string? _supporterActivationId;
    private DateTime? _supporterLastValidated;
    private bool _checksPaused;
    private DateTime? _checksResumedAt;

    // An organization turned off automatic online checks. A stored license is then checked only on request, and only
    // an answer from the licensing service changes its status: time without a check does not end it.
    private bool ChecksOnlyOnRequest => _automaticChecksAllowed?.Invoke() == false;

    /// <summary>Gets or sets whether TypeWhisper is used privately or for business.</summary>
    public LicenseUserType UserType { get; set; } = LicenseUserType.PrivateUser;

    /// <summary>Gets or sets the commercial license status.</summary>
    public LicenseStatus CommercialStatus
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            OnLicenseStateChanged();
        }
    } = LicenseStatus.Unlicensed;

    /// <summary>Gets or sets the commercial license tier.</summary>
    public CommercialLicenseTier? CommercialTier
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            OnLicenseStateChanged();
        }
    }

    /// <summary>Gets or sets whether the commercial license is a lifetime license.</summary>
    public bool CommercialIsLifetime { get; set; }

    /// <summary>Gets or sets whether a license key is being activated.</summary>
    public bool IsLicenseActivating { get; set; }

    /// <summary>Gets or sets the last license activation error.</summary>
    public string? LicenseActivationError { get; set; }

    /// <summary>Gets or sets whether a commercial license is being activated.</summary>
    public bool IsCommercialActivating { get; set; }

    /// <summary>Gets or sets the last commercial activation error.</summary>
    public string? CommercialActivationError { get; set; }

    /// <summary>Gets or sets the last commercial deactivation error.</summary>
    public string? CommercialDeactivationError { get; set; }

    /// <summary>Gets or sets whether the commercial license is being refreshed.</summary>
    public bool IsCommercialRefreshing { get; set; }

    /// <summary>Gets or sets the last commercial refresh error.</summary>
    public string? CommercialRefreshError { get; set; }

    /// <summary>Whether a managed license key from machine policy governs the commercial license.</summary>
    public bool IsLicenseManaged { get; private set; }

    /// <summary>Whether the last managed activation failed. The reason stays in diagnostics; server bodies can echo the key.</summary>
    public bool ManagedLicenseFailed { get; private set; }

    /// <summary>Gets or sets the supporter license status.</summary>
    public LicenseStatus SupporterStatus
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            OnLicenseStateChanged();
        }
    } = LicenseStatus.Unlicensed;

    /// <summary>Gets or sets the supporter tier.</summary>
    public SupporterTier? SupporterTier
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            OnLicenseStateChanged();
        }
    }

    /// <summary>Gets or sets whether a supporter license is being activated.</summary>
    public bool IsSupporterActivating { get; set; }

    /// <summary>Gets or sets the last supporter activation error.</summary>
    public string? SupporterActivationError { get; set; }

    /// <summary>Gets or sets the last supporter deactivation error.</summary>
    public string? SupporterDeactivationError { get; set; }

    /// <summary>Gets or sets whether the supporter license is being refreshed.</summary>
    public bool IsSupporterRefreshing { get; set; }

    /// <summary>Gets or sets the last supporter refresh error.</summary>
    public string? SupporterRefreshError { get; set; }

    /// <summary>
    /// Raised when status changes.
    /// </summary>
    public event Action? StatusChanged;

    /// <summary>
    /// Initializes a new instance of the LicenseService class.
    /// </summary>
    public LicenseService()
        : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(15) }, TypeWhisperEnvironment.DataPath)
    {
    }

    internal LicenseService(
        HttpClient http,
        string dataPath,
        AppDistributionKind? distributionKind = null,
        string? appVersion = null,
        Action<string, Exception>? reportFailure = null,
        Func<bool>? automaticChecksAllowed = null)
    {
        _http = http;
        _automaticChecksAllowed = automaticChecksAllowed;
        _reportFailure = reportFailure;
        _credentialPath = ResolveDataFilePath(dataPath, CredentialStoreFileName);
        _legacyCredentialPath = ResolveDataFilePath(dataPath, LegacyCredentialFileName);
        _distributionKind = distributionKind ?? AppDistribution.Current;
        _appVersion = appVersion ?? GetAppVersion();
        LoadStore();
    }

    /// <summary>
    /// Gets whether is private user.
    /// </summary>
    public bool IsPrivateUser => UserType == LicenseUserType.PrivateUser;
    /// <summary>
    /// Gets whether is business user.
    /// </summary>
    public bool IsBusinessUser => UserType == LicenseUserType.Business;
    /// <summary>
    /// Gets whether has commercial license.
    /// </summary>
    public bool HasCommercialLicense => CommercialStatus == LicenseStatus.Active;
    /// <summary>
    /// Gets whether has supporter license.
    /// </summary>
    public bool HasSupporterLicense => SupporterStatus == LicenseStatus.Active;
    /// <summary>
    /// Returns whether commercial activation.
    /// </summary>
    public bool HasCommercialActivation => !string.IsNullOrWhiteSpace(_commercialLicenseKey) && !string.IsNullOrWhiteSpace(_commercialActivationId);
    /// <summary>
    /// Returns whether supporter activation.
    /// </summary>
    public bool HasSupporterActivation => !string.IsNullOrWhiteSpace(_supporterLicenseKey) && !string.IsNullOrWhiteSpace(_supporterActivationId);
    /// <summary>
    /// Gets whether is supporter.
    /// </summary>
    public bool IsSupporter => SupporterStatus == LicenseStatus.Active && EffectiveSupporterTier is not null;
    /// <summary>
    /// Gets whether should show reminder.
    /// </summary>
    public bool ShouldShowReminder => IsBusinessUser && !HasCommercialLicense;
    /// <summary>
    /// Gets the supporter badge tier.
    /// </summary>
    public SupporterTier SupporterBadgeTier => EffectiveSupporterTier ?? global::TypeWhisper.WinUI.Platform.SupporterTier.None;

    /// <summary>
    /// Gets the commercial tier display name.
    /// </summary>
    public string? CommercialTierDisplayName => DisplayNameFor(CommercialTier, CommercialTierNameKeys);

    /// <summary>
    /// Gets the supporter tier display name.
    /// </summary>
    public string? SupporterTierDisplayName => DisplayNameFor(EffectiveSupporterTier, SupporterTierNameKeys);

    /// <summary>
    /// Gets the supporter claim proof.
    /// </summary>
    public SupporterClaimProof? SupporterClaimProof =>
        IsSupporter && !string.IsNullOrWhiteSpace(_supporterLicenseKey) && !string.IsNullOrWhiteSpace(_supporterActivationId)
            ? new SupporterClaimProof(_supporterLicenseKey!, _supporterActivationId!, EffectiveSupporterTier!.Value)
            : null;

    /// <summary>
    /// Returns discord claim proof candidates.
    /// </summary>
    public IReadOnlyList<SupporterClaimProof> GetDiscordClaimProofCandidates()
    {
        var proofs = new List<SupporterClaimProof>(2);

        if (SupporterClaimProof is { } supporterProof)
            proofs.Add(supporterProof);

        if (CommercialStatus == LicenseStatus.Active &&
            !string.IsNullOrWhiteSpace(_commercialLicenseKey) &&
            !string.IsNullOrWhiteSpace(_commercialActivationId))
        {
            var commercialProof = new SupporterClaimProof(
                _commercialLicenseKey!,
                _commercialActivationId!,
                EffectiveSupporterTier ?? global::TypeWhisper.WinUI.Platform.SupporterTier.Bronze);

            if (!proofs.Any(p => p.Key == commercialProof.Key && p.ActivationId == commercialProof.ActivationId))
                proofs.Add(commercialProof);
        }

        return proofs;
    }

    /// <summary>Returns the existing commercial activation proof for linking the signed-in account.</summary>
    public bool TryGetCommercialAccountProof(out string? key, out string? activationId)
    {
        key = HasCommercialLicense ? _commercialLicenseKey : null;
        activationId = HasCommercialLicense ? _commercialActivationId : null;
        return !string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(activationId);
    }

    private SupporterTier? EffectiveSupporterTier => SupporterTier switch
    {
        null => null,
        global::TypeWhisper.WinUI.Platform.SupporterTier.None when SupporterStatus == LicenseStatus.Active
            => global::TypeWhisper.WinUI.Platform.SupporterTier.Bronze,
        var tier => tier,
    };

    /// <summary>
    /// Sets user type.
    /// </summary>
    public void SetUserType(LicenseUserType type)
    {
        UserType = type;
        PersistStore();
        NotifyStateChanged();
    }

    /// <summary>
    /// Activates any license key asynchronously..
    /// </summary>
    public async Task<ActivatedLicenseEntitlement?> ActivateAnyLicenseKeyAsync(string key, CancellationToken ct = default)
    {
        var trimmed = key.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return null;

        ct.ThrowIfCancellationRequested();
        IsLicenseActivating = true;
        LicenseActivationError = null;
        CommercialActivationError = null;
        CommercialDeactivationError = null;
        SupporterActivationError = null;
        SupporterDeactivationError = null;

        try
        {
            return await ActivateKeyAsync(trimmed, ExpectedLicenseEntitlementKind.Any, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            LicenseActivationError = Describe(ex);
            return null;
        }
        finally
        {
            IsLicenseActivating = false;
        }
    }

    /// <summary>
    /// Activates commercial license asynchronously..
    /// </summary>
    public async Task ActivateCommercialLicenseAsync(string key, CancellationToken ct = default)
    {
        var trimmed = key.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        ct.ThrowIfCancellationRequested();
        IsCommercialActivating = true;
        CommercialActivationError = null;
        CommercialDeactivationError = null;
        LicenseActivationError = null;

        try
        {
            await ActivateKeyAsync(trimmed, ExpectedLicenseEntitlementKind.Commercial, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            CommercialActivationError = Describe(ex);
        }
        finally
        {
            IsCommercialActivating = false;
        }
    }

    /// <summary>
    /// Performs validate commercial license asynchronously.
    /// </summary>
    public Task ValidateCommercialLicenseAsync(CancellationToken ct = default) =>
        ValidateCommercialLicenseCoreAsync(reportErrors: false, ct);

    /// <summary>
    /// Refreshes commercial license asynchronously.
    /// </summary>
    public async Task RefreshCommercialLicenseAsync(CancellationToken ct = default)
    {
        if (!HasCommercialActivation)
            return;

        IsCommercialRefreshing = true;
        CommercialRefreshError = null;

        try
        {
            await ValidateCommercialLicenseCoreAsync(reportErrors: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            // The answer of the server can contain the key, which must not be shown when it belongs to the organization.
            // What this app says itself is shown, for example that the license needs the internet again.
            CommercialRefreshError = IsLicenseManaged && ex is PolarApiException or not InvalidOperationException
                ? global::TypeWhisper.Core.Loc.T("TypeWhisper could not check this license with the licensing service. The license stays as it is. Try again later.")
                : ex.Message;
        }
        finally
        {
            IsCommercialRefreshing = false;
        }
    }

    /// <summary>
    /// Performs validate commercial if needed asynchronously.
    /// </summary>
    public async Task ValidateCommercialIfNeededAsync(CancellationToken ct = default)
    {
        if (!HasCommercialActivation)
        {
            if (CommercialStatus != LicenseStatus.Unlicensed || CommercialTier is not null || CommercialIsLifetime)
            {
                ResetCommercialState(clearSecrets: true);
                PersistStore();
                NotifyStateChanged();
            }

            return;
        }

        TrackAutomaticChecks();
        if (ChecksOnlyOnRequest) return;
        if (CommercialStatus != LicenseStatus.Active ||
            IsValidationDue(_commercialLastValidated, CommercialValidationInterval, DateTime.UtcNow))
        {
            await ValidateCommercialLicenseAsync(ct);
        }
    }

    /// <summary>
    /// Deactivates commercial license asynchronously..
    /// </summary>
    public async Task DeactivateCommercialLicenseAsync(CancellationToken ct = default)
    {
        if (!HasCommercialActivation)
            return;

        var key = _commercialLicenseKey!;
        var activationId = _commercialActivationId!;
        CommercialDeactivationError = null;

        try
        {
            await DeactivateCoreAsync(key, activationId, ct);
            ResetCommercialState(clearSecrets: true);
            PersistStore();
            NotifyStateChanged();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            if (IsPolarResourceMissing(ex))
            {
                ResetCommercialState(clearSecrets: true);
                PersistStore();
                NotifyStateChanged();
            }
            else
            {
                CommercialDeactivationError = Describe(ex);
            }
        }
    }

    /// <summary>
    /// Activates supporter key asynchronously..
    /// </summary>
    public async Task ActivateSupporterKeyAsync(string key, CancellationToken ct = default)
    {
        var trimmed = key.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        ct.ThrowIfCancellationRequested();
        IsSupporterActivating = true;
        SupporterActivationError = null;
        SupporterDeactivationError = null;
        LicenseActivationError = null;

        try
        {
            await ActivateKeyAsync(trimmed, ExpectedLicenseEntitlementKind.Supporter, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            SupporterActivationError = Describe(ex);
        }
        finally
        {
            IsSupporterActivating = false;
        }
    }

    /// <summary>
    /// Performs validate supporter asynchronously.
    /// </summary>
    public Task ValidateSupporterAsync(CancellationToken ct = default) =>
        ValidateSupporterCoreAsync(reportErrors: false, ct);

    /// <summary>
    /// Refreshes supporter license asynchronously.
    /// </summary>
    public async Task RefreshSupporterLicenseAsync(CancellationToken ct = default)
    {
        if (!HasSupporterActivation)
            return;

        IsSupporterRefreshing = true;
        SupporterRefreshError = null;

        try
        {
            await ValidateSupporterCoreAsync(reportErrors: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            SupporterRefreshError = Describe(ex);
        }
        finally
        {
            IsSupporterRefreshing = false;
        }
    }

    /// <summary>
    /// Performs validate supporter if needed asynchronously.
    /// </summary>
    public async Task ValidateSupporterIfNeededAsync(CancellationToken ct = default)
    {
        if (!HasSupporterActivation)
        {
            if (SupporterStatus != LicenseStatus.Unlicensed || SupporterTier is not null)
            {
                ResetSupporterState(clearSecrets: true);
                PersistStore();
                NotifyStateChanged();
            }

            return;
        }

        TrackAutomaticChecks();
        if (ChecksOnlyOnRequest) return;
        if (SupporterStatus != LicenseStatus.Active ||
            IsValidationDue(_supporterLastValidated, SupporterValidationInterval, DateTime.UtcNow))
        {
            await ValidateSupporterAsync(ct);
        }
    }

    /// <summary>
    /// Performs reactivate stored supporter key asynchronously.
    /// </summary>
    public async Task<bool> ReactivateStoredSupporterKeyAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_supporterLicenseKey))
            return false;

        var previousActivationId = _supporterActivationId;
        var previousStatus = SupporterStatus;
        var previousTier = SupporterTier;
        var previousLastValidated = _supporterLastValidated;

        await ActivateSupporterKeyAsync(_supporterLicenseKey, ct);
        if (SupporterStatus == LicenseStatus.Active && !string.IsNullOrWhiteSpace(_supporterActivationId))
            return true;

        _supporterActivationId = previousActivationId;
        SupporterStatus = previousStatus;
        SupporterTier = previousTier;
        _supporterLastValidated = previousLastValidated;
        PersistStore();
        NotifyStateChanged();
        return false;
    }

    /// <summary>
    /// Deactivates supporter license asynchronously..
    /// </summary>
    public async Task DeactivateSupporterLicenseAsync(CancellationToken ct = default)
    {
        if (!HasSupporterActivation)
            return;

        var key = _supporterLicenseKey!;
        var activationId = _supporterActivationId!;
        SupporterDeactivationError = null;

        try
        {
            await DeactivateCoreAsync(key, activationId, ct);
            ResetSupporterState(clearSecrets: true);
            PersistStore();
            NotifyStateChanged();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            if (IsPolarResourceMissing(ex))
            {
                ResetSupporterState(clearSecrets: true);
                PersistStore();
                NotifyStateChanged();
            }
            else
            {
                SupporterDeactivationError = Describe(ex);
            }
        }
    }

    /// <summary>
    /// Performs validate all if needed asynchronously.
    /// </summary>
    public async Task ValidateAllIfNeededAsync(CancellationToken ct = default)
    {
        await ValidateCommercialIfNeededAsync(ct);
        await ValidateSupporterIfNeededAsync(ct);
    }

    /// <summary>
    /// Remembers whether automatic checks are turned off. Once they are allowed again, a license whose last check is
    /// long ago gets the full offline allowance from that moment, so one failed check does not end it at once.
    /// </summary>
    internal void TrackAutomaticChecks()
    {
        var paused = ChecksOnlyOnRequest;
        if (paused == _checksPaused) return;
        _checksPaused = paused;
        _checksResumedAt = paused ? null : DateTime.UtcNow;
        if (HasCommercialActivation || HasSupporterActivation) PersistStore();
    }

    private bool HasAllowanceLapsed(DateTime? lastValidated, TimeSpan interval)
    {
        TrackAutomaticChecks();
        var now = DateTime.UtcNow;
        return !ChecksOnlyOnRequest
            && HasOfflineAllowanceLapsed(lastValidated, interval, now)
            && (TrustedValidationTime(_checksResumedAt, now) is not { } resumed || now - resumed > OfflineAllowance);
    }

    /// <summary>
    /// Applies a managed commercial key from machine policy: a matching activation is reused, a different one is
    /// replaced only after the new key is active, and a failed activation leaves the stored license untouched.
    /// Null or blank ends managed mode without deactivating anything.
    /// </summary>
    /// <param name="requested">
    /// Whether a user asked for this pass. While automatic online checks are turned off, only such a pass checks a
    /// stored license; a missing activation is still created on its own.
    /// </param>
    /// <returns>True when a managed key governs the commercial license, whether or not activation succeeded.</returns>
    public async Task<bool> ReconcileManagedLicenseAsync(string? managedKey, CancellationToken ct = default, bool requested = false)
    {
        var key = managedKey?.Trim();
        var managed = !string.IsNullOrEmpty(key);
        var changed = IsLicenseManaged != managed || ManagedLicenseFailed;
        IsLicenseManaged = managed;
        ManagedLicenseFailed = false;
        if (!managed)
        {
            if (changed) NotifyStateChanged();
            return false;
        }

        ct.ThrowIfCancellationRequested();
        if (IsCommercialActivating) return true;
        IsCommercialActivating = true;
        try
        {
            if (HasCommercialActivation && string.Equals(_commercialLicenseKey, key, StringComparison.Ordinal))
            {
                await CheckStoredCommercialAsync(requested, ct);
                // Only an activation that Polar confirmed as gone is created again.
                if (HasCommercialActivation) return true;
            }

            var previous = CaptureCommercialState();
            await ActivateKeyAsync(key!, ExpectedLicenseEntitlementKind.Commercial, ct);
            if (StorageError is not null)
            {
                // The replacement has no durable record, so the next launch would reload the stored activation and
                // activate once more. Release the replacement again and keep the stored activation until the store
                // is writable; the managed key stays failed and Retry applies it again.
                var replacementId = _commercialActivationId;
                RestoreCommercialState(previous);
                if (replacementId is not null) await TryDeactivateCoreAsync(key!, replacementId, ct);
                ManagedLicenseFailed = true;
                _reportFailure?.Invoke("license.managed.persist-failed", new IOException(StorageError));
                return true;
            }
            // The replaced activation is released after the new key is stored. A failure leaves it listed in Polar.
            if (previous.Key is not null && previous.ActivationId is not null && !string.Equals(previous.Key, key, StringComparison.Ordinal))
                await TryDeactivateCoreAsync(previous.Key, previous.ActivationId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            ManagedLicenseFailed = true;
            _reportFailure?.Invoke("license.managed.activate-failed", ex);
            // A rejected replacement must not stop the stored license's regular checks.
            await CheckStoredCommercialAsync(requested, ct);
        }
        finally
        {
            IsCommercialActivating = false;
            NotifyStateChanged();
        }
        return true;
    }

    // With automatic checks turned off nothing is ever due, so a request from the user always asks the service.
    private Task CheckStoredCommercialAsync(bool requested, CancellationToken ct) =>
        requested && ChecksOnlyOnRequest ? RefreshCommercialLicenseAsync(ct) : ValidateCommercialIfNeededAsync(ct);

    private readonly record struct CommercialState(
        string? Key, string? ActivationId, DateTime? LastValidated, LicenseStatus Status, CommercialLicenseTier? Tier, bool IsLifetime);

    private CommercialState CaptureCommercialState() =>
        new(_commercialLicenseKey, _commercialActivationId, _commercialLastValidated, CommercialStatus, CommercialTier, CommercialIsLifetime);

    private void RestoreCommercialState(CommercialState state)
    {
        _commercialLicenseKey = state.Key;
        _commercialActivationId = state.ActivationId;
        _commercialLastValidated = state.LastValidated;
        CommercialStatus = state.Status;
        CommercialTier = state.Tier;
        CommercialIsLifetime = state.IsLifetime;
    }

    private async Task<ActivatedLicenseEntitlement> ActivateKeyAsync(
        string key,
        ExpectedLicenseEntitlementKind expectedEntitlement,
        CancellationToken ct)
    {
        // The key this device already holds is checked. Activating it again would take a second seat.
        if (await ReuseStoredActivationAsync(key, expectedEntitlement, ct) is { } reused)
            return reused;

        var activation = await ActivateCoreAsync(key, ct);
        var activationId = activation.Id
            ?? throw LicenseFailure(LicenseFailureReason.MissingActivationId);

        try
        {
            return ApplyValidatedActivation(await ValidateCoreAsync(key, activationId, ct), key, activationId, expectedEntitlement);
        }
        catch
        {
            await TryDeactivateCoreAsync(key, activationId, ct);
            throw;
        }
    }

    // Null when no activation is stored for the key, or when Polar confirmed that it is gone. A stored activation is
    // never deactivated here: it belongs to this device and stays when the check fails.
    private async Task<ActivatedLicenseEntitlement?> ReuseStoredActivationAsync(
        string key,
        ExpectedLicenseEntitlementKind expectedEntitlement,
        CancellationToken ct)
    {
        var commercial = HasCommercialActivation && string.Equals(_commercialLicenseKey, key, StringComparison.Ordinal);
        if (!commercial && !(HasSupporterActivation && string.Equals(_supporterLicenseKey, key, StringComparison.Ordinal)))
            return null;

        var activationId = commercial ? _commercialActivationId! : _supporterActivationId!;
        try
        {
            return ApplyValidatedActivation(await ValidateCoreAsync(key, activationId, ct), key, activationId, expectedEntitlement);
        }
        catch (PolarApiException ex) when (IsPolarResourceMissing(ex))
        {
            if (commercial) ResetCommercialState(clearSecrets: true);
            else ResetSupporterState(clearSecrets: true);
            PersistStore();
            NotifyStateChanged();
            return null;
        }
    }

    private ActivatedLicenseEntitlement ApplyValidatedActivation(
        PolarValidationResponse validation,
        string key,
        string activationId,
        ExpectedLicenseEntitlementKind expectedEntitlement)
    {
        if (!string.Equals(validation.Status, "granted", StringComparison.OrdinalIgnoreCase))
            throw LicenseFailure(LicenseFailureReason.InactiveEntitlement);

        var entitlement = ClassifyGrantedValidation(validation);
        EnsureExpectedEntitlement(entitlement, expectedEntitlement);
        // The first license of this device was activated after the start, which had nothing to remember this for.
        TrackAutomaticChecks();
        ApplyActivatedEntitlement(entitlement, key, activationId);
        PersistStore();
        NotifyStateChanged();
        return entitlement;
    }

    private async Task ValidateCommercialLicenseCoreAsync(bool reportErrors, CancellationToken ct)
    {
        if (!HasCommercialActivation)
            return;

        ct.ThrowIfCancellationRequested();
        var key = _commercialLicenseKey!;
        var activationId = _commercialActivationId!;

        try
        {
            var validation = await ValidateCoreAsync(key, activationId, ct);
            ApplyStoredCommercialValidation(key, activationId, validation, reportErrors);
            CommercialActivationError = null;
            CommercialRefreshError = null;
            PersistStore();
            NotifyStateChanged();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            if (IsPolarResourceMissing(ex))
            {
                ResetCommercialState(clearSecrets: true);
                PersistStore();
                NotifyStateChanged();
                return;
            }

            _reportFailure?.Invoke("license.commercial.validate-failed", ex);
            if (CommercialStatus != LicenseStatus.Unlicensed &&
                HasAllowanceLapsed(_commercialLastValidated, CommercialValidationInterval))
            {
                // Key, activation and tier stay: the next successful check makes the license active again.
                CommercialStatus = LicenseStatus.Expired;
                CommercialRefreshError = OfflineLapsedMessage();
                PersistStore();
                NotifyStateChanged();
                if (reportErrors)
                    throw new InvalidOperationException(CommercialRefreshError, ex);
                return;
            }
            if (reportErrors)
                throw;
        }
    }

    private async Task ValidateSupporterCoreAsync(bool reportErrors, CancellationToken ct)
    {
        if (!HasSupporterActivation)
            return;

        ct.ThrowIfCancellationRequested();
        var key = _supporterLicenseKey!;
        var activationId = _supporterActivationId!;

        try
        {
            var validation = await ValidateCoreAsync(key, activationId, ct);
            ApplyStoredSupporterValidation(key, activationId, validation, reportErrors);
            SupporterActivationError = null;
            SupporterRefreshError = null;
            PersistStore();
            NotifyStateChanged();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            if (IsPolarResourceMissing(ex))
            {
                ResetSupporterState(clearSecrets: true);
                PersistStore();
                NotifyStateChanged();
                return;
            }

            _reportFailure?.Invoke("license.supporter.validate-failed", ex);
            if (SupporterStatus != LicenseStatus.Unlicensed &&
                HasAllowanceLapsed(_supporterLastValidated, SupporterValidationInterval))
            {
                // Key, activation and tier stay: the next successful check makes the license active again.
                SupporterStatus = LicenseStatus.Expired;
                SupporterRefreshError = OfflineLapsedMessage();
                PersistStore();
                NotifyStateChanged();
                if (reportErrors)
                    throw new InvalidOperationException(SupporterRefreshError, ex);
                return;
            }
            if (reportErrors)
                throw;
        }
    }

    private void ApplyStoredCommercialValidation(
        string key,
        string activationId,
        PolarValidationResponse validation,
        bool reportErrors)
    {
        if (!string.Equals(validation.Status, "granted", StringComparison.OrdinalIgnoreCase))
        {
            MarkCommercialActivationExpired();
            return;
        }

        var entitlement = TryClassifyGrantedValidation(validation);
        if (entitlement is null)
        {
            MarkCommercialActivationExpired();
            if (reportErrors)
                throw LicenseFailure(LicenseFailureReason.UnrecognizedEntitlement);
            return;
        }

        if (entitlement.Kind == ActivatedLicenseEntitlementKind.Commercial)
        {
            ApplyActivatedEntitlement(entitlement, key, activationId);
            return;
        }

        ApplyActivatedEntitlement(entitlement, key, activationId);
        ResetCommercialState(clearSecrets: true);
    }

    private void ApplyStoredSupporterValidation(
        string key,
        string activationId,
        PolarValidationResponse validation,
        bool reportErrors)
    {
        if (!string.Equals(validation.Status, "granted", StringComparison.OrdinalIgnoreCase))
        {
            MarkSupporterActivationExpired();
            return;
        }

        var entitlement = TryClassifyGrantedValidation(validation);
        if (entitlement is null)
        {
            MarkSupporterActivationExpired();
            if (reportErrors)
                throw LicenseFailure(LicenseFailureReason.UnrecognizedEntitlement);
            return;
        }

        if (entitlement.Kind == ActivatedLicenseEntitlementKind.Supporter)
        {
            ApplyActivatedEntitlement(entitlement, key, activationId);
            return;
        }

        ApplyActivatedEntitlement(entitlement, key, activationId);
        ResetSupporterState(clearSecrets: true);
    }

    private void ApplyActivatedEntitlement(ActivatedLicenseEntitlement entitlement, string key, string activationId)
    {
        switch (entitlement.Kind)
        {
            case ActivatedLicenseEntitlementKind.Commercial:
                _commercialLicenseKey = key;
                _commercialActivationId = activationId;
                CommercialStatus = LicenseStatus.Active;
                CommercialTier = entitlement.CommercialTier;
                CommercialIsLifetime = entitlement.IsLifetime;
                _commercialLastValidated = DateTime.UtcNow;
                CommercialActivationError = null;
                CommercialDeactivationError = null;
                CommercialRefreshError = null;
                break;

            case ActivatedLicenseEntitlementKind.Supporter:
                _supporterLicenseKey = key;
                _supporterActivationId = activationId;
                SupporterStatus = LicenseStatus.Active;
                SupporterTier = entitlement.SupporterTier ?? global::TypeWhisper.WinUI.Platform.SupporterTier.Bronze;
                _supporterLastValidated = DateTime.UtcNow;
                SupporterActivationError = null;
                SupporterDeactivationError = null;
                SupporterRefreshError = null;
                break;
        }
    }

    private static ActivatedLicenseEntitlement ClassifyGrantedValidation(PolarValidationResponse validation) =>
        TryClassifyGrantedValidation(validation)
        ?? throw LicenseFailure(LicenseFailureReason.UnrecognizedEntitlement);

    private static ActivatedLicenseEntitlement? TryClassifyGrantedValidation(PolarValidationResponse validation)
    {
        var benefitId = validation.ResolvedBenefitId;
        var benefitDescription = validation.ResolvedBenefitDescription;

        if (DetectCommercialTier(benefitId, benefitDescription) is { } commercialTier)
            return ActivatedLicenseEntitlement.Commercial(commercialTier, validation.ExpiresAt is null);

        if (DetectSupporterTier(benefitId, benefitDescription) is { } supporterTier)
            return ActivatedLicenseEntitlement.Supporter(supporterTier);

        return null;
    }

    private static void EnsureExpectedEntitlement(
        ActivatedLicenseEntitlement entitlement,
        ExpectedLicenseEntitlementKind expectedEntitlement)
    {
        if (expectedEntitlement == ExpectedLicenseEntitlementKind.Commercial &&
            entitlement.Kind != ActivatedLicenseEntitlementKind.Commercial)
        {
            throw LicenseFailure(LicenseFailureReason.SupporterKeyWhereCommercialExpected);
        }

        if (expectedEntitlement == ExpectedLicenseEntitlementKind.Supporter &&
            entitlement.Kind != ActivatedLicenseEntitlementKind.Supporter)
        {
            throw LicenseFailure(LicenseFailureReason.CommercialKeyWhereSupporterExpected);
        }
    }

    private void MarkCommercialActivationExpired()
    {
        CommercialStatus = LicenseStatus.Expired;
        CommercialTier = null;
        CommercialIsLifetime = false;
        _commercialLastValidated = DateTime.UtcNow;
    }

    private void MarkSupporterActivationExpired()
    {
        SupporterStatus = LicenseStatus.Expired;
        SupporterTier = null;
        _supporterLastValidated = DateTime.UtcNow;
    }

    private async Task<PolarActivationResponse> ActivateCoreAsync(string key, CancellationToken ct)
    {
        var body = new
        {
            key,
            organization_id = OrganizationId,
            // Only for people reading the list in Polar. The app knows its activation by the ID Polar returns.
            label = ActivationLabel,
            meta = new
            {
                platform = "windows",
                app_version = _appVersion,
                distribution = _distributionKind == AppDistributionKind.Store ? "store" : "direct"
            }
        };
        using var response = await PostPolarAsync("activate", body, ct);
        var json = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
            throw CreatePolarException(json, global::TypeWhisper.Core.Loc.T("Activation failed (HTTP {0})", (int)response.StatusCode), response);

        return JsonSerializer.Deserialize<PolarActivationResponse>(json)
            ?? throw LicenseFailure(LicenseFailureReason.EmptyActivationResponse);
    }

    private async Task<PolarValidationResponse> ValidateCoreAsync(string key, string activationId, CancellationToken ct)
    {
        var body = new { key, organization_id = OrganizationId, activation_id = activationId };
        using var response = await PostPolarAsync("validate", body, ct);
        var json = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
            throw CreatePolarException(json, global::TypeWhisper.Core.Loc.T("Validation failed (HTTP {0})", (int)response.StatusCode), response);

        var validation = JsonSerializer.Deserialize<PolarValidationResponse>(json)
            ?? throw LicenseFailure(LicenseFailureReason.EmptyValidationResponse);
        // Without a status this is no answer about the license, for example a page from a proxy.
        if (ChecksOnlyOnRequest && string.IsNullOrWhiteSpace(validation.Status))
            throw LicenseFailure(LicenseFailureReason.EmptyValidationResponse);
        return validation;
    }

    private static string GetAppVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0";
    }

    private async Task DeactivateCoreAsync(string key, string activationId, CancellationToken ct)
    {
        var body = new { key, organization_id = OrganizationId, activation_id = activationId };
        using var response = await PostPolarAsync("deactivate", body, ct);
        var json = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
            throw CreatePolarException(json, global::TypeWhisper.Core.Loc.T("Deactivation failed (HTTP {0})", (int)response.StatusCode), response);
    }

    private async Task<HttpResponseMessage> PostPolarAsync<T>(string operation, T body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/{operation}")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("Polar-Version", PolarApiVersion);
        return await _http.SendAsync(request, ct);
    }

    private async Task TryDeactivateCoreAsync(string key, string activationId, CancellationToken ct)
    {
        try
        {
            await DeactivateCoreAsync(key, activationId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsLicenseOperationException(ex))
        {
            _reportFailure?.Invoke("license.deactivate.failed", ex);
        }
    }

    internal static CommercialLicenseTier? DetectCommercialTier(string? benefitId, string? benefitDescription)
    {
        var normalizedBenefitId = NormalizeBenefitIdentifier(benefitId);
        if (normalizedBenefitId is not null && KnownCommercialBenefitIds.TryGetValue(normalizedBenefitId, out var tier))
            return tier;

        var description = JoinBenefitText(benefitId, benefitDescription);
        if (description.Contains("enterprise") || description.Contains("unlimited device"))
            return CommercialLicenseTier.Enterprise;
        if (description.Contains("team") || description.Contains("10 device") || description.Contains("small teams"))
            return CommercialLicenseTier.Team;
        if (description.Contains("individual") ||
            description.Contains("single-seat") ||
            description.Contains("single seat") ||
            description.Contains("freelancer") ||
            IndividualDeviceCountPattern.IsMatch(description))
        {
            return CommercialLicenseTier.Individual;
        }

        return null;
    }

    internal static SupporterTier? DetectSupporterTier(string? benefitId, string? benefitDescription)
    {
        var normalizedBenefitId = NormalizeBenefitIdentifier(benefitId);
        if (normalizedBenefitId is not null && KnownSupporterBenefitIds.TryGetValue(normalizedBenefitId, out var tier))
            return tier;

        var description = JoinBenefitText(benefitId, benefitDescription);
        if (!description.Contains("supporter") &&
            !description.Contains("bronze") &&
            !description.Contains("silver") &&
            !description.Contains("gold"))
        {
            return null;
        }

        if (description.Contains("gold")) return global::TypeWhisper.WinUI.Platform.SupporterTier.Gold;
        if (description.Contains("silver")) return global::TypeWhisper.WinUI.Platform.SupporterTier.Silver;
        if (description.Contains("bronze")) return global::TypeWhisper.WinUI.Platform.SupporterTier.Bronze;
        return global::TypeWhisper.WinUI.Platform.SupporterTier.Bronze;
    }

    private static string? NormalizeBenefitIdentifier(string? benefitId)
    {
        var normalized = benefitId?.Trim().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string JoinBenefitText(params string?[] values) =>
        string.Join(" ", values.Where(value => !string.IsNullOrWhiteSpace(value))).ToLowerInvariant();

    // What this app and the licensing service say is shown as it is. A network error speaks the language of .NET, not the user's.
    private static string Describe(Exception ex) => ex switch
    {
        HttpRequestException => global::TypeWhisper.Core.Loc.T("The server could not be reached. Check your internet connection and try again."),
        OperationCanceledException => global::TypeWhisper.Core.Loc.T("The server did not answer in time. Check your internet connection and try again."),
        _ => ex.Message
    };

    private static bool IsLicenseOperationException(Exception ex) =>
        ex is HttpRequestException
            or InvalidOperationException
            or JsonException
            or NotSupportedException
            or OperationCanceledException;

    // The last successful check, unless it lies ahead of the clock: such a time was not written by a check.
    internal static DateTime? TrustedValidationTime(DateTime? lastValidated, DateTime utcNow) =>
        lastValidated is { } last && ToUtc(last) <= utcNow + ValidationClockSkew ? ToUtc(last) : null;

    internal static bool IsValidationDue(DateTime? lastValidated, TimeSpan interval, DateTime utcNow) =>
        TrustedValidationTime(lastValidated, utcNow) is not { } last || utcNow - last > interval;

    internal static bool HasOfflineAllowanceLapsed(DateTime? lastValidated, TimeSpan interval, DateTime utcNow) =>
        TrustedValidationTime(lastValidated, utcNow) is not { } last || utcNow - last > interval + OfflineAllowance;

    private static DateTime ToUtc(DateTime value) => value.Kind == DateTimeKind.Local ? value.ToUniversalTime()
        : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static string OfflineLapsedMessage() =>
        global::TypeWhisper.Core.Loc.T("TypeWhisper could not check this license with the licensing service for too long. Connect to the internet and select Refresh status to use it again.");

    // Check times are written in UTC with an offset ("o"); reading them back keeps them in UTC, so comparisons
    // with DateTime.UtcNow do not shift by the local time zone.
    internal static DateTime? ParseValidationTime(string? value) =>
        DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    private static string ResolveDataFilePath(string dataPath, string fileName)
    {
        var root = Path.GetFullPath(dataPath);
        var path = Path.GetFullPath(fileName, root);
        var relative = Path.GetRelativePath(root, path);
        if (relative == "." ||
            (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative)))
        {
            return path;
        }

        throw new InvalidOperationException("License data path must stay inside the configured data directory.");
    }

    private static PolarApiException CreatePolarException(string? json, string fallback, HttpResponseMessage response)
    {
        PolarErrorResponse? error = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(json))
                error = JsonSerializer.Deserialize<PolarErrorResponse>(json);
        }
        catch (JsonException)
        {
            // Ignore malformed responses and fall back.
        }

        var detail = error?.Detail.ValueKind == JsonValueKind.String ? error.Detail.GetString() : null;
        var apiVersion = response.Headers.TryGetValues("Polar-Version", out var versions)
            ? string.Join(",", versions)
            : null;
        var message = !string.IsNullOrWhiteSpace(detail) ? detail
            : !string.IsNullOrWhiteSpace(error?.Error) ? error.Error
            : !string.IsNullOrWhiteSpace(error?.Type) ? error.Type
            : fallback;
        var exception = new PolarApiException(message, (int)response.StatusCode, detail, error?.Type, error?.Error, apiVersion);

        // Version routing failures and unknown 404s must never erase stored activations.
        if (exception.StatusCode == 404 && !IsPolarResourceMissing(exception))
            return new PolarApiException(Loc.Instance["License.ApiCompatibilityError"], exception.StatusCode,
                detail, error?.Type, error?.Error, apiVersion);

        return exception;
    }

    // Polar uses this structured error for missing keys/activations and revoked/expired keys.
    // Require confirmation that the pinned contract actually handled the request.
    private static bool IsPolarResourceMissing(Exception ex) =>
        ex is PolarApiException { StatusCode: 404, Error: "ResourceNotFound", ApiVersion: PolarApiVersion };

    private void ResetCommercialState(bool clearSecrets)
    {
        CommercialStatus = LicenseStatus.Unlicensed;
        CommercialTier = null;
        CommercialIsLifetime = false;
        CommercialActivationError = null;
        CommercialDeactivationError = null;
        CommercialRefreshError = null;
        _commercialLastValidated = null;

        if (clearSecrets)
        {
            _commercialLicenseKey = null;
            _commercialActivationId = null;
        }
    }

    private void ResetSupporterState(bool clearSecrets)
    {
        SupporterStatus = LicenseStatus.Unlicensed;
        SupporterTier = null;
        SupporterActivationError = null;
        SupporterDeactivationError = null;
        SupporterRefreshError = null;
        _supporterLastValidated = null;

        if (clearSecrets)
        {
            _supporterLicenseKey = null;
            _supporterActivationId = null;
        }
    }

    private void PersistStore()
    {
        if (_suppressPersistence)
            return;

        WriteStore();
    }

    // Returns whether the encrypted store now holds the current state.
    private bool WriteStore()
    {
        try
        {
            var data = new LicenseStoreData
            {
                UserType = UserType.ToString(),
                Commercial = BuildStoredCredential(
                    _commercialLicenseKey,
                    _commercialActivationId,
                    CommercialStatus,
                    CommercialTier?.ToString(),
                    CommercialIsLifetime,
                    _commercialLastValidated),
                Supporter = BuildStoredCredential(
                    _supporterLicenseKey,
                    _supporterActivationId,
                    SupporterStatus,
                    SupporterTier?.ToString(),
                    false,
                    _supporterLastValidated),
                ChecksPaused = _checksPaused ? true : null,
                ChecksResumedAt = _checksResumedAt?.ToString("o"),
            };

            var json = JsonSerializer.Serialize(data);
            var protectedPayload = Protect(json);
            Directory.CreateDirectory(Path.GetDirectoryName(_credentialPath)!);
            File.WriteAllText(_credentialPath, protectedPayload, Encoding.UTF8);
            StorageError = null;
            return true;
        }
        catch (Exception ex)
        {
            StorageError = global::TypeWhisper.Core.Loc.T("License changes could not be saved on this device. Keep your key and retry before closing the app.");
            _reportFailure?.Invoke("license.store.save-failed", ex);
            return false;
        }
    }

    private static StoredCredential? BuildStoredCredential(
        string? key,
        string? activationId,
        LicenseStatus status,
        string? tier,
        bool isLifetime,
        DateTime? lastValidated)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(activationId))
            return null;

        return new StoredCredential
        {
            Key = key,
            ActivationId = activationId,
            Status = status.ToString(),
            Tier = tier,
            IsLifetime = isLifetime,
            LastValidated = lastValidated?.ToString("o"),
        };
    }

    private void LoadStore()
    {
        _suppressPersistence = true;

        try
        {
            if (TryLoadEncryptedStore())
            {
                // An earlier migration wrote the encrypted store but left the plain-text file behind.
                DeleteLegacyStore();
                return;
            }

            TryMigrateLegacyStore();
        }
        finally
        {
            _suppressPersistence = false;
        }
    }

    private bool TryLoadEncryptedStore()
    {
        if (!File.Exists(_credentialPath))
            return false;

        try
        {
            var raw = File.ReadAllText(_credentialPath, Encoding.UTF8);
            var json = Unprotect(raw);
            var data = JsonSerializer.Deserialize<LicenseStoreData>(json);
            if (data is null)
                return false;

            ApplyStore(data);
            return true;
        }
        catch (Exception ex)
        {
            _reportFailure?.Invoke("license.store.load-failed", ex);
            return false;
        }
    }

    private void TryMigrateLegacyStore()
    {
        if (!File.Exists(_legacyCredentialPath))
            return;

        try
        {
            var json = File.ReadAllText(_legacyCredentialPath, Encoding.UTF8);
            var legacy = JsonSerializer.Deserialize<LegacyLicenseData>(json);
            if (legacy is null || string.IsNullOrWhiteSpace(legacy.Key) || string.IsNullOrWhiteSpace(legacy.ActivationId))
                return;

            _supporterLicenseKey = legacy.Key;
            _supporterActivationId = legacy.ActivationId;
            SupporterStatus = Enum.TryParse<LicenseStatus>(legacy.Status, out var status)
                ? status
                : LicenseStatus.Unlicensed;
            SupporterTier = Enum.TryParse<SupporterTier>(legacy.Tier, out var tier)
                ? NormalizePersistedSupporterTier(tier, SupporterStatus)
                : null;
            _supporterLastValidated = ParseValidationTime(legacy.LastValidated);

            // Loading suppresses ordinary saves, so the migration writes the store itself. The plain-text file
            // holds the key unencrypted and goes once the encrypted copy is written.
            if (WriteStore())
                DeleteLegacyStore();
        }
        catch (Exception ex)
        {
            _reportFailure?.Invoke("license.store.migrate-failed", ex);
        }
    }

    // Deleted rather than moved to the recycle bin: the file holds the license key in plain text, and the
    // encrypted store keeps everything it contained.
    private void DeleteLegacyStore()
    {
        try
        {
            if (File.Exists(_legacyCredentialPath))
                File.Delete(_legacyCredentialPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _reportFailure?.Invoke("license.store.legacy-delete-failed", ex);
        }
    }

    private void ApplyStore(LicenseStoreData data)
    {
        UserType = Enum.TryParse<LicenseUserType>(data.UserType, out var userType)
            ? userType
            : LicenseUserType.PrivateUser;
        _checksPaused = data.ChecksPaused == true;
        _checksResumedAt = ParseValidationTime(data.ChecksResumedAt);

        if (data.Commercial is { } commercial)
        {
            _commercialLicenseKey = commercial.Key;
            _commercialActivationId = commercial.ActivationId;
            CommercialStatus = Enum.TryParse<LicenseStatus>(commercial.Status, out var commercialStatus)
                ? commercialStatus
                : LicenseStatus.Unlicensed;
            CommercialTier = Enum.TryParse<CommercialLicenseTier>(commercial.Tier, out var commercialTier)
                ? commercialTier
                : null;
            CommercialIsLifetime = commercial.IsLifetime;
            _commercialLastValidated = ParseValidationTime(commercial.LastValidated);
        }

        if (data.Supporter is { } supporter)
        {
            _supporterLicenseKey = supporter.Key;
            _supporterActivationId = supporter.ActivationId;
            SupporterStatus = Enum.TryParse<LicenseStatus>(supporter.Status, out var supporterStatus)
                ? supporterStatus
                : LicenseStatus.Unlicensed;
            SupporterTier = Enum.TryParse<SupporterTier>(supporter.Tier, out var supporterTier)
                ? NormalizePersistedSupporterTier(supporterTier, SupporterStatus)
                : null;
            _supporterLastValidated = ParseValidationTime(supporter.LastValidated);
        }
    }

    private static string Protect(string plainText)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var encrypted = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    private static string Unprotect(string encrypted)
    {
        var bytes = Convert.FromBase64String(encrypted);
        var decrypted = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(decrypted);
    }

    private static SupporterTier? NormalizePersistedSupporterTier(SupporterTier tier, LicenseStatus status) =>
        tier == global::TypeWhisper.WinUI.Platform.SupporterTier.None && status == LicenseStatus.Active
            ? global::TypeWhisper.WinUI.Platform.SupporterTier.Bronze
            : tier;

    private void NotifyStateChanged() => StatusChanged?.Invoke();

    private void OnLicenseStateChanged()
    {
        if (!_suppressPersistence)
            NotifyStateChanged();
    }

    private sealed record LicenseStoreData
    {
        [JsonPropertyName("userType")] public string? UserType { get; init; }
        [JsonPropertyName("commercial")] public StoredCredential? Commercial { get; init; }
        [JsonPropertyName("supporter")] public StoredCredential? Supporter { get; init; }
        [JsonPropertyName("checksPaused"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ChecksPaused { get; init; }
        [JsonPropertyName("checksResumedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ChecksResumedAt { get; init; }
    }

    private sealed record StoredCredential
    {
        [JsonPropertyName("key")] public string? Key { get; init; }
        [JsonPropertyName("activationId")] public string? ActivationId { get; init; }
        [JsonPropertyName("status")] public string? Status { get; init; }
        [JsonPropertyName("tier")] public string? Tier { get; init; }
        [JsonPropertyName("isLifetime")] public bool IsLifetime { get; init; }
        [JsonPropertyName("lastValidated")] public string? LastValidated { get; init; }
    }

    private sealed record LegacyLicenseData
    {
        [JsonPropertyName("key")] public string? Key { get; init; }
        [JsonPropertyName("activationId")] public string? ActivationId { get; init; }
        [JsonPropertyName("status")] public string? Status { get; init; }
        [JsonPropertyName("tier")] public string? Tier { get; init; }
        [JsonPropertyName("isLifetime")] public bool IsLifetime { get; init; }
        [JsonPropertyName("lastValidated")] public string? LastValidated { get; init; }
    }

    private sealed record PolarActivationResponse
    {
        [JsonPropertyName("id")] public string? Id { get; init; }
    }

    private sealed record PolarValidationResponse
    {
        [JsonPropertyName("id")] public string? Id { get; init; }
        [JsonPropertyName("status")] public string? Status { get; init; }
        [JsonPropertyName("expires_at")] public string? ExpiresAt { get; init; }
        [JsonPropertyName("benefit_id")] public string? BenefitId { get; init; }
        [JsonPropertyName("benefit")] public PolarBenefit? Benefit { get; init; }

        /// <summary>
        /// Gets the resolved benefit id.
        /// </summary>
        public string? ResolvedBenefitId => Benefit?.Id ?? BenefitId;
        /// <summary>
        /// Gets the resolved benefit description.
        /// </summary>
        public string? ResolvedBenefitDescription => Benefit?.Description;
    }

    private sealed record PolarBenefit
    {
        [JsonPropertyName("id")] public string? Id { get; init; }
        [JsonPropertyName("description")] public string? Description { get; init; }
    }

    private sealed record PolarErrorResponse
    {
        [JsonPropertyName("detail")] public JsonElement Detail { get; init; }
        [JsonPropertyName("type")] public string? Type { get; init; }
        [JsonPropertyName("error")] public string? Error { get; init; }
    }

    private enum ExpectedLicenseEntitlementKind
    {
        Any,
        Commercial,
        Supporter,
    }

    // Every user-facing license string lives in LicenseStrings.json; these tables keep the keys in one place.
    private static readonly Dictionary<CommercialLicenseTier, string> CommercialTierNameKeys = new()
    {
        [CommercialLicenseTier.Individual] = "License.TierIndividualName",
        [CommercialLicenseTier.Team] = "License.TierTeamName",
        [CommercialLicenseTier.Enterprise] = "License.TierEnterpriseName",
    };

    private static readonly Dictionary<SupporterTier, string> SupporterTierNameKeys = new()
    {
        [global::TypeWhisper.WinUI.Platform.SupporterTier.Bronze] = "License.SupporterBronzeName",
        [global::TypeWhisper.WinUI.Platform.SupporterTier.Silver] = "License.SupporterSilverName",
        [global::TypeWhisper.WinUI.Platform.SupporterTier.Gold] = "License.SupporterGoldName",
    };

    private static string? DisplayNameFor<TTier>(TTier? tier, Dictionary<TTier, string> nameKeys)
        where TTier : struct, Enum =>
        tier is { } value && nameKeys.TryGetValue(value, out var textKey) ? Loc.Instance[textKey] : null;

    private enum LicenseFailureReason
    {
        MissingActivationId,
        InactiveEntitlement,
        UnrecognizedEntitlement,
        SupporterKeyWhereCommercialExpected,
        CommercialKeyWhereSupporterExpected,
        EmptyActivationResponse,
        EmptyValidationResponse,
    }

    private static InvalidOperationException LicenseFailure(LicenseFailureReason reason)
    {
        var textKey = reason switch
        {
            LicenseFailureReason.MissingActivationId => "License.ActivationMissingId",
            LicenseFailureReason.InactiveEntitlement => "License.EntitlementInactive",
            LicenseFailureReason.UnrecognizedEntitlement => "License.UnknownEntitlement",
            LicenseFailureReason.SupporterKeyWhereCommercialExpected => "License.SupporterKeyForCommercial",
            LicenseFailureReason.CommercialKeyWhereSupporterExpected => "License.CommercialKeyForSupporter",
            LicenseFailureReason.EmptyActivationResponse => "License.ActivationEmptyResponse",
            LicenseFailureReason.EmptyValidationResponse => "License.ValidationEmptyResponse",
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
        };
        return new InvalidOperationException(Loc.Instance[textKey]);
    }

    private sealed class PolarApiException : InvalidOperationException
    {
        /// <summary>
        /// Performs polar api exception.
        /// </summary>
        public PolarApiException(string message, int statusCode, string? detail, string? type, string? error, string? apiVersion)
            : base(message)
        {
            StatusCode = statusCode;
            Detail = detail;
            Type = type;
            Error = error;
            ApiVersion = apiVersion;
        }

        /// <summary>
        /// Gets the provider or HTTP status code associated with the result.
        /// </summary>
        public int StatusCode { get; }
        /// <summary>
        /// Gets the detail.
        /// </summary>
        public string? Detail { get; }
        /// <summary>
        /// Gets the type.
        /// </summary>
        public string? Type { get; }
        public string? Error { get; }
        public string? ApiVersion { get; }
    }
}

/// <summary>
/// Lists the supported license user type values.
/// </summary>
public enum LicenseUserType
{
    /// <summary>
    /// Represents the private user option.
    /// </summary>
    PrivateUser,
    /// <summary>
    /// Represents the business option.
    /// </summary>
    Business,
}

/// <summary>
/// Lists the supported license status values.
/// </summary>
public enum LicenseStatus
{
    /// <summary>
    /// Represents the unlicensed option.
    /// </summary>
    Unlicensed,
    /// <summary>
    /// Represents the active option.
    /// </summary>
    Active,
    /// <summary>
    /// Represents the expired option.
    /// </summary>
    Expired,
}

/// <summary>
/// Lists the supported commercial license tier values.
/// </summary>
public enum CommercialLicenseTier
{
    /// <summary>
    /// Represents the individual option.
    /// </summary>
    Individual,
    /// <summary>
    /// Represents the team option.
    /// </summary>
    Team,
    /// <summary>
    /// Represents the enterprise option.
    /// </summary>
    Enterprise,
}

/// <summary>
/// Lists the supported supporter tier values.
/// </summary>
public enum SupporterTier
{
    /// <summary>
    /// Represents the none option.
    /// </summary>
    None,
    /// <summary>
    /// Represents the bronze option.
    /// </summary>
    Bronze,
    /// <summary>
    /// Represents the silver option.
    /// </summary>
    Silver,
    /// <summary>
    /// Represents the gold option.
    /// </summary>
    Gold,
}

/// <summary>
/// Lists the supported activated license entitlement kind values.
/// </summary>
public enum ActivatedLicenseEntitlementKind
{
    /// <summary>
    /// Represents the commercial option.
    /// </summary>
    Commercial,
    /// <summary>
    /// Represents the supporter option.
    /// </summary>
    Supporter,
}

/// <summary>
/// Represents activated license entitlement data.
/// </summary>
/// <param name="Kind">Kind supplied to the member.</param>
/// <param name="CommercialTier">Commercial tier supplied to the member.</param>
/// <param name="SupporterTier">Supporter tier supplied to the member.</param>
/// <param name="IsLifetime">Is lifetime supplied to the member.</param>
public sealed record ActivatedLicenseEntitlement(
    ActivatedLicenseEntitlementKind Kind,
    CommercialLicenseTier? CommercialTier = null,
    SupporterTier? SupporterTier = null,
    bool IsLifetime = false)
{
    /// <summary>
    /// Performs commercial.
    /// </summary>
    public static ActivatedLicenseEntitlement Commercial(CommercialLicenseTier tier, bool isLifetime) =>
        new(ActivatedLicenseEntitlementKind.Commercial, tier, null, isLifetime);

    /// <summary>
    /// Performs supporter.
    /// </summary>
    public static ActivatedLicenseEntitlement Supporter(SupporterTier tier) =>
        new(ActivatedLicenseEntitlementKind.Supporter, null, tier);
}

/// <summary>
/// Represents supporter claim proof data.
/// </summary>
/// <param name="Key">Key supplied to the member.</param>
/// <param name="ActivationId">Activation id supplied to the member.</param>
/// <param name="Tier">Tier supplied to the member.</param>
public sealed record SupporterClaimProof(string Key, string ActivationId, SupporterTier Tier);
