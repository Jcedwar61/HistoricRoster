using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HistoricRosterPlugin.Ai;

/// <summary>The AI services the program can use: all in the cloud, some with a free tier.</summary>
public enum AiProvider { Gemini, Groq, OpenRouter, Zai, OpenAI, DeepSeek, Anthropic }

/// <summary>
/// What the program knows about a service. All but Anthropic (Claude, which has its own Messages API) speak the OpenAI
/// chat-completions API.
/// </summary>
/// <param name="Free">Has models that cost nothing; the models listed here are those.</param>
/// <param name="Models">Suggested models, the default first. A free service's are also tried in this order when one's
/// daily limit is used up: each has a limit of its own.</param>
/// <param name="Note">What to know before using it.</param>
public record AiService(AiProvider Provider, string Name, bool Free, string Url, string KeyVariable, string KeyPage, string Note, params string[] Models)
{
    public static readonly IReadOnlyList<AiService> All = new AiService[]
    {
        new(AiProvider.Gemini, "Google Gemini", true, "https://generativelanguage.googleapis.com/v1beta/openai", "GEMINI_API_KEY", "https://aistudio.google.com/apikey",
            "Free with a Google account, as long as the key's project has no billing.",
            "gemini-3.8-flash", "gemini-4-hydrogen", "gemini-3.6-flash", "gemini-3.5-flash-lite", "gemini-3.1-flash-lite"),
        new(AiProvider.Groq, "Groq", true, "https://api.groq.com/openai/v1", "GROQ_API_KEY", "https://console.groq.com/keys",
            "Free plan without a card; fast open models. Long questions can be over its per-minute limit.",
            "openai/gpt-oss-120b", "qwen/qwen3.8-27b", "openai/gpt-oss-20b"),
        new(AiProvider.OpenRouter, "OpenRouter", true, "https://openrouter.ai/api/v1", "OPENROUTER_API_KEY", "https://openrouter.ai/settings/keys",
            "Free without a card: \"openrouter/free\" picks one of its free models (their names end in \":free\").",
            "openrouter/free"),
        new(AiProvider.Zai, "Z.ai (GLM)", true, "https://api.z.ai/api/paas/v4", "ZAI_API_KEY", "https://z.ai/manage-apikey/apikey-list",
            "The GLM Flash models listed here are free; its other models are paid.",
            "glm-4.7-flash", "glm-4.5-flash"),
        new(AiProvider.OpenAI, "OpenAI", false, "https://api.openai.com/v1", "OPENAI_API_KEY", "https://platform.openai.com/api-keys",
            "Paid. The only one here that searches the web for its answers.",
            "gpt-5-mini", "gpt-5", "gpt-5-nano", "gpt-4.1-mini", "gpt-4o-mini"),
        new(AiProvider.DeepSeek, "DeepSeek", false, "https://api.deepseek.com/v1", "DEEPSEEK_API_KEY", "https://platform.deepseek.com/api_keys",
            "Paid.", "deepseek-chat", "deepseek-reasoner"),
        new(AiProvider.Anthropic, "Anthropic", false, "https://api.anthropic.com/v1", "ANTHROPIC_API_KEY", "https://console.anthropic.com/settings/keys",
            "Paid.", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-opus-5-5"),
    };

    public static AiService Of(AiProvider p) => All.First(s => s.Provider == p);
    public string DefaultModel => Models[0];
}

/// <summary>One provider's connection: key, model and address.</summary>
public record AiEndpoint(AiProvider Provider, string ApiKey, string Model, string? BaseUrl = null)
{
    public AiService Service => AiService.Of(Provider);
    public string Url => (string.IsNullOrWhiteSpace(BaseUrl) ? Service.Url : BaseUrl.Trim()).TrimEnd('/');
    public string Name => Service.Name;
    /// <summary>Costs nothing to use, within the service's free limits.</summary>
    public bool Free => Service.Free;
    public bool Usable => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Model);

    /// <summary>This model, then the free ones that stand in when its limit is reached.</summary>
    internal IEnumerable<AiEndpoint> WithBackups()
    {
        yield return this;
        if (!Free) yield break;
        foreach (var m in Service.Models.Where(m => !m.Equals(Model.Trim(), StringComparison.OrdinalIgnoreCase)))
            yield return this with { Model = m };
    }
}

public record AiMessage(string Role, string Content)
{
    public static AiMessage System(string text) => new("system", text);
    public static AiMessage User(string text) => new("user", text);
    public static AiMessage Assistant(string text) => new("assistant", text);
}

public class AiException : Exception
{
    public AiException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>Set when a per-minute limit was reached: asking again after this long works.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>
/// Talks to the AI services. Requests go to the first provider and, when it fails, to the others in their order.
/// Nothing is sent unless a feature that needs it is used.
/// </summary>
public class AiClient
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromMinutes(3) };

    /// <summary>For tests: answers instead of the services.</summary>
    internal static HttpClient? TestHttp { get; set; }

    /// <summary>Sends the request. A timeout is an error like any other: HttpClient reports it as a cancellation, which
    /// callers would take for the user stopping the work.</summary>
    private static async Task<HttpResponseMessage> SendAsync(AiEndpoint ep, HttpRequestMessage req, CancellationToken ct,
        HttpCompletionOption option = HttpCompletionOption.ResponseContentRead)
    {
        try { return await (TestHttp ?? SharedHttp).SendAsync(req, option, ct); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { throw new AiException($"{ep.Name} didn't answer in time.", ex); }
    }

    /// <summary>Unattended work: when every service only reached its per-minute limit, wait and ask again.</summary>
    public bool WaitForLimits { get; init; }
    /// <summary>For tests: the waiting.</summary>
    internal static Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    /// <summary>The providers to try, in order.</summary>
    public IReadOnlyList<AiEndpoint> Endpoints { get; }

    public AiClient(IEnumerable<AiEndpoint> endpoints) => Endpoints = endpoints.Where(e => e.Usable).SelectMany(e => e.WithBackups()).ToList();

    public bool Configured => Endpoints.Count > 0;

    /// <summary>Which provider answered the last request ("OpenAI (gpt-5-mini)").</summary>
    public string? LastUsed { get; private set; }

    // ------------------------------------------------------------------ requests

    /// <summary>A complete answer as text.</summary>
    public async Task<string> CompleteAsync(IReadOnlyList<AiMessage> messages, CancellationToken ct = default, bool json = false)
    {
        return await WithFallback(async ep =>
        {
            var (resp, body) = await AskAsync(json);
            // Some models don't take JSON mode; the prompt asks for JSON as well.
            if (json && (int)resp.StatusCode is 400 or 422) { resp.Dispose(); (resp, body) = await AskAsync(false); }
            using (resp) if (!resp.IsSuccessStatusCode) throw Error(ep, resp, body);
            JsonNode? node;
            try { node = JsonNode.Parse(body); }
            catch (JsonException ex) { throw new AiException($"{ep.Name}'s answer wasn't readable (is the address right?).", ex); }
            var text = ep.Provider == AiProvider.Anthropic
                ? string.Concat((node?["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                    .Where(b => b["type"]?.ToString() == "text").Select(b => b["text"]?.ToString()))
                : Text((First(node?["choices"])?["message"] as JsonObject)?["content"]);
            // Some open models write their thinking into the answer.
            if (text != null) text = Regex.Replace(text, @"^\s*<think>.*?</think>\s*", "", RegexOptions.Singleline);
            return string.IsNullOrWhiteSpace(text) ? throw new AiException($"{ep.Name} returned no answer.") : text;

            async Task<(HttpResponseMessage, string)> AskAsync(bool jsonMode)
            {
                using var req = Request(ep, messages, stream: false, jsonMode);
                var resp = await SendAsync(ep, req, ct);
                try { return (resp, await resp.Content.ReadAsStringAsync(ct)); }
                catch { resp.Dispose(); throw; }
            }
        }, ct);
    }

    /// <summary>A JSON object answer (the prompt must ask for JSON), parsed.</summary>
    public async Task<JsonObject> CompleteJsonAsync(IReadOnlyList<AiMessage> messages, CancellationToken ct = default)
    {
        var text = await CompleteAsync(messages, ct, json: true);
        // Some models wrap JSON in a code fence despite JSON mode.
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) throw new AiException("The AI's answer wasn't JSON.");
        try { return JsonNode.Parse(text[start..(end + 1)]) as JsonObject ?? throw new AiException("The AI's answer wasn't a JSON object."); }
        catch (JsonException ex) { throw new AiException("The AI's answer wasn't valid JSON.", ex); }
    }

    /// <summary>The answer piece by piece as it is written (for text shown live).</summary>
    public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<AiMessage> messages, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!Configured) throw new AiException(NotConfiguredText);
        var errors = new List<string>();
        foreach (var ep in Awake())
        {
            HttpResponseMessage resp;
            try
            {
                using var req = Request(ep, messages, stream: true, json: false);
                resp = await SendAsync(ep, req, ct, HttpCompletionOption.ResponseHeadersRead);
                if (!resp.IsSuccessStatusCode)
                {
                    using (resp) throw Error(ep, resp, await resp.Content.ReadAsStringAsync(ct));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                errors.Add(ex is AiException ? ex.Message : $"{ep.Name}: {ex.Message}");
                continue; // next provider
            }

            LastUsed = $"{ep.Name} ({ep.Model})";
            var any = false;
            string? failed = null;
            using (resp)
            {
                await using var s = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(s, Encoding.UTF8);
                while (true)
                {
                    string? piece = null;
                    var stop = false;
                    try
                    {
                        if (await reader.ReadLineAsync(ct) is not { } line) break;
                        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                        var data = line[5..].Trim();
                        if (data == "[DONE]") break;
                        var node = JsonNode.Parse(data) as JsonObject;
                        if (ep.Provider == AiProvider.Anthropic)
                        {
                            // Anthropic's events: text arrives in content_block_delta; an error event ends the answer.
                            switch (node?["type"]?.ToString())
                            {
                                case "content_block_delta": piece = node?["delta"]?["text"]?.ToString(); break;
                                case "message_stop": stop = true; break;
                                case "error": throw new AiException($"{ep.Name}: {node?["error"]?["message"]}");
                            }
                        }
                        // OpenAI-style: an error can come in the stream; the last piece can have no choices (usage only).
                        else if (node?["error"] is JsonObject error) throw new AiException($"{ep.Name}: {error["message"]}");
                        else piece = Text((First(node?["choices"])?["delta"] as JsonObject)?["content"]);
                    }
                    catch (JsonException) { /* keep-alive or partial line */ }
                    // Nothing shown yet: the next provider can still answer.
                    catch (Exception ex) when (!any && !ct.IsCancellationRequested)
                    {
                        failed = ex is AiException ? ex.Message : $"{ep.Name}: {ex.Message}";
                        break;
                    }
                    if (stop) break;
                    if (string.IsNullOrEmpty(piece)) continue;
                    any = true;
                    yield return piece;
                }
            }
            if (any) yield break;
            errors.Add(failed ?? $"{ep.Name} returned no answer.");
        }
        throw new AiException(string.Join(" / ", errors));
    }

    private static JsonObject? First(JsonNode? array) => array is JsonArray { Count: > 0 } a ? a[0] as JsonObject : null;

    /// <summary>A JSON string's text; null for anything else.</summary>
    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// An answer researched on the web (OpenAI's Responses API with its web_search tool), with the pages it cited.
    /// OpenAI only: the others have none, or none that is free.
    /// </summary>
    public static async Task<(string Text, IReadOnlyList<(string Url, string Title)> Citations)> WebSearchAsync(
        AiEndpoint ep, string prompt, CancellationToken ct = default)
    {
        if (ep.Provider != AiProvider.OpenAI) throw new AiException($"{ep.Name} can't search the web.");
        var body = new JsonObject
        {
            ["model"] = ep.Model.Trim(),
            ["input"] = prompt,
            ["tools"] = new JsonArray(new JsonObject { ["type"] = "web_search" }),
        };
        // Reasoning models think long by default; a search answer doesn't need it.
        var m = ep.Model.Trim().ToLowerInvariant();
        if (m.StartsWith("gpt-5") || m.StartsWith("o3") || m.StartsWith("o4")) body["reasoning"] = new JsonObject { ["effort"] = "low" };
        using var req = new HttpRequestMessage(HttpMethod.Post, ep.Url + "/responses")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey.Trim());
        using var resp = await SendAsync(ep, req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw Error(ep, resp, text, " web search");

        var answer = new StringBuilder();
        var cites = new List<(string, string)>();
        foreach (var item in (JsonNode.Parse(text)?["output"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            if (item["type"]?.ToString() != "message") continue;
            foreach (var part in (item["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                if (part["type"]?.ToString() != "output_text") continue;
                answer.Append(part["text"]?.ToString());
                foreach (var a in (part["annotations"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    if (a["type"]?.ToString() == "url_citation" && a["url"]?.ToString() is { Length: > 0 } u)
                        cites.Add((u, a["title"]?.ToString() ?? ""));
            }
        }
        if (answer.Length == 0) throw new AiException($"{ep.Name} web search returned no answer.");
        return (answer.ToString(), cites);
    }

    /// <summary>One request to Google's own (not OpenAI-style) API, used for images.</summary>
    internal static async Task<JsonNode?> PostGoogleAsync(string url, string apiKey, JsonObject body, CancellationToken ct)
    {
        var ep = new AiEndpoint(AiProvider.Gemini, apiKey, "image");
        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            req.Headers.Add("x-goog-api-key", apiKey.Trim());
            using var resp = await SendAsync(ep, req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                try { return JsonNode.Parse(text); }
                catch (JsonException ex) { throw new AiException("Gemini's answer wasn't readable.", ex); }
            }
            // Image models have no free tier: Google reports that as a limit of 0.
            if (text.Contains("limit: 0") || (int)resp.StatusCode == 403)
                throw new AiException($"Google Gemini: this key can't make images. They need billing on the key's Google project; the free way is the Gemini app. ({ErrorText(resp, text)})");
            var error = Error(ep, resp, text);
            if (error.RetryAfter is not { } wait || attempt >= 4) throw error;
            await Delay(wait, ct);
        }
    }

    /// <summary>The models the provider offers (for the settings window).</summary>
    public static async Task<List<string>> ListModelsAsync(AiEndpoint ep, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, ep.Url + "/models");
        Authorize(req, ep);
        using var resp = await SendAsync(ep, req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw Error(ep, resp, body);
        return (JsonNode.Parse(body)?["data"] as JsonArray ?? new JsonArray())
            .Select(m => Text((m as JsonObject)?["id"])).OfType<string>()
            // Google lists them as "models/gemini-...".
            .Select(id => id.StartsWith("models/") ? id[7..] : id).Order().ToList();
    }

    /// <summary>Checks a key and model with a tiny request. Returns the model's reply.</summary>
    public static Task<string> TestAsync(AiEndpoint ep, CancellationToken ct = default)
        => new AiClient(ep).CompleteAsync(new[] { AiMessage.User("Reply with the single word: ready") }, ct);

    /// <summary>This model only, without a stand-in.</summary>
    private AiClient(AiEndpoint only) => Endpoints = new[] { only };

    // ------------------------------------------------------------------ helpers

    public const string NotConfiguredText = "No AI service is set up. AI settings has free ones (Google Gemini, Groq, OpenRouter, Z.ai) and paid ones (OpenAI, DeepSeek, Anthropic).";
    public const string AnthropicVersion = "2023-06-01";
    /// <summary>Anthropic needs a cap on the answer length; this is generous for the program's longest texts.</summary>
    private const int AnthropicMaxTokens = 8192;

    private async Task<T> WithFallback<T>(Func<AiEndpoint, Task<T>> call, CancellationToken ct)
    {
        if (!Configured) throw new AiException(NotConfiguredText);
        for (var round = 1; ; round++)
        {
            var errors = new List<string>();
            TimeSpan? wait = null;
            foreach (var ep in Awake())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var r = await call(ep);
                    LastUsed = $"{ep.Name} ({ep.Model})";
                    return r;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    errors.Add(ex is AiException ? ex.Message : $"{ep.Name}: {ex.Message}");
                    if ((ex as AiException)?.RetryAfter is { } after && (wait == null || after < wait)) wait = after;
                }
            }
            if (!WaitForLimits || wait == null || round >= 6) throw new AiException(string.Join(" / ", errors));
            await Delay(wait.Value, ct);
        }
    }

    private static void Authorize(HttpRequestMessage req, AiEndpoint ep)
    {
        if (ep.Provider == AiProvider.Anthropic)
        {
            req.Headers.Add("x-api-key", ep.ApiKey.Trim());
            req.Headers.Add("anthropic-version", AnthropicVersion);
        }
        else req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.ApiKey.Trim());
    }

    private static HttpRequestMessage Request(AiEndpoint ep, IReadOnlyList<AiMessage> messages, bool stream, bool json)
    {
        if (ep.Provider == AiProvider.Anthropic)
        {
            // Anthropic takes the system prompt as its own field and has no JSON mode: the prompts ask for JSON.
            var system = string.Join("\n\n", messages.Where(m => m.Role == "system").Select(m => m.Content));
            var turns = messages.Where(m => m.Role != "system")
                .Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray();
            var anthropic = new JsonObject
            {
                ["model"] = ep.Model.Trim(),
                ["max_tokens"] = AnthropicMaxTokens,
                ["messages"] = new JsonArray(turns),
                ["stream"] = stream,
            };
            if (system.Length > 0) anthropic["system"] = system;
            var areq = new HttpRequestMessage(HttpMethod.Post, ep.Url + "/messages")
            {
                Content = new StringContent(anthropic.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            Authorize(areq, ep);
            return areq;
        }

        var body = new JsonObject
        {
            ["model"] = ep.Model.Trim(),
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
            ["stream"] = stream,
        };
        // DeepSeek's reasoner model doesn't take JSON mode; the prompt still asks for JSON.
        if (json && !ep.Model.Contains("reasoner", StringComparison.OrdinalIgnoreCase))
            body["response_format"] = new JsonObject { ["type"] = "json_object" };
        var req = new HttpRequestMessage(HttpMethod.Post, ep.Url + "/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        Authorize(req, ep);
        return req;
    }

    /// <summary>Models whose daily limit is used up (or that a key can't use), and until when they aren't asked again:
    /// asking them first every time would only slow things down.</summary>
    private static readonly ConcurrentDictionary<string, DateTime> Resting = new();
    private static string RestKey(AiEndpoint ep) => $"{ep.Url}|{ep.Model.Trim()}|{ep.ApiKey.GetHashCode()}";
    internal static void WakeAll() => Resting.Clear();

    private List<AiEndpoint> Awake()
    {
        var awake = Endpoints.Where(e => !Resting.TryGetValue(RestKey(e), out var until) || until < DateTime.UtcNow).ToList();
        return awake.Count > 0 ? awake : Endpoints.ToList();
    }

    private static AiException Error(AiEndpoint ep, HttpResponseMessage resp, string body, string what = "")
    {
        var after = RetryAfter(resp, body);
        if ((int)resp.StatusCode == 429 && after == null) Resting[RestKey(ep)] = DateTime.UtcNow.AddMinutes(30);
        return new($"{ep.Name}{(ep.Free ? $" ({ep.Model})" : "")}{what}: {ErrorText(resp, body)}") { RetryAfter = after };
    }

    /// <summary>How long until a per-minute limit is over; null for anything that waiting a minute doesn't fix.</summary>
    internal static TimeSpan? RetryAfter(HttpResponseMessage resp, string body)
    {
        if ((int)resp.StatusCode is not (429 or 503 or 529)) return null;
        // The services name the limit that was reached: a daily one comes back tomorrow, a limit of 0 never.
        if (Regex.IsMatch(body, @"per[-_ ]?day|\b[RT]PD\b|limit: 0\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) || body.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase)) return null;
        var wait = resp.Headers.RetryAfter?.Delta;
        if (wait == null && Regex.Match(body, @"""retryDelay""\s*:\s*""([\d.]+)s""|(?:retry|try again) in ([\d.]+)s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) is { Success: true } m
            && double.TryParse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
            wait = TimeSpan.FromSeconds(s);
        wait ??= TimeSpan.FromSeconds(20);
        return wait > TimeSpan.FromMinutes(2) ? null : wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait;
    }

    private static string ErrorText(HttpResponseMessage resp, string body)
    {
        string? msg = null;
        try
        {
            var root = JsonNode.Parse(body);
            // Google wraps the error in an array.
            var e = ((root is JsonArray { Count: > 0 } list ? list[0] : root) as JsonObject)?["error"];
            msg = e == null ? null : Text(e) ?? Text((e as JsonObject)?["message"]);
        }
        catch { /* not JSON: only the status is shown */ }
        var code = (int)resp.StatusCode;
        var hint = code switch
        {
            401 => " (check the API key)",
            402 => " (the account has no credit left)",
            404 => " (check the model name)",
            429 => " (rate limit or quota reached)",
            _ => "",
        };
        return $"HTTP {code}{hint}{(msg != null ? ": " + msg : "")}";
    }
}
