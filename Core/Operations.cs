using System.Globalization;
using System.Text;
using System.Text.Json;
using HistoricRosterPlugin.Ai;

namespace HistoricRosterPlugin;

public record DbBuildOptions
{
    /// <summary>F1 goes back to 1950; the other series start where their sources do (NASCAR feed 2017, Wikipedia events per event).</summary>
    public int From { get; init; } = 1950;
    public int To { get; init; } = DateTime.UtcNow.Year;
    /// <summary>f1, nascar, endurance, nascar-classic, imsa (IMSA timing archive), and the championships read from
    /// Wikipedia season articles: wec, imsa-classic, indycar, cart, dtm, supercars.</summary>
    public string[] Series { get; init; } = AllSeries;
    public static readonly string[] AllSeries =
        { "f1", "nascar", "endurance", "nascar-classic", "imsa", "wec", "imsa-classic", "indycar", "cart", "dtm", "supercars" };
    /// <summary>1 = Cup, 2 = Xfinity, 3 = Truck.</summary>
    public int[] NascarSeries { get; init; } = { 1 };
    public bool Refresh { get; init; }
    /// <summary>The AI parses the Wikipedia race articles whose results table the regex can't read. Null = off.</summary>
    public AskAi? WikiAi { get; init; }
    /// <summary>The AI services fill in what the sources lack (real F1 chassis names). Null = no AI.</summary>
    public AiSettings? Ai { get; init; }
}

/// <summary>Downloads real race results into historic_rosters_db.json (F1 API, NASCAR feed, IMSA timing archive, Wikipedia).</summary>
public static class DatabaseBuilder
{
    public static async Task<RosterDatabase> BuildAsync(string dbPath, DbBuildOptions o, IProgress<string> log, CancellationToken ct = default)
    {
        var db = RosterDatabase.Load(dbPath);
        // Wikipedia event-years that had no usable results: not asked again (each request counts towards
        // Wikipedia's rate limit, which otherwise makes every update wait minutes). --refresh asks again.
        // Also the seasons already read completely.
        var skipPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath))!, "_wiki_no_results.json");
        var skip = o.Refresh ? new HashSet<string>() : AppData.Load<HashSet<string>>(skipPath) ?? new HashSet<string>();
        try { return await BuildAsync(db, dbPath, skip, skipPath, o, log, ct); }
        catch
        {
            // Stopped (or failed) halfway: what was downloaded so far is kept.
            db.Save(dbPath);
            try { AppData.Save(skipPath, skip); } catch { /* only saves time next run */ }
            throw;
        }
    }

    /// <summary>The database copy of a race takes over what later steps filled in and the source doesn't have (the AI's
    /// chassis names and start times), so downloading it again doesn't lose that.</summary>
    internal static void KeepFilledIn(Roster old, Roster fresh)
    {
        fresh.Time ??= old.Time;
        fresh.UsualLocalTime ??= old.UsualLocalTime;
        if (fresh.Category != "F1") return;
        foreach (var e in fresh.Entries.Where(e => e.Car == $"{e.Team} {fresh.Year}"))
            if (old.Entries.FirstOrDefault(x => x.Driver == e.Driver && x.Team == e.Team && x.Number == e.Number)?.Car is { Length: > 0 } car) e.Car = car;
    }

    private static async Task<RosterDatabase> BuildAsync(RosterDatabase db, string dbPath, HashSet<string> skip, string skipPath,
        DbBuildOptions o, IProgress<string> log, CancellationToken ct)
    {
        var to = Math.Min(o.To, DateTime.UtcNow.Year);
        var before = db.Rosters.Count;
        var added = 0;
        var failures = 0;
        log.Report($"Database: {dbPath} ({before} races). Seasons {o.From}-{to}.");

        void Add(Roster r)
        {
            if (db.Rosters.Find(x => x.Id == r.Id) is { } old) KeepFilledIn(old, r);
            db.Upsert(r);
            if (++added % 25 == 0) db.Save(dbPath); // checkpoint
        }

        if (o.Series.Contains("f1"))
        {
            var f1 = new F1Importer();
            for (var y = o.From; y <= to; y++)
            {
                ct.ThrowIfCancellationRequested();
                // A past season that is complete isn't downloaded again. Seasons had from 6 races (1950) to 24.
                var past = y < DateTime.UtcNow.Year;
                if (!o.Refresh && past && skip.Contains($"f1-season:{y}")) continue;
                string Round(int round) => $"f1-{y}-{round:00}-";
                try
                {
                    if (!o.Refresh && past && db.Rosters.Any(r => r.Id.StartsWith($"f1-{y}-")))
                    {
                        var rounds = await f1.ListSeasonAsync(y, ct);
                        await Task.Delay(400, ct);
                        if (rounds.Count > 0 && rounds.All(e => int.TryParse(e.Key, out var n) && db.Rosters.Any(r => r.Id.StartsWith(Round(n)))))
                        {
                            skip.Add($"f1-season:{y}");
                            continue;
                        }
                    }
                    var season = await f1.ImportSeasonAsync(y, TimeSpan.FromMilliseconds(400), ct);
                    foreach (var r in season)
                    {
                        // The round under an earlier name of the race is the same race.
                        var round = r.Id[..Math.Min(r.Id.Length, Round(1).Length)];
                        if (db.Rosters.Find(x => x.Id != r.Id && x.Id.StartsWith(round)) is { } renamed)
                        {
                            KeepFilledIn(renamed, r);
                            db.Rosters.Remove(renamed);
                        }
                        Add(r);
                    }
                    if (past && season.Count > 0) skip.Add($"f1-season:{y}");
                    log.Report($"F1 {y}: {season.Count} races");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { failures++; log.Report($"F1 {y}: failed ({ex.Message})"); }
                await Task.Delay(400, ct);
            }
        }

        if (o.Series.Contains("nascar"))
        {
            var nascar = new NascarImporter();
            // The list's race name can differ from the result's, so known races go by the feed's race id.
            static string? FeedId(Roster r) => System.Text.RegularExpressions.Regex.Match(r.Source ?? "", @"cacher/(\d{4}/\d+/\d+)/weekend-feed") is { Success: true } m ? m.Groups[1].Value : null;
            var knownFeed = db.Rosters.Select(FeedId).OfType<string>().ToHashSet();
            foreach (var s in o.NascarSeries)
                for (var y = Math.Max(o.From, NascarImporter.FirstYear); y <= to; y++)
                {
                    ct.ThrowIfCancellationRequested();
                    IReadOnlyList<EventSummary> races;
                    try { races = await nascar.ListSeasonAsync(y, s, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { failures++; log.Report($"NASCAR {y} series {s}: list failed ({ex.Message})"); continue; }

                    var got = 0;
                    foreach (var race in races.Where(r => DateTime.TryParse(r.Date, CultureInfo.InvariantCulture, out var d) && d < DateTime.UtcNow.Date))
                    {
                        var feedId = $"{y}/{s}/{race.Key}";
                        if (!o.Refresh && (knownFeed.Contains(feedId) || skip.Contains("nascar:" + feedId))) continue;
                        try
                        {
                            var imported = await nascar.ImportAsync(y, s, int.Parse(race.Key, CultureInfo.InvariantCulture), ct);
                            // Two races of a season with the same name (both Duels, a double-header) are two races.
                            if (db.Rosters.Find(x => x.Id == imported.Id) is { } same && FeedId(same) is { } other && other != feedId)
                                imported.Id = RosterIds.Slugify($"{imported.Id}-{race.Key}");
                            if (!db.Contains(imported.Id)) got++;
                            Add(imported);
                            knownFeed.Add(feedId);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (NoResultsException)
                        {
                            // Still none after two weeks: it was cancelled, and isn't asked for again.
                            if (DateTime.Parse(race.Date!, CultureInfo.InvariantCulture) < DateTime.UtcNow.AddDays(-14)) skip.Add("nascar:" + feedId);
                        }
                        catch (Exception ex) { failures++; log.Report($"  {race.Name}: {ex.Message}"); }
                        await Task.Delay(250, ct);
                    }
                    log.Report(got > 0 ? $"{NascarImporter.SeriesName(s)} {y}: {got} new races" : $"{NascarImporter.SeriesName(s)} {y}: up to date");
                }
        }


        // IMSA (WeatherTech and Michelin Pilot Challenge) from IMSA's timing archive: every round from 2016 on. These
        // official results replace the Wikipedia copies of Daytona, Sebring and Petit Le Mans (same ids).
        static bool FromImsa(Roster r) => r.Source?.StartsWith(ImsaImporter.BaseUrl, StringComparison.OrdinalIgnoreCase) == true;
        if (o.Series.Contains("imsa"))
        {
            var imsa = new ImsaImporter();
            var known = db.Rosters.Where(FromImsa).Select(r => r.Source!).ToHashSet();
            foreach (var series in ImsaImporter.AllSeries)
                for (var y = Math.Max(o.From, ImsaImporter.FirstYear); y <= to; y++)
                {
                    ct.ThrowIfCancellationRequested();
                    // A past season already read completely isn't listed again (each listing is ~50 requests).
                    if (!o.Refresh && y < DateTime.Now.Year && skip.Contains($"imsa-season:{series.Key}-{y}")) continue;
                    List<ImsaRaceRef> races;
                    try { races = await imsa.ListSeasonAsync(y, series, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { failures++; log.Report($"{series.Name} {y}: list failed ({ex.Message})"); continue; }
                    var got = 0;
                    var complete = true;
                    foreach (var race in races.Where(r => r.LocalStart < DateTime.Now))
                    {
                        if (!o.Refresh && (known.Contains(race.Url) || skip.Contains("imsa:" + race.Url))) continue;
                        try
                        {
                            var r = await imsa.ImportAsync(race, ct);
                            if (r == null)
                            {
                                if (race.LocalStart < DateTime.Now.AddDays(-14)) skip.Add("imsa:" + race.Url);
                                else complete = false;
                                continue;
                            }
                            Add(r);
                            known.Add(race.Url);
                            got++;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { failures++; complete = false; log.Report($"  {race.Event} {race.Session}: {ex.Message}"); }
                        await Task.Delay(150, ct);
                    }
                    if (complete && races.Count > 0 && y < DateTime.Now.Year) skip.Add($"imsa-season:{series.Key}-{y}");
                    log.Report(got > 0 ? $"{series.Name} {y}: {got} new races" : $"{series.Name} {y}: up to date");
                }
        }

        var wiki = new WikipediaImporter();
        var events = WikipediaImporter.Events.Where(e =>
            (o.Series.Contains("endurance") && e.Category(2000) != "NASCAR") ||
            (o.Series.Contains("nascar-classic") && e.Category(2000) == "NASCAR"));
        foreach (var ev in events)
        {
            var got = 0;
            for (var y = Math.Max(o.From, ev.FromYear); y <= Math.Min(to, ev.ToYear); y++)
            {
                ct.ThrowIfCancellationRequested();
                // NASCAR seasons the feed covers come from the feed (selected now, or already in the database).
                if (ev.Category(y) == "NASCAR" && y >= NascarImporter.FirstYear
                    && (o.Series.Contains("nascar") || db.Rosters.Any(r => r.Year == y && r.Id.StartsWith("nascar-")))) continue;
                var id = RosterIds.Slugify($"{ev.Key}-{y}");
                // Earlier versions took the start numbers of some NASCAR races for the cars: those are read once more.
                var noCars = ev.Category(y) == "NASCAR" && db.Rosters.Any(r => r.Id == id && r.Entries.All(e => e.Car == null)) && skip.Add("makes:" + id);
                if (!o.Refresh && !noCars && (db.Contains(id) || skip.Contains(id))) continue;
                if (db.Rosters.Any(r => r.Id == id && FromImsa(r))) continue; // IMSA's official results are better
                try
                {
                    var r = await wiki.ImportAsync(ev, y, ct);
                    if (r != null) { Add(r); got++; }
                    else if (y < DateTime.UtcNow.Year) skip.Add(id); // this year's may still appear
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { failures++; skip.Remove("makes:" + id); log.Report($"  {ev.Key} {y}: {ex.Message}"); }
                await Task.Delay(200, ct);
            }
            log.Report(got > 0 ? $"{ev.Series}: {got} new events" : $"{ev.Series}: up to date");
        }

        // Championships read through their Wikipedia season articles: every linked race article with a classification.
        static string? WikiTitle(string? source)
        {
            var i = source?.LastIndexOf("/wiki/", StringComparison.Ordinal) ?? -1;
            return i < 0 ? null : Uri.UnescapeDataString(source![(i + 6)..]).Replace('_', ' ');
        }
        var wikiSources = db.Rosters.Select(r => WikiTitle(r.Source)).Where(t => t != null).Cast<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seasons = new WikiSeasonImporter();
        foreach (var series in WikiSeasonImporter.Series.Where(s => o.Series.Contains(s.Key)))
        {
            var got = 0;
            // --refresh: this series' own races are read again; those that came from another source stay as they are.
            var again = o.Refresh
                ? db.Rosters.Where(r => r.Id.StartsWith(series.Key + "-")).Select(r => WikiTitle(r.Source)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>();
            bool Known(string title) => wikiSources.Contains(title) && !again.Contains(title);
            for (var y = Math.Max(o.From, series.FromYear); y <= Math.Min(to, series.ToYear); y++)
            {
                ct.ThrowIfCancellationRequested();
                var seasonKey = $"season:{series.Key}-{y}";
                var carsKey = $"cars:{series.Key}-{y}";
                // This season's races whose tables name no car: the season's entry list gives each driver's chassis.
                var carless = db.Rosters.Where(r => r.Year == y && r.Id.StartsWith(series.Key + "-") && r.Entries.Any(e => e.Car == null)).ToList();
                if (!o.Refresh && skip.Contains(seasonKey) && (carless.Count == 0 || skip.Contains(carsKey))) continue;
                (string Title, string Html)? season;
                try { season = await seasons.SeasonAsync(series, y, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { failures++; log.Report($"  {series.Key} {y}: {ex.Message}"); continue; }
                if (season is not { } s)
                {
                    if (y < DateTime.Now.Year) skip.Add(seasonKey);
                    continue;
                }
                var seasonCars = WikipediaImporter.EntryCars(s.Html);
                foreach (var r in carless) WikiSeasonImporter.FillCars(r, seasonCars);
                skip.Add(carsKey);
                var complete = true;
                foreach (var title in WikiSeasonImporter.RaceLinks(s.Html, y, s.Title.Contains('–')))
                {
                    ct.ThrowIfCancellationRequested();
                    // Races already in the database (Le Mans, Bathurst, the Indy 500 of another season article ...).
                    if (Known(title) || (!o.Refresh && skip.Contains("wiki:" + title))) continue;
                    if (skip.Contains(seasonKey)) continue; // only the entry list was needed this time
                    try
                    {
                        var raceDay = await seasons.ImportRaceAsync(series, title, ct, o.WikiAi);
                        if (raceDay.Count == 0)
                        {
                            if (!title.StartsWith(DateTime.Now.Year.ToString())) skip.Add("wiki:" + title);
                            else complete = false;
                        }
                        else if (WikiTitle(raceDay[0].Source) is { } source && !Known(source))
                        {
                            foreach (var r in raceDay)
                            {
                                WikiSeasonImporter.FillCars(r, seasonCars);
                                Add(r);
                            }
                            wikiSources.Add(source);
                            again.Remove(source);
                            got += raceDay.Count;
                        }
                        wikiSources.Add(title);
                        again.Remove(title);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { failures++; complete = false; log.Report($"  {title}: {ex.Message}"); }
                    await Task.Delay(300, ct);
                }
                if (complete && y < DateTime.Now.Year) skip.Add(seasonKey);
                try { AppData.Save(skipPath, skip); } catch { /* only saves time next run */ }
            }
            log.Report(got > 0 ? $"{series.Key}: {got} new races" : $"{series.Key}: up to date");
        }

        // One copy per race: for NASCAR seasons the feed covers, drop the Wikipedia crown-jewel copies.
        var feedYears = db.Rosters.Where(r => r.Category == "NASCAR" && r.Id.StartsWith("nascar-")).Select(r => r.Year).ToHashSet();
        var wikiNascar = WikipediaImporter.Events.Where(e => e.Category(2000) == "NASCAR").Select(e => e.Key + "-").ToList();
        var dupes = db.Rosters.RemoveAll(r => r.Category == "NASCAR" && feedYears.Contains(r.Year) && wikiNascar.Any(k => r.Id.StartsWith(k)));
        if (dupes > 0) log.Report($"Removed {dupes} Wikipedia NASCAR races already covered by the NASCAR feed.");

        await BackfillTimesAsync(db, skip, log, ct);

        if (o.Ai is { Configured: true } ai)
        {
            db.Save(dbPath); // the downloads are kept even if the AI step is stopped
            try { await AiDatabase.FillF1ChassisAsync(db, Path.GetDirectoryName(Path.GetFullPath(dbPath))!, ai, skip, log, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log.Report($"AI: {ex.Message}"); }
            db.Save(dbPath);
            try { await AiStartTimes.FillF1StartTimesAsync(db, Path.GetDirectoryName(Path.GetFullPath(dbPath))!, ai, skip, log, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log.Report($"AI start times: {ex.Message}"); }
        }

        db.Save(dbPath);
        try { AppData.Save(skipPath, skip); } catch { /* only saves time next run */ }
        log.Report($"Done: {db.Rosters.Count} races ({db.Rosters.Count - before:+#;-#;0} new, {failures} failures).");
        foreach (var g in db.Rosters.GroupBy(r => r.Category ?? "?").OrderBy(g => g.Key))
            log.Report($"  {g.Key,-9} {g.Count(),4}  ({g.Min(r => r.Year)}-{g.Max(r => r.Year)})");
        return db;
    }

    /// <summary>
    /// Real start times, race days and circuit positions for races imported before these were stored: NASCAR feed
    /// races get the official green-flag time, Wikipedia races the day from the article and the event's usual start.
    /// Only races still missing them are looked up, so it's quick once done.
    /// </summary>
    public static async Task<int> BackfillTimesAsync(RosterDatabase db, HashSet<string> skip, IProgress<string> log, CancellationToken ct = default)
    {
        var fixedCount = 0;

        // NASCAR feed: ".../cacher/{year}/{series}/{raceId}/weekend-feed.json"
        var nascar = new NascarImporter();
        var feed = db.Rosters.Where(r => r.Time == null && r.Source != null)
            .Select(r => (Roster: r, M: System.Text.RegularExpressions.Regex.Match(r.Source!, @"cacher/(\d{4})/(\d)/(\d+)/weekend-feed")))
            .Where(x => x.M.Success).ToList();
        foreach (var season in feed.GroupBy(x => (Year: int.Parse(x.M.Groups[1].Value), Series: int.Parse(x.M.Groups[2].Value))))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var times = await nascar.StartTimesAsync(season.Key.Year, season.Key.Series, ct);
                foreach (var (r, m) in season)
                    if (times.TryGetValue(m.Groups[3].Value, out var t)) { r.Time = t; fixedCount++; }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log.Report($"  NASCAR {season.Key.Year} start times: {ex.Message}"); }
            await Task.Delay(150, ct);
        }

        // F1 (Jolpica): the season schedule has each round's UTC start (from 2005 on).
        var f1 = db.Rosters.Where(r => r.Time == null && r.Source != null)
            .Select(r => (Roster: r, M: System.Text.RegularExpressions.Regex.Match(r.Source!, @"ergast/f1/(\d{4})/(\d+)/")))
            .Where(x => x.M.Success && !skip.Contains("time:f1-" + x.M.Groups[1].Value)).ToList();
        foreach (var season in f1.GroupBy(x => x.M.Groups[1].Value))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = await ImportHttp.GetJsonAsync($"https://api.jolpi.ca/ergast/f1/{season.Key}.json?limit=100", ct);
                var times = doc.RootElement.GetProperty("MRData").GetProperty("RaceTable").GetProperty("Races").EnumerateArray()
                    .Where(x => x.Str("time") != null && x.Str("round") != null).ToDictionary(x => x.Str("round")!, x => x.Str("time")!);
                foreach (var (r, m) in season)
                    if (times.TryGetValue(m.Groups[2].Value, out var t)) { r.Time = t; fixedCount++; }
                if (times.Count == 0) skip.Add("time:f1-" + season.Key); // no times that far back
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log.Report($"  F1 {season.Key} start times: {ex.Message}"); }
            await Task.Delay(400, ct);
        }

        // Wikipedia events: usual start, circuit position and the real day (read 50 articles per request).
        var wikiDays = new List<(Roster Roster, string Title, DayOfWeek? RaceDay, int? BeforeEnd)>();
        foreach (var ev in WikipediaImporter.Events)
            foreach (var r in db.Rosters.Where(r => r.Year is { } && r.Id == RosterIds.Slugify($"{ev.Key}-{r.Year}")))
            {
                if (r.UsualLocalTime == null && ev.UsualStart?.Invoke(r.Year!.Value) is { } usual) { r.UsualLocalTime = usual; fixedCount++; }
                if (r.Track != null && r.Track.Latitude == null && ev.Position is { } p) { r.Track.Latitude = p.Lat; r.Track.Longitude = p.Lon; }
                if ((r.Date?.Length ?? 0) >= 10 || skip.Contains("date2:" + r.Id) || r.Source?.Contains("/wiki/") != true) continue;
                wikiDays.Add((r, Title(r), ev.RaceDay, null));
            }
        // Championship races, each once: earlier versions stored the first day of the weekend, or only the year.
        foreach (var weekend in db.Rosters.Where(r => r.Year is { } && r.Source?.Contains("/wiki/") == true
                     && WikiSeasonImporter.Series.Any(s => r.Id.StartsWith(s.Key + "-", StringComparison.Ordinal))).GroupBy(r => r.Source).ToList())
        {
            static int Number(Roster r) => int.TryParse(System.Text.RegularExpressions.Regex.Match(r.Id, @"-race-(\d+)$").Groups[1].Value, out var n) ? n : 1;
            var races = weekend.Max(Number);
            foreach (var r in weekend.Where(r => !skip.Contains("race-day:" + r.Id))) wikiDays.Add((r, Title(r), null, WikiSeasonImporter.DaysBeforeEnd(Number(r), races)));
        }
        static string Title(Roster r) => Uri.UnescapeDataString(r.Source![(r.Source!.LastIndexOf("/wiki/", StringComparison.Ordinal) + 6)..]).Replace('_', ' ');
        if (wikiDays.Count > 0)
        {
            try
            {
                var days = await WikipediaImporter.InfoboxDatesAsync(wikiDays.Select(x => (x.Title, x.Roster.Year!.Value, x.RaceDay, x.BeforeEnd)).ToList(), ct);
                foreach (var (r, title, _, beforeEnd) in wikiDays)
                {
                    if (days.TryGetValue((title, beforeEnd), out var day))
                    {
                        // (A full date only moves on within its weekend: from practice to the race.)
                        var moves = r.Date is not { Length: >= 10 } || !DateOnly.TryParse(r.Date[..10], System.Globalization.CultureInfo.InvariantCulture, out var from)
                                    || DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture).DayNumber - from.DayNumber is > 0 and <= 4;
                        if (moves) { r.Date = day; fixedCount++; }
                    }
                    else if (beforeEnd == null) skip.Add("date2:" + r.Id);
                    if (beforeEnd != null) skip.Add("race-day:" + r.Id);
                }
                db.Repair(); // (days the articles have wrong)
                log.Report($"Wikipedia race days: {days.Count} of {wikiDays.Count} found.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log.Report($"  Wikipedia race days: {ex.Message}"); }
        }

        if (fixedCount > 0) log.Report($"Real start times / race days filled in: {fixedCount}.");
        return fixedCount;
    }
}

/// <summary>Matches installed cars to the real cars they are, and builds rosters from installed liveries.</summary>
public static class LibraryScanner
{
    public const string CatalogFile = "content_catalog.installed.json";

    /// <summary>Bumped when the matching logic changes, so the next start re-scans even if no folder changed.</summary>
    private const int ScanVersion = 9; // 3: Ram trucks matched as "RAM"; 4: trucks and Cup cars kept apart; 5: IMSA, IndyCar, DTM, GT4, TCR, Group C;
                                       // 6: more F1 teams, F1 chassis codes over seasons, folder words, a season earlier, GT1/GT2 kept apart; 7: "DTM" in a car's name isn't the car;
                                       // 9: circuits by their own name, IndyCars only in IndyCar
    private const string StampFile = "_library_scan.json";

    private record ScanStamp(string ContentFolder, DateTime CarsUtc, DateTime TracksUtc, int Cars, int Tracks, DateTime RacesUtc, int Version);

    private static ScanStamp CurrentStamp(Workspace ws)
    {
        var cars = Path.Combine(ws.ContentFolder, "cars");
        var tracks = Path.Combine(ws.ContentFolder, "tracks");
        int Count(string dir) => Directory.Exists(dir) ? Directory.EnumerateDirectories(dir).Count() : 0;
        DateTime Time(string dir) => Directory.Exists(dir) ? Directory.GetLastWriteTimeUtc(dir) : DateTime.MinValue;
        return new ScanStamp(ws.ContentFolder, Time(cars), Time(tracks), Count(cars), Count(tracks),
            File.Exists(ws.DatabasePath) ? File.GetLastWriteTimeUtc(ws.DatabasePath) : DateTime.MinValue, ScanVersion);
    }

    /// <summary>
    /// Re-matches your cars AND tracks when either folder changed since the last scan (a car or track added or
    /// removed), when the race database did (its circuits are what tracks are matched to), when the matching logic was updated, or when there is no scan yet. Returns true when it scanned.
    /// </summary>
    public static bool ScanIfChanged(Workspace ws, IProgress<string> log)
    {
        var path = Path.Combine(ws.RostersFolder, StampFile);
        var now = CurrentStamp(ws);
        ScanStamp? last = null;
        try { if (File.Exists(path)) last = JsonSerializer.Deserialize<ScanStamp>(File.ReadAllText(path), RosterJson.Options); } catch { }
        if (last == now && File.Exists(Path.Combine(ws.RostersFolder, CatalogFile))) return false;
        log.Report(last == null ? "Matching your installed cars and tracks to the real ones ..." : "Your cars, tracks or races changed: matching them again ...");
        Scan(ws, log);
        return true;
    }

    /// <summary>
    /// A car or track is still being copied in: its folder is new and has no ui file yet. (The cars and tracks folders'
    /// times only change when it's added, not while it fills.)
    /// </summary>
    private static bool StillCopying(Workspace ws)
    {
        var recent = DateTime.UtcNow.AddMinutes(-30);
        IEnumerable<DirectoryInfo> New(string kind) => new DirectoryInfo(Path.Combine(ws.ContentFolder, kind)) is { Exists: true } d
            ? d.EnumerateDirectories().Where(x => x.CreationTimeUtc > recent) : Array.Empty<DirectoryInfo>();
        return New("cars").Any(d => !File.Exists(Path.Combine(d.FullName, "ui", "ui_car.json")))
               || New("tracks").Any(d => !Directory.Exists(Path.Combine(d.FullName, "ui")));
    }

    public static void Scan(Workspace ws, IProgress<string> log, int maxCars = 40)
    {
        // As it is before reading: what changes meanwhile is noticed next time. And always read afresh.
        var stamp = CurrentStamp(ws);
        var copying = StillCopying(ws);
        ContentLibrary.Invalidate();
        var lib = ws.Library;
        log.Report($"Scanned {ws.ContentFolder}: {lib.Cars.Count} cars, {lib.Tracks.Count} track layouts.");

        // Rules that map real cars to the installed folders that ARE those cars:
        // F1 = same team + same season (team from its name or chassis code);
        // NASCAR = same make + same car generation, the nearest model year, and the track-type version
        //          (road course / superspeedway / short track) where the mod has them;
        //      and the same chassis code (e.g. "p25") within 3 seasons;
        // GT, prototypes, Supercars = the distinctive words of the model name or folder (e.g. "499p", "m4 gt3", "ford ba")
        //          from the season before the car's year to 5 after.
        // Cars without a year or a recognisable model name get no rule (never a look-alike).
        var rules = new List<CarRule>();
        var stock = new List<(CarInfo Car, string Make, string Variant)>();
        var skipped = 0;
        foreach (var car in lib.Cars.Where(c => c.Category is "F1" or "NASCAR" or "GT1" or "GT3" or "GTE" or "LMP1" or "LMP2" or "Hypercar" or "Supercars"
                                             or "IndyCar" or "DTM" or "Group C" or "Sportscar" or "GT4" or "TCR"))
        {
            if (car.Year == null) { skipped++; continue; }
            var note = $"Installed: {car.Name} (from scan)";
            if (car.Category == "F1")
            {
                var teams = F1Teams.Identify(car.Name, car.Folder, car.Brand, car.Year.Value);
                if (teams.Count == 0) { skipped++; continue; }
                rules.AddRange(teams.Select(team => new CarRule
                    { Category = "F1", YearFrom = car.Year, YearTo = car.Year, Team = team, Model = car.Folder, Kunos = car.Kunos, Note = note }));
                // The same chassis in the seasons around it: mods are often dated a season off, and many chassis
                // raced for several seasons (BRM P25, Vanwall VW5, Ferrari 375). Only where the real entry names
                // that chassis code, so a team's other cars aren't matched to it.
                if (CarNames.ChassisCodes(car) is { Count: > 0 } chassis)
                    rules.AddRange(teams.Select(team => new CarRule
                    {
                        Category = "F1", YearFrom = car.Year - 3, YearTo = car.Year + 3, Team = team, CarWords = chassis,
                        Model = car.Folder, Kunos = car.Kunos, Note = note,
                    }));
                continue;
            }
            if (car.Category == "NASCAR")
            {
                if (StockCars.Make(car) is not { } make) { skipped++; continue; }
                stock.Add((car, make, StockCars.Variant(car)));
                continue;
            }
            // The name's model words, and the folder's when they differ ("Aston Martin V12 LMDh 2025" in
            // fsr_aston_martin_valkyrie is the Valkyrie).
            var wordSets = new[] { CarNames.ModelWords(car), CarNames.FolderWords(car) }
                .Where(w => w.Count > 0).DistinctBy(w => string.Join(' ', w.Order())).ToList();
            if (wordSets.Count == 0) { skipped++; continue; }
            foreach (var words in wordSets)
                rules.Add(new CarRule
                {
                    // Classes differ between series (GT3 = GTD = SP9 ...), so the model words do the matching, not the category.
                    // An IndyCar is only that: the "Lola" and "Penske" of 1998 aren't Lola's Le Mans cars or Penske's stock cars.
                    Category = car.Category is "Supercars" or "IndyCar" ? car.Category : null,
                    // Mods are often named after the season after the car's first ("BMW M Hybrid V8 LMDh 2024"
                    // raced from 2023), so from the season before.
                    YearFrom = car.Year - 1, YearTo = car.Year + 5,
                    CarWords = words,
                    // A car without "Evo" in its name isn't the later Evo version.
                    Exclude = car.Name.Contains("evo", StringComparison.OrdinalIgnoreCase) ? null : new List<string> { "Evo" },
                    Model = car.Folder, Kunos = car.Kunos, Note = note,
                });
        }
        rules.AddRange(StockCars.Rules(stock));
        // Exact-season rules first, and track-type versions before the general version of a car.
        rules = rules.OrderByDescending(r => r.YearFrom == r.YearTo ? 1 : 0).ThenByDescending(r => r.Tracks != null ? 1 : 0).ToList();
        if (skipped > 0) log.Report($"{skipped} race car{(skipped == 1 ? " has" : "s have")} no year or recognisable model in ui_car.json; add catalog rules for them by hand.");

        var trackRules = TrackMatcher.Rules(lib, ws.LoadRosters(), log);

        AppData.WriteText(Path.Combine(ws.RostersFolder, CatalogFile),
            "// Written by a library scan of " + ws.ContentFolder.Replace('\\', '/') + ". It's redone automatically when your cars or tracks change.\n" +
            JsonSerializer.Serialize(new ContentCatalog { Cars = rules, Tracks = trackRules }, RosterJson.Options));
        var stampPath = Path.Combine(ws.RostersFolder, StampFile);
        if (!copying) AppData.Save(stampPath, stamp);
        else if (File.Exists(stampPath)) File.Delete(stampPath); // matched again next time
        log.Report($"Matched {rules.Select(r => r.Model).Distinct().Count()} installed cars and {trackRules.Count} real circuits to your installed content.");

        // Rosters built from installed cars and their liveries (driver/number/team from ui_skin.json).
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in lib.Cars.Where(c => c.Category != null).GroupBy(c => c.Category!))
        {
            var entries = new List<RosterEntry>();
            foreach (var car in group.OrderByDescending(c => c.Year ?? 0))
            {
                var skins = car.Skins.Where(s => s.Driver != null).ToList();
                if (skins.Count == 0 && car.Skins.Count > 0) skins = car.Skins.Take(2).ToList();
                entries.AddRange(skins.Select(s => new RosterEntry
                {
                    Driver = s.Driver ?? $"{car.Name} ({s.Folder})",
                    Team = s.Team ?? car.Brand,
                    Number = s.Number,
                    Car = car.Name,
                    Model = car.Folder,
                    Skin = s.Folder,
                }));
            }
            if (entries.Count < 2) continue;
            var roster = new Roster
            {
                Id = RosterIds.Slugify("installed-" + group.Key),
                Name = $"My {group.Key} grid (installed cars and liveries)",
                Category = group.Key,
                Source = "Built from installed cars",
                Notes = "No real event: pick a track in Assetto Corsa or on the server.",
                Entries = entries.Take(maxCars).ToList(),
            };
            AppData.Save(Path.Combine(ws.RostersFolder, roster.Id + ".json"), roster);
            written.Add(roster.Id + ".json");
        }
        // Grids of an earlier scan whose cars are gone.
        foreach (var old in Directory.GetFiles(ws.RostersFolder, "installed-*.json").Where(f => !written.Contains(Path.GetFileName(f))))
            try { File.Delete(old); } catch (Exception ex) { log.Report($"Couldn't remove {Path.GetFileName(old)}: {ex.Message}"); }
    }
}

public record GetOptions
{
    /// <summary>Extra content folders to install into as well (e.g. an AssettoServer content folder).</summary>
    public string[] ExtraTargets { get; init; } = Array.Empty<string>();
    public bool Overwrite { get; init; }
    public bool OpenBrowser { get; init; } = true;
    public int MaxOpen { get; init; } = 8;
    public int WatchMinutes { get; init; } = 30;
    public string DownloadsFolder { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
}

/// <summary>The archives that finish downloading into a folder from now on, each given once.</summary>
public class FinishedDownloads(string folder)
{
    private readonly DateTime _start = DateTime.Now.AddSeconds(-5);
    private readonly Dictionary<string, (long Size, DateTime Written)> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string, long, DateTime)> _done = new();

    /// <summary>Call this every few seconds: a file is finished when it hasn't changed since the call before.</summary>
    public List<string> Next()
    {
        var finished = new List<string>();
        if (!Directory.Exists(folder)) return finished;
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            if (!ArchiveInstaller.ArchiveExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;
            var info = new FileInfo(file);
            // Firefox keeps an empty file with the final name while it downloads into a .part file.
            if (!info.Exists || info.Length == 0 || info.LastWriteTime < _start) continue;
            var now = (info.Length, info.LastWriteTimeUtc);
            var same = _seen.TryGetValue(file, out var before) && before == now;
            _seen[file] = now;
            // (By size and time too: a second download can have the same name.)
            if (same && _done.Add((file, now.Length, now.LastWriteTimeUtc))) finished.Add(file);
        }
        return finished;
    }
}

/// <summary>
/// Gets real cars/tracks: direct archive links are downloaded and installed; other pages (overtake.gg needs your
/// login) open in the browser and archives you download are installed from the Downloads folder as they finish.
/// Official Kunos content (Steam) is only listed.
/// </summary>
public static class ContentGetter
{
    public static async Task<int> GetAsync(List<WantedItem> items, string content, GetOptions o, IProgress<string> log, CancellationToken ct = default)
    {
        var targets = new[] { content }.Concat(o.ExtraTargets).ToArray();
        // Most missing cars have no known folder: what an archive brought is matched to them by name.
        var got = new HashSet<WantedItem>(ReferenceEqualityComparer.Instance);
        List<WantedItem> Left() => items.Where(i => !i.IsKunos && !i.IsInstalled(content) && !got.Contains(i)).ToList();
        void Install(string archive, string name)
        {
            var r = ArchiveInstaller.Install(archive, targets, o.Overwrite, name: name);
            Report(r, log);
            foreach (var (kind, folders) in new[] { ("car", r.Cars), ("track", r.Tracks) })
                foreach (var folder in folders)
                    if (WantedOf(kind, folder, name, content, Left().Where(i => i.Kind == kind).ToList()) is { } item) got.Add(item);
        }

        foreach (var k in items.Where(i => i.IsKunos)) log.Report($"Official Kunos content (base game / DLC on Steam): {k.Label}");
        var toGet = Left();
        if (toGet.Count == 0) { log.Report("Nothing to download."); return 0; }

        var opened = 0;
        foreach (var url in toGet.Select(i => i.Url).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var label = string.Join(", ", toGet.Where(i => i.Url == url).Select(i => i.Label));
            if (IsDirectArchive(url))
            {
                log.Report($"Downloading {label} ...");
                var file = await DownloadAsync(url, log, ct);
                if (file != null)
                {
                    Install(file, Path.GetFileNameWithoutExtension(new Uri(url).LocalPath));
                    try { File.Delete(file); } catch { /* temp file only */ }
                    continue;
                }
            }
            if (!o.OpenBrowser || opened >= o.MaxOpen)
            {
                log.Report($"Get it here: {label}: {url}");
                continue;
            }
            log.Report($"Opening download page: {label}");
            if (WebLinks.Open(url) is { } problem) log.Report(problem);
            else opened++;
        }

        if (Left().Count == 0) { log.Report("Everything is installed."); return 0; }
        if (opened == 0 || o.WatchMinutes <= 0) return Left().Count;

        log.Report($"Download the files in your browser. Watching {o.DownloadsFolder} for {o.WatchMinutes} min; archives are installed as they arrive.");
        var downloads = new FinishedDownloads(o.DownloadsFolder);
        var until = DateTime.Now.AddMinutes(o.WatchMinutes);
        while (DateTime.Now < until)
        {
            await Task.Delay(3000, ct);
            foreach (var file in downloads.Next())
            {
                log.Report($"Installing {Path.GetFileName(file)} ...");
                Install(file, Path.GetFileNameWithoutExtension(file));
                var left = Left();
                log.Report(left.Count == 0 ? "Everything is installed." : $"Still missing: {string.Join(", ", left.Select(i => i.Folder ?? i.Label))}");
                if (left.Count == 0) return 0;
            }
        }
        log.Report("Stopped watching the Downloads folder.");
        return Left().Count;
    }

    /// <summary>
    /// The item without a known folder that a newly installed car or track is: the only one left, else the one whose
    /// name it has ("Lotus 79" for lotus_79, not for lotus_78). Null when none fits.
    /// </summary>
    internal static WantedItem? WantedOf(string kind, string folder, string archive, string content, List<WantedItem> left)
    {
        if (left.Any(i => folder.Equals(i.Folder, StringComparison.OrdinalIgnoreCase))) return null; // counted by its folder
        if (left is [{ Folder: null } only]) return only;
        var name = "";
        try
        {
            var ui = Path.Combine(content, kind + "s", folder, "ui", $"ui_{kind}.json");
            if (File.Exists(ui)) name = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(ui), "\"name\"\\s*:\\s*\"([^\"]*)\"").Groups[1].Value;
        }
        catch { /* the folder and archive names are left */ }
        var have = CarRule.Words($"{folder.Replace('_', ' ')} {name} {archive.Replace('_', ' ')}");
        return left.Where(i => i.Folder == null)
            .Select(i => (Item: i, Words: CarRule.Words(System.Text.RegularExpressions.Regex.Replace(i.Label, @"\([^)]*\)|\b(19|20)\d\d\b", " "))))
            .Where(x => x.Words.Count > 0 && x.Words.IsSubsetOf(have))
            .OrderByDescending(x => x.Words.Count).FirstOrDefault().Item;
    }

    public static bool IsDirectArchive(string url)
    {
        if (!WebLinks.IsWeb(url)) return false;
        var path = url.Split('?')[0];
        return ArchiveInstaller.ArchiveExtensions.Any(x => path.EndsWith(x, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string?> DownloadAsync(string url, IProgress<string> log, CancellationToken ct)
    {
        string? file = null;
        try
        {
            using var response = await ImportHttp.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                log.Report($"Not a direct download (HTTP {(int)response.StatusCode}); opening it in the browser instead.");
                return null;
            }
            file = Path.Combine(Path.GetTempPath(), "HistoricRoster-" + Guid.NewGuid().ToString("N")[..8] + Path.GetExtension(url.Split('?')[0]));
            await using (var fs = File.Create(file)) await response.Content.CopyToAsync(fs, ct);
            var done = file;
            file = null;
            return done;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.Report($"Download failed: {(ex is OperationCanceledException ? "the site didn't answer in time" : ex.Message)}");
            return null;
        }
        finally
        {
            // Only half a download is left here.
            if (file != null) try { File.Delete(file); } catch { /* temp file only */ }
        }
    }

    public static void Report(ArchiveInstaller.Result r, IProgress<string> log)
    {
        foreach (var c in r.Cars) log.Report($"Installed car {c}");
        foreach (var t in r.Tracks) log.Report($"Installed track {t}");
        foreach (var s in r.Skins ?? new()) log.Report($"Installed livery {s}");
        foreach (var s in r.Skipped) log.Report($"Skipped {s}");
        if (r.Error != null) log.Report(r.Error);
    }
}

/// <summary>Runs the championship import and writes content_catalog.champs.json.</summary>
public static class ChampionshipCatalog
{
    public const string CatalogFile = "content_catalog.champs.json";

    public static List<ChampionshipImporter.Report> Import(Workspace ws, string path, IProgress<string> log)
    {
        var files = ChampionshipImporter.FindFiles(path).ToList();
        if (files.Count == 0) { log.Report($"No .champ files in {path}"); return new(); }
        var races = ws.LoadRosters();
        log.Report($"Reading {files.Count} championship(s) from {path}; {races.Count} real races to match against.");
        var (catalog, reports) = ChampionshipImporter.Import(files, ws.ContentFolder, races);
        foreach (var r in reports.Where(r => r.Year != null))
            log.Report($"{r.Name} [{r.Category ?? "?"} {r.Year}]: {r.SeatRules} seat rules, {r.DriversFound}/{r.Seats} drivers found, {r.TrackRules} track rules");
        AppData.WriteText(Path.Combine(ws.RostersFolder, CatalogFile),
            "// Written by the championship import: exact car + livery per driver and season, and the championship's\n" +
            "// track for each real race. Import again after adding championships.\n" +
            JsonSerializer.Serialize(catalog, RosterJson.Options));
        log.Report($"Wrote {catalog.Cars.Count} seat rules and {catalog.Tracks.Count} track rules.");
        return reports;
    }
}
