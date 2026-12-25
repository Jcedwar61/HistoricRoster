using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HistoricRosterPlugin;

/// <summary>
/// historic_rosters_db.json: many rosters in one file, built by "RosterTool build-db".
/// The plugin reads it next to the single-roster files; a roster file with the same id wins.
/// </summary>
public class RosterDatabase
{
    public const string DefaultFileName = "historic_rosters_db.json";

    public DateTime? GeneratedUtc { get; set; }
    public string? Notes { get; set; }
    public List<Roster> Rosters { get; set; } = new();

    public static RosterDatabase Load(string path)
    {
        if (!File.Exists(path)) return new RosterDatabase();
        using var stream = File.OpenRead(path);
        var db = JsonSerializer.Deserialize<RosterDatabase>(stream, RosterJson.Options) ?? new RosterDatabase();
        db.Repair();
        return db;
    }

    /// <summary>
    /// Puts right what earlier importers got wrong, so databases built by them needn't be built again: nameless and
    /// doubled drivers, qualifying races stored as part of the race, and races stored twice.
    /// </summary>
    public void Repair()
    {
        Rosters.RemoveAll(r => r is null || r.Entries is null);
        foreach (var r in Rosters)
        {
            r.Entries.RemoveAll(e => string.IsNullOrWhiteSpace(e.Driver));
            foreach (var e in r.Entries) e.Driver = WithoutMarks(e.Driver);
            // F1 drove Indianapolis' road course from 2000 on, not the oval of the 500.
            if (r.Category == "F1" && r.Year >= 2000 && r.Track is { Key: "indianapolis" } indy && !TextFold.Contains(indy.Name, "road course")) indy.Name += " road course";
            // This article's table has the headings of its Driver and Team columns the wrong way round.
            if (r.Id == "supercars-2002-adelaide-500-race-1" && r.Entries.Any(e => e.Driver == "Holden Racing Team"))
                foreach (var e in r.Entries) (e.Driver, e.Team) = (e.Team ?? e.Driver, e.Driver);
            if (RaceDays.TryGetValue(r.Id, out var day)) r.Date = day;
            // Tables whose "Car" column is the start number.
            if (r.Category == "IndyCar" && r.Entries.Any(e => e.Car != null) && r.Entries.All(e => e.Car == null || Regex.IsMatch(e.Car, @"^#?\d{1,3}$")))
            {
                var series = WikiSeasonImporter.Series.First(s => s.Key == (r.Id.StartsWith("cart-", StringComparison.Ordinal) ? "cart" : "indycar"));
                foreach (var e in r.Entries) (e.Number, e.Car) = (e.Number ?? e.Car?.TrimStart('#'), series.DefaultCar?.Invoke(r.Year ?? 0));
            }
            if (r.Category == "NASCAR")
                foreach (var e in r.Entries) // "1996 88"
                    if (e.Car != null && Regex.Match(e.Car, @"^(?:19|20)\d\d #?(\d{1,3})$") is { Success: true } start) (e.Number, e.Car) = (e.Number ?? start.Groups[1].Value, null);
            if (r.Category is not ("NASCAR" or "IndyCar")) continue;

            // Tables of qualifying races come one after the other, each from its own winner on.
            if (r.Entries.Count(e => e.Position == 1) > 1)
            {
                var tables = new List<List<RosterEntry>>();
                foreach (var e in r.Entries)
                {
                    if (e.Position == 1 || tables.Count == 0) tables.Add(new());
                    tables[^1].Add(e);
                }
                r.Entries = WikipediaImporter.WithoutQualifying(tables, 0.5).SelectMany(t => t).ToList();
            }
            // One driver twice in one car: the row with the most laps is the race.
            var twice = r.Entries.GroupBy(e => (e.Driver, e.Number)).Where(g => g.Count() > 1)
                .SelectMany(g => g.OrderByDescending(e => e.Laps ?? 0).Skip(1)).ToHashSet();
            if (twice.Count > 0) r.Entries.RemoveAll(twice.Contains);
            // Failed to qualify in one car, then raced another: only the one raced.
            var raced = r.Entries.Where(e => e.Position != null).Select(e => e.Driver).ToHashSet();
            r.Entries.RemoveAll(e => e.Position == null && e.GridPosition == null && e.Laps is null or 0 && raced.Contains(e.Driver));
        }

        var drop = new HashSet<Roster>();
        foreach (var same in Rosters.Where(r => r.Source != null).GroupBy(r => r.Source).Where(g => g.Count() > 1))
        {
            // The same race under an old and a new id ("s-o-paulo", "sao-paulo"): the id made from the name as it is now stays.
            foreach (var copies in same.GroupBy(r => (r.Date, r.Name, r.Entries.Count, r.Entries.FirstOrDefault()?.Driver)).Where(g => g.Count() > 1))
                drop.UnionWith(copies.OrderByDescending(r => r.Id.EndsWith(RosterIds.Slugify(NameWithoutYear(r)), StringComparison.Ordinal)).Skip(1));

            // Indianapolis 500 qualifying (4 laps) stored as "Race 1".
            var races = same.Where(r => r.Category == "IndyCar" && !drop.Contains(r)).ToList();
            static int Laps(Roster r) => r.Entries.Max(e => e.Laps) ?? 0;
            var qualifying = races.Where(r => Laps(r) < races.Max(Laps) * 0.1).ToList();
            if (qualifying.Count == 0) continue;
            drop.UnionWith(qualifying);
            if (races.Except(qualifying).ToList() is { Count: 1 } one) one[0].Name = Regex.Replace(one[0].Name, @" \(Race \d+\)$", "");
        }
        if (drop.Count > 0) Rosters.RemoveAll(drop.Contains);
    }

    /// <summary>Race days that aren't where the importer reads them, and the Sundays of Detroit's double-headers.</summary>
    private static readonly Dictionary<string, string> RaceDays = new(StringComparer.OrdinalIgnoreCase)
    {
        ["indycar-2015-abc-supply-500"] = "2015-08-23",
        ["indycar-2015-abc-supply-wisconsin-250"] = "2015-07-12",
        ["indycar-2015-chevrolet-detroit-belle-isle-grand-prix-race-1"] = "2015-05-30",
        ["indycar-2016-chevrolet-detroit-belle-isle-grand-prix-race-1"] = "2016-06-04",
        ["indycar-2016-grand-prix-of-indianapolis"] = "2016-05-14",
        ["indycar-2016-honda-indy-grand-prix-of-alabama"] = "2016-04-24",
        ["indycar-2016-iowa-corn-300"] = "2016-07-10",
        ["indycar-2016-kohler-grand-prix"] = "2016-06-26",
        ["indycar-2017-chevrolet-detroit-grand-prix-race-1"] = "2017-06-03",
        ["indycar-2017-indycar-grand-prix"] = "2017-05-13",
        ["indycar-2017-kohler-grand-prix"] = "2017-06-25",
        ["indycar-2017-rainguard-water-sealers-600"] = "2017-06-10",
        ["indycar-2018-chevrolet-detroit-grand-prix-race-1"] = "2018-06-02",
        ["indycar-2018-dxc-technology-600"] = "2018-06-09",
        ["indycar-2019-bommarito-automotive-group-500"] = "2019-08-24",
        ["indycar-2019-dxc-technology-600"] = "2019-06-08",
        ["indycar-2019-honda-indy-200"] = "2019-07-28",
        ["indycar-2019-indycar-grand-prix"] = "2019-05-11",
        ["indycar-2019-iowa-300"] = "2019-07-20",
        ["indycar-2019-rev-group-grand-prix-at-road-america"] = "2019-06-23",
        ["indycar-2021-honda-indy-200"] = "2021-07-04",
        ["indycar-2018-iowa-corn-300"] = "2018-07-08", ["indycar-2018-bommarito-automotive-group-500"] = "2018-08-25",
        ["le-mans-1976"] = "1976-06-12", ["spa-24-2001"] = "2001-08-04", ["spa-24-2012"] = "2012-07-28", ["wec-2019-6-hours-of-fuji"] = "2019-10-06",
        ["indycar-2018-indycar-grand-prix"] = "2018-05-12", ["indycar-2018-kohler-grand-prix"] = "2018-06-24", ["indycar-2019-chevrolet-detroit-grand-prix-race-1"] = "2019-06-01",
        ["indycar-2014-chevrolet-detroit-belle-isle-grand-prix-race-2"] = "2014-06-01",
        ["indycar-2015-chevrolet-detroit-belle-isle-grand-prix-race-2"] = "2015-05-31",
        ["indycar-2016-chevrolet-detroit-belle-isle-grand-prix-race-2"] = "2016-06-05",
        ["indycar-2017-chevrolet-detroit-grand-prix-race-2"] = "2017-06-04",
        ["indycar-2018-chevrolet-detroit-grand-prix-race-2"] = "2018-06-03",
        ["indycar-2019-chevrolet-detroit-grand-prix-race-2"] = "2019-06-02",
    };

    /// <summary>
    /// Driver names without what result tables put after them: rookie and past-winner marks ("Dale Jarrett (W)"),
    /// countries ("Paul Tracy (CAN)") and footnote signs. Real names behind an alias ("John Winter" (Louis Krages)) stay.
    /// </summary>
    public static string WithoutMarks(string drivers)
        => Regex.Replace(drivers, @"(\s*\((i|[A-Z]{1,3}|Brazil|Canada|Italy|Japan|Mexico)\)\d?|\s*[*†‡#^]|\s+W\s?\d?(?!\p{L})|(?<=\p{L}{3})\d{1,2})+(?=\s*(/|$))", "", RegexOptions.CultureInvariant).Trim();

    /// <summary>The id versions up to 1.14 gave this race when its name has an accent ("s-o-paulo"), else its id.</summary>
    public static string OldId(Roster r)
    {
        var name = NameWithoutYear(r);
        var now = RosterIds.Slugify(name);
        return now.Length > 0 && r.Id.EndsWith(now, StringComparison.Ordinal)
            ? r.Id[..^now.Length] + Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-", RegexOptions.CultureInvariant).Trim('-') : r.Id;
    }

    private static string NameWithoutYear(Roster r) => Regex.Replace(r.Name, @"^\d{4}\s+", "");

    public void Save(string path)
    {
        GeneratedUtc = DateTime.UtcNow;
        Rosters = Rosters
            .OrderBy(r => r.Category ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Date ?? "", StringComparer.Ordinal)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, RosterJson.Options), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Adds or replaces a roster by id.</summary>
    public void Upsert(Roster roster)
    {
        var i = Rosters.FindIndex(r => r.Id == roster.Id);
        if (i >= 0) Rosters[i] = roster;
        else Rosters.Add(roster);
    }

    public bool Contains(string id) => Rosters.Any(r => r.Id == id);
}
