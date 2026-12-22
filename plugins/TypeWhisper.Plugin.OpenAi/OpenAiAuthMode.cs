namespace TypeWhisper.Plugin.OpenAi;

internal enum OpenAiAuthMode
{
    ApiKey,
    ChatGpt
}

internal static class OpenAiAuthModeExtensions
{
    public static string ToStorageValue(this OpenAiAuthMode mode) =>
        mode == OpenAiAuthMode.ChatGpt ? "chatgpt" : "api-key";

    public static OpenAiAuthMode Parse(string? value) =>
        string.Equals(value, "chatgpt", StringComparison.OrdinalIgnoreCase)
            ? OpenAiAuthMode.ChatGpt
            : OpenAiAuthMode.ApiKey;
}
