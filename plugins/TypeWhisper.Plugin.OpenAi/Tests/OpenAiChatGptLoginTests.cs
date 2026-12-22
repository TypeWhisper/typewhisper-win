using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.PluginSDK;
using Account = TypeWhisper.Plugin.OpenAi.OpenAiChatGptAccount;

namespace TypeWhisper.PluginSystem.Tests;

public partial class OpenAiPluginTests
{
    private const string LoginSecret = "chatgpt-login";

    private static OpenAiPlugin CreateChatGptPlugin(FakeOpenAi openAi, TimeProvider? clock = null) =>
        new(new HttpClient(openAi), _ => new FakeTtsPlaybackSession(), clock: clock, openBrowser: openAi.OpenBrowser);

    private static Account.Stored SignedIn(string clientId = "client-1", string scopes = FakeOpenAi.AllScopes, TimeSpan? expiresIn = null, DateTimeOffset? expiresAt = null) => new()
    {
        HostId = "urn:uuid:00000000-0000-0000-0000-000000000001",
        Registrations = [new(clientId, "account-1", "first@example.com", "id-token")],
        Credentials = new(clientId, "access-0", "refresh-0", scopes.Split(' '), expiresAt ?? DateTimeOffset.UtcNow + (expiresIn ?? TimeSpan.FromHours(1))),
        LegacyLoginRemoved = true
    };

    private static TestPluginHostServices ChatGptHost(Account.Stored? stored = null)
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        if (stored is not null) host.Secrets[LoginSecret] = JsonSerializer.Serialize(stored);
        return host;
    }

    private static Account.Stored Saved(TestPluginHostServices host) => JsonSerializer.Deserialize<Account.Stored>(host.Secrets[LoginSecret]!)!;

    private static Task<HttpResponseMessage?> Reply(HttpResponseMessage? response) => Task.FromResult(response);

    private sealed class HookedClock(Action read) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            read();
            return base.GetUtcNow();
        }
    }

    private static string ChatGptTitle(OpenAiPlugin plugin) =>
        plugin.TextSettings.Single(field => field.Id == "authMode").Choices.Single(choice => choice.Value == "chatgpt").Title;

    private static string[] ConnectionActions(OpenAiPlugin plugin) =>
        plugin.SettingsActions.Where(action => action.Section == PluginSettingsSection.Connection).Select(action => action.Id).ToArray();

    [Fact]
    public async Task FirstSignInRegistersTypeWhisperAndUsesThePlan()
    {
        using var openAi = new FakeOpenAi();
        var host = ChatGptHost();
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        Assert.False(plugin.IsAvailable);
        Assert.Equal("ChatGPT plan (sign in below)", ChatGptTitle(plugin));
        Assert.Equal(["login"], ConnectionActions(plugin));

        var status = await plugin.ExecuteSettingsActionAsync("login", default);
        await openAi.Browsing;

        Assert.StartsWith("You're using your ChatGPT plan.", status);
        var query = openAi.AuthorizeQuery;
        Assert.Equal("dynamic_agent_client", query["client_id"]);
        Assert.Equal("TypeWhisper", query["agent_name_hint"]);
        Assert.Equal(FakeOpenAi.AllScopes, query["scope"]);
        Assert.Equal("https://api.openai.com/v1", query["resource"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Matches("^http://127\\.0\\.0\\.1:[0-9]+/auth/callback$", query["redirect_uri"]);
        Assert.Matches("^urn:uuid:[0-9a-f-]{36}$", query["ext_agent_host_id"]);
        Assert.False(query.ContainsKey("login_hint"));

        var exchange = Assert.Single(openAi.To("/oauth/token")).Form;
        Assert.Equal("client-1", exchange["client_id"]);
        Assert.Equal("code-1", exchange["code"]);
        Assert.Equal(query["redirect_uri"], exchange["redirect_uri"]);
        Assert.Equal(query["code_challenge"], System.Buffers.Text.Base64Url.EncodeToString(
            SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(exchange["code_verifier"]))));
        Assert.Contains("Back to TypeWhisper", openAi.Page);

        var saved = Saved(host);
        Assert.Equal(query["ext_agent_host_id"], saved.HostId);
        Assert.Null(saved.PendingClientId);
        Assert.Equal(new Account.Token("access-1", "client-1"), saved.Credentials!.Token);
        Assert.Equal("Using ChatGPT plan (first@example.com)", ChatGptTitle(plugin));
        Assert.Equal(["usage", "logout"], ConnectionActions(plugin));
        Assert.True(plugin.IsAvailable);
        // OpenAI's order, without the hidden model.
        Assert.Equal(["gpt-6.2-sol", "gpt-6-luna"], plugin.SupportedModels.Select(model => model.Id));

        Assert.Equal("Hello world", await plugin.ProcessAsync("Fix grammar", "helo world", "", default));
        var request = Assert.Single(openAi.To("/v1/responses"));
        Assert.Equal("Bearer access-1", request.Authorization);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("gpt-6.2-sol", body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.False(body.RootElement.GetProperty("store").GetBoolean());
        Assert.False(body.RootElement.TryGetProperty("max_output_tokens", out _));
        Assert.False(body.RootElement.TryGetProperty("temperature", out _));

        using var reloaded = CreateOfflinePlugin();
        await reloaded.ActivateAsync(host);
        Assert.True(reloaded.IsAvailable);
        Assert.Equal(["gpt-6.2-sol", "gpt-6-luna"], reloaded.SupportedModels.Select(model => model.Id));
    }

    [Fact]
    public async Task SignOutRevokesTheSessionAndTheNextSignInReusesTheRegistration()
    {
        using var openAi = new FakeOpenAi();
        var host = ChatGptHost(SignedIn());
        host.Secrets["api-key"] = "fixture-key";
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);

        Assert.Equal("Signed out of ChatGPT.", await plugin.ExecuteSettingsActionAsync("logout", default));
        var revocation = Assert.Single(openAi.To("/oauth/revoke")).Form;
        Assert.Equal("refresh-0", revocation["token"]);
        Assert.Equal("refresh_token", revocation["token_type_hint"]);
        Assert.Equal("client-1", revocation["client_id"]);
        Assert.Null(Saved(host).Credentials);
        Assert.Null(Assert.Single(Saved(host).Registrations).IdToken);
        Assert.True(plugin.IsConfigured);
        Assert.False(plugin.IsAvailable);
        Assert.Equal(["login", "login-new"], ConnectionActions(plugin));
        Assert.Equal("Continue with ChatGPT (first@example.com)", plugin.SettingsActions.First().Title);

        await plugin.ExecuteSettingsActionAsync("login", default);
        Assert.Equal("client-1", openAi.AuthorizeQuery["client_id"]);
        Assert.Equal("first@example.com", openAi.AuthorizeQuery["login_hint"]);
        Assert.False(openAi.AuthorizeQuery.ContainsKey("agent_name_hint"));
        Assert.Equal("urn:uuid:00000000-0000-0000-0000-000000000001", openAi.AuthorizeQuery["ext_agent_host_id"]);
        Assert.True(plugin.IsAvailable);
    }

    [Fact]
    public async Task SignOutTellsWhenOpenAiDoesNotConfirmIt()
    {
        using var openAi = new FakeOpenAi { Answer = _ => Reply(FakeOpenAi.Json("{}", HttpStatusCode.InternalServerError)) };
        var host = ChatGptHost(SignedIn());
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        Assert.StartsWith("Signed out on this PC, but OpenAI did not confirm it.", await plugin.ExecuteSettingsActionAsync("logout", default));
        Assert.Null(Saved(host).Credentials);
    }

    [Fact]
    public async Task SignOutKeepsTheAccountConnectedWhenItCannotBeDeleted()
    {
        using var openAi = new FakeOpenAi();
        var host = ChatGptHost(SignedIn());
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        host.FailSecretWrites = true;
        Assert.Equal("The ChatGPT sign-in could not be deleted. Please try again.", await plugin.ExecuteSettingsActionAsync("logout", default));
        Assert.True(plugin.IsAvailable);
        Assert.Empty(openAi.Requests);
    }

    [Fact]
    public async Task AnotherAccountCanBeAddedAndChosenLater()
    {
        using var openAi = new FakeOpenAi { IssuedClientId = "client-2", Subject = "account-2", Email = "second@example.com" };
        var host = ChatGptHost(SignedIn());
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        await plugin.ExecuteSettingsActionAsync("logout", default);
        await plugin.ExecuteSettingsActionAsync("login-new", default);
        Assert.Equal("dynamic_agent_client", openAi.AuthorizeQuery["client_id"]);
        Assert.Equal("Using ChatGPT plan (second@example.com)", ChatGptTitle(plugin));
        Assert.Equal(["client-2", "client-1"], Saved(host).Registrations.Select(known => known.ClientId));

        await plugin.ExecuteSettingsActionAsync("logout", default);
        Assert.Equal(["login", "login:client-1", "login-new"], ConnectionActions(plugin));
        openAi.Subject = "account-1";
        openAi.Email = "first@example.com";
        await plugin.ExecuteSettingsActionAsync("login:client-1", default);
        Assert.Equal("Using ChatGPT plan (first@example.com)", ChatGptTitle(plugin));
        Assert.Equal(["client-1", "client-2"], Saved(host).Registrations.Select(known => known.ClientId));
    }

    [Fact]
    public async Task WorkspacesOfOneAccountStaySeparate()
    {
        // OpenAI issues a client ID for each workspace, but the account and its email address are the same.
        using var openAi = new FakeOpenAi { IssuedClientId = "client-2" };
        var host = ChatGptHost(SignedIn());
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        await plugin.ExecuteSettingsActionAsync("logout", default);
        await plugin.ExecuteSettingsActionAsync("login-new", default);
        Assert.Equal("Using ChatGPT plan (first@example.com #2)", ChatGptTitle(plugin));
        Assert.Equal(["client-2", "client-1"], Saved(host).Registrations.Select(known => known.ClientId));

        await plugin.ExecuteSettingsActionAsync("logout", default);
        Assert.Equal(["Continue with ChatGPT (first@example.com #2)", "Continue as first@example.com", "Add account"],
            plugin.SettingsActions.Where(action => action.Id.StartsWith("login")).Select(action => action.Title));
        await plugin.ExecuteSettingsActionAsync("login:client-1", default);
        Assert.Equal("client-1", openAi.AuthorizeQuery["client_id"]);
        Assert.Equal("Using ChatGPT plan (first@example.com)", ChatGptTitle(plugin));

        await plugin.ExecuteSettingsActionAsync("logout", default);
        await plugin.ExecuteSettingsActionAsync("login:client-2", default);
        Assert.Equal("Using ChatGPT plan (first@example.com #2)", ChatGptTitle(plugin));
    }

    [Fact]
    public async Task SigningInWithAnotherAccountThanTheChosenOneIsRefused()
    {
        using var openAi = new FakeOpenAi { Subject = "account-2" };
        var host = ChatGptHost(SignedIn() with { Credentials = null });
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        Assert.StartsWith("You signed in with a different ChatGPT account.", await plugin.ExecuteSettingsActionAsync("login", default));
        Assert.False(plugin.IsAvailable);
        Assert.Null(Saved(host).Credentials);
    }

    [Fact]
    public async Task DeclinedPlanUsageCanBeAllowedLater()
    {
        using var openAi = new FakeOpenAi { Scope = "openid profile email offline_access resource.invoke" };
        var host = ChatGptHost();
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        Assert.StartsWith("TypeWhisper is not allowed to use your ChatGPT plan.", await plugin.ExecuteSettingsActionAsync("login", default));
        Assert.False(plugin.IsAvailable);
        Assert.Equal("ChatGPT plan (not allowed yet)", ChatGptTitle(plugin));
        Assert.Equal(["allow", "logout"], ConnectionActions(plugin));
        var error = await Assert.ThrowsAsync<OpenAiChatGptException>(() => plugin.ProcessAsync("", "text", "", default));
        Assert.Equal(OpenAiChatGptError.PlanUsageNotAllowed, error.Error);

        openAi.Scope = FakeOpenAi.AllScopes;
        await plugin.ExecuteSettingsActionAsync("allow", default);
        Assert.Equal("consent", openAi.AuthorizeQuery["prompt"]);
        Assert.Equal("client-1", openAi.AuthorizeQuery["client_id"]);
        Assert.True(plugin.IsAvailable);
    }

    public static TheoryData<string> ForgedTokens => ["nonce", "audience", "azp", "issuer", "expired", "subject", "key", "algorithm", "payload", "garbage", "missing"];

    [Theory]
    [MemberData(nameof(ForgedTokens))]
    public async Task IdTokenOfAnotherIssuerOrSignInIsRefused(string forgery)
    {
        using var openAi = new FakeOpenAi();
        using var otherKey = RSA.Create(2048);
        openAi.ChangeClaims = claims =>
        {
            switch (forgery)
            {
                case "nonce": claims["nonce"] = "other"; break;
                case "audience": claims["aud"] = "other"; break;
                case "azp": claims["aud"] = new[] { "client-1", "other" }; claims["azp"] = "other"; break;
                case "issuer": claims["iss"] = "https://example.com"; break;
                case "expired": claims["exp"] = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeSeconds(); break;
                case "subject": claims["sub"] = ""; break;
            }
        };
        openAi.ChangeIdToken = token => forgery switch
        {
            "key" => FakeOpenAi.Sign(otherKey, """{"alg":"RS256","kid":"key-1"}""", Decode(token.Split('.')[1])),
            "algorithm" => FakeOpenAi.Sign(otherKey, """{"alg":"none","kid":"key-1"}""", Decode(token.Split('.')[1])),
            "payload" => string.Join('.', token.Split('.')[0], System.Buffers.Text.Base64Url.EncodeToString(
                System.Text.Encoding.UTF8.GetBytes(Decode(token.Split('.')[1]).Replace("account-1", "account-9"))), token.Split('.')[2]),
            "garbage" => "not a token",
            "missing" => null!,
            _ => token
        };
        if (forgery == "missing")
            openAi.Answer = request => Reply(request.Url.EndsWith("/oauth/token") ? FakeOpenAi.Json("""{"access_token":"access","refresh_token":"refresh"}""") : null);
        var host = ChatGptHost();
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        Assert.Equal("OpenAI did not complete the sign-in. Please try again.", await plugin.ExecuteSettingsActionAsync("login", default));
        Assert.False(plugin.IsAvailable);
        Assert.Null(Saved(host).Credentials);

        static string Decode(string part) => System.Text.Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(part));
    }

    [Fact]
    public async Task UnfinishedRegistrationIsContinuedInsteadOfRepeated()
    {
        using var openAi = new FakeOpenAi { Answer = _ => Reply(FakeOpenAi.Json("{}", HttpStatusCode.BadGateway)) };
        var host = ChatGptHost();
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        Assert.StartsWith("ChatGPT plan usage is temporarily unavailable.", await plugin.ExecuteSettingsActionAsync("login", default));
        Assert.Single(openAi.To("/oauth/token"));
        Assert.Equal("client-1", Saved(host).PendingClientId);
        Assert.Empty(Saved(host).Registrations);

        openAi.Answer = null;
        await plugin.ExecuteSettingsActionAsync("login", default);
        Assert.Equal("client-1", openAi.AuthorizeQuery["client_id"]);
        Assert.False(openAi.AuthorizeQuery.ContainsKey("agent_name_hint"));
        Assert.True(plugin.IsAvailable);
        Assert.Null(Saved(host).PendingClientId);
    }

    [Theory]
    [InlineData("access_denied", "The connection to ChatGPT was not allowed.", "pending-1")]
    [InlineData("invalid_request", "OpenAI did not complete the sign-in. Please try again.", null)]
    public async Task RefusalInTheBrowserEndsTheSignIn(string browserError, string message, string? pendingClientId)
    {
        using var openAi = new FakeOpenAi { BrowserError = browserError };
        var host = ChatGptHost(new() { PendingClientId = "pending-1", LegacyLoginRemoved = true });
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        Assert.Equal(message, await plugin.ExecuteSettingsActionAsync("login", default));
        await openAi.Browsing;
        Assert.Contains("Sign-in failed", openAi.Page);
        Assert.Contains(message, openAi.Page);
        // A registration OpenAI does not accept anymore must not block every later sign-in.
        Assert.Equal(pendingClientId, Saved(host).PendingClientId);
        Assert.Empty(openAi.Requests);
    }

    [Theory]
    [InlineData("client-1", "other-client")]
    [InlineData(null, "dynamic_agent_client")]
    public async Task CallbackForAnotherRegistrationIsRefused(string? knownClientId, string callbackClientId)
    {
        using var openAi = new FakeOpenAi { CallbackClientId = callbackClientId };
        var host = ChatGptHost(knownClientId is null ? null : SignedIn(knownClientId) with { Credentials = null });
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        Assert.Equal("OpenAI did not complete the sign-in. Please try again.", await plugin.ExecuteSettingsActionAsync("login", default));
        Assert.Empty(openAi.To("/oauth/token"));
    }

    [Fact]
    public async Task RegistrationRemovedAtOpenAiIsForgotten()
    {
        using var openAi = new FakeOpenAi { Answer = request => Reply(request.Url.EndsWith("/oauth/token") ? FakeOpenAi.Json("""{"error":"invalid_client"}""", HttpStatusCode.Unauthorized) : null) };
        var host = ChatGptHost(SignedIn() with { Credentials = null });
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        await plugin.ExecuteSettingsActionAsync("login", default);
        Assert.Empty(Saved(host).Registrations);
        openAi.Answer = null;
        await plugin.ExecuteSettingsActionAsync("login", default);
        Assert.Equal("dynamic_agent_client", openAi.AuthorizeQuery["client_id"]);
        Assert.True(plugin.IsAvailable);
    }

    [Theory]
    [InlineData("browser")]
    [InlineData("/oauth/token")]
    [InlineData("/jwks.json")]
    [InlineData("storing")]
    public async Task CancelledSignInStoresNoTokens(string stage)
    {
        using var openAi = new FakeOpenAi();
        using var cancel = new CancellationTokenSource();
        openAi.Answer = request =>
        {
            if (request.Url.EndsWith(stage)) cancel.Cancel();
            return Reply(null);
        };
        var host = ChatGptHost();
        using var plugin = new OpenAiPlugin(new HttpClient(openAi), openBrowser: url =>
        {
            if (stage == "browser") cancel.Cancel();
            else openAi.OpenBrowser(url);
        }, clock: new HookedClock(() =>
        {
            // Read for the last time right before the tokens are stored.
            if (stage == "storing" && openAi.To("/jwks.json").Any()) cancel.Cancel();
        }));
        await plugin.ActivateAsync(host);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.ExecuteSettingsActionAsync("login", cancel.Token));
        Assert.False(plugin.IsAvailable);
        Assert.Null(Saved(host).Credentials);
    }

    [Fact]
    public async Task SignInThatFinishedCountsWhenTheModelListIsCancelled()
    {
        using var openAi = new FakeOpenAi();
        using var cancel = new CancellationTokenSource();
        openAi.Answer = request =>
        {
            if (request.Url.EndsWith("/models")) cancel.Cancel();
            return Reply(null);
        };
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(ChatGptHost());
        Assert.StartsWith("You're using your ChatGPT plan.", await plugin.ExecuteSettingsActionAsync("login", cancel.Token));
        Assert.True(plugin.IsAvailable);
        // Until the list arrives, the built-in one stands in.
        Assert.Equal("gpt-6.2-sol", plugin.SelectedLlmModelId);
    }

    [Fact]
    public async Task SignInThatCannotBeSavedDoesNotConnect()
    {
        using var openAi = new FakeOpenAi();
        var host = ChatGptHost(SignedIn() with { Credentials = null });
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        host.FailSecretWrites = true;
        Assert.Equal("The ChatGPT sign-in could not be saved. Please try again.", await plugin.ExecuteSettingsActionAsync("login", default));
        Assert.False(plugin.IsAvailable);
        Assert.Null(Saved(host).Credentials);
    }

    [Fact]
    public async Task RequestsAtTheSameTimeShareOneRenewal()
    {
        var renewal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var openAi = new FakeOpenAi();
        openAi.Answer = async request =>
        {
            if (request.Url.EndsWith("/oauth/token")) await renewal.Task;
            return null;
        };
        var host = ChatGptHost(SignedIn(expiresIn: TimeSpan.FromSeconds(30)));
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        using var cancel = new CancellationTokenSource();
        var cancelled = plugin.ProcessAsync("", "one", "", cancel.Token);
        var second = plugin.ProcessAsync("", "two", "", default);
        // The renewal uses up the refresh token, so it goes on without the request that started it.
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        renewal.SetResult();
        Assert.Equal("Hello world", await second);

        var form = Assert.Single(openAi.To("/oauth/token")).Form;
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("refresh-0", form["refresh_token"]);
        Assert.Equal("client-1", form["client_id"]);
        Assert.Equal("Bearer access-1", Assert.Single(openAi.To("/responses")).Authorization);
        Assert.Equal("refresh-1", Saved(host).Credentials!.RefreshToken);
    }

    [Fact]
    public async Task RejectedTokenIsRenewedOnceBeforeTheRequestFails()
    {
        using var openAi = new FakeOpenAi();
        openAi.Answer = request => Reply(request.Authorization == "Bearer access-0" ? FakeOpenAi.Json("{}", HttpStatusCode.Unauthorized) : null);
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(ChatGptHost(SignedIn()));
        Assert.Equal("Hello world", await plugin.ProcessAsync("", "text", "", default));
        Assert.Equal(["Bearer access-0", "Bearer access-1"], openAi.To("/responses").Select(request => request.Authorization));

        openAi.Answer = request => Reply(request.Url.EndsWith("/responses") ? FakeOpenAi.Json("{}", HttpStatusCode.Unauthorized) : null);
        var error = await Assert.ThrowsAsync<OpenAiChatGptException>(() => plugin.ProcessAsync("", "text", "", default));
        Assert.Equal(OpenAiChatGptError.SignInEnded, error.Error);
        Assert.Equal(4, openAi.To("/responses").Count());
    }

    [Theory]
    [InlineData("invalid_grant", 1)]
    [InlineData("refresh_token_reused", 1)]
    [InlineData("invalid_client", 0)]
    public async Task RefusedRenewalEndsTheSignIn(string code, int registrations)
    {
        using var openAi = new FakeOpenAi { Answer = _ => Reply(FakeOpenAi.Json($$"""{"error":"{{code}}"}""", HttpStatusCode.BadRequest)) };
        var host = ChatGptHost(SignedIn(expiresIn: TimeSpan.Zero));
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        var error = await Assert.ThrowsAsync<OpenAiChatGptException>(() => plugin.ProcessAsync("", "text", "", default));
        Assert.Equal(OpenAiChatGptError.SignInEnded, error.Error);
        Assert.False(error.IsTransient);
        Assert.False(plugin.IsAvailable);
        Assert.Equal("ChatGPT plan (sign in again below)", ChatGptTitle(plugin));
        Assert.Contains("no longer valid", plugin.TextSettings.First().Description);
        Assert.Equal(registrations, Saved(host).Registrations.Count);
        Assert.True(host.NotifyCapabilitiesChangedCount > 0);

        using var reloaded = CreateOfflinePlugin();
        await reloaded.ActivateAsync(host);
        Assert.Equal(OpenAiChatGptStatus.SignInEnded, reloaded.ChatGpt.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenewalThatDoesNotReachOpenAiKeepsTheSignIn(bool offline)
    {
        using var openAi = new FakeOpenAi
        {
            Answer = _ => offline ? throw new HttpRequestException("offline") : Reply(FakeOpenAi.Json("""{"error":"server_error"}""", HttpStatusCode.InternalServerError))
        };
        var host = ChatGptHost(SignedIn(expiresIn: TimeSpan.Zero));
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        var error = await Assert.ThrowsAnyAsync<PluginRequestException>(() => plugin.ProcessAsync("", "text", "", default));
        Assert.True(error.IsTransient);
        Assert.True(plugin.IsAvailable);
        openAi.Answer = null;
        Assert.Equal("Hello world", await plugin.ProcessAsync("", "text", "", default));
    }

    [Fact]
    public async Task RequestDoesNotMoveToAnotherAccount()
    {
        using var openAi = new FakeOpenAi { IssuedClientId = "client-2", Subject = "account-2" };
        var host = ChatGptHost(SignedIn());
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        openAi.Answer = async request =>
        {
            if (request.Authorization != "Bearer access-0" || !request.Url.EndsWith("/responses")) return null;
            openAi.Answer = null;
            await plugin.ExecuteSettingsActionAsync("logout", default);
            await plugin.ExecuteSettingsActionAsync("login-new", default);
            return FakeOpenAi.Json("{}", HttpStatusCode.Unauthorized);
        };
        var error = await Assert.ThrowsAsync<OpenAiChatGptException>(() => plugin.ProcessAsync("", "private text", "", default));
        Assert.Equal(OpenAiChatGptError.SignInEnded, error.Error);
        Assert.Single(openAi.To("/responses"));
        Assert.True(plugin.IsAvailable);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(429)]
    public async Task UsageLimitStaysWithItsAccount(int status)
    {
        using var openAi = new FakeOpenAi { IssuedClientId = "client-2", Subject = "account-2", Email = "second@example.com" };
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(ChatGptHost(SignedIn()));
        openAi.Answer = async request =>
        {
            if (!request.Url.EndsWith("/responses")) return null;
            await plugin.ExecuteSettingsActionAsync("logout", default);
            await plugin.ExecuteSettingsActionAsync("login-new", default);
            return FakeOpenAi.Json(status == 200
                ? """data: {"type":"response.failed","response":{"error":{"code":"subscription_sharing_usage_limit_exceeded"}}}"""
                : """{"error":{"code":"subscription_sharing_usage_limit_exceeded"}}""", (HttpStatusCode)status);
        };
        await Assert.ThrowsAsync<OpenAiChatGptException>(() => plugin.ProcessAsync("", "text", "", default));
        Assert.Equal("Using ChatGPT plan (second@example.com)", ChatGptTitle(plugin));

        openAi.Answer = request => Reply(request.Url.EndsWith("/responses")
            ? FakeOpenAi.Json("""{"error":{"code":"subscription_sharing_usage_limit_exceeded"}}""", HttpStatusCode.TooManyRequests) : null);
        await Assert.ThrowsAsync<OpenAiChatGptException>(() => plugin.ProcessAsync("", "text", "", default));
        Assert.Equal("ChatGPT plan (usage limit reached)", ChatGptTitle(plugin));
        openAi.Answer = null;
        await plugin.ProcessAsync("", "text", "", default);
        Assert.Equal("Using ChatGPT plan (second@example.com)", ChatGptTitle(plugin));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenewedTokensThatWereNotSavedAreSavedLater(bool deactivate)
    {
        using var openAi = new FakeOpenAi();
        var host = ChatGptHost(SignedIn(expiresIn: TimeSpan.Zero));
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        host.FailSecretWrites = true;
        Assert.Equal("Hello world", await plugin.ProcessAsync("", "text", "", default));
        Assert.Equal("refresh-0", Saved(host).Credentials!.RefreshToken);
        host.FailSecretWrites = false;
        if (deactivate) await plugin.DeactivateAsync();
        else await plugin.ProcessAsync("", "text", "", default);
        Assert.Equal("refresh-1", Saved(host).Credentials!.RefreshToken);
    }

    [Fact]
    public async Task DeactivationWaitsForARenewalAndSavesIt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var openAi = new FakeOpenAi();
        openAi.Answer = async _ => { started.SetResult(); await renewal.Task; return null; };
        var host = ChatGptHost(SignedIn(expiresIn: TimeSpan.Zero));
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        using var cancel = new CancellationTokenSource();
        var request = plugin.ProcessAsync("", "text", "", cancel.Token);
        await started.Task;
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        var deactivation = plugin.DeactivateAsync();
        renewal.SetResult();
        await deactivation;
        Assert.Equal("refresh-1", Saved(host).Credentials!.RefreshToken);
    }

    [Fact]
    public async Task DeactivationSavesARenewalThatHasNotReachedTheStorage()
    {
        using var openAi = new FakeOpenAi();
        using var renewed = new ManualResetEventSlim();
        var host = ChatGptHost(SignedIn(expiresIn: TimeSpan.Zero));
        using var httpClient = new HttpClient(openAi);
        var account = new Account(httpClient, new HookedClock(() =>
        {
            // Read for the last time while the renewed tokens replace the old ones.
            if (openAi.To("/token").Any()) renewed.Set();
        }), changed: () => { });
        await account.ActivateAsync(host);
        // Keeps the renewal between the new tokens and their save.
        var storage = (SemaphoreSlim)typeof(Account).GetField("_storage", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(account)!;
        await storage.WaitAsync();
        var token = account.TokenAsync(rejected: null, default);
        Assert.True(renewed.Wait(TimeSpan.FromSeconds(10)));
        var deactivation = account.DeactivateAsync();
        storage.Release();
        await deactivation;
        await token;
        Assert.Equal("refresh-1", Saved(host).Credentials!.RefreshToken);
    }

    [Theory]
    [InlineData(403, "subscription_sharing_user_not_eligible", OpenAiChatGptError.PlanUsageNotEligible, false)]
    [InlineData(429, "subscription_sharing_usage_limit_exceeded", OpenAiChatGptError.UsageLimitReached, false)]
    [InlineData(403, "subscription_sharing_usage_unavailable", OpenAiChatGptError.TemporarilyUnavailable, true)]
    [InlineData(503, "", OpenAiChatGptError.TemporarilyUnavailable, true)]
    [InlineData(403, "chatpass_v2_scope_not_authorized", OpenAiChatGptError.PlanUsageNotAllowed, false)]
    [InlineData(200, "subscription_sharing_usage_limit_exceeded", OpenAiChatGptError.UsageLimitReached, false)]
    public async Task PlanErrorsSayWhatToDo(int status, string code, object expected, bool isTransient)
    {
        using var openAi = new FakeOpenAi
        {
            Answer = _ => Reply(FakeOpenAi.Json(status == 200
                ? $$$$"""data: {"type":"response.failed","response":{"error":{"code":"{{{{code}}}}","message":"private"}}}"""
                : $$$"""{"error":{"code":"{{{code}}}","message":"private"}}""", (HttpStatusCode)status))
        };
        var host = ChatGptHost(SignedIn());
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        var error = await Assert.ThrowsAsync<OpenAiChatGptException>(() => plugin.ProcessAsync("", "text", "", default));
        Assert.Equal(expected, error.Error);
        Assert.DoesNotContain("private", error.Message);
        // The host repeats transient failures and every 429.
        Assert.Equal(isTransient, TypeWhisper.PluginHost.PluginRequestRetry.Classify(error) is not null);

        var (title, actions) = error.Error switch
        {
            OpenAiChatGptError.UsageLimitReached => ("ChatGPT plan (usage limit reached)", "usage"),
            OpenAiChatGptError.PlanUsageNotAllowed => ("ChatGPT plan (not allowed yet)", "allow"),
            _ => ("Using ChatGPT plan (first@example.com)", "usage")
        };
        Assert.Equal(title, ChatGptTitle(plugin));
        Assert.Equal([actions, "logout"], ConnectionActions(plugin));
        Assert.Equal(error.Error != OpenAiChatGptError.PlanUsageNotAllowed, Saved(host).Credentials!.AllowsPlanUsage);
    }

    [Theory]
    [InlineData(400, PluginRequestFailureKind.InvalidRequest)]
    [InlineData(429, PluginRequestFailureKind.RateLimit)]
    [InlineData(500, PluginRequestFailureKind.ServerError)]
    public async Task OtherPlanErrorsKeepTheStatusWithoutOpenAisText(int status, PluginRequestFailureKind kind)
    {
        using var openAi = new FakeOpenAi { Answer = _ => Reply(FakeOpenAi.Json("""{"error":{"message":"private"}}""", (HttpStatusCode)status)) };
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(ChatGptHost(SignedIn()));
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.ProcessAsync("", "text", "", default));
        Assert.Equal(kind, error.FailureKind);
        Assert.Equal(status, error.HttpStatusCode);
        Assert.DoesNotContain("private", error.Message);
        Assert.True(plugin.IsAvailable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlierLoginIsDeletedAndAsksForANewSignIn(bool bundled)
    {
        using var openAi = new FakeOpenAi();
        var host = ChatGptHost();
        host.Secrets["api-key"] = "fixture-key";
        if (bundled) host.Secrets["chatgpt-session"] = """{"AccessToken":"old-access","RefreshToken":"old-refresh","AccountId":"old-account"}""";
        else (host.Secrets["oauth-access-token"], host.Secrets["oauth-refresh-token"]) = ("old-access", "old-refresh");
        host.SetSetting("oauthAccountID", "old-account");
        host.SetSetting("chatGPTModelCatalogSnapshot", new { HasFetched = true, Models = new[] { new { slug = "gpt-5.3-codex" } } });
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);

        Assert.Equal(["api-key", LoginSecret], host.Secrets.Keys.Order());
        Assert.Null(host.GetSetting<string>("oauthAccountID"));
        Assert.False(plugin.IsAvailable);
        Assert.Equal("ChatGPT plan (sign in again below)", ChatGptTitle(plugin));
        Assert.Contains("OpenAI has a new sign-in for apps.", plugin.TextSettings.First().Description);
        Assert.DoesNotContain(plugin.SupportedModels, model => model.Id == "gpt-5.3-codex");
        var error = await Assert.ThrowsAsync<OpenAiChatGptException>(() => plugin.ProcessAsync("", "text", "", default));
        Assert.Equal(OpenAiChatGptError.SignInChanged, error.Error);
        // The tokens belong to OpenAI's Codex app. Revoking them could sign the user out there.
        Assert.Empty(openAi.Requests);

        using var reloaded = CreateOfflinePlugin();
        await reloaded.ActivateAsync(host);
        Assert.Equal(OpenAiChatGptStatus.SignInChanged, reloaded.ChatGpt.Status);
        await plugin.ExecuteSettingsActionAsync("login", default);
        Assert.True(plugin.IsAvailable);
    }

    [Fact]
    public async Task EarlierLoginThatCannotBeDeletedIsDeletedNextTime()
    {
        var host = ChatGptHost(SignedIn() with { LegacyLoginRemoved = false });
        host.Secrets["oauth-refresh-token"] = "old-refresh";
        host.FailSecretWrites = true;
        using var plugin = CreateOfflinePlugin();
        await plugin.ActivateAsync(host);
        Assert.True(plugin.IsAvailable);
        await plugin.DeactivateAsync();
        host.FailSecretWrites = false;
        await plugin.ActivateAsync(host);
        Assert.Equal([LoginSecret], host.Secrets.Keys);
        Assert.True(plugin.IsAvailable);
    }

    [Fact]
    public async Task ModelsOfAnotherAccountAreNotShown()
    {
        var host = ChatGptHost(SignedIn());
        host.SetSetting("chatGPTModelCatalogSnapshot", new OpenAiPlugin.ChatGptCatalogSnapshot([new("other-model", null, null)], "client-2"));
        using var plugin = CreateOfflinePlugin();
        await plugin.ActivateAsync(host);
        Assert.DoesNotContain(plugin.SupportedModels, model => model.Id == "other-model");
    }

    [Fact]
    public async Task UsageSettingsOpenInTheBrowser()
    {
        Uri? opened = null;
        using var plugin = new OpenAiPlugin(new HttpClient(new FakeOpenAi()), openBrowser: url => opened = url);
        await plugin.ActivateAsync(ChatGptHost(SignedIn()));
        await plugin.ExecuteSettingsActionAsync("usage", default);
        Assert.Equal("https://chatgpt.com/settings/usage", opened?.AbsoluteUri);
    }

    [Fact]
    public void LongIdTokenStaysOutOfTheLinkWindowsHasToOpen()
    {
        var attempt = new OpenAiSignInAttempt();
        string Link(string idToken) => attempt.AuthorizationUri("client-1", "urn:uuid:1", OpenAiChatGptService.RedirectUri(12345),
            idToken, "first@example.com", asksForConsent: true).AbsoluteUri;
        Assert.Contains("id_token_hint=" + new string('x', 3000), Link(new string('x', 3000)));
        var link = Link(new string('x', 8000));
        Assert.DoesNotContain("id_token_hint", link);
        Assert.Contains("login_hint=first%40example.com", link);
    }

    [Theory]
    [InlineData("")]
    [InlineData("data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n")]
    public void ReplyWithoutCompletionIsAnError(string stream) =>
        Assert.Equal(PluginRequestFailureKind.Network,
            Assert.Throws<PluginRequestException>(() => OpenAiChatGptClient.ParseReply(stream)).FailureKind);

    [Fact]
    public void IncompleteReplyIsAnErrorAfterPartialText() =>
        Assert.Equal(PluginRequestFailureKind.OutputTruncated, Assert.Throws<PluginRequestException>(() => OpenAiChatGptClient.ParseReply("""
            data: {"type":"response.output_text.delta","delta":"Partial workflow result"}
            data: {"type":"response.incomplete","response":{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"}}}

            """)).FailureKind);

    [Fact]
    public void ReplyWithADamagedEventIsAnError() =>
        Assert.Equal(PluginRequestFailureKind.Network, Assert.Throws<PluginRequestException>(() => OpenAiChatGptClient.ParseReply("""
            data: {"type":"response.output_text.delta","delta":"Hello"}
            data: {"type":"response.output_text.delta","delta":" wor
            data: {"type":"response.completed","response":{"status":"completed"}}

            """)).FailureKind);

    [Fact]
    public void ReplyWithoutDeltasUsesTheCompletedResponse() =>
        Assert.Equal("Hello", OpenAiChatGptClient.ParseReply(
            """data:{"type":"response.completed","response":{"status":"completed","output":[{"content":[{"type":"output_text","text":"Hello"}]}]}}"""));
}
