using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace HistoricRosterPlugin.Ai;

/// <summary>
/// Painting a car's texture with Gemini. The free way is Google's own Gemini app: <see cref="Prompt"/> is what to paste
/// there and <see cref="FindDownload"/> picks up the result. <see cref="PaintAsync"/> does the same through Google's paid
/// image API (image models have no free API tier).
/// </summary>
public static class GeminiImages
{
    public const string AppUrl = "https://gemini.google.com/app";
    public const string DefaultModel = "gemini-nano-banana-2.1";
    private const string ApiUrl = "https://generativelanguage.googleapis.com/v1beta";

    /// <summary>
    /// What is sent instead of the bare texture. Gemini only makes images in certain shapes, so a texture of another
    /// shape (2:1) gets a plain border to the nearest one, which is cut off the result again.
    /// </summary>
    /// <param name="X">The texture's left edge on the canvas.</param>
    public record Canvas(int Width, int Height, int X, int Y, int TextureWidth, int TextureHeight, string Ratio)
    {
        public bool HasBorder => Width != TextureWidth || Height != TextureHeight;
    }

    public static Canvas CanvasFor(int width, int height)
    {
        var own = (double)width / height;
        return Ratios.Select(r =>
        {
            var w = r.Value > own * 1.01 ? (int)Math.Round(height * r.Value) : width;
            var h = r.Value < own / 1.01 ? (int)Math.Round(width / r.Value) : height;
            return new Canvas(w, h, (w - width) / 2, (h - height) / 2, width, height, r.Name);
        }).MinBy(c => (long)c.Width * c.Height)!;
    }

    /// <summary>The instruction that goes with the texture.</summary>
    public static string Prompt(Roster roster, RosterEntry entry, string? carName, Canvas canvas)
    {
        var s = new StringBuilder();
        var car = entry.Car ?? carName ?? "race car";
        var team = string.IsNullOrWhiteSpace(entry.Team) ? "" : $" of {entry.Team}";
        s.Append("The attached image is the flat UV paint texture of a racing car in a computer game: every shape in it is wrapped onto the 3D car. ");
        s.Append($"Create a repainted version of this image in the real livery of the {car}{team}");
        s.Append($" driven by {entry.Driver} in the {roster.Name}{(roster.Year != null && !roster.Name.Contains(roster.Year.Value.ToString(CultureInfo.InvariantCulture)) ? $" ({roster.Year})" : "")}");
        s.AppendLine(roster.Series is { Length: > 0 } series && !roster.Name.Contains(series, StringComparison.OrdinalIgnoreCase) ? $", {series}." : ".");
        s.AppendLine();
        s.AppendLine("Rules:");
        s.AppendLine("- Keep every panel exactly where it is: same position, size, rotation, outline and gaps. Only the paint changes.");
        s.AppendLine($"- Keep the framing and the shape of the whole image: aspect ratio {canvas.Ratio}. No cropping, zooming or shifting.");
        if (canvas.HasBorder) s.AppendLine("- Leave the plain grey border as it is.");
        s.AppendLine("- Keep the parts that aren't painted bodywork (carbon, mechanical parts, interior, shading, empty background) as they are.");
        s.AppendLine($"- Use the team's real colours and stripes of {(roster.Year?.ToString(CultureInfo.InvariantCulture) ?? "that season")}, laid out over the panels as on the real car.");
        if (!string.IsNullOrWhiteSpace(entry.Number))
            s.AppendLine($"- Where the texture shows a race number, make it {entry.Number.Trim().TrimStart('#')}, in the same place, size and orientation.");
        s.AppendLine("- Flat even lighting. Do not draw a car, a scene, labels or a caption: the result is the texture only.");
        return s.ToString().TrimEnd();
    }

    private static readonly (string Name, double Value)[] Ratios =
    {
        ("1:1", 1), ("1:4", .25), ("4:1", 4), ("1:8", .125), ("8:1", 8), ("2:3", 2 / 3d), ("3:2", 1.5), ("3:4", .75), ("4:3", 4 / 3d),
        ("4:5", .8), ("5:4", 1.25), ("9:16", 9 / 16d), ("16:9", 16 / 9d), ("21:9", 21 / 9d),
    };


    /// <summary>
    /// The texture is stretched over the car's panels, so an image of another shape would put the paint in the wrong
    /// places. Null when it fits, else what's wrong.
    /// </summary>
    public static string? ShapeProblem(Canvas canvas, int width, int height)
    {
        if (width < 256 || height < 256) return $"The image is only {width} x {height} pixels: that is a preview, not the full download.";
        var off = Math.Abs(((double)width / height) / ((double)canvas.Width / canvas.Height) - 1);
        return off <= 0.06 ? null
            : $"The image is {width} x {height}, not {canvas.Ratio} like the one you gave Gemini, so the paint would land in the wrong places. " +
              $"Ask Gemini for the same image in aspect ratio {canvas.Ratio}.";
    }

    // ------------------------------------------------------------------ the free way: picking up the download

    /// <summary>The names in a folder now: what comes later is new.</summary>
    public static HashSet<string> Snapshot(string folder)
        => Directory.Exists(folder) ? Images(folder).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<FileInfo> Images(string folder)
        => new DirectoryInfo(folder).EnumerateFiles().Where(f => f.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".jfif");

    /// <summary>
    /// The newest image that arrived in the folder since the snapshot and is complete, or null. The Gemini app names its
    /// downloads "Gemini_Generated_Image_...", so another picture you save meanwhile isn't taken.
    /// </summary>
    public static string? FindDownload(string folder, IReadOnlySet<string> before)
    {
        if (!Directory.Exists(folder)) return null;
        foreach (var f in Images(folder).Where(f => !before.Contains(f.Name) && f.Name.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (f.Length == 0) continue;
            // Still being written: the browser holds it open.
            try { using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read); return f.FullName; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    // ------------------------------------------------------------------ the paid way: Google's image API

    /// <summary>Has the API repaint the texture (PNG). Costs money per image: the key's Google project needs billing.</summary>
    public static async Task<byte[]> PaintAsync(string apiKey, string model, string prompt, byte[] png, Canvas canvas, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(
                    new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(png) } },
                    new JsonObject { ["text"] = prompt }),
            }),
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = new JsonArray("TEXT", "IMAGE"),
                ["imageConfig"] = new JsonObject { ["aspectRatio"] = canvas.Ratio, ["imageSize"] = Math.Max(canvas.Width, canvas.Height) > 1024 ? "2K" : "1K" },
            },
        };
        var root = await AiClient.PostGoogleAsync($"{ApiUrl}/models/{Uri.EscapeDataString(model.Trim())}:generateContent", apiKey, body, ct);
        var candidate = (root?["candidates"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var parts = ((candidate?["content"] as JsonObject)?["parts"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        // "thought" parts can hold drafts; the last image is the answer.
        var image = parts.Where(p => p["thought"]?.ToString() != "true").Select(p => (p["inlineData"] as JsonObject)?["data"]?.ToString()).LastOrDefault(d => !string.IsNullOrEmpty(d));
        if (image != null) return Convert.FromBase64String(image);
        var why = string.Join(" ", parts.Select(p => p["text"]?.ToString()).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (why.Length == 0) why = candidate?["finishMessage"]?.ToString() ?? candidate?["finishReason"]?.ToString()
            ?? (root?["promptFeedback"] as JsonObject)?["blockReason"]?.ToString() ?? "no reason given";
        throw new AiException($"Gemini returned no image: {(why.Length > 300 ? why[..300] + "…" : why)}");
    }
}
