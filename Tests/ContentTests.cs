namespace HistoricRosterTests;

public class ContentTests
{
    private const string Ui = """{"name":"Lotus 49"}""";

    [Fact]
    public void Archive_WithACar_IsInstalled()
    {
        using var t = new TestFolder();
        var r = ArchiveInstaller.Install(t.Zip("lotus.zip", ("mod/content/cars/lotus_49/ui/ui_car.json", Ui), ("mod/content/cars/lotus_49/data.acd", "d"),
            ("mod/content/cars/lotus_49/skins/clark/preview.jpg", "p")), new[] { t.Content }, false);
        Assert.Null(r.Error);
        Assert.Equal("lotus_49", Assert.Single(r.Cars));
        Assert.True(File.Exists(Path.Combine(t.Content, "cars", "lotus_49", "data.acd")));
    }

    [Fact]
    public void Archive_ThatIsTheCarItself_TakesItsOwnName()
    {
        using var t = new TestFolder();
        var r = ArchiveInstaller.Install(t.Zip("lotus_49.zip", ("ui/ui_car.json", Ui), ("data.acd", "d")), new[] { t.Content }, false);
        Assert.Null(r.Error);
        Assert.Equal("lotus_49", Assert.Single(r.Cars));
    }

    [Fact]
    public void Archive_CantWriteOutsideItsFolder()
    {
        using var t = new TestFolder();
        ArchiveInstaller.Install(t.Zip("evil.zip", ("../../evil.txt", "x"), ("cars/a/ui/ui_car.json", Ui), ("cars/a/data.acd", "d")), new[] { t.Content }, false);
        Assert.Empty(Directory.EnumerateFiles(t.Root, "evil.txt", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "evil.txt")));
    }

    [Fact]
    public void InstalledCar_IsKept_AndOnlyNewLiveriesAreAdded()
    {
        using var t = new TestFolder();
        t.AddCar("lotus_49", "Mine", "clark");
        var r = ArchiveInstaller.Install(t.Zip("l.zip", ("lotus_49/ui/ui_car.json", Ui), ("lotus_49/data.acd", "theirs"),
            ("lotus_49/skins/clark/ui_skin.json", "theirs"), ("lotus_49/skins/hill/ui_skin.json", "{}")), new[] { t.Content }, false);
        Assert.Empty(r.Cars);
        Assert.Equal("lotus_49/hill", Assert.Single(r.Skins!));
        var car = Path.Combine(t.Content, "cars", "lotus_49");
        Assert.Equal("x", File.ReadAllText(Path.Combine(car, "data.acd")));
        Assert.DoesNotContain("theirs", File.ReadAllText(Path.Combine(car, "skins", "clark", "ui_skin.json")));
        Assert.Empty(Directory.EnumerateDirectories(t.Content, "*.hr-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void FolderWithOnlyLiveries_GetsTheCar_AndKeepsThem()
    {
        using var t = new TestFolder();
        t.Write(Path.Combine("assettocorsa", "content", "cars", "lotus_49", "skins", "mine", "ui_skin.json"), "mine");
        var r = ArchiveInstaller.Install(t.Zip("l.zip", ("lotus_49/ui/ui_car.json", Ui), ("lotus_49/data.acd", "d"),
            ("lotus_49/skins/hill/ui_skin.json", "{}")), new[] { t.Content }, false);
        Assert.Null(r.Error);
        Assert.Equal("lotus_49", Assert.Single(r.Cars));
        var car = Path.Combine(t.Content, "cars", "lotus_49");
        Assert.True(File.Exists(Path.Combine(car, "data.acd")));
        Assert.True(File.Exists(Path.Combine(car, "skins", "hill", "ui_skin.json")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(car, "skins", "mine", "ui_skin.json")));
        Assert.Empty(Directory.EnumerateDirectories(t.Content, "*.hr-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Overwrite_ReplacesTheWholeCar()
    {
        using var t = new TestFolder();
        t.AddCar("lotus_49", "Mine", "clark");
        var r = ArchiveInstaller.Install(t.Zip("l.zip", ("lotus_49/ui/ui_car.json", Ui), ("lotus_49/data.acd", "theirs")), new[] { t.Content }, true);
        Assert.Single(r.Cars);
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(t.Content, "cars", "lotus_49", "data.acd")));
    }

    [Fact]
    public void BrokenArchive_IsAnErrorNotACrash()
    {
        using var t = new TestFolder();
        Assert.NotNull(ArchiveInstaller.Install(t.Write("bad.zip", "not a zip"), new[] { t.Content }, false).Error);
    }

    // ------------------------------------------------------------------ rules

    [Theory]
    [InlineData("Ford Falcon (BA)", new[] { "ford", "falcon", "ba" })]
    [InlineData("Lamborghini Huracán GT3", new[] { "lamborghini", "huracan", "gt3" })]
    [InlineData("", new string[0])]
    public void Words_AreFoldedAndWhole(string text, string[] words) => Assert.Equal(words.ToHashSet(), CarRule.Words(text));

    [Fact]
    public void Rule_ExcludeAndYears()
    {
        var rule = new CarRule { Car = "911 GT3 R", Exclude = new() { "992" }, YearFrom = 2016, YearTo = 2022, Model = "m" };
        Assert.True(rule.Matches("IMSA", 2020, new RosterEntry { Driver = "A", Car = "Porsche 911 GT3 R" }));
        Assert.False(rule.Matches("IMSA", 2020, new RosterEntry { Driver = "A", Car = "Porsche 911 GT3 R (992)" }));
        Assert.False(rule.Matches("IMSA", 2023, new RosterEntry { Driver = "A", Car = "Porsche 911 GT3 R" }));
        Assert.False(rule.Matches("IMSA", null, new RosterEntry { Driver = "A", Car = "Porsche 911 GT3 R" }));
    }

    [Fact]
    public void YourPick_IsForThatCarOnly_AndCanBeCleared()
    {
        using var t = new TestFolder();
        t.AddCar("my_lotus", "Lotus 49", "clark");
        var ws = new Workspace(t.Content, t.Rosters);
        var e = new RosterEntry { Driver = "Jim Clark", Car = "Lotus 49", Team = "Lotus" };
        var b = new RosterEntry { Driver = "Graham Hill", Car = "Lotus 49B", Team = "Lotus" };
        var roster = new Roster { Id = "f1-1968-x", Name = "X", Category = "F1", Year = 1968, Entries = new() { e, b } };
        CarChoices.Set(ws, roster, e, "my_lotus");
        var cars = new ContentResolver(new ResolverOptions { ContentFolder = t.Content, CatalogFolder = t.Rosters }).Resolve(roster).Cars;
        Assert.Equal("my_lotus", cars[0].Model);
        Assert.NotEqual("my_lotus", cars[1].Model);
        Assert.True(CarChoices.Clear(ws, roster, e));
        Assert.Null(CarChoices.Get(ws, roster, e));
    }

    private static Roster Race(string category, int? year, params RosterEntry[] entries)
        => new() { Id = $"{category}-{year}", Name = "X", Category = category, Year = year, Entries = entries.ToList() };

    private static ResolvedCar First(TestFolder t, Roster r) => new Workspace(t.Content, t.Rosters).CreateResolver().Resolve(r).Cars[0];

    [Fact]
    public void YourPick_IsUsedInEverySeriesOfThatSeason()
    {
        using var t = new TestFolder();
        t.AddCar("auto_m4", "BMW M4 GT3 EVO", "a");
        t.AddCar("my_m4", "Some BMW", "a");
        t.AddCar("other_m4", "Another BMW", "a");
        AppData.Save(Path.Combine(t.Rosters, "content_catalog.json"), new ContentCatalog { Cars = new() { new CarRule { Car = "BMW M4 GT3", Model = "auto_m4" } } });
        var ws = new Workspace(t.Content, t.Rosters);
        RosterEntry M4(string cls, string name = "BMW M4 GT3 EVO") => new() { Driver = "A", Car = name, Class = cls };
        var spa = Race("GT3", 2026, M4("P", "BMW M4 GT3 Evo"));
        var daytona = Race("Hypercar", 2026, M4("GTDPRO"));
        CarChoices.Set(ws, spa, spa.Entries[0], "my_m4");
        Assert.Equal(("my_m4", "choice"), (First(t, daytona).Model, First(t, daytona).Match));
        Assert.Equal("my_m4", CarChoices.Get(ws, daytona, daytona.Entries[0]));
        Assert.Equal("auto_m4", First(t, Race("GT3", 2025, M4("P"))).Model); // another season
        // Changed, and cleared, from the other race.
        CarChoices.Set(ws, daytona, daytona.Entries[0], "other_m4");
        Assert.Equal("other_m4", First(t, spa).Model);
        Assert.True(CarChoices.Clear(ws, daytona, daytona.Entries[0]));
        Assert.Equal("auto_m4", First(t, spa).Model);
    }

    [Fact]
    public void YourPicks_FromOlderVersions_TheOneOfThisSeriesWins()
    {
        using var t = new TestFolder();
        t.AddCar("a", "A", "s"); t.AddCar("b", "B", "s");
        CarRule Old(string category, string model) => new() { Category = category, YearFrom = 2026, YearTo = 2026, Car = "Ford Mustang GT3 Evo", Model = model };
        AppData.Save(Path.Combine(t.Rosters, TrackChoices.FileName), new ContentCatalog { Cars = new() { Old("Hypercar", "a"), Old("GT3", "b") } });
        var e = new RosterEntry { Driver = "A", Car = "Ford Mustang GT3 Evo" };
        Assert.Equal("b", First(t, Race("GT3", 2026, e)).Model);
        Assert.Equal("a", First(t, Race("Hypercar", 2026, e)).Model);
        Assert.Equal("b", CarChoices.Get(new Workspace(t.Content, t.Rosters), Race("GT3", 2026, e), e));
    }

    [Fact]
    public void YourPick_WinsOverTheCarTheRaceNames_WithItsOwnLivery()
    {
        using var t = new TestFolder();
        t.AddCar("named", "Named", "red"); t.AddCar("mine", "Mine", "blue");
        var ws = new Workspace(t.Content, t.Rosters);
        var race = Race("GT3", 2024, new RosterEntry { Driver = "A", Car = "BMW M4 GT3", Model = "named", Skin = "red" });
        Assert.Equal(("named", "red"), (First(t, race).Model, First(t, race).Skin));
        CarChoices.Set(ws, race, race.Entries[0], "mine");
        Assert.Equal("mine", First(t, race).Model);
        Assert.NotEqual("red", First(t, race).Skin);
        Directory.Delete(Path.Combine(t.Content, "cars", "mine"), true); // no longer installed: back to the race's
        Assert.Equal("named", First(t, race).Model);
    }

    [Fact]
    public void YourPick_ForAMakeOrTeam_StaysInItsSeries_AndItsSeason()
    {
        using var t = new TestFolder();
        t.AddCar("indy", "Indy", "a");
        var ws = new Workspace(t.Content, t.Rosters);
        var indy = Race("IndyCar", 2011, new RosterEntry { Driver = "A", Car = "Dallara" });
        CarChoices.Set(ws, indy, indy.Entries[0], "indy");
        Assert.Equal("indy", First(t, indy).Model);
        Assert.Null(First(t, Race("LMP1", 2011, new RosterEntry { Driver = "A", Car = "Dallara" })).Model);
        var noYear = Race("F1", null, new RosterEntry { Driver = "A", Team = "Ferrari" });
        CarChoices.Set(ws, noYear, noYear.Entries[0], "indy");
        Assert.Equal("indy", First(t, noYear).Model);
        Assert.Null(First(t, Race("F1", 1990, new RosterEntry { Driver = "A", Team = "Ferrari" })).Model);
    }

    [Fact]
    public void FolderWithoutACar_IsntInstalled()
    {
        using var t = new TestFolder();
        t.Write("assettocorsa/content/cars/deep/deep/data.acd"); // unpacked one folder too deep
        t.Write("assettocorsa/content/cars/server_only/data/car.ini");
        Assert.False(ContentLibrary.HasCar(t.Content, "deep"));
        Assert.False(ContentLibrary.HasCar(t.Content, "nothing"));
        Assert.True(ContentLibrary.HasCar(t.Content, "server_only"));
        Assert.False(First(t, Race("GT3", 2024, new RosterEntry { Driver = "A", Model = "deep" })).Installed);
    }

    [Fact]
    public void YourPicks_InAFileThatCantBeRead_ArentOverwritten()
    {
        using var t = new TestFolder();
        var ws = new Workspace(t.Content, t.Rosters);
        File.WriteAllText(TrackChoices.PathIn(ws), "{ \"Tracks\": [ broken");
        var track = new RosterTrack { Name = "Spa" };
        Assert.False(TrackChoices.Has(ws, track));
        Assert.Contains("can't be read", Assert.Throws<InvalidOperationException>(() => TrackChoices.Set(ws, track, "spa", null)).Message);
        var e = new RosterEntry { Driver = "A", Car = "B" };
        Assert.Throws<InvalidOperationException>(() => CarChoices.Set(ws, new Roster { Entries = new() { e } }, e, "b"));
        Assert.Contains("broken", File.ReadAllText(TrackChoices.PathIn(ws)));
    }

    [Fact]
    public void RemovingGeneratedLiveries_LeavesTheOthers()
    {
        using var t = new TestFolder();
        t.AddCar("lotus_49", "Lotus 49", "clark", "hr_5_hill", "hr_5_hill_2");
        Assert.Equal(2, Liveries.RemoveGenerated(t.Content, "lotus_49"));
        Assert.Equal("clark", Assert.Single(ContentLibrary.Load(t.Content).Car("lotus_49")!.Skins).Folder);
        Assert.Single(Directory.GetDirectories(Path.Combine(t.Content, "cars", "lotus_49", "skins")));
    }

    // ------------------------------------------------------------------ scanning and downloads

    [Fact]
    public void Scan_IsDoneAgain_WhenCarsOrRacesChange_OnlyThen()
    {
        using var t = new TestFolder();
        t.AddCar("lotus_49", "Lotus 49", "clark");
        var ws = new Workspace(t.Content, t.Rosters);
        var log = new Progress<string>();
        Assert.True(LibraryScanner.ScanIfChanged(ws, log));
        Assert.False(LibraryScanner.ScanIfChanged(ws, log));
        new RosterDatabase().Save(ws.DatabasePath);
        Assert.True(LibraryScanner.ScanIfChanged(ws, log));
        Assert.False(LibraryScanner.ScanIfChanged(ws, log));
        // A car that is still being copied in is matched again when it's complete.
        t.Write("assettocorsa/content/cars/lotus_72/data.acd");
        Assert.True(LibraryScanner.ScanIfChanged(ws, log));
        t.Write("assettocorsa/content/cars/lotus_72/ui/ui_car.json", """{"name":"Lotus 72","year":1970}""");
        Assert.True(LibraryScanner.ScanIfChanged(ws, log));
        Assert.False(LibraryScanner.ScanIfChanged(ws, log));
        Assert.NotNull(ws.Library.Car("lotus_72")?.Year);
    }

    [Fact]
    public void Downloads_AreGivenOnce_WhenTheyAreFinished()
    {
        using var t = new TestFolder();
        var folder = Path.Combine(t.Root, "dl");
        t.Write("dl/old.zip");
        File.SetLastWriteTime(Path.Combine(folder, "old.zip"), DateTime.Now.AddHours(-1));
        var d = new FinishedDownloads(folder);
        t.Write("dl/a.zip", ""); // Firefox's placeholder
        t.Write("dl/readme.txt");
        Assert.Empty(d.Next());
        Assert.Empty(d.Next());
        t.Write("dl/a.zip", "part");
        Assert.Empty(d.Next());
        t.Write("dl/a.zip", "part and the rest");
        Assert.Empty(d.Next());
        Assert.EndsWith("a.zip", Assert.Single(d.Next()));
        Assert.Empty(d.Next());
        t.Write("dl/a.zip", "another file with the same name");
        Assert.Empty(d.Next());
        Assert.Single(d.Next());
    }

    [Fact]
    public void Tracks_OvalsAndRoadCoursesStayApart()
    {
        using var t = new TestFolder();
        foreach (var (folder, name) in new[] { ("ms_atlanta", "Atlanta Motor Speedway"), ("rt_road_atlanta", "Road Atlanta"), ("acu_interlagos", "Autodromo Jose Carlos Pace"), ("long_beach_street", "Long Beach Street Circuit") })
            t.Write($"assettocorsa/content/tracks/{folder}/ui/ui_track.json", $$"""{"name":"{{name}}"}""");
        ContentLibrary.Invalidate();
        Roster R(string category, string name, string? key = null) => new() { Id = name, Name = name, Category = category, Track = new RosterTrack { Name = name, Key = key } };
        var rules = TrackMatcher.Rules(ContentLibrary.Load(t.Content), new[]
        {
            R("NASCAR", "Atlanta Motor Speedway"), R("GT3", "Road Atlanta"), R("F1", "Autódromo José Carlos Pace", "interlagos"), R("IndyCar", "Texas Motor Speedway"),
        }, new Progress<string>()).ToDictionary(r => r.Match[0], r => r.Folder);
        Assert.Equal("ms_atlanta", rules["Atlanta Motor Speedway"]);
        Assert.Equal("rt_road_atlanta", rules["Road Atlanta"]);
        Assert.Equal("acu_interlagos", rules["Autódromo José Carlos Pace"]);
        Assert.Equal(3, rules.Count);
    }

    [Fact]
    public void Championship_YearComesFromItsOwnFolder_AndTracksMatchByName()
    {
        using var t = new TestFolder();
        t.Write("assettocorsa/content/tracks/talladega/ui/ui_track.json", """{"name":"Talladega Superspeedway"}""");
        ContentLibrary.Invalidate();
        const string champ = """{"name":"Cup","opponents":[{"name":"PLAYER","car":"x"}],"rounds":[{"track":"talladega"}]}""";
        Assert.Null(ChampionshipImporter.Read(t.Write("Backup 2019/champs/a.champ", champ))!.Year);
        var file = t.Write("Backup 2019/Season 2021/a.champ", champ);
        var race = new Roster { Id = "t", Name = "T", Category = "NASCAR", Year = 2021, Track = new RosterTrack { Name = "Talladega Superspeedway", Key = "nascar-track-14" }, Entries = new() { new() { Driver = "A" } } };
        var rule = Assert.Single(ChampionshipImporter.Import(new[] { file }, t.Content, new[] { race }).Catalog.Tracks);
        Assert.Equal("Talladega Superspeedway", Assert.Single(rule.Match));
    }

    [Fact]
    public void EveryRace_IsCheckedQuickly()
    {
        using var t = new TestFolder();
        for (var i = 0; i < 300; i++) t.AddCar($"car_{i}", $"Maker{i % 30} Model {i}", "a", "b", "c");
        AppData.Save(Path.Combine(t.Rosters, "content_catalog.installed.json"), new ContentCatalog
        {
            Cars = Enumerable.Range(0, 600).Select(i => new CarRule { Car = $"Model {i % 300}", CarWords = new() { $"maker{i % 30}", $"{i % 300}" }, YearFrom = 1950 + i % 70, Model = $"car_{i % 300}" }).ToList(),
        });
        var resolver = new ContentResolver(new ResolverOptions { ContentFolder = t.Content, CatalogFolder = t.Rosters });
        var catalog = resolver.LoadCatalog();
        var rosters = Enumerable.Range(0, 300).Select(n => new Roster
        {
            Id = $"r{n}", Name = "R", Category = "GT", Year = 1950 + n % 75,
            Entries = Enumerable.Range(0, 25).Select(i => new RosterEntry { Driver = $"Driver{i} Name{i}", Car = $"Maker{i} Model {i * 7}", Number = $"{i}" }).ToList(),
        }).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var r in rosters) resolver.Resolve(r, catalog);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
    }
}
