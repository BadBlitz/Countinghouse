using System.Text.Json;
using System.Text.Json.Serialization;

namespace Countinghouse.Domain;

public readonly record struct ScreenRect(int Left, int Top, int Width, int Height)
{
    [JsonIgnore] public int Right => Left + Width;
    [JsonIgnore] public int Bottom => Top + Height;
}

// Where the main window was when it was last closed. A file rather than an AppSettings row: it
// describes this computer's screens, and the database travels to others through backups.
//
// Only the arithmetic and the file live here, so they can be tested; MainWindow talks to Windows.
public sealed record WindowPlacement(ScreenRect Bounds, bool Maximized)
{
    // How much of the title bar must be on a screen for the window to be found and dragged.
    private const int GrabWidth = 120;
    private const int GrabHeight = 24;

    // Null when there's nothing saved or it can't be read. Either way the default size is fine.
    public static WindowPlacement? Load(string path)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(path));
            return saved is { Bounds: { Width: > 0, Height: > 0 } } ? saved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // Best effort: failing to remember a window size must not get in the way of closing the app.
    public void Save(string path)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(this));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // The saved bounds if the title bar can still be reached on some screen. Otherwise (a monitor
    // was unplugged, or the resolution dropped) the same size, cut down to fit, centred on the
    // primary screen. Areas are the parts of each screen the taskbar leaves free, primary first.
    public ScreenRect FitTo(IReadOnlyList<ScreenRect> workAreas)
    {
        if (workAreas.Count == 0 || workAreas.Any(IsReachableOn))
            return Bounds;

        var primary = workAreas[0];
        var width = Math.Min(Bounds.Width, primary.Width);
        var height = Math.Min(Bounds.Height, primary.Height);
        return new ScreenRect(
            primary.Left + (primary.Width - width) / 2,
            primary.Top + (primary.Height - height) / 2,
            width, height);
    }

    private bool IsReachableOn(ScreenRect area) =>
        Math.Min(Bounds.Right, area.Right) - Math.Max(Bounds.Left, area.Left) >= GrabWidth
        // A maximized or snapped window's edge sits a few pixels off the screen.
        && Bounds.Top >= area.Top - GrabHeight / 2
        && Bounds.Top + GrabHeight <= area.Bottom;
}
