using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.Plugin.OpenAi;

/// <summary>Requests that use the ChatGPT plan of the signed-in user.</summary>
internal sealed class OpenAiChatGptClient(HttpClient httpClient, OpenAiChatGptAccount account)
{
    /// <summary>
    /// Processes input text with the selected provider configuration.
    /// </summary>
    public async Task<string> ProcessAsync(
        string systemPrompt,
        string userText,
        string model,
        string? reasoningEffort,
        CancellationToken ct)
    {
        var (text, clientId) = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, OpenAiChatGptService.ResponsesUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Content = OpenAiJson.CreateJsonContent(CreateRequestBody(model, systemPrompt, userText, reasoningEffort));
            return request;
        }, ParseReply, ct);
        account.SetUsageLimitReached(clientId, false);
        return text;
    }

    /// <summary>The models the plan offers for apps in OpenAI's order, and the registration they belong to.</summary>
    public async Task<(IReadOnlyList<OpenAiChatGptModel> Models, string ClientId)> FetchModelsAsync(CancellationToken ct)
    {
        return await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, OpenAiChatGptService.ModelsUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }, ParseModels, ct);
    }

    private static IReadOnlyList<OpenAiChatGptModel> ParseModels(string json)
    {
        var models = JsonSerializer.Deserialize<ModelsResponse>(json, JsonSerializerOptions.Web)?.Models
            ?? throw new JsonException("The model list is missing.");
        return models
            .OfType<OpenAiChatGptModel>()
            .Where(model => !string.IsNullOrWhiteSpace(model.Slug)
                && (model.Visibility is null || model.Visibility.Equals("list", StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(model => model.Slug)
            .ToList();
    }

    private sealed record ModelsResponse(List<OpenAiChatGptModel?>? Models);

    /// <summary>
    /// Sends a request with the ChatGPT sign-in, a second time with a renewed token if OpenAI does not accept the
    /// first one: only the renewal tells whether the user disconnected TypeWhisper.
    /// </summary>
    private async Task<(T Result, string ClientId)> SendAsync<T>(
        Func<HttpRequestMessage> createRequest, Func<string, T> parse, CancellationToken ct)
    {
        OpenAiChatGptAccount.Token? rejected = null;
        while (true)
        {
            var token = await account.TokenAsync(rejected, ct);
            using var request = createRequest();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
            using var response = await OpenAiApiTransport.SendAsync(httpClient, request, OpenAiApiTransport.RequestTimeout, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && rejected is null)
            {
                rejected = token;
                continue;
            }
            var body = await response.Content.ReadAsStringAsync(ct);
            try
            {
                return response.IsSuccessStatusCode ? (parse(body), token.ClientId)
                    : throw Error(body, (int)response.StatusCode, OpenAiApiTransport.RetryAfter(response));
            }
            catch (OpenAiChatGptException ex)
            {
                if (ex.Error == OpenAiChatGptError.UsageLimitReached) account.SetUsageLimitReached(token.ClientId, true);
                if (ex.Error == OpenAiChatGptError.PlanUsageNotAllowed) await account.PlanUsageWasRefusedAsync(token);
                throw;
            }
        }
    }

    // OpenAI rejects a temperature and an output limit here.
    internal static Dictionary<string, JsonElement> CreateRequestBody(
        string model,
        string systemPrompt,
        string userText,
        string? reasoningEffort)
    {
        var body = OpenAiResponsesClient.CreateRequestBody(model, systemPrompt, userText, reasoningEffort);
        body.Remove("max_output_tokens");
        body["stream"] = OpenAiJson.Element(true);
        return body;
    }

    /// <summary>
    /// The text of a finished reply. A reply that failed or broke off is an error, even when part of the text
    /// arrived: a dictation must not be replaced by half of it.
    /// </summary>
    internal static string ParseReply(string eventStream)
    {
        var text = new StringBuilder();
        foreach (var line in eventStream.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            // A damaged event may have carried a part of the text.
            if (Parse(line[5..]) is not { } json) break;
            using (json)
            {
                var data = json.RootElement;
                if (data.ValueKind != JsonValueKind.Object) continue;
                LlmResponseTruncationGuard.ThrowIfResponsesApiIncomplete(data, "ChatGPT");
                switch (GetString(data, "type"))
                {
                    case "response.output_text.delta":
                        text.Append(GetString(data, "delta"));
                        break;
                    case "response.completed":
                        return text.ToString().Trim() is { Length: > 0 } completed ? completed
                            : OpenAiResponsesClient.ParseResponse(Property(data, "response")?.GetRawText() ?? "");
                    case "response.failed":
                        throw Error(Property(data, "response")?.GetRawText() ?? "", statusCode: null);
                    case "error":
                        throw Error(data.GetRawText(), statusCode: null);
                }
            }
        }
        throw new PluginRequestException("ChatGPT disconnected before confirming the complete response.", PluginRequestFailureKind.Network);
    }

    private static PluginRequestException Error(string body, int? statusCode, TimeSpan? retryAfter = null) => ErrorCode(body) switch
    {
        "subscription_sharing_usage_limit_exceeded" => new OpenAiChatGptException(OpenAiChatGptError.UsageLimitReached),
        "subscription_sharing_user_not_eligible" => new OpenAiChatGptException(OpenAiChatGptError.PlanUsageNotEligible),
        "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable" =>
            new OpenAiChatGptException(OpenAiChatGptError.TemporarilyUnavailable),
        "chatpass_v2_scope_not_authorized" or "chatpass_v2_invalid_authorization_context" =>
            new OpenAiChatGptException(OpenAiChatGptError.PlanUsageNotAllowed),
        _ => statusCode switch
        {
            401 => new OpenAiChatGptException(OpenAiChatGptError.SignInEnded),
            503 => new OpenAiChatGptException(OpenAiChatGptError.TemporarilyUnavailable),
            429 => new PluginRequestException("Rate limit reached, please wait", PluginRequestFailureKind.RateLimit, 429, retryAfter),
            { } status => new PluginRequestException($"OpenAI API error {status}.", OpenAiApiTransport.FailureKind(status), status, retryAfter),
            null => new PluginRequestException("ChatGPT text processing failed.", PluginRequestFailureKind.ServerError)
        }
    };

    /// <summary>OAuth endpoints send the code as <c>error</c>, the API inside of it.</summary>
    internal static string? ErrorCode(string body)
    {
        using var json = Parse(body);
        if (json is null) return null;
        return Property(json.RootElement, "error") is { ValueKind: JsonValueKind.Object } error && GetString(error, "code") is { } code
            ? code : GetString(json.RootElement, "error") ?? GetString(json.RootElement, "code");
    }

    private static JsonDocument? Parse(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
    }

    private static JsonElement? Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) ? property : null;

    private static string? GetString(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
}
