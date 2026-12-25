using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HistoricRosterPlugin;
using HistoricRosterPlugin.Ai;

namespace HistoricRosterApp;

/// <summary>
/// "Paint with Gemini": each driver's real livery, painted by Google Gemini on the car's own texture. The free way goes
/// through the Gemini app in your browser: copy the texture and the instruction there, download the image, and it is
/// picked up from Downloads and made into the driver's livery. With a Gemini key whose Google project has billing, the
/// same can run by itself through the paid image API.
/// </summary>
public class GeminiLiveryWindow : Window
{
    /// <param name="BaseSkin">The installed livery the new one starts from.</param>
    public record Job(RosterEntry Entry, string Model, string CarName, string BaseSkin);

    private class Row : Observable
    {
        public required Job Job { get; init; }
        private string _state = "";
        public string State { get => _state; set { _state = value; Changed(nameof(Text)); } }
        public string Text => $"{(State.Length > 0 ? State + "  " : "")}{(Job.Entry.Number is { Length: > 0 } n ? $"#{n} " : "")}{Job.Entry.Driver}{(Job.Entry.Team is { Length: > 0 } t ? $"  ·  {t}" : "")}";
    }

    private readonly string _content;
    private readonly Roster _roster;
    private readonly AiSettings _ai;
    private readonly Action<string> _log;
    private readonly string _downloads = new GetOptions().DownloadsFolder;
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "HistoricRoster-gemini-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(1.5) };

    private readonly List<Row> _rows;
    private readonly ListBox _list = new() { DisplayMemberPath = nameof(Row.Text), Width = 270 };
    private readonly ComboBox _texture = new() { MinWidth = 260 };
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBox _prompt = new()
    {
        TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(6, 5, 6, 5),
    };
    private readonly TextBlock _status = Dlg.Text("", 13);
    private readonly StackPanel _steps = new();
    private readonly Button _api;
    private readonly Button _stop;

    private readonly Dictionary<string, List<(string Name, int Width, int Height)>> _textures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Png, GeminiImages.Canvas Canvas)> _exported = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _seen;
    private (string Png, GeminiImages.Canvas Canvas)? _current;
    private int _showing;
    private bool _busy, _filling, _stopApi, _making, _closing;

    /// <summary>How many liveries were made.</summary>
    public int Made { get; private set; }

    public GeminiLiveryWindow(string content, Roster roster, IReadOnlyList<Job> jobs, AiSettings ai, Action<string> log)
    {
        _content = content; _roster = roster; _ai = ai; _log = log;
        _seen = GeminiImages.Snapshot(_downloads);
        Title = "Paint liveries with Gemini"; Width = 1080; Height = 860; MinWidth = 820; MinHeight = 560;
        MaxHeight = SystemParameters.WorkArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Bg");

        _rows = jobs.Select(j => new Row { Job = j, State = HasGenerated(j) ? "·" : "" }).ToList();
        _list.ItemsSource = _rows;
        _list.SelectionChanged += async (_, _) => await ShowAsync();
        _texture.SelectionChanged += async (_, _) => { if (!_filling) await ShowAsync(); };

        var intro = Dlg.Text("Gemini paints each driver's real livery on the texture of the car you have installed. Free, with a Google account, in the Gemini app: " +
                             "do steps 1 to 4 for a driver, and the image you download becomes their livery by itself. The texture and the race's details go to " +
                             "Google when you paste them there. Google limits how many images a day are free.", 12, color: Ui.Muted);

        WrapPanel Step(string number, string text, params Button[] buttons)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
            row.Children.Add(new TextBlock { Text = number, FontWeight = FontWeights.SemiBold, Width = 20, VerticalAlignment = VerticalAlignment.Center });
            foreach (var b in buttons) { b.Margin = new Thickness(0, 0, 8, 0); row.Children.Add(b); }
            row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = Ui.Muted });
            return row;
        }
        _steps.Children.Add(Step("1", "a new chat for each driver works best", Dlg.Button("Open Gemini", (_, _) => Dlg.OpenWeb(this, GeminiImages.AppUrl))));
        _steps.Children.Add(Step("2", "paste it in the chat (Ctrl+V)", Dlg.Button("Copy texture", (_, _) => CopyTexture())));
        _steps.Children.Add(Step("3", "paste it in the same message, then send", Dlg.Button("Copy instruction", (_, _) => CopyPrompt())));
        _steps.Children.Add(Step("4", "Download the full-size image in Gemini: it's picked up here. Saved it elsewhere?", Dlg.Button("Choose image…", (_, _) => Choose())));

        var texRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        texRow.Children.Add(new TextBlock { Text = "Texture to paint", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Foreground = Ui.Muted });
        _texture.ToolTip = "The largest is normally the car's body. Choose another when the picture below isn't the body.";
        texRow.Children.Add(_texture);

        var right = new DockPanel();
        void Top(UIElement e) { DockPanel.SetDock(e, Dock.Top); right.Children.Add(e); }
        Top(_steps);
        Top(_status);
        Top(texRow);
        var promptBox = new Expander { Header = "Instruction (you can change it)", Content = _prompt, Margin = new Thickness(0, 0, 0, 8) };
        Top(promptBox);
        right.Children.Add(Dlg.Card(_image));

        _api = Dlg.Button("Paint the rest with the paid API", async (_, _) => await PaintWithApiAsync());
        _api.ToolTip = "Uses your Gemini key without the browser. Google bills every image; the key's Google project needs billing.";
        _stop = Dlg.Button("Stop", (_, _) => { _stopApi = true; _status.Text = "Stopping after this image ..."; });
        _stop.Visibility = Visibility.Collapsed;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(_api);
        buttons.Children.Add(_stop);
        buttons.Children.Add(Dlg.Button("Skip driver", (_, _) => Next()));
        buttons.Children.Add(Dlg.Button("Close", (_, _) => Close(), primary: true, isCancel: true));

        var root = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(intro, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(_list, Dock.Left);
        _list.Margin = new Thickness(0, 0, 12, 0);
        root.Children.Add(intro);
        root.Children.Add(buttons);
        root.Children.Add(_list);
        root.Children.Add(right);
        Content = root;

        _watch.Tick += async (_, _) => await CheckDownloadsAsync();
        Loaded += (_, _) =>
        {
            _list.SelectedItem = _rows.FirstOrDefault(r => r.State.Length == 0) ?? _rows[0];
            _watch.Start();
        };
        Closing += (_, e) =>
        {
            if (!_busy) return;
            // A livery being made is finished first, so the race shows it; waiting for Google is not.
            e.Cancel = true;
            _closing = _stopApi = true;
            if (_making) Say("Closing when this livery is finished ...", Ui.Muted);
            else _cts.Cancel();
        };
        Closed += (_, _) =>
        {
            _watch.Stop();
            _stopApi = true;
            _cts.Cancel();
            try { if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true); } catch { /* temp files only */ }
        };
    }

    private Row? Selected => _list.SelectedItem as Row;

    private bool HasGenerated(Job j)
    {
        var skins = Path.Combine(_content, "cars", j.Model, "skins");
        return Directory.Exists(Path.Combine(skins, LiveryGenerator.FolderFor(skins, j.Entry)));
    }

    private void Say(string text, Brush? color = null) { _status.Text = text; _status.Foreground = color ?? Ui.Ink; }

    /// <summary>Shows the selected driver: their car's texture and the instruction for Gemini.</summary>
    private async Task ShowAsync()
    {
        if (Selected is not { } row) return;
        var run = ++_showing;
        var job = row.Job;
        _current = null;
        Say("Reading the car's texture ...", Ui.Muted);
        try
        {
            var (texture, png, canvas) = await PrepareAsync(job);
            if (run != _showing) return;
            _filling = true;
            _texture.ItemsSource = _textures[Key(job)].Select(t => t.Name).ToList();
            _texture.SelectedItem = texture;
            _filling = false;
            _current = (png, canvas);
            _image.Source = Load(png);
            _prompt.Text = GeminiImages.Prompt(_roster, job.Entry, job.CarName, canvas);
            Say($"{job.Entry.Driver}: waiting for the image from Gemini in {_downloads} ...", Ui.Muted);
        }
        catch (Exception ex) when (run == _showing) { _image.Source = null; Say($"{job.CarName}: {ex.Message}", Ui.Bad); }
        catch { /* another driver was picked meanwhile */ }
    }

    private static string Key(Job j) => $"{j.Model}/{j.BaseSkin}";

    /// <summary>The texture chosen for this car (the largest until another is picked), written as a PNG for Gemini.</summary>
    private async Task<(string Texture, string Png, GeminiImages.Canvas Canvas)> PrepareAsync(Job job)
    {
        var key = Key(job);
        if (!_textures.TryGetValue(key, out var list))
        {
            list = await Task.Run(() => LiveryGenerator.PaintTextures(_content, job.Model, job.BaseSkin));
            _textures[key] = list;
        }
        if (list.Count == 0) throw new InvalidOperationException($"livery {job.BaseSkin} has no paint texture the program can read.");
        var chosen = _texture.SelectedItem as string;
        var texture = list.Any(t => t.Name == chosen) ? chosen! : list[0].Name;
        if (!_exported.TryGetValue($"{key}/{texture}", out var done))
        {
            Directory.CreateDirectory(_temp);
            var png = Path.Combine(_temp, $"texture-{_exported.Count + 1}-{Guid.NewGuid().ToString("N")[..6]}.png");
            var canvas = await Task.Run(() => LiveryGenerator.ExportTexture(_content, job.Model, job.BaseSkin, texture, png));
            _exported[$"{key}/{texture}"] = done = (png, canvas);
        }
        return (texture, done.Png, done.Canvas);
    }

    private static BitmapImage Load(string path)
    {
        var b = new BitmapImage();
        b.BeginInit();
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.StreamSource = new MemoryStream(File.ReadAllBytes(path)); // the file isn't kept open
        b.EndInit();
        b.Freeze();
        return b;
    }

    // ------------------------------------------------------------------ the free way

    private void CopyTexture()
    {
        if (_current is not { } c) return;
        Say(Dlg.Copy(() => Clipboard.SetImage(Load(c.Png))) ? "Texture copied: paste it in Gemini with Ctrl+V, then copy the instruction."
            : "Another program is using the clipboard; try again.");
    }

    private void CopyPrompt()
    {
        if (_current == null) return;
        Say(Dlg.Copy(() => Clipboard.SetText(_prompt.Text)) ? "Instruction copied: paste it under the texture and send. Then download the image; it's picked up here."
            : "Another program is using the clipboard; try again.");
    }

    private async Task CheckDownloadsAsync()
    {
        if (_busy || _current == null || Selected == null) return;
        string? file;
        try { file = GeminiImages.FindDownload(_downloads, _seen); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        if (file == null) return;
        _seen.Add(Path.GetFileName(file)); // once, whatever comes of it
        await ApplyAsync(file);
    }

    private async void Choose()
    {
        if (_busy || _current == null || Selected is not { } row) return;
        var d = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"The image Gemini made for {row.Job.Entry.Driver}", Filter = "Images|*.png;*.jpg;*.jpeg;*.jfif;*.webp",
            InitialDirectory = Directory.Exists(_downloads) ? _downloads : null,
        };
        // A download picked up behind the dialog would go on to the next driver, who'd get this image.
        _watch.Stop();
        try { if (d.ShowDialog(this) == true && Selected == row) await ApplyAsync(d.FileName); }
        finally { if (IsVisible) _watch.Start(); }
    }

    /// <summary>Makes the image the selected driver's livery and goes on to the next driver.</summary>
    private async Task ApplyAsync(string file)
    {
        if (Selected is not { } row || _current is not { } c || _texture.SelectedItem is not string texture) return;
        Busy(true);
        try
        {
            var (w, h) = await Task.Run(() => LiveryGenerator.ImageSize(file));
            if (GeminiImages.ShapeProblem(c.Canvas, w, h) is { } problem) { Say(problem, Ui.Bad); return; }
            await MakeAsync(row, texture, file, c.Canvas);
            var made = $"{row.Job.Entry.Driver}: livery made from {Path.GetFileName(file)}.";
            Busy(false);
            if (Next()) return;
            _image.Source = Load(file);
            Say(made + " Every driver has been done.", Ui.Ok);
        }
        catch (OperationCanceledException) { }
        catch (NotSupportedException) { Say($"Windows can't read {Path.GetFileName(file)}. Save it as PNG or JPG and choose it again.", Ui.Bad); }
        catch (Exception ex) { Say($"Couldn't make the livery: {ex.Message}", Ui.Bad); _log($"Error: Gemini livery for {row.Job.Entry.Driver}: {ex.Message}"); }
        finally { Busy(false); }
    }

    private async Task MakeAsync(Row row, string texture, string file, GeminiImages.Canvas canvas)
    {
        var job = row.Job;
        Say($"Making {job.Entry.Driver}'s livery ...", Ui.Muted);
        var progress = new Progress<string>(_ => { });
        LiveryGenerator.Result r;
        _making = true;
        try
        {
            r = await Task.Run(() => LiveryGenerator.Generate(_content, job.Model, job.BaseSkin, new[] { job.Entry }, progress, _cts.Token,
                painted: new Dictionary<RosterEntry, LiveryGenerator.Painted> { [job.Entry] = new(texture, file, canvas) }));
        }
        finally { _making = false; }
        Made++;
        row.State = "✓";
        foreach (var n in r.Notes) _log(n);
        _log($"{job.CarName}: {string.Join(", ", r.Created)} painted by Gemini for {job.Entry.Driver}.");
    }

    /// <summary>Selects the next driver without a livery. False when there is none.</summary>
    private bool Next()
    {
        if (_busy) return true;
        var from = _list.SelectedIndex;
        var next = Enumerable.Range(1, _rows.Count).Select(i => _rows[(from + i) % _rows.Count]).FirstOrDefault(r => r.State != "✓" && r != Selected);
        if (next == null) return false;
        _list.SelectedItem = next;
        _list.ScrollIntoView(next);
        return true;
    }

    private void Busy(bool on)
    {
        _busy = on;
        _list.IsEnabled = _texture.IsEnabled = _steps.IsEnabled = _api.IsEnabled = !on;
        if (!on && _closing) Dispatcher.BeginInvoke(Close);
    }

    // ------------------------------------------------------------------ the paid way

    private async Task PaintWithApiAsync()
    {
        if (_busy) return;
        Busy(true); // (downloads aren't picked up behind the questions)
        try { await PaintRestAsync(); }
        finally { Busy(false); }
    }

    private async Task PaintRestAsync()
    {
        var key = _ai.GeminiKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            MessageBox.Show(this, "This needs a Google Gemini API key in AI settings, from a Google project with billing: Google has no free image API. " +
                                  "The steps in this window are the free way.", "Historic Roster", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var todo = _rows.Where(r => r.State != "✓").ToList();
        if (todo.Count == 0) { Say("Every driver has been done.", Ui.Ok); return; }
        if (MessageBox.Show(this, $"Paint {todo.Count} {(todo.Count == 1 ? "livery" : "liveries")} with {_ai.GeminiImageModel}?\n\nThis is NOT free: Google bills your key's project for every image " +
                                  "(prices: ai.google.dev/gemini-api/docs/pricing). You can stop after any image.",
                "Paid Gemini API", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;

        _stopApi = false;
        _stop.Visibility = Visibility.Visible;
        var made = 0;
        var skipped = new List<string>();
        string? error = null;
        try
        {
            foreach (var row in todo)
            {
                if (_stopApi) break;
                _list.SelectedItem = row;
                _list.ScrollIntoView(row);
                string texture, png;
                GeminiImages.Canvas canvas;
                try { (texture, png, canvas) = await PrepareAsync(row.Job); }
                // This car has nothing to paint (and nothing was paid for it); the other drivers' cars can have.
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    skipped.Add(row.Job.Entry.Driver);
                    _log($"{row.Job.Entry.Driver}: not painted, {ex.Message}");
                    continue;
                }
                await ShowAsync();
                Say($"Gemini is painting {row.Job.Entry.Driver}'s livery ({made + 1} of {todo.Count}) ...", Ui.Muted);
                var bytes = await GeminiImages.PaintAsync(key, _ai.GeminiImageModel, GeminiImages.Prompt(_roster, row.Job.Entry, row.Job.CarName, canvas),
                    await File.ReadAllBytesAsync(png, _cts.Token), canvas, _cts.Token);
                // Kept on disk until the window closes: it has been paid for.
                var file = Path.Combine(_temp, $"painted-{Guid.NewGuid().ToString("N")[..8]}.png");
                await File.WriteAllBytesAsync(file, bytes, _cts.Token);
                await MakeAsync(row, texture, file, canvas);
                made++;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { error = ex.Message; _log("Error: Gemini API: " + ex.Message); }
        finally { _stop.Visibility = Visibility.Collapsed; }
        Say($"{made} of {todo.Count} painted." + (skipped.Count > 0 ? $" Their car has no texture to paint: {string.Join(", ", skipped)}." : "") + (error != null ? $" Stopped: {error}" : ""), error != null ? Ui.Bad : skipped.Count > 0 ? Ui.Warn : Ui.Ok);
    }
}
