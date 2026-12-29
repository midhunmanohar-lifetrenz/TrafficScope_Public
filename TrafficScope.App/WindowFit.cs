using Avalonia;

namespace TrafficScope;

/// <summary>Keeps a window on its screen. Sizes are in Avalonia units (before scaling), the screen and position in pixels.</summary>
public static class WindowFit
{
    public readonly record struct Result(double Width, double Height, double MinWidth, double MinHeight, PixelPoint Position);

    /// <param name="size">Content size wanted.</param>
    /// <param name="min">Minimum content size wanted.</param>
    /// <param name="frame">What the title bar and borders add to the content size.</param>
    /// <param name="work">The screen without the taskbar, menu bar and dock.</param>
    public static Result Fit(Size size, Size min, Size frame, PixelRect work, double scaling, PixelPoint position)
    {
        if (scaling <= 0 || work.Width <= 0 || work.Height <= 0) return new(size.Width, size.Height, min.Width, min.Height, position);
        var maxW = Math.Max(0, work.Width / scaling - frame.Width);
        var maxH = Math.Max(0, work.Height / scaling - frame.Height);
        double w = Math.Min(size.Width, maxW), h = Math.Min(size.Height, maxH);
        // Moved only as far as needed; the top left corner (title bar) stays on screen.
        int Inside(int at, double outer, int start, int length) =>
            Math.Max(start, Math.Min(at, start + length - (int)Math.Ceiling(outer * scaling)));
        return new(w, h, Math.Min(min.Width, maxW), Math.Min(min.Height, maxH), new PixelPoint(
            Inside(position.X, w + frame.Width, work.X, work.Width), Inside(position.Y, h + frame.Height, work.Y, work.Height)));
    }
}
