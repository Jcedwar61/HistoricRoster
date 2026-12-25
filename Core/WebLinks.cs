using System.Diagnostics;

namespace HistoricRosterPlugin;

/// <summary>
/// Opens web pages in the browser. Links come from roster files, catalogs and the AI, so only http and https
/// addresses are opened: anything else ("file:", a program's path) would be started by Windows.
/// </summary>
public static class WebLinks
{
    public static bool IsWeb(string? url)
        => Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    /// <summary>Opens the page. Returns null, or why it couldn't.</summary>
    public static string? Open(string? url)
    {
        if (!IsWeb(url)) return $"\"{url}\" isn't a web address, so it wasn't opened.";
        try
        {
            Process.Start(new ProcessStartInfo(new Uri(url!.Trim()).AbsoluteUri) { UseShellExecute = true })?.Dispose();
            return null;
        }
        catch (Exception ex) { return $"Couldn't open the browser ({ex.Message}). The page is {url}"; }
    }
}
