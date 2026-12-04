using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HistoricRosterPlugin;

/// <summary>
/// Minimal client for the Anthropic Messages API (POST https://api.anthropic.com/v1/messages).
/// Kept free of AssettoServer/Serilog references so RosterTool can use it too.
/// </summary>
public sealed class AnthropicClient : IDisposable
{
    public const string DefaultEndpoint = "https://api.anthropic.com/v1/messages";
    public const string DefaultModel = "claude-sonnet-5-5";
    public const string ApiVersion = "2023-06-01";
    public const string ApiKeyEnvironmentVariable = "ANTHROPIC_API_KEY";

    private readonly HttpClient _http;
    private readonly string _endpoint;

    public string Model { get; }

    public AnthropicClient(string apiKey, string? model = null, string? endpoint = null, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("An Anthropic API key is required.", nameof(apiKey));

        Model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        _endpoint = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim();

        _http = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.Add("x-api-key", apiKey.Trim());
        _http.DefaultRequestHeaders.Add("anthropic-version", ApiVersion);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("HistoricRosterPlugin/1.0");
    }

    /// <summary>
    /// The key from the configured value, else the ANTHROPIC_API_KEY environment variable.
    /// Returns null when neither is set.
    /// </summary>
    public static string? ResolveApiKey(string? configuredKey)
    {
        if (!string.IsNullOrWhiteSpace(configuredKey)) return configuredKey.Trim();
        var fromEnv = Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable);
        return string.IsNullOrWhiteSpace(fromEnv) ? null : fromEnv.Trim();
    }

    /// <summary>Sends one user prompt and returns the text of the reply.</summary>
    public Task<string> AskAsync(string prompt, string? system = null, int maxTokens = 1024, CancellationToken ct = default)
        => SendAsync([new AnthropicMessage("user", prompt)], system, maxTokens, ct);

    /// <summary>Sends a conversation and returns the concatenated text blocks of the reply.</summary>
    public async Task<string> SendAsync(IReadOnlyList<AnthropicMessage> messages, string? system = null,
        int maxTokens = 1024, CancellationToken ct = default)
    {
        if (messages.Count == 0) throw new ArgumentException("At least one message is required.", nameof(messages));

        var body = new JsonObject
        {
            ["model"] = Model,
            ["max_tokens"] = maxTokens,
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject
            {
                ["role"] = m.Role,
                ["content"] = m.Content,
            }).ToArray()),
        };
        if (!string.IsNullOrWhiteSpace(system)) body["system"] = system;

        using var json = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = json };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            // Overloaded or rate limited: wait as asked (or a few seconds) and retry a few times.
            var status = (int)response.StatusCode;
            if ((status == 429 || status == 529) && attempt <= 4)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(3 * attempt);
                if (wait > TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
                await Task.Delay(wait, ct);
                continue;
            }

            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new AnthropicApiException(response.StatusCode, ExtractErrorMessage(text));

            return ExtractText(text);
        }
    }

    private static string ExtractText(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            throw new AnthropicApiException(HttpStatusCode.OK, "Reply had no content.");

        var sb = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (block.TryGetProperty("type", out var type) && type.GetString() == "text"
                && block.TryGetProperty("text", out var text))
                sb.Append(text.GetString());
        }
        return sb.ToString();
    }

    private static string ExtractErrorMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("message", out var message))
                return message.GetString() ?? json;
        }
        catch (JsonException)
        {
            // Not JSON: fall through and return the raw body.
        }
        return json.Length > 300 ? json[..300] : json;
    }

    public void Dispose() => _http.Dispose();
}

public sealed record AnthropicMessage(string Role, string Content);

public sealed class AnthropicApiException(HttpStatusCode status, string message)
    : Exception($"Anthropic API returned HTTP {(int)status}: {message}")
{
    public HttpStatusCode Status { get; } = status;
}
