using Avalonia;

namespace TrafficScope.Tests;

public class WindowFitTests
{
    static readonly Size Size_ = new(1440, 900), Min = new(980, 600), Frame = new(16, 40);

    static WindowFit.Result Fit(int w, int h, double scaling, int x = 0, int y = 0, int left = 0, int top = 0) =>
        WindowFit.Fit(Size_, Min, Frame, new PixelRect(left, top, w, h), scaling, new PixelPoint(x, y));

    [Theory]
    [InlineData(1920, 1032, 1.0)]
    [InlineData(2560, 1540, 1.0)]
    [InlineData(3840, 2088, 2.0)]
    public void A_screen_with_room_changes_nothing(int w, int h, double scaling)
    {
        var r = Fit(w, h, scaling, 50, 20);
        Assert.Equal(new WindowFit.Result(1440, 900, 980, 600, new PixelPoint(50, 20)), r);
    }

    [Fact]
    public void Full_hd_at_150_percent_fits_the_window_on_screen()
    {
        var r = Fit(1920, 1008, 1.5, 104, 104);   // 1280 x 672 units
        Assert.Equal((1264d, 632d, 980d, 600d), (r.Width, r.Height, r.MinWidth, r.MinHeight));
        Assert.Equal(new PixelPoint(0, 0), r.Position);
    }

    [Fact]
    public void A_screen_below_the_minimum_lowers_the_minimum()
    {
        var r = Fit(1366, 720, 1.5);   // 910.7 x 480 units
        Assert.Equal(1366 / 1.5 - 16, r.Width, 3);
        Assert.Equal(440, r.Height, 3);
        Assert.Equal((r.Width, r.Height), (r.MinWidth, r.MinHeight));
    }

    [Fact]
    public void A_window_that_fits_but_hangs_off_the_edge_is_moved_inside_its_own_screen()
    {
        var r = Fit(1920, 1032, 1.0, x: 2500, y: 300, left: 1920, top: 0);
        Assert.Equal((1440d, 900d), (r.Width, r.Height));
        Assert.Equal(new PixelPoint(1920 + 1920 - 1456, 1032 - 940), r.Position);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void The_main_window_opens_no_larger_than_the_screen()
    {
        var w = new MainWindow { Width = 5000, Height = 4000 };
        w.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var screen = w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary;
        Assert.NotNull(screen);
        Assert.True(w.Width <= screen!.WorkingArea.Width / screen.Scaling, $"width {w.Width}");
        Assert.True(w.Height <= screen.WorkingArea.Height / screen.Scaling, $"height {w.Height}");
        w.Close();
    }
}
