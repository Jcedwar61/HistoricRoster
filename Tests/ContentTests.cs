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
