using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace iPhoneLink.App;

/// <summary>Draws the bubble with the number of unread messages for the tray icon and the taskbar button.</summary>
internal static class UnreadBadge
{
    private static readonly Color Bubble = Color.FromArgb(0xD1, 0x1A, 0x2A);

    /// <summary>The app's icon, with a bubble in the same corner as on the taskbar if something is unread.</summary>
    public static Icon DrawOnIcon(string iconFile, int unread, int size)
    {
        // Scaling down looks better than scaling up, so take the nearest picture in the file that is large enough.
        var picture = size <= 16 ? 16 : size <= 32 ? 32 : 48;
        using var source = new Icon(iconFile, picture, picture);
        using var app = source.ToBitmap();
        return Draw(size, g =>
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(app, new Rectangle(0, 0, size, size));
            if (unread == 0) return;
            var height = (int)Math.Round(size * 0.69);
            var width = unread > 9 ? (int)Math.Round(size * 0.88) : height;
            DrawBubble(g, unread, new Rectangle(size - width, 0, width, height), gap: size / 16f);
        });
    }

    /// <summary>Only the bubble. Windows places it on top of the taskbar button.</summary>
    public static Icon DrawAlone(int unread, int size) =>
        Draw(size, g => DrawBubble(g, unread, new Rectangle(0, 0, size, size), gap: 0));

    private static void DrawBubble(Graphics g, int unread, Rectangle area, float gap)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        if (gap > 0)
        {
            // A transparent edge separates the bubble from the icon on both light and dark taskbars.
            using var edge = Pill(RectangleF.Inflate(area, gap, gap));
            using var clear = new SolidBrush(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.FillPath(clear, edge);
            g.CompositingMode = CompositingMode.SourceOver;
        }
        using var shape = Pill(area);
        using var fill = new SolidBrush(Bubble);
        g.FillPath(fill, shape);

        // The outline of the digits is centered by what is visible, not by the font's line height.
        var text = unread > 9 ? "9+" : unread.ToString();
        using var digits = new GraphicsPath();
        using var font = new FontFamily("Segoe UI");
        digits.AddString(text, font, (int)FontStyle.Bold, 100, PointF.Empty, StringFormat.GenericTypographic);
        var bounds = digits.GetBounds();
        var scale = Math.Min(area.Height * 0.64f / bounds.Height, area.Width * 0.76f / bounds.Width);
        using var place = new Matrix();
        place.Translate(area.X + area.Width / 2f, area.Y + area.Height / 2f);
        place.Scale(scale, scale);
        place.Translate(-bounds.X - bounds.Width / 2, -bounds.Y - bounds.Height / 2);
        digits.Transform(place);
        g.FillPath(Brushes.White, digits);
    }

    private static GraphicsPath Pill(RectangleF area)
    {
        var path = new GraphicsPath();
        path.AddArc(area.X, area.Y, area.Height, area.Height, 90, 180);
        path.AddArc(area.Right - area.Height, area.Y, area.Height, area.Height, 270, 180);
        path.CloseFigure();
        return path;
    }

    private static Icon Draw(int size, Action<Graphics> draw)
    {
        using var image = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(image)) draw(g);
        using var png = new MemoryStream();
        image.Save(png, ImageFormat.Png);

        // Icon.FromHandle would not free the icon again, so it is read as an .ico file with one picture.
        using var file = new MemoryStream();
        using var writer = new BinaryWriter(file);
        foreach (var value in new short[] { 0, 1, 1 }) writer.Write(value);
        writer.Write((byte)size);
        writer.Write((byte)size);
        writer.Write((short)0);
        writer.Write((short)1);
        writer.Write((short)32);
        writer.Write((int)png.Length);
        writer.Write(22); // where the picture starts
        writer.Write(png.ToArray());
        file.Position = 0;
        return new Icon(file, size, size);
    }
}
