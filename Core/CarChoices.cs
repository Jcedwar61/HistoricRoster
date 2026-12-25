namespace HistoricRosterPlugin;

/// <summary>
/// Cars you picked yourself ("I have this car"), kept with your track picks in content_catalog.0-my-choices.json.
/// That file is read before every other catalog and the first matching rule wins, so the installed car you pick is
/// used for that real car in every race of that season, whatever the series and the automatic matching. (A name that's
/// only a make, or a team, can be another car elsewhere: that pick is for the series it was made in.)
/// </summary>
public static class CarChoices
{
    /// <summary>What the rule matches on: the real car's name, or the team when the real car has no name.</summary>
    public static (string? Car, string? Team) MatchOf(RosterEntry e)
        => !string.IsNullOrWhiteSpace(e.Car) ? (e.Car!.Trim(), null) : (null, e.Team?.Trim());

    /// <summary>The driver, for an entry that has neither a car nor a team.</summary>
    private static string? DriverOf(RosterEntry e) => MatchOf(e) is (null, null or "") ? e.Driver : null;

    private static bool Same(CarRule r, Roster roster, RosterEntry e)
    {
        var (car, team) = MatchOf(e);
        static string Name(string? s) => TextFold.Fold(s?.Trim());
        return (CarRule.NamesOneCar(car) || string.Equals(r.Category, roster.Category, StringComparison.OrdinalIgnoreCase))
               && r.YearFrom == roster.Year && r.YearTo == roster.Year
               && CarRule.SameCar(r.Car, car) && Name(r.Team) == Name(team)
               && Name(r.Driver) == Name(DriverOf(e));
    }

    /// <summary>Use the installed car folder <paramref name="model"/> for this real car (and its season).</summary>
    public static void Set(Workspace ws, Roster roster, RosterEntry entry, string model)
    {
        var catalog = TrackChoices.LoadToChange(ws);
        var (car, team) = MatchOf(entry);
        catalog.Cars.RemoveAll(r => Same(r, roster, entry));
        catalog.Cars.Insert(0, new CarRule
        {
            Category = roster.Category,
            YearFrom = roster.Year,
            YearTo = roster.Year,
            Car = car,
            Team = string.IsNullOrEmpty(team) ? null : team,
            Driver = DriverOf(entry),
            Model = model,
            Kunos = model.StartsWith("ks_", StringComparison.OrdinalIgnoreCase),
            Note = $"Chosen in Historic Roster for the {roster.Year} {car ?? team} ({roster.Category})",
        });
        AppData.Save(TrackChoices.PathIn(ws), catalog);
    }

    public static bool Clear(Workspace ws, Roster roster, RosterEntry entry)
    {
        var catalog = TrackChoices.LoadToChange(ws);
        var removed = catalog.Cars.RemoveAll(r => Same(r, roster, entry)) > 0;
        if (removed) AppData.Save(TrackChoices.PathIn(ws), catalog);
        return removed;
    }

    public static string? Get(Workspace ws, Roster roster, RosterEntry entry)
        => TrackChoices.Load(ws).Cars.Where(r => Same(r, roster, entry))
            .OrderByDescending(r => string.Equals(r.Category, roster.Category, StringComparison.OrdinalIgnoreCase)).FirstOrDefault()?.Model;

    /// <summary>Where a pick for this car is used: "in every 2026 race with that car", or "in every 2011 LMP1 race".</summary>
    public static string ScopeOf(Roster roster, RosterEntry entry)
    {
        var races = CarRule.NamesOneCar(MatchOf(entry).Car) ? "race with that car" : $"{roster.Category} race".Trim();
        return $"in every {(roster.Year is { } y ? $"{y} " : "")}{races}";
    }
}
