using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace HistoricRosterPlugin.Ai;

/// <summary>Which services the AI features use.</summary>
public enum AiUse { FreeFirst, FreeOnly, PaidFirst }

/// <summary>
/// The AI services' settings, saved in settings.json. The API keys are encrypted for your Windows user (DPAPI), so the file is useless
/// on another account or PC. The environment variables in <see cref="AiService"/> (GEMINI_API_KEY, OPENAI_API_KEY ...) work too.
/// </summary>
public class AiSettings
{
    /// <summary>Free services first and paid ones only when those fail, free ones only, or paid ones first.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AiUse Use { get; set; } = AiUse.FreeFirst;
    /// <summary>The paid service used before the other paid ones.</summary>
    public string Preferred { get; set; } = nameof(AiProvider.OpenAI);
    /// <summary>When the preferred paid service fails, use the other paid ones.</summary>
    public bool Fallback { get; set; } = true;

    /// <summary>The free services' keys and models, by provider name.</summary>
    public Dictionary<string, SavedService> Services { get; set; } = new();
    /// <summary>The paid image model for liveries (the free way is the Gemini app).</summary>
    public string GeminiImageModel { get; set; } = GeminiImages.DefaultModel;


    public string? OpenAiKeyProtected { get; set; }
    public string OpenAiModel { get; set; } = AiService.Of(AiProvider.OpenAI).DefaultModel;
    public string? OpenAiUrl { get; set; }

    public string? DeepSeekKeyProtected { get; set; }
    public string DeepSeekModel { get; set; } = AiService.Of(AiProvider.DeepSeek).DefaultModel;
    public string? DeepSeekUrl { get; set; }

    public string? AnthropicKeyProtected { get; set; }
    public string AnthropicModel { get; set; } = AiService.Of(AiProvider.Anthropic).DefaultModel;
    public string? AnthropicUrl { get; set; }

    /// <summary>Generated liveries take each team's real colour (asked from the AI).</summary>
    public bool TeamColours { get; set; } = true;

    public class SavedService
    {
        public string? KeyProtected { get; set; }
        /// <summary>Empty = the service's default, so it follows the program when a model is retired.</summary>
        public string? Model { get; set; }
        public string? Url { get; set; }
    }

    [JsonIgnore] public string GeminiKey => Free(AiProvider.Gemini).ApiKey;

    [JsonIgnore]
    public string OpenAiKey
    {
        get => Unprotect(OpenAiKeyProtected) ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "";
        set => OpenAiKeyProtected = Protect(value);
    }

    [JsonIgnore]
    public string DeepSeekKey
    {
        get => Unprotect(DeepSeekKeyProtected) ?? Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY") ?? "";
        set => DeepSeekKeyProtected = Protect(value);
    }

    [JsonIgnore]
    public string AnthropicKey
    {
        get => Unprotect(AnthropicKeyProtected) ?? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") ?? "";
        set => AnthropicKeyProtected = Protect(value);
    }

    // Never serialized: these carry the decrypted keys.
    [JsonIgnore] public AiEndpoint OpenAi => new(AiProvider.OpenAI, KeyFor(AiProvider.OpenAI, OpenAiKey), OpenAiModel, OpenAiUrl);
    [JsonIgnore] public AiEndpoint DeepSeek => new(AiProvider.DeepSeek, KeyFor(AiProvider.DeepSeek, DeepSeekKey), DeepSeekModel, DeepSeekUrl);
    [JsonIgnore] public AiEndpoint Anthropic => new(AiProvider.Anthropic, KeyFor(AiProvider.Anthropic, AnthropicKey), AnthropicModel, AnthropicUrl);

    /// <summary>A service's connection as set up here (usable or not).</summary>
    public AiEndpoint Endpoint(AiProvider p) => p switch
    {
        AiProvider.OpenAI => OpenAi,
        AiProvider.DeepSeek => DeepSeek,
        AiProvider.Anthropic => Anthropic,
        _ => Free(p) with { ApiKey = KeyFor(p, Free(p).ApiKey) },
    };

    private AiEndpoint Free(AiProvider p)
    {
        var service = AiService.Of(p);
        var saved = Services.GetValueOrDefault(p.ToString());
        return new AiEndpoint(p, Unprotect(saved?.KeyProtected) ?? Environment.GetEnvironmentVariable(service.KeyVariable) ?? "",
            string.IsNullOrWhiteSpace(saved?.Model) ? service.DefaultModel : saved.Model, saved?.Url);
    }

    /// <summary>Saves a service's key, model and address. Empty model or address = the default.</summary>
    public void Set(AiProvider p, string key, string? model, string? url)
    {
        var service = AiService.Of(p);
        model = string.IsNullOrWhiteSpace(model) ? service.DefaultModel : model.Trim();
        url = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        // A key that comes from an environment variable stays there: saved, it would no longer follow the variable.
        var stored = p switch { AiProvider.OpenAI => OpenAiKeyProtected, AiProvider.DeepSeek => DeepSeekKeyProtected, AiProvider.Anthropic => AnthropicKeyProtected,
            _ => Services.TryGetValue(p.ToString(), out var old) ? old.KeyProtected : null };
        if (Unprotect(stored) == null && key == Environment.GetEnvironmentVariable(service.KeyVariable)) key = "";
        switch (p)
        {
            case AiProvider.OpenAI: (OpenAiKey, OpenAiModel, OpenAiUrl) = (key, model, url); break;
            case AiProvider.DeepSeek: (DeepSeekKey, DeepSeekModel, DeepSeekUrl) = (key, model, url); break;
            case AiProvider.Anthropic: (AnthropicKey, AnthropicModel, AnthropicUrl) = (key, model, url); break;
            default:
                Services[p.ToString()] = new SavedService { KeyProtected = Protect(key), Model = model == service.DefaultModel ? null : model, Url = url };
                break;
        }
    }



    /// <summary>When set, the other services count as not set up, whether their key is saved or in the environment.</summary>
    [JsonIgnore] public AiProvider? Only { get; set; }

    private string KeyFor(AiProvider provider, string key) => Only == null || Only == provider ? key : "";

    [JsonIgnore] public bool Configured => Order().Count > 0;

    private List<AiEndpoint> FreeServices() => AiService.All.Where(s => s.Free).Select(s => Endpoint(s.Provider)).Where(e => e.Usable).ToList();

    private List<AiEndpoint> PaidServices()
    {
        var paid = new[] { OpenAi, DeepSeek, Anthropic }.Where(e => e.Usable)
            .OrderBy(e => e.Provider.ToString() == Preferred ? 0 : 1).ToList();
        return Fallback ? paid : paid.Take(1).ToList();
    }

    /// <summary>The services set up, in the order they are tried for one answer.</summary>
    private List<AiEndpoint> Order()
    {
        // Asked for by name: that one, whatever the order says.
        if (Only != null) return FreeServices().Concat(PaidServices()).ToList();
        return Use switch
        {
            AiUse.FreeOnly => FreeServices(),
            AiUse.PaidFirst => PaidServices().Concat(FreeServices()).ToList(),
            _ => FreeServices().Concat(PaidServices()).ToList(),
        };
    }

    public AiClient CreateClient() => new(Order());

    /// <summary>
    /// The services for work that asks each of them and compares the answers (database jobs, finding mods): the free
    /// ones, or the paid ones when those come first or no free one is set up.
    /// </summary>
    public List<AiEndpoint> CrossCheck()
    {
        var order = Order();
        return order.Where(e => e.Free == order[0].Free).ToList(); // none set up: the filter never runs
    }

    public AiAssistant CreateAssistant() => new(CreateClient());

    /// <summary>The "Ai" part of the Historic Roster program's settings.json (for RosterTool); defaults when missing.</summary>
    public static AiSettings LoadFromProgram()
    {
        var path = AppData.PathOf("settings.json");
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path))?["Ai"] is JsonObject ai)
                return ai.Deserialize<AiSettings>() ?? new AiSettings();
        }
        catch { /* unreadable: defaults (environment variables still work) */ }
        return new AiSettings();
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("HistoricRoster.AI");

    private static string? Protect(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !OperatingSystem.IsWindows()) return null;
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(data);
    }

    private static string? Unprotect(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored) || !OperatingSystem.IsWindows()) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser)); }
        catch { return null; } // another user or PC: the key has to be entered again
    }
}
