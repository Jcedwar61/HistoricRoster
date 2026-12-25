using System.IO;
using System.Windows;

namespace HistoricRosterApp;

public partial class App : Application
{
    public static string LogPath => HistoricRosterPlugin.AppData.PathOf("error.log");

    public static void LogError(string where, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{where}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { /* logging must never throw */ }
    }

    /// <summary>Held while the app is open. Two copies would overwrite each other's settings and picks.</summary>
    private static Mutex? _single;

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int how);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);

    /// <summary>False when the app is already open for this data folder; its window comes to the front instead.</summary>
    private static bool IsOnlyCopy()
    {
        var folder = Path.GetFullPath(HistoricRosterPlugin.AppData.Folder).ToLowerInvariant();
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(folder)))[..16];
        _single = new Mutex(false, "HistoricRoster-" + id);
        try { if (_single.WaitOne(0)) return true; }
        catch (AbandonedMutexException) { return true; } // the other copy crashed
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        foreach (var other in System.Diagnostics.Process.GetProcessesByName(me.ProcessName))
            using (other)
                if (other.Id != me.Id && other.MainWindowHandle is var window && window != IntPtr.Zero)
                {
                    if (IsIconic(window)) ShowWindow(window, 9 /* SW_RESTORE */);
                    SetForegroundWindow(window);
                    return false;
                }
        MessageBox.Show("Historic Roster is already open.", "Historic Roster", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Never fail silently: log every unhandled error and show it.
        DispatcherUnhandledException += (_, args) =>
        {
            LogError("UI", args.Exception);
            MessageBox.Show(args.Exception.Message + $"\n\nDetails: {LogPath}", "Historic Roster", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogError("AppDomain", (Exception)args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) => { LogError("Task", args.Exception); args.SetObserved(); };
        base.OnStartup(e);

        DarkTitleBar.Register();
        // The theme's Window style (background, font, text colour) for every window, the dialogs built in code
        // included: an implicit style only reaches the Window class itself, not the classes derived from it.
        if (TryFindResource(typeof(Window)) is Style windowStyle)
            FrameworkElement.StyleProperty.OverrideMetadata(typeof(Window), new FrameworkPropertyMetadata(windowStyle));

        if (!IsOnlyCopy()) { Shutdown(); return; }
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            LogError("Startup", ex);
            MessageBox.Show("Historic Roster could not start:\n\n" + ex.Message + $"\n\nDetails: {LogPath}", "Historic Roster",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
