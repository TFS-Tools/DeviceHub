using System.IO;
using System.Windows;
using System.Windows.Media;
using DeviceHub.Core;

namespace DeviceHub.App;

public partial class App : System.Windows.Application
{
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;

    public static bool LaunchedMinimized { get; private set; }

    public static void ApplyTheme(string? theme)
    {
        var light = string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase);
        var colors = light
            ? new Dictionary<string, Color>
            {
                ["Bg"] = Color.FromRgb(246, 247, 249),
                ["Panel"] = Color.FromRgb(255, 255, 255),
                ["Card"] = Color.FromRgb(255, 255, 255),
                ["Input"] = Color.FromRgb(255, 255, 255),
                ["Ink"] = Color.FromRgb(26, 28, 31),
                ["Muted"] = Color.FromRgb(94, 101, 112),
                ["Accent"] = Color.FromRgb(47, 111, 237),
                ["Warn"] = Color.FromRgb(244, 214, 196),
                ["Line"] = Color.FromRgb(222, 225, 230),
                ["Control"] = Color.FromRgb(232, 234, 238),
                ["ControlOn"] = Color.FromRgb(210, 236, 220),
                ["Applied"] = Color.FromRgb(210, 236, 220),
                ["Saved"] = Color.FromRgb(232, 234, 238),
            }
            : new Dictionary<string, Color>
            {
                ["Bg"] = Color.FromRgb(22, 23, 26),
                ["Panel"] = Color.FromRgb(31, 33, 38),
                ["Card"] = Color.FromRgb(38, 40, 46),
                ["Input"] = Color.FromRgb(44, 47, 54),
                ["Ink"] = Color.FromRgb(243, 244, 246),
                ["Muted"] = Color.FromRgb(154, 160, 168),
                ["Accent"] = Color.FromRgb(107, 155, 255),
                ["Warn"] = Color.FromRgb(138, 59, 18),
                ["Line"] = Color.FromRgb(52, 55, 62),
                ["Control"] = Color.FromRgb(50, 53, 60),
                ["ControlOn"] = Color.FromRgb(46, 107, 69),
                ["Applied"] = Color.FromRgb(30, 90, 55),
                ["Saved"] = Color.FromRgb(50, 53, 60),
            };

        foreach (var pair in colors)
            Current.Resources[pair.Key] = new SolidColorBrush(pair.Value);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        base.OnStartup(e);
        LaunchedMinimized = e.Args.Any(arg => arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (e.Args.Contains("--probe"))
        {
            var text = Probe.Run();
            var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "bringup.md"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            Console.WriteLine(text);
            Shutdown(0);
            return;
        }

        if (e.Args.Contains(ServiceSetup.InstallArgument) || e.Args.Contains(ServiceSetup.RemoveArgument))
        {
            Shutdown(e.Args.Contains(ServiceSetup.InstallArgument) ? ServiceSetup.Install(AppContext.BaseDirectory) : ServiceSetup.Remove());
            return;
        }

        _mutex = SingleInstance.TryAcquire();
        if (_mutex is null)
        {
            Shutdown(0);
            return;
        }

        // The service starts the copy in its own folder with administrator rights. This
        // copy ends then, and starts on its own only when the service does not answer.
        if (!Elevation.IsAdmin && ServiceClient.Installed)
        {
            _mutex.Dispose();
            if (ServiceClient.Start(LaunchedMinimized))
            {
                Shutdown(0);
                return;
            }

            _mutex = SingleInstance.TryAcquire();
            if (_mutex is null)
            {
                Shutdown(0);
                return;
            }
        }

        _showEvent = SingleInstance.CreateShowEvent();
        _showWait = ThreadPool.RegisterWaitForSingleObject(
            _showEvent,
            (_, _) => Current?.Dispatcher.BeginInvoke(() =>
            {
                if (MainWindow is MainWindow window)
                    window.BringToFront();
            }),
            null,
            Timeout.Infinite,
            false);

        var window = new MainWindow();
        MainWindow = window;
        // After a crash nobody would look after the fans and the mouse buttons.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Serilog.Log.Fatal(args.ExceptionObject as Exception, "DeviceHub crashed.");
            window.ReleaseDevices();
        };
        window.Show();
        try
        {
            await window.StartAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Fatal(ex, "DeviceHub failed to start.");
            MessageBox.Show("DeviceHub could not start.\n" + ex.Message, "DeviceHub", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    // Windows may end the process before OnExit runs.
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel && MainWindow is MainWindow window)
            window.ShutdownHub();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showWait?.Unregister(null);
        _showEvent?.Dispose();
        if (MainWindow is MainWindow window)
            window.ShutdownHub();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
