using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.OpenAi;

internal enum OpenAiChatGptStatus
{
    SignedOut,
    /// <summary>Signed in before 1.3.0, with a login OpenAI meant for its own apps.</summary>
    SignInChanged,
    SignInEnded,
    PlanUsageNotAllowed,
    Connected
}

/// <summary>
/// The user's ChatGPT sign-in: registers TypeWhisper with OpenAI, keeps the tokens in the host's protected storage
/// and renews them.
/// </summary>
/// <param name="httpClient">Sends the requests to OpenAI.</param>
/// <param name="clock">The current time.</param>
/// <param name="changed">Runs after the user signed in or out and after OpenAI ended or limited the sign-in.</param>
internal sealed class OpenAiChatGptAccount(HttpClient httpClient, TimeProvider clock, Action changed)
{
    /// <summary>
    /// TypeWhisper's registration with one workspace of a ChatGPT account. It outlives a sign-out, so that signing in
    /// again does not register TypeWhisper a second time.
    /// </summary>
    /// <param name="ClientId">Issued by OpenAI.</param>
    /// <param name="Subject">OpenAI's ID of the account. Registrations for several workspaces share it.</param>
    /// <param name="Email">Shown in the settings.</param>
    /// <param name="IdToken">Tells OpenAI which account signs in again. Removed on sign-out.</param>
    /// <param name="Number">Tells registrations of the same account apart, because OpenAI does not name the workspace.</param>
    internal sealed record Registration(string ClientId, string Subject, string? Email, string? IdToken, int Number = 1)
    {
        [JsonIgnore]
        public string? Name => Number > 1 && Email is not null ? $"{Email} #{Number}" : Email;
    }

    internal sealed record Credentials(string ClientId, string AccessToken, string? RefreshToken, IReadOnlyList<string> Scopes,
        DateTimeOffset ExpiresAt)
    {
        [JsonIgnore]
        public bool AllowsPlanUsage => Scopes.Contains(OpenAiChatGptService.PlanUsageScope);
        [JsonIgnore]
        public Token Token => new(AccessToken, ClientId);
    }

    /// <summary>An access token and the registration, and with it the account, it belongs to.</summary>
    internal sealed record Token(string Value, string ClientId);

    /// <summary>Kept as one secret: a renewed access token and its new refresh token belong together.</summary>
    internal sealed record Stored
    {
        /// <summary>Identifies this PC to OpenAI. Stays the same for every account and sign-in.</summary>
        public string? HostId { get; init; }
        /// <summary>The account used last comes first.</summary>
        public IReadOnlyList<Registration> Registrations { get; init; } = [];
        /// <summary>Issued by a registration that did not finish. The next attempt continues with it.</summary>
        public string? PendingClientId { get; init; }
        public Credentials? Credentials { get; init; }
        /// <summary>Why the user is signed out, unless they did it themselves.</summary>
        public OpenAiChatGptStatus SignedOutStatus { get; init; }
        public bool LegacyLoginRemoved { get; init; }
    }

    internal const string StorageKey = "chatgpt-login";
    private const string LegacySessionKey = "chatgpt-session";
    private static readonly string[] LegacyTokenKeys = ["oauth-access-token", "oauth-refresh-token", "oauth-id-token"];
    private static readonly string[] LegacySettingKeys = ["oauthAccountID", "oauthPlanType", "oauthExpiresAt"];
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly Lock _sync = new();
    // One write at a time, so the newest state is also the last one written.
    private readonly SemaphoreSlim _storage = new(1, 1);
    // Everything below is guarded by _sync.
    private IPluginHostServices? _host;
    private Stored _stored = new();
    private Task<Token>? _renewal;
    // The host did not take the last change, so its storage may hold an older state or none.
    private bool _isUnsaved;
    private string? _limitedClientId;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        var stored = new Stored();
        if (await host.LoadSecretAsync(StorageKey) is { Length: > 0 } secret)
        {
            try { stored = JsonSerializer.Deserialize<Stored>(secret) ?? stored; }
            catch (JsonException) { host.Log(PluginLogLevel.Warning, "The stored ChatGPT sign-in is damaged; sign in again."); }
        }
        lock (_sync) (_host, _stored, _isUnsaved) = (host, stored, false);
        if (!stored.LegacyLoginRemoved) await RemoveLegacyLoginAsync(host);
    }

    public async Task DeactivateAsync()
    {
        Task? renewal;
        lock (_sync) renewal = _renewal;
        // A renewal uses up the refresh token, so its result has to be saved. It ends after RequestTimeout at the latest.
        if (renewal is not null) await renewal.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await SaveAgainIfNeededAsync();
        lock (_sync) _host = null;
    }

    /// <summary>
    /// The earlier tokens belong to OpenAI's own Codex app, and an imported login shares them with it. They are only
    /// deleted here: revoking them could sign the user out of Codex.
    /// </summary>
    private async Task RemoveLegacyLoginAsync(IPluginHostServices host)
    {
        var session = await host.LoadSecretAsync(LegacySessionKey);
        var wasSignedIn = session is not null && LegacySessionHasTokens(session);
        var isRemoved = true;
        try
        {
            foreach (var key in LegacyTokenKeys)
            {
                if (await host.LoadSecretAsync(key) is not { } token) continue;
                // The session replaced the separate tokens, so they only count without one.
                wasSignedIn |= session is null && !string.IsNullOrWhiteSpace(token);
                await host.DeleteSecretAsync(key);
            }
            if (session is not null) await host.DeleteSecretAsync(LegacySessionKey);
            foreach (var key in LegacySettingKeys.Where(key => host.GetSetting<object>(key) is not null))
                host.SetSetting<object?>(key, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The next activation tries again.
            isRemoved = false;
            host.Log(PluginLogLevel.Warning, "Could not delete an earlier ChatGPT login.");
        }

        lock (_sync)
        {
            _stored = _stored with { LegacyLoginRemoved = isRemoved };
            if (wasSignedIn && _stored.Credentials is null)
                _stored = _stored with { SignedOutStatus = OpenAiChatGptStatus.SignInChanged };
        }
        if (wasSignedIn) await SaveOrLogAsync();
    }

    private static bool LegacySessionHasTokens(string session)
    {
        try
        {
            using var json = JsonDocument.Parse(session);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("RefreshToken", out var token) && !string.IsNullOrWhiteSpace(token.GetString());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
    }

    // State

    public OpenAiChatGptStatus Status
    {
        get { lock (_sync) return StatusOf(_stored); }
    }

    private static OpenAiChatGptStatus StatusOf(Stored stored) => stored.Credentials switch
    {
        null => stored.SignedOutStatus,
        { AllowsPlanUsage: true } => OpenAiChatGptStatus.Connected,
        _ => OpenAiChatGptStatus.PlanUsageNotAllowed
    };

    public IReadOnlyList<Registration> Registrations
    {
        get { lock (_sync) return _stored.Registrations; }
    }

    /// <summary>The registration whose tokens are in use.</summary>
    public Registration? ActiveRegistration
    {
        get { lock (_sync) return _stored.Registrations.FirstOrDefault(registration => registration.ClientId == _stored.Credentials?.ClientId); }
    }

    /// <summary>Whether the last request ended at the plan's limit or at the one set for TypeWhisper.</summary>
    public bool IsUsageLimitReached
    {
        get { lock (_sync) return _limitedClientId is not null && _limitedClientId == _stored.Credentials?.ClientId; }
    }

    /// <summary>A late reply for another account says nothing about the one in use.</summary>
    public void SetUsageLimitReached(string clientId, bool isReached)
    {
        lock (_sync)
            if (clientId == _stored.Credentials?.ClientId) _limitedClientId = isReached ? clientId : null;
    }

    /// <summary>Changes nothing when the host does not save it.</summary>
    /// <param name="change">Returns the new state.</param>
    /// <param name="ct">
    /// Checked in the same step, so a cancellation comes either before the change and prevents it, or after it.
    /// </param>
    private async Task UpdateAsync(Func<Stored, Stored> change, CancellationToken ct = default)
    {
        Stored before, after;
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            if (_host is null) throw new OperationCanceledException();
            before = _stored;
            after = _stored = change(before);
        }
        try { await SaveAsync(); }
        catch
        {
            lock (_sync) if (ReferenceEquals(_stored, after)) _stored = before;
            throw;
        }
    }

    private async Task SaveAsync()
    {
        await _storage.WaitAsync();
        try
        {
            IPluginHostServices? host;
            Stored stored;
            lock (_sync) (host, stored) = (_host, _stored);
            if (host is null) return;
            lock (_sync) _isUnsaved = true;
            await host.StoreSecretAsync(StorageKey, JsonSerializer.Serialize(stored));
            // The state may have changed again while it was written.
            lock (_sync) if (ReferenceEquals(_stored, stored)) _isUnsaved = false;
        }
        finally { _storage.Release(); }
    }

    private async Task SaveOrLogAsync()
    {
        try { await SaveAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Log("Could not save the ChatGPT sign-in."); }
    }

    /// <summary>A failed save does not stop the request, which has its token. Later ones try to save again.</summary>
    private async Task SaveAgainIfNeededAsync()
    {
        bool isUnsaved;
        lock (_sync) isUnsaved = _isUnsaved;
        if (isUnsaved) await SaveOrLogAsync();
    }

    private void Log(string message)
    {
        IPluginHostServices? host;
        lock (_sync) host = _host;
        host?.Log(PluginLogLevel.Warning, message);
    }

    // Sign-in

    /// <summary>
    /// Signs in in the user's browser. Without a registration, TypeWhisper is registered with the account the user
    /// picks there.
    /// </summary>
    /// <param name="registration">The known account to sign in with again.</param>
    /// <param name="asksForConsent">Shows OpenAI's permission page again after plan usage was declined.</param>
    /// <param name="page">The page the browser shows at the end, with the reason when the sign-in failed.</param>
    /// <param name="openBrowser">Opens OpenAI's sign-in page.</param>
    /// <param name="ct">Ends the sign-in.</param>
    public async Task SignInAsync(Registration? registration, bool asksForConsent, Func<OpenAiChatGptException?, string> page,
        Action<Uri> openBrowser, CancellationToken ct)
    {
        var attempt = new OpenAiSignInAttempt();
        using var server = new OpenAiSignInServer(attempt.State, page);
        var redirectUri = OpenAiChatGptService.RedirectUri(server.Port);
        var hostId = await HostIdAsync(ct);
        string? requestedClientId;
        lock (_sync) requestedClientId = registration?.ClientId ?? _stored.PendingClientId;
        openBrowser(attempt.AuthorizationUri(requestedClientId, hostId, redirectUri, registration?.IdToken, registration?.Email, asksForConsent));

        OpenAiSignInCallback callback;
        try { callback = await server.WaitAsync(ct); }
        catch (OpenAiChatGptException ex) when (ex.Error == OpenAiChatGptError.SignInFailed)
        {
            // OpenAI may not accept the unfinished registration anymore: the next attempt starts over.
            await UpdateOrLogAsync(stored => stored with { PendingClientId = null });
            throw;
        }

        if (requestedClientId is null
            ? callback.ClientId is null or OpenAiChatGptService.RegistrationClientId
            : callback.ClientId is not null && callback.ClientId != requestedClientId)
            throw new OpenAiChatGptException(OpenAiChatGptError.SignInFailed);
        var clientId = requestedClientId ?? callback.ClientId!;
        if (requestedClientId is null) await UpdateOrThrowAsync(stored => stored with { PendingClientId = clientId }, ct);

        TokenResponse tokens;
        try
        {
            tokens = await RequestTokensAsync(ct,
                ("grant_type", "authorization_code"),
                ("client_id", clientId),
                ("code", callback.Code),
                ("code_verifier", attempt.Verifier),
                ("redirect_uri", redirectUri),
                ("resource", OpenAiChatGptService.Resource));
        }
        catch (TokenRefusedException ex)
        {
            if (ex.ClientRemoved)
                await UpdateOrLogAsync(stored => Without(stored, clientId) with { PendingClientId = null });
            throw new OpenAiChatGptException(OpenAiChatGptError.SignInFailed);
        }
        if (tokens.IdToken is null) throw new OpenAiChatGptException(OpenAiChatGptError.SignInFailed);
        var identity = OpenAiIdToken.Verify(tokens.IdToken, await SigningKeysAsync(ct), clientId, attempt.Nonce, clock.GetUtcNow());
        if (registration is not null && registration.Subject != identity.Subject)
            throw new OpenAiChatGptException(OpenAiChatGptError.DifferentAccount);

        var credentials = new Credentials(clientId, tokens.AccessToken, tokens.RefreshToken,
            // OAuth leaves the scopes out when all of the requested ones were granted.
            tokens.Scopes ?? OpenAiChatGptService.Scopes.Split(' '), tokens.ExpiresAt(clock.GetUtcNow()));
        await UpdateOrThrowAsync(stored => stored with
        {
            Registrations =
            [
                new(clientId, identity.Subject, identity.Email, tokens.IdToken, NumberFor(clientId, identity.Subject, stored.Registrations)),
                .. stored.Registrations.Where(known => known.ClientId != clientId)
            ],
            Credentials = credentials,
            PendingClientId = registration is null ? null : stored.PendingClientId,
            SignedOutStatus = OpenAiChatGptStatus.SignedOut
        }, ct);
        SetUsageLimitReached(clientId, false);
        changed();
    }

    /// <summary>
    /// Signs out on this PC and ends the session at OpenAI. Returns whether OpenAI confirmed that. Throws when the
    /// tokens could not be deleted. Then the account stays connected, so that the user can try again.
    /// </summary>
    public async Task<bool> SignOutAsync(CancellationToken ct)
    {
        Task? renewal;
        lock (_sync) renewal = _renewal;
        // A renewal in progress replaces the refresh token that has to be revoked.
        if (renewal is not null) await renewal.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        ct.ThrowIfCancellationRequested();

        Credentials? credentials;
        lock (_sync) credentials = _stored.Credentials;
        try
        {
            await UpdateAsync(stored => stored with
            {
                Credentials = null,
                SignedOutStatus = OpenAiChatGptStatus.SignedOut,
                Registrations = [.. stored.Registrations.Select(known =>
                    known.ClientId == credentials?.ClientId ? known with { IdToken = null } : known)]
            }, ct);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            Log("Could not delete the ChatGPT sign-in.");
            throw new OpenAiChatGptException(OpenAiChatGptError.SignOutFailed);
        }
        changed();

        if (credentials?.RefreshToken is not { } refreshToken) return true;
        try
        {
            using var request = OpenAiChatGptService.FormRequest(OpenAiChatGptService.RevokeUrl,
                ("token", refreshToken),
                ("token_type_hint", "refresh_token"),
                ("client_id", credentials.ClientId));
            using var response = await OpenAiApiTransport.SendAsync(httpClient, request, RequestTimeout, ct);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is PluginRequestException or OperationCanceledException) { return false; }
    }

    private static int NumberFor(string clientId, string subject, IReadOnlyList<Registration> registrations) =>
        registrations.FirstOrDefault(known => known.ClientId == clientId)?.Number
            ?? registrations.Where(known => known.Subject == subject).Select(known => known.Number).DefaultIfEmpty().Max() + 1;

    private static Stored Without(Stored stored, string clientId) =>
        stored with { Registrations = [.. stored.Registrations.Where(known => known.ClientId != clientId)] };

    private async Task<string> HostIdAsync(CancellationToken ct)
    {
        lock (_sync) if (_stored.HostId is { } known) return known;
        var hostId = $"urn:uuid:{Guid.NewGuid()}";
        await UpdateOrThrowAsync(stored => stored with { HostId = hostId }, ct);
        return hostId;
    }

    private async Task UpdateOrThrowAsync(Func<Stored, Stored> change, CancellationToken ct)
    {
        try { await UpdateAsync(change, ct); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            Log("Could not save the ChatGPT sign-in.");
            throw new OpenAiChatGptException(OpenAiChatGptError.SignInNotSaved);
        }
    }

    private async Task UpdateOrLogAsync(Func<Stored, Stored> change)
    {
        try { await UpdateAsync(change); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Log("Could not save the ChatGPT sign-in."); }
    }

    private async Task<string> SigningKeysAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, OpenAiChatGptService.SigningKeysUrl);
        using var response = await OpenAiApiTransport.SendAsync(httpClient, request, RequestTimeout, ct);
        return response.StatusCode == HttpStatusCode.OK
            ? await response.Content.ReadAsStringAsync(ct)
            : throw new OpenAiChatGptException(OpenAiChatGptError.SignInFailed);
    }

    // Tokens

    /// <summary>A token for the next request, renewed when it is about to expire.</summary>
    /// <param name="rejected">
    /// A token OpenAI did not accept although it had not expired. Its request does not move on to another account.
    /// </param>
    /// <param name="ct">Ends the wait. A renewal goes on, because it uses up the refresh token.</param>
    public async Task<Token> TokenAsync(Token? rejected, CancellationToken ct)
    {
        await SaveAgainIfNeededAsync();
        Task<Token> renewal;
        lock (_sync)
        {
            if (_stored.Credentials is not { AllowsPlanUsage: true } credentials)
                throw new OpenAiChatGptException(StatusOf(_stored) switch
                {
                    OpenAiChatGptStatus.PlanUsageNotAllowed => OpenAiChatGptError.PlanUsageNotAllowed,
                    OpenAiChatGptStatus.SignInChanged => OpenAiChatGptError.SignInChanged,
                    OpenAiChatGptStatus.SignInEnded => OpenAiChatGptError.SignInEnded,
                    _ => OpenAiChatGptError.NotSignedIn
                });
            if (rejected is not null && rejected.ClientId != credentials.ClientId)
                throw new OpenAiChatGptException(OpenAiChatGptError.SignInEnded);
            if (credentials.Token != rejected && credentials.ExpiresAt - clock.GetUtcNow() > TimeSpan.FromSeconds(60))
                return credentials.Token;
            // A refresh token works once, so requests at the same time share one renewal.
            renewal = _renewal ??= Task.Run(() => RenewAsync(credentials), CancellationToken.None);
        }
        return await renewal.WaitAsync(ct);
    }

    private async Task<Token> RenewAsync(Credentials used)
    {
        TokenResponse? tokens = null;
        Exception? failure = null;
        try
        {
            tokens = used.RefreshToken is null ? throw new TokenRefusedException(clientRemoved: false)
                : await RequestTokensAsync(CancellationToken.None,
                    ("grant_type", "refresh_token"),
                    ("client_id", used.ClientId),
                    ("refresh_token", used.RefreshToken),
                    ("resource", OpenAiChatGptService.Resource));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { failure = ex; }

        Token? renewed = null;
        lock (_sync)
        {
            _renewal = null;
            // Signed out or in again meanwhile.
            if (_stored.Credentials is not { } current) throw new OpenAiChatGptException(OpenAiChatGptError.NotSignedIn);
            if (current.ClientId != used.ClientId) throw new OpenAiChatGptException(OpenAiChatGptError.SignInEnded);
            if (current.RefreshToken != used.RefreshToken) return current.Token;

            if (tokens is not null)
            {
                current = current with
                {
                    AccessToken = tokens.AccessToken,
                    RefreshToken = tokens.RefreshToken ?? used.RefreshToken,
                    Scopes = tokens.Scopes ?? current.Scopes,
                    ExpiresAt = tokens.ExpiresAt(clock.GetUtcNow())
                };
                _stored = _stored with { Credentials = current };
                // From here on a deactivation does not wait for the renewal anymore, so it has to save the tokens itself.
                _isUnsaved = true;
                renewed = current.Token;
            }
            else if (failure is TokenRefusedException refused)
            {
                // Without its registration, signing in again has to register TypeWhisper anew.
                _stored = (refused.ClientRemoved ? Without(_stored, used.ClientId) : _stored) with
                {
                    Credentials = null,
                    SignedOutStatus = OpenAiChatGptStatus.SignInEnded
                };
            }
        }
        // A network problem says nothing about the sign-in, so the tokens stay.
        if (failure is not null and not TokenRefusedException) throw failure;

        await SaveOrLogAsync();
        if (renewed is not null) return renewed;
        changed();
        throw new OpenAiChatGptException(OpenAiChatGptError.SignInEnded);
    }

    /// <summary>
    /// OpenAI refused a token because the user took back the permission to use the plan. Without it the settings
    /// offer to ask for it again.
    /// </summary>
    public async Task PlanUsageWasRefusedAsync(Token token)
    {
        lock (_sync)
        {
            if (_stored.Credentials is not { } credentials || credentials.Token != token) return;
            _stored = _stored with
            {
                Credentials = credentials with { Scopes = [.. credentials.Scopes.Where(scope => scope != OpenAiChatGptService.PlanUsageScope)] }
            };
        }
        await SaveOrLogAsync();
        changed();
    }

    /// <summary>Both grants use up their code or token, so the request is never repeated.</summary>
    private async Task<TokenResponse> RequestTokensAsync(CancellationToken ct, params (string Name, string Value)[] items)
    {
        using var request = OpenAiChatGptService.FormRequest(OpenAiChatGptService.TokenUrl, items);
        using var response = await OpenAiApiTransport.SendAsync(httpClient, request, RequestTimeout, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            try
            {
                if (JsonSerializer.Deserialize<TokenResponse>(body) is { AccessToken.Length: > 0 } tokens) return tokens;
            }
            catch (JsonException) { /* Reported below like a reply without a token. */ }
        }

        var code = OpenAiChatGptClient.ErrorCode(body);
        Log(string.Create(CultureInfo.InvariantCulture, $"OpenAI token request failed: HTTP {(int)response.StatusCode}, {code ?? "no code"}."));
        throw code switch
        {
            "invalid_grant" or "invalid_refresh_token" or "token_expired" or "refresh_token_expired"
                or "refresh_token_invalidated" or "refresh_token_reused" => new TokenRefusedException(clientRemoved: false),
            "invalid_client" => new TokenRefusedException(clientRemoved: true),
            _ => new OpenAiChatGptException(OpenAiChatGptError.TemporarilyUnavailable)
        };
    }

    /// <summary>The code or refresh token does not work anymore. Trying again does not help.</summary>
    private sealed class TokenRefusedException(bool clientRemoved) : Exception
    {
        public bool ClientRemoved { get; } = clientRemoved;
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("id_token")] string? IdToken,
        [property: JsonPropertyName("expires_in")] double? ExpiresIn,
        [property: JsonPropertyName("scope")] string? Scope)
    {
        public IReadOnlyList<string>? Scopes => Scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        public DateTimeOffset ExpiresAt(DateTimeOffset now) => now.AddSeconds(ExpiresIn ?? 3600);
    }
}
