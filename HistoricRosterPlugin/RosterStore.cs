using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Serilog;

namespace HistoricRosterPlugin;

/// <summary>
/// Rosters come from three places in the roster folder: one JSON file per roster, the bulk database
/// historic_rosters_db.json built by RosterTool, and races captured on this server (captured/*.json, listed last).
/// A file wins over a database entry with the same id.
/// </summary>
public class RosterStore
{
    private const string ActiveFileName = "_active.json";
    private const string SeatsFileName = "_seats.json";
    public const string CapturedCategory = "Captured";

    private readonly object _lock = new();
    private readonly string _catalogPrefix;
    private readonly string _databasePath;
    private (DateTime Stamp, IReadOnlyList<Roster> Rosters)? _dbCache;

    public string Folder { get; }
    /// <summary>Races captured on this server, kept apart so they don't bury the real races.</summary>
    public string CapturedFolder { get; }

    public RosterStore(HistoricRosterConfiguration configuration)
    {
        _catalogPrefix = Path.GetFileNameWithoutExtension(configuration.CatalogFile);
        Folder = Path.GetFullPath(configuration.RosterFolder);
        CapturedFolder = Path.Combine(Folder, "captured");
        _databasePath = Path.Combine(Folder, configuration.DatabaseFile ?? ""); // (blank = no database)
        Directory.CreateDirectory(Folder);
        SeedBundledFiles();
    }

    public static bool IsValidId(string id) => RosterIds.IsValid(id);

    /// <summary>Copies the catalog and sample rosters shipped next to the plugin DLL, never overwriting existing files.</summary>
    private void SeedBundledFiles()
    {
        var pluginDir = Path.GetDirectoryName(typeof(RosterStore).Assembly.Location);
        if (string.IsNullOrEmpty(pluginDir)) return;
        var bundled = Path.Combine(pluginDir, "rosters");
        if (!Directory.Exists(bundled) || Path.GetFullPath(bundled) == Folder) return;

        foreach (var file in Directory.EnumerateFiles(bundled, "*.json"))
        {
            var target = Path.Combine(Folder, Path.GetFileName(file));
            if (File.Exists(target)) continue;
            File.Copy(file, target);
            Log.Information("HistoricRoster: added bundled {File} to {Folder}", Path.GetFileName(file), Folder);
        }
    }

    private bool IsRosterFile(string path)
    {
        var name = Path.GetFileName(path);
        return !name.StartsWith('_')
               && !name.StartsWith(_catalogPrefix, StringComparison.OrdinalIgnoreCase)
               // The bundled catalog and database are put there under these names, whatever the config uses.
               && !name.StartsWith("content_catalog", StringComparison.OrdinalIgnoreCase)
               && !name.Equals(RosterDatabase.DefaultFileName, StringComparison.OrdinalIgnoreCase)
               && !string.Equals(Path.GetFullPath(path), _databasePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>All rosters: single files first, then database entries whose id isn't taken by a file.</summary>
    public IReadOnlyList<Roster> List()
    {
        var rosters = new List<Roster>();
        // "My race.json" and "my-race.json" have the same id: the one named like the id is the one that opens.
        foreach (var same in Directory.EnumerateFiles(Folder, "*.json").Order().Where(IsRosterFile).GroupBy(IdOf))
        {
            var roster = same.OrderByDescending(f => Path.GetFileNameWithoutExtension(f) == same.Key).Select(TryRead).FirstOrDefault(r => r != null);
            if (roster != null) rosters.Add(roster);
        }
        var ids = rosters.Select(r => r.Id).ToHashSet();
        rosters.AddRange(Database().Where(r => !ids.Contains(r.Id)));
        ids.UnionWith(rosters.Select(r => r.Id));
        if (Directory.Exists(CapturedFolder))
        {
            // Newest capture first.
            foreach (var file in Directory.EnumerateFiles(CapturedFolder, "*.json").OrderDescending())
                if (TryRead(file) is { } captured && ids.Add(captured.Id)) rosters.Add(captured);
        }
        return rosters;
    }

    public static bool IsCaptured(Roster r) => string.Equals(r.Category, CapturedCategory, StringComparison.OrdinalIgnoreCase);

    public Roster? Get(string id)
    {
        id = id.Trim().ToLowerInvariant();
        if (!IsValidId(id)) return null;
        var path = Path.Combine(Folder, id + ".json");
        if (File.Exists(path) && IsRosterFile(path) && TryRead(path) is { } exact) return exact;
        // The file's name can have capitals or spaces, which its id hasn't.
        return List().FirstOrDefault(r => r.Id == id);
    }

    /// <summary>Rosters whose name, id, track, series or year contain every word of the query (accents ignored).</summary>
    public IReadOnlyList<Roster> Find(string query) => Find(List(), query);

    public static IReadOnlyList<Roster> Find(IReadOnlyList<Roster> rosters, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return rosters.Where(r =>
        {
            var text = $"{r.Id} {r.Name} {r.Category} {r.Series} {r.Year} {r.Track?.Name}";
            return words.All(w => TextFold.Contains(text, w));
        }).ToList();
    }

    /// <summary>The bulk database, cached until the file changes.</summary>
    private IReadOnlyList<Roster> Database()
    {
        if (!File.Exists(_databasePath)) return Array.Empty<Roster>();
        var stamp = File.GetLastWriteTimeUtc(_databasePath);
        lock (_lock)
        {
            if (_dbCache is { } c && c.Stamp == stamp) return c.Rosters;
            try
            {
                var db = RosterDatabase.Load(_databasePath);
                var rosters = db.Rosters.Where(r => IsValidId(r.Id)).ToList();
                _dbCache = (stamp, rosters);
                Log.Information("HistoricRoster: loaded {Count} rosters from {Path}", rosters.Count, _databasePath);
                return rosters;
            }
            catch (IOException ex)
            {
                Log.Warning("HistoricRoster: {Path} is in use, reading it again later ({Reason})", _databasePath, ex.Message);
                return _dbCache?.Rosters ?? Array.Empty<Roster>();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "HistoricRoster: could not read roster database {Path}", _databasePath);
                _dbCache = (stamp, Array.Empty<Roster>());
                return Array.Empty<Roster>();
            }
        }
    }

    /// <summary>
    /// Saves a roster as its own file, picking a free id (suffix -2, -3, ...) if the id is taken.
    /// Captured races go to the captured/ subfolder.
    /// </summary>
    public Roster SaveNew(Roster roster, bool captured = false)
    {
        lock (_lock)
        {
            var folder = captured ? CapturedFolder : Folder;
            Directory.CreateDirectory(folder);
            var baseId = IsValidId(roster.Id) ? roster.Id : RosterIds.Slugify(roster.Id.Length > 0 ? roster.Id : roster.Name);
            var id = baseId;
            // By id, not by file name: "My race.json" has the id "my-race".
            var taken = new[] { Folder, CapturedFolder }.Where(Directory.Exists)
                .SelectMany(d => Directory.EnumerateFiles(d, "*.json")).Select(IdOf).ToHashSet();
            bool Taken(string x) => taken.Contains(x);
            for (var i = 2; Taken(id); i++)
                id = $"{baseId}-{i}";
            roster.Id = id;
            WriteAtomic(Path.Combine(folder, id + ".json"), JsonSerializer.Serialize(roster, RosterJson.Options));
            return roster;
        }
    }

    /// <summary>All seat bookings (every roster).</summary>
    public List<SeatBooking> GetSeats()
    {
        var path = Path.Combine(Folder, SeatsFileName);
        try
        {
            // Not while another thread replaces the file.
            lock (_lock)
                return File.Exists(path) ? JsonSerializer.Deserialize<List<SeatBooking>>(File.ReadAllText(path), RosterJson.Options) ?? new() : new();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "HistoricRoster: could not read {Path}", path);
            return new();
        }
    }

    /// <summary>Changes the bookings under the store lock and saves them.</summary>
    public T UpdateSeats<T>(Func<List<SeatBooking>, T> change)
    {
        lock (_lock)
        {
            var seats = GetSeats();
            var result = change(seats);
            WriteAtomic(Path.Combine(Folder, SeatsFileName), JsonSerializer.Serialize(seats, RosterJson.Options));
            return result;
        }
    }

    public ActiveRoster? GetActive()
    {
        var path = Path.Combine(Folder, ActiveFileName);
        try
        {
            lock (_lock)
                return File.Exists(path) ? JsonSerializer.Deserialize<ActiveRoster>(File.ReadAllText(path), RosterJson.Options) : null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "HistoricRoster: could not read {Path}", path);
            return null;
        }
    }

    public void SetActive(ActiveRoster active)
    {
        lock (_lock)
        {
            WriteAtomic(Path.Combine(Folder, ActiveFileName), JsonSerializer.Serialize(active, RosterJson.Options));
        }
    }

    /// <summary>Keeps which race is active next to the backups of the server's files ("null" when there was none).</summary>
    public void BackupActive(string stamp)
    {
        lock (_lock)
        {
            var path = Path.Combine(Folder, ActiveFileName);
            WriteAtomic($"{path}.{stamp}.bak", File.Exists(path) ? File.ReadAllText(path) : "null");
        }
    }

    /// <summary>Makes the race active again that was before; none when that isn't known (backups of older versions).</summary>
    public void RestoreActive(string stamp)
    {
        lock (_lock)
        {
            var path = Path.Combine(Folder, ActiveFileName);
            var backup = $"{path}.{stamp}.bak";
            if (File.Exists(backup)) File.Copy(backup, path, overwrite: true);
            else File.Delete(path);
        }
    }

    /// <summary>The file name is the source of truth for the id: "My race.json" is "my-race".</summary>
    private static string IdOf(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        return IsValidId(name) ? name : RosterIds.Slugify(name);
    }

    private readonly ConcurrentDictionary<string, (DateTime Stamp, long Size, Roster? Roster)> _files = new();

    /// <summary>One roster file, parsed again only when it changed. Null when it isn't valid.</summary>
    private Roster? TryRead(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return null;
        var (stamp, size) = (file.LastWriteTimeUtc, file.Length);
        if (_files.TryGetValue(path, out var known) && known.Stamp == stamp && known.Size == size) return known.Roster;
        Roster? roster;
        try { roster = Read(path); }
        catch (IOException ex)
        {
            Log.Warning("HistoricRoster: {Path} is in use, reading it again later ({Reason})", path, ex.Message);
            return known.Roster;
        }
        _files[path] = (stamp, size, roster);
        return roster;
    }

    private static Roster? Read(string path)
    {
        try
        {
            var roster = JsonSerializer.Deserialize<Roster>(File.ReadAllText(path), RosterJson.Options);
            if (roster == null) return null;
            roster.Id = IdOf(path);
            if (string.IsNullOrWhiteSpace(roster.Name)) roster.Name = roster.Id;
            return roster;
        }
        catch (Exception ex) when (ex is not IOException)
        {
            Log.Warning(ex, "HistoricRoster: skipping invalid roster file {Path}", path);
            return null;
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
