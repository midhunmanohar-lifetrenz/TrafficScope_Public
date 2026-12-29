using SkiaSharp;

// Draws the Tapline icon (a tap drop above a line with a tap point) and writes PNGs, a Windows .ico,
// a macOS .iconset, an SVG master and a horizontal lockup. Usage: TaplineIconGen <outDir>
string outDir = args.Length > 0 ? args[0] : ".";
Directory.CreateDirectory(outDir);

var violet = SKColor.Parse("#6D4AFF");
var teal = SKColor.Parse("#14A394");
var solid = SKColor.Parse("#5B3FE0");

void DrawMark(SKCanvas c, int size)
{
    bool tiny = size <= 32; // small sizes: drop the drop, solid tile, thicker line
    var bg = new SKRect(0, 0, 100, 100);
    using (var p = new SKPaint { IsAntialias = true })
    {
        if (tiny) p.Color = solid;
        else p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(100, 100),
            new[] { violet, teal }, new[] { 0f, 1f }, SKShaderTileMode.Clamp);
        c.DrawRoundRect(bg, 27f, 27f, p);
    }
    using var white = new SKPaint { IsAntialias = true, Color = SKColors.White };
    using var line = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, Color = SKColors.White,
        StrokeWidth = tiny ? 12f : 7.5f, StrokeCap = SKStrokeCap.Round };
    float y = tiny ? 55f : 60f;
    c.DrawLine(20, y, 80, y, line);
    if (tiny)
    {
        c.DrawCircle(50, y, 13f, white);
        return;
    }
    using (var drop = new SKPath())
    {
        drop.MoveTo(50, 13);
        drop.CubicTo(50, 13, 38.5f, 26, 38.5f, 34.5f);
        drop.ArcTo(new SKRect(38.5f, 23f, 61.5f, 46f), 180, -180, false);
        drop.CubicTo(61.5f, 26, 50, 13, 50, 13);
        drop.Close();
        c.DrawPath(drop, white);
    }
    c.DrawCircle(50, y, 9.5f, white);
    using var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, Color = solid, StrokeWidth = 3.6f };
    c.DrawCircle(50, y, 6.2f, ring);
}

byte[] Render(int size, double inset)
{
    using var bmp = new SKBitmap(size, size);
    using var c = new SKCanvas(bmp);
    c.Clear(SKColors.Transparent);
    float pad = (float)(size * inset);
    c.Translate(pad, pad);
    c.Scale((size - 2 * pad) / 100f);
    DrawMark(c, size);
    using var img = SKImage.FromBitmap(bmp);
    return img.Encode(SKEncodedImageFormat.Png, 100).ToArray();
}

File.WriteAllBytes(Path.Combine(outDir, "AppIcon.png"), Render(1024, 0));
foreach (var px in new[] { 16, 32, 64, 128, 256, 512 })
    File.WriteAllBytes(Path.Combine(outDir, $"tapline-{px}.png"), Render(px, 0));

int[] icoSizes = { 16, 24, 32, 48, 64, 128, 256 };
var images = icoSizes.Select(sz => Render(sz, 0)).ToList();
using (var fs = File.Create(Path.Combine(outDir, "AppIcon.ico")))
using (var w = new BinaryWriter(fs))
{
    w.Write((short)0); w.Write((short)1); w.Write((short)icoSizes.Length);
    int offset = 6 + 16 * icoSizes.Length;
    for (int i = 0; i < icoSizes.Length; i++)
    {
        int sz = icoSizes[i];
        w.Write((byte)(sz >= 256 ? 0 : sz)); w.Write((byte)(sz >= 256 ? 0 : sz));
        w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
        w.Write(images[i].Length); w.Write(offset);
        offset += images[i].Length;
    }
    foreach (var img in images) w.Write(img);
}

string iconset = Path.Combine(outDir, "AppIcon.iconset");
Directory.CreateDirectory(iconset);
foreach (var (name, px) in new[] { ("icon_16x16", 16), ("icon_16x16@2x", 32), ("icon_32x32", 32), ("icon_32x32@2x", 64),
    ("icon_128x128", 128), ("icon_128x128@2x", 256), ("icon_256x256", 256), ("icon_256x256@2x", 512),
    ("icon_512x512", 512), ("icon_512x512@2x", 1024) })
    File.WriteAllBytes(Path.Combine(iconset, name + ".png"), Render(px, 0.098));

// Horizontal lockup: mark + wordmark on white
{
    int h = 240, wpx = 900;
    using var bmp = new SKBitmap(wpx, h);
    using var c = new SKCanvas(bmp);
    c.Clear(SKColors.White);
    c.Save(); c.Translate(30, 30); c.Scale(1.8f); DrawMark(c, 180); c.Restore();
    using var tf = SKTypeface.FromFamilyName("Helvetica Neue", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
    using var text = new SKPaint { IsAntialias = true, Color = SKColor.Parse("#1E1B2E"), TextSize = 120, Typeface = tf };
    c.DrawText("Tapline", 250, 162, text);
    using var img = SKImage.FromBitmap(bmp);
    File.WriteAllBytes(Path.Combine(outDir, "tapline-lockup.png"), img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
}

File.WriteAllText(Path.Combine(outDir, "tapline.svg"), """
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100" width="512" height="512">
  <defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#6D4AFF"/><stop offset="1" stop-color="#14A394"/></linearGradient></defs>
  <rect width="100" height="100" rx="27" fill="url(#g)"/>
  <path d="M20 60H80" stroke="#fff" stroke-width="7.5" stroke-linecap="round"/>
  <path d="M50 13C50 13 38.5 26 38.5 34.5A11.5 11.5 0 0 0 61.5 34.5C61.5 26 50 13 50 13Z" fill="#fff"/>
  <circle cx="50" cy="60" r="9.5" fill="#fff"/>
  <circle cx="50" cy="60" r="6.2" fill="none" stroke="#5B3FE0" stroke-width="3.6"/>
</svg>
""");
Console.WriteLine("Tapline icons written to " + outDir);
