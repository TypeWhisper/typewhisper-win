using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TypeWhisper.Plugin.OpenAi;

/// <summary>The random values of one sign-in.</summary>
internal sealed class OpenAiSignInAttempt
{
    // Windows 11 passed links of this length to the browser unchanged. Longer ones were not tried.
    private const int MaxUrlLength = 8000;

    public string State { get; } = Random();
    public string Nonce { get; } = Random();
    /// <summary>PKCE: proves at the exchange that the code belongs to this sign-in.</summary>
    public string Verifier { get; } = Random();

    /// <param name="clientId">Null registers TypeWhisper with the account the user picks.</param>
    /// <param name="hostId">Identifies this PC to OpenAI.</param>
    /// <param name="redirectUri">Where the browser returns to.</param>
    /// <param name="idTokenHint">The last ID token of a known account.</param>
    /// <param name="loginHint">The email address of a known account.</param>
    /// <param name="asksForConsent">Shows OpenAI's permission page again after plan usage was declined.</param>
    public Uri AuthorizationUri(string? clientId, string hostId, string redirectUri,
        string? idTokenHint = null, string? loginHint = null, bool asksForConsent = false)
    {
        List<(string Name, string Value)> items =
        [
            ("client_id", clientId ?? OpenAiChatGptService.RegistrationClientId),
            ("ext_agent_host_id", hostId),
            ("response_type", "code"),
            ("redirect_uri", redirectUri),
            ("scope", OpenAiChatGptService.Scopes),
            ("resource", OpenAiChatGptService.Resource),
            ("state", State),
            ("nonce", Nonce),
            ("code_challenge_method", "S256"),
            ("code_challenge", Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)))),
        ];
        if (clientId is null) items.Add(("agent_name_hint", OpenAiChatGptService.AppName));
        if (loginHint is not null) items.Add(("login_hint", loginHint));
        if (asksForConsent) items.Add(("prompt", "consent"));

        var url = OpenAiChatGptService.AuthorizeUrl + "?" + string.Join('&', items.Select(Encoded));
        // The token skips OpenAI's account selection. Without it, the email address still names the account.
        if (idTokenHint is not null && Encoded(("id_token_hint", idTokenHint)) is var hint && url.Length + hint.Length < MaxUrlLength)
            url += "&" + hint;
        return new(url);
    }

    private static string Encoded((string Name, string Value) item) => $"{item.Name}={Uri.EscapeDataString(item.Value)}";

    private static string Random() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}

/// <summary>Checks that an ID token comes from OpenAI and was issued for this sign-in.</summary>
internal static class OpenAiIdToken
{
    internal sealed record Identity(string Subject, string? Email);

    /// <param name="token">The ID token of the token response.</param>
    /// <param name="signingKeys">OpenAI's published keys as JSON.</param>
    /// <param name="clientId">The registration the token has to be for.</param>
    /// <param name="nonce">The random value of this sign-in.</param>
    /// <param name="now">The current time.</param>
    public static Identity Verify(string token, string signingKeys, string clientId, string nonce, DateTimeOffset now)
    {
        try
        {
            if (Read(token, signingKeys, clientId, nonce, now) is { } identity) return identity;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException
            or CryptographicException) { /* A malformed token or key list fails like a wrong one. */ }
        throw new OpenAiChatGptException(OpenAiChatGptError.SignInFailed);
    }

    private static Identity? Read(string token, string signingKeys, string clientId, string nonce, DateTimeOffset now)
    {
        if (token.Split('.') is not [var header, var payload, var signature]) return null;

        using var headerJson = JsonDocument.Parse(Base64Url.DecodeFromChars(header));
        if (Text(headerJson.RootElement, "alg") != "RS256") return null;
        var keyId = Text(headerJson.RootElement, "kid");

        using var keysJson = JsonDocument.Parse(signingKeys);
        var key = keysJson.RootElement.GetProperty("keys").EnumerateArray().FirstOrDefault(key =>
            Text(key, "kty") == "RSA" && Text(key, "kid") == keyId && Text(key, "use") is null or "sig");
        if (key.ValueKind != JsonValueKind.Object) return null;
        using var rsa = RSA.Create(new RSAParameters
        {
            Modulus = Base64Url.DecodeFromChars(Text(key, "n")),
            Exponent = Base64Url.DecodeFromChars(Text(key, "e"))
        });
        if (!rsa.VerifyData(Encoding.ASCII.GetBytes($"{header}.{payload}"), Base64Url.DecodeFromChars(signature),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return null;

        using var claimsJson = JsonDocument.Parse(Base64Url.DecodeFromChars(payload));
        var claims = claimsJson.RootElement;
        var audience = claims.GetProperty("aud");
        var audiences = audience.ValueKind == JsonValueKind.Array
            ? audience.EnumerateArray().Select(value => value.GetString()).ToArray() : [audience.GetString()];
        return Text(claims, "iss") == OpenAiChatGptService.Issuer
            && audiences.Contains(clientId)
            && (audiences.Length == 1 || Text(claims, "azp") == clientId)
            // A minute for clocks that differ.
            && claims.GetProperty("exp").GetDouble() > now.ToUnixTimeSeconds() - 60
            && Text(claims, "nonce") == nonce
            && Text(claims, "sub") is { Length: > 0 } subject
            ? new(subject, Text(claims, "email")) : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
