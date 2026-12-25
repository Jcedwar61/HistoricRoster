using System.Text.RegularExpressions;

namespace HistoricRosterPlugin;

/// <summary>Which entries of a race were on its grid.</summary>
public static class StartingGrid
{
    /// <summary>
    /// The entries that make the grid: one for each car that raced. Drivers who shared a car (F1 in the 1950s) are entries
    /// with one number and one grid slot; one of them gets it, if possible one who isn't on the grid in another car.
    /// </summary>
    public static HashSet<RosterEntry> Starters(IEnumerable<RosterEntry> entries)
    {
        var cars = entries.Where(e => !NeverStarted(e))
            .GroupBy(e => DriverNames.Number(e.Number) is { } no && e.GridPosition is > 0 and var slot ? (object)(no, slot) : e)
            .Select(g => g.ToList()).ToList();
        var result = new HashSet<RosterEntry>();
        var drivers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (cars.Count > 0)
        {
            // The car with the fewest drivers left to choose from first.
            var car = cars.MinBy(c => c.Count(e => !drivers.Contains(e.Driver)))!;
            cars.Remove(car);
            var starter = car.FirstOrDefault(e => !drivers.Contains(e.Driver)) ?? car[0];
            drivers.Add(starter.Driver);
            result.Add(starter);
        }
        // A second car its driver never raced (a spare, or an entry given up for the other car).
        result.RemoveWhere(e => e.GridPosition is not > 0 && e.Laps is not > 0
            && result.Any(o => o != e && o.Laps > 0 && o.Driver.Equals(e.Driver, StringComparison.OrdinalIgnoreCase)));
        return result;
    }

    /// <summary>Entered but never raced: no laps, and the results say so (with a grid slot: only if they say it didn't start).</summary>
    private static bool NeverStarted(RosterEntry e)
        => e.Laps is not > 0 && e.Status != null
           && Regex.IsMatch(e.Status, e.GridPosition is > 0 ? @"^DNS\b|^(did )?not start" : @"^(DNQ|DNPQ|DNS|WD)\b|^did not (qualify|pre-?qualify|start)|^not started|^withdr", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
