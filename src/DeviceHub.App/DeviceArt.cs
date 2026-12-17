using System.Collections.Concurrent;
using System.IO;
using DeviceHub.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace DeviceHub.App;

// Shows the pictures that the modules bring along.
public static class DeviceArt
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Pictures = new(StringComparer.OrdinalIgnoreCase);

    public static UIElement Preview(LiveDevice device, Color glow, double width = 520, double height = 230, bool enabled = true)
    {
        var plate = new Grid { Width = width, Height = height };
        plate.Children.Add(new Ellipse
        {
            Width = width * 0.72,
            Height = height * 0.72,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new RadialGradientBrush(Color.FromArgb(enabled ? (byte)110 : (byte)40, glow.R, glow.G, glow.B), Colors.Transparent),
            IsHitTestVisible = false,
        });
        if (Picture(device) is { } source)
        {
            plate.Children.Add(new Image
            {
                Source = enabled ? source : Grey(source),
                Stretch = Stretch.Uniform,
                Opacity = enabled ? 1 : 0.55,
            });
        }
        return plate;
    }

    // The module's picture, else one the user put into the Assets folder, else a simple drawing.
    public static ImageSource? Picture(LiveDevice device, string? viewId = null)
    {
        var product = string.Join(" ", device.Record.Product, device.Record.Nickname, device.Hardware.Product,
            device.Module.OfficialName(device.Record.VendorId, device.Record.ProductId));
        foreach (var name in ModuleParts.Surface(device.Module)?.Pictures(viewId, product) ?? [])
        {
            if (Pictures.GetOrAdd(device.Module.ModuleId + " " + name, _ => Load(device.Module, name)) is { } picture)
                return picture;
        }

        var slug = new string((device.Record.Product + "-" + device.Record.ProductId.ToString("X4"))
            .Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').ToArray());
        foreach (var file in new[] { slug + ".jpg", slug + ".png", device.Record.VendorId.ToString("X4") + "_" + device.Record.ProductId.ToString("X4") + ".jpg" })
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", file);
            if (File.Exists(path) && Pictures.GetOrAdd(path, _ => Load(device.Module, path)) is { } own)
                return own;
        }

        return Pictures.GetOrAdd("role " + device.Module.Caps().Role, _ => device.Module.Caps().Role switch
        {
            "cooler" => RenderMark(440, 216, DrawCooler),
            "gpu" => RenderMark(440, 216, DrawGpu),
            "system" => RenderMark(440, 216, DrawBoard),
            "monitor" => RenderMark(440, 216, DrawMonitor),
            _ => null,
        });
    }

    private static ImageSource? Load(LoadedModule module, string name)
    {
        try
        {
            using var stream = System.IO.Path.IsPathRooted(name)
                ? File.Exists(name) ? File.OpenRead(name) : null
                : ModuleParts.Picture(module, name);
            if (stream is null)
                return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Picture {Name} of {Module} was not loaded.", name, module.ModuleId);
            return null;
        }
    }

    private static ImageSource RenderMark(int width, int height, Action<DrawingContext, double, double> paint)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            paint(dc, width, height);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void DrawCooler(DrawingContext dc, double width, double height)
    {
        var pump = new Point(width * 0.34, height * 0.52);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(28, 32, 38)), null, pump, 70, 70);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(18, 20, 24)), new Pen(new SolidColorBrush(Color.FromRgb(46, 186, 176)), 7), pump, 52, 52);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(38, 44, 52)), null, pump, 28, 28);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(90, 220, 210)), null, pump, 6, 6);
        var hose = new Pen(new SolidColorBrush(Color.FromRgb(52, 58, 66)), 11) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var top = new StreamGeometry();
        using (var sink = top.Open())
        {
            sink.BeginFigure(new Point(pump.X + 46, pump.Y - 18), false, false);
            sink.BezierTo(new Point(width * 0.62, height * 0.18), new Point(width * 0.78, height * 0.22), new Point(width * 0.88, height * 0.34), true, false);
        }
        top.Freeze();
        var bottom = new StreamGeometry();
        using (var sink = bottom.Open())
        {
            sink.BeginFigure(new Point(pump.X + 46, pump.Y + 18), false, false);
            sink.BezierTo(new Point(width * 0.64, height * 0.78), new Point(width * 0.80, height * 0.72), new Point(width * 0.88, height * 0.58), true, false);
        }
        bottom.Freeze();
        dc.DrawGeometry(null, hose, top);
        dc.DrawGeometry(null, hose, bottom);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(36, 40, 46)), new Pen(new SolidColorBrush(Color.FromRgb(70, 76, 84)), 1), new Rect(width * 0.78, height * 0.28, 48, 70), 4, 4);
    }

    private static void DrawGpu(DrawingContext dc, double width, double height)
    {
        var card = new Rect(width * 0.08, height * 0.28, width * 0.84, height * 0.46);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(22, 24, 28)), new Pen(new SolidColorBrush(Color.FromRgb(196, 154, 68)), 2), card, 8, 8);
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(196, 154, 68)), null, new Rect(card.X, card.Y, 10, card.Height));
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(32, 36, 42)), new Pen(new SolidColorBrush(Color.FromRgb(90, 96, 104)), 3), new Point(card.X + 78, card.Y + card.Height / 2), 28, 28);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(32, 36, 42)), new Pen(new SolidColorBrush(Color.FromRgb(90, 96, 104)), 3), new Point(card.X + 148, card.Y + card.Height / 2), 28, 28);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(48, 52, 58)), null, new Rect(card.Right - 36, card.Y + 14, 22, 18), 3, 3);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(48, 52, 58)), null, new Rect(card.Right - 36, card.Y + 38, 22, 18), 3, 3);
    }

    private static void DrawBoard(DrawingContext dc, double width, double height)
    {
        var board = new Rect(width * 0.08, height * 0.18, width * 0.84, height * 0.64);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(24, 56, 42)), new Pen(new SolidColorBrush(Color.FromRgb(70, 120, 92)), 2), board, 10, 10);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(36, 40, 46)), new Pen(new SolidColorBrush(Color.FromRgb(140, 148, 156)), 1), new Rect(board.X + 28, board.Y + 22, 92, 92), 8, 8);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(52, 58, 66)), null, new Rect(board.X + 140, board.Y + 28, 46, 18), 2, 2);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(52, 58, 66)), null, new Rect(board.X + 194, board.Y + 28, 46, 18), 2, 2);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(196, 154, 68)), null, new Rect(board.X + 140, board.Y + 62, 160, 14), 2, 2);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(196, 154, 68)), null, new Rect(board.X + 140, board.Y + 84, 160, 14), 2, 2);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(32, 36, 42)), new Pen(new SolidColorBrush(Color.FromRgb(90, 96, 104)), 1), new Rect(board.Right - 78, board.Y + 26, 48, 86), 4, 4);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(18, 20, 24)), new Pen(new SolidColorBrush(Color.FromRgb(80, 88, 96)), 2), new Point(board.X + 18, board.Y + 18), 6, 6);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(18, 20, 24)), new Pen(new SolidColorBrush(Color.FromRgb(80, 88, 96)), 2), new Point(board.Right - 18, board.Y + 18), 6, 6);
    }

    private static void DrawMonitor(DrawingContext dc, double width, double height)
    {
        var screen = new Rect(width * 0.14, height * 0.16, width * 0.72, height * 0.52);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(22, 24, 28)), new Pen(new SolidColorBrush(Color.FromRgb(196, 154, 68)), 2), screen, 8, 8);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(18, 42, 56)), null, new Rect(screen.X + 10, screen.Y + 10, screen.Width - 20, screen.Height - 20), 4, 4);
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(70, 76, 84)), null, new Rect(width * 0.47, screen.Bottom, 12, 22));
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(36, 40, 46)), null, new Rect(width * 0.34, screen.Bottom + 20, width * 0.32, 10), 3, 3);
    }

    private static ImageSource Grey(ImageSource source)
    {
        if (source is not BitmapSource bitmap)
            return source;
        try
        {
            if (bitmap.CanFreeze && !bitmap.IsFrozen)
                bitmap.Freeze();
            var grey = new FormatConvertedBitmap(bitmap, PixelFormats.Gray8, BitmapPalettes.Gray256, 0);
            grey.Freeze();
            return grey;
        }
        catch
        {
            return source;
        }
    }
}
