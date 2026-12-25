namespace HistoricRosterPlugin;

/// <summary>
/// content_catalog.json: maps real cars and circuits to Assetto Corsa folders and download pages.
/// Rules are checked top to bottom; the first match wins, so put specific rules first.
/// </summary>
public class ContentCatalog
{
    public List<CarRule> Cars { get; set; } = new();
    public List<TrackRule> Tracks { get; set; } = new();
    /// <summary>Balance of performance for multi-class grids: ballast/restrictor by class, car or AC model.</summary>
    public List<BalanceRule> Balance { get; set; } = new();

    /// <summary>The first balance rule for this entry driving <paramref name="model"/>, or null.</summary>
    public BalanceRule? BalanceFor(Roster roster, RosterEntry entry, string? model, string? cls)
        => Balance.FirstOrDefault(b => b.Matches(roster, entry, model, cls));
}

/// <summary>
/// Ballast (kg) and restrictor (%) for a class or car, e.g. { "class": "GTE", "ballast": 20, "restrictor": 5 }.
/// Applied only to entries that don't set their own ballast or restrictor. First match wins.
/// </summary>
public class BalanceRule
{
    /// <summary>Roster category (F1, LMP1, ...). Null = any.</summary>
    public string? Category { get; set; }
    /// <summary>Case-insensitive substring of the entry's class (or the stand-in class). Null = any class.</summary>
    public string? Class { get; set; }
    /// <summary>Case-insensitive substring of the real car name. Null = any car.</summary>
    public string? Car { get; set; }
    /// <summary>AC car folder, exact. Null = any model.</summary>
    public string? Model { get; set; }
    public int? YearFrom { get; set; }
    public int? YearTo { get; set; }
    public float Ballast { get; set; }
    public int Restrictor { get; set; }
    public string? Note { get; set; }

    public bool Matches(Roster roster, RosterEntry entry, string? model, string? cls)
    {
        if (Category != null && !string.Equals(Category, roster.Category, StringComparison.OrdinalIgnoreCase)) return false;
        if (YearFrom != null && (roster.Year == null || roster.Year < YearFrom)) return false;
        if (YearTo != null && (roster.Year == null || roster.Year > YearTo)) return false;
        if (Class != null && !(Has(entry.Class, Class) || Has(cls, Class))) return false;
        if (Car != null && !Has(entry.Car, Car)) return false;
        if (Model != null && !string.Equals(Model, model, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static bool Has(string? haystack, string needle)
        => haystack != null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}

public class CarRule
{
    /// <summary>F1, GT1, LMP1, GT3, NASCAR, ... Null = any category.</summary>
    public string? Category { get; set; }
    public int? YearFrom { get; set; }
    public int? YearTo { get; set; }
    /// <summary>Case-insensitive substring of the entry's Team. Null = any team.</summary>
    public string? Team { get; set; }
    /// <summary>Case-insensitive substring of the entry's Car. Null = any car.</summary>
    public string? Car { get; set; }
    /// <summary>Case-insensitive substring of the entry's Class. Null = any class.</summary>
    public string? Class { get; set; }
    /// <summary>Driver name or surname contained in the entry's Driver (accents ignored). Null = any driver.
    /// Used for per-seat rules imported from championships: this driver's exact car and livery.</summary>
    public string? Driver { get; set; }
    /// <summary>The rule doesn't apply when the entry's Car contains any of these (accents ignored), e.g. a "911 GT3 R"
    /// rule for the 2016 car with exclude ["992", "991.II"] so the later cars aren't mapped to it.</summary>
    public List<string>? Exclude { get; set; }
    /// <summary>Whole words that must ALL be in the entry's Car (or Team), ignoring case and accents, e.g. ["499p"] or
    /// ["ford", "ba"]. Used by the automatic scan: the distinctive words of the installed car's name.</summary>
    public List<string>? CarWords { get; set; }
    /// <summary>Only for races at these circuits (substrings of the real circuit name, accents ignored), e.g. the
    /// road-course version of a stock car for ["sonoma", "watkins glen"]. Null = any circuit.</summary>
    public List<string>? Tracks { get; set; }

    /// <summary>Team and Car must be the entry's whole team or car name ("Lotus 49" isn't "Lotus 49B").</summary>
    public bool Exact { get; set; }

    /// <summary>
    /// A car you picked yourself (<see cref="ContentResolver.ChoicesFileName"/>). It's for that real car in that season,
    /// whatever series the race is filed under: a "BMW M4 GT3 Evo" at Spa is the one at Daytona. A name that's only a
    /// make ("Dallara") can be different cars, so there, and for a team, the series has to be the same.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Picked { get; set; }

    /// <summary>A car's name says which car it is, not only its make: "BMW M3", not "Dallara".</summary>
    public static bool NamesOneCar(string? car) => car != null && Words(car) is { Count: >= 2 } w && w.Except(LongMakes).Any();
    private static readonly string[] LongMakes = { "aston", "martin", "alfa", "romeo", "mercedes", "amg", "benz" };

    /// <summary>AC car folder. Null = no AC car known yet (only the download search is offered).</summary>
    public string? Model { get; set; }
    public string? Skin { get; set; }
    /// <summary>Official Kunos content (base game / DLC): the link goes to Steam instead of overtake.gg.</summary>
    public bool Kunos { get; set; }
    /// <summary>Exact download page for the mod.</summary>
    public string? Url { get; set; }
    /// <summary>Search text for the download link when Url is empty. Placeholders: {year} {team} {car} {category}.</summary>
    public string? Search { get; set; }
    public string? Note { get; set; }

    /// <summary>
    /// Category matches the roster's category, or the entry's class in multi-class races
    /// (a "GT1" rule matches an "LMGT1" entry at Le Mans). Team and Car match in either direction,
    /// so "Red Bull Racing" and "Red Bull" match each other.
    /// </summary>
    public bool Matches(string? category, int? year, RosterEntry entry)
    {
        HashSet<string>? words = null;
        return Matches(category, year, entry, ref words);
    }

    /// <param name="words">The entry's words, made when a rule first needs them: pass the same variable for each rule.</param>
    public bool Matches(string? category, int? year, RosterEntry entry, ref HashSet<string>? words)
    {
        if (Picked ? !NamesOneCar(Car) && !string.Equals(Category, category, StringComparison.OrdinalIgnoreCase)
                   : Category != null && !string.Equals(Category, category, StringComparison.OrdinalIgnoreCase)
                     && !Contains(entry.Class, Category)) return false;
        if (Picked && Car == null && Team == null && Driver == null) return false; // names nothing: not for every car
        if (Picked && Car == null && !string.IsNullOrWhiteSpace(entry.Car)) return false; // picked for the team's entries without a car name
        if (!MatchesYear(year)) return false;
        if (Team != null && !(Exact ? Equal(entry.Team, Team) : EitherContains(Chassis(category, entry.Team), Team))) return false;
        if (Car != null && !(Exact ? SameCar(entry.Car, Car) : EitherContains(entry.Car, Car))) return false;
        if (Class != null && !Contains(entry.Class, Class)) return false;
        if (Driver != null && !TextFold.Contains(entry.Driver, Driver)) return false;
        if (Exclude != null && Exclude.Any(x => TextFold.Contains(entry.Car, x))) return false;
        if (CarWords is { Count: > 0 })
        {
            words ??= Words($"{entry.Car} {entry.Team}");
            foreach (var w in CarWords)
                if (!words.Contains(TextFold.Fold(w))) return false;
        }
        return true;
    }

    /// <summary>"Lotus-BRM" is a Lotus with a BRM engine: an F1 rule for BRM isn't for it.</summary>
    private string? Chassis(string? category, string? team)
        => category == "F1" && team != null && !Team!.Contains('-') && team.IndexOf('-') is > 0 and var i ? team[..i] : team;

    public bool MatchesYear(int? year)
        => Picked ? year == YearFrom // also when neither has a year: such a pick isn't for every season
           : (YearFrom == null || year >= YearFrom) && (YearTo == null || year <= YearTo);

    /// <summary>The rule's circuits include this race's circuit (always true without <see cref="Tracks"/>).</summary>
    public bool MatchesTrack(RosterTrack? track)
        => Tracks is not { Count: > 0 }
           || track != null && Tracks.Any(t => TextFold.Contains(track.Name, t) || TextFold.Contains(track.Key, t));

    /// <summary>Lower-case, accent-free words: "Ford Falcon (BA)" -> {ford, falcon, ba}.</summary>
    public static HashSet<string> Words(string? text)
    {
        var words = new HashSet<string>();
        var folded = TextFold.Fold(text);
        var start = -1;
        for (var i = 0; i <= folded.Length; i++)
        {
            var inWord = i < folded.Length && folded[i] is >= 'a' and <= 'z' or >= '0' and <= '9';
            if (inWord) { if (start < 0) start = i; }
            else if (start >= 0) { words.Add(folded[start..i]); start = -1; }
        }
        return words;
    }

    private static bool Contains(string? haystack, string needle)
        => haystack != null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    /// <summary>One car, spelled the same or with other punctuation: "Mercedes-AMG GT3" is "Mercedes AMG GT3", "Lotus 49B" isn't "Lotus 49".</summary>
    public static bool SameCar(string? a, string? b)
        => TextFold.Fold(a?.Trim()) == TextFold.Fold(b?.Trim()) || Words(a) is { Count: > 1 } w && w.SetEquals(Words(b));

    private static bool Equal(string? value, string ruleValue) => TextFold.Fold(value?.Trim()) == TextFold.Fold(ruleValue.Trim());

    /// <summary>Either string contains the other, ignoring case and accents ("Huracán" = "Huracan").</summary>
    private static bool EitherContains(string? value, string ruleValue)
        => value != null && (TextFold.Contains(value, ruleValue)
                             || (value.Trim().Length >= 3 && TextFold.Contains(ruleValue, value.Trim())));
}

/// <summary>Makes in car names, to tell that a "Reynard 02I" isn't a "Lola B02/00".</summary>
public static class CarMakes
{
    private static readonly HashSet<string> Makes = ("reynard lola dallara march panoz swift penske eagle lotus ferrari porsche audi bmw mercedes toyota honda acura ford chevrolet corvette "
        + "nissan mclaren lamborghini aston peugeot cadillac oreca ligier ginetta riley mazda dodge pontiac jaguar bentley maserati alpine renault williams brabham cooper brm matra tyrrell benetton "
        + "jordan sauber minardi arrows hyundai volkswagen subaru lexus holden volvo opel alfa").Split(' ').ToHashSet();

    /// <summary>One car under two names: the Sauber-Mercedes C9, Honda's NSX sold as an Acura, Renault's Lotus and Alpine ...</summary>
    private static readonly (string, string)[] Same = { ("sauber", "mercedes"), ("sauber", "alfa"), ("honda", "acura"), ("renault", "alpine"), ("renault", "lotus"), ("chevrolet", "corvette") };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> Known = new();

    private static HashSet<string> Of(string? car)
        => Known.GetOrAdd(car ?? "", c => TextFold.Fold(c).Split(new[] { ' ', '_', '-', '/', '(', ')', '.' }, StringSplitOptions.RemoveEmptyEntries).Select(w => Models.GetValueOrDefault(w, w)).Where(Makes.Contains).ToHashSet());

    /// <summary>Models that say the make by themselves ("AKR Supercars BA Falcon").</summary>
    private static readonly Dictionary<string, string> Models = new() { ["falcon"] = "ford", ["mustang"] = "ford", ["commodore"] = "holden", ["camaro"] = "chevrolet", ["altima"] = "nissan" };

    public static bool Share(string? a, string? b) => Of(a).Overlaps(Of(b));

    /// <summary>Both names have a make in them, and not one in common.</summary>
    public static bool Differ(string? a, string? b)
    {
        var (x, y) = (Of(a), Of(b));
        return x.Count > 0 && y.Count > 0 && !x.Overlaps(y)
               && !Same.Any(s => x.Contains(s.Item1) && y.Contains(s.Item2) || x.Contains(s.Item2) && y.Contains(s.Item1));
    }
}

public class TrackRule
{
    /// <summary>Words, or the start of them, in the roster track's Key or Name (never its town: Calder Park isn't Albert Park), e.g. ["catalunya", "barcelona"].</summary>
    public List<string> Match { get; set; } = new();
    public int? YearFrom { get; set; }
    public int? YearTo { get; set; }
    /// <summary>Only for races of this series (F1, NASCAR, ...). Null = any series. Keeps e.g. an F1 "miami"
    /// rule from matching NASCAR's Homestead-Miami Speedway.</summary>
    public string? Category { get; set; }
    /// <summary>The rule doesn't apply when the circuit's name or key contains any of these: a rule for Daytona's oval
    /// with exclude ["road course"] isn't used for the 24 Hours.</summary>
    public List<string>? Exclude { get; set; }

    /// <summary>AC track folder. Null = no AC track known yet (only the download search is offered).</summary>
    public string? Folder { get; set; }
    public string? Layout { get; set; }
    public bool Kunos { get; set; }
    public string? Url { get; set; }
    public string? Search { get; set; }
    public string? Note { get; set; }

    /// <summary>A track you picked yourself: whole words of the circuit's own name or id only, never its town.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Picked { get; set; }

    private static bool HasWords(string? text, string words)
        => System.Text.RegularExpressions.Regex.IsMatch(TextFold.Fold(text), $@"(?<![a-z0-9]){System.Text.RegularExpressions.Regex.Escape(TextFold.Fold(words))}(?![a-z0-9])");

    /// <summary>The text has these words, the last one maybe longer ("nurburg", "Nürburgring"), but not when it's short: "spa" isn't "Sparta".</summary>
    private static bool StartsWord(string? text, string words)
    {
        if (string.IsNullOrWhiteSpace(words) || !TextFold.Contains(text, words)) return false;
        var (t, w) = (TextFold.Fold(text), TextFold.Fold(words));
        static bool Letter(string s, int i) => i >= 0 && i < s.Length && s[i] is >= 'a' and <= 'z' or >= '0' and <= '9';
        for (var i = t.IndexOf(w, StringComparison.Ordinal); i >= 0; i = t.IndexOf(w, i + 1, StringComparison.Ordinal))
            if (!Letter(t, i - 1) && (w.Length > 4 || !Letter(t, i + w.Length))) return true;
        return false;
    }

    /// <summary>For a pick: words that name another place in the same town. They don't count for races with the picked circuit's own id.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string>? OtherPlaces { get; set; }

    public bool Matches(RosterTrack track, int? year, string? category = null)
    {
        if (Category != null && !string.Equals(Category, category, StringComparison.OrdinalIgnoreCase)) return false;
        if (YearFrom != null && (year == null || year < YearFrom)) return false;
        if (YearTo != null && (year == null || year > YearTo)) return false;
        if (Exclude != null && Exclude.Any(x => !(Category == "F1" && x == "road course") // Indianapolis, which championships give without it
                                            && (TextFold.Contains(track.Name, x) || TextFold.Contains(track.Key, x)))) return false;
        if (OtherPlaces != null && !Match.Any(m => TextFold.Fold(m) == TextFold.Fold(track.Key))
            && OtherPlaces.Any(x => TextFold.Contains(track.Name, x) || TextFold.Contains(track.Key, x))) return false;
        if (Picked) return Match.Any(m => HasWords(track.Key, m) || HasWords(track.Name, m));
        // Accents ignored: "nurburgring" matches "Nürburgring".
        return Match.Any(m => StartsWord(track.Key, m) || StartsWord(track.Name, m));
    }
}
