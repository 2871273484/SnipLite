using System.Drawing.Imaging;

namespace SnipLite;

internal static class ScreenCapture
{
    /// <summary>Copies a region in physical screen coordinates. The caller owns the returned bitmap.</summary>
    public static Bitmap Capture(Rectangle bounds, PixelFormat format, bool includeCursor = false)
    {
        var image = new Bitmap(bounds.Width, bounds.Height, format);
        try
        {
            using var graphics = Graphics.FromImage(image);
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            if (includeCursor) Win32.DrawCursor(graphics, bounds.Location);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }
}
