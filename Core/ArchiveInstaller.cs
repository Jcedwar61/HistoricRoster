using System.Diagnostics;
using System.IO.Compression;

namespace HistoricRosterPlugin;

/// <summary>
/// Installs car and track mods from a downloaded archive into an AC content folder, like dropping the
/// archive on Content Manager: it finds every car folder (data.acd or data\ + ui\ui_car.json) and every
/// track folder (ui\ui_track.json + .kn5 files) inside the archive and copies them to content\cars or content\tracks.
/// Nothing from the archive is ever executed.
/// </summary>
public static class ArchiveInstaller
{
    public static readonly string[] ArchiveExtensions = { ".zip", ".7z", ".rar" };

    /// <param name="Skins">Liveries installed, as "car/livery".</param>
    public record Result(List<string> Cars, List<string> Tracks, List<string> Skipped, string? Error, List<string>? Skins = null);

    /// <param name="liveryCar">
    /// The car folder that loose liveries in the archive belong to (a pack of bare livery folders, without the
    /// content\cars\&lt;car&gt;\skins path). Liveries inside a cars\&lt;car&gt;\skins path always go to that car.
    /// </param>
    /// <param name="name">The mod's name when the archive has a temporary file name (a direct download).</param>
    public static Result Install(string archive, IReadOnlyList<string> contentFolders, bool overwrite, string? liveryCar = null, string? name = null)
    {
        var cars = new List<string>();
        var tracks = new List<string>();
        var skins = new List<string>();
        var skipped = new List<string>();
        var temp = Path.Combine(Path.GetTempPath(), "RosterTool-" + Guid.NewGuid().ToString("N")[..8]);
        name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(archive) : name;
        string? error;
        try
        {
            error = Extract(archive, temp);
            if (error != null) return new Result(cars, tracks, skipped, error, skins);

            foreach (var (kind, dir) in FindContent(temp))
            {
                var folder = NameOf(kind, dir, temp, name);
                var installed = false;
                foreach (var content in contentFolders)
                {
                    var target = Path.Combine(content, kind, folder);
                    // A folder without a car in it (only liveries, say) isn't the car: it gets the car, and keeps what it had.
                    // The same for an empty track folder.
                    var there = kind == "cars" ? ContentLibrary.HasCar(content, folder) : ContentLibrary.HasTrack(content, folder, null);
                    if (!there && Directory.Exists(target)) AddMissing(target, dir);
                    if (there && !overwrite)
                    {
                        // The car is already installed: still add the liveries the archive has that you don't.
                        if (kind == "cars") MergeSkins(Path.Combine(dir, "skins"), Path.Combine(target, "skins"), folder, skins);
                        skipped.Add($"{kind}/{folder} (already in {content})");
                        continue;
                    }
                    Replace(dir, target);
                    installed = true;
                }
                if (installed) (kind == "cars" ? cars : tracks).Add(folder);
            }

            // Livery packs: skin folders of cars that aren't in the archive themselves.
            foreach (var (car, skinDir) in FindSkins(temp, liveryCar))
            {
                var livery = SamePath(skinDir, temp) ? name : Path.GetFileName(skinDir);
                var installedSomewhere = false;
                foreach (var content in contentFolders)
                {
                    var carDir = Path.Combine(content, "cars", car);
                    if (!Directory.Exists(carDir)) continue;
                    installedSomewhere = true;
                    var target = Path.Combine(carDir, "skins", livery);
                    if (Directory.Exists(target) && !overwrite) { skipped.Add($"livery {car}/{livery} (already installed)"); continue; }
                    Replace(skinDir, target);
                    skins.Add($"{car}/{livery}");
                }
                if (!installedSomewhere) skipped.Add($"livery {car}/{livery} (car {car} isn't installed)");
            }

            error = cars.Count + tracks.Count + skins.Count == 0 && skipped.Count == 0 ? "No car, track or livery found in the archive." : null;
        }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { /* temp cleanup only */ }
        }

        // Also after an error: what was installed before it is there.
        if (cars.Count + tracks.Count + skins.Count > 0) ContentLibrary.Invalidate();
        return new Result(cars, tracks, skipped, error, skins.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd('/', '\\'), Path.GetFullPath(b).TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The content folder's name. An archive with the car's or track's own files at its top level has no folder to take
    /// it from: then it's the sound bank's name for a car (AC requires it to be the folder's), a track's only model, or
    /// the archive's name.
    /// </summary>
    private static string NameOf(string kind, string dir, string root, string archiveName)
    {
        if (!SamePath(dir, root)) return Path.GetFileName(dir);
        var files = kind == "cars"
            ? Directory.Exists(Path.Combine(dir, "sfx")) ? Directory.GetFiles(Path.Combine(dir, "sfx"), "*.bank") : Array.Empty<string>()
            : Directory.GetFiles(dir, "*.kn5");
        var name = files.Length == 1 ? Path.GetFileNameWithoutExtension(files[0]) : archiveName;
        name = string.Concat(name.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');
        return name.Length > 0 ? name : throw new InvalidOperationException("The archive doesn't say which folder it belongs in.");
    }

    /// <summary>
    /// Copies a folder to its place through a temporary folder next to it, so a full disk or a locked file never leaves
    /// half a car that counts as installed, nor loses the one that was there.
    /// </summary>
    private static void Replace(string source, string target)
    {
        var incoming = target + ".hr-new";
        var old = target + ".hr-old";
        try
        {
            if (Directory.Exists(incoming)) Directory.Delete(incoming, recursive: true);
            CopyDirectory(source, incoming);
            if (Directory.Exists(target))
            {
                if (Directory.Exists(old)) Directory.Delete(old, recursive: true);
                Directory.Move(target, old);
            }
            try { Directory.Move(incoming, target); }
            catch
            {
                if (Directory.Exists(old) && !Directory.Exists(target)) Directory.Move(old, target);
                throw;
            }
        }
        catch
        {
            try { if (Directory.Exists(incoming)) Directory.Delete(incoming, recursive: true); } catch { /* leftover only */ }
            throw;
        }
        try { if (Directory.Exists(old)) Directory.Delete(old, recursive: true); } catch { /* leftover only */ }
    }

    private const string Locked = "The archive has a password: extract it yourself, or drag it onto Content Manager.";

    private static string? Extract(string archive, string target)
    {
        Directory.CreateDirectory(target);
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            // ExtractToDirectory refuses entries that would land outside the target folder.
            var encrypted = false;
            try
            {
                using (var zip = ZipFile.OpenRead(archive)) encrypted = zip.Entries.Any(e => e.IsEncrypted);
                if (!encrypted) { ZipFile.ExtractToDirectory(archive, target, overwriteFiles: true); return null; }
            }
            // LZMA, BZip2 ...: 7-Zip knows them.
            catch (InvalidDataException) when (FindSevenZip() != null) { }
            if (encrypted) return Locked;
        }

        var sevenZip = FindSevenZip();
        return sevenZip == null
            ? "Needs 7-Zip to open .7z/.rar files (https://www.7-zip.org). Or drag the archive onto Content Manager."
            : RunSevenZip(sevenZip, archive, target, TimeSpan.FromMinutes(10));
    }

    internal static string? RunSevenZip(string sevenZip, string archive, string target, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(sevenZip)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "x", archive, "-o" + target, "-y", "-bso0", "-bsp0", "-p" }) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        // Both pipes are read while it runs (a full pipe would stop it), and a password question gets no answer
        // instead of waiting for one.
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEndAsync();
        var errors = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } catch { /* already gone */ }
            return $"7-Zip took longer than {timeout.TotalMinutes:0} minutes, so it was stopped.";
        }
        if (p.ExitCode == 0) return null;
        var text = $"{errors.GetAwaiter().GetResult()} {output.GetAwaiter().GetResult()}".Trim();
        return text.Contains("password", StringComparison.OrdinalIgnoreCase)
            ? Locked
            : $"7-Zip failed: {text}";
    }

    private static string? FindSevenZip()
    {
        foreach (var path in new[]
                 {
                     Environment.ExpandEnvironmentVariables(@"%ProgramFiles%\7-Zip\7z.exe"),
                     Environment.ExpandEnvironmentVariables(@"%ProgramFiles(x86)%\7-Zip\7z.exe"),
                 })
            if (File.Exists(path)) return path;
        return null;
    }

    /// <summary>Car and track folders anywhere in the extracted tree (not looking inside a found folder).</summary>
    public static IEnumerable<(string Kind, string Dir)> FindContent(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            if (IsCar(dir)) { yield return ("cars", dir); continue; }
            if (IsTrack(dir)) { yield return ("tracks", dir); continue; }
            foreach (var sub in Directory.EnumerateDirectories(dir)) stack.Push(sub);
        }
    }

    /// <summary>A livery folder: a skin's own files (ui_skin.json, preview.jpg, or textures) and no car/track inside.</summary>
    public static bool IsSkin(string dir)
        => !IsCar(dir) && !IsTrack(dir)
           && (File.Exists(Path.Combine(dir, "ui_skin.json")) || File.Exists(Path.Combine(dir, "preview.jpg"))
               || (Directory.EnumerateFiles(dir, "*.dds").Any() && !Directory.EnumerateDirectories(dir).Any()));

    /// <summary>
    /// Livery folders in an extracted archive whose car isn't in the archive: ...\cars\&lt;car&gt;\skins\&lt;livery&gt; (or
    /// ...\&lt;car&gt;\skins\&lt;livery&gt;), and, when <paramref name="liveryCar"/> is given, bare livery folders anywhere else.
    /// </summary>
    public static IEnumerable<(string Car, string SkinDir)> FindSkins(string root, string? liveryCar)
    {
        var content = FindContent(root).Select(c => Path.GetFullPath(c.Dir)).ToList();
        if (content.Any(c => SamePath(c, root))) yield break; // the archive is one car or track
        // The livery's files on their own, without a folder.
        if (liveryCar != null && IsSkin(root) && !Directory.EnumerateDirectories(root).Any()) { yield return (liveryCar, root); yield break; }
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(dir);
            if (content.Any(c => full.StartsWith(c + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) continue;
            if (!IsSkin(dir)) continue;
            var parent = Path.GetDirectoryName(dir)!;
            if (Path.GetFileName(parent).Equals("skins", StringComparison.OrdinalIgnoreCase))
            {
                // skins\<livery> at the top level doesn't say which car it is for.
                var car = Path.GetDirectoryName(parent)!;
                if (!SamePath(car, root)) yield return (Path.GetFileName(car), dir);
                else if (liveryCar != null) yield return (liveryCar, dir);
            }
            else if (liveryCar != null && !IsSkin(parent))
                yield return (liveryCar, dir);
        }
    }

    /// <summary>Copies the liveries of an archive's car that the installed car doesn't have yet.</summary>
    private static void MergeSkins(string fromSkins, string toSkins, string car, List<string> added)
    {
        if (!Directory.Exists(fromSkins)) return;
        foreach (var skin in Directory.EnumerateDirectories(fromSkins))
        {
            var target = Path.Combine(toSkins, Path.GetFileName(skin));
            if (Directory.Exists(target)) continue;
            Replace(skin, target);
            added.Add($"{car}/{Path.GetFileName(skin)}");
        }
    }

    private static bool IsCar(string dir)
        => File.Exists(Path.Combine(dir, "ui", "ui_car.json"))
           && (File.Exists(Path.Combine(dir, "data.acd")) || Directory.Exists(Path.Combine(dir, "data")));

    private static bool IsTrack(string dir)
    {
        var ui = Path.Combine(dir, "ui");
        if (!Directory.Exists(ui)) return false;
        var hasUi = File.Exists(Path.Combine(ui, "ui_track.json"))
                    || Directory.EnumerateDirectories(ui).Any(d => File.Exists(Path.Combine(d, "ui_track.json")));
        var hasModel = Directory.EnumerateFiles(dir, "*.kn5").Any() || Directory.EnumerateFiles(dir, "models*.ini").Any();
        return hasUi && hasModel && !File.Exists(Path.Combine(ui, "ui_car.json"));
    }

    /// <summary>Copies the files the target doesn't have yet.</summary>
    private static void AddMissing(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(target, Path.GetRelativePath(source, file));
            if (File.Exists(dest)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }
}
