using System.Drawing.Drawing2D;

namespace SnipLite;

internal static class FluentDrawing
{
    public static void Toolbar(Graphics graphics, RectangleF bounds, float scale)
    {
        var palette = AppTheme.Current;
        Surface(graphics, bounds, 8 * scale, palette.Card, palette.Border);
    }

    public static void Surface(Graphics graphics, RectangleF bounds, float radius, Color? fill, Color? border = null)
    {
        if (border.HasValue) bounds.Inflate(-.5f, -.5f);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        using var path = Rounded(bounds, radius);
        var smoothing = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        try
        {
            if (fill is Color surface)
            {
                using var brush = new SolidBrush(surface);
                graphics.FillPath(brush, path);
            }
            if (border is Color edge)
            {
                using var pen = new Pen(edge);
                graphics.DrawPath(pen, path);
            }
        }
        finally { graphics.SmoothingMode = smoothing; }
    }

    public static void ClipToRoundedBounds(Control control, float radius)
    {
        var bounds = control.ClientRectangle;
        if (bounds.Width < 2 || bounds.Height < 2)
        {
            control.Region = null;
            return;
        }

        using var path = Rounded(bounds, radius);
        control.Region = new Region(path);
    }

    public static GraphicsPath Rounded(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Max(1, Math.Min(radius * 2, Math.Min(rect.Width, rect.Height)));
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
