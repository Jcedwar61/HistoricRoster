using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace HistoricRosterTests;

/// <summary>The AI services without the internet: a fake answers instead.</summary>
public sealed class AiTests : IDisposable
{
    private readonly List<(string Url, string Model, bool Json)> _asked = new();
    private readonly List<TimeSpan> _waits = new();

    private class Fake(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            => answer(r, r.Content == null ? "" : await r.Content.ReadAsStringAsync(ct));
    }

    private void Answer(Func<string, string, HttpResponseMessage> answer)
        => AiClient.TestHttp = new HttpClient(new Fake((r, body) =>
        {
            var node = body.Length > 0 ? JsonNode.Parse(body) : null;
            var model = node?["model"]?.ToString() ?? "";
            _asked.Add((r.RequestUri!.ToString(), model, node?["response_format"] != null));
            return answer(r.RequestUri!.Host, model);
        }));

    public AiTests()
    {
        AiClient.WakeAll();
        AiClient.Delay = (t, _) => { _waits.Add(t); return Task.CompletedTask; };
    }

    public void Dispose() { AiClient.TestHttp = null; AiClient.Delay = Task.Delay; AiClient.WakeAll(); }

    private static HttpResponseMessage Reply(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Ok(string text)
        => Reply(HttpStatusCode.OK, new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["content"] = text } }) }.ToJsonString());
    private static readonly AiMessage[] Question = { AiMessage.User("hi") };
    private static AiEndpoint Ep(AiProvider p, string? model = null) => new(p, "key", model ?? AiService.Of(p).DefaultModel);
    private const string DailyLimit = """[{"error":{"code":429,"message":"You exceeded your current quota.","details":[{"quotaId":"GenerateRequestsPerDayPerProjectPerModel-FreeTier"},{"retryDelay":"20s"}]}}]""";
    private const string MinuteLimit = """[{"error":{"code":429,"message":"Slow down.","details":[{"quotaId":"GenerateRequestsPerMinutePerProjectPerModel-FreeTier"},{"retryDelay":"20s"}]}}]""";

    [Fact]
    public async Task UsedUpFreeModel_TheNextFreeOneAnswers_AndItIsntAskedAgainFirst()
    {
        var models = AiService.Of(AiProvider.Gemini).Models;
        Answer((_, m) => m == models[0] ? Reply(HttpStatusCode.TooManyRequests, DailyLimit) : Ok("yes"));
        var ai = new AiClient(new[] { Ep(AiProvider.Gemini) });
        Assert.Equal("yes", await ai.CompleteAsync(Question));
        Assert.Contains(models[1], ai.LastUsed);
        _asked.Clear();
        await ai.CompleteAsync(Question);
        Assert.Equal(models[1], Assert.Single(_asked).Model);
    }

    [Fact]
    public async Task FreeServiceDown_ThePaidOneAnswers()
    {
        Answer((host, _) => host.Contains("openai.com") ? Ok("paid") : Reply(HttpStatusCode.ServiceUnavailable, "{}"));
        var ai = new AiClient(new[] { Ep(AiProvider.OpenRouter), Ep(AiProvider.OpenAI) });
        Assert.Equal("paid", await ai.CompleteAsync(Question));
        Assert.StartsWith("OpenAI", ai.LastUsed);
    }

    [Fact]
    public async Task UnattendedJob_WaitsForAPerMinuteLimit()
    {
        var calls = 0;
        Answer((_, _) => ++calls <= AiService.Of(AiProvider.Gemini).Models.Length ? Reply(HttpStatusCode.TooManyRequests, MinuteLimit) : Ok("later"));
        Assert.Equal("later", await new AiClient(new[] { Ep(AiProvider.Gemini) }) { WaitForLimits = true }.CompleteAsync(Question));
        Assert.True(Assert.Single(_waits) >= TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task UnattendedJob_DoesntWaitForADailyLimit()
    {
        Answer((_, _) => Reply(HttpStatusCode.TooManyRequests, DailyLimit));
        await Assert.ThrowsAsync<AiException>(() => new AiClient(new[] { Ep(AiProvider.Gemini) }) { WaitForLimits = true }.CompleteAsync(Question));
        Assert.Empty(_waits);
    }

    [Fact]
    public async Task ModelWithoutJsonMode_IsAskedWithoutIt_AndItsThinkingIsDropped()
    {
        Answer((_, _) => _asked[^1].Json ? Reply(HttpStatusCode.BadRequest, """{"error":{"message":"response_format not supported"}}""")
            : Ok("<think>{\"a\":1}</think>\n```json\n{\"b\":2}\n```"));
        var o = await new AiClient(new[] { Ep(AiProvider.OpenRouter) }).CompleteJsonAsync(Question);
        Assert.Equal(2, (int)o["b"]!);
        Assert.False(o.ContainsKey("a"));
    }

    [Fact]
    public async Task GooglesListedError_IsReadable()
    {
        Answer((_, _) => Reply(HttpStatusCode.BadRequest, """[{"error":{"code":400,"message":"Please pass a valid API key."}}]"""));
        var ex = await Assert.ThrowsAsync<AiException>(() => AiClient.TestAsync(Ep(AiProvider.Gemini)));
        Assert.Contains("valid API key", ex.Message);
        Assert.DoesNotContain("[{", ex.Message);
    }

    [Fact]
    public async Task Timeout_IsAnErrorNotACancellation()
    {
        AiClient.TestHttp = new HttpClient(new Fake((_, _) => throw new TaskCanceledException()));
        var ex = await Assert.ThrowsAsync<AiException>(() => AiClient.TestAsync(Ep(AiProvider.Groq)));
        Assert.Contains("in time", ex.Message);
    }

    [Fact]
    public async Task Stream_GivesThePieces_AndSkipsTheUsageLine()
    {
        Answer((_, _) => Reply(HttpStatusCode.OK, "data: {\"choices\":[{\"delta\":{\"content\":\"Mo\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"naco\"}}]}\n\ndata: {\"choices\":[],\"usage\":{}}\n\ndata: [DONE]\n\n"));
        var text = "";
        await foreach (var p in new AiClient(new[] { Ep(AiProvider.Groq) }).StreamAsync(Question)) text += p;
        Assert.Equal("Monaco", text);
    }

    // ------------------------------------------------------------------ settings

    private static AiSettings Settings(params AiProvider[] withKey)
    {
        foreach (var s in AiService.All) Environment.SetEnvironmentVariable(s.KeyVariable, null);
        var settings = new AiSettings();
        // From the environment: saved keys are encrypted with Windows' own store.
        foreach (var p in withKey) Environment.SetEnvironmentVariable(AiService.Of(p).KeyVariable, "key-" + p);
        return settings;
    }

    private static AiProvider[] Order(AiSettings s) => s.CreateClient().Endpoints.Select(e => e.Provider).Distinct().ToArray();

    [Fact]
    public void FreeServicesComeFirst_AndPaidOnesStayAnOption()
    {
        var s = Settings(AiProvider.OpenAI, AiProvider.Groq, AiProvider.Gemini);
        Assert.Equal(new[] { AiProvider.Gemini, AiProvider.Groq, AiProvider.OpenAI }, Order(s));
        s.Use = AiUse.FreeOnly;
        Assert.Equal(new[] { AiProvider.Gemini, AiProvider.Groq }, Order(s));
        s.Use = AiUse.PaidFirst;
        Assert.Equal(AiProvider.OpenAI, Order(s)[0]);
    }

    [Fact]
    public void FreeOnly_NeverUsesAPaidKey()
    {
        var s = Settings(AiProvider.OpenAI, AiProvider.Anthropic);
        s.Use = AiUse.FreeOnly;
        Assert.Empty(Order(s));
        Assert.Empty(s.CrossCheck());
        Assert.False(s.Configured);
    }

    [Fact]
    public void DatabaseJobs_CompareTheFreeServices()
        => Assert.Equal(new[] { AiProvider.Gemini, AiProvider.Zai }, Settings(AiProvider.Zai, AiProvider.Gemini, AiProvider.DeepSeek).CrossCheck().Select(e => e.Provider));

    [Fact]
    public void SavedSettings_ComeBack_AndADefaultModelIsntPinned()
    {
        var s = Settings(AiProvider.Groq);
        s.Set(AiProvider.Groq, "", null, null);
        s.Set(AiProvider.OpenRouter, "k", "some/model:free", " https://proxy.example/v1/ ");
        var json = System.Text.Json.JsonSerializer.Serialize(s);
        var back = System.Text.Json.JsonSerializer.Deserialize<AiSettings>(json)!;
        if (OperatingSystem.IsWindows()) Assert.Equal("k", back.Endpoint(AiProvider.OpenRouter).ApiKey);
        Assert.DoesNotContain("\"k\"", json);
        Assert.Null(back.Services["Groq"].Model);
        Assert.Equal("some/model:free", back.Endpoint(AiProvider.OpenRouter).Model);
        Assert.Equal("https://proxy.example/v1", back.Endpoint(AiProvider.OpenRouter).Url);
    }

    // ------------------------------------------------------------------ Gemini liveries

    [Theory]
    [InlineData(2048, 2048, "1:1", false)]
    [InlineData(4096, 2048, "16:9", true)]
    [InlineData(1024, 2048, "9:16", true)]
    public void Canvas_HoldsTheWholeTexture(int w, int h, string ratio, bool border)
    {
        var c = GeminiImages.CanvasFor(w, h);
        Assert.Equal((ratio, border), (c.Ratio, c.HasBorder));
        Assert.True(c.X >= 0 && c.Y >= 0 && c.X + w <= c.Width && c.Y + h <= c.Height);
        Assert.Null(GeminiImages.ShapeProblem(c, c.Width / 2, c.Height / 2));
    }

    [Fact]
    public void WrongShapeOrPreview_IsRefused()
    {
        var c = GeminiImages.CanvasFor(2048, 2048);
        Assert.NotNull(GeminiImages.ShapeProblem(c, 1600, 900));
        Assert.NotNull(GeminiImages.ShapeProblem(c, 128, 128));
    }

    [Fact]
    public void Prompt_NamesTheDriverTeamNumberAndRace()
    {
        var p = GeminiImages.Prompt(new Roster { Name = "Monaco Grand Prix", Year = 1988, Series = "Formula One" },
            new RosterEntry { Driver = "Ayrton Senna", Team = "McLaren", Car = "McLaren MP4/4", Number = "12" }, null, GeminiImages.CanvasFor(4096, 2048));
        foreach (var x in new[] { "Ayrton Senna", "McLaren MP4/4", "1988", "Monaco Grand Prix", "make it 12", "16:9", "border" }) Assert.Contains(x, p);
    }

    [Fact]
    public void Download_OnlyANewGeminiImageCounts()
    {
        using var t = new TestFolder();
        t.Write("dl/Gemini_Generated_Image_old.png");
        var dir = Path.Combine(t.Root, "dl");
        var before = GeminiImages.Snapshot(dir);
        t.Write("dl/holiday.png");
        t.Write("dl/Gemini_Generated_Image_new.png.crdownload");
        t.Write("dl/Gemini_Generated_Image_empty.png", "");
        Assert.Null(GeminiImages.FindDownload(dir, before));
        var file = t.Write("dl/Gemini_Generated_Image_new.png");
        Assert.Equal(Path.GetFullPath(file), GeminiImages.FindDownload(dir, before));
    }

    [Fact]
    public void Resize_KeepsAFlatColour_AndCutsTheBorder()
    {
        // 4 x 2, left half grey (the border), right half red, scaled up from the right half only.
        var src = new byte[4 * 2 * 4];
        for (var i = 0; i < 8; i++)
        {
            var red = i % 4 >= 2;
            src[i * 4] = (byte)(red ? 0 : 128); src[i * 4 + 1] = (byte)(red ? 0 : 128); src[i * 4 + 2] = (byte)(red ? 255 : 128); src[i * 4 + 3] = 255;
        }
        var d = PixelResize.Resize(src, 4, 2, 2, 0, 2, 2, 6, 6);
        Assert.Equal(6 * 6 * 4, d.Length);
        for (var i = 0; i < 36; i++) Assert.Equal((0, 0, 255, 255), (d[i * 4], d[i * 4 + 1], d[i * 4 + 2], d[i * 4 + 3]));
    }
}
