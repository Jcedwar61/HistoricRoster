using HistoricRosterPlugin;

namespace HistoricRosterTests;
public class ReviewTests
{
    static Roster Race(string id, string cat, int year, params RosterEntry[] e) => new() { Id = id, Name = id, Category = cat, Year = year, Entries = e.ToList() };
    static RosterEntry E(string d, string? car = null, string? team = null, int? pos = null, string? no = null) => new() { Driver = d, Car = car, Team = team, Position = pos, Number = no };
    static Workspace Ws(TestFolder t) => new(t.Content, t.Rosters);
    static void AddTrack(TestFolder t, string folder, string name, string? layout = null)
    {
        var l = layout == null ? "" : layout + "/";
        t.Write($"assettocorsa/content/tracks/{folder}/ui/{l}ui_track.json", $$"""{"name":"{{name}}","pitboxes":"30"}""");
        t.Write($"assettocorsa/content/tracks/{folder}/{l}models.ini"); ContentLibrary.Invalidate();
    }
    static string Table(string head, params string[] rows)
        => "<table class=\"wikitable\"><tr>" + string.Concat(head.Split('|').Select(h => $"<th>{h}</th>")) + "</tr>"
           + string.Concat(rows.Select(r => "<tr>" + string.Concat(r.Split('|').Select(c => $"<td>{c}</td>")) + "</tr>")) + "</table>";

    [Fact] public void A_CrewSeat_IsForEveryRaceOfThatDriver()
    {
        using var t = new TestFolder(); t.AddCar("toyota", "Toyota", "7");
        var champ = t.Write("champs/WEC 2016.champ", """{"name":"WEC 2016","rounds":[],"opponents":[{"name":"PLAYER","car":"toyota","skin":"7"},{"name":"MConway","car":"toyota","skin":"7"}]}""");
        var r1 = Race("a", "LMP1", 2016, E("Mike Conway / Kamui Kobayashi / Stephane Sarrazin", "Toyota TS050"));
        var r2 = Race("b", "LMP1", 2016, E("Kamui Kobayashi / Mike Conway / Stephane Sarrazin", "Toyota TS050"));
        r1.Category = r2.Category = null;
        var cat = ChampionshipImporter.Import(new[] { champ }, t.Content, new[] { r1, r2 }).Catalog;
        Assert.Equal("Conway", cat.Cars.Single().Driver);
    }
    [Fact] public void A2_CrewSeat_ResolvesInEveryRace()
    {
        using var t = new TestFolder(); t.AddCar("toyota", "Toyota", "7");
        var champ = t.Write("champs/WEC 2016.champ", """{"name":"WEC 2016","rounds":[],"opponents":[{"name":"PLAYER","car":"toyota","skin":"7"},{"name":"MConway","car":"toyota","skin":"7"}]}""");
        var r1 = Race("a", "LMP1", 2016, E("Mike Conway / Kamui Kobayashi / Stephane Sarrazin", "TS050"));
        var r2 = Race("b", "LMP1", 2016, E("Kamui Kobayashi / Mike Conway / Stephane Sarrazin", "TS050"));
        r1.Category = r2.Category = null;
        AppData.Save(Path.Combine(t.Rosters, "content_catalog.champs.json"), ChampionshipImporter.Import(new[] { champ }, t.Content, new[] { r1, r2 }).Catalog);
        Assert.Equal("toyota", Ws(t).CreateResolver().Resolve(r1).Cars[0].Model);
        Assert.Equal("toyota", Ws(t).CreateResolver().Resolve(r2).Cars[0].Model);
    }
    [Fact] public void B_SeasonKeepsResult_OfRaceStoredTwice()
    {
        Roster R(string id, string date, string name) { var r = Race(id, "F1", 2021, E("Real Winner", pos: 1), E("Me", pos: 2)); r.Name = name; r.Date = date; r.Source = id.Contains("paulo") ? "same" : id; r.Track = new RosterTrack { Name = name }; return r; }
        var raw = new List<Roster> { R("f1-2021-18-mexico-city-grand-prix", "2021-11-07", "2021 Mexico City Grand Prix"),
            R("f1-2021-19-s-o-paulo-grand-prix", "2021-11-14", "2021 S\u00e3o Paulo Grand Prix"), R("f1-2021-19-sao-paulo-grand-prix", "2021-11-14", "2021 S\u00e3o Paulo Grand Prix"),
            R("f1-2021-20-qatar-grand-prix", "2021-11-21", "2021 Qatar Grand Prix") };
        var key = Seasons.KeyOf(raw[0]);
        var before = Seasons.Rounds(raw, key); // as 1.14 did: its Rounds takes the first of two ids of one length
        var st = new SeasonState { Key = key, Driver = "Me", JoinedRosterId = before[1].Id, Results = new() { [before[1].Id] = new() { "Me", "Real Winner" } } };
        Assert.Equal(43, Seasons.Standings(before, st).Single(x => x.IsPlayer).Points); // 18 (real) + 25 (raced)
        var db = new RosterDatabase { Rosters = raw.ToList() }; db.Repair();
        var after = Seasons.Rounds(db.Rosters, key); var states = string.Join(",", Seasons.RoundStates(after, st).Select(x => x.State));
        Assert.Equal("43 Real,Raced,Next", (Seasons.Standings(after, st).SingleOrDefault(x => x.IsPlayer)?.Points ?? 0) + " " + states);
    }
    [Theory]
    [InlineData("Milwaukee Mile", "milwaukee mile", "IndyCar", "thunderhill_raceway_park", "Thunderhill Two Mile West", "twomilewest")]
    [InlineData("Phillip Island Grand Prix Circuit", "phillip island grand prix circuit", "Supercars", "union_island", "Union Island - West", "west")]
    [InlineData("Hidden Valley Raceway", "hidden valley raceway", "Supercars", "vaca_f3ct", "60s Vaca Valley", null)]
    [InlineData("Surfers Paradise Street Circuit", "surfers paradise street circuit", "IndyCar", "adc_klutch_kickers_drifters_paradise", "ADC Klutch Kickers - Drifters Paradise", null)]
    [InlineData("Walt Disney World Speedway", "walt disney world speedway", "IndyCar", "mauleous_nfs_world", "NFS World", null)]
    [InlineData("Burke Lakefront Airport Cleveland", "burke lakefront airport cleveland", "IndyCar", "Hamburg_by_4r", "HAMBURG by 4r - AIRPORT (W.I.P.)", "airport")]
    [InlineData("Long Beach", "long_beach", "F1", "infineon", "Infineon - Long", "long")]
    public void C_AnotherCircuit_IsNotMatched(string name, string key, string cat, string folder, string ui, string? layout)
    {
        using var t = new TestFolder(); AddTrack(t, folder, ui, layout);
        var r = Race("x", cat, 2000, E("A")); r.Track = new RosterTrack { Name = name, Key = key };
        Assert.Empty(TrackMatcher.Rules(ContentLibrary.Load(t.Content), new[] { r }, new Progress<string>()));
    }
    [Fact] public void D_CarColumnOfNumbers_IsTheNumber()
    {
        var e = WikipediaImporter.ParseResults(Table("Pos|Grid|Car|Driver|Team|Laps", "1|2|10|Dan Wheldon|Ganassi|200", "2|1|9|Scott Dixon|Ganassi|200"), null);
        Assert.Equal(("10", null), (e[0].Number, e[0].Car));
    }
    [Fact] public void E_TeamPick_CanBeSeenAndClearedWhereItApplies()
    {
        using var t = new TestFolder(); t.AddCar("mine", "Mine", "s");
        var ws = Ws(t); var no = Race("a", "Supercars", 2005, E("Craig Lowndes", null, "Triple Eight")); var with = Race("b", "Supercars", 2005, E("Craig Lowndes", "Ford Falcon (BA)", "Triple Eight"));
        CarChoices.Set(ws, no, no.Entries[0], "mine");
        Assert.Equal(CarChoices.Get(ws, with, with.Entries[0]), ws.CreateResolver().Resolve(with).Cars[0].Model);
    }
    [Fact] public void F_MakeOfTwoWords_IsNotOneCar()
    {
        using var t = new TestFolder(); t.AddCar("mine_gt4", "Mercedes-AMG GT4", "s"); var ws = Ws(t);
        var gt4 = Race("imsa-mpc-2019", "GT4", 2019, E("A", "Mercedes-AMG")); var gt3 = Race("imsa-2019", "LMP1", 2019, E("B", "Mercedes-AMG"));
        CarChoices.Set(ws, gt4, gt4.Entries[0], "mine_gt4");
        Assert.NotEqual("mine_gt4", ws.CreateResolver().Resolve(gt3).Cars[0].Model);
    }
    [Fact] public void H_StoredCarNumbers_BecomeNumbers()
    {
        var r = Race("cart-2007-x", "IndyCar", 2007, E("A", "10"), E("B", "3")); var db = new RosterDatabase { Rosters = new() { r } }; db.Repair(); db.Repair();
        Assert.Equal(new[] { "10", "3" }, r.Entries.Select(e => e.Number)); Assert.All(r.Entries, e => Assert.DoesNotMatch(@"^\d+$", e.Car ?? ""));
    }
}
