using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace DeviceHub.App;

internal static class TrayIcons
{
    internal readonly record struct Cell(int? Percent, bool Charging);

    internal static Icon Draw(IReadOnlyList<Cell> cells, string style, bool horizontal)
    {
        var shown = cells.Where(cell => cell.Percent is not null).Take(5).ToList();
        if (shown.Count == 0)
            return ProgramIcon();

        const int canvas = 32;
        using var bitmap = new Bitmap(canvas, canvas, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            graphics.Clear(Color.Transparent);
            var boxes = Fit(shown.Count, canvas, style, shown.Any(cell => cell.Charging));
            for (var index = 0; index < shown.Count; index++)
                DrawCell(graphics, boxes[index], shown[index], style);
        }

        if (horizontal)
            bitmap.RotateFlip(RotateFlipType.Rotate90FlipNone);

        return IconFrom(bitmap);
    }

    private static List<RectangleF> Fit(int count, int canvas, string style, bool charging)
    {
        var gap = count > 1 ? 2f : 0f;
        var bolt = charging && !style.Equals("Percent", StringComparison.OrdinalIgnoreCase) ? canvas * 0.22f : 0f;
        float cellWidth;
        float cellHeight;
        if (style.Equals("Percent", StringComparison.OrdinalIgnoreCase))
        {
            cellWidth = (canvas - (gap * (count - 1))) / count;
            cellHeight = canvas;
        }
        else if (style.Equals("Line", StringComparison.OrdinalIgnoreCase))
        {
            cellHeight = canvas - bolt;
            cellWidth = (canvas - (gap * (count - 1))) / count;
        }
        else
        {
            const float ratio = 0.54f;
            cellHeight = canvas - bolt;
            cellWidth = cellHeight * ratio;
            var used = (cellWidth * count) + (gap * (count - 1));
            if (used > canvas)
            {
                cellWidth = (canvas - (gap * (count - 1))) / count;
                cellHeight = cellWidth / ratio;
            }
        }

        var total = (cellWidth * count) + (gap * (count - 1));
        var x = (canvas - total) / 2f;
        var y = canvas - cellHeight - 0.5f;
        var boxes = new List<RectangleF>(count);
        for (var index = 0; index < count; index++)
        {
            boxes.Add(new RectangleF(x, y, cellWidth, cellHeight));
            x += cellWidth + gap;
        }

        return boxes;
    }

    internal static int ChargeBand(int percent) => Math.Clamp(percent, 0, 100) switch
    {
        0 => 0,
        <= 12 => 1,
        <= 40 => 2,
        <= 70 => 3,
        _ => 4,
    };

    internal static Color Level(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        var green = Color.FromArgb(99, 212, 63);
        var yellow = Color.FromArgb(255, 196, 0);
        var red = Color.FromArgb(120, 16, 18);
        if (percent < 10)
            return red;
        if (percent < 25)
            return Mix(red, yellow, (percent - 10) / 15d);
        return Mix(yellow, green, (percent - 25) / 75d);
    }

    private static void DrawCell(Graphics graphics, RectangleF box, Cell cell, string style)
    {
        var percent = cell.Percent ?? 0;
        if (style.Equals("Percent", StringComparison.OrdinalIgnoreCase))
        {
            DrawPercent(graphics, box, percent);
            return;
        }

        if (style.Equals("Line", StringComparison.OrdinalIgnoreCase))
        {
            using var dim = new SolidBrush(Color.FromArgb(90, 236, 238, 242));
            graphics.FillRectangle(dim, box);
            Fill(graphics, Rectangle.Round(box), percent, inset: 0);
            if (cell.Charging)
                DrawBolt(graphics, box.X + (box.Width / 2f), box.Y - 1f, Math.Max(box.Width, box.Height));
            return;
        }

        DrawBattery(graphics, box, percent, cell.Charging);
    }

    private static void DrawBattery(Graphics graphics, RectangleF box, int percent, bool charging)
    {
        var nub = Math.Max(2f, box.Height * 0.12f);
        var body = new RectangleF(box.X, box.Y + nub, box.Width, box.Height - nub);
        var stroke = Math.Max(2f, (box.Width * 0.08f) + 1f);
        Fill(graphics, Rectangle.Round(body), percent, (int)Math.Ceiling(stroke / 2f));
        using var outline = new Pen(Color.FromArgb(236, 238, 242), stroke);
        graphics.DrawRectangle(outline, body.X, body.Y, body.Width, body.Height);
        graphics.FillRectangle(Brushes.WhiteSmoke, body.X + (body.Width / 3f), box.Y, body.Width / 3f, nub);
        if (charging)
            DrawBolt(graphics, body.X + (body.Width / 2f), body.Y + (body.Height / 2f), Math.Max(body.Width, body.Height));
    }

    private static void Fill(Graphics graphics, Rectangle body, int percent, int inset = 1)
    {
        var inner = Rectangle.Inflate(body, -inset, -inset);
        if (inner.Width <= 0 || inner.Height <= 0)
            return;
        var amount = ChargeBand(percent) / 4d;
        var fillHeight = Math.Max(1, (int)Math.Round(inner.Height * amount));
        var fill = new Rectangle(inner.X, inner.Bottom - fillHeight, inner.Width, fillHeight);

        using var brush = new SolidBrush(Level(percent));
        graphics.FillRectangle(brush, fill);
    }

    private static void DrawPercent(Graphics graphics, RectangleF box, int percent)
    {
        var text = percent.ToString();
        using var path = new GraphicsPath();
        using var family = new FontFamily("Segoe UI");
        path.AddString(text, family, (int)FontStyle.Bold, 100f, PointF.Empty, StringFormat.GenericTypographic);
        var bounds = path.GetBounds();
        if (bounds.Width < 0.01f || bounds.Height < 0.01f)
            return;

        var scale = Math.Min(box.Width / bounds.Width, box.Height / bounds.Height);
        using (var fit = new Matrix())
        {
            fit.Translate(-bounds.X, -bounds.Y);
            fit.Scale(scale, scale, MatrixOrder.Append);
            path.Transform(fit);
        }

        var placed = path.GetBounds();
        using (var center = new Matrix())
        {
            center.Translate(
                box.X + ((box.Width - placed.Width) / 2f) - placed.X,
                box.Y + ((box.Height - placed.Height) / 2f) - placed.Y);
            path.Transform(center);
        }

        using var brush = new SolidBrush(Level(percent));
        graphics.FillPath(brush, path);
    }

    private static void DrawBolt(Graphics graphics, float cx, float cy, float scale)
    {
        var unit = Math.Max(3.5f, scale * 0.22f);
        PointF[] bolt =
        [
            new(cx + (unit * 0.15f), cy - unit),
            new(cx - (unit * 0.55f), cy + (unit * 0.05f)),
            new(cx + (unit * 0.05f), cy + (unit * 0.05f)),
            new(cx - (unit * 0.15f), cy + unit),
            new(cx + (unit * 0.55f), cy - (unit * 0.05f)),
            new(cx - (unit * 0.05f), cy - (unit * 0.05f)),
        ];
        using var fill = new SolidBrush(Color.FromArgb(255, 220, 40));
        using var edge = new Pen(Color.FromArgb(30, 30, 36), 1f);
        graphics.FillPolygon(fill, bolt);
        graphics.DrawPolygon(edge, bolt);
    }

    private static Color Mix(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (int)(from.R + ((to.R - from.R) * amount)),
            (int)(from.G + ((to.G - from.G) * amount)),
            (int)(from.B + ((to.B - from.B) * amount)));
    }

    private static Icon ProgramIcon()
    {
        var path = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            using var extracted = Icon.ExtractAssociatedIcon(path);
            if (extracted is not null)
                return (Icon)extracted.Clone();
        }

        return (Icon)SystemIcons.Application.Clone();
    }

    private static Icon IconFrom(Bitmap bitmap)
    {
        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);
}
