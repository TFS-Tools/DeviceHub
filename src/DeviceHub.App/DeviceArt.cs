using System.IO;
using DeviceHub.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace DeviceHub.App;

public static class DeviceArt
{
    public static UIElement Preview(string moduleId, Color glow, double width = 520, double height = 230, bool enabled = true, ImageSource? photo = null)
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
        var source = photo ?? (moduleId == "standard.keyboard" ? null : Source(moduleId));
        if (source is not null)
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

    private static ImageSource? _coolerMark;
    private static ImageSource? _gpuMark;
    private static ImageSource? _systemMark;
    private static ImageSource? _monitorMark;

    private static ImageSource CoolerMark() => _coolerMark ??= RenderMark(440, 216, DrawCooler);
    private static ImageSource GpuMark() => _gpuMark ??= RenderMark(440, 216, DrawGpu);
    private static ImageSource SystemMark() => _systemMark ??= RenderMark(440, 216, DrawBoard);
    private static ImageSource MonitorMark() => _monitorMark ??= RenderMark(440, 216, DrawMonitor);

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

    public static ImageSource? ProductPhoto(LiveDevice device)
    {
        if (device.Module.ModuleId == "evga.clc")
            return TryLoadOutput("clc.png") ?? TryLoadPack("clc.png") ?? TryLoadOutput("clc.jpg") ?? TryLoadPack("clc.jpg") ?? CoolerMark();
        if (device.Module.ModuleId == "asus.tuf-gpu")
            return TryLoadOutput("tuf-5080.png") ?? TryLoadPack("tuf-5080.png") ?? GpuMark();
        if (device.Module.ModuleId == "common.system")
            return SystemMark();
        if (device.Module.ModuleId == "asus.monitor")
            return MonitorMark();
        if (!device.Module.IsKeyboard())
            return null;
        var product = device.Record.Product + " " + device.Record.Nickname + " " + device.Hardware.Product;
        if (device.Module.OfficialName(device.Record.VendorId, device.Record.ProductId) is { } known
                && known.Contains("K200", StringComparison.OrdinalIgnoreCase)
            || product.Contains("K200", StringComparison.OrdinalIgnoreCase))
            return TryLoadOutput("k200.jpg") ?? TryLoadPack("k200.jpg");

        var slug = new string((device.Record.Product + "-" + device.Record.ProductId.ToString("X4"))
            .Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').ToArray());
        return TryLoadOutput(slug + ".jpg") ?? TryLoadOutput(slug + ".png")
            ?? TryLoadOutput(device.Record.VendorId.ToString("X4") + "_" + device.Record.ProductId.ToString("X4") + ".jpg");
    }

    public static ImageSource Source(string moduleId, string? viewId = null)
    {
        try
        {
            if (moduleId == "logitech.g604" && viewId is "top" or "side" or "front")
            {
                var file = viewId == "side" ? "g604-side.png" : "g604-top.png";
                return TryLoadOutput(file) ?? TryLoadPack(file) ?? LoadPack("g604.jpg");
            }

            if (moduleId == "corsair.void-pro" && viewId is "top" or "side" or "front")
                return TryLoadOutput("void-elite-side.png") ?? TryLoadPack("void-elite-side.png") ?? LoadPack("void-elite-side.png");

            var installed = InstalledImage(moduleId, viewId);
            if (installed is not null)
                return installed;

            if (moduleId == "evga.clc")
                return TryLoadOutput("clc.png") ?? TryLoadPack("clc.png") ?? TryLoadOutput("clc.jpg") ?? TryLoadPack("clc.jpg") ?? CoolerMark();
            if (moduleId == "asus.tuf-gpu")
                return TryLoadOutput("tuf-5080.png") ?? TryLoadPack("tuf-5080.png") ?? GpuMark();
            if (moduleId == "common.system")
                return SystemMark();
            if (moduleId == "asus.monitor")
                return MonitorMark();
            if (moduleId == "standard.keyboard")
                return TryLoadOutput("k200.jpg") ?? TryLoadPack("k200.jpg") ?? LoadPack("k200.jpg");

            var fallback = moduleId switch
            {
                "corsair.void-pro" => "void-elite.png",
                "logitech.g604" => "g604-top.png",
                _ => "g604.jpg",
            };
            return TryLoadPack(fallback) ?? TryLoadOutput(fallback) ?? LoadPack("g604.jpg");
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Artwork for {Module} {View} was not loaded.", moduleId, viewId);
            return LoadPack("g604.jpg");
        }
    }

    private static ImageSource? InstalledImage(string moduleId, string? viewId)
    {
        try
        {
            if (moduleId == "corsair.void-pro")
            {
                var local = viewId is "top" or "side" or "front"
                    ? TryLoadOutput("void-elite-side.png") ?? TryLoadPack("void-elite-side.png")
                    : TryLoadOutput("void-elite.png") ?? TryLoadPack("void-elite.png");
                if (local is not null)
                    return local;
            }

            if (moduleId == "logitech.g604")
            {
                var root = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LGHUB");
                if (Directory.Exists(root))
                {
                    var name = viewId == "side" ? "side.png" : viewId is "top" or "front" ? "front.png" : "g604.png";
                    var match = Directory.EnumerateFiles(root, name, SearchOption.AllDirectories)
                        .FirstOrDefault(path => path.Contains("g604", StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        return LoadFile(match);
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Installed artwork for {Module} was not loaded.", moduleId);
        }

        return null;
    }

    private static ImageSource LoadFile(string path)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(path);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static ImageSource? TryLoadOutput(string file)
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", file);
        return File.Exists(path) ? LoadFile(path) : null;
    }

    private static ImageSource? TryLoadPack(string file)
    {
        try
        {
            return LoadPack(file);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Pack artwork {File} was not found.", file);
            return null;
        }
    }

    private static ImageSource LoadPack(string file)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri($"pack://application:,,,/Assets/{file}", UriKind.Absolute);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
