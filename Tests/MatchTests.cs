namespace HistoricRosterTests;

/// <summary>Real circuits and cars against the names mods really have.</summary>
public class MatchTests
{
    static Roster Race(string cat, int year, string? track = null, string? key = null, string? town = null, params RosterEntry[] e) => new()
    {
        Id = $"{cat}-{year}", Name = "x", Category = cat, Year = year, Entries = e.Length > 0 ? e.ToList() : new() { new() { Driver = "A" } },
        Track = track == null ? null : new RosterTrack { Name = track, Key = key, Locality = town },
    };
    static void AddTrack(TestFolder t, string folder, string name, string? layout = null, string city = "")
    {
        var l = layout == null ? "" : layout + "/";
        t.Write($"assettocorsa/content/tracks/{folder}/ui/{l}ui_track.json", $$"""{"name":"{{name}}","city":"{{city}}","pitboxes":"30"}""");
        t.Write($"assettocorsa/content/tracks/{folder}/{l}models.ini"); ContentLibrary.Invalidate();
    }
    static TrackRule? Match(TestFolder t, Roster r) => TrackMatcher.Rules(ContentLibrary.Load(t.Content), new[] { r }, new Progress<string>()).SingleOrDefault();

    [Theory]
    [InlineData("californiacoast", "California Coast", "California", "IndyCar", 1998, "California Speedway", "california speedway", "Fontana, California")]
    [InlineData("californiacoast", "California Coast", "California", "Supercars", 2017, "Gold Coast Street Circuit", "gold coast street circuit", "Surfers Paradise, Queensland")]
    [InlineData("Chicago_GRiD2", "Chicago GRiD2 (Beta 0.6)", "Chicago", "IndyCar", 2001, "Chicago Motor Speedway", "chicago motor speedway", "Cicero, Illinois")]
    [InlineData("Long Beach Rd. 8", "FD Long Beach Layout 2 - RD 8", "Long Beach", "IndyCar", 2015, "Long Beach Street Circuit", "long beach street circuit", "Long Beach, California")]
    [InlineData("grindelwald", "Grindelwald Long", "", "IndyCar", 2013, "Long Pond", "long pond", "Long Pond, Pennsylvania")]
    [InlineData("oran_park_lidar", "Oran Park South Circuit", "Sydney", "Supercars", 2010, "Sydney Olympic Park Street Circuit", "sydney olympic park street circuit", "Sydney Olympic Park, New South Wales")]
    [InlineData("southport__gold_coast_1954", "League - Southport Gold Coast - 1954", "Gold Coast", "Supercars", 2017, "Gold Coast Street Circuit", "gold coast street circuit", "Surfers Paradise, Queensland")]
    [InlineData("aa_phoenix_raceway", "Phoenix Raceway", "Avondale", "F1", 1989, "Phoenix street circuit", "phoenix", "Phoenix")]
    [InlineData("gb_brno65", "Brno 1965", "Brno", "DTM", 2005, "Brno Circuit", "brno circuit", "Brno")]
    [InlineData("lasvegas23", "Las Vegas 2023", "Las Vegas", "F1", 1981, "Las Vegas Street Circuit", "las_vegas", "Nevada")]
    [InlineData("sydney_west", "Sydney West (Free Roam) v3 - Eastern Creek to Mod Shop (point to point)", "Sydney", "Supercars", 2016, "Sydney Motorsport Park", "sydney motorsport park", "Eastern Creek, New South Wales")]
    [InlineData("liverpool_2024", "Liverpool Grand Prix 2025", "Liverpool", "F1", 1955, "Aintree", "aintree", "Liverpool")]
    public void AnotherPlace_IsNotTheCircuit(string folder, string name, string city, string cat, int year, string real, string key, string town)
    {
        using var t = new TestFolder(); AddTrack(t, folder, name, null, city);
        Assert.Null(Match(t, Race(cat, year, real, key, town)));
    }

    [Theory]
    [InlineData("authentic_2024_st_petersburg", "St Petersburg 2024", "", "IndyCar", 2007, "Streets of St. Petersburg", "streets of st. petersburg", "")]
    [InlineData("aa_las_vegas_motor_speedway", "Las Vegas Motor Speedway", "Las Vegas, Nevada", "IndyCar", 1998, "Las Vegas Motor Speedway", "las vegas motor speedway", "")]
    [InlineData("lilski_road_america", "Road America", "Elkhart Lake", "IndyCar", 2021, "Road America", "road america", "Elkhart Lake, Wisconsin")]
    [InlineData("chicagostreetnascar", "Chicago Street NASCAR Start", "Chicago", "NASCAR", 2023, "Chicago Street Race", "nascar-track-1", "")]
    [InlineData("sandown_raceway_1988", "Sandown Raceway 1988 International Circuit", "Melbourne", "Supercars", 2002, "Sandown Raceway", "sandown raceway", "Melbourne, Victoria")]
    [InlineData("tailem_bend", "AUS The Bend GT Circuit", "Tailem Bend", "Supercars", 2018, "The Bend Motorsport Park", "the bend motorsport park", "Tailem Bend, South Australia")]
    public void TheCircuitItself_IsFound(string folder, string name, string city, string cat, int year, string real, string key, string town)
    {
        using var t = new TestFolder(); AddTrack(t, folder, name, null, city);
        Assert.Equal(folder, Match(t, Race(cat, year, real, key, town))?.Folder);
    }

    [Theory]
    [InlineData("IndyCar", "indy500")]
    [InlineData("NASCAR", "brickyard 400")]
    public void TheOvalLayout_SuitsTheSeries(string cat, string layout)
    {
        using var t = new TestFolder();
        AddTrack(t, "aa_ims", "Indianapolis Motor Speedway NASCAR", "brickyard 400"); AddTrack(t, "aa_ims", "Indianapolis Motor Speedway Indy 500", "indy500"); AddTrack(t, "aa_ims", "Indianapolis Motor Speedway F1 Course", "indyf1");
        Assert.Equal(layout, Match(t, Race(cat, 2012, "Indianapolis Motor Speedway", "indianapolis motor speedway"))?.Layout);
    }

    [Theory]
    [InlineData("spa", "Kentucky Speedway", "kentucky speedway", "Sparta, Kentucky", false)]
    [InlineData("melbourne", "Calder Park Raceway", "calder park raceway", "Melbourne, Victoria", false)]
    [InlineData("barcelona", "Montjuïc", "montjuic", "Barcelona", false)]
    [InlineData("nurburg", "Nürburgring", "nurburgring", "Nürburg", true)]
    [InlineData("spa", "Circuit de Spa-Francorchamps", "spa", "Spa", true)]
    [InlineData("red bull ring", "Red Bull Ring", "red_bull_ring", "Spielberg", true)]
    public void Rule_IsForTheCircuit_NotItsTown(string word, string name, string key, string town, bool fits)
        => Assert.Equal(fits, new TrackRule { Match = new() { word } }.Matches(new RosterTrack { Name = name, Key = key, Locality = town }, 2000, "F1"));

    [Fact] public void TrackPick_HoldsForTheCircuitUnderItsOldName()
    {
        using var t = new TestFolder(); AddTrack(t, "ctmp", "CTMP"); var ws = new Workspace(t.Content, t.Rosters);
        var now = Race("LMP1", 2016, "Canadian Tire Motorsport Park", "mosport"); var then = Race("F1", 1967, "Mosport International Raceway", "mosport", "Ontario");
        TrackChoices.Set(ws, now.Track!, "ctmp", null);
        Assert.Equal("ctmp", ws.CreateResolver().Resolve(now).Track!.Folder);
        Assert.Equal("ctmp", ws.CreateResolver().Resolve(then).Track!.Folder);
    }

    [Theory]
    [InlineData("indyf1", 2003, true)]
    [InlineData("indy500", 2003, false)]
    public void OldIndianapolisPick_IsForTheCourseItsLayoutIs(string layout, int year, bool used)
    {
        using var t = new TestFolder(); AddTrack(t, "aa_ims", "Indianapolis", layout); var ws = new Workspace(t.Content, t.Rosters);
        File.WriteAllText(TrackChoices.PathIn(ws), $$"""{"tracks":[{"match":["indianapolis"],"folder":"aa_ims","layout":"{{layout}}","note":"Chosen in Historic Roster for Indianapolis Motor Speedway"}]}""");
        var f1 = Race("F1", year, "Indianapolis Motor Speedway road course", "indianapolis", "Indianapolis"); var oval = Race("F1", 1955, "Indianapolis Motor Speedway", "indianapolis", "Indianapolis");
        Assert.Equal(used, TrackChoices.Has(ws, f1.Track!));
        Assert.Equal(used ? "aa_ims" : null, ws.CreateResolver().Resolve(f1).Track!.Folder);
        Assert.Equal(used ? null : "aa_ims", ws.CreateResolver().Resolve(oval).Track!.Folder);
    }

    static void AddCar(TestFolder t, string folder, string name, string brand, int year, string tag)
    {
        t.Write($"assettocorsa/content/cars/{folder}/ui/ui_car.json", $$"""{"name":"{{name}}","brand":"{{brand}}","year":{{year}},"tags":["{{tag}}"]}""");
        t.Write($"assettocorsa/content/cars/{folder}/data.acd"); ContentLibrary.Invalidate();
    }

    [Fact] public void AnIndyCar_IsOnlyUsedInIndyCar()
    {
        using var t = new TestFolder(); AddCar(t, "cart_1998_lola", "Indy 1998 Lola", "Indy", 1998, "indycar"); var ws = new Workspace(t.Content, t.Rosters);
        LibraryScanner.Scan(ws, new Progress<string>());
        string? Car(string cat) => ws.CreateResolver().Resolve(Race(cat, 1999, null, null, null, new RosterEntry { Driver = "A", Car = "Lola B98 / 10" })).Cars[0].Model;
        Assert.Equal("cart_1998_lola", Car("IndyCar"));
        Assert.Null(Car("LMP1"));
    }

    [Fact] public void TeamRule_IsNotForAnotherMakesModel()
    {
        using var t = new TestFolder(); AddCar(t, "ak_ba", "AKR Supercars BA Falcon", "", 2004, "supercars"); var ws = new Workspace(t.Content, t.Rosters);
        t.Write("rosters/content_catalog.json", """{"cars":[{"category":"Supercars","team":"MSport","model":"ak_ba"}]}""");
        string? Car(string car) => ws.CreateResolver().Resolve(Race("Supercars", 2004, null, null, null, new RosterEntry { Driver = "A", Team = "MSport", Car = car })).Cars[0].Model;
        Assert.Null(Car("Holden Commodore (VX)"));
        Assert.Equal("ak_ba", Car("Ford Falcon (BA)"));
    }

    [Fact] public void DriverInAnotherTeamsCar_GetsThatTeamsCar()
    {
        using var t = new TestFolder(); AddCar(t, "rb_a", "A", "", 2026, "x"); AddCar(t, "rb_b", "B", "", 2026, "x"); var ws = new Workspace(t.Content, t.Rosters);
        t.Write("rosters/content_catalog.champs.json", """{"cars":[{"category":"F1","yearFrom":2026,"yearTo":2026,"driver":"Liam Lawson","model":"rb_a"}]}""");
        t.Write("rosters/content_catalog.json", """{"cars":[{"category":"F1","yearFrom":2026,"yearTo":2026,"team":"RB F1 Team","model":"rb_a"},{"category":"F1","yearFrom":2026,"yearTo":2026,"team":"Red Bull","model":"rb_b"}]}""");
        string? Car(string team) => ws.CreateResolver().Resolve(Race("F1", 2026, null, null, null, new RosterEntry { Driver = "Liam Lawson", Team = team })).Cars[0].Model;
        Assert.Equal("rb_a", Car("RB F1 Team"));
        Assert.Equal("rb_b", Car("Red Bull"));
    }

    [Fact] public void NascarStartNumbers_AreNotCars()
    {
        const string html = "<table class=\"wikitable\"><tr><th>Pos</th><th>Grid</th><th>Car</th><th>Driver</th><th>Team</th><th>Make</th><th>Laps</th></tr><tr><td>1</td><td>7</td><td>88</td><td>Dale Jarrett</td><td>Yates</td><td>Ford</td><td>200</td></tr></table>";
        var e = Assert.Single(WikipediaImporter.ParseResults(html, 1996));
        Assert.Equal(("88", "1996 Ford"), (e.Number, e.Car));
        var old = Race("NASCAR", 1996, null, null, null, new RosterEntry { Driver = "Dale Jarrett", Car = "1996 88" });
        new RosterDatabase { Rosters = new() { old } }.Repair();
        Assert.Equal(("88", null), (old.Entries[0].Number, old.Entries[0].Car));
    }

    [Theory]
    [InlineData("Joe Nemechek2", "Joe Nemechek")]
    [InlineData("Hélio Castroneves W W2", "Hélio Castroneves")]
    [InlineData("Scott Dixon W 1", "Scott Dixon")]
    [InlineData("Craig Smith / Will Bamber2 / Graeme Dowsett3", "Craig Smith / Will Bamber / Graeme Dowsett")]
    [InlineData("Dale Earnhardt Jr.", "Dale Earnhardt Jr.")]
    [InlineData("J. J. Yeley", "J. J. Yeley")]
    [InlineData("Bubba Wallace", "Bubba Wallace")]
    public void Footnotes_AreNotPartOfTheName(string stored, string name) => Assert.Equal(name, RosterDatabase.WithoutMarks(stored));

    [Fact] public void DriverWhoFailedToQualifyOneCar_IsInTheRaceOnce()
    {
        var r = Race("NASCAR", 1997, null, null, null, new() { Driver = "Joe Nemechek", Number = "73", Position = 27, GridPosition = 38, Laps = 196 }, new() { Driver = "Joe Nemechek", Number = "42" }, new() { Driver = "Rick Mast", Number = "75" }, new() { Driver = "Jeff Gordon", Number = "24", Position = 1 });
        new RosterDatabase { Rosters = new() { r } }.Repair();
        Assert.Equal(new[] { "73", "75", "24" }, r.Entries.Select(e => e.Number));
    }
}
