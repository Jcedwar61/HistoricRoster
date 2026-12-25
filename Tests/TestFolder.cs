using System.IO.Compression;
using System.Text;

// The AI client's test hooks and the content cache are shared by the whole program.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace HistoricRosterTests;

/// <summary>A temporary folder with an Assetto Corsa "content" folder in it.</summary>
public sealed class TestFolder : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("hr-tests-").FullName;
    public string Content => Path.Combine(Root, "assettocorsa", "content");
    public string Rosters => Path.Combine(Root, "rosters");

    public TestFolder()
    {
        TrackLinks.Enabled = false; // or a PC with Assetto Corsa gets every car it has linked in here
        Directory.CreateDirectory(Path.Combine(Content, "cars"));
        Directory.CreateDirectory(Path.Combine(Content, "tracks"));
        Directory.CreateDirectory(Rosters);
        ContentLibrary.Invalidate();
    }

    public string Write(string relative, string text = "x")
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public void AddCar(string folder, string name, params string[] skins)
    {
        var dir = Path.Combine("assettocorsa", "content", "cars", folder);
        Write(Path.Combine(dir, "ui", "ui_car.json"), $$"""{"name":"{{name}}","brand":"","year":2009}""");
        Write(Path.Combine(dir, "data.acd"));
        foreach (var s in skins) Write(Path.Combine(dir, "skins", s, "ui_skin.json"), $$"""{"skinname":"{{s}}"}""");
        ContentLibrary.Invalidate();
    }

    public string Zip(string name, params (string Path, string Text)[] files)
    {
        var path = Path.Combine(Root, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (p, text) in files)
        {
            using var s = zip.CreateEntry(p).Open();
            s.Write(Encoding.UTF8.GetBytes(text));
        }
        return path;
    }

    public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch { /* temp */ } }
}
