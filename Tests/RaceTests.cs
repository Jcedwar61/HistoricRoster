namespace HistoricRosterTests;

public class RaceTests
{
    private static Roster Round(int n, string? category = "F1", int year = 1988, params string[] order) => new()
    {
        Id = $"r{n}", Name = $"Round {n}", Category = category, Series = "S", Year = year, Date = $"{year}-0{n}-01", Track = new RosterTrack { Name = $"T{n}" },
        Entries = order.Select((d, i) => new RosterEntry { Driver = d, Team = d + " team", Position = i + 1 }).ToList(),
    };

    [Fact]
    public void Season_YourResultReplacesTheRealOne()
    {
        var rounds = new List<Roster> { Round(1, order: new[] { "Prost", "Senna", "Berger" }), Round(2, order: new[] { "Prost", "Senna", "Berger" }), Round(3, order: new[] { "Prost", "Senna" }) };
        var s = new SeasonState { Driver = "Senna", JoinedRosterId = "r2", Results = { ["r2"] = new() { "Senna", "Berger", "Prost" } } };
        var table = Seasons.Standings(rounds, s);
        Assert.Equal(("Senna", 15d, 1), (table[0].Driver, table[0].Points, table[0].Wins)); // 6 + 9
        Assert.Equal(13d, table.First(x => x.Driver == "Prost").Points); // 9 + 4
        Assert.Equal(new[] { RoundState.Real, RoundState.Raced, RoundState.Next }, Seasons.RoundStates(rounds, s).Select(r => r.State));
    }

    [Fact]
    public void SharedDrive_SharesItsPointsAndPlace()
    {
        var shared = new Roster
        {
            Id = "r1", Name = "R1", Category = "F1", Series = "S", Year = 1956, Date = "1956-01-01", Track = new RosterTrack { Name = "T" },
            Entries = new()
            {
                new() { Driver = "Musso", Position = 1 }, new() { Driver = "Fangio", Position = 1 },
                new() { Driver = "Behra", Position = 2 }, new() { Driver = "Hawthorn", Position = 3 },
            },
        };
        var rounds = new List<Roster> { shared, Round(2, year: 1956, order: new[] { "Fangio" }) };
        var s = new SeasonState { Driver = "Behra", JoinedRosterId = "r2" };
        var table = Seasons.Standings(rounds, s).ToDictionary(x => x.Driver, x => (x.Points, x.Wins));
        Assert.Equal((4d, 1), table["Musso"]);
        Assert.Equal((4d, 1), table["Fangio"]);
        Assert.Equal((6d, 0), table["Behra"]);
        Assert.Equal((4d, 0), table["Hawthorn"]);
        Assert.Equal(2, Seasons.RoundStates(rounds, s)[0].YourPosition);
    }

    [Fact]
    public void BothDuelsOfADay_AreRounds()
    {
        Roster R(string id, string feed) => new() { Id = id, Name = id, Category = "NASCAR", Series = "Cup", Year = 2024, Date = "2024-02-15", Track = new RosterTrack { Name = "Daytona" }, Source = feed, Entries = new() { new RosterEntry { Driver = "A" } } };
        Assert.Equal(2, Seasons.Rounds(new[] { R("nascar-2024-duel-1", "https://x/5001"), R("nascar-2024-duel-2", "https://x/5002") }, "NASCAR|Cup|2024").Count);
    }

    [Theory]
    [InlineData("F1", 1955, 8)]
    [InlineData("F1", 1988, 9)]
    [InlineData("F1", 1991, 10)]
    [InlineData("F1", 2010, 25)]
    [InlineData("NASCAR", 2025, 40)]
    [InlineData("NASCAR", 2026, 55)]
    public void PointsForAWin(string category, int year, double points) => Assert.Equal(points, Seasons.PointsFor(category, year)[0]);

    [Fact]
    public void DoubleHeader_IsTwoRounds_ACopyIsOne()
    {
        Roster R(string id) => new() { Id = id, Name = id, Category = "C", Series = "S", Year = 2020, Date = "2020-05-01", Track = new RosterTrack { Name = "T" }, Entries = new() { new RosterEntry { Driver = "A" } } };
        Assert.Equal(2, Seasons.Rounds(new[] { R("x-race-1"), R("x-race-2"), R("x-race-2-copy-race-2") }, "C|S|2020").Count);
    }

    [Fact]
    public void WikipediaTable_IsRead()
    {
        const string html = """
            <table class="wikitable"><tr><th>Pos</th><th>No</th><th>Driver</th><th>Constructor</th><th>Laps</th><th>Time/Retired</th><th>Grid</th></tr>
            <tr><th>1</th><td>12</td><td><a>Ayrton Senna</a></td><td>McLaren-Honda</td><td>60</td><td>1:28:00</td><td>1</td></tr>
            <tr><th>2</th><td>11</td><td><a>Alain Prost</a></td><td>McLaren-Honda</td><td>60</td><td>+ 10 s</td><td>2</td></tr>
            <tr><th>3</th><td>28</td><td><a>Gerhard Berger</a></td><td>Ferrari</td><td>60</td><td>+ 20 s</td><td>3</td></tr>
            <tr><th>Ret</th><td>27</td><td><a>Michele Alboreto</a></td><td>Ferrari</td><td>12</td><td>Engine</td><td>4</td></tr></table>
            """;
        var e = WikipediaImporter.ParseResults(html, null);
        Assert.Equal(4, e.Count);
        Assert.Equal(("Ayrton Senna", "12", 1, 1), (e[0].Driver, e[0].Number, e[0].Position ?? 0, e[0].GridPosition ?? 0));
        Assert.Null(e[3].Position);
    }

    [Fact]
    public void Csv_WithQuotes() => Assert.Equal("a;b", ImsaImporter.ReadCsv("POSITION;NAME\n1;\"a;b\"\n")[0]["NAME"]);

    [Theory]
    [InlineData("Müller", "muller")]
    [InlineData("SENNA", "senna")]
    [InlineData("Räikkönen", "raikkonen")]
    [InlineData("", "")]
    public void Fold(string text, string folded) => Assert.Equal(folded, TextFold.Fold(text));

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://example.com/a?b=c", true)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData("calc.exe", false)]
    [InlineData(null, false)]
    public void OnlyWebAddressesAreOpened(string? url, bool web) => Assert.Equal(web, WebLinks.IsWeb(url));

    [Fact]
    public void WrittenRaces_KeepTheNewestBackupsOnly()
    {
        using var t = new TestFolder();
        t.AddCar("lotus_49", "Lotus 49", "clark");
        t.Write("assettocorsa/content/tracks/spa/ui/ui_track.json", """{"name":"Spa","pitboxes":"20"}""");
        var ini = t.Write("cfg/race.ini", "[REMOTE]\nNAME=Me\n");
        var mine = t.Write("cfg/race.ini.mine.bak");
        for (var i = 10; i < 40; i++) t.Write($"cfg/race.ini.202501{i % 28 + 1:00}-1200{i}-000.bak", "old");
        var roster = new Roster { Id = "x", Name = "X", Entries = new() { new() { Driver = "Clark", Car = "Lotus 49" } } };
        var setup = RaceSetup.Create(new RosterContent(roster, new ResolvedTrack("spa", null, true, false, "", "Spa", 20),
            new List<ResolvedCar> { new(roster.Entries[0], "lotus_49", "clark", true, false, "", "Lotus 49", "") }), 20, ContentLibrary.Load(t.Content), false);
        RaceIniWriter.Write(setup, ini);
        Assert.Equal(21, Directory.GetFiles(Path.GetDirectoryName(ini)!, "*.bak").Length); // 20, and one that isn't the program's
        Assert.True(File.Exists(mine));
        Assert.True(File.Exists(RaceIniWriter.LastBackup));
    }

    [Fact]
    public void Saving_IsWhole_AndLeavesNoTemporaryFile()
    {
        using var t = new TestFolder();
        var file = Path.Combine(t.Root, "a", "b.json");
        AppData.WriteText(file, "one");
        AppData.WriteText(file, "two");
        Assert.Equal("two", File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!));
    }

    [Fact]
    public void BundledDatabase_IsSound()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !Directory.Exists(Path.Combine(dir, "HistoricRosterPlugin"))) dir = Path.GetDirectoryName(dir);
        var file = Directory.EnumerateFiles(dir!, RosterDatabase.DefaultFileName, SearchOption.AllDirectories).FirstOrDefault(f => !f.Contains("/bin/") && !f.Contains("\\bin\\"));
        if (file == null) return; // not in this checkout
        var all = RosterDatabase.Load(file).Rosters;
        Assert.NotEmpty(all);
        Assert.Equal(all.Count, all.Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(all, r => Assert.All(r.Entries, e => Assert.False(string.IsNullOrWhiteSpace(e.Driver), r.Id)));
    }
}
