using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace HistoricRosterTests;

/// <summary>Picks, matching, liveries, grids, installer, results and the race database.</summary>
public class CoreTests
{
    private const string Ui = """{"name":"Lotus 49"}""";

    private static Roster Race(string? category, int? year, params RosterEntry[] entries)
        => new() { Id = $"{category}-{year}", Name = "X", Category = category, Year = year, Entries = entries.ToList() };

    private static RosterEntry E(string driver, string? car = null, string? team = null, int? pos = null, int? grid = null, string? number = null, string? cls = null, string? status = null, int? laps = null)
        => new() { Driver = driver, Car = car, Team = team, Position = pos, GridPosition = grid, Number = number, Class = cls, Status = status, Laps = laps };

    private static void AddTrack(TestFolder t, string folder, string name, int pits = 30, string? layout = null)
    {
        t.Write(layout == null ? $"assettocorsa/content/tracks/{folder}/ui/ui_track.json" : $"assettocorsa/content/tracks/{folder}/ui/{layout}/ui_track.json",
            $$"""{"name":"{{name}}","pitboxes":"{{pits}}"}""");
        t.Write($"assettocorsa/content/tracks/{folder}/{(layout == null ? "" : layout + "/")}models.ini");
        ContentLibrary.Invalidate();
    }

    private static Workspace Ws(TestFolder t) => new(t.Content, t.Rosters);

    private static void Catalog(TestFolder t, params CarRule[] cars) => AppData.Save(Path.Combine(t.Rosters, "content_catalog.json"), new ContentCatalog { Cars = cars.ToList() });

    private static RaceSetup Setup(TestFolder t, Roster r, int max = 40, bool standIns = true)
    {
        r.Track ??= new RosterTrack { Name = "Spa", Folder = "spa" };
        if (!Directory.Exists(Path.Combine(t.Content, "tracks", "spa"))) AddTrack(t, "spa", "Spa");
        var ws = Ws(t);
        return RaceSetup.Create(ws.CreateResolver().Resolve(r), max, ws.Library, standIns);
    }

    // ================================================================== your track pick

    [Theory]
    [InlineData("Las Vegas Strip Street Circuit", "vegas", "F1", "Las Vegas Motor Speedway", "nascar-track-42", "NASCAR")]
    [InlineData("Phoenix street circuit", "phoenix", "F1", "Phoenix Raceway", "nascar-track-84", "NASCAR")]
    [InlineData("Detroit Street Circuit", "detroit", "F1", "Detroit Belle Isle street circuit", "detroit belle isle street circuit", "IndyCar")]
    [InlineData("Miami International Autodrome", "miami", "F1", "Bayfront Park Miami", "bayfront park miami", "IndyCar")]
    [InlineData("Nürburgring", "nurburgring", "F1", "Nürburgring Nordschleife", "nordschleife", "GT3")]
    public void YourTrackPick_DoesNotSpreadToAnotherCircuit(string name, string key, string cat, string otherName, string otherKey, string otherCat)
    {
        using var t = new TestFolder();
        AddTrack(t, "my_track", "Mine");
        var ws = Ws(t);
        TrackChoices.Set(ws, new RosterTrack { Name = name, Key = key }, "my_track", null);
        ResolvedTrack? At(string n, string k, string c)
        {
            var r = Race(c, 2024, E("A")); r.Track = new RosterTrack { Name = n, Key = k };
            return ws.CreateResolver().Resolve(r).Track;
        }
        Assert.Equal("my_track", At(name, key, cat)!.Folder);
        Assert.NotEqual("my_track", At(otherName, otherKey, otherCat)!.Folder);
    }

    [Fact]
    public void YourTrackPick_ByTown_DoesNotCatchAnotherCircuit() // "spa" is in "Spain" and "Sparta, Kentucky"
    {
        using var t = new TestFolder();
        AddTrack(t, "my_spa", "Spa");
        var ws = Ws(t);
        TrackChoices.Set(ws, new RosterTrack { Name = "Circuit de Spa-Francorchamps", Key = "spa" }, "my_spa", null);
        string? At(string name, string key, string town)
        {
            var r = Race("IndyCar", 2005, E("A")); r.Track = new RosterTrack { Name = name, Key = key, Locality = town };
            return ws.CreateResolver().Resolve(r).Track!.Folder;
        }
        Assert.Equal("my_spa", At("Circuit de Spa-Francorchamps", "spa-francorchamps", "Stavelot"));
        Assert.Null(At("Kentucky Speedway", "kentucky speedway", "Sparta, Kentucky"));
        Assert.Null(At("Circuit de Barcelona-Catalunya", "catalunya", "Montmeló, Spain"));
    }

    [Fact]
    public void YourTrackPick_ForARoadCourseNamedInItsNameOnly_IsUsed()
    {
        using var t = new TestFolder();
        AddTrack(t, "indy_road", "Indy road");
        var ws = Ws(t);
        var road = new RosterTrack { Name = "Indianapolis Motor Speedway road course", Key = "indianapolis motor speedway" };
        TrackChoices.Set(ws, road, "indy_road", null);
        var r = Race("IndyCar", 2020, E("A")); r.Track = road;
        Assert.True(TrackChoices.Has(ws, road)); // the window says "you picked this"
        Assert.Equal("indy_road", ws.CreateResolver().Resolve(r).Track!.Folder);
    }

    [Fact]
    public void YourTrackPick_SetChangeClear()
    {
        using var t = new TestFolder();
        AddTrack(t, "a", "A"); AddTrack(t, "b", "B", layout: "gp");
        var ws = Ws(t);
        var spa = new RosterTrack { Name = "Spa", Key = "spa-francorchamps" };
        var r = Race("GT3", 2020, E("X")); r.Track = spa;
        TrackChoices.Set(ws, spa, "a", null);
        Assert.Equal("a", ws.CreateResolver().Resolve(r).Track!.Folder);
        TrackChoices.Set(ws, spa, "b", "gp");
        var got = ws.CreateResolver().Resolve(r).Track!;
        Assert.Equal(("b", "gp", true), (got.Folder, got.Layout, got.Installed));
        Assert.True(TrackChoices.Clear(ws, spa));
        Assert.False(TrackChoices.Has(ws, spa));
        Assert.Null(ws.CreateResolver().Resolve(r).Track!.Folder);
    }

    // ================================================================== your car pick

    [Fact]
    public void YourPick_ForAnEntryWithoutCarOrTeam_IsNotForEveryCar()
    {
        using var t = new TestFolder();
        t.AddCar("my_car", "Mine", "s"); t.AddCar("audi", "Audi R8", "s");
        Catalog(t, new CarRule { Car = "Audi R8", Model = "audi" });
        var ws = Ws(t);
        var r = Race("GT3", 2010, E("Nobody Knows"), E("B", "Audi R8", "Phoenix"));
        CarChoices.Set(ws, r, r.Entries[0], "my_car");
        var cars = ws.CreateResolver().Resolve(r).Cars;
        Assert.Equal("audi", cars[1].Model);
    }

    [Theory] // spellings that occur in one season of the database
    [InlineData("Mercedes-AMG GT3", "Mercedes AMG GT3", 2024)]
    [InlineData("Cadillac V-Series.R", "Cadillac V-Series R", 2023)]
    [InlineData("Porsche 718 GT4 RS CS", "Porsche  718 GT4 RS CS", 2025)]
    public void YourPick_IsUsedForTheSameCarSpelledDifferently(string picked, string other, int year)
    {
        using var t = new TestFolder();
        t.AddCar("mine", "Mine", "s");
        var ws = Ws(t);
        var r = Race("GT3", year, E("A", picked), E("B", other));
        CarChoices.Set(ws, r, r.Entries[0], "mine");
        var cars = ws.CreateResolver().Resolve(r).Cars;
        Assert.Equal("mine", cars[0].Model);
        Assert.Equal("mine", cars[1].Model);
    }

    [Fact]
    public void YourPick_ForATeam_IsForThatTeamAndSeriesOnly()
    {
        using var t = new TestFolder();
        t.AddCar("my_car", "Mine", "s");
        var ws = Ws(t);
        var r = Race("F1", 1995, E("A", null, "Lotus"), E("B", null, "Lotus-BRM"));
        CarChoices.Set(ws, r, r.Entries[0], "my_car");
        var cars = ws.CreateResolver().Resolve(r).Cars;
        Assert.Equal(("my_car", "choice"), (cars[0].Model, cars[0].Match));
        Assert.Null(cars[1].Model);
        Assert.Null(ws.CreateResolver().Resolve(Race("IndyCar", 1995, E("A", null, "Lotus"))).Cars[0].Model);
        Assert.Null(ws.CreateResolver().Resolve(Race("F1", 1996, E("A", null, "Lotus"))).Cars[0].Model);
    }

    [Fact]
    public void YourPick_BeatsRosterModelAndChampionship_AndReachesRaceIni()
    {
        using var t = new TestFolder();
        t.AddCar("mine", "Mine", "s1", "s2"); t.AddCar("own", "Own", "x"); t.AddCar("champ", "Champ", "y");
        AppData.Save(Path.Combine(t.Rosters, "content_catalog.champs.json"), new ContentCatalog { Cars = new() { new CarRule { Driver = "Ann", Model = "champ", Skin = "y" } } });
        var ws = Ws(t);
        var ann = E("Ann", "Lotus 49", "Lotus", 1, 1); var bob = E("Bob", "Lotus 49", "Lotus", 2, 2); bob.Model = "own"; bob.Skin = "x";
        var r = Race("F1", 1967, ann, bob);
        CarChoices.Set(ws, r, ann, "mine");
        var s = Setup(t, r);
        var ini = Path.Combine(t.Root, "race.ini");
        RaceIniWriter.Write(s, ini);
        var d = IniDocument.Load(ini);
        Assert.Equal("mine", d.Get("RACE", "MODEL"));
        Assert.Equal("mine", d.Get("CAR_1", "MODEL"));
        Assert.NotEqual("x", d.Get("CAR_1", "SKIN"));
        // Deleted: back to what the rest says, and the pick itself is kept.
        Directory.Delete(Path.Combine(t.Content, "cars", "mine"), true); ContentLibrary.Invalidate();
        var after = ws.CreateResolver().Resolve(r).Cars;
        Assert.Equal(("champ", "own"), (after[0].Model, after[1].Model));
        Assert.Equal("mine", CarChoices.Get(ws, r, ann));
    }

    [Fact]
    public void UnreadablePicks_AreNotOverwritten()
    {
        using var t = new TestFolder();
        var ws = Ws(t);
        File.WriteAllText(TrackChoices.PathIn(ws), "{ broken");
        var r = Race("F1", 1967, E("A", "Lotus 49"));
        Assert.Throws<InvalidOperationException>(() => CarChoices.Set(ws, r, r.Entries[0], "x"));
        Assert.Throws<InvalidOperationException>(() => TrackChoices.Set(ws, new RosterTrack { Name = "Spa" }, "x", null));
        Assert.Equal("{ broken", File.ReadAllText(TrackChoices.PathIn(ws)));
        Assert.Single(ws.CreateResolver().Resolve(r).Cars);
    }

    // ================================================================== automatic matching

    [Fact]
    public void AF1Team_IsNotItsEngineSupplier()
    {
        using var t = new TestFolder();
        t.AddCar("brm", "BRM P83", "s");
        Catalog(t, new CarRule { Category = "F1", YearFrom = 1967, YearTo = 1967, Team = "BRM", Model = "brm" });
        var cars = Ws(t).CreateResolver().Resolve(Race("F1", 1967, E("Jackie Stewart", "BRM P83", "BRM"), E("Jim Clark", "Lotus 43", "Lotus-BRM"))).Cars;
        Assert.Equal("brm", cars[0].Model);
        Assert.Null(cars[1].Model); // "It never substitutes a different car"
    }

    [Fact]
    public void Scan_ACarNamedOnlyByMakeAndSeries_IsNotEveryCarOfTheSeries()
    {
        using var t = new TestFolder();
        t.Write("assettocorsa/content/cars/drf_aston_martin_dtm_2019/ui/ui_car.json", """{"name":"Aston Martin DTM 2019","brand":"Aston Martin","year":2019}""");
        t.Write("assettocorsa/content/cars/drf_aston_martin_dtm_2019/data.acd");
        ContentLibrary.Invalidate();
        var ws = Ws(t);
        LibraryScanner.Scan(ws, new Progress<string>());
        var cars = ws.CreateResolver().Resolve(Race("DTM", 2019, E("Rene Rast", "Audi RS5 Turbo DTM", "Audi Sport Team Rosberg"))).Cars;
        Assert.Null(cars[0].Model);
    }

    // ================================================================== liveries

    [Fact]
    public void CarsWithoutTheirOwnLivery_StillGetOne_AndNotAllTheSame()
    {
        using var t = new TestFolder();
        t.AddCar("cup", "Cup car", "red", "blue", "green");
        Catalog(t, new CarRule { Car = "Chevrolet", Model = "cup" });
        var s = Setup(t, Race("NASCAR", 2021, E("A", "Chevrolet", null, 1, 1), E("B", "Chevrolet", null, 2, 2), E("C", "Chevrolet", null, 3, 3)));
        var ini = Path.Combine(t.Root, "race.ini");
        RaceIniWriter.Write(s, ini);
        var d = IniDocument.Load(ini);
        var skins = Enumerable.Range(0, 3).Select(i => d.Get($"CAR_{i}", "SKIN")).ToList();
        Assert.All(skins, x => Assert.False(string.IsNullOrEmpty(x)));
        Assert.Equal(3, skins.Distinct().Count());
    }

    [Fact]
    public void Livery_ByNumberDriverTeam()
    {
        using var t = new TestFolder();
        t.AddCar("c", "C");
        t.Write("assettocorsa/content/cars/c/skins/a/ui_skin.json", """{"skinname":"a","drivername":"Jenson Button","team":"Brawn GP","number":"22"}""");
        t.Write("assettocorsa/content/cars/c/skins/b/ui_skin.json", """{"skinname":"b","drivername":"Rubens Barrichello","team":"Brawn GP","number":"23"}""");
        ContentLibrary.Invalidate();
        var lib = Ws(t).Library;
        Assert.Equal("b", lib.SkinFor("c", E("Rubens Barrichello", team: "Brawn")));
        Assert.Equal("a", lib.SkinFor("c", E("X Y", number: "22")));
        Assert.Null(lib.OwnSkin("c", E("Z", team: "Brawn GP", number: "99")));
    }

    // ================================================================== the grid

    [Fact]
    public void ThoseWhoNeverStarted_AreNotOnTheGrid()
    {
        using var t = new TestFolder();
        t.AddCar("c", "C", "s"); Catalog(t, new CarRule { Car = "Lotus", Model = "c" });
        var s = Setup(t, Race("F1", 1963, E("A", "Lotus", null, 1, 1, laps: 100), E("B", "Lotus", null, 2, 2, laps: 99),
            E("C", "Lotus", status: "Did not qualify"), E("D", "Lotus", status: "Withdrew"), E("F", "Lotus", status: "DNS")));
        Assert.Equal(new[] { "A", "B" }, s.Grid.Select(g => g.Driver));
    }

    [Fact]
    public void ASharedCar_IsOneCar() // 1950 British GP: Rolt and Walker, one ERA, car 9
    {
        using var t = new TestFolder();
        t.AddCar("c", "C", "s"); Catalog(t, new CarRule { Car = "ERA", Model = "c" });
        var s = Setup(t, Race("F1", 1950, E("Bob Gerard", "ERA", "ERA", 6, 9, "12"), E("Tony Rolt", "ERA", "ERA", null, 10, "9"), E("Peter Walker", "ERA", "ERA", null, 10, "9"), E("Cuth Harrison", "ERA", "ERA", 7, 11, "11")));
        Assert.Equal(3, s.Grid.Count);
    }

    [Fact]
    public void Create_FullField_MaxCars_AndSafetyCarLast()
    {
        using var t = new TestFolder();
        t.AddCar("c", "C", "s"); t.AddCar("ferrari_458_s3", "458", "safety");
        Catalog(t, new CarRule { Car = "Lotus", Model = "c" });
        t.Write("assettocorsa/dwrite.dll"); Directory.CreateDirectory(Path.Combine(t.Root, "assettocorsa", "extension"));
        var r = Race("F1", 1970, Enumerable.Range(1, 6).Select(i => E("D" + i, "Lotus", null, 7 - i, i, laps: 50)).ToArray());
        var s = Setup(t, r, max: 5);
        Assert.Equal(5, s.Grid.Count); Assert.Single(s.LeftOut);
        s.SetPlayer(s.Grid[3]); s.PlayerName = "Me"; s.ApplySkill();
        var apps = CompanionApps.Detect(Path.Combine(t.Root, "assettocorsa"));
        Assert.NotNull(apps.TryAddSafetyCar(s, 5));
        Assert.Null(apps.TryAddSafetyCar(s, 6));
        s.Weekend = RaceWeekend.PracticeQualifyingAndRace;
        var ini = t.Write("race.ini", "[CAR_0]\nDRIVER_NAME=Old\nNATIONALITY=GBR\n[CAR_9]\nMODEL=x\n[MINE]\nA=1\n[SESSION_4]\nTYPE=3\n");
        RaceIniWriter.Write(s, ini);
        var d = IniDocument.Load(ini);
        Assert.Equal(("6", "5", "4"), (d.Get("RACE", "CARS"), d.Get("HISTORIC_ROSTER", "SAFETY_CAR"), d.Get("SESSION_2", "STARTING_POSITION")));
        Assert.Equal(("Me", "GBR", "-"), (d.Get("CAR_0", "DRIVER_NAME"), d.Get("CAR_0", "NATIONALITY"), d.Get("CAR_0", "MODEL")));
        Assert.Equal(new[] { "D1", "D2", "D3", "D5", "Safety Car" }, Enumerable.Range(1, 5).Select(i => d.Get($"CAR_{i}", "DRIVER_NAME")));
        Assert.Null(d.Get("CAR_9", "MODEL")); Assert.Null(d.Get("SESSION_4", "TYPE")); Assert.Equal("1", d.Get("MINE", "A"));
        Assert.Equal("50", d.Get("RACE", "RACE_LAPS"));
    }

    [Fact]
    public void Skill_BestToWorst_PerClass()
    {
        using var t = new TestFolder();
        t.AddCar("c", "C", "s"); Catalog(t, new CarRule { Car = "Car", Model = "c" });
        var s = Setup(t, Race("LMP1", 2015, E("P1", "Car", null, 1, 1, cls: "LMP1"), E("P2", "Car", null, 2, 2, cls: "LMP1"), E("G1", "Car", null, 3, 3, cls: "GTE"), E("G2", "Car", null, 4, 4, cls: "GTE")));
        s.AiLevel = 95; s.SkillSpread = 6; s.ApplySkill();
        Assert.Equal(new[] { 95d, 89, 95, 89 }, s.Grid.Select(s.LevelOf));
        s.RealSkill = false; s.ApplySkill();
        Assert.All(s.Grid, g => Assert.Equal(95, s.LevelOf(g)));
    }

    [Fact]
    public void StandIn_IsOfTheClass_AndNearestYear()
    {
        using var t = new TestFolder();
        void Car(string f, string cls, int year) { t.Write($"assettocorsa/content/cars/{f}/ui/ui_car.json", $$"""{"name":"{{f}}","brand":"","year":{{year}},"tags":["{{cls}}"],"class":"race"}"""); t.Write($"assettocorsa/content/cars/{f}/data.acd"); t.Write($"assettocorsa/content/cars/{f}/skins/s/preview.jpg"); }
        Car("f1_1990", "F1", 1990); Car("f1_2015", "F1", 2015); Car("gt3_2015", "GT3", 2015);
        ContentLibrary.Invalidate();
        var s = Setup(t, Race("F1", 1991, E("A", "Jordan 191", "Jordan", 1, 1)));
        Assert.Equal("f1_1990", Assert.Single(s.Grid).Car.Model);
        Assert.Throws<InvalidOperationException>(() => Setup(t, Race("F1", 1991, E("A", "Jordan 191", "Jordan", 1, 1)), standIns: false));
    }

    [Theory]
    [InlineData(100, 25, 25)] [InlineData(3, 25, 1)] [InlineData(null, 50, null)]
    public void LapsFor_Share(int? real, int pct, int? expected)
    {
        var r = Race("F1", 2000, E("A", pos: 1, laps: real), E("B", pos: 2, laps: 1));
        var laps = RaceSetup.LapsFor(r, pct);
        Assert.True(laps >= 1); if (expected != null) Assert.Equal(expected, laps);
    }

    // ================================================================== installer

    [Fact]
    public void AnEmptyCarFolder_DoesNotBlockTheInstall() // HasCar: "an empty one (left by a failed install or a removed mod) isn't" installed
    {
        using var t = new TestFolder();
        Directory.CreateDirectory(Path.Combine(t.Content, "cars", "lotus_49"));
        Assert.False(ContentLibrary.HasCar(t.Content, "lotus_49"));
        var r = ArchiveInstaller.Install(t.Zip("l.zip", ("lotus_49/ui/ui_car.json", Ui), ("lotus_49/data.acd", "d"), ("lotus_49/skins/clark/preview.jpg", "p")), new[] { t.Content }, false);
        Assert.Equal("lotus_49", Assert.Single(r.Cars));
        Assert.True(ContentLibrary.HasCar(t.Content, "lotus_49"));
    }

    [Fact]
    public void AFolderWithOnlyLiveries_DoesNotBlockTheCar()
    {
        using var t = new TestFolder();
        t.Write("assettocorsa/content/cars/lotus_49/skins/mine/ui_skin.json", "{}"); // a livery pack unpacked before the car
        var r = ArchiveInstaller.Install(t.Zip("l.zip", ("lotus_49/ui/ui_car.json", Ui), ("lotus_49/data.acd", "d")), new[] { t.Content }, false);
        Assert.Single(r.Cars);
        Assert.True(File.Exists(Path.Combine(t.Content, "cars", "lotus_49", "skins", "mine", "ui_skin.json"))); // and yours stays
    }

    [Fact]
    public void AnEmptyTrackFolder_IsNotInstalled_AndDoesNotBlock()
    {
        using var t = new TestFolder();
        Directory.CreateDirectory(Path.Combine(t.Content, "tracks", "spa"));
        Assert.False(new WantedItem("track", "spa", null, "Spa", "http://x").IsInstalled(t.Content));
        var r = ArchiveInstaller.Install(t.Zip("s.zip", ("spa/ui/ui_track.json", "{}"), ("spa/spa.kn5", "k")), new[] { t.Content }, false);
        Assert.Single(r.Tracks);
    }

    [Fact]
    public void Overwrite_LosesNoLiveryOfYours_IsNotPromised_ButHappens()
    {
        using var t = new TestFolder();
        t.AddCar("lotus_49", "Mine", "my_own_livery");
        ArchiveInstaller.Install(t.Zip("l.zip", ("lotus_49/ui/ui_car.json", Ui), ("lotus_49/data.acd", "d"), ("lotus_49/skins/clark/preview.jpg", "p")), new[] { t.Content }, true);
        Assert.False(Directory.Exists(Path.Combine(t.Content, "cars", "lotus_49", "skins", "my_own_livery"))); // documents today's behaviour
    }

    [Fact]
    public void SevenZip_Track_LiveryPacks_TwoTargets()
    {
        const string exe = @"C:\Program Files\7-Zip\7z.exe";
        using var t = new TestFolder();
        t.AddCar("lotus_49", "Lotus", "a");
        var second = Path.Combine(t.Root, "server"); Directory.CreateDirectory(Path.Combine(second, "cars"));
        Assert.Equal("lotus_49/hill", Assert.Single(ArchiveInstaller.Install(t.Zip("p.zip", ("hill/ui_skin.json", "{}")), new[] { t.Content }, false, "lotus_49").Skins!));
        Assert.Contains("isn't installed", Assert.Single(ArchiveInstaller.Install(t.Zip("q.zip", ("cars/nope/skins/hill/ui_skin.json", "{}")), new[] { t.Content }, false).Skipped));
        Assert.NotNull(ArchiveInstaller.Install(t.Zip("n.zip", ("readme.txt", "x")), new[] { t.Content }, false).Error);
        if (!File.Exists(exe)) return;
        t.Write("src/spa/ui/gp/ui_track.json", "{}"); t.Write("src/spa/models_gp.ini"); t.Write("src/spa/gp/x");
        var arc = Path.Combine(t.Root, "spa.7z");
        Process.Start(new ProcessStartInfo(exe, $"a \"{arc}\" \"{Path.Combine(t.Root, "src", "spa")}\" -bso0 -bsp0") { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
        var r = ArchiveInstaller.Install(arc, new[] { t.Content, second }, false);
        Assert.Null(r.Error); Assert.Equal("spa", Assert.Single(r.Tracks));
        Assert.True(File.Exists(Path.Combine(second, "tracks", "spa", "models_gp.ini")));
    }

    [Fact]
    public async Task Get_DirectLink_IsDownloadedAndInstalled()
    {
        using var t = new TestFolder();
        var zip = File.ReadAllBytes(t.Zip("lotus_49.zip", ("ui/ui_car.json", Ui), ("data.acd", "d")));
        using var web = new HttpListener(); web.Prefixes.Add("http://localhost:18765/"); web.Start();
        var serve = Task.Run(async () =>
        {
            var c = await web.GetContextAsync(); c.Response.ContentType = "application/zip"; await c.Response.OutputStream.WriteAsync(zip); c.Response.Close();
        });
        var log = new List<string>();
        var left = await ContentGetter.GetAsync(new() { new("car", "lotus_49", null, "Lotus 49", "http://localhost:18765/lotus_49.zip") }, t.Content,
            new GetOptions { OpenBrowser = false, DownloadsFolder = t.Root }, new Sync(log));
        await serve;
        Assert.Equal(0, left);
        Assert.True(ContentLibrary.HasCar(t.Content, "lotus_49"), string.Join("\n", log));
    }

    private sealed class Sync(List<string> l) : IProgress<string> { public void Report(string value) => l.Add(value); }

    // ================================================================== championships

    [Theory]
    [InlineData("FAlonso", "Alonso")] [InlineData("Michael  Schumacher", "Michael Schumacher")] [InlineData("PLAYER", null)]
    public void DriverKey_AsDocumented(string name, string? key) => Assert.Equal(key, ChampionshipImporter.DriverKey(name));

    [Fact]
    public void DriverKey_KeepsAccents() // "KRäikkönen" gave "nen", which is also in "Kovalainen"
        => Assert.Equal("Räikkönen", ChampionshipImporter.DriverKey("KRäikkönen"));

    [Fact]
    public void DriverKey_KeepsMichaelAndRalfApart()
    {
        using var t = new TestFolder();
        t.AddCar("ferrari", "Ferrari", "1"); t.AddCar("williams", "Williams", "5");
        var champ = t.Write("champs/F1 2002.champ", """
            {"name":"F1 2002","rounds":[],"opponents":[{"name":"PLAYER","car":"ferrari","skin":"1"},{"name":"MSchumacher","car":"ferrari","skin":"1"},{"name":"RSchumacher","car":"williams","skin":"5"}]}
            """);
        var r = Race("F1", 2002, E("Michael Schumacher", "Ferrari F2002", "Ferrari"), E("Ralf Schumacher", "Williams FW24", "Williams"));
        r.Category = null;
        AppData.Save(Path.Combine(t.Rosters, "content_catalog.champs.json"), ChampionshipImporter.Import(new[] { champ }, t.Content, new[] { r }).Catalog);
        var cars = Ws(t).CreateResolver().Resolve(r).Cars;
        Assert.Equal(("ferrari", "williams"), (cars[0].Model, cars[1].Model));
    }

    [Fact]
    public void Championship_SeatsAndTracks()
    {
        using var t = new TestFolder();
        t.AddCar("brawn", "Brawn", "22"); AddTrack(t, "monza", "Monza"); AddTrack(t, "ks_barcelona", "Barcelona", layout: "layout_gp");
        var champ = t.Write("champs/F1 2009.champ", """
            {"name":"F1 2009","rounds":[{"track":"monza"},{"track":"ks_barcelona-layout_gp"},{"track":"nothere"}],"opponents":[{"name":"JButton","car":"brawn","skin":"22"}]}
            """);
        Roster At(string id, string n, string k) { var r = Race(null, 2009, E("Jenson Button", null, "Brawn")); r.Id = id; r.Track = new RosterTrack { Name = n, Key = k }; return r; }
        var races = new[] { At("a", "Autodromo Nazionale di Monza", "monza"), At("b", "Circuit de Barcelona-Catalunya", "catalunya") };
        var (cat, rep) = ChampionshipImporter.Import(new[] { champ, t.Write("champs/bad.champ", "{") }, t.Content, races);
        Assert.Equal((1, 1, 2), (rep[0].SeatRules, rep[0].DriversFound, rep[0].TrackRules));
        AppData.Save(Path.Combine(t.Rosters, "content_catalog.champs.json"), cat);
        var c = Ws(t).CreateResolver().Resolve(races[1]);
        Assert.Equal(("ks_barcelona", "layout_gp", "brawn", "22"), (c.Track!.Folder, c.Track.Layout, c.Cars[0].Model, c.Cars[0].Skin));
        Assert.Contains(rep, r => r.Notes.Any(n => n.StartsWith("Unreadable")));
    }

    // ================================================================== results

    private static RaceComparison? Compare(TestFolder t, Roster r, LastRace last, string json)
    {
        var old = Environment.GetEnvironmentVariable("HISTORICROSTER_RACE_OUT");
        Environment.SetEnvironmentVariable("HISTORICROSTER_RACE_OUT", t.Write("race_out.json", json));
        try { return RaceOutReader.Compare(last, r, true); }
        finally { Environment.SetEnvironmentVariable("HISTORICROSTER_RACE_OUT", old); }
    }

    private static string Out(string track, string[] names, int[] order) => JsonSerializer.Serialize(new
    { track, players = names.Select(n => new { name = n, car = "c" }), sessions = new[] { new { type = 3, raceResult = order } } });

    [Fact]
    public void Result_OrderDeltaAndPlayer()
    {
        using var t = new TestFolder();
        var r = Race("F1", 2009, E("A", pos: 1, grid: 2), E("B", pos: 2, grid: 1), E("C", pos: 3, grid: 3));
        var last = new LastRace { TrackFolder = "spa", PlayerSeat = "C", WrittenUtc = DateTime.UtcNow.AddMinutes(-5) };
        var c = Compare(t, r, last, Out("spa-gp", new[] { "Me", "A", "B" }, new[] { 0, 2, 1 }))!;
        Assert.Equal(new[] { "C", "B", "A" }, c.Order);
        Assert.Equal(2, c.Player!.Delta);
        Assert.Null(Compare(t, r, last, Out("monza", new[] { "Me", "A", "B" }, new[] { 0, 2, 1 })));
        Assert.Null(Compare(t, r, last, Out("spa", new[] { "Me", "X", "Y" }, new[] { 0, 2, 1 })));
        last.WrittenUtc = DateTime.UtcNow.AddMinutes(5);
        Assert.Null(Compare(t, r, last, Out("spa", new[] { "Me", "A", "B" }, new[] { 0, 2, 1 })));
    }

    [Fact]
    public void RealClassPosition_CountsCarsThatWereLeftOut() // "Real finishing position within the class"
    {
        using var t = new TestFolder();
        var r = Race("LMP1", 2015, E("P1", pos: 1, cls: "LMP1"), E("P2", pos: 2, cls: "LMP1"), E("G1", pos: 3, cls: "GTE"), E("G2", pos: 4, cls: "GTE"), E("G3", pos: 5, cls: "GTE"));
        var last = new LastRace { PlayerSeat = "G3", WrittenUtc = DateTime.UtcNow.AddMinutes(-5) };
        // G1 and G2 weren't in the race (their cars aren't installed / no room): G3 was really 3rd in GTE.
        var c = Compare(t, r, last, Out("", new[] { "Me", "P1", "P2" }, new[] { 1, 2, 0 }))!;
        Assert.Equal(3, c.Player!.RealClassPosition);
    }

    // ================================================================== seasons

    [Fact]
    public void Season_StatesStandingsAndSharedPoints()
    {
        Roster R(string id, string date, params RosterEntry[] e) { var r = Race("F1", 1956, e); r.Id = id; r.Date = date; r.Series = "F1"; r.Track = new RosterTrack { Name = id }; return r; }
        var all = new[] { R("b", "1956-02-01", E("X", pos: 1), E("Y", pos: 2)), R("a", "1956-01-01", E("X", pos: 1), E("Z", pos: 1), E("Y", pos: 2)), R("c", "1956-03-01", E("X", pos: 1)) };
        var rounds = Seasons.Rounds(all, Seasons.KeyOf(all[0]));
        Assert.Equal(new[] { "a", "b", "c" }, rounds.Select(r => r.Id));
        var s = new SeasonState { Driver = "Y", JoinedRosterId = "b", Results = { ["b"] = new() { "Y", "X" } } };
        Assert.Equal(new[] { RoundState.Real, RoundState.Raced, RoundState.Next }, Seasons.RoundStates(rounds, s).Select(x => x.State));
        var st = Seasons.Standings(rounds, s);
        Assert.Equal(("Y", 14d), (st[0].Driver, st[0].Points)); // 6 + 8
        Assert.Equal(10, st.Single(x => x.Driver == "X").Points); // half of 8, and 6
    }

    [Fact]
    public void ASeasonsRounds_WithOnlyAYear_DontComeFirst()
    {
        Roster R(string id, string date) { var r = Race("IndyCar", 2021, E("X", pos: 1)); r.Id = id; r.Date = date; r.Track = new RosterTrack { Name = id }; return r; }
        var all = new[] { R("alabama", "2021-04-18"), R("st-petersburg", "2021-04-25"), R("honda-200", "2021") };
        Assert.Equal("alabama", Seasons.Rounds(all, Seasons.KeyOf(all[0]))[0].Id);
    }

    [Fact]
    public void ExhibitionRaces_GiveNoChampionshipPoints() // the Clash and the All-Star Race aren't points races
    {
        Roster R(string name, string date) { var r = Race("NASCAR", 2024, E("Denny Hamlin", pos: 1), E("Kyle Larson", pos: 2)); r.Id = RosterIds.Slugify("nascar-" + name); r.Name = name; r.Date = date; r.Source = name; return r; }
        var rounds = new List<Roster> { R("2024 Busch Light Clash at The Coliseum", "2024-02-03"), R("2024 Daytona 500", "2024-02-19") };
        var st = Seasons.Standings(rounds, new SeasonState { Driver = "X", JoinedRosterId = "nascar-2024-daytona-500" });
        Assert.Empty(st);
    }

    // ================================================================== Wikipedia

    private static string Table(string head, params string[] rows)
        => "<table class=\"wikitable\"><tr>" + string.Concat(head.Split('|').Select(h => $"<th>{h}</th>")) + "</tr>"
           + string.Concat(rows.Select(r => "<tr>" + string.Concat(r.Split('|').Select(c => $"<td>{c}</td>")) + "</tr>")) + "</table>";

    [Fact]
    public void Wiki_AnArticleWithItsQualifyingRaces_IsOneRace() // 2001 Daytona 500: the Twin 125s have tables of their own
    {
        var html = Table("Pos|Grid|No.|Driver|Team|Laps", "1|1|40|Sterling Marlin|Ganassi|50", "2|2|24|Jeff Gordon|Hendrick|50")
                   + Table("Pos|Grid|No.|Driver|Team|Laps", "1|19|15|Michael Waltrip|DEI|200", "2|6|8|Dale Earnhardt Jr.|DEI|200", "3|2|40|Sterling Marlin|Ganassi|200");
        var e = WikipediaImporter.ParseResults(html, 2001);
        Assert.Equal("Michael Waltrip", Assert.Single(e, x => x.Position == 1).Driver);
        Assert.Equal(e.Count, e.Select(x => x.Driver).Distinct().Count());
    }

    [Fact]
    public void Wiki_FinishersAndRetirements_AreOneRace_AndDoubleHeadersTwo()
    {
        const string h = "Pos|Grid|No.|Driver|Team|Laps";
        var one = Table(h, "1|1|1|A|T|50") + Table(h, "Ret|2|2|B|T|10");
        var two = Table(h, "1|1|1|A|T|50") + Table(h, "1|2|2|B|T|50");
        Assert.Equal(2, Assert.Single(WikipediaImporter.ParseRaces(one, null)).Count);
        Assert.Equal(2, WikipediaImporter.ParseRaces(two, null).Count);
    }

    [Theory]
    [InlineData("June 13–14, 2015", 2015, DayOfWeek.Saturday, "2015-06-13")]
    [InlineData("from 10 to 14 June 2015", 2015, DayOfWeek.Saturday, "2015-06-13")]
    [InlineData("29 July – 1 August 2021", 2021, DayOfWeek.Saturday, "2021-07-31")]
    [InlineData("February 15, 2004", 2004, null, "2004-02-15")]
    [InlineData("February 30, 2004", 2004, null, null)]
    [InlineData("nothing", 2004, null, null)]
    public void Wiki_Dates(string text, int year, DayOfWeek? day, string? expected) => Assert.Equal(expected, WikipediaImporter.DateFromText(text, year, day));

    [Theory]
    [InlineData("{{Use mdy dates|date=May 2020}}\n{{Infobox race report|flag=X|title=2026 Perth|date=31 July - 2 August|location=[[A, B]]|weather={{convert|24|C}}}}", 2026, "2026-08-02")]
    [InlineData("{{Infobox\n| Date = {{Start date|2026|8|2}}\n}}", 2026, "2026-08-02")]
    [InlineData("{{x\nDate          = November 7|\n}}", 2004, "2004-11-07")]
    [InlineData("The '''2026 Perth''' was held from Friday 31 July to Sunday 2 August 2026.<ref>{{cite|date=May 1, 2026}}</ref>", 2026, "2026-08-02")]
    public void Wiki_InfoboxOnOneLine_GivesItsDate(string wikitext, int year, string expected) => Assert.Equal(expected, WikipediaImporter.WikitextDate(wikitext, year, null, 0));

    [Fact]
    public void Downloads_AreMatchedToTheMissingCarsByName()
    {
        using var t = new TestFolder();
        WantedItem Car(string label, string? folder = null) => new("car", folder, null, label, "https://example.com");
        var wanted = new List<WantedItem> { Car("Lotus 78"), Car("Lotus 79"), Car("Ferrari 312 T3 (1978)"), Car("Brabham BT46", "bt46") };
        string? Of(string folder, List<WantedItem>? left = null, string archive = "download") => ContentGetter.WantedOf("car", folder, archive, t.Content, left ?? wanted)?.Label;
        Assert.Equal("Lotus 79", Of("lotus_79"));
        Assert.Equal("Ferrari 312 T3 (1978)", Of("f312", archive: "Ferrari 312 T3 1978 v1.2"));
        Assert.Null(Of("mclaren_m23"));
        Assert.Null(Of("bt46")); // counted by its folder
        Assert.Equal("Lotus 78", Of("some_other_name", new() { wanted[0] }));
    }

    [Fact]
    public void AiKeyFromTheEnvironment_IsNotSaved()
    {
        const string v = "DEEPSEEK_API_KEY"; var before = Environment.GetEnvironmentVariable(v);
        try
        {
            Environment.SetEnvironmentVariable(v, "first");
            var s = new HistoricRosterPlugin.Ai.AiSettings();
            s.Set(HistoricRosterPlugin.Ai.AiProvider.DeepSeek, s.DeepSeekKey, null, null);
            Environment.SetEnvironmentVariable(v, "second");
            Assert.Equal("second", s.DeepSeekKey);
            s.Set(HistoricRosterPlugin.Ai.AiProvider.DeepSeek, "mine", null, null);
            Assert.Equal("mine", s.DeepSeekKey);
        }
        finally { Environment.SetEnvironmentVariable(v, before); }
    }

    [Theory]
    [InlineData("4–6 May 2017", 1, 1, "2017-05-06")] [InlineData("October 25–27, 2002", 1, 1, "2002-10-27")] [InlineData("31 October – 2 November 2014", 1, 1, "2014-11-02")] [InlineData("October 31 – November 2, 2014", 1, 2, "2014-11-01")]
    [InlineData("17–20 March 2005", 1, 2, "2005-03-19")] [InlineData("17–20 March 2005", 2, 2, "2005-03-20")] [InlineData("17–20 March 2005", 1, 3, "2005-03-19")] [InlineData("17–20 March 2005", 2, 3, "2005-03-20")] [InlineData("July 8, 2018", 1, 2, "2018-07-08")]
    public void Wiki_RaceWeekend_GivesTheRaceDay_NotPractice(string text, int race, int races, string expected)
        => Assert.Equal(expected, WikipediaImporter.DateFromText(text, int.Parse(expected[..4]), null, WikiSeasonImporter.DaysBeforeEnd(race, races)));

    // ================================================================== Content Manager, ini

    [Fact]
    public void CmPresets_OfTwoRacesWithOneName_AreBothKept() // two "2018 Alsco 300"s: Charlotte and Kentucky
    {
        using var t = new TestFolder();
        t.AddCar("c", "C", "s"); Catalog(t, new CarRule { Car = "Car", Model = "c" });
        var a = Race("NASCAR", 2018, E("A", "Car", null, 1, 1)); a.Name = "2018 Alsco 300"; a.Id = "charlotte"; a.Date = "2018-05-26"; a.Track = new() { Name = "Spa", Folder = "spa" };
        var b = Race("NASCAR", 2018, E("B", "Car", null, 1, 1)); b.Name = "2018 Alsco 300"; b.Id = "kentucky"; b.Date = "2018-07-13"; b.Track = new() { Name = "Spa", Folder = "spa" };
        var p1 = CmPresetWriter.Write(Setup(t, a), Path.Combine(t.Root, "p"), a.Name).QuickDrivePreset;
        var p2 = CmPresetWriter.Write(Setup(t, b), Path.Combine(t.Root, "p"), b.Name).QuickDrivePreset;
        Assert.NotEqual(p1, p2);
    }

    [Fact]
    public void Ini_KeepsWhatItDoesntKnow()
    {
        using var t = new TestFolder();
        var f = t.Write("a.ini", "; c\n[A]\nX=1=2\nY=\n[b]\nZ=é\n");
        var d = IniDocument.Load(f);
        d.Set("B", "z2", "3"); d.Set("a", "x", "9"); d.Remove("A", "none"); d.Save(f);
        d = IniDocument.Load(f);
        Assert.Equal(("9", "", "é", "3"), (d.Get("A", "X"), d.Get("A", "Y"), d.Get("B", "Z"), d.Get("b", "Z2")));
        Assert.Null(d.Get("A", "none"));
    }

    [Fact]
    public void Night_Rain_Date_Place()
    {
        using var t = new TestFolder();
        t.AddCar("c", "C", "s"); Catalog(t, new CarRule { Car = "Car", Model = "c" });
        var r = Race("F1", 2008, E("A", "Car", null, 1, 1)); r.Date = "2008-09-28";
        var s = Setup(t, r);
        RealRaceTime.ApplyPlace(s, null);
        s.TimeOfDay = new TimeSpan(20, 0, 0); s.WeatherFxType = 7; s.TimeZone = "Asia/Singapore"; s.Latitude = 1.29; s.Longitude = 103.86;
        var ini = t.Write("race.ini", "[LIGHTING]\n__TRACK_GEOTAG_LAT=50\n__CM_WEATHER_CONTROLLER=sol\n");
        RaceIniWriter.Write(s, ini);
        var d = IniDocument.Load(ini);
        Assert.Equal(("80", "112", "1.29", "28800", "0", "7", "sol"), (d.Get("LIGHTING", "SUN_ANGLE"), d.Get("LIGHTING", "__CM_UNCLAMPED_SUN_ANGLE"), d.Get("LIGHTING", "__TRACK_GEOTAG_LAT"),
            d.Get("LIGHTING", "__TRACK_TIMEZONE_OFFSET"), d.Get("LIGHTING", "__TRACK_TIMEZONE_DTS"), d.Get("LIGHTING", "__CM_WEATHER_TYPE"), d.Get("LIGHTING", "__CM_WEATHER_CONTROLLER")));
        Assert.Equal(new DateTimeOffset(2008, 9, 28, 20, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds().ToString(), d.Get("LIGHTING", "__CM_DATE"));
    }

    [Fact]
    public void Downloads_FinishedOnce()
    {
        using var t = new TestFolder();
        var dl = Path.Combine(t.Root, "dl"); Directory.CreateDirectory(dl);
        var f = new FinishedDownloads(dl);
        t.Write("dl/a.zip", "1"); t.Write("dl/b.txt"); t.Write("dl/c.7z", "");
        Assert.Empty(f.Next()); Assert.Single(f.Next()); Assert.Empty(f.Next());
    }

    // ================================================================== the race database

    private static RosterDatabase Reloaded(TestFolder t, params Roster[] rosters)
    {
        var path = Path.Combine(t.Root, "db.json");
        new RosterDatabase { Rosters = rosters.ToList() }.Save(path);
        return RosterDatabase.Load(path);
    }

    [Fact]
    public void Database_QualifyingRaces_NamelessAndDoubledDrivers_AreTakenOut()
    {
        using var t = new TestFolder();
        var duel = Enumerable.Range(1, 5).Select(i => E("Q" + i, pos: i, number: "" + i, laps: 64));
        var race = Enumerable.Range(1, 5).Select(i => E(i == 5 ? "Q5" : "R" + i, pos: i, number: i == 5 ? "5" : "9" + i, laps: 203));
        var r = Race("NASCAR", 2015, duel.Concat(race).Append(E("")).ToArray());
        var twice = Race("NASCAR", 2020, E("A", pos: 1, number: "1", laps: 10), E("B", number: "2", laps: 0), E("B", pos: 2, number: "2", laps: 9)); twice.Id = "twice";
        var shared = Race("F1", 1957, E("Tony Brooks", pos: 1, number: "20", laps: 90), E("Stirling Moss", pos: 1, number: "20", laps: 90)); shared.Id = "shared";
        var db = Reloaded(t, r, twice, shared);
        Assert.Equal(new[] { "R1", "R2", "R3", "R4", "Q5" }, db.Rosters.Single(x => x.Year == 2015).Entries.Select(e => e.Driver));
        Assert.Equal(new int?[] { 10, 9 }, db.Rosters.Single(x => x.Id == "twice").Entries.Select(e => e.Laps));
        Assert.Equal(2, db.Rosters.Single(x => x.Id == "shared").Entries.Count); // two real winners of one car
    }

    [Fact]
    public void Database_ARaceStoredTwice_StaysOnce_ButDoubleHeadersBothStay()
    {
        using var t = new TestFolder();
        Roster R(string id, string name, string cat, string source, int laps)
        {
            var r = Race(cat, 2023, E("A", pos: 1, laps: laps), E("B", pos: 2, laps: laps));
            (r.Id, r.Name, r.Date, r.Source) = (id, name, "2023-11-05", source);
            return r;
        }
        var ids = Reloaded(t,
            R("f1-2023-20-s-o-paulo-grand-prix", "2023 São Paulo Grand Prix", "F1", "a", 71), R("f1-2023-20-sao-paulo-grand-prix", "2023 São Paulo Grand Prix", "F1", "a", 71),
            R("indycar-2023-x-race-1", "2023 X (Race 1)", "IndyCar", "b", 4), R("indycar-2023-x-race-2", "2023 X (Race 2)", "IndyCar", "b", 166),
            // This one really was stopped after four laps.
            R("supercars-2023-t-race-1", "2023 T (Race 1)", "Supercars", "c", 4), R("supercars-2023-t-race-2", "2023 T (Race 2)", "Supercars", "c", 76)).Rosters;
        Assert.Equal(new[] { "f1-2023-20-sao-paulo-grand-prix", "indycar-2023-x-race-2", "supercars-2023-t-race-1", "supercars-2023-t-race-2" }, ids.Select(r => r.Id).Order(StringComparer.Ordinal));
        Assert.Equal("2023 X", ids.Single(r => r.Category == "IndyCar").Name);
    }

    [Theory]
    [InlineData("Dale Jarrett (W)", "Dale Jarrett")] [InlineData("Johnny Benson Jr. (R)", "Johnny Benson Jr.")] [InlineData("Paul Tracy (CAN)", "Paul Tracy")] [InlineData("Trevor Bayne (i)", "Trevor Bayne")]
    [InlineData("Thomas Kiefer (DEU) / Smudo (DEU)", "Thomas Kiefer / Smudo")] [InlineData("Glenn Seton / Owen Kelly*", "Glenn Seton / Owen Kelly")] [InlineData("Dieter Schornstein / \"John Winter\" (Louis Krages)", "Dieter Schornstein / \"John Winter\" (Louis Krages)")]
    public void DriverNames_HaveNoTableMarks(string stored, string name)
    {
        using var t = new TestFolder();
        Assert.Equal(name, Reloaded(t, Race("NASCAR", 1996, E(stored, number: "1"))).Rosters[0].Entries[0].Driver);
    }

    [Fact]
    public void AnEmptyTrackFolder_IsNotInstalled()
    {
        using var t = new TestFolder();
        Directory.CreateDirectory(Path.Combine(t.Content, "tracks", "spa"));
        var r = Race("F1", 2000, E("A")); r.Track = new RosterTrack { Name = "Spa", Folder = "spa" };
        Assert.False(Ws(t).CreateResolver().Resolve(r).Track!.Installed);
        AddTrack(t, "spa", "Spa");
        Assert.True(Ws(t).CreateResolver().Resolve(r).Track!.Installed);
    }

    [Theory]
    [InlineData("Räikkönen", "raikkonen")] [InlineData("Nürburgring", "nurburgring")] [InlineData("São Paulo", "sao paulo")] [InlineData("Škoda Ž", "skoda z")]
    public void Accents_AreIgnored(string text, string plain) => Assert.Equal(plain, TextFold.Fold(text));

    [Theory]
    [InlineData("Reynard 02I", "Lola B02/00", true)] [InlineData("Audi RS5 Turbo DTM", "Aston Martin DTM 2019", true)] [InlineData("Sauber C9", "Mercedes-Benz C9 1989", false)]
    [InlineData("Honda NSX GT3", "Acura NSX GT3 EVO22", false)] [InlineData("McLaren-Mercedes MP4-20", "McLaren MP4-20", false)] [InlineData("Audi R8", "Formula mod", false)]
    public void Makes_Differ(string real, string mod, bool differ) => Assert.Equal(differ, CarMakes.Differ(real, mod));

    [Fact]
    public void ATeamsRule_IsNotForAnotherMakesCar_ButAChosenCarIs()
    {
        using var t = new TestFolder();
        t.AddCar("lola", "Lola B02/00", "s");
        Catalog(t, new CarRule { Team = "Walker Racing", Model = "lola" });
        var ws = Ws(t);
        var r = Race("IndyCar", 2003, E("A", "Reynard 02I", "Walker Racing"), E("B", "Lola B02/00", "Walker Racing"));
        Assert.Equal(new[] { null, "lola" }, ws.CreateResolver().Resolve(r).Cars.Select(c => c.Model));
        CarChoices.Set(ws, r, r.Entries[0], "lola");
        Assert.Equal("lola", ws.CreateResolver().Resolve(r).Cars[0].Model);
    }

    [Fact]
    public void SharedCars_GiveEachDriverOneCar() // 1951 French GP: Fangio and Fagioli swapped cars
    {
        var entries = new[] { E("Juan Fangio", number: "24", grid: 1, laps: 55), E("Luigi Fagioli", number: "24", grid: 1, laps: 55), E("Juan Fangio", number: "8", grid: 7, laps: 77), E("Luigi Fagioli", number: "8", grid: 7, laps: 77),
            E("Late", number: "5", grid: 9, laps: 0, status: "Not started") };
        Assert.Equal(new[] { ("24", "Juan Fangio"), ("8", "Luigi Fagioli") }, StartingGrid.Starters(entries).Select(e => (e.Number!, e.Driver)).Order());
    }

    [Fact]
    public void Indianapolis_OvalAndRoadCourse_AreTwoCircuits()
    {
        using var t = new TestFolder();
        AddTrack(t, "ims", "Indianapolis");
        Roster R(string cat, int year) { var r = Race(cat, year, E("A", pos: 1, laps: 70)); r.Track = new RosterTrack { Name = "Indianapolis Motor Speedway", Key = "indianapolis" }; return r; }
        var db = Reloaded(t, R("F1", 2004), R("F1", 1955), R("NASCAR", 2004)).Rosters;
        Roster Of(string cat, int year) => db.Single(r => r.Category == cat && r.Year == year);
        var ws = Ws(t);
        bool Used(string cat, int year) => ws.CreateResolver().Resolve(Of(cat, year)).Track!.Folder == "ims";
        TrackChoices.Set(ws, Of("F1", 2004).Track!, "ims", null);
        Assert.Equal((true, false, false), (Used("F1", 2004), Used("NASCAR", 2004), Used("F1", 1955)));
        TrackChoices.Clear(ws, Of("F1", 2004).Track!);
        TrackChoices.Set(ws, Of("NASCAR", 2004).Track!, "ims", null);
        Assert.Equal((false, true, true), (Used("F1", 2004), Used("NASCAR", 2004), Used("F1", 1955)));
    }
}
