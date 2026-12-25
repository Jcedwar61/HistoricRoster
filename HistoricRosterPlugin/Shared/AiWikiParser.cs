using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HistoricRosterPlugin;

/// <summary>
/// Fallback for Wikipedia race articles whose results table the regex parser can't read: sends the article's tables
/// as text to Claude and reads back the classification. Results are checked before use; they are still worth a glance
/// against the source, so the roster's notes say they were AI-parsed.
/// </summary>
/// <summary>Asks an AI one question: the system prompt and the text. Any provider can answer (see the program's AI settings).</summary>
public delegate Task<string> AskAi(string system, string prompt, CancellationToken ct);

public static class AiWikiParser
{
    public const string NoteText = "Results parsed by AI from the Wikipedia article: check the grid and finishing order against the source.";

    private const int MaxInputChars = 30_000;

    private const string System =
        "You extract motorsport race results from text copied from a Wikipedia article. " +
        "Reply with JSON only, no prose and no code fences: an array with one element per race in the article " +
        "(usually one), where each race is an array of entry objects with the keys " +
        "position (finishing position, integer or null), grid (starting position, integer or null), " +
        "number (car number, string or null), driver (string), team (string or null), car (string or null), " +
        "class (class name in multi-class races, or null), laps (integer or null), status (e.g. \"Finished\", \"Accident\", \"+1 Lap\", or null). " +
        "Use only the race classification or results table, not qualifying, practice, or championship standings. " +
        "Use null for anything the text does not state. Never invent entries or values.";

    /// <summary>The article's race results as entry lists (one per race); empty when the AI finds none or the reply is unusable.</summary>
    public static async Task<List<List<RosterEntry>>> ParseRacesAsync(AskAi ask, string html, CancellationToken ct = default)
    {
        var text = ResultsText(html);
        if (text.Length < 50) return new();

        string reply;
        try
        {
            reply = await ask(System, text, ct);
        }
        // A failed AI call only skips this article: the rest of a build-db run goes on. Cancelling the run still stops it.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            RosterLog.Warn($"AI wiki parse skipped: {ex.Message}");
            return new();
        }

        return Parse(reply);
    }

    /// <summary>Reads the JSON reply. Keeps only races with at least three classified entries and a driver on each row.</summary>
    public static List<List<RosterEntry>> Parse(string reply)
    {
        var races = new List<List<RosterEntry>>();
        var start = reply.IndexOf('[');
        var end = reply.LastIndexOf(']');
        if (start < 0 || end <= start) return races;

        try
        {
            using var doc = JsonDocument.Parse(reply.Substring(start, end - start + 1));
            foreach (var race in doc.RootElement.EnumerateArray())
            {
                if (race.ValueKind != JsonValueKind.Array) continue;
                var entries = new List<RosterEntry>();
                foreach (var row in race.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object) continue;
                    var driver = Str(row, "driver");
                    if (string.IsNullOrWhiteSpace(driver)) continue;
                    entries.Add(new RosterEntry
                    {
                        Driver = driver.Trim(),
                        Team = Str(row, "team"),
                        Number = Str(row, "number"),
                        Car = Str(row, "car"),
                        Class = Str(row, "class"),
                        Status = Str(row, "status"),
                        Position = Int(row, "position"),
                        GridPosition = Int(row, "grid"),
                        Laps = Int(row, "laps"),
                    });
                }
                // Positions must be unique, or the table was misread.
                var positions = entries.Where(e => e.Position != null).Select(e => e.Position).ToList();
                if (entries.Count >= 3 && positions.Count >= 3 && positions.Distinct().Count() == positions.Count)
                    races.Add(entries);
            }
        }
        catch (JsonException)
        {
            RosterLog.Warn("AI wiki parse: reply was not valid JSON");
        }
        return races;
    }

    /// <summary>The article's wikitables as plain text, one row per line, cells separated by " | ".</summary>
    public static string ResultsText(string html)
    {
        html = Regex.Replace(html, "<(style|script)[^>]*>.*?</\\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var tables = string.Concat(Regex.Matches(html, "<table[^>]*class=\"[^\"]*wikitable[^\"]*\"[^>]*>.*?</table>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Select(m => m.Value));
        if (tables.Length == 0) tables = html;

        var s = Regex.Replace(tables, "</t[dh]>", " | ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        s = Regex.Replace(s, "</tr>|<br\\s*/?>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        s = Regex.Replace(s, "<[^>]+>", "");
        s = WebUtility.HtmlDecode(s);
        var lines = s.Split('\n')
            .Select(l => Regex.Replace(l, "[ \\t\\u00A0]+", " ").Trim(' ', '|', '\t'))
            .Where(l => l.Length > 0);
        var text = string.Join("\n", lines);
        return text.Length > MaxInputChars ? text[..MaxInputChars] : text;
    }

    private static string? Str(JsonElement row, string key)
    {
        if (!row.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String && v.ValueKind != JsonValueKind.Number) return null;
        var s = v.ToString().Trim();
        return s.Length == 0 || s.Equals("null", StringComparison.OrdinalIgnoreCase) ? null : s;
    }

    private static int? Int(JsonElement row, string key)
    {
        if (!row.TryGetProperty(key, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        return v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var parsed) ? parsed : null;
    }
}
