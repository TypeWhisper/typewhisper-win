using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Stands in for OpenAI's sign-in and API, with ID tokens it really signs.</summary>
internal sealed class FakeOpenAi : HttpMessageHandler
{
    public const string AllScopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    public const string ModelList = """{"models":[{"slug":"gpt-6.2-sol","display_name":"GPT-6.2 Sol","visibility":"list"},{"slug":"gpt-6-luna","display_name":"GPT-6 Luna"},{"slug":"gpt-internal","visibility":"hide"}]}""";
    public const string Reply = """
        data: {"type":"response.output_text.delta","delta":"Hello"}

        data: {"type":"response.output_text.delta","delta":" world"}

        data: {"type":"response.completed","response":{"status":"completed"}}


        """;

    private readonly RSA _key = RSA.Create(2048);
    private int _tokens;

    public sealed record Request(string Method, string Url, string? Authorization, IReadOnlyDictionary<string, string> Form, string Body);

    public List<Request> Requests { get; } = [];
    public IEnumerable<Request> To(string path) { lock (Requests) return Requests.Where(request => request.Url.EndsWith(path, StringComparison.Ordinal)).ToArray(); }

    // What the user and OpenAI do in the browser.
    public string IssuedClientId { get; set; } = "client-1";
    public string Subject { get; set; } = "account-1";
    public string? Email { get; set; } = "first@example.com";
    public string? BrowserError { get; set; }
    public string? CallbackClientId { get; set; }
    public Dictionary<string, string> AuthorizeQuery { get; private set; } = [];
    public string? Page { get; private set; }

    // What the token endpoint answers.
    public string? Scope { get; set; } = AllScopes;
    public Action<Dictionary<string, object?>>? ChangeClaims { get; set; }
    public Func<string, string>? ChangeIdToken { get; set; }

    /// <summary>Answers a request instead of the usual reply, unless it returns null.</summary>
    public Func<Request, Task<HttpResponseMessage?>>? Answer { get; set; }

    public Task Browsing { get; private set; } = Task.CompletedTask;
    public void OpenBrowser(Uri url)
    {
        Browsing = BrowseAsync(url);
        // Otherwise the sign-in would wait for a callback that never comes.
        if (Browsing.IsFaulted) Browsing.GetAwaiter().GetResult();
    }

    private async Task BrowseAsync(Uri url)
    {
        AuthorizeQuery = Parse(url.Query);
        var clientId = AuthorizeQuery["client_id"];
        var callback = AuthorizeQuery["redirect_uri"] + "?state=" + AuthorizeQuery["state"] + (BrowserError is { } error
            ? "&error=" + error
            : "&code=code-1&iss=" + Uri.EscapeDataString("https://auth.openai.com") + "&client_id="
                + (CallbackClientId ?? (clientId == "dynamic_agent_client" ? IssuedClientId : clientId)));
        using var browser = new HttpClient();
        Page = await browser.GetStringAsync(new Uri(callback));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var body = message.Content is null ? "" : await message.Content.ReadAsStringAsync(cancellationToken);
        var request = new Request(message.Method.Method, message.RequestUri!.AbsoluteUri, message.Headers.Authorization?.ToString(),
            message.Content?.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded" ? Parse(body) : new Dictionary<string, string>(), body);
        lock (Requests) Requests.Add(request);
        if (Answer is not null && await Answer(request).WaitAsync(cancellationToken) is { } answer) return answer;
        return request.Url switch
        {
            "https://auth.openai.com/api/accounts/oauth/token" => Json(TokenResponse(request.Form)),
            "https://auth.openai.com/api/accounts/oauth/revoke" => Json("{}"),
            "https://auth.openai.com/.well-known/jwks.json" => Json(SigningKeys(_key)),
            "https://api.openai.com/v1/models" => Json(ModelList),
            "https://api.openai.com/v1/responses" => Json(Reply),
            _ => throw new InvalidOperationException("Unexpected request to " + request.Url)
        };
    }

    private string TokenResponse(IReadOnlyDictionary<string, string> form)
    {
        var number = Interlocked.Increment(ref _tokens);
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["access_token"] = "access-" + number,
            ["refresh_token"] = "refresh-" + number,
            ["expires_in"] = 3600,
            ["scope"] = Scope,
            ["id_token"] = form["grant_type"] == "authorization_code" ? IdToken(form["client_id"]) : null
        });
    }

    private string IdToken(string clientId)
    {
        var claims = new Dictionary<string, object?>
        {
            ["iss"] = "https://auth.openai.com", ["sub"] = Subject, ["aud"] = clientId, ["email"] = Email,
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), ["nonce"] = AuthorizeQuery["nonce"]
        };
        ChangeClaims?.Invoke(claims);
        var token = Sign(_key, """{"alg":"RS256","kid":"key-1"}""", JsonSerializer.Serialize(claims));
        return ChangeIdToken?.Invoke(token) ?? token;
    }

    public static string Sign(RSA key, string header, string claims)
    {
        var signed = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header)) + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims));
        return signed + "." + Base64Url.EncodeToString(key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static string SigningKeys(RSA key)
    {
        var parameters = key.ExportParameters(false);
        return JsonSerializer.Serialize(new { keys = new object[]
        {
            new { kty = "EC", kid = "key-0" },
            new { kty = "RSA", use = "sig", kid = "key-1", n = Base64Url.EncodeToString(parameters.Modulus), e = Base64Url.EncodeToString(parameters.Exponent) }
        } });
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static Dictionary<string, string> Parse(string query)
    {
        var values = HttpUtility.ParseQueryString(query);
        return values.AllKeys.ToDictionary(key => key!, key => values[key]!);
    }
}
