using Countinghouse.Domain;

namespace Countinghouse.Tests;

public class WindowPlacementTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");

    public void Dispose() => File.Delete(_path);

    private static readonly ScreenRect Primary = new(0, 0, 1920, 1040);
    private static readonly ScreenRect LeftScreen = new(-1920, 0, 1920, 1080);

    [Fact]
    public void SavedPlacementComesBack()
    {
        var placement = new WindowPlacement(new ScreenRect(-1500, 40, 1200, 800), Maximized: true);

        placement.Save(_path);

        Assert.Equal(placement, WindowPlacement.Load(_path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"Bounds":{"Left":0,"Top":0,"Width":0,"Height":600},"Maximized":false}""")]
    public void MissingOrUnusableFileMeansTheDefault(string? content)
    {
        if (content is not null)
            File.WriteAllText(_path, content);

        Assert.Null(WindowPlacement.Load(_path));
    }

    [Fact]
    public void SavingWhereItCannotIsQuiet() =>
        new WindowPlacement(Primary, false).Save(Path.Combine(_path, "missing", "window.json"));

    [Theory]
    [InlineData(100, 50, 1400, 900)]
    [InlineData(-1500, 40, 1200, 800)]  // on the other screen
    [InlineData(1700, 50, 1400, 900)]   // hanging off the right, title bar still reachable
    [InlineData(-8, -8, 960, 1050)]     // snapped: the frame sits just outside the screen
    public void ReachableWindowStaysWhereItWas(int left, int top, int width, int height)
    {
        var bounds = new ScreenRect(left, top, width, height);

        Assert.Equal(bounds, new WindowPlacement(bounds, false).FitTo([Primary, LeftScreen]));
    }

    [Theory]
    [InlineData(-1500, 40)]  // its screen is gone
    [InlineData(1850, 50)]   // too little of the title bar left to grab
    [InlineData(100, 1030)]  // below the bottom
    [InlineData(100, -400)]  // title bar above the top
    public void UnreachableWindowIsCentredOnThePrimaryScreen(int left, int top)
    {
        var saved = new WindowPlacement(new ScreenRect(left, top, 1400, 900), false);

        Assert.Equal(new ScreenRect(260, 70, 1400, 900), saved.FitTo([Primary]));
    }

    [Fact]
    public void WindowTooBigForThePrimaryScreenIsCutDownToFit()
    {
        var saved = new WindowPlacement(new ScreenRect(4000, 0, 3000, 2000), false);

        Assert.Equal(Primary, saved.FitTo([Primary]));
    }
}
