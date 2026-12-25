using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace HistoricRosterApp;

/// <summary>
/// The program's message boxes, in its own dark look (Windows' are always white). Called like Windows' own, which stands
/// in for it when it can't be shown: from another thread, or while the program is closing.
/// </summary>
public static class MessageBox
{
    public static MessageBoxResult Show(string text, string title = "Historic Roster", MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None, MessageBoxResult defaultResult = MessageBoxResult.None)
        => Show(null, text, title, buttons, image, defaultResult);

    public static MessageBoxResult Show(Window? owner, string text, string title = "Historic Roster", MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None, MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var app = Application.Current;
        if (app == null || !app.Dispatcher.CheckAccess() || app.Dispatcher.HasShutdownStarted)
            return System.Windows.MessageBox.Show(text, title, buttons, image, defaultResult);
        var windows = app.Windows.OfType<Window>().Where(w => w.IsVisible).ToList();
        owner ??= windows.FirstOrDefault(w => w.IsActive) ?? app.MainWindow;
        var box = new MessageWindow(text, title, buttons, image, defaultResult);
        // The first window made becomes the main one, and closing that ends the program.
        if (app.MainWindow == box) app.MainWindow = null;
        if (owner is { IsVisible: true }) box.Owner = owner;
        else box.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        box.ShowDialog();
        return box.Result;
    }
}

public class MessageWindow : Window
{
    public MessageBoxResult Result { get; private set; }
    public string Message { get; }

    public MessageWindow(string text, string title, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
    {
        Message = text;
        Title = title;
        Width = 520; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        MaxHeight = SystemParameters.WorkArea.Height * 0.9;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;

        var choices = buttons switch
        {
            MessageBoxButton.OKCancel => new[] { MessageBoxResult.OK, MessageBoxResult.Cancel },
            MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
            MessageBoxButton.YesNoCancel => new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel },
            _ => new[] { MessageBoxResult.OK },
        };
        Result = choices[^1]; // Esc and the window's own close button
        var standard = choices.Contains(defaultResult) ? defaultResult : choices[0];

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var c in choices)
        {
            var b = Dlg.Button(c.ToString(), (_, _) => { Result = c; Close(); }, primary: c == choices[0], isCancel: c == choices[^1]);
            b.MinWidth = 88;
            b.IsDefault = c == standard;
            if (b.IsDefault) Loaded += (_, _) => b.Focus();
            row.Children.Add(b);
        }

        var (sign, color) = image switch
        {
            MessageBoxImage.Error => ("!", Ui.Bad),
            MessageBoxImage.Warning => ("!", Ui.Warn),
            MessageBoxImage.Question => ("?", Ui.Info),
            _ => ("i", Ui.Info),
        };
        var body = new DockPanel();
        if (image != MessageBoxImage.None)
        {
            var icon = new Border
            {
                Width = 32, Height = 32, CornerRadius = new CornerRadius(16), BorderBrush = color, BorderThickness = new Thickness(2),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 14, 0),
                Child = new TextBlock { Text = sign, FontSize = 17, FontWeight = FontWeights.Bold, Foreground = color, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            DockPanel.SetDock(icon, Dock.Left);
            body.Children.Add(icon);
        }
        var message = Dlg.Text(text);
        message.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(new ScrollViewer { Content = message, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var root = new DockPanel { Margin = new Thickness(20, 18, 20, 18) };
        DockPanel.SetDock(row, Dock.Bottom);
        root.Children.Add(row);
        root.Children.Add(body);
        Content = root;

        // Ctrl+C copies the message, as in Windows' own.
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) Dlg.Copy(() => Clipboard.SetText(text));
        };
    }
}

/// <summary>Dark title bars (Windows 10 2004 and later; older ones keep theirs).</summary>
internal static class DarkTitleBar
{
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    private const int UseImmersiveDarkMode = 20;

    /// <summary>For every window of the program, from now on.</summary>
    public static void Register() => EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
        new RoutedEventHandler((s, _) => { if (s is Window w) Apply(w); }));

    public static void Apply(Window w)
    {
        try
        {
            var on = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(w).EnsureHandle(), UseImmersiveDarkMode, ref on, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException) { /* only its look */ }
    }
}
