using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HistoricRosterPlugin;

// Code in Shared/ is compiled into both the server plugin and the standalone RosterTool,
// so it must not depend on AssettoServer or Serilog.

internal static class Startup
{
    /// <summary>Classifying cars takes about 150 patterns; .NET keeps only 15 and would build them again for every car.</summary>
#pragma warning disable CA2255 // meant for programs, but every program that uses this code needs it
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void KeepPatterns() => Regex.CacheSize = Math.Max(Regex.CacheSize, 512);
#pragma warning restore CA2255
}

public static class RosterJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Lenient options for AC's own ui_*.json files, which are often slightly invalid.</summary>
    public static readonly JsonDocumentOptions Lenient = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };
}

public static class RosterIds
{
    private static readonly Regex ValidId = new("^[a-z0-9_-]{1,96}$", RegexOptions.Compiled);

    public static bool IsValid(string id) => ValidId.IsMatch(id);

    /// <summary>Turns free text like "1976 Japanese GP @ Fuji" into "1976-japanese-gp-fuji".</summary>
    public static string Slugify(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in TextFold.Decompose(text).ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 80) slug = slug[..80].Trim('-');
        return slug.Length == 0 ? "roster" : slug;
    }
}

public static class TextFold
{
    // AssettoServer runs with InvariantGlobalization, where string.Normalize leaves accents alone: a table works everywhere.
    private const string Accented = "ÀÁÂÃÄÅÇÈÉÊËÌÍÎÏÑÒÓÔÕÖÙÚÛÜÝàáâãäåçèéêëìíîïñòóôõöùúûüýÿĀāĂăĄąĆćĈĉĊċČčĎďĒēĔĕĖėĘęĚěĜĝĞğĠġĢģĤĥĨĩĪīĬĭĮįİĴĵĶķĹĺĻļĽľŃńŅņŇňŌōŎŏŐőŔŕŖŗŘřŚśŜŝŞşŠšŢţŤťŨũŪūŬŭŮůŰűŲųŴŵŶŷŸŹźŻżŽžǍǎǏǐǑǒǓǔǕǖǗǘǙǚǛǜȀȁȂȃȄȅȆȇȈȉȊȋȌȍȎȏȐȑȒȓȔȕȖȗȘșȚțȞȟȦȧȨȩȪȫȬȭȮȯȰȱȲȳ";
    private const string Plain = "AAAAAACEEEEIIIINOOOOOUUUUYaaaaaaceeeeiiiinooooouuuuyyAaAaAaCcCcCcCcDdEeEeEeEeEeGgGgGgGgHhIiIiIiIiIJjKkLlLlLlNnNnNnOoOoOoRrRrRrSsSsSsSsTtTtUuUuUuUuUuUuWwYyYZzZzZzAaIiOoUuUuUuUuUuAaAaEeEeIiIiOoOoRrRrUuUuSsTtHhAaEeOoOoOoOoYy";

    /// <summary>The text with accented Latin letters as plain ones, decomposed further where the runtime can.</summary>
    public static string Decompose(string text)
        => string.Create(text.Length, text, static (span, t) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = t[i] < 128 || Accented.IndexOf(t[i]) is not (>= 0 and var at) ? t[i] : Plain[at];
        }).Normalize(NormalizationForm.FormD);

    /// <summary>Lowercase without accents, so "Räikkönen" and "Raikkonen" compare equal.</summary>
    public static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // Most names are plain ASCII, and this runs for every catalog rule of every entry: no normalizing needed there.
        if (System.Text.Ascii.IsValid(text)) return text.ToLowerInvariant();
        var sb = new StringBuilder(text.Length);
        foreach (var c in Decompose(text))
            if (char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    public static bool Contains(string? haystack, string? needle)
    {
        if (string.IsNullOrEmpty(needle) || string.IsNullOrEmpty(haystack)) return false;
        if (System.Text.Ascii.IsValid(haystack) && System.Text.Ascii.IsValid(needle))
            return haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
        return Fold(haystack).Contains(Fold(needle), StringComparison.Ordinal);
    }
}

/// <summary>Driver names and race numbers as the sources write them.</summary>
public static class DriverNames
{
    private static readonly HashSet<string> Suffixes = new(StringComparer.OrdinalIgnoreCase) { "jr", "sr", "ii", "iii", "iv" };

    /// <summary>
    /// The surname of the (first) driver: "Dale Earnhardt Jr." is Earnhardt, "Ty Gibbs (R)" is Gibbs. Generation
    /// suffixes and the feeds' marks ("(i)", "#", "*") are not names. Empty when there is none.
    /// </summary>
    public static string Surname(string? driver)
    {
        var words = (driver ?? "").Split('/')[0].Split(new[] { ' ', '\t', '\u00A0' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = words.Length - 1; i >= 0; i--)
        {
            if (words[i].StartsWith('(')) continue;
            var word = words[i].Trim('*', '#', ',', '.', ';');
            if (word.Length == 0 || (i > 0 && Suffixes.Contains(word))) continue;
            return word;
        }
        return "";
    }

    /// <summary>A race number without spaces and "#": "#07 " is "07". Null when empty.</summary>
    public static string? Number(string? number)
        => number?.Trim().TrimStart('#').Trim() is { Length: > 0 } n ? n : null;

    public static bool SameNumber(string? a, string? b)
        => Number(a) is { } x && string.Equals(x, Number(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Assetto Corsa's ui_*.json files: written by hand, in any encoding, with raw line breaks inside strings.</summary>
public static class AcUiFile
{
    /// <summary>The file's text. UTF-8, else Latin-1 (many mods are saved in the Windows code page).</summary>
    public static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return (bytes[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(bytes).TrimStart('\uFEFF');
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Contains('\uFFFD')) text = Encoding.Latin1.GetString(bytes);
        return text.TrimStart('\uFEFF');
    }

    /// <summary>The parsed file, read leniently (strict JSON rejects raw tabs and line breaks in strings).</summary>
    public static JsonElement Read(string path)
    {
        var text = ReadText(path).Replace('\t', ' ').Replace("\r", " ").Replace("\n", " ");
        using var doc = JsonDocument.Parse(text, RosterJson.Lenient);
        return doc.RootElement.Clone();
    }
}

/// <summary>The real race distance, used for the offline race.ini and the server's [RACE] session.</summary>
public static class RaceDistance
{
    /// <summary>The winner's laps (else the most laps anyone did; 10 when the roster has no lap counts).</summary>
    public static int RealLaps(Roster r)
        => Math.Max(1, r.Entries.Where(e => e.Position == 1).Select(e => e.Laps).FirstOrDefault()
                       ?? r.Entries.Max(e => e.Laps) ?? 10);

    /// <summary>True when the roster has lap counts at all.</summary>
    public static bool Known(Roster r) => r.Entries.Any(e => e.Laps is > 0);

    /// <summary>Laps for a share of the real distance (25, 50, 100 %), at least 1.</summary>
    public static int LapsFor(Roster r, int percent) => Math.Max(1, (int)Math.Ceiling(RealLaps(r) * percent / 100.0));
}

/// <summary>Logging hooks: the plugin points these at Serilog, the tool at the console.</summary>
public static class RosterLog
{
    public static Action<string> Info { get; set; } = Console.WriteLine;
    public static Action<string> Warn { get; set; } = m => Console.WriteLine("WARNING: " + m);
}
