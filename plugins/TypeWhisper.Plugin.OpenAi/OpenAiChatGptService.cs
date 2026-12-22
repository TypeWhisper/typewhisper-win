using System.Net.Http;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Plugin.OpenAi;

/// <summary>
/// "Sign in with ChatGPT" for open-source apps:
/// https://developers.openai.com/siwc/token-sharing-open-source
/// </summary>
internal static class OpenAiChatGptService
{
    public const string Issuer = "https://auth.openai.com";
    public const string AuthorizeUrl = "https://auth.openai.com/api/accounts/authorize";
    public const string TokenUrl = "https://auth.openai.com/api/accounts/oauth/token";
    public const string RevokeUrl = "https://auth.openai.com/api/accounts/oauth/revoke";
    public const string SigningKeysUrl = "https://auth.openai.com/.well-known/jwks.json";

    public const string Resource = "https://api.openai.com/v1";
    public const string ResponsesUrl = "https://api.openai.com/v1/responses";
    public const string ModelsUrl = "https://api.openai.com/v1/models";
    public const string UsageSettingsUrl = "https://chatgpt.com/settings/usage";

    public const string AppName = "TypeWhisper";
    /// <summary>Starts a new registration. OpenAI answers with the client ID that every later request uses.</summary>
    public const string RegistrationClientId = "dynamic_agent_client";
    public const string PlanUsageScope = "chatgpt.tokens.use.direct";
    public const string Scopes = "openid profile email offline_access resource.invoke " + PlanUsageScope;

    public const string CallbackPath = "/auth/callback";

    /// <summary>Only the port may differ between two sign-ins, and <c>localhost</c> is not accepted.</summary>
    public static string RedirectUri(int port) => $"http://127.0.0.1:{port}{CallbackPath}";

    public static HttpRequestMessage FormRequest(string url, params (string Name, string Value)[] items)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(items.Select(item => KeyValuePair.Create(item.Name, item.Value)))
        };
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }
}

internal enum OpenAiChatGptError
{
    CallbackUnavailable,
    AccessDenied,
    SignInFailed,
    InvalidState,
    DifferentAccount,
    NotSignedIn,
    SignInChanged,
    SignInEnded,
    SignInNotSaved,
    SignOutFailed,
    PlanUsageNotAllowed,
    PlanUsageNotEligible,
    UsageLimitReached,
    TemporarilyUnavailable
}

/// <summary>A known reason why the ChatGPT sign-in or a request with it failed. The message is a localization key.</summary>
internal sealed class OpenAiChatGptException : PluginRequestException
{
    public OpenAiChatGptException(OpenAiChatGptError error) : this(error, EnglishMessage(error)) { }

    private OpenAiChatGptException(OpenAiChatGptError error, string message)
        // The host repeats a request with a transient failure. A usage limit lasts for hours.
        : base(message, FailureKindFor(error), isTransient: error == OpenAiChatGptError.TemporarilyUnavailable) => Error = error;

    public OpenAiChatGptError Error { get; }

    public OpenAiChatGptException Localized(Func<string, string> localize) => new(Error, localize(Message));

    private static PluginRequestFailureKind FailureKindFor(OpenAiChatGptError error) => error switch
    {
        OpenAiChatGptError.TemporarilyUnavailable => PluginRequestFailureKind.ServerError,
        OpenAiChatGptError.NotSignedIn or OpenAiChatGptError.SignInChanged => PluginRequestFailureKind.Configuration,
        OpenAiChatGptError.PlanUsageNotAllowed or OpenAiChatGptError.PlanUsageNotEligible => PluginRequestFailureKind.Permission,
        OpenAiChatGptError.UsageLimitReached => PluginRequestFailureKind.RateLimit,
        _ => PluginRequestFailureKind.Authentication
    };

    private static string EnglishMessage(OpenAiChatGptError error) => error switch
    {
        OpenAiChatGptError.CallbackUnavailable => "TypeWhisper could not wait for the ChatGPT sign-in on this PC. Please try again.",
        OpenAiChatGptError.AccessDenied => "The connection to ChatGPT was not allowed.",
        OpenAiChatGptError.InvalidState => "This page belongs to an earlier sign-in. Start again in TypeWhisper.",
        OpenAiChatGptError.DifferentAccount => "You signed in with a different ChatGPT account. To use it, choose Add account.",
        OpenAiChatGptError.NotSignedIn => "ChatGPT is not connected. Sign in from the OpenAI plugin settings.",
        OpenAiChatGptError.SignInChanged => "OpenAI has a new sign-in for apps. Sign in with ChatGPT again in the OpenAI plugin settings.",
        OpenAiChatGptError.SignInEnded => "Your ChatGPT sign-in is no longer valid. Sign in again in the OpenAI plugin settings.",
        OpenAiChatGptError.SignInNotSaved => "The ChatGPT sign-in could not be saved. Please try again.",
        OpenAiChatGptError.SignOutFailed => "The ChatGPT sign-in could not be deleted. Please try again.",
        OpenAiChatGptError.PlanUsageNotAllowed => "TypeWhisper is not allowed to use your ChatGPT plan. Allow it in the OpenAI plugin settings or use an API key.",
        OpenAiChatGptError.PlanUsageNotEligible => "OpenAI does not offer ChatGPT plan usage in apps for this account. Use an API key instead.",
        OpenAiChatGptError.UsageLimitReached => "Your ChatGPT usage limit is reached. Check it at chatgpt.com/settings/usage.",
        OpenAiChatGptError.TemporarilyUnavailable => "ChatGPT plan usage is temporarily unavailable. Please try again later.",
        _ => "OpenAI did not complete the sign-in. Please try again."
    };
}
