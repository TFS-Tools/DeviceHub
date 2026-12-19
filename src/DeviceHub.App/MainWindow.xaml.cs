using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using DeviceHub.Core;
using DeviceHub.ModuleSdk;
using Forms = System.Windows.Forms;

namespace DeviceHub.App;

public partial class MainWindow : Window
{
    private readonly HubRuntime _hub = new();
    private readonly List<Forms.NotifyIcon> _icons = [];
    private readonly Dictionary<int, Action> _hotkeys = [];
    private readonly Dictionary<string, string> _heard = [];
    private readonly List<System.Windows.Threading.DispatcherTimer> _timers = [];
    private HwndSource? _source;
    private bool _allowClose;
    private string _page = "Devices";
    private string? _selectedInstance;
    private string _shownDevices = "";
    private bool _conflictWasActive;
    private System.Windows.Threading.DispatcherTimer? _statusTimer;
    private readonly Dictionary<string, string> _lastHighlight = new(StringComparer.Ordinal);
    private readonly HashSet<int> _heldKeys = [];
    private readonly Dictionary<string, long> _lampSentAt = new(StringComparer.Ordinal);
    private readonly HashSet<string> _lampModeSent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _deviceTab = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _deviceView = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string ControlId, Border Shape)>> _viewShapes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _onboardSlot = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string ControlId, DateTimeOffset Until)> _viewGlow = new(StringComparer.Ordinal);
    private System.Windows.Threading.DispatcherTimer? _viewGlowTimer;
    private System.Windows.Threading.DispatcherTimer? _lampTimer;
    private bool _lampBusy;
    private string _renderKey = "";
    private Grid? _batteryMeter;
    private System.Windows.Controls.Button? _batteryButton;
    private System.Windows.Controls.Button? _modeButton;
    private TextBlock? _modeGlyph;
    private TextBlock? _linkIcon;
    private string? _trayPreviewInstance;
    private string _trayPicture = "";
    private ContextMenu? _trayMenu;
    private Window? _trayMenuHost;
    private TextBlock? _firmwareLine;
    private TextBlock? _statLine;
    private TextBlock? _cardTitle;
    private string? _cardInstance;
    private TextBlock? _nowPlaying;
    private StackPanel? _factsPanel;
    private WrapPanel? _surroundButtons;
    private WrapPanel? _eqPresetButtons;
    private Slider[]? _eqSliders;
    private bool _micTestBusy;
    private System.Windows.Controls.Button? _spatialButton;
    private System.Windows.Controls.Button? _muteToggle;
    private string _liveSignature = "";
    private int _sliderDrag;
    private bool _fittingWindow;
    private bool _liveDirty;
    private bool _refreshHeld;
    private double _selectorOffset;
    private ScrollViewer? _selectorScroller;
    private IntPtr _keyboardHook;
    private LowLevelKeyboardProc? _keyboardProc;
    private IntPtr _mouseHook;
    private LowLevelMouseProc? _mouseProc;
    private Action<int, bool, bool>? _recordKey;
    private Action<string, bool>? _recordMouse;
    private Action<int, bool>? _recordWheel;
    private IntPtr _recordHwnd;
    private readonly HashSet<int> _recordHeld = [];
    private readonly HashSet<string> _recordButtons = new(StringComparer.Ordinal);
    private bool _macroPlaying;
    private readonly Dictionary<string, CancellationTokenSource> _macroRepeat = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _repeatEdge = new(StringComparer.Ordinal);

    public MainWindow()
    {
        App.ApplyTheme(_hub.Settings.General.Theme);
        InitializeComponent();
        foreach (var name in new[] { "General", "Equalizer APO", "Modules", "Tray", "Updates", "Security", "Logging", "Diagnostics" })
            Nav.Items.Add(name);
        Closing += OnClosing;
        StateChanged += OnWindowStateChanged;
        Loaded += (_, _) => ScheduleFitToContent();
        PreviewMouseLeftButtonUp += (_, _) => ReleaseHeldRefresh();
        PreviewMouseRightButtonUp += (_, _) => ReleaseHeldRefresh();
        SourceInitialized += (_, _) =>
        {
            _source = (HwndSource?)PresentationSource.FromVisual(this);
            _source?.AddHook(WndProc);
            RegisterInput();
        };
    }

    public async Task StartAsync()
    {
        _hub.Changed += () => Dispatcher.BeginInvoke(Refresh);
        _hub.HostActionsReady += () => Dispatcher.BeginInvoke(RunHostActions, DispatcherPriority.Send);
        _hub.QueueChanged += () => Dispatcher.BeginInvoke(PaintQueues);
        _hub.MonitorSettingsLoaded += instanceId => Dispatcher.BeginInvoke(() =>
        {
            if (_hub.Find(_selectedInstance ?? "") is not { } shown)
                return;
            if (shown.Record.InstanceId == instanceId || _hub.LinkedMembers(shown).Any(item => item.Record.InstanceId == instanceId))
                Render();
        });
        await _hub.StartAsync();
        BuildTray();
        if (App.LaunchedMinimized)
        {
            if (_hub.Settings.General.MinimizeToTray)
                HideToTray();
            else
                WindowState = WindowState.Minimized;
        }
        RefreshHotkeys();
        Refresh();
    }

    private bool _hubStopped;

    public void ShutdownHub()
    {
        if (_hubStopped)
            return;
        _hubStopped = true;
        _allowClose = true;
        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        StopAllRepeats();
        foreach (var icon in _icons)
            icon.Dispose();
        ReleaseDevices();
    }

    public void ReleaseDevices() => _hub.Shutdown(TimeSpan.FromSeconds(5));

    public void BringToFront() => RevealWindow();

    private static async void Observe(Task task, string what)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "{What} failed.", what);
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose || !_hub.Settings.General.CloseToTray)
        {
            System.Windows.Application.Current.Shutdown();
            return;
        }

        e.Cancel = true;
        HideToTray();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        if (_hub.Settings.General.MinimizeToTray)
        {
            HideToTray();
            return;
        }

        WindowState = WindowState.Minimized;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        SyncWindowButtons();
        if (WindowState == WindowState.Minimized && _hub.Settings.General.MinimizeToTray)
            HideToTray();
    }

    private void HideToTray()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        if (_icons.Count == 0)
            BuildTray();
        Hide();
    }

    private void RevealWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void SyncWindowButtons() => WindowMaxIcon.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsNav.Visibility == Visibility.Visible)
        {
            ShowDevices();
            return;
        }

        SettingsNav.Visibility = Visibility.Visible;
        SettingsButton.Background = ThemeBrush("Accent");
        if (Nav.SelectedIndex < 0)
            Nav.SelectedIndex = 0;
        else if (Nav.SelectedItem is string page)
        {
            _page = page;
            Render();
        }
    }

    private void ShowDevices()
    {
        _page = "Devices";
        SettingsNav.Visibility = Visibility.Collapsed;
        SettingsButton.Background = Brushes.Transparent;
        Render();
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsNav.Visibility != Visibility.Visible)
            return;
        if (Nav.SelectedItem is string page)
        {
            _page = page;
            Render();
        }
    }

    private void ReleaseHeldRefresh()
    {
        if (!_refreshHeld)
            return;
        _refreshHeld = false;
        Dispatcher.BeginInvoke(Refresh, DispatcherPriority.Background);
    }

    private void Refresh()
    {
        if (_hubStopped)
            return;
        if (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed)
        {
            _refreshHeld = true;
            return;
        }
        EqualizerApo.ConfiguredDirectory = _hub.Settings.General.EqualizerApoDirectory;
        if (_sliderDrag > 0)
            return;
        var conflicts = _hub.Conflicts;
        var holding = _hub.Devices.Any(item =>
            item.ModuleActive
            && item.Session is { IsOpen: true }
            && conflicts.Any(conflict => conflict.Concerns(item.Record)));
        Banner.Visibility = holding || _hub.Devices.Any(item => item.ModuleActive && item.CollectionBusy) ? Visibility.Visible : Visibility.Collapsed;
        BannerActions.Children.Clear();
        if (holding)
        {
            var names = conflicts.Select(item => item.Product).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            BannerText.Text = names.Count == 1
                ? names[0] + " is running. DeviceHub still holds the device."
                : string.Join(" and ", names) + " are running. DeviceHub still holds the devices.";
            var effects = conflicts.Select(item => item.Effect).Where(text => text.Length > 0).Distinct().ToList();
            if (effects.Count > 0)
                BannerText.Text = string.Join(" and ", names) + (names.Count == 1 ? " is" : " are") + " running. " + string.Join(" ", effects);
            foreach (var maker in conflicts.Select(item => item.Manufacturer).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var close = new System.Windows.Controls.Button { Content = "Close " + maker, MinWidth = 88 };
                close.Click += (_, _) =>
                {
                    ShowApply(new ApplyResult(false, false, _hub.CloseVendorSoftware(maker)));
                };
                BannerActions.Children.Add(close);
            }

            _conflictWasActive = true;
        }
        else if (_hub.Devices.Any(item => item.ModuleActive && item.CollectionBusy))
        {
            BannerText.Text = "A device is in use by another program. " + string.Join(" ", _hub.Devices.Where(item => item.ModuleActive && item.CollectionBusy).Select(item => item.LastError));
        }
        else if (_conflictWasActive)
        {
            _conflictWasActive = false;
        }

        var prompt = _hub.ConsumePrompt();
        if (!string.IsNullOrWhiteSpace(prompt) && _hub.Settings.Tray.Toasts && !IsBatteryPrompt(prompt))
            ShowBalloon(prompt);
        PaintBatteryBanner();
        UpdateTray();
        PlayPrompts();
        if (_hub.Settings.General.Paused)
        {
            StopAllRepeats();
        }
        RunHostActions();
        EnsureLampPlayer();
        // A game in front used to freeze this page, so the new report rate only
        // appeared for a moment when DeviceHub became the active window again.
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            _liveDirty = true;
            return;
        }

        UpdateLiveDevice();
        if (_page != "Devices")
            return;
        var signature = DeviceSignature();
        if (signature == _shownDevices)
            return;
        _shownDevices = signature;
        Render();
    }

    private string DeviceSignature() =>
        _hub.Settings.General.ShowHiddenDevices + "|"
        + _hub.Settings.General.SelectorRows + "|"
        + string.Join(",", _hub.Settings.General.DeviceOrder)
        + "|" + string.Join(",", _hub.Settings.General.SelectorHidden)
        + "|" + string.Join("|", _hub.Devices.Select(item =>
            item.Record.InstanceId + ":" + item.Record.Nickname + ":" + item.Record.Enabled + ":" + item.Snapshot.Connected + ":" + item.VendorHeld + ":" + item.Hidden
            + ":" + item.Present + ":" + (_hub.IsSelectorHidden(item.Record.InstanceId) ? "1" : "0")
            + ":" + (item.Snapshot.Values.TryGetValue("dpi", out var dpi) ? dpi : "")
            + ":" + (_hub.ActiveProfile(item)?.Settings.TryGetValue("dpiIndex", out var index) == true ? index.ToString() : "")
            + ":" + item.Record.ActiveProfileId
            + ":" + item.Module.Catalog.Pages.Count(page => PageIsReady(item, page))));

    // The page is not rebuilt while a slider is held, and the value goes out once,
    // on release.
    private void WatchSlider(Slider slider, Action commit) =>
        SliderRelease.Attach(slider, held => _sliderDrag = Math.Max(0, _sliderDrag + (held ? 1 : -1)), commit);

    private void Render()
    {
        RememberSelectorOffset();
        _selectorScroller = null;
        foreach (var timer in _timers)
            timer.Stop();
        _timers.Clear();
        _viewShapes.Clear();
        if (_page == "Devices")
            _shownDevices = DeviceSignature();
        _cardInstance = null;
        var key = _page + "|" + _selectedInstance;
        var keepPlace = key == _renderKey;
        var offset = keepPlace ? PageHost.VerticalOffset : 0;
        _renderKey = key;
        _hub.NoteView(_page == "Devices" ? _selectedInstance : null,
            _selectedInstance is { } shown && _deviceTab.TryGetValue(shown, out var tab) ? tab : null);
        try
        {
            Page.Content = _page switch
            {
                "Devices" => DevicesPage(),
                "Equalizer APO" => EqualizerApoPage(),
                "Modules" => ModulesPage(),
                "Tray" => TrayPage(),
                "Updates" => UpdatesPage(),
                "Security" => SecurityPage(),
                "Logging" => LoggingPage(),
                "Diagnostics" => DiagnosticsPage(),
                _ => GeneralPage(),
            };
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "The {Page} page was not built.", _page);
            Page.Content = new TextBlock
            {
                Text = "This page could not be built. " + ex.Message,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            };
        }
        if (keepPlace)
        {
            PageHost.ScrollToVerticalOffset(offset);
            Dispatcher.BeginInvoke(() => PageHost.ScrollToVerticalOffset(offset));
        }
        else
        {
            _fitPasses = 0;
            _fitSeen = 0;
            _fitPending = true;
        }
        if (_fitPending)
            ScheduleFitToContent();
    }

    private void ScheduleFitToContent()
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed)
        {
            Dispatcher.BeginInvoke(ScheduleFitToContent, DispatcherPriority.ApplicationIdle);
            return;
        }

        Dispatcher.BeginInvoke(FlushLayout, DispatcherPriority.ApplicationIdle);
    }

    private void FlushLayout()
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed)
        {
            ScheduleFitToContent();
            return;
        }

        if (_liveDirty && IsVisible && WindowState != WindowState.Minimized)
        {
            _liveDirty = false;
            UpdateLiveDevice();
            if (_page == "Devices")
            {
                var signature = DeviceSignature();
                if (signature != _shownDevices)
                {
                    Render();
                    return;
                }
            }
        }

        FitWindowToContent();
    }

    private void RememberSelectorOffset()
    {
        if (_selectorScroller is { } scroller)
            _selectorOffset = scroller.HorizontalOffset;
    }

    private void RestoreSelectorOffset(ScrollViewer scroller)
    {
        void Apply()
        {
            scroller.UpdateLayout();
            if (scroller.ScrollableWidth <= 0)
                return;
            scroller.ScrollToHorizontalOffset(Math.Clamp(_selectorOffset, 0, scroller.ScrollableWidth));
        }

        scroller.Loaded += (_, _) => Apply();
        Dispatcher.BeginInvoke(Apply, DispatcherPriority.Loaded);
        Dispatcher.BeginInvoke(Apply, DispatcherPriority.ContextIdle);
    }

    private bool _fitPending;
    private int _fitPasses;
    private double _fitSeen;

    // The selected tab is not in the tree during the first measure, so a fit
    // started from Loaded locks the window to the tab strip. Ask again after
    // that content has been built.
    private void RequestFit()
    {
        _fitPasses = 0;
        _fitSeen = 0;
        _fitPending = true;
        Dispatcher.BeginInvoke(FitWindowToContent, DispatcherPriority.ContextIdle);
    }

    private void FitWindowToContent()
    {
        if (_fittingWindow || !IsLoaded || !IsVisible || WindowState != WindowState.Normal || !_fitPending)
            return;

        _fittingWindow = true;
        try
        {
            UpdateLayout();
            var extent = PageContentHeight();
            if (extent < 8)
            {
                if (_fitPasses++ < 6)
                    Dispatcher.BeginInvoke(FitWindowToContent, DispatcherPriority.ContextIdle);
                return;
            }

            var work = WorkAreaDip();
            var max = work.Height * 0.90;
            var chrome = Math.Max(1, ActualHeight - PageHost.ViewportHeight);
            var wanted = Math.Min(max, Math.Max(MinHeight, chrome + extent + 2));
            var top = Top;
            if (top + wanted > work.Bottom - 4)
            {
                var overflow = top + wanted - (work.Bottom - 4);
                top -= Math.Min(overflow, Math.Max(0, top - work.Top));
            }

            Top = top;
            Height = wanted;
            var grew = extent > _fitSeen + 12;
            _fitSeen = extent;
            if (grew && _fitPasses++ < 4)
            {
                _fitPending = true;
                Dispatcher.BeginInvoke(FitWindowToContent, DispatcherPriority.ApplicationIdle);
            }
            else
            {
                _fitPending = false;
                _fitPasses = 0;
                _fitSeen = 0;
            }
        }
        finally
        {
            _fittingWindow = false;
        }
    }

    private double PageContentHeight()
    {
        if (Page.Content is not FrameworkElement content)
            return PageHost.ExtentHeight;
        RealizeTabs(content);
        content.UpdateLayout();
        var width = PageHost.ViewportWidth > 1 ? PageHost.ViewportWidth : Math.Max(1, content.ActualWidth);
        content.Measure(new Size(width, double.PositiveInfinity));
        var measured = content.DesiredSize.Height;
        if (double.IsNaN(measured) || double.IsInfinity(measured))
            measured = 0;
        return Math.Max(PageHost.ExtentHeight, measured);
    }

    private static void RealizeTabs(DependencyObject root)
    {
        if (root is TabControl tabs)
        {
            tabs.ApplyTemplate();
            if (tabs.SelectedContent is FrameworkElement selected)
            {
                selected.ApplyTemplate();
                selected.UpdateLayout();
            }
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            RealizeTabs(VisualTreeHelper.GetChild(root, i));
    }

    private double OverflowWidth()
    {
        if (Page.Content is not Panel panel || PageHost.ViewportWidth <= 1)
            return 0;
        var needed = 0.0;
        foreach (var child in panel.Children.OfType<FrameworkElement>())
        {
            if (Equals(child.Tag, "device-selector"))
                continue;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            needed = Math.Max(needed, child.DesiredSize.Width);
        }

        if (needed <= 0)
            return 0;
        return needed + PageHost.Padding.Left + PageHost.Padding.Right - PageHost.ViewportWidth;
    }

    private Rect WorkAreaDip()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var screen = handle == IntPtr.Zero ? Forms.Screen.PrimaryScreen : Forms.Screen.FromHandle(handle);
        var area = (screen ?? Forms.Screen.PrimaryScreen)?.WorkingArea;
        if (area is null)
            return SystemParameters.WorkArea;
        var source = PresentationSource.FromVisual(this);
        var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var topLeft = transform.Transform(new System.Windows.Point(area.Value.Left, area.Value.Top));
        var bottomRight = transform.Transform(new System.Windows.Point(area.Value.Right, area.Value.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    private UIElement EqualizerApoPage()
    {
        var panel = Stack("Equalizer APO");
        panel.Children.Add(new TextBlock
        {
            Text = "Point this at the Equalizer APO install folder, then attach it to a playback or microphone device. The ten-band curve stays on the selected playback device.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("Muted"),
            Margin = new Thickness(0, 0, 0, 8),
        });
        panel.Children.Add(new TextBlock { Text = "Folder" });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var apo = new TextBox { Text = _hub.Settings.General.EqualizerApoDirectory, Width = 360, VerticalAlignment = VerticalAlignment.Center };
        void SaveFolder(string path)
        {
            _hub.Settings.General.EqualizerApoDirectory = path.Trim();
            EqualizerApo.ConfiguredDirectory = _hub.Settings.General.EqualizerApoDirectory;
            _hub.Save();
        }

        apo.LostFocus += (_, _) => SaveFolder(apo.Text ?? "");
        var browse = new System.Windows.Controls.Button { Content = "Browse", Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Equalizer APO folder" };
            if (!string.IsNullOrWhiteSpace(apo.Text) && Directory.Exists(apo.Text))
                dialog.InitialDirectory = apo.Text;
            if (dialog.ShowDialog() == true)
            {
                apo.Text = dialog.FolderName;
                SaveFolder(dialog.FolderName);
            }
        };
        row.Children.Add(apo);
        row.Children.Add(browse);
        panel.Children.Add(row);
        panel.Children.Add(Button("Detect Equalizer APO", () =>
        {
            EqualizerApo.ConfiguredDirectory = (apo.Text ?? "").Trim();
            var found = EqualizerApo.ConfigDirectory();
            if (found is null)
            {
                ShowApply(ApplyResult.NotApplied("Equalizer APO", "The folder was not found."));
                return Task.CompletedTask;
            }

            apo.Text = found;
            SaveFolder(found);
            ShowApply(ApplyResult.Saved("Equalizer APO") with { Text = "Equalizer APO config is " + found });
            return Task.CompletedTask;
        }));
        panel.Children.Add(new TextBlock { Text = "Device", Margin = new Thickness(0, 12, 0, 0) });
        var playbackDevices = AudioEndpoints.List().Where(item => item.Flow == "playback").ToList();
        var captureDevices = AudioEndpoints.List().Where(item => item.Flow == "capture").ToList();
        var devicePicker = new System.Windows.Controls.ComboBox { Width = 420, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var endpoint in playbackDevices.Concat(captureDevices))
            devicePicker.Items.Add(endpoint);
        devicePicker.DisplayMemberPath = nameof(AudioEndpoint.Name);
        if (playbackDevices.Count > 0)
            devicePicker.SelectedIndex = 0;
        var attachment = new TextBlock { Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 4, 0, 0) };
        void ShowAttachment()
        {
            if (devicePicker.SelectedItem is not AudioEndpoint selected)
            {
                attachment.Text = "No audio device is available.";
                return;
            }

            attachment.Text = EqualizerApo.InstalledOn(selected.Id)
                ? "Equalizer APO is attached to this device."
                : "Equalizer APO is not attached to this device.";
        }

        devicePicker.SelectionChanged += (_, _) => ShowAttachment();
        ShowAttachment();
        panel.Children.Add(devicePicker);
        panel.Children.Add(attachment);
        panel.Children.Add(Button("Install on selected device", () =>
        {
            SaveFolder(apo.Text ?? "");
            if (EqualizerApo.ConfigDirectory() is null)
            {
                ShowApply(ApplyResult.NotApplied("Equalizer APO", "Detect Equalizer APO before attaching it to a device."));
                return Task.CompletedTask;
            }

            if (devicePicker.SelectedItem is not AudioEndpoint selected)
            {
                ShowApply(ApplyResult.NotApplied("Equalizer APO", "Choose a device."));
                return Task.CompletedTask;
            }

            if (EqualizerApo.InstalledOn(selected.Id))
            {
                ShowApply(ApplyResult.Saved("Equalizer APO") with { Text = "Equalizer APO is already attached to " + selected.Name + "." });
                return Task.CompletedTask;
            }

            var setup = EqualizerApo.EnsureInstalled(selected.Id);
            ShowAttachment();
            ShowApply(setup is null
                ? ApplyResult.Saved("Equalizer APO") with { Text = "Equalizer APO is attached to " + selected.Name + "." }
                : ApplyResult.NotApplied("Equalizer APO", setup));
            return Task.CompletedTask;
        }));
        panel.Children.Add(Button("Install on all playback devices", () =>
        {
            SaveFolder(apo.Text ?? "");
            if (EqualizerApo.ConfigDirectory() is null)
            {
                ShowApply(ApplyResult.NotApplied("Equalizer APO", "Detect Equalizer APO before attaching it."));
                return Task.CompletedTask;
            }

            string? last = null;
            var attached = 0;
            foreach (var endpoint in playbackDevices)
            {
                if (EqualizerApo.InstalledOn(endpoint.Id))
                {
                    attached++;
                    continue;
                }

                last = EqualizerApo.EnsureInstalled(endpoint.Id);
                if (last is null)
                    attached++;
            }

            ShowAttachment();
            ShowApply(attached > 0
                ? ApplyResult.Saved("Equalizer APO") with { Text = "Equalizer APO is attached to " + attached + " playback devices." }
                : ApplyResult.NotApplied("Equalizer APO", last ?? "No playback device accepted Equalizer APO."));
            return Task.CompletedTask;
        }));
        panel.Children.Add(new TextBlock
        {
            Text = "EQ presets",
            Margin = new Thickness(0, 16, 0, 0),
            FontWeight = FontWeights.SemiBold,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Restore puts Flat, Bass, Treble, Vocal, Game, Movie, and Music back. Custom presets stay.",
            Foreground = (Brush)FindResource("Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });
        panel.Children.Add(Button("Restore standard EQ presets", () =>
        {
            _hub.RestoreStandardEqPresets();
            ShowApply(ApplyResult.Saved("Equalizer") with { Text = "Standard EQ presets are back and included in the volume-wheel cycle." });
            return Task.CompletedTask;
        }));
        if (_hub.Devices.FirstOrDefault(item => item.Record.Enabled) is { } anyDevice)
            panel.Children.Add(MicTestButton(anyDevice));
        return panel;
    }

    private UIElement GeneralPage()
    {
        var panel = Stack("General");
        panel.Children.Add(Check("Bright mode", string.Equals(_hub.Settings.General.Theme, "Light", StringComparison.OrdinalIgnoreCase), value =>
        {
            _hub.Settings.General.Theme = value ? "Light" : "Dark";
            _hub.Save();
            App.ApplyTheme(_hub.Settings.General.Theme);
            if (SettingsNav.Visibility == Visibility.Visible)
                SettingsButton.Background = ThemeBrush("Accent");
            UpdateTray();
            Render();
        }));
        panel.Children.Add(Check("Start with Windows", _hub.Settings.General.StartWithWindows, value =>
        {
            _hub.Settings.General.StartWithWindows = value;
            StartupRegistration.Apply(value, _hub.Settings.General.StartMinimized);
            _hub.Save();
            Render();
        }));
        if (_hub.Settings.General.StartWithWindows)
        {
            var minimized = Check("Start minimized", _hub.Settings.General.StartMinimized, value =>
            {
                _hub.Settings.General.StartMinimized = value;
                StartupRegistration.Apply(_hub.Settings.General.StartWithWindows, value);
                _hub.Save();
            });
            minimized.Margin = new Thickness(28, 0, 0, 8);
            panel.Children.Add(minimized);
        }
        panel.Children.Add(Check("Minimize to tray", _hub.Settings.General.MinimizeToTray, value =>
        {
            _hub.Settings.General.MinimizeToTray = value;
            _hub.Save();
            BuildTray();
        }));
        panel.Children.Add(Check("Close to tray", _hub.Settings.General.CloseToTray, value =>
        {
            _hub.Settings.General.CloseToTray = value;
            _hub.Save();
            BuildTray();
        }));
        panel.Children.Add(Check("Pause macros and automatic profiles", _hub.Settings.General.Paused, value =>
        {
            _hub.Settings.General.Paused = value;
            _hub.Save();
        }));
        panel.Children.Add(Check("Show devices in multiple rows", _hub.Settings.General.SelectorRows, value =>
        {
            _hub.Settings.General.SelectorRows = value;
            _hub.Save();
            Render();
        }));
        panel.Children.Add(new TextBlock { Text = "Global pause hotkey" });
        panel.Children.Add(HotkeyBox(_hub.Settings.General.PauseHotkey, value =>
        {
            _hub.Settings.General.PauseHotkey = value;
            _hub.Save();
            RefreshHotkeys();
        }));

        return panel;
    }

    private UIElement DevicesPage()
    {
        var panel = new StackPanel();
        var visible = SelectorDevices().ToList();
        if (visible.All(item => item.Record.InstanceId != _selectedInstance))
            _selectedInstance = visible.FirstOrDefault()?.Record.InstanceId;
        if (_hub.NeedsClaimReview)
            panel.Children.Add(ClaimDevicesCard());
        if (_hub.PendingAdoptFrom is { } fromId && _hub.PendingAdoptTo is { } toId)
            panel.Children.Add(AdoptDeviceCard(fromId, toId));
        panel.Children.Add(DeviceGallery());
        if (visible.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = _hub.Settings.General.ShowHiddenDevices
                    ? "No HID device matched a loaded module."
                    : "No module has claimed a connected device.",
            });
            return panel;
        }

        var selected = visible.First(item => item.Record.InstanceId == _selectedInstance);
        try
        {
            panel.Children.Add(DeviceCard(selected));
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Device card was not built for {Instance}", selected.Record.InstanceId);
            panel.Children.Add(new TextBlock
            {
                Text = selected.Record.Nickname + " could not be shown. " + ex.Message,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });
        }
        return panel;
    }

    private IEnumerable<LiveDevice> SelectorDevices() => _hub.DevicesForSelector();

    private UIElement NowPlayingStrip(LiveDevice device)
    {
        _nowPlaying = new TextBlock
        {
            Text = NowPlayingText(device),
            Foreground = ThemeBrush("Muted"),
            FontSize = 14,
        };
        return new Border
        {
            Background = ThemeBrush("Panel"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 0, 0, 10),
            Child = _nowPlaying,
        };
    }

    private string NowPlayingText(LiveDevice device)
    {
        var profile = _hub.ActiveProfile(device);
        var name = string.IsNullOrWhiteSpace(profile?.Name) ? "Default" : profile!.Name;
        return "Playing · " + name;
    }

    private void PaintBatteryBanner()
    {
        ClearRecoveredBatteryDismissals();
        var text = LowBatteryLines();
        BatteryBanner.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        BatteryBannerText.Text = text;
    }

    private void BatteryBannerClose_Click(object sender, RoutedEventArgs e)
    {
        foreach (var device in _hub.Devices.Where(device => IsLowBattery(device)))
        {
            if (!_hub.Settings.Tray.DismissedLowBatteries.Contains(device.Record.InstanceId, StringComparer.OrdinalIgnoreCase))
                _hub.Settings.Tray.DismissedLowBatteries.Add(device.Record.InstanceId);
        }

        _hub.Save();
        PaintBatteryBanner();
    }

    private void ClearRecoveredBatteryDismissals()
    {
        var keep = _hub.Settings.Tray.DismissedLowBatteries
            .Where(id => _hub.Find(id) is { } device && IsLowBattery(device, ignoreDismissed: true))
            .ToList();
        if (keep.Count == _hub.Settings.Tray.DismissedLowBatteries.Count
            && keep.All(id => _hub.Settings.Tray.DismissedLowBatteries.Contains(id, StringComparer.OrdinalIgnoreCase)))
            return;
        _hub.Settings.Tray.DismissedLowBatteries = keep;
        _hub.Save();
    }

    private string LowBatteryLines()
    {
        var lines = _hub.Devices
            .Where(device => IsLowBattery(device))
            .Select(device => device.Record.Nickname + " battery " + device.Snapshot.BatteryPercent + "%")
            .ToList();
        return string.Join(" · ", lines);
    }

    private bool IsLowBattery(LiveDevice device, bool ignoreDismissed = false)
    {
        if (!device.Module.HasBattery || device.Snapshot.BatteryPercent is not int percent)
            return false;
        if (percent > _hub.Settings.Tray.LowBatteryPercent)
            return false;
        if (string.Equals(device.Snapshot.BatteryStatus, "charging", StringComparison.OrdinalIgnoreCase)
            || string.Equals(device.Snapshot.BatteryStatus, "full", StringComparison.OrdinalIgnoreCase))
            return false;
        return ignoreDismissed
            || !_hub.Settings.Tray.DismissedLowBatteries.Contains(device.Record.InstanceId, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsBatteryPrompt(string text) =>
        text.Contains("battery", StringComparison.OrdinalIgnoreCase);

    private static int SnapGpuDuty(int percent)
    {
        if (percent <= 0)
            return 0;
        if (percent < 30)
            return percent < 15 ? 0 : 30;
        return Math.Clamp(percent, 30, 100);
    }

    private void ShowNotice(string text)
    {
        ApplyStatus.Visibility = Visibility.Visible;
        ApplyStatusText.Text = text;
        ApplyStatus.Background = ThemeBrush("Warn");
        _statusTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _statusTimer.Tick -= HideStatus;
        _statusTimer.Tick += HideStatus;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private UIElement ClaimDevicesCard()
    {
        var card = ClaimSurface("Claim devices", "Keep the devices you use. Ignore extra receivers and cable leftovers.");
        foreach (var device in _hub.Devices)
        {
            var instanceId = device.Record.InstanceId;
            var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right);
            var twins = _hub.Devices.Where(item => item.Module.ModuleId == device.Module.ModuleId && item.Record.InstanceId != instanceId).ToList();
            if (twins.Count > 0 && !device.Module.IsMonitor())
            {
                var same = new System.Windows.Controls.Button { Content = "Same as " + twins[0].Record.Nickname, MinWidth = 120 };
                same.Click += (_, _) =>
                {
                    _hub.AdoptDevice(twins[0].Record.InstanceId, instanceId);
                    Render();
                };
                actions.Children.Add(same);
            }

            var ignore = new System.Windows.Controls.Button { Content = "Ignore" };
            ignore.Click += (_, _) =>
            {
                _hub.IgnoreInstance(instanceId);
                Render();
            };
            actions.Children.Add(ignore);
            row.Children.Add(actions);
            row.Children.Add(new TextBlock
            {
                Text = OfficialName(device) + " · " + device.Module.DisplayName,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            card.Children.Add(row);
        }

        card.Children.Add(Button("Done — keep the rest", () =>
        {
            _hub.FinishClaimReview();
            Render();
            return Task.CompletedTask;
        }));
        return CardWrap(card);
    }

    private UIElement AdoptDeviceCard(string fromId, string toId)
    {
        var from = _hub.Find(fromId);
        var to = _hub.Find(toId);
        var card = ClaimSurface("Copy settings to this port", "This looks like a new port or receiver for a device you already have.");
        card.Children.Add(new TextBlock
        {
            Text = (to?.Record.Nickname ?? "New device") + " can take every profile from " + (from?.Record.Nickname ?? "the earlier device") + ".",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Button("Copy settings here", () =>
        {
            _hub.AdoptDevice(fromId, toId);
            _selectedInstance = toId;
            Render();
            return Task.CompletedTask;
        }));
        row.Children.Add(Button("Ignore extra card", () =>
        {
            _hub.DismissAdopt();
            Render();
            return Task.CompletedTask;
        }));
        card.Children.Add(row);
        return CardWrap(card);
    }

    private static StackPanel ClaimSurface(string title, string intro)
    {
        var card = new StackPanel();
        card.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        card.Children.Add(new TextBlock
        {
            Text = intro,
            Foreground = ThemeBrush("Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });
        return card;
    }

    private static Border CardWrap(UIElement child) =>
        new()
        {
            Child = child,
            Background = ThemeBrush("Card"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Margin = new Thickness(0, 0, 0, 12),
        };

    private UIElement DeviceCard(LiveDevice device)
    {
        _cardInstance = device.Record.InstanceId;
        var card = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        var header = new Grid
        {
            Margin = new Thickness(0, 0, 0, 4),
            MinHeight = 44,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _cardTitle = new TextBlock
        {
            Text = CardTitle(device),
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0),
        };
        header.Children.Add(_cardTitle);
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        if (device.Module.Caps().DefaultSettings.ContainsKey("storage"))
            tools.Children.Add(ModeButton(device));
        tools.Children.Add(device.Module.HasBattery ? BatteryButton(device) : MainsPowerIcon());
        if (!device.Module.IsSystem() && (_hub.LinkCandidates(device).Count > 0 || _hub.LinkedMembers(device).Count > 0))
        {
            var grouped = _hub.LinkedMembers(device).Count > 0;
            var group = HeaderIconButton(grouped
                ? "Unlink these devices so each has its own card and settings."
                : "Link other devices of this kind onto one card that shares settings.");
            group.Content = HeaderGlyph(grouped ? "\uE785" : "\uE71B", 16, grouped ? ThemeBrush("Accent") : ThemeBrush("Muted"));
            group.Click += (_, _) => ToggleDeviceLink(device);
            tools.Children.Add(group);
        }
        var link = HeaderIconButton(LinkTip(device) + ". Click to open this device's log.");
        _linkIcon = HeaderGlyph(LinkGlyph(device), 16, LinkBrush(device));
        link.Content = _linkIcon;
        link.Click += (_, _) => ShowDeviceLog(device);
        tools.Children.Add(link);
        var on = device.ModuleActive;
        var power = HeaderIconButton(on ? "Turn this module off" : "Turn this module on");
        power.Background = on ? ThemeBrush("ControlOn") : ThemeBrush("Control");
        power.Content = PowerGlyph(on ? Brushes.White : ThemeBrush("Muted"));
        power.Click += async (_, _) => await _hub.SetEnabledAsync(device.Record.InstanceId, !device.Record.Enabled);
        tools.Children.Add(power);
        Grid.SetColumn(tools, 1);
        header.Children.Add(tools);
        card.Children.Add(header);
        if (_hub.IsHidden(device))
        {
            var hidden = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };
            var restore = new System.Windows.Controls.Button { Content = "Use this device", MinWidth = 88 };
            DockPanel.SetDock(restore, Dock.Right);
            restore.Click += (_, _) =>
            {
                _hub.RestoreInstance(device.Record.InstanceId);
                _selectedInstance = device.Record.InstanceId;
                Render();
            };
            hidden.Children.Add(restore);
            hidden.Children.Add(new TextBlock
            {
                Text = "Hidden, system, or dongle interface. It is not locking HID.",
                Foreground = ThemeBrush("Muted"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            card.Children.Add(hidden);
        }
        else if (!device.Record.Enabled)
        {
            card.Children.Add(new TextBlock
            {
                Text = "This module is off. The device is released. Turn it on to lock the HID collection.",
                Foreground = ThemeBrush("Muted"),
                Margin = new Thickness(0, 0, 0, 8),
            });
        }
        else if (device.VendorHeld || device.CollectionBusy)
        {
            var vendor = _hub.Conflicts.FirstOrDefault(item => item.Concerns(device.Record));
            card.Children.Add(new TextBlock
            {
                Text = vendor is not null
                    ? vendor.Product + " still has the device. DeviceHub could not lock it. Quit that software or turn this module off."
                    : device.LastError ?? "Could not lock the device. Another program still has the HID collection.",
                Foreground = ThemeBrush("Muted"),
                Margin = new Thickness(0, 0, 0, 8),
            });
        }
        else if (!device.Module.UsesHid() && !string.IsNullOrWhiteSpace(device.LastError))
        {
            card.Children.Add(new TextBlock
            {
                Text = device.LastError,
                Foreground = ThemeBrush("Muted"),
                Margin = new Thickness(0, 0, 0, 8),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var tabs = new TabControl { Margin = new Thickness(0, 8, 0, 0), Background = ThemeBrush("Bg") };
        if (!device.Module.IsSystem())
            tabs.Items.Add(new TabItem { Header = "Profiles", Content = ProfilePane(device) });
        if (HasInteractiveDevicePage(device))
            tabs.Items.Add(new TabItem { Header = "Device", Content = DevicePage(device) });
        foreach (var page in OrderedPages(device.Module.Catalog.Pages).Where(page => PageIsReady(device, page)))
        {
            var body = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            if (page.Id is "details" or "overview")
                body.Children.Add(DeviceFactsView(device, page));
            var groupedDetails = page.Id == "details" && _hub.LinkedMembers(device).Count > 0;
            foreach (var field in page.Fields)
            {
                if (groupedDetails && field.Kind == "telemetry")
                    continue;
                if (field.Key is "overlayUp" or "overlayDown" or "overlayLeft" or "overlayRight")
                    continue;
                try
                {
                    body.Children.Add(FieldEditor(device, field));
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Field {Key} was not built for {Instance}", field.Key, device.Record.InstanceId);
                    body.Children.Add(new TextBlock
                    {
                        Text = field.Label + " could not be shown.",
                        Foreground = ThemeBrush("Muted"),
                        Margin = new Thickness(0, 2, 0, 8),
                    });
                }
            }
            tabs.Items.Add(new TabItem { Header = page.Title, Content = body });
        }

        var savedTab = _deviceTab.TryGetValue(device.Record.InstanceId, out var savedHeader)
            ? savedHeader
            : device.Module.IsSystem() ? "CPU" : "Profiles";
        var match = tabs.Items.OfType<TabItem>().FirstOrDefault(item => item.Header as string == savedTab);
        if (match is not null)
            tabs.SelectedItem = match;
        tabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, tabs) || tabs.SelectedItem is not TabItem item || item.Header is not string title)
                return;
            _deviceTab[device.Record.InstanceId] = title;
            _hub.NoteView(device.Record.InstanceId, title);
            if (title is "Details" or "Overview")
                PaintFacts(device);
            RequestFit();
        };
        tabs.Loaded += (_, _) => RequestFit();

        card.Children.Add(tabs);
        return new Border
        {
            Child = card,
            Background = ThemeBrush("Card"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Margin = new Thickness(0, 0, 0, 12),
        };
    }

    private UIElement ProfilePane(LiveDevice device)
    {
        var card = new StackPanel();
        card.Children.Add(new TextBlock { Text = "Changes are stored in the active profile as you make them.", Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 0, 0, 8) });
        var profiles = _hub.Profiles(device.Record.InstanceId);
        var combo = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var profile in profiles)
            combo.Items.Add(profile);
        combo.DisplayMemberPath = "Name";
        combo.SelectedItem = profiles.FirstOrDefault(profile => profile.Id == device.Record.ActiveProfileId);
        combo.SelectionChanged += async (_, _) =>
        {
            if (combo.SelectedItem is ProfileDocument profile && profile.Id != device.Record.ActiveProfileId)
            {
                ShowApply(await _hub.SwitchProfileAsync(device.Record.InstanceId, profile.Id));
            }
        };
        card.Children.Add(combo);
        var manage = new WrapPanel();
        manage.Children.Add(Button("New profile", () =>
        {
            _hub.CreateProfile(device.Record.InstanceId, "Profile");
            Render();
            return Task.CompletedTask;
        }));
        manage.Children.Add(Button("Duplicate", async () =>
        {
            var id = device.Record.ActiveProfileId;
            _hub.DuplicateProfile(device.Record.InstanceId, id);
            await Task.CompletedTask;
            Render();
        }));
        manage.Children.Add(Button("Delete", () =>
        {
            if (System.Windows.MessageBox.Show(this, "Delete the active profile?", "DeviceHub", MessageBoxButton.OKCancel) != MessageBoxResult.OK)
                return Task.CompletedTask;
            var error = _hub.DeleteProfile(device.Record.InstanceId, device.Record.ActiveProfileId);
            if (error is not null)
                System.Windows.MessageBox.Show(this, error, "DeviceHub");
            Render();
            return Task.CompletedTask;
        }));
        if (OnboardSlotList(device) is { Count: > 0 } onboardSlots)
        {
            var copy = new System.Windows.Controls.Button { Content = "Copy to onboard slot ▾", HorizontalAlignment = HorizontalAlignment.Left };
            var slotMenu = new ContextMenu { PlacementTarget = copy, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var slot in onboardSlots)
            {
                var item = new MenuItem { Header = "Slot " + slot };
                var targetSlot = slot;
                item.Click += async (_, _) =>
                {
                    var chosen = combo.SelectedItem as ProfileDocument ?? _hub.ActiveProfile(device);
                    if (chosen is null)
                        return;
                    if (System.Windows.MessageBox.Show(this,
                            "Store the profile \"" + chosen.Name + "\" in onboard slot " + targetSlot + "? The slot's current assignments are replaced.",
                            "DeviceHub", MessageBoxButton.OKCancel) != MessageBoxResult.OK)
                        return;
                    ShowApply(await _hub.CopyProfileToOnboardAsync(device, chosen.Id, targetSlot));
                    Render();
                };
                slotMenu.Items.Add(item);
            }

            copy.Click += (_, _) => slotMenu.IsOpen = true;
            manage.Children.Add(copy);
        }

        card.Children.Add(manage);
        var exchange = new WrapPanel();
        exchange.Children.Add(Button("Export", () =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "DeviceHub profile|*.json", FileName = device.Record.Nickname + ".json" };
            if (dialog.ShowDialog(this) == true)
                _hub.ExportProfile(device.Record.InstanceId, device.Record.ActiveProfileId, dialog.FileName);
            return Task.CompletedTask;
        }));
        exchange.Children.Add(Button("Import", () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "DeviceHub profile|*.json" };
            if (dialog.ShowDialog(this) != true)
                return Task.CompletedTask;
            var error = _hub.ImportProfile(device.Record.InstanceId, dialog.FileName);
            if (error is not null)
                System.Windows.MessageBox.Show(this, error, "DeviceHub");
            Render();
            return Task.CompletedTask;
        }));
        var importLabel = device.Module.Caps().ImportLabel;
        if (!string.IsNullOrWhiteSpace(importLabel))
        {
            exchange.Children.Add(Button(importLabel, () =>
            {
                ImportManufacturerSettings(device, importLabel);
                return Task.CompletedTask;
            }));
        }
        exchange.Children.Add(Button("Copy settings to another port", () =>
        {
            var others = _hub.Devices.Where(item => item.Module.ModuleId == device.Module.ModuleId && item.Record.InstanceId != device.Record.InstanceId).ToList();
            if (others.Count == 0)
            {
                System.Windows.MessageBox.Show(this, "No other device of this module is connected.", "DeviceHub");
                return Task.CompletedTask;
            }

            var target = others[0];
            if (others.Count > 1)
            {
                var picker = new Window { Title = "Copy settings", Width = 360, Height = 160, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, Background = (Brush)FindResource("Bg") };
                var stack = new StackPanel { Margin = new Thickness(16) };
                var combo = new ComboBox();
                foreach (var other in others)
                    combo.Items.Add(other.Record.Nickname);
                combo.SelectedIndex = 0;
                stack.Children.Add(combo);
                var ok = new Button { Content = "Copy" };
                ok.Click += (_, _) =>
                {
                    target = others.First(item => item.Record.Nickname == combo.SelectedItem as string);
                    picker.DialogResult = true;
                };
                stack.Children.Add(ok);
                picker.Content = stack;
                if (picker.ShowDialog() != true)
                    return Task.CompletedTask;
            }

            _hub.CopyAllProfiles(device.Record.InstanceId, target.Record.InstanceId);
            System.Windows.MessageBox.Show(this, "Copied every profile onto " + target.Record.Nickname + ".", "DeviceHub");
            Render();
            return Task.CompletedTask;
        }));
        card.Children.Add(exchange);
        var lockRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 8) };
        lockRow.Children.Add(LockButton(device));
        lockRow.Children.Add(new TextBlock
        {
            Text = device.Record.ProfileLocked ? "Profile locked" : "Profile unlocked",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("Muted"),
        });
        card.Children.Add(lockRow);
        var active = _hub.ActiveProfile(device);
        if (active is not null)
        {
            card.Children.Add(new TextBlock { Text = "Foreground executable that selects this profile" });
            var exeRow = new StackPanel { Orientation = Orientation.Horizontal };
            var exe = new TextBox
            {
                Width = 200,
                MinHeight = 26,
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(0, 0, 0, 8),
                Text = active.ForegroundExe,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var exeError = new TextBlock { Foreground = ThemeBrush("Warn"), Margin = new Thickness(0, 2, 0, 0) };
            exe.LostFocus += (_, _) =>
            {
                active.ForegroundExe = exe.Text.Trim();
                active.Activation = string.IsNullOrWhiteSpace(active.ForegroundExe) ? "manual" : "app";
                ProfileLibrary.Save(device.Record.InstanceId, active);
                exeError.Text = active.ForegroundExe.Length > 0 && !File.Exists(active.ForegroundExe)
                    ? "That file was not found. The path is saved anyway."
                    : "";
            };
            var browse = new System.Windows.Controls.Button
            {
                Content = "\uE8E5",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 13,
                Width = 32,
                MinHeight = 26,
                Padding = new Thickness(0),
                Margin = new Thickness(16, 0, 0, 8),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Choose an executable",
            };
            browse.Click += (_, _) =>
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Executable|*.exe" };
                if (picker.ShowDialog(this) != true)
                    return;
                exe.Text = picker.FileName;
                active.ForegroundExe = picker.FileName;
                active.Activation = "app";
                ProfileLibrary.Save(device.Record.InstanceId, active);
                exeError.Text = "";
            };
            exeRow.Children.Add(exe);
            exeRow.Children.Add(browse);
            card.Children.Add(exeRow);
            card.Children.Add(exeError);
            card.Children.Add(new TextBlock { Text = "Profile hotkey" });
            var hotkey = HotkeyBox(active.Hotkey, value =>
            {
                active.Hotkey = value;
                ProfileLibrary.Save(device.Record.InstanceId, active);
                RefreshHotkeys();
            });
            hotkey.Width = 140;
            hotkey.MinHeight = 26;
            hotkey.Padding = new Thickness(6, 3, 6, 3);
            card.Children.Add(hotkey);
        }

        return card;
    }

    private void ImportManufacturerSettings(LiveDevice device, string importLabel)
    {
        var items = _hub.ScanManufacturerSettings(device.Record.InstanceId);
        if (items.Count == 0)
        {
            var source = importLabel.StartsWith("Import from ", StringComparison.Ordinal) ? importLabel["Import from ".Length..] : importLabel;
            System.Windows.MessageBox.Show(this, "No " + source + " settings were found for this device.", "DeviceHub");
            return;
        }

        var picker = new Window
        {
            Title = importLabel,
            Width = 560,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = (Brush)FindResource("Bg"),
        };
        var root = new DockPanel { Margin = new Thickness(16) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        var intro = new TextBlock
        {
            Text = "A full profile imports every setting. Tick only some rows to create a new profile with those settings and leave the rest on default.",
            Foreground = (Brush)FindResource("Muted"),
            Margin = new Thickness(0, 0, 0, 12),
        };
        DockPanel.SetDock(intro, Dock.Top);
        var list = new StackPanel();
        var boxes = new List<(CheckBox Box, ManufacturerImportItem Item)>();
        var parents = items.Where(item => item.CompleteProfile || string.IsNullOrWhiteSpace(item.ParentId)).ToList();
        foreach (var parent in parents)
        {
            var children = items.Where(item => item.ParentId == parent.Id).ToList();
            var childBoxes = new List<CheckBox>();
            var parentBox = ImportCheck(parent, parent.CompleteProfile || children.Count == 0);
            boxes.Add((parentBox, parent));
            list.Children.Add(parentBox);
            foreach (var child in children)
            {
                var childBox = ImportCheck(child, parent.CompleteProfile);
                childBox.Margin = new Thickness(22, 0, 0, 4);
                childBoxes.Add(childBox);
                boxes.Add((childBox, child));
                list.Children.Add(childBox);
            }

            var syncing = false;
            parentBox.Checked += (_, _) =>
            {
                if (syncing)
                    return;
                syncing = true;
                foreach (var childBox in childBoxes)
                    childBox.IsChecked = true;
                syncing = false;
            };
            parentBox.Unchecked += (_, _) =>
            {
                if (syncing)
                    return;
                syncing = true;
                foreach (var childBox in childBoxes)
                    childBox.IsChecked = false;
                syncing = false;
            };
            foreach (var childBox in childBoxes)
            {
                childBox.Checked += (_, _) =>
                {
                    if (syncing || childBoxes.All(box => box.IsChecked == true))
                        parentBox.IsChecked = true;
                };
                childBox.Unchecked += (_, _) =>
                {
                    if (syncing)
                        return;
                    syncing = true;
                    parentBox.IsChecked = false;
                    syncing = false;
                };
            }
        }

        var import = new System.Windows.Controls.Button { Content = "Import selected" };
        import.Click += (_, _) =>
        {
            var selected = boxes.Where(entry => entry.Box.IsChecked == true).Select(entry => entry.Item.Id).ToList();
            if (selected.Count == 0)
            {
                System.Windows.MessageBox.Show(picker, "Select at least one item.", "DeviceHub");
                return;
            }

            var message = _hub.ImportManufacturerItems(device.Record.InstanceId, selected);
            picker.DialogResult = true;
            System.Windows.MessageBox.Show(this, message, "DeviceHub");
        };
        var all = new System.Windows.Controls.Button { Content = "Select all" };
        all.Click += (_, _) =>
        {
            foreach (var entry in boxes)
                entry.Box.IsChecked = true;
        };
        actions.Children.Add(import);
        actions.Children.Add(all);
        root.Children.Add(actions);
        root.Children.Add(intro);
        root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden });
        picker.Content = root;
        picker.ShowDialog();
        Render();
    }

    private static CheckBox ImportCheck(ManufacturerImportItem item, bool on)
    {
        var label = new StackPanel { Margin = new Thickness(6, 0, 0, 0) };
        label.Children.Add(new TextBlock { Text = item.Title, FontWeight = item.CompleteProfile ? FontWeights.SemiBold : FontWeights.Normal });
        if (!string.IsNullOrWhiteSpace(item.Detail) || !string.IsNullOrWhiteSpace(item.Source))
        {
            label.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(item.Detail) ? item.Source : item.Source + " · " + item.Detail,
                Foreground = ThemeBrush("Muted"),
            });
        }

        return new CheckBox
        {
            IsChecked = on,
            Tag = item.Id,
            Content = label,
            Margin = new Thickness(0, 0, 0, 4),
        };
    }

    private UIElement LockButton(LiveDevice device)
    {
        var locked = device.Record.ProfileLocked;
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M7,11 L7,8 A5,5 0 0 1 17,8 L17,11 M5,11 L19,11 L19,21 L5,21 Z"),
            Fill = locked ? ThemeBrush("Accent") : ThemeBrush("Muted"),
            Stretch = Stretch.Uniform,
            Width = 16,
            Height = 16,
        };
        var button = new System.Windows.Controls.Button
        {
            Content = icon,
            ToolTip = locked ? "Unlock profile" : "Lock profile",
            Width = 36,
            Padding = new Thickness(6),
            Background = locked ? ThemeBrush("ControlOn") : ThemeBrush("Control"),
            Opacity = locked ? 1 : 0.55,
        };
        button.Click += (_, _) =>
        {
            device.Record.ProfileLocked = !device.Record.ProfileLocked;
            _hub.Save();
            Render();
        };
        return button;
    }

    private static bool HasInteractiveDevicePage(LiveDevice device)
    {
        var views = device.Module.Layout.Views;
        if (views.Count == 0)
            return device.Module.Layout.Targets.Any(target => target.Programmable);
        return views.Any(view => view.Targets.Any(target => target.Programmable));
    }

    private UIElement DevicePage(LiveDevice device)
    {
        var layout = device.Module.Layout;
        var views = layout.Views.Count > 0
            ? layout.Views
            : [new LayoutView { Id = "side", Title = "Side", Width = layout.Width, Height = layout.Height, Photo = true, Targets = layout.Targets }];
        var page = new StackPanel();
        var host = new Border { HorizontalAlignment = HorizontalAlignment.Center };
        var selected = _deviceView.TryGetValue(device.Record.InstanceId, out var savedView) && views.Any(item => item.Id == savedView)
            ? savedView
            : views[0].Id;
        void Show(string id)
        {
            var view = views.First(item => item.Id == id);
            _deviceView[device.Record.InstanceId] = id;
            host.Child = DeviceView(device, view);
        }

        if (views.Count > 1)
        {
            var picker = new WrapPanel { Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Center };
            foreach (var view in views)
            {
                var id = view.Id;
                var button = new System.Windows.Controls.Button { Content = view.Title };
                if (id == selected)
                    button.BorderBrush = ThemeBrush("Accent");
                button.Click += (_, _) =>
                {
                    selected = id;
                    foreach (var child in picker.Children)
                    {
                        if (child is System.Windows.Controls.Button other)
                            other.BorderBrush = ThemeBrush("Line");
                    }

                    button.BorderBrush = ThemeBrush("Accent");
                    Show(id);
                    ScheduleFitToContent();
                };
                picker.Children.Add(button);
            }

            page.Children.Add(picker);
        }

        if (views.All(item => !item.Photo) && DeviceArt.Picture(device) is { } photo)
        {
            page.Children.Add(new Image
            {
                Source = photo,
                MaxHeight = 200,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 12),
            });
        }

        Show(selected);
        page.Children.Add(host);
        return page;
    }

    private UIElement DeviceView(LiveDevice device, LayoutView view)
    {
        ImageSource? source = null;
        if (view.Photo)
            source = DeviceArt.Picture(device, view.Id);

        var stageW = Math.Max(1, view.Width);
        var stageH = Math.Max(1, view.Height);
        var stage = new Grid
        {
            Width = stageW,
            Height = stageH,
        };
        if (source is not null)
        {
            stage.Children.Add(new Image
            {
                Source = source,
                Width = stageW,
                Height = stageH,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.Both,
                IsHitTestVisible = false,
            });
        }
        else
        {
            stage.Children.Add(new Border
            {
                Margin = new Thickness(12),
                CornerRadius = new CornerRadius(28),
                Background = ThemeBrush("Panel"),
                BorderBrush = ThemeBrush("Line"),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
            });
        }

        var canvas = new Canvas { Width = stageW, Height = stageH, Background = Brushes.Transparent };
        var labeled = !view.Photo;
        var shapes = new List<(string ControlId, Border Shape)>();
        var occupied = view.Targets.Select(target => new Rect(target.X, target.Y, target.W, target.H)).ToList();
        foreach (var target in view.Targets)
        {
            var controlId = target.ControlId;
            var shape = new Border
            {
                Width = target.W,
                Height = target.H,
                BorderThickness = new Thickness(labeled ? 1 : 2.5),
                CornerRadius = labeled ? new CornerRadius(6) : HotspotRadius(target, 1, 1),
                ToolTip = target.Programmable ? "Edit " + target.Label : target.Label + " is a physical control",
                Tag = labeled,
            };
            if (labeled)
            {
                shape.Child = new TextBlock
                {
                    Text = target.Label,
                    FontSize = target.W < 40 ? 9 : 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,
                    IsHitTestVisible = false,
                };
            }

            PaintHotspot(shape, false, ViewControlLit(device, controlId));
            Canvas.SetLeft(shape, target.X);
            Canvas.SetTop(shape, target.Y);
            shape.MouseEnter += (_, _) => PaintHotspot(shape, true, ViewControlLit(device, controlId));
            shape.MouseLeave += (_, _) => PaintHotspot(shape, false, ViewControlLit(device, controlId));
            if (target.Programmable)
            {
                shape.Cursor = System.Windows.Input.Cursors.Hand;
                shape.MouseLeftButtonUp += (_, _) => EditBinding(device, target);
            }

            canvas.Children.Add(shape);
            shapes.Add((controlId, shape));
            shape.Opacity = ButtonDisabled(device, controlId) ? 0.4 : 1;
            shape.ContextMenu = ButtonMenu(device, target);
            if (AssignmentCaption(device, controlId, target.Label) is { Length: > 0 } caption)
                PlaceAssignment(canvas, occupied, target, caption, stageW, stageH);
        }

        _viewShapes[device.Record.InstanceId] = shapes;

        stage.Children.Add(canvas);
        return new Viewbox
        {
            Stretch = Stretch.Uniform,
            MaxWidth = labeled ? 1000 : 720,
            MaxHeight = labeled ? 400 : 520,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 8),
            Child = stage,
        };
    }

    private static readonly Color HotspotTeal = Color.FromRgb(45, 212, 191);

    private static CornerRadius HotspotRadius(HitTarget target, double scaleX, double scaleY)
    {
        var width = target.W * scaleX;
        var height = target.H * scaleY;
        if (target.ControlId is "g4" or "g5" or "g6" or "g7" or "g8" or "g9")
            return new CornerRadius(height / 2);
        if (target.ControlId is "middle" or "scroll-up" or "scroll-down" or "g12" or "g13" or "g-shift" or "wheel-mode" or "profile")
            return new CornerRadius(Math.Min(width, height) / 2);
        if (target.ControlId is "dpi-up" or "dpi-down")
            return new CornerRadius(6 * scaleX);
        return new CornerRadius(14 * scaleX);
    }

    private static void PaintHotspot(Border shape, bool hover, bool active)
    {
        if (shape.BorderBrush is SolidColorBrush previous && !previous.IsFrozen)
            previous.BeginAnimation(SolidColorBrush.OpacityProperty, null);

        var labeled = shape.Tag is true;
        if (!hover && !active)
        {
            shape.BorderBrush = labeled
                ? ThemeBrush("Line")
                : new SolidColorBrush(Color.FromArgb(220, HotspotTeal.R, HotspotTeal.G, HotspotTeal.B));
            shape.Background = labeled
                ? ThemeBrush("Control")
                : new SolidColorBrush(Color.FromArgb(40, HotspotTeal.R, HotspotTeal.G, HotspotTeal.B));
            return;
        }

        var stroke = new SolidColorBrush(HotspotTeal);
        shape.BorderBrush = stroke;
        shape.Background = new SolidColorBrush(Color.FromArgb(active ? (byte)70 : (byte)36, HotspotTeal.R, HotspotTeal.G, HotspotTeal.B));
        stroke.Opacity = 1;
    }

    private string? AssignmentCaption(LiveDevice device, string controlId, string fallback)
    {
        if (ButtonDisabled(device, controlId))
            return "Disabled";
        var profile = _hub.ActiveProfile(device);
        if (HostMacros.AssignedKey(profile, controlId) is int vk)
            return HostMacros.ChordName(vk, HostMacros.AssignedMods(profile, controlId), key => KeyName(key, HostMacros.AssignedExt(profile, controlId)));
        if (HostMacros.AssignedId(profile, controlId) is string macroId)
            return DisplayMacroName(HostMacros.Find(profile, macroId) ?? new HostMacro { Name = "Macro" });
        if (HostMacros.AssignedHeadset(profile, controlId) is string headset)
            return HostMacros.HeadsetLabel(headset);
        if (profile?.Settings.TryGetValue("binding." + controlId, out var mouseBinding) == true
            && mouseBinding.TryGetProperty("action", out var mouseAction)
            && mouseAction.GetString() is "left-click" or "right-click" or "middle-click" or "mouse-back" or "mouse-forward"
                or "scroll-up" or "scroll-down" or "scroll-left" or "scroll-right")
            return BindingSummary(device, profile, controlId);
        var native = ModuleParts.Surface(device.Module)?.ControlLabel(controlId);
        if (!string.IsNullOrWhiteSpace(native))
            return native;
        return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
    }

    private bool ButtonDisabled(LiveDevice device, string controlId)
    {
        var profile = _hub.ActiveProfile(device);
        return profile?.Settings.TryGetValue("buttonDisabled." + controlId, out var stored) == true && HubJson.IsTrue(stored);
    }

    private static bool CanDisableButton(HitTarget target) =>
        !target.ControlId.Equals("left", StringComparison.OrdinalIgnoreCase);

    private ContextMenu ButtonMenu(LiveDevice device, HitTarget target)
    {
        var menu = new ContextMenu();
        var reset = new MenuItem { Header = "Set to default" };
        reset.Click += (_, _) =>
        {
            ClearBinding(device, target.ControlId);
            SetButtonDisabled(device, target.ControlId, false);
            Render();
        };
        ActivateOnEitherButton(reset);
        menu.Items.Add(reset);
        if (CanDisableButton(target))
        {
            var disabled = ButtonDisabled(device, target.ControlId);
            var toggle = new MenuItem { Header = disabled ? "Enable" : "Disable" };
            toggle.Click += (_, _) =>
            {
                SetButtonDisabled(device, target.ControlId, !disabled);
                Render();
            };
            ActivateOnEitherButton(toggle);
            menu.Items.Add(toggle);
        }

        return menu;
    }

    private static void ActivateOnEitherButton(MenuItem item)
    {
        item.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (item.HasItems)
            {
                item.IsSubmenuOpen = true;
                e.Handled = true;
                return;
            }

            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            if (FindMenu(item) is { } menu)
                menu.IsOpen = false;
            e.Handled = true;
        };
    }

    private static ContextMenu? FindMenu(MenuItem item)
    {
        DependencyObject? current = item;
        while (current is not null)
        {
            if (current is ContextMenu menu)
                return menu;
            current = LogicalTreeHelper.GetParent(current) ?? (current is Visual visual ? VisualTreeHelper.GetParent(visual) : null);
        }

        return null;
    }

    private void SetButtonDisabled(LiveDevice device, string controlId, bool disabled)
    {
        var profile = _hub.ActiveProfile(device);
        if (profile is null || !CanDisableButton(new HitTarget { ControlId = controlId }))
            return;
        var key = "buttonDisabled." + controlId;
        if (!disabled)
            profile.Settings.Remove(key);
        else
            profile.Settings[key] = JsonSerializer.SerializeToElement(true);
        ProfileLibrary.Save(device.Record.InstanceId, profile);
        device.Record.Dirty = true;
        _hub.Save();
    }

    private void PlaceAssignment(Canvas canvas, List<Rect> occupied, HitTarget target, string caption, double stageW, double stageH)
    {
        var fit = Math.Min(720.0 / Math.Max(stageW, 1), 520.0 / Math.Max(stageH, 1));
        var text = new TextBlock
        {
            Text = caption,
            FontSize = Math.Clamp(15 / Math.Max(fit, 0.08), 14, 64),
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeBrush("Ink"),
            Background = new SolidColorBrush(Color.FromArgb(210, 16, 18, 22)),
            Padding = new Thickness(8, 3, 8, 3),
            IsHitTestVisible = false,
        };
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = text.DesiredSize.Width;
        var height = text.DesiredSize.Height;
        const double gap = 10;
        Rect[] candidates =
        [
            new(target.X + target.W + gap, target.Y + (target.H - height) / 2, width, height),
            new(target.X - gap - width, target.Y + (target.H - height) / 2, width, height),
            new(target.X, target.Y + target.H + gap, width, height),
            new(target.X, target.Y - gap - height, width, height),
        ];
        var choice = candidates.FirstOrDefault(item => Fits(item, occupied, stageW, stageH));
        if (choice.IsEmpty)
            choice = candidates[0];
        occupied.Add(choice);
        Canvas.SetLeft(text, choice.X);
        Canvas.SetTop(text, choice.Y);
        canvas.Children.Add(text);
    }

    private static bool Fits(Rect item, IReadOnlyList<Rect> occupied, double stageW, double stageH)
    {
        if (item.X < 0 || item.Y < 0 || item.Right > stageW || item.Bottom > stageH)
            return false;
        return occupied.All(other => !other.IntersectsWith(item));
    }

    private void EditBinding(LiveDevice device, HitTarget target)
    {
        var profile = _hub.ActiveProfile(device);
        if (profile is null)
            return;
        var currentMacro = HostMacros.AssignedId(profile, target.ControlId);
        var currentKey = HostMacros.AssignedKey(profile, target.ControlId);
        var currentHeadset = HostMacros.AssignedHeadset(profile, target.ControlId);
        var selectedMods = HostMacros.AssignedMods(profile, target.ControlId);
        var defaultLabel = ControlLabel(device, target.ControlId);
        var mode = currentKey is int ? "key"
            : currentMacro is not null ? "macro"
            : currentHeadset is not null ? "headset"
            : "default";
        int? selectedVk = currentKey;
        var selectedExt = HostMacros.AssignedExt(profile, target.ControlId);
        var selectedMacroId = currentMacro ?? "";
        var selectedHeadset = currentHeadset ?? HostMacros.HeadsetActions[0].Id;
        string? selectedMouse = null;
        if (profile.Settings.TryGetValue("binding." + target.ControlId, out var currentBinding)
            && currentBinding.TryGetProperty("action", out var currentAction)
            && currentAction.GetString() is "scroll-up" or "scroll-down" or "scroll-left" or "scroll-right"
                or "left-click" or "right-click" or "middle-click" or "mouse-back" or "mouse-forward")
        {
            selectedMouse = currentAction.GetString();
            mode = "key";
        }

        var dialog = OverlayWindow(target.Label, 920, 760, true);
        var stack = new DockPanel { LastChildFill = true, Margin = new Thickness(20, 8, 20, 12), MinHeight = 0 };
        var intro = new TextBlock
        {
            Text = defaultLabel,
            Foreground = ThemeBrush("Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        DockPanel.SetDock(intro, Dock.Top);
        var status = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        };
        DockPanel.SetDock(status, Dock.Top);
        var modes = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(modes, Dock.Top);
        var body = new Border { MinHeight = 0 };

        void PaintStatus()
        {
            status.Text = mode switch
            {
                "key" when selectedMouse is { Length: > 0 } => "Assigned — " + selectedMouse switch
                {
                    "left-click" => "Left click",
                    "right-click" => "Right click",
                    "middle-click" => "Wheel click",
                    "mouse-back" => "Back",
                    "mouse-forward" => "Forward",
                    "scroll-up" => "Scroll up",
                    "scroll-down" => "Scroll down",
                    "scroll-left" => "Scroll left",
                    "scroll-right" => "Scroll right",
                    _ => selectedMouse,
                },
                "key" when selectedVk is int vk => "Assigned key — " + HostMacros.ChordName(vk, selectedMods, key => KeyName(key, selectedExt)),
                "macro" when selectedMacroId.Length > 0 =>
                    "Assigned macro — " + DisplayMacroName(HostMacros.Find(_hub.ActiveProfile(device), selectedMacroId) ?? new HostMacro { Name = "Macro" })
                    + (selectedMods == 0 ? "" : " when " + HostMacros.ChordName(0, selectedMods, _ => "key")),
                "headset" => "Assigned — " + HostMacros.HeadsetLabel(selectedHeadset),
                _ => "Default — " + defaultLabel,
            };
        }

        System.Windows.Controls.Button ModeButton(string id, string label)
        {
            var button = new System.Windows.Controls.Button
            {
                Content = label,
                MinWidth = 88,
                Tag = id,
            };
            button.Click += (_, _) =>
            {
                mode = id;
                PaintModes();
                PaintBody();
                PaintStatus();
            };
            return button;
        }

        var modifiers = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(modifiers, Dock.Top);

        void PaintModes()
        {
            foreach (var child in modes.Children)
            {
                if (child is System.Windows.Controls.Button button)
                    button.BorderBrush = button.Tag as string == mode ? ThemeBrush("Accent") : ThemeBrush("Line");
            }
        }

        void RefreshModifierButtons()
        {
            foreach (var child in modifiers.Children)
            {
                if (child is System.Windows.Controls.Button button && button.Tag is int flag)
                    button.BorderBrush = (selectedMods & flag) != 0 ? ThemeBrush("Accent") : ThemeBrush("Line");
            }
        }

        void PaintBody()
        {
            if (mode == "key")
            {
                if (body.Child is Border existing && existing.Tag as string == "keys")
                {
                    PaintKeyPaletteSelection(existing, selectedExt && selectedVk == 0x0D ? 0x10D : selectedVk);
                    PaintMouseSelection(existing, selectedMouse);
                    return;
                }

                int? HighlightVk() => selectedExt && selectedVk == 0x0D ? 0x10D : selectedVk;

                void ApplyKey(int vk)
                {
                    selectedMouse = null;
                    selectedVk = vk;
                    selectedExt = false;
                    PaintStatus();
                    PaintKeyPaletteSelection(body.Child, HighlightVk());
                    PaintMouseSelection(body.Child, selectedMouse);
                }

                void ApplyMouse(string action)
                {
                    selectedMouse = action;
                    selectedVk = null;
                    selectedExt = false;
                    PaintStatus();
                    PaintKeyPaletteSelection(body.Child, HighlightVk());
                    PaintMouseSelection(body.Child, selectedMouse);
                }

                void ApplyChord(IReadOnlyList<MacroStep> steps)
                {
                    var mods = 0;
                    int? vk = null;
                    foreach (var step in steps.Where(item => item.Op == "key" && item.Down))
                    {
                        if (step.Vk == 0x11)
                            mods |= HostMacros.ModCtrl;
                        else if (step.Vk == 0x12)
                            mods |= HostMacros.ModAlt;
                        else if (step.Vk == 0x10)
                            mods |= HostMacros.ModShift;
                        else
                            vk ??= step.Vk;
                    }

                    if (vk is not int key)
                        return;
                    selectedMouse = null;
                    selectedVk = key;
                    selectedExt = steps.Any(item => item.Op == "key" && item.Down && item.Ext && item.Vk == key);
                    selectedMods = mods;
                    PaintStatus();
                    RefreshModifierButtons();
                    PaintKeyPaletteSelection(body.Child, HighlightVk());
                }

                body.Child = new Border
                {
                    Tag = "keys",
                    MinHeight = 0,
                    Child = StandardKeyPalette(ApplyKey, HighlightVk(), ApplyChord, ApplyMouse, selectedMouse),
                };
                return;
            }

            if (mode == "macro")
            {
                var macros = HostMacros.Read(_hub.ActiveProfile(device));
                var pane = new StackPanel();
                var picker = new ComboBox { MinWidth = 280, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 8, 8) };
                picker.Items.Add(new MacroPick("", "No macro"));
                foreach (var macro in macros)
                    picker.Items.Add(new MacroPick(macro.Id, DisplayMacroName(macro)));
                picker.SelectedItem = picker.Items.OfType<MacroPick>().FirstOrDefault(item => item.Id == selectedMacroId)
                    ?? picker.Items[0];
                picker.SelectionChanged += (_, _) =>
                {
                    selectedMacroId = picker.SelectedItem is MacroPick pick ? pick.Id : "";
                    PaintStatus();
                };
                pane.Children.Add(picker);
                var create = new System.Windows.Controls.Button
                {
                    Content = "Create macro",
                    MinWidth = 88,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                create.Click += (_, _) =>
                {
                    if (EditMacroOverlay(device, null) is not HostMacro created)
                        return;
                    selectedMacroId = created.Id;
                    mode = "macro";
                    AssignMacro(device, target.ControlId, created.Id, selectedMods);
                    PaintModes();
                    PaintBody();
                    PaintStatus();
                };
                pane.Children.Add(create);
                body.Child = pane;
                return;
            }

            if (mode == "headset")
            {
                var pane = new StackPanel();
                foreach (var action in HostMacros.HeadsetActions)
                {
                    var id = action.Id;
                    var button = new System.Windows.Controls.Button
                    {
                        Content = action.Label,
                        MinWidth = 180,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(0, 0, 8, 8),
                        Tag = id,
                    };
                    button.BorderBrush = id == selectedHeadset ? ThemeBrush("Accent") : ThemeBrush("Line");
                    button.Click += (_, _) =>
                    {
                        selectedHeadset = id;
                        PaintStatus();
                        PaintBody();
                    };
                    pane.Children.Add(button);
                }

                body.Child = pane;
                return;
            }

            body.Child = new TextBlock
            {
                Text = defaultLabel,
                Foreground = ThemeBrush("Muted"),
                TextWrapping = TextWrapping.Wrap,
            };
        }

        modes.Children.Add(ModeButton("default", "Default"));
        modes.Children.Add(ModeButton("headset", "Headset"));
        modes.Children.Add(ModeButton("key", "Standard key"));
        modes.Children.Add(ModeButton("macro", "Macro"));
        modifiers.Children.Add(new TextBlock
        {
            Text = "Modifiers",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 8),
            Foreground = ThemeBrush("Muted"),
        });
        System.Windows.Controls.Button ModButton(int flag, string label)
        {
            var button = new System.Windows.Controls.Button { Content = label, MinWidth = 88, Tag = flag };
            void Paint() => button.BorderBrush = (selectedMods & flag) != 0 ? ThemeBrush("Accent") : ThemeBrush("Line");
            Paint();
            button.Click += (_, _) =>
            {
                selectedMods ^= flag;
                Paint();
                PaintStatus();
            };
            return button;
        }
        modifiers.Children.Add(ModButton(HostMacros.ModCtrl, "Ctrl"));
        modifiers.Children.Add(ModButton(HostMacros.ModAlt, "Alt"));
        modifiers.Children.Add(ModButton(HostMacros.ModShift, "Shift"));
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new System.Windows.Controls.Button { Content = "Save", MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
        save.Click += (_, _) =>
        {
            if (mode == "key" && selectedMouse is { Length: > 0 })
                AssignMouse(device, target.ControlId, selectedMouse);
            else if (mode == "key" && selectedVk is int vk)
                AssignKeyMacro(device, target.ControlId, vk, selectedMods, selectedExt);
            else if (mode == "macro" && selectedMacroId.Length > 0)
                AssignMacro(device, target.ControlId, selectedMacroId, selectedMods);
            else if (mode == "headset" && selectedHeadset.Length > 0)
                AssignHeadset(device, target.ControlId, selectedHeadset);
            else
                ClearBinding(device, target.ControlId);
            dialog.Close();
        };
        var reset = new System.Windows.Controls.Button { Content = "Reset to default", MinWidth = 88, Margin = new Thickness(0) };
        reset.Click += (_, _) =>
        {
            ClearBinding(device, target.ControlId);
            dialog.Close();
        };
        footer.Children.Add(save);
        footer.Children.Add(reset);
        stack.Children.Add(intro);
        stack.Children.Add(status);
        stack.Children.Add(modes);
        stack.Children.Add(modifiers);
        stack.Children.Add(body);
        PaintModes();
        PaintBody();
        PaintStatus();
        dialog.Content = OverlayShell(target.Label, stack, dialog, footer);
        dialog.ShowDialog();
        Render();
    }

    private sealed record MacroPick(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record SlotPick(int Slot)
    {
        public override string ToString() => "Memory slot " + Slot;
    }

    // ----- onboard memory editor (tab + per-slot device-view) -----------------------

    private static List<int> OnboardSlotList(LiveDevice device)
    {
        var slots = new List<int>();
        if (!device.Snapshot.Values.TryGetValue("onboardSlotList", out var raw) || string.IsNullOrWhiteSpace(raw))
            return slots;
        foreach (var piece in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(piece, out var slot))
                slots.Add(slot);
        return slots;
    }

    // slot -> (controlId -> summary) decoded from the mouse's onboard memory.
    private static Dictionary<int, Dictionary<string, string>> ParseOnboardSlots(LiveDevice device)
    {
        var map = new Dictionary<int, Dictionary<string, string>>();
        if (!device.Snapshot.Values.TryGetValue("onboardSlots", out var json) || string.IsNullOrWhiteSpace(json))
            return map;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (!entry.TryGetProperty("slot", out var slotElement) || !slotElement.TryGetInt32(out var slot))
                    continue;
                var controls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (entry.TryGetProperty("buttons", out var buttons) && buttons.ValueKind == JsonValueKind.Array)
                    foreach (var button in buttons.EnumerateArray())
                    {
                        var control = button.TryGetProperty("control", out var c) ? c.GetString() : null;
                        var summary = button.TryGetProperty("summary", out var s) ? s.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(control))
                            controls[control] = summary ?? "";
                    }

                map[slot] = controls;
            }
        }
        catch (JsonException)
        {
            // Stale/partial snapshot; fall back to an empty map.
        }

        return map;
    }

    private UIElement OnboardEditor(LiveDevice device)
    {
        var instanceId = device.Record.InstanceId;
        var root = new StackPanel();
        var slotList = OnboardSlotList(device);
        if (slotList.Count == 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = "Onboard memory is read from the mouse in the background.",
                Foreground = ThemeBrush("Muted"),
                TextWrapping = TextWrapping.Wrap,
            });
            return root;
        }

        var selected = _onboardSlot.TryGetValue(instanceId, out var saved) && slotList.Contains(saved) ? saved : slotList[0];
        _onboardSlot[instanceId] = selected;

        var topRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 10) };
        var combo = new ComboBox { MinWidth = 170, MinHeight = 34 };
        foreach (var slot in slotList)
            combo.Items.Add(new SlotPick(slot));
        combo.SelectedItem = combo.Items.OfType<SlotPick>().FirstOrDefault(item => item.Slot == selected) ?? combo.Items[0];
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is SlotPick pick && pick.Slot != _onboardSlot.GetValueOrDefault(instanceId))
            {
                _onboardSlot[instanceId] = pick.Slot;
                Render();
            }
        };
        DockPanel.SetDock(combo, Dock.Right);
        topRow.Children.Add(combo);
        topRow.Children.Add(new TextBlock
        {
            Text = "What this slot on the mouse does. To change a slot, copy a profile onto it from the Profiles tab.",
            Foreground = ThemeBrush("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        root.Children.Add(topRow);

        var layout = device.Module.Layout;
        var views = layout.Views.Count > 0
            ? layout.Views
            : [new LayoutView { Id = "side", Title = "Side", Width = layout.Width, Height = layout.Height, Photo = true, Targets = layout.Targets }];
        var decoded = ParseOnboardSlots(device).TryGetValue(selected, out var slotMap)
            ? slotMap
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var host = new Border { HorizontalAlignment = HorizontalAlignment.Center };
        var viewKey = instanceId + ":onboard";
        var viewId = _deviceView.TryGetValue(viewKey, out var savedView) && views.Any(item => item.Id == savedView)
            ? savedView
            : views[0].Id;
        void Show(string id)
        {
            _deviceView[viewKey] = id;
            host.Child = OnboardView(device, views.First(item => item.Id == id), selected, decoded);
        }

        if (views.Count > 1)
        {
            var picker = new WrapPanel { Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Center };
            foreach (var view in views)
            {
                var id = view.Id;
                var button = new System.Windows.Controls.Button { Content = view.Title };
                button.BorderBrush = id == viewId ? ThemeBrush("Accent") : ThemeBrush("Line");
                button.Click += (_, _) =>
                {
                    foreach (var child in picker.Children)
                        if (child is System.Windows.Controls.Button other)
                            other.BorderBrush = ThemeBrush("Line");
                    button.BorderBrush = ThemeBrush("Accent");
                    Show(id);
                    ScheduleFitToContent();
                };
                picker.Children.Add(button);
            }

            root.Children.Add(picker);
        }

        Show(viewId);
        root.Children.Add(host);
        return root;
    }

    private UIElement OnboardView(LiveDevice device, LayoutView view, int slot, IReadOnlyDictionary<string, string> decoded)
    {
        ImageSource? source = view.Photo ? DeviceArt.Picture(device, view.Id) : null;
        var stageW = Math.Max(1, view.Width);
        var stageH = Math.Max(1, view.Height);
        var stage = new Grid { Width = stageW, Height = stageH };
        if (source is not null)
            stage.Children.Add(new Image
            {
                Source = source,
                Width = stageW,
                Height = stageH,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.Both,
                IsHitTestVisible = false,
            });
        else
            stage.Children.Add(new Border
            {
                Margin = new Thickness(12),
                CornerRadius = new CornerRadius(28),
                Background = ThemeBrush("Panel"),
                BorderBrush = ThemeBrush("Line"),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
            });

        var canvas = new Canvas { Width = stageW, Height = stageH, Background = Brushes.Transparent };
        var labeled = !view.Photo;
        var occupied = view.Targets.Select(target => new Rect(target.X, target.Y, target.W, target.H)).ToList();
        foreach (var target in view.Targets)
        {
            var controlId = target.ControlId;
            var shape = new Border
            {
                Width = target.W,
                Height = target.H,
                BorderThickness = new Thickness(labeled ? 1 : 2.5),
                CornerRadius = labeled ? new CornerRadius(6) : HotspotRadius(target, 1, 1),
                ToolTip = target.Label + (decoded.TryGetValue(controlId, out var stored) && stored.Length > 0 ? ": " + stored : ""),
                Tag = labeled,
            };
            if (labeled)
                shape.Child = new TextBlock
                {
                    Text = target.Label,
                    FontSize = target.W < 40 ? 9 : 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,
                    IsHitTestVisible = false,
                };

            PaintHotspot(shape, false, false);
            Canvas.SetLeft(shape, target.X);
            Canvas.SetTop(shape, target.Y);
            shape.MouseEnter += (_, _) => PaintHotspot(shape, true, false);
            shape.MouseLeave += (_, _) => PaintHotspot(shape, false, false);
            canvas.Children.Add(shape);
            shape.Opacity = OnboardControlDisabled(controlId, decoded) ? 0.4 : 1;
            if (OnboardCaption(controlId, decoded, target.Label) is { Length: > 0 } caption)
                PlaceAssignment(canvas, occupied, target, caption, stageW, stageH);
        }

        stage.Children.Add(canvas);
        return new Viewbox
        {
            Stretch = Stretch.Uniform,
            MaxWidth = labeled ? 1000 : 720,
            MaxHeight = labeled ? 400 : 520,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 8),
            Child = stage,
        };
    }

    private static bool OnboardControlDisabled(string controlId, IReadOnlyDictionary<string, string> decoded) =>
        decoded.TryGetValue(controlId, out var summary)
        && (string.IsNullOrWhiteSpace(summary) || summary.Contains("disabled", StringComparison.OrdinalIgnoreCase) || summary.Contains("unused", StringComparison.OrdinalIgnoreCase));

    private static string? OnboardCaption(string controlId, IReadOnlyDictionary<string, string> decoded, string fallback)
    {
        if (decoded.TryGetValue(controlId, out var summary) && !string.IsNullOrWhiteSpace(summary))
            return summary;
        return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
    }

    private void RemoveSetting(LiveDevice device, string key)
    {
        var profile = _hub.ActiveProfile(device);
        if (profile is null || !profile.Settings.Remove(key))
            return;
        ProfileLibrary.Save(device.Record.InstanceId, profile);
        device.Record.Dirty = true;
        _hub.Save();
    }

    private Dictionary<string, string> PictureContext(LiveDevice device)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in device.Snapshot.Values)
            map[pair.Key] = pair.Value;
        var profile = _hub.ActiveProfile(device);
        var text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (profile is not null)
        {
            foreach (var pair in profile.Settings)
            {
                if (pair.Value.ValueKind == JsonValueKind.String && pair.Value.GetString() is { } word)
                    text[pair.Key] = word;
                else if (pair.Value.ValueKind == JsonValueKind.True)
                    flags[pair.Key] = true;
                else if (pair.Value.ValueKind == JsonValueKind.False)
                    flags[pair.Key] = false;
            }
        }

        ModuleParts.Surface(device.Module)?.ApplyProfileContext(map, text, flags);
        return map;
    }

    private UIElement FieldEditor(LiveDevice device, SettingField field)
    {
        if (field.Kind == "note")
            return new TextBlock { Text = field.Label + " — " + field.Hint, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 2, 0, 6) };
        if (field.Kind == "locked")
            return new TextBlock { Text = field.Label + " — " + (field.Hint ?? "This control is locked."), Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 2, 0, 12), TextWrapping = TextWrapping.Wrap };
        if (field.Kind == "telemetry")
        {
            var text = device.Snapshot.Values.TryGetValue(field.Key, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : "Not read yet";
            if (device.Module.IsSystem())
                return FactLine(field.Label, text, rule: true, valueTag: "telemetry-value:" + field.Key);
            return new TextBlock
            {
                Text = field.Label + "  " + text,
                Margin = new Thickness(0, 2, 0, 6),
                Tag = "telemetry:" + field.Key,
            };
        }
        if (field.Kind == "spec-group")
            return SpecGroupView(device, field.Key);
        if (field.Kind == "smart-table")
            return SmartTableView(device);

        var profile = _hub.ActiveProfile(device);
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        if (field.Kind != "macro-library")
        {
            var title = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
            };
            title.Inlines.Add(new System.Windows.Documents.Run(field.Label));
            if (!string.IsNullOrWhiteSpace(field.Hint))
                title.Inlines.Add(new System.Windows.Documents.Run(" - " + field.Hint) { Foreground = (Brush)FindResource("Muted") });
            panel.Children.Add(title);
        }
        if (field.Kind == "fan-mode")
        {
            var curve = FanMode(profile, field.Key) == "curve";
            var button = new System.Windows.Controls.Button
            {
                Content = curve ? "Temperature curve" : "Static fan",
                HorizontalAlignment = HorizontalAlignment.Left,
                MinWidth = 220,
                Background = ThemeBrush("ControlOn"),
                BorderBrush = ThemeBrush("Accent"),
            };
            button.Click += async (_, _) =>
            {
                _hub.UpdateSetting(device.Record.InstanceId, field.Key, JsonSerializer.SerializeToElement(curve ? "static" : "curve"));
                ShowApply(await _hub.ApplyActiveAsync(device));
                Render();
            };
            panel.Children.Add(button);
        }
        else if (field.Kind == "bool")
        {
            var waitingForRead = field.WaitForRead && !device.Snapshot.Values.ContainsKey(field.Key);
            var value = waitingForRead
                ? false
                : MonitorFieldText(device, profile, field.Key) is { } live
                ? live is "true" or "True" or "1"
                : profile?.Settings.TryGetValue(field.Key, out var element) == true && HubJson.IsTrue(element);
            // Rebuilding the page here reads the panel's previous value and paints the
            // button back, so the first click looks like it did nothing.
            var moves = field.Key == "displayAlignment" ? AlignmentMoves(device, value) : null;
            var toggle = (System.Windows.Controls.Button)Toggle(field.Label, value, enabled =>
            {
                _hub.UpdateSetting(device.Record.InstanceId, field.Key, JsonSerializer.SerializeToElement(enabled));
                if (moves is not null)
                    moves.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
                if (field.Key == "muted")
                {
                    _hub.SetMicrophoneMuted(device, enabled, notifyApps: true);
                    Observe(ApplyDeviceCommand(device), "mute apply");
                }
                else if (field.Key == "gpuZeroDb")
                {
                    Observe(ApplyDeviceCommand(device), "gpu 0db");
                    Render();
                }
                else if (device.Module.IsMonitor())
                    Observe(ApplyMonitor(device, field.Key), "monitor");
                else
                    ShowApply(ApplyResult.Saved(device.Record.Nickname));
            });
            if (field.Key == "muted")
                _muteToggle = toggle;
            if (waitingForRead)
                toggle.IsEnabled = false;
            panel.Children.Add(toggle);
            if (moves is not null)
                panel.Children.Add(moves);
        }
        else if (field.Kind == "int")
        {
            panel.Children.Add(NumberSlider(device, field));
        }
        else if (field.Kind == "lighting")
        {
            panel.Children.Add(LightingEditor(device));
        }
        else if (field.Kind == "surround")
        {
            panel.Children.Add(SurroundControl(device));
        }
        else if (field.Kind == "equalizer")
        {
            panel.Children.Add(EqualizerControl(device));
        }
        else if (field.Kind == "mic-test")
        {
            panel.Children.Add(MicTestButton(device));
        }
        else if (field.Kind == "voice-lines")
        {
            var open = new System.Windows.Controls.Button { Content = "Choose voice lines", HorizontalAlignment = HorizontalAlignment.Left };
            open.Click += (_, _) => EditVoiceLines(device);
            panel.Children.Add(open);
        }
        else if (field.Kind == "command")
        {
            var command = new System.Windows.Controls.Button { Content = field.Label, HorizontalAlignment = HorizontalAlignment.Left };
            var action = field.Key;
            command.Click += async (_, _) =>
            {
                if (action == "powerOff")
                    ShowApply(await _hub.ShutdownHeadsetAsync(device));
                else
                    ShowApply(await _hub.ApplyActiveAsync(device, action));
            };
            panel.Children.Add(command);
        }
        else if (field.Kind == "text")
        {
            var current = profile?.Settings.TryGetValue(field.Key, out var element) == true ? HubJson.ReadString(element) : "";
            var box = new TextBox { Text = current, Width = 360, MinHeight = 32, HorizontalAlignment = HorizontalAlignment.Left };
            box.LostFocus += (_, _) =>
            {
                _hub.UpdateSetting(device.Record.InstanceId, field.Key, JsonSerializer.SerializeToElement((box.Text ?? "").Trim()));
                ShowApply(ApplyResult.Saved(device.Record.Nickname));
            };
            panel.Children.Add(box);
        }
        else if (field.Kind == "dpi-stages")
        {
            panel.Children.Add(DpiStagesEditor(device));
        }
        else if (field.Kind == "bindings")
        {
            panel.Children.Add(BindingsEditor(device));
        }
        else if (field.Kind == "macro-library")
        {
            panel.Children.Add(MacroLibraryEditor(device));
        }
        else if (field.Kind == "onboard-editor")
        {
            panel.Children.Add(OnboardEditor(device));
        }
        else if (field.Kind == "hosts")
        {
            panel.Children.Add(HostPicker(device));
        }
        else if (field.Kind == "fan-curve")
        {
            panel.Children.Add(FanCurveEditor(device, field));
        }
        else if (field.Kind is "display-mode" or "display-resolution" or "display-refresh")
        {
            panel.Children.Add(DisplayModePicker(device, field));
        }
        else if (field.Kind == "choice")
        {
            var combo = new ComboBox { Width = 360, MinHeight = 36, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var choice in field.Choices)
                combo.Items.Add(choice);
            var stored = field.WaitForRead && !device.Snapshot.Values.ContainsKey(field.Key)
                ? null
                : MonitorFieldText(device, profile, field.Key)
                ?? (profile?.Settings.TryGetValue(field.Key, out var element) == true ? HubJson.ReadString(element) : DefaultText(device, field));
            if (field.Key == "storage")
                stored = stored switch { "host" => "software", "onboard" => "on Device", _ => stored };
            var ready = false;
            string? shown = null;
            combo.SelectionChanged += async (_, _) =>
            {
                if (!ready || combo.SelectedItem is not string choice)
                    return;
                if (string.Equals(shown, choice, StringComparison.OrdinalIgnoreCase))
                    return;
                var current = MonitorFieldText(device, _hub.ActiveProfile(device), field.Key);
                if (string.Equals(current, choice, StringComparison.OrdinalIgnoreCase))
                {
                    shown = choice;
                    return;
                }
                shown = choice;
                var blockedBefore = BlockedSettings(device);
                _hub.UpdateSetting(device.Record.InstanceId, field.Key, JsonSerializer.SerializeToElement(choice));
                if (field.Key == "spatial")
                    ShowApply(await ApplySpatial(device, choice));
                else if (field.Key == "storage" && device.Module.Caps().DefaultSettings.ContainsKey("storage"))
                    ShowApply(await _hub.ApplyActiveAsync(device, WantsOnboard(choice) ? "mode-onboard" : "mode-host"));
                else if (device.Module.IsMonitor())
                {
                    ShowApply(await _hub.ApplyActiveAsync(device, field.Key));
                    if (field.Key is "gameVisual" or "hdrSetting" or "inputSelect")
                        Render();
                }
                else if (field.Key is "lights" or "sidetone" or "dpi" or "reportRateMs" or "gameVisual")
                    ShowApply(await _hub.ApplyActiveAsync(device));
                else
                {
                    ShowApply(ApplyResult.Saved(device.Record.Nickname));
                    if (BlockedSettings(device) != blockedBefore)
                        Render();
                }
            };
            combo.SelectedItem = stored is not null && field.Choices.Contains(stored) ? stored : field.Choices.FirstOrDefault();
            if (field.WaitForRead && !device.Snapshot.Values.ContainsKey(field.Key))
                combo.IsEnabled = false;
            combo.Loaded += (_, _) => combo.Dispatcher.BeginInvoke(() =>
            {
                shown = combo.SelectedItem as string;
                ready = true;
            }, DispatcherPriority.ContextIdle);
            panel.Children.Add(combo);
        }

        if (field.ProfileScoped && field.Key != "displayAlignment" && _hub.LinkedMembers(device).Count > 0
            && field.Kind is not ("telemetry" or "note" or "command" or "spec-group" or "smart-table" or "macro-library"))
        {
            panel.Children.Insert(1, ShareSlider(device, field.Key));
            if (_hub.IsSplit(device, field.Key))
            {
                var slot = DeviceSlot(device);
                if (slot.Length > 0)
                    panel.Children.Insert(2, SlotCaption(slot));
                foreach (var peer in _hub.LinkedMembers(device))
                    panel.Children.Add(PeerSetting(peer, field));
            }
        }
        var blocked = ModuleParts.Surface(device.Module)?.SettingBlockedBy(field.Key, PictureContext(device)) ?? [];
        if (blocked.Count > 0)
            return BlockedSetting(panel, blocked);
        if (field.Key == "gpuZeroDb")
            return FanModeGroup(HubJson.IsTrue(profile?.Settings.TryGetValue("gpuZeroDb", out var zero) == true ? zero : default), panel);
        if (device.Module.IsCooler() && field.Key is "fanDuty" or "fanCurve")
            return FanModeGroup(FanMode(profile) == (field.Key == "fanDuty" ? "static" : "curve"), panel);
        if (device.Module.IsGpu() && field.Key is "gpuFanDuty" or "gpuFanCurve")
        {
            var zeroDb = profile?.Settings.TryGetValue("gpuZeroDb", out var flag) == true && HubJson.IsTrue(flag);
            return FanModeGroup(!zeroDb && FanMode(profile, "gpuFanMode") == (field.Key == "gpuFanDuty" ? "static" : "curve"), panel);
        }

        return panel;
    }

    private string BlockedSettings(LiveDevice device)
    {
        if (ModuleParts.Surface(device.Module) is not { } surface)
            return "";
        var values = PictureContext(device);
        return string.Join(",", device.Module.Catalog.Pages.SelectMany(page => page.Fields)
            .Select(field => field.Key).Where(key => surface.SettingBlockedBy(key, values).Count > 0));
    }

    // A setting the current mode locks: shown greyed out, with the locking
    // settings named on the tooltip.
    private static UIElement BlockedSetting(StackPanel panel, IReadOnlyList<string> blockedBy)
    {
        panel.IsEnabled = false;
        panel.Opacity = 0.45;
        return new Border
        {
            ToolTip = "Not available while " + string.Join(" and ", blockedBy) + " is active.",
            Child = panel,
        };
    }

    private StackPanel AlignmentMoves(LiveDevice device, bool visible)
    {
        var moves = new StackPanel { Visibility = visible ? Visibility.Visible : Visibility.Collapsed };
        moves.Children.Add(OverlayMovePad(device));
        foreach (var peer in _hub.LinkedMembers(device))
            moves.Children.Add(OverlayMovePad(peer));
        return moves;
    }

    private UIElement OverlayMovePad(LiveDevice device)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(new TextBlock
        {
            Text = "Move overlay · " + (DeviceSlot(device) is { Length: > 0 } slot ? slot : NameTail(device)),
            Margin = new Thickness(0, 2, 0, 6),
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (key, label) in new (string Key, string Label)[]
        {
            ("overlayUp", "Up"), ("overlayDown", "Down"), ("overlayLeft", "Left"), ("overlayRight", "Right"),
        })
        {
            var button = new System.Windows.Controls.Button
            {
                Content = label,
                MinWidth = 72,
                Margin = new Thickness(0, 0, 8, 0),
            };
            var action = key;
            var target = device;
            button.Click += async (_, _) => ShowApply(await _hub.ApplyActiveAsync(target, action));
            row.Children.Add(button);
        }

        panel.Children.Add(row);
        return panel;
    }

    private UIElement ShareSlider(LiveDevice device, string key)
    {
        var split = _hub.IsSplit(device, key);
        var track = new Grid
        {
            Width = 132,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 8),
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        var chrome = new Border
        {
            Background = ThemeBrush("Control"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
        };
        var thumb = new Border
        {
            Width = 64,
            Height = 22,
            Background = split
                ? new SolidColorBrush(Color.FromRgb(0xE0, 0xA8, 0x00))
                : ThemeBrush("Accent"),
            CornerRadius = new CornerRadius(11),
            HorizontalAlignment = split ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 3, 0),
        };
        var labels = new Grid();
        labels.ColumnDefinitions.Add(new ColumnDefinition());
        labels.ColumnDefinitions.Add(new ColumnDefinition());
        var shared = new TextBlock
        {
            Text = "Shared",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = split ? ThemeBrush("Muted") : ThemeBrush("Ink"),
        };
        var splitText = new TextBlock
        {
            Text = "Split",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = split ? new SolidColorBrush(Color.FromRgb(0x1A, 0x14, 0x05)) : ThemeBrush("Muted"),
        };
        Grid.SetColumn(splitText, 1);
        labels.Children.Add(shared);
        labels.Children.Add(splitText);
        track.Children.Add(chrome);
        track.Children.Add(thumb);
        track.Children.Add(labels);
        track.MouseLeftButtonUp += async (_, eventArgs) =>
        {
            var next = eventArgs.GetPosition(track).X >= track.ActualWidth / 2;
            if (next == _hub.IsSplit(device, key))
                return;
            _hub.SetSplit(device.Record.InstanceId, key, next);
            if (!next)
                ShowApply(await _hub.ApplyActiveAsync(device, key));
            Render();
        };
        return track;
    }

    private UIElement PeerSetting(LiveDevice device, SettingField field)
    {
        var row = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        var name = DeviceSlot(device);
        if (name.Length == 0)
            name = NameTail(device);
        row.Children.Add(new TextBlock
        {
            Text = name,
            Foreground = ThemeBrush("Muted"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        if (field.Kind == "bool")
        {
            var profile = _hub.ActiveProfile(device);
            var value = MonitorFieldText(device, profile, field.Key) is "true" or "True" or "1";
            row.Children.Add(Toggle(field.Label, value, async enabled =>
            {
                _hub.UpdateSetting(device.Record.InstanceId, field.Key, JsonSerializer.SerializeToElement(enabled));
                ShowApply(await _hub.ApplyActiveAsync(device, field.Key));
            }));
        }
        else if (field.Kind == "choice")
        {
            var combo = new ComboBox { Width = 280, MinHeight = 32, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var choice in field.Choices)
                combo.Items.Add(choice);
            var stored = MonitorFieldText(device, _hub.ActiveProfile(device), field.Key);
            var ready = false;
            combo.SelectionChanged += async (_, _) =>
            {
                if (!ready || combo.SelectedItem is not string choice)
                    return;
                var current = MonitorFieldText(device, _hub.ActiveProfile(device), field.Key);
                if (string.Equals(current, choice, StringComparison.OrdinalIgnoreCase))
                    return;
                _hub.UpdateSetting(device.Record.InstanceId, field.Key, JsonSerializer.SerializeToElement(choice));
                ShowApply(await _hub.ApplyActiveAsync(device, field.Key));
            };
            combo.SelectedItem = stored is not null && field.Choices.Contains(stored) ? stored : field.Choices.FirstOrDefault();
            combo.Loaded += (_, _) => combo.Dispatcher.BeginInvoke(() => ready = true);
            row.Children.Add(combo);
        }
        else if (field.Kind == "int")
            row.Children.Add(NumberSlider(device, field));
        else
        {
            var open = new System.Windows.Controls.Button
            {
                Content = "Edit " + name,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            open.Click += (_, _) =>
            {
                _selectedInstance = device.Record.InstanceId;
                Render();
            };
            row.Children.Add(open);
        }

        return row;
    }

    private string NameTail(LiveDevice device)
    {
        var own = BaseSelectorName(device);
        var peers = _hub.LinkedMembers(device).Select(BaseSelectorName).ToList();
        if (peers.Count == 0)
            return own;
        var merged = MergeNames(new[] { own }.Concat(peers).ToList());
        var mark = merged.LastIndexOf('·');
        var tail = mark >= 0 ? merged[(mark + 1)..].Trim() : own;
        var parts = tail.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.FirstOrDefault(part => own.EndsWith(part, StringComparison.OrdinalIgnoreCase)) ?? own;
    }

    private static string FanMode(ProfileDocument? profile, string key = "fanMode")
    {
        if (profile?.Settings.TryGetValue(key, out var element) == true)
        {
            var value = HubJson.ReadString(element);
            if (value is "static" or "curve")
                return value;
        }

        return "curve";
    }

    private static UIElement FanModeGroup(bool active, UIElement child) =>
        new Border
        {
            Child = child,
            Padding = new Thickness(12, 10, 12, 4),
            Margin = new Thickness(0, 0, 0, 10),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(active ? 2 : 1),
            BorderBrush = active ? ThemeBrush("Accent") : ThemeBrush("Line"),
            Background = active ? ThemeBrush("Panel") : Brushes.Transparent,
            Opacity = active ? 1 : 0.58,
        };

    private async Task<ApplyResult> ApplySpatial(LiveDevice device, string choice)
    {
        var name = device.Record.Nickname;
        var profile = _hub.ActiveProfile(device);
        var endpoint = profile?.Settings.TryGetValue("playbackEndpoint", out var element) == true ? element.GetString() : AudioEndpoints.List().FirstOrDefault(item => item.Flow == "playback")?.Id;
        if (string.IsNullOrWhiteSpace(endpoint))
            return ApplyResult.NotApplied(name, "No playback endpoint is selected.");
        if (choice.Contains("Sonic", StringComparison.OrdinalIgnoreCase))
        {
            var result = await SpatialAudioControl.RequestSonicAsync(endpoint);
            _hub.UpdateSetting(device.Record.InstanceId, "spatialState", JsonSerializer.SerializeToElement(result));
            return result == "selected"
                ? ApplyResult.Applied(name, ["Windows Sonic"])
                : ApplyResult.NotApplied(name, "Windows did not switch the spatial format. Sound settings were opened so you can select it.");
        }

        if (choice.Contains("Dolby", StringComparison.OrdinalIgnoreCase))
        {
            if (!SpatialAudioControl.DolbyAccessInstalled())
                SpatialAudioControl.OpenDolbyStore();
            else
                SpatialAudioControl.OpenSoundSettings();
            _hub.UpdateSetting(device.Record.InstanceId, "spatialState", JsonSerializer.SerializeToElement("pending"));
            return ApplyResult.NotApplied(name, "Dolby has to be chosen in Windows. DeviceHub opened that page.");
        }

        return ApplyResult.Saved(name);
    }

    private UIElement SurroundControl(LiveDevice device)
    {
        var current = SurroundChoice(_hub.ActiveProfile(device));
        var panel = new StackPanel();
        var buttons = new WrapPanel();
        _surroundButtons = buttons;
        foreach (var item in new[] { ("stereo", "Stereo"), ("5.1", "5.1") })
        {
            var id = item.Item1;
            var button = new System.Windows.Controls.Button { Content = item.Item2, Tag = id };
            if (id == current)
                button.BorderBrush = ThemeBrush("Accent");
            button.Click += async (_, _) =>
            {
                foreach (var child in buttons.Children)
                {
                    if (child is System.Windows.Controls.Button other)
                        other.BorderBrush = ThemeBrush("Line");
                }

                button.BorderBrush = ThemeBrush("Accent");
                _hub.UpdateSetting(device.Record.InstanceId, "surround", JsonSerializer.SerializeToElement(id));
                ShowApply(await _hub.ApplyActiveAsync(device, "surround"));
                _hub.RaisePrompt(device.Record.InstanceId, id == "5.1" ? "surround-on" : "surround-off");
            };
            buttons.Children.Add(button);
        }

        panel.Children.Add(buttons);
        panel.Children.Add(SpatialButton(device));
        return panel;
    }

    private System.Windows.Controls.Button SpatialButton(LiveDevice device)
    {
        var endpoint = _hub.HeadsetPlaybackId(device);
        var button = new System.Windows.Controls.Button { HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 280, Margin = new Thickness(0, 8, 0, 0) };
        _spatialButton = button;
        PaintToggle(button, "Windows spatial sound", endpoint is not null && SpatialAudioControl.IsOn(endpoint));
        button.Click += async (_, _) =>
        {
            endpoint = _hub.HeadsetPlaybackId(device);
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                ShowApply(ApplyResult.NotApplied(device.Record.Nickname, "The headset playback device was not found."));
                return;
            }

            var turnOn = button.Tag is not true;
            var result = turnOn
                ? await SpatialAudioControl.RequestSonicAsync(endpoint)
                : await SpatialAudioControl.RequestOffAsync(endpoint);
            var on = SpatialAudioControl.IsOn(endpoint);
            PaintToggle(button, "Windows spatial sound", on);
            if ((turnOn && result == "selected") || (!turnOn && result == "off"))
                ShowApply(ApplyResult.Applied(device.Record.Nickname, [on ? "Windows spatial sound on" : "Windows spatial sound off"]));
            else
                ShowApply(ApplyResult.NotApplied(device.Record.Nickname, "Windows did not change spatial sound. Sound settings were opened so you can select it."));
        };
        return button;
    }

    private static string SurroundChoice(ProfileDocument? profile)
    {
        if (profile?.Settings.TryGetValue("surround", out var stored) != true)
            return "stereo";
        if (stored.ValueKind == JsonValueKind.True)
            return "5.1";
        var text = stored.ValueKind == JsonValueKind.String ? stored.GetString() : null;
        return text is "5.1" or "on" ? "5.1" : "stereo";
    }

    private async Task ApplyDeviceCommand(LiveDevice device) =>
        ShowApply(await _hub.ApplyActiveAsync(device));

    private UIElement EqualizerControl(LiveDevice device)
    {
        var profile = _hub.ActiveProfile(device);
        var enabled = profile?.Settings.TryGetValue("eqEnabled", out var flag) == true && flag.ValueKind == JsonValueKind.True;
        var preset = profile?.Settings.TryGetValue("eqPreset", out var presetElement) == true ? presetElement.GetString() ?? "Flat" : "Flat";
        var bands = ReadBands(profile);
        var panel = new StackPanel();
        panel.Children.Add(PlaybackPicker(device));
        var presets = new WrapPanel();
        var sliders = new Slider[EqualizerPresets.Frequencies.Length];
        _eqPresetButtons = presets;
        void ApplyPreset(string presetName)
        {
            foreach (var child in presets.Children)
            {
                if (child is System.Windows.Controls.Button other)
                    other.BorderBrush = string.Equals(other.Tag as string, presetName, StringComparison.OrdinalIgnoreCase)
                        ? ThemeBrush("Accent")
                        : ThemeBrush("Line");
            }

            var curve = EqualizerPresets.Get(presetName, _hub.Settings.General.EqualizerPresets);
            for (var i = 0; i < curve.Length && i < sliders.Length; i++)
            {
                bands[i] = curve[i];
                sliders[i].Value = curve[i];
            }

            UseApoFilter(device);
            _hub.UpdateSetting(device.Record.InstanceId, "eqPreset", JsonSerializer.SerializeToElement(presetName));
            _hub.UpdateSetting(device.Record.InstanceId, "eqBands", JsonSerializer.SerializeToElement(curve));
            ApplyHeadsetEq(device);
        }

        foreach (var entry in _hub.EqPresets())
        {
            var presetName = entry.Name;
            var button = new System.Windows.Controls.Button { Content = presetName, Tag = presetName, Opacity = entry.Cycle ? 1 : 0.42 };
            if (string.Equals(presetName, preset, StringComparison.OrdinalIgnoreCase))
                button.BorderBrush = ThemeBrush("Accent");
            button.ToolTip = entry.Cycle
                ? "Click to apply. Right-click to skip this preset on the volume wheel or remove it."
                : "Skipped by the volume wheel. Click to apply. Right-click to include it again or remove it.";
            button.Click += (_, _) => ApplyPreset(presetName);
            var menu = new ContextMenu();
            var cycle = new MenuItem { Header = "Use with volume wheel", IsCheckable = true, IsChecked = entry.Cycle };
            cycle.Click += (_, _) =>
            {
                _hub.SetEqPresetCycle(presetName, cycle.IsChecked == true);
                Render();
            };
            var remove = new MenuItem { Header = "Remove preset" };
            remove.Click += (_, _) =>
            {
                _hub.RemoveEqPreset(presetName);
                if (string.Equals(preset, presetName, StringComparison.OrdinalIgnoreCase))
                {
                    _hub.UpdateSetting(device.Record.InstanceId, "eqPreset", JsonSerializer.SerializeToElement("Flat"));
                    _hub.UpdateSetting(device.Record.InstanceId, "eqBands", JsonSerializer.SerializeToElement(EqualizerPresets.Get("Flat", _hub.Settings.General.EqualizerPresets)));
                }

                Render();
            };
            menu.Items.Add(cycle);
            menu.Items.Add(remove);
            button.ContextMenu = menu;
            presets.Children.Add(button);
        }

        var add = new System.Windows.Controls.Button { Content = "Add preset" };
        add.Click += (_, _) =>
        {
            var current = sliders.Select(slider => (int)Math.Round(slider.Value)).ToArray();
            var name = AskPresetName(preset == "Custom" ? "" : preset);
            if (string.IsNullOrWhiteSpace(name))
                return;
            _hub.AddEqPreset(name, current);
            ApplyPreset(name);
            Render();
        };
        presets.Children.Add(add);

        panel.Children.Add(Toggle("Equalizer", enabled, on =>
        {
            UseApoFilter(device);
            _hub.UpdateSetting(device.Record.InstanceId, "eqEnabled", JsonSerializer.SerializeToElement(on));
            ApplyHeadsetEq(device);
        }));
        panel.Children.Add(presets);
        panel.Children.Add(new TextBlock
        {
            Text = "Right-click a preset to skip it on the volume wheel or remove it. Add preset saves the sliders under a new name.",
            Foreground = ThemeBrush("Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8),
        });
        for (var i = 0; i < EqualizerPresets.Frequencies.Length; i++)
        {
            var index = i;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
            row.Children.Add(new TextBlock { Text = BandLabel(EqualizerPresets.Frequencies[i]), Width = 64, VerticalAlignment = VerticalAlignment.Center });
            var slider = new Slider { Minimum = -12, Maximum = 12, Value = bands[i], Width = 240, TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
            sliders[i] = slider;
            var readout = new TextBlock { Text = bands[i] + " dB", Width = 48, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            slider.ValueChanged += (_, _) => readout.Text = ((int)Math.Round(slider.Value)) + " dB";
            WatchSlider(slider, () =>
            {
                bands[index] = (int)Math.Round(slider.Value);
                UseApoFilter(device);
                _hub.UpdateSetting(device.Record.InstanceId, "eqPreset", JsonSerializer.SerializeToElement("Custom"));
                _hub.UpdateSetting(device.Record.InstanceId, "eqBands", JsonSerializer.SerializeToElement(bands));
                ApplyHeadsetEq(device);
            });
            row.Children.Add(slider);
            row.Children.Add(readout);
            panel.Children.Add(row);
        }

        _eqSliders = sliders;
        panel.Children.Add(Button("Open APO editor for this playback device", () =>
        {
            var message = _hub.OpenApoEditor(device.Record.InstanceId, false);
            if (!string.IsNullOrWhiteSpace(message))
                ShowApply(ApplyResult.NotApplied(device.Record.Nickname, message));
            return Task.CompletedTask;
        }));
        panel.Children.Add(MicrophoneApoControls(device));
        panel.Children.Add(MicTestButton(device));
        return panel;
    }

    private void ApplyHeadsetEq(LiveDevice device)
    {
        try
        {
            ShowApply(_hub.ApplyHeadsetFilter(device));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Equalizer apply failed");
            ShowApply(ApplyResult.NotApplied(device.Record.Nickname, "The equalizer could not be applied."));
        }
    }

    private string? AskPresetName(string suggested)
    {
        var box = new TextBox { Text = suggested, MinWidth = 240, Margin = new Thickness(16, 16, 16, 8) };
        var save = new System.Windows.Controls.Button { Content = "Save", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 0, 16, 16), IsDefault = true };
        var window = new Window
        {
            Title = "Add EQ preset",
            Width = 320,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = ThemeBrush("Bg"),
            Foreground = ThemeBrush("Ink"),
            Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "Name", Margin = new Thickness(16, 12, 16, 0) },
                    box,
                    save,
                },
            },
        };
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(box.Text))
                return;
            window.DialogResult = true;
        };
        return window.ShowDialog() == true ? (box.Text ?? "").Trim() : null;
    }

    private UIElement MicrophoneApoControls(LiveDevice device)
    {
        var profile = _hub.ActiveProfile(device);
        var on = profile?.Settings.TryGetValue("micApo", out var flag) == true && flag.ValueKind == JsonValueKind.True;
        var box = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        box.Children.Add(new TextBlock
        {
            Text = "Microphone Equalizer APO",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4),
        });
        box.Children.Add(new TextBlock
        {
            Text = "Attaches Equalizer APO to this headset microphone so you can edit its filters in the Configuration Editor.",
            Foreground = ThemeBrush("Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });
        box.Children.Add(Toggle("Equalizer APO for microphone", on, value =>
        {
            var message = _hub.SetMicrophoneApo(device.Record.InstanceId, value);
            ShowApply(message.Contains("is on", StringComparison.OrdinalIgnoreCase) || message.Contains("is off", StringComparison.OrdinalIgnoreCase)
                ? ApplyResult.Saved(device.Record.Nickname) with { Text = message }
                : ApplyResult.NotApplied(device.Record.Nickname, message));
            Render();
        }));
        box.Children.Add(Button("Open APO editor for this microphone", () =>
        {
            var message = _hub.OpenApoEditor(device.Record.InstanceId, true);
            if (!string.IsNullOrWhiteSpace(message))
                ShowApply(ApplyResult.NotApplied(device.Record.Nickname, message));
            return Task.CompletedTask;
        }));
        return box;
    }

    private void UseApoFilter(LiveDevice device)
    {
        if (AudioFilter(_hub.ActiveProfile(device)) == "crossfeed")
            return;
        _hub.UpdateSetting(device.Record.InstanceId, "audioFilter", JsonSerializer.SerializeToElement("apo"));
    }

    private UIElement PlaybackPicker(LiveDevice device)
    {
        var box = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        box.Children.Add(new TextBlock { Text = "Playback device" });
        var endpoints = AudioEndpoints.List().Where(item => item.Flow == "playback").ToList();
        var combo = new ComboBox { Width = 420, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var endpoint in endpoints)
            combo.Items.Add(endpoint);
        combo.DisplayMemberPath = nameof(AudioEndpoint.Name);
        var current = EndpointId(device);
        combo.SelectedItem = endpoints.FirstOrDefault(item => item.Id == current) ?? endpoints.FirstOrDefault();
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not AudioEndpoint selected)
                return;
            device.PlaybackEndpointId = selected.Id;
            _hub.UpdateSetting(device.Record.InstanceId, "playbackEndpoint", JsonSerializer.SerializeToElement(selected.Id));
            ShowApply(_hub.ApplyHeadsetFilter(device));
        };
        box.Children.Add(combo);
        return box;
    }

    private UIElement MicTestButton(LiveDevice device)
    {
        var box = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var button = new System.Windows.Controls.Button { Content = "Test microphone", HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 200 };
        var status = new TextBlock
        {
            Text = "Records three seconds, then plays them back.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("Muted"),
            Margin = new Thickness(0, 4, 0, 0),
        };
        button.Click += async (_, _) =>
        {
            if (_micTestBusy)
                return;
            _micTestBusy = true;
            button.IsEnabled = false;
            status.Text = "Recording… speak now.";
            try
            {
                var capture = CaptureEndpointId(device);
                var playback = EndpointId(device);
                var result = await MicCheck.RunAsync(capture, playback, CancellationToken.None);
                if (result == "ok")
                {
                    status.Text = "Played the last three seconds back.";
                    ShowApply(ApplyResult.Applied(device.Record.Nickname, ["microphone test"]));
                }
                else
                {
                    status.Text = result;
                    ShowApply(ApplyResult.NotApplied(device.Record.Nickname, result));
                }
            }
            catch (Exception ex)
            {
                status.Text = ex.Message;
                ShowApply(ApplyResult.NotApplied(device.Record.Nickname, ex.Message));
            }
            finally
            {
                _micTestBusy = false;
                button.IsEnabled = true;
            }
        };
        box.Children.Add(button);
        box.Children.Add(status);
        return box;
    }

    private static string AudioFilter(ProfileDocument? profile)
    {
        var stored = profile?.Settings.TryGetValue("audioFilter", out var element) == true ? element.GetString() : null;
        return stored is "apo" or "crossfeed" or "windows" ? stored : "windows";
    }

    private string? EndpointId(LiveDevice device)
    {
        var profile = _hub.ActiveProfile(device);
        var saved = profile?.Settings.TryGetValue("playbackEndpoint", out var element) == true ? element.GetString() : device.PlaybackEndpointId;
        return AudioRouting.Find(device, AudioEndpoints.List().Where(item => item.Flow == "playback"), saved)?.Id;
    }

    private void ApplyCapture(LiveDevice device)
    {
        var id = CaptureEndpointId(device);
        if (string.IsNullOrWhiteSpace(id))
        {
            ShowApply(ApplyResult.NotApplied(device.Record.Nickname, "No microphone endpoint was found."));
            return;
        }

        var profile = _hub.ActiveProfile(device);
        var level = 1f;
        if (profile?.Settings.TryGetValue("captureVolume", out var volume) == true && HubJson.TryInt32(volume, out var number))
            level = number / 100f;
        var muted = profile?.Settings.TryGetValue("muted", out var muteFlag) == true && muteFlag.ValueKind == JsonValueKind.True;
        AudioEndpoints.SetVolume(id, level, muted);
        ShowApply(ApplyResult.Applied(device.Record.Nickname, ["microphone volume " + Math.Round(level * 100)]));
    }

    private string? CaptureEndpointId(LiveDevice device) => _hub.HeadsetCaptureId(device);

    private int[] ReadBands(ProfileDocument? profile)
    {
        if (profile?.Settings.TryGetValue("eqBands", out var element) == true && element.ValueKind == JsonValueKind.Array)
        {
            var values = element.EnumerateArray().Select(item => HubJson.TryInt32(item, out var number) ? number : 0).ToArray();
            if (values.Length == EqualizerPresets.Frequencies.Length)
                return values;
        }

        var preset = profile?.Settings.TryGetValue("eqPreset", out var name) == true ? name.GetString() : "Flat";
        return EqualizerPresets.Get(preset, _hub.Settings.General.EqualizerPresets);
    }

    private static string BandLabel(int hz) => hz >= 1000 ? (hz / 1000) + "k" : hz + "Hz";

    private static ApplyResult Combine(IReadOnlyList<ApplyResult> results)
    {
        if (results.Count == 0)
            return ApplyResult.NotApplied("the scene", "No devices were connected.");
        var failed = results.Any(item => item.Failed);
        return new ApplyResult(results.Any(item => item.WrittenToDevice) && !failed, failed, string.Join(" ", results.Select(item => item.Text)));
    }

    private void ShowApply(ApplyResult result)
    {
        ApplyStatus.Visibility = Visibility.Visible;
        ApplyStatusText.Text = result.Text;
        ApplyStatus.Background = result.Failed
            ? ThemeBrush("Warn")
            : result.WrittenToDevice
                ? ThemeBrush("Applied")
                : ThemeBrush("Saved");
        _statusTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _statusTimer.Tick -= HideStatus;
        _statusTimer.Tick += HideStatus;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private void HideStatus(object? sender, EventArgs e)
    {
        _statusTimer?.Stop();
        ApplyStatus.Visibility = Visibility.Collapsed;
    }

    private UIElement ModulesPage()
    {
        var panel = Stack("Modules");
        panel.Children.Add(new TextBlock { Text = "Each device module loads only from the modules folder next to DeviceHub. A copy beside the program is refused. Extra modules install from a signed .dhub file into your local modules folder.", TextWrapping = TextWrapping.Wrap });
        foreach (var module in _hub.Modules)
            panel.Children.Add(new TextBlock
            {
                Text = $"{module.DisplayName} — {module.ModuleId} — {module.SignatureStatus} — {ModuleLocation(module.AssemblyPath)}",
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        panel.Children.Add(Button("Install a module file", async () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "DeviceHub module|*.dhub" };
            if (dialog.ShowDialog(this) != true || _hub is null)
                return;
            var loaded = await _hub.InstallAsync(dialog.FileName, _hub.Settings.Security.Keys());
            System.Windows.MessageBox.Show(this, loaded is null ? "The package was rejected. See the log." : "Installed " + loaded.DisplayName, "DeviceHub");
            Render();
        }));
        panel.Children.Add(Button("Open modules folder", () =>
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "modules");
            Directory.CreateDirectory(path);
            Launch.Open(path);
            return Task.CompletedTask;
        }));
        if (!string.IsNullOrWhiteSpace(_hub.HostError))
            panel.Children.Add(new TextBlock { Text = _hub.HostError });
        return panel;
    }

    private UIElement TrayPage()
    {
        var panel = Stack("Tray and notifications");
        var mode = new ComboBox { Width = 360, MinHeight = 36, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var item in new[] { "Off", "Combined", "PerDevice" })
            mode.Items.Add(item);
        mode.SelectedItem = _hub.Settings.Tray.Mode;
        mode.SelectionChanged += (_, _) =>
        {
            _hub.Settings.Tray.Mode = mode.SelectedItem as string ?? "Combined";
            _hub.Save();
            BuildTray();
        };
        panel.Children.Add(new TextBlock { Text = "Icon mode" });
        panel.Children.Add(mode);
        var style = new ComboBox { Width = 360, MinHeight = 36, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var item in new[] { "Icon", "Line", "Percent" })
            style.Items.Add(item);
        style.SelectedItem = _hub.Settings.Tray.BatteryStyle is "Line" or "Percent" ? _hub.Settings.Tray.BatteryStyle : "Icon";
        style.SelectionChanged += (_, _) =>
        {
            _hub.Settings.Tray.BatteryStyle = style.SelectedItem as string ?? "Icon";
            _hub.Save();
            UpdateTray();
        };
        panel.Children.Add(new TextBlock { Text = "Battery style" });
        panel.Children.Add(style);
        panel.Children.Add(Check("Horizontal battery", _hub.Settings.Tray.BatteryHorizontal, value =>
        {
            _hub.Settings.Tray.BatteryHorizontal = value;
            _hub.Save();
            UpdateTray();
        }));
        var low = new TextBox { Text = _hub.Settings.Tray.LowBatteryPercent.ToString(), Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
        low.LostFocus += (_, _) =>
        {
            if (int.TryParse(low.Text, out var value))
            {
                _hub.Settings.Tray.LowBatteryPercent = value;
                _hub.Save();
            }
        };
        panel.Children.Add(new TextBlock { Text = "Low battery percent" });
        panel.Children.Add(low);
        panel.Children.Add(Check("Toasts", _hub.Settings.Tray.Toasts, value =>
        {
            _hub.Settings.Tray.Toasts = value;
            _hub.Save();
        }));
        return panel;
    }

    private UIElement UpdatesPage()
    {
        var panel = Stack("Updates");
        var status = UpdateClient.LocalStatus(_hub.Settings.Updates);
        panel.Children.Add(new TextBlock { Text = status.Status, FontSize = 16 });
        panel.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(_hub.Settings.Updates.Repository) ? "Repository: none" : "Repository: " + _hub.Settings.Updates.Repository });
        var hours = new TextBox { Text = _hub.Settings.Updates.CheckIntervalHours.ToString(), Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
        hours.LostFocus += (_, _) =>
        {
            if (int.TryParse(hours.Text, out var value))
            {
                _hub.Settings.Updates.CheckIntervalHours = value;
                _hub.Save();
            }
        };
        panel.Children.Add(new TextBlock { Text = "Check interval (hours)" });
        panel.Children.Add(hours);
        panel.Children.Add(ChannelBox("Hub channel", _hub.Settings.Updates.HubChannel, value => _hub.Settings.Updates.HubChannel = value));
        panel.Children.Add(ChannelBox("Module channel", _hub.Settings.Updates.ModuleChannel, value => _hub.Settings.Updates.ModuleChannel = value));
        panel.Children.Add(Button("Check now", async () =>
        {
            var result = await UpdateClient.CheckAsync(_hub.Settings.Updates, "0.1.0", CancellationToken.None);
            _hub.Settings.Updates.Status = result.Status;
            _hub.Settings.Updates.LastCheckUtc = DateTimeOffset.UtcNow;
            _hub.Save();
            System.Windows.MessageBox.Show(this, result.Status, "DeviceHub");
            Render();
        }));
        return panel;
    }

    private UIElement ChannelBox(string label, string value, Action<string> save)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label });
        var box = new TextBox { Text = value, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        box.LostFocus += (_, _) =>
        {
            save(string.IsNullOrWhiteSpace(box.Text) ? "stable" : box.Text.Trim());
            _hub.Save();
        };
        panel.Children.Add(box);
        return panel;
    }

    private UIElement DebugConsole()
    {
        var panel = new StackPanel();
        var devices = _hub.Devices.ToList();
        var picker = new ComboBox { Width = 280, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var device in devices)
            picker.Items.Add(device.Record.Nickname);
        if (devices.Count > 0)
            picker.SelectedIndex = 0;
        var details = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            Height = 180,
            FontFamily = new FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            TextWrapping = TextWrapping.Wrap,
        };
        void Fill()
        {
            var device = devices.ElementAtOrDefault(picker.SelectedIndex);
            if (device is null)
            {
                details.Text = "No device is connected.";
                return;
            }

            var values = device.Snapshot.Values.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => item.Key + " = " + item.Value);
            var backups = ProfileLibrary.ListBackups(device.Record.InstanceId).Take(8).Select(System.IO.Path.GetFileName);
            var log = _hub.LogTail().Where(line =>
                line.Contains(device.Record.Nickname, StringComparison.OrdinalIgnoreCase)
                || line.Contains(device.Record.InstanceId, StringComparison.OrdinalIgnoreCase)).TakeLast(20);
            details.Text = string.Join(Environment.NewLine, values)
                + Environment.NewLine + "Backups: " + string.Join(", ", backups)
                + Environment.NewLine + string.Join(Environment.NewLine, log);
        }

        picker.SelectionChanged += (_, _) => Fill();
        Fill();
        panel.Children.Add(new TextBlock { Text = "Device, reported features, backups, and recent log lines" });
        panel.Children.Add(picker);
        panel.Children.Add(details);
        var hex = new TextBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = "Hex output report. Every send is logged." });
        panel.Children.Add(hex);
        panel.Children.Add(Button("Send", async () =>
        {
            var device = devices.ElementAtOrDefault(picker.SelectedIndex);
            if (device is null)
                return;
            var bytes = Convert.FromHexString(hex.Text.Replace(" ", ""));
            var result = await _hub.SendRawAsync(device.Record.InstanceId, bytes);
            System.Windows.MessageBox.Show(this, result, "DeviceHub");
        }));
        return panel;
    }

    private UIElement SecurityPage()
    {
        var panel = Stack("Security");
        panel.Children.Add(ServiceSection());
        panel.Children.Add(new TextBlock { Text = "A module you choose to trust still runs as you. It does not receive a HID handle. Unsigned packages stay unloaded unless developer mode is on." });
        panel.Children.Add(Check("Developer mode", _hub.Settings.Security.DeveloperMode, value =>
        {
            _hub.Settings.Security.DeveloperMode = value;
            _hub.Save();
        }));
        panel.Children.Add(Check("Raw command console", _hub.Settings.Security.RawConsoleEnabled, value =>
        {
            _hub.Settings.Security.RawConsoleEnabled = value;
            _hub.Save();
        }));
        if (_hub.Settings.Security.DeveloperMode && _hub.Settings.Security.RawConsoleEnabled)
            panel.Children.Add(DebugConsole());

        var keyBox = new TextBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = "Import a trusted public key (base64)" });
        panel.Children.Add(keyBox);
        panel.Children.Add(Button("Trust key", () =>
        {
            _hub.Settings.Security.TrustedPublicKeys.Add(keyBox.Text.Trim());
            _hub.Save();
            return Task.CompletedTask;
        }));
        return panel;
    }

    // Fans, CPU temperature, hardware details and some headset features need administrator
    // rights. The DeviceHub Service starts DeviceHub with them.
    private UIElement ServiceSection()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        var installed = ServiceClient.Installed;
        var here = string.Equals(ServiceClient.Folder?.TrimEnd('\\'), AppContext.BaseDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        var state = Elevation.IsAdmin
            ? "DeviceHub runs with administrator rights."
            : installed
                ? "DeviceHub runs without administrator rights. The DeviceHub Service starts only the copy in " + ServiceClient.Folder + "."
                : "DeviceHub runs without administrator rights. GPU fans, CPU temperature, hardware details and some headset features are not available.";
        panel.Children.Add(new TextBlock { Text = "DeviceHub Service", FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = state + " The service starts DeviceHub with administrator rights and gives the GPU fans back to the card if DeviceHub ends. Installing copies DeviceHub to " + ServiceSetup.Target + ".", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) });
        async Task Run(string argument, string done)
        {
            var (ok, message) = await Task.Run(() => ServiceSetup.RunElevated(argument));
            System.Windows.MessageBox.Show(this, ok ? done : message, "DeviceHub");
            if (ok && argument == ServiceSetup.InstallArgument && !Elevation.IsAdmin && ServiceClient.Start(App.LaunchedMinimized))
            {
                ShutdownHub();
                System.Windows.Application.Current.Shutdown(0);
                return;
            }

            Render();
        }

        if (!installed || !here)
            panel.Children.Add(Button(installed ? "Update the service with this copy of DeviceHub" : "Install DeviceHub Service", () => Run(ServiceSetup.InstallArgument, "The DeviceHub Service is installed.")));
        if (installed)
            panel.Children.Add(Button("Remove DeviceHub Service", () => Run(ServiceSetup.RemoveArgument, "The DeviceHub Service is removed. DeviceHub runs without administrator rights from its next start.")));
        return panel;
    }

    private UIElement LoggingPage()
    {
        var panel = Stack("Logging");
        var level = new ComboBox { Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var item in new[] { "Verbose", "Debug", "Information", "Warning", "Error" })
            level.Items.Add(item);
        level.SelectedItem = _hub.Settings.Logging.Level;
        level.SelectionChanged += (_, _) =>
        {
            _hub.Settings.Logging.Level = level.SelectedItem as string ?? "Debug";
            HubLog.SetLevel(_hub.Settings.Logging.Level);
            _hub.Save();
        };
        panel.Children.Add(level);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 8) };
        tools.Children.Add(Button("Clear log", () =>
        {
            _hub.ClearLog();
            Render();
            return Task.CompletedTask;
        }));
        panel.Children.Add(tools);

        var tabs = new TabControl { Height = 460 };
        var deviceFilter = new TextBox { Margin = new Thickness(0, 8, 0, 8) };
        var devicePicker = new ComboBox { Width = 280, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        devicePicker.Items.Add(new LogDeviceOption(null, "All devices"));
        foreach (var device in _hub.Devices.OrderBy(item => item.Record.Nickname, StringComparer.OrdinalIgnoreCase))
            devicePicker.Items.Add(new LogDeviceOption(device.Record.InstanceId, device.Record.Nickname));
        devicePicker.SelectedIndex = 0;
        var deviceLog = LogBox();
        System.Windows.Controls.Button deviceClear = null!;
        deviceClear = Button("Clear this device", () =>
        {
            if (devicePicker.SelectedItem is LogDeviceOption selected && !string.IsNullOrWhiteSpace(selected.InstanceId))
                _hub.ClearLog(selected.InstanceId);
            FillDeviceLog();
            return Task.CompletedTask;
        });
        void FillDeviceLog()
        {
            var selected = devicePicker.SelectedItem as LogDeviceOption;
            deviceClear.Visibility = string.IsNullOrWhiteSpace(selected?.InstanceId) ? Visibility.Collapsed : Visibility.Visible;
            var lines = string.IsNullOrWhiteSpace(selected?.InstanceId) ? _hub.DeviceLog() : _hub.DeviceLog(selected.InstanceId);
            deviceLog.Text = FilteredLog(lines, deviceFilter.Text);
        }
        devicePicker.SelectionChanged += (_, _) => FillDeviceLog();
        deviceFilter.TextChanged += (_, _) => FillDeviceLog();
        var devicePane = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 8, 0, 0) };
        var deviceHead = new StackPanel();
        DockPanel.SetDock(deviceHead, Dock.Top);
        deviceHead.Children.Add(devicePicker);
        deviceHead.Children.Add(deviceFilter);
        deviceHead.Children.Add(deviceClear);
        devicePane.Children.Add(deviceHead);
        devicePane.Children.Add(deviceLog);
        tabs.Items.Add(new TabItem { Header = "Devices", Content = devicePane });

        var appFilter = new TextBox { Margin = new Thickness(0, 8, 0, 8) };
        var appLog = LogBox();
        void FillAppLog() => appLog.Text = FilteredLog(_hub.AppLog(), appFilter.Text);
        appFilter.TextChanged += (_, _) => FillAppLog();
        var appPane = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(appFilter, Dock.Top);
        appPane.Children.Add(appFilter);
        appPane.Children.Add(appLog);
        tabs.Items.Add(new TabItem { Header = "App", Content = appPane });
        panel.Children.Add(tabs);
        FillDeviceLog();
        FillAppLog();
        return panel;
    }

    private UIElement DiagnosticsPage()
    {
        var panel = Stack("Diagnostics");
        panel.Children.Add(new TextBlock { Text = "Module host: " + (_hub.HostError ?? "connected") });
        foreach (var conflict in _hub.Conflicts.DistinctBy(item => item.Pid))
            panel.Children.Add(new TextBlock { Text = $"{conflict.Product} {conflict.ImageName} pid {conflict.Pid}" });
        foreach (var device in _hub.Devices)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"{device.Record.Nickname} busy={device.CollectionBusy} {device.LastError} {device.Snapshot.Firmware} {device.Snapshot.LastError}",
                Margin = new Thickness(0, 6, 0, 0),
            });
        }

        panel.Children.Add(Button("Export diagnostics zip", () =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "Zip|*.zip", FileName = "devicehub-diagnostics.zip" };
            if (dialog.ShowDialog(this) == true)
                _hub.ExportDiagnostics(dialog.FileName);
            return Task.CompletedTask;
        }));
        return panel;
    }

    private static StackPanel Stack(string title)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 22, Margin = new Thickness(0, 0, 0, 12) });
        return panel;
    }

    private UIElement ModeButton(LiveDevice device)
    {
        var button = HeaderIconButton(ModeTip(device));
        _modeButton = button;
        _modeGlyph = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Content = _modeGlyph;
        PaintModeButton(button, device);
        button.Click += async (_, _) =>
        {
            var onboard = IsOnboardMode(device) ?? (_hub.ActiveProfile(device)?.Settings.TryGetValue("storage", out var kept) == true && WantsOnboard(kept.ToString()));
            _hub.UpdateSetting(device.Record.InstanceId, "storage", JsonSerializer.SerializeToElement(onboard ? "software" : "on Device"));
            ShowApply(await _hub.ApplyActiveAsync(device, onboard ? "mode-host" : "mode-onboard"));
            PaintModeButton(button, device);
        };
        return button;
    }

    // Null until the mouse itself has reported its mode on this connection.
    private static bool? IsOnboardMode(LiveDevice device) =>
        device.Snapshot.Values.TryGetValue("onboardMode", out var live) && !string.IsNullOrWhiteSpace(live)
            ? live.Equals("onboard", StringComparison.OrdinalIgnoreCase)
            : null;

    private static string ModeLabel(LiveDevice device) => IsOnboardMode(device) switch
    {
        true => "OB",
        false => "SW",
        null => "–",
    };

    private static string ModeTip(LiveDevice device) => IsOnboardMode(device) switch
    {
        true => "Onboard mode. Click for software mode so DeviceHub can set report rate.",
        false => "Software mode. Click for onboard mode to use the profile stored on the mouse.",
        null => "The mouse has not reported its mode yet.",
    };

    private void PaintModeButton(System.Windows.Controls.Button button, LiveDevice device)
    {
        var software = IsOnboardMode(device) == false;
        if (_modeGlyph is not null)
        {
            _modeGlyph.Text = ModeLabel(device);
            _modeGlyph.Foreground = software ? Brushes.White : ThemeBrush("Muted");
        }

        button.Background = software ? ThemeBrush("ControlOn") : ThemeBrush("Control");
        button.ToolTip = ModeTip(device);
        System.Windows.Automation.AutomationProperties.SetName(button, ModeTip(device));
    }

    private UIElement BatteryButton(LiveDevice device)
    {
        var button = HeaderIconButton(BatteryTip(device));
        var meter = new Grid { Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _batteryMeter = meter;
        _batteryButton = button;
        PaintBatteryMeter(meter, device);
        button.Content = meter;
        button.Opacity = device.Record.ShowTrayIcon ? 1 : 0.42;
        button.PreviewMouseLeftButtonDown += (_, _) =>
        {
            _trayPreviewInstance = device.Record.InstanceId;
            UpdateTray();
        };
        button.PreviewMouseLeftButtonUp += (_, _) =>
        {
            _trayPreviewInstance = null;
            UpdateTray();
        };
        button.LostMouseCapture += (_, _) =>
        {
            if (_trayPreviewInstance is null)
                return;
            _trayPreviewInstance = null;
            UpdateTray();
        };
        button.Click += (_, _) =>
        {
            device.Record.ShowTrayIcon = !device.Record.ShowTrayIcon;
            _hub.Save();
            PaintBatteryMeter(meter, device);
            button.Opacity = device.Record.ShowTrayIcon ? 1 : 0.42;
            UpdateTray();
        };
        return button;
    }

    private void PaintBatteryMeter(Grid meter, LiveDevice device)
    {
        meter.Children.Clear();
        var percent = device.Snapshot.BatteryPercent;
        var charging = string.Equals(device.Snapshot.BatteryStatus, "charging", StringComparison.OrdinalIgnoreCase)
            || string.Equals(device.Snapshot.BatteryStatus, "full", StringComparison.OrdinalIgnoreCase);
        var stage = percent is int level ? TrayIcons.ChargeBand(level) : 0;
        var fill = percent is null
            ? Color.FromRgb(154, 160, 168)
            : System.Windows.Media.Color.FromArgb(TrayIcons.Level(percent.Value).A, TrayIcons.Level(percent.Value).R, TrayIcons.Level(percent.Value).G, TrayIcons.Level(percent.Value).B);
        var brush = new SolidColorBrush(fill);
        var nub = new Border
        {
            Width = 7,
            Height = 3,
            CornerRadius = new CornerRadius(1),
            Background = brush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var shell = new Border
        {
            Width = 14,
            Height = 17,
            Margin = new Thickness(0, 4, 0, 0),
            BorderBrush = new SolidColorBrush(Color.FromRgb(236, 238, 242)),
            BorderThickness = new Thickness(1.6),
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var bars = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(2, 2, 2, 2),
        };
        for (var i = 4; i >= 1; i--)
        {
            bars.Children.Add(new Border
            {
                Height = 2.4,
                Margin = new Thickness(0, 0, 0, 1.2),
                Background = i <= stage ? brush : new SolidColorBrush(Color.FromArgb(40, fill.R, fill.G, fill.B)),
                CornerRadius = new CornerRadius(0.6),
            });
        }

        shell.Child = bars;
        meter.Children.Add(nub);
        meter.Children.Add(shell);
        if (charging)
        {
            meter.Children.Add(new TextBlock
            {
                Text = "\uE945",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 9,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -1, 0, 0),
            });
        }
    }

    private static string BatteryTip(LiveDevice device)
    {
        if (device.Snapshot.BatteryPercent is int percent)
        {
            var status = string.IsNullOrWhiteSpace(device.Snapshot.BatteryStatus) ? "" : " · " + device.Snapshot.BatteryStatus;
            return percent + "%" + status + BatteryHoursLine(device) + " — click to pin or unpin this battery in the tray";
        }

        return "Battery not reported — click to pin or unpin this device in the tray";
    }

    private static string BatteryHoursLine(LiveDevice device)
    {
        var hours = BatteryEstimate.HoursText(device.BatteryHistory, device.Snapshot.BatteryPercent, device.Snapshot.BatteryStatus);
        return string.IsNullOrWhiteSpace(hours) ? "" : " · ~" + hours;
    }

    private static string LinkGlyph(LiveDevice device)
    {
        var link = (device.Snapshot.Link ?? "").ToLowerInvariant();
        return link switch
        {
            "wired" => "\uE83E",
            "charging" => "\uE83E",
            "connected" or "lightspeed" or "bluetooth" => "\uE701",
            "searching" or "starting" => "\uE895",
            "lost" or "disconnected" => "\uEA39",
            _ when link.Length > 0 => "\uE8F2",
            _ => "\uE9CE",
        };
    }

    private Brush LinkBrush(LiveDevice device)
    {
        var link = (device.Snapshot.Link ?? "").ToLowerInvariant();
        return link switch
        {
            "charging" or "wired" => new SolidColorBrush(Color.FromRgb(224, 168, 40)),
            "connected" or "lightspeed" or "bluetooth" => new SolidColorBrush(Color.FromRgb(70, 190, 110)),
            "searching" or "starting" => new SolidColorBrush(Color.FromRgb(224, 168, 40)),
            "lost" or "disconnected" or "offline" => new SolidColorBrush(Color.FromRgb(232, 84, 70)),
            _ => ThemeBrush("Muted"),
        };
    }

    private static string LinkTip(LiveDevice device) =>
        string.IsNullOrWhiteSpace(device.Snapshot.Link) ? "Waiting for status" : TitleCase(device.Snapshot.Link);

    private static UIElement MainsPowerIcon()
    {
        return new Border
        {
            Width = 40,
            Height = 40,
            Margin = new Thickness(8, 0, 0, 0),
            Background = ThemeBrush("Control"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            IsHitTestVisible = false,
            ToolTip = "Mains powered",
            Child = HeaderGlyph("\uE945", 16, new SolidColorBrush(Color.FromRgb(70, 190, 110))),
        };
    }

    private static System.Windows.Controls.Button HeaderIconButton(string tooltip)
    {
        var button = new System.Windows.Controls.Button
        {
            Width = 40,
            Height = 40,
            MinWidth = 40,
            MinHeight = 40,
            Padding = new Thickness(0),
            Margin = new Thickness(8, 0, 0, 0),
            Background = ThemeBrush("Control"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            ToolTip = tooltip,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
        };
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static TextBlock HeaderGlyph(string glyph, double size, Brush brush) =>
        new()
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = size,
            Foreground = brush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };

    private static UIElement PowerGlyph(Brush brush) =>
        new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M12,2 L12,10 M6.1,5.4 A7.2,7.2 0 1 0 17.9,5.4"),
            Stroke = brush,
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

    private static CheckBox Check(string label, bool value, Action<bool> changed)
    {
        var box = new CheckBox
        {
            Content = label,
            IsChecked = value,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        box.Click += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    private static System.Windows.Controls.Button Toggle(string label, bool value, Action<bool> changed)
    {
        var button = new System.Windows.Controls.Button { HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 220 };
        void Paint(bool on)
        {
            button.Content = label + (on ? " — Deactivate" : " — Activate");
            button.Tag = on;
            button.Background = on ? ThemeBrush("ControlOn") : ThemeBrush("Control");
        }

        Paint(value);
        button.Click += (_, _) =>
        {
            var next = button.Tag is not true;
            Paint(next);
            changed(next);
        };
        return button;
    }

    private void PaintToggle(System.Windows.Controls.Button button, string label, bool on)
    {
        button.Content = label + (on ? " — Deactivate" : " — Activate");
        button.Tag = on;
        button.Background = on ? ThemeBrush("ControlOn") : ThemeBrush("Control");
    }

    private UIElement DeviceGallery()
    {
        var devices = SelectorDevices().ToList();
        var wrap = _hub.Settings.General.SelectorRows && devices.Count > 1;
        UIElement content;
        if (wrap)
        {
            var flow = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var device in devices)
                AddPreview(flow, SelectorName(device), device);
            content = flow;
        }
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var device in devices)
                AddPreview(row, SelectorName(device), device);
            content = row;
        }

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Disabled,
            PanningMode = wrap ? PanningMode.VerticalOnly : PanningMode.HorizontalOnly,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Top,
            Content = content,
            Margin = new Thickness(0, 0, 48, 12),
            Padding = new Thickness(0, 0, 0, 6),
        };
        var showHidden = _hub.Settings.General.ShowHiddenDevices;
        var toggle = HeaderIconButton(showHidden
            ? "Hide system, dongle, ghost, and user-hidden devices"
            : "Show hidden, system, dongle, and ghost devices");
        toggle.Margin = new Thickness(8, 0, 0, 12);
        toggle.HorizontalAlignment = HorizontalAlignment.Right;
        toggle.VerticalAlignment = VerticalAlignment.Top;
        toggle.Background = showHidden ? ThemeBrush("Accent") : ThemeBrush("Control");
        toggle.BorderBrush = showHidden ? ThemeBrush("Accent") : ThemeBrush("Line");
        toggle.Content = HeaderGlyph("\uE7B3", 16, showHidden ? Brushes.White : ThemeBrush("Ink"));
        toggle.Click += (_, _) =>
        {
            _hub.SetShowHiddenDevices(!showHidden);
            Render();
        };
        var ready = false;
        scroller.ScrollChanged += (_, _) =>
        {
            if (ready)
                _selectorOffset = scroller.HorizontalOffset;
        };
        _selectorScroller = scroller;
        RestoreSelectorOffset(scroller);
        Dispatcher.BeginInvoke(() => ready = true, DispatcherPriority.ContextIdle);
        var host = new Grid { Tag = "device-selector" };
        host.RequestBringIntoView += (_, e) => e.Handled = true;
        host.Children.Add(scroller);
        host.Children.Add(toggle);
        host.PreviewMouseWheel += (_, e) =>
        {
            if (scroller.ScrollableWidth <= 0)
                return;
            scroller.ScrollToHorizontalOffset(Math.Clamp(
                scroller.HorizontalOffset - e.Delta / 120.0 * 192,
                0,
                scroller.ScrollableWidth));
            e.Handled = true;
        };
        return host;
    }

    private void AddPreview(Panel row, string name, LiveDevice device)
    {
        var instanceId = device.Record.InstanceId;
        var enabled = device.ModuleActive;
        var connected = device.Snapshot.Connected;
        var dimmed = !enabled || !connected;
        var body = new StackPanel { Opacity = dimmed ? 0.45 : 1 };
        body.Children.Add(DeviceArt.Preview(device, dimmed ? Color.FromRgb(70, 74, 82) : GlowFor(instanceId), 220, 108, !dimmed));
        body.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = dimmed ? ThemeBrush("Muted") : ThemeBrush("Ink"),
        });
        var kind = SelectorKind(device);
        if (!string.IsNullOrWhiteSpace(kind))
        {
            body.Children.Add(new TextBlock
            {
                Text = kind,
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0),
                Foreground = ThemeBrush("Muted"),
            });
        }

        var selected = instanceId == _selectedInstance;
        var card = new Border
        {
            Width = 244,
            Margin = new Thickness(0, 0, 6, 6),
            Padding = new Thickness(12, 12, 12, 14),
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrush("Card"),
            BorderBrush = selected ? ThemeBrush("Accent") : ThemeBrush("Line"),
            BorderThickness = new Thickness(selected ? 2 : 1),
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = body,
            Opacity = 1,
            AllowDrop = true,
        };
        var hidden = _hub.IsSelectorHidden(instanceId);
        var edit = new MenuItem { Header = "Edit" };
        edit.Click += (_, _) => RenameDevice(instanceId);
        var hide = new MenuItem { Header = hidden ? "Show in selector" : "Hide" };
        hide.Click += (_, _) =>
        {
            _hub.SetSelectorHidden(instanceId, !hidden);
            if (!hidden && _selectedInstance == instanceId)
                _selectedInstance = SelectorDevices().FirstOrDefault(item => item.Record.InstanceId != instanceId)?.Record.InstanceId;
            Render();
        };
        card.ContextMenu = new ContextMenu { Items = { edit, hide } };
        var dragOrigin = (Point?)null;
        var dragged = false;
        var pressedHere = false;
        card.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left)
                return;
            pressedHere = true;
            dragOrigin = e.GetPosition(card);
            dragged = false;
        };
        card.MouseMove += (_, e) =>
        {
            if (dragOrigin is not Point start || e.LeftButton != MouseButtonState.Pressed)
                return;
            var now = e.GetPosition(card);
            if (Math.Abs(now.X - start.X) + Math.Abs(now.Y - start.Y) < 8)
                return;
            dragged = true;
            dragOrigin = null;
            DragDrop.DoDragDrop(card, new DataObject(SelectorDragFormat, instanceId), DragDropEffects.Move);
        };
        card.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(SelectorDragFormat) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        };
        card.Drop += (_, e) =>
        {
            if (e.Data.GetData(SelectorDragFormat) is not string fromId)
                return;
            _hub.ReorderSelector(fromId, instanceId);
            Render();
        };
        card.MouseLeftButtonUp += (_, _) =>
        {
            var choose = pressedHere;
            pressedHere = false;
            dragOrigin = null;
            if (!choose || dragged)
                return;
            _selectedInstance = instanceId;
            Render();
        };
            card.RequestBringIntoView += (_, e) => e.Handled = true;
            row.Children.Add(card);
    }

    private const string SelectorDragFormat = "DeviceHub.SelectorDevice";

    private string SelectorKind(LiveDevice? device)
    {
        if (device is null)
            return "";
        var parts = new List<string>();
        if (_hub.IsSelectorHidden(device.Record.InstanceId))
            parts.Add("Hidden");
        if (device.Module.IsCable(device.Record.ProductId))
            parts.Add("Cable");
        else if (device.Module.IsVirtual(device.Record))
            parts.Add("System");
        else if (!device.Present)
            parts.Add("Offline");
        else if (_hub.IsHidden(device))
            parts.Add("Dongle");
        return string.Join(" · ", parts);
    }

    private static string OfficialName(LiveDevice device) =>
        DeviceNaming.Official(device.Module, device.Record.Manufacturer, device.Hardware.Product, device.Hardware.BusReportedName, device.Hardware.VendorId, device.Hardware.ProductId);

    private string CardTitle(LiveDevice device)
    {
        string title;
        if (device.Module.IsMonitor())
            title = MonitorLabel(device);
        else if (!string.IsNullOrWhiteSpace(device.Record.Nickname)
            && !device.Record.Nickname.Equals(device.Module.DisplayName, StringComparison.OrdinalIgnoreCase)
            && !device.Module.IsStandIn(device.Record.Nickname))
            title = device.Record.Nickname;
        else if (device.Module.IsGpu() && device.Snapshot.Values.TryGetValue("gpuName", out var gpuName) && !string.IsNullOrWhiteSpace(gpuName))
            title = gpuName;
        else
            title = device.Module.OfficialName(device.Record.VendorId, device.Record.ProductId)
                ?? device.Module.OfficialName(device.Hardware.VendorId, device.Hardware.ProductId)
                ?? (string.IsNullOrWhiteSpace(device.Record.Product) || device.Record.Product.Equals(device.Module.DisplayName, StringComparison.OrdinalIgnoreCase)
                    ? OfficialName(device)
                    : device.Record.Product);
        var linked = _hub.LinkedMembers(device).Count;
        return linked > 0 ? title + " · " + (linked + 1) + " linked" : title;
    }

    private string SelectorName(LiveDevice device)
    {
        var own = BaseSelectorName(device);
        var peers = _hub.LinkedMembers(device).Select(BaseSelectorName).ToList();
        return peers.Count == 0 ? own : MergeNames(new[] { own }.Concat(peers).ToList());
    }

    private string BaseSelectorName(LiveDevice device) =>
        device.Module.IsMonitor()
            ? MonitorLabel(device)
            : string.IsNullOrWhiteSpace(device.Record.Nickname) || device.Module.IsStandIn(device.Record.Nickname)
                ? OfficialName(device)
                : device.Record.Nickname;

    private static string MergeNames(IReadOnlyList<string> names)
    {
        if (names.Count == 0)
            return "";
        var prefix = names[0];
        foreach (var name in names.Skip(1))
        {
            var index = 0;
            var limit = Math.Min(prefix.Length, name.Length);
            while (index < limit && prefix[index] == name[index])
                index++;
            while (index > 0 && prefix[index - 1] is not (' ' or '·' or '-' or '/'))
                index--;
            prefix = prefix[..index];
        }

        var tails = names
            .Select(name => name.Length >= prefix.Length ? name[prefix.Length..].Trim(' ', '·', '-', '/') : name)
            .Where(tail => tail.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (tails.Count == 0)
            return names[0];
        return prefix.Trim().TrimEnd('·', '-', '/', ' ') + " · " + string.Join(" / ", tails);
    }

    private string MonitorLabel(LiveDevice device)
    {
        var official = device.Snapshot.Values.TryGetValue("monitorName", out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : string.IsNullOrWhiteSpace(device.Record.Nickname) ? device.Hardware.Product : device.Record.Nickname;
        var slot = DeviceSlot(device);
        return slot.Length == 0 ? official : official + " · " + slot;
    }

    // Linked hardware shares one name, so each one gets a number. Order follows
    // the desktop position when the device has one, then a stable id.
    private string DeviceSlot(LiveDevice device)
    {
        var group = new List<LiveDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Take(LiveDevice item)
        {
            if (seen.Add(item.Record.InstanceId))
                group.Add(item);
        }

        Take(device);
        foreach (var peer in _hub.LinkedMembers(device))
            Take(peer);
        if (group.Count < 2)
            return "";
        group.Sort((left, right) =>
        {
            var order = SlotOrder(left).CompareTo(SlotOrder(right));
            return order != 0
                ? order
                : string.Compare(left.Record.InstanceId, right.Record.InstanceId, StringComparison.OrdinalIgnoreCase);
        });
        var index = group.FindIndex(item => item.Record.InstanceId.Equals(device.Record.InstanceId, StringComparison.OrdinalIgnoreCase));
        var word = device.Module.IsMonitor() ? "Screen" : "Unit";
        return word + " " + (index + 1);
    }

    private static long SlotOrder(LiveDevice device)
    {
        if (!int.TryParse(device.Snapshot.Values.GetValueOrDefault("screenX"), out var x))
            return long.MaxValue;
        var y = int.TryParse(device.Snapshot.Values.GetValueOrDefault("screenY"), out var down) ? down : 0;
        return ((long)x << 20) + y;
    }

    private TextBlock SlotCaption(string text) => new()
    {
        Text = text,
        Foreground = ThemeBrush("Muted"),
        Margin = new Thickness(0, 2, 0, 4),
    };

    private static string? MonitorFieldText(LiveDevice device, ProfileDocument? profile, string key)
    {
        if (device.Snapshot.Values.TryGetValue(key, out var live)
            && !string.IsNullOrWhiteSpace(live)
            && live is not "Not read yet")
            return live;
        if (profile?.Settings.TryGetValue(key, out var element) == true)
        {
            var stored = HubJson.ReadString(element);
            if (!string.IsNullOrWhiteSpace(stored) && !(key == "gameVisual" && stored == "0"))
                return stored;
        }

        return null;
    }

    private UIElement DisplayModePicker(LiveDevice device, SettingField field)
    {
        var combo = new ComboBox { Width = 360, MinHeight = 36, HorizontalAlignment = HorizontalAlignment.Left };
        var modes = DisplayModes(device);
        var profile = _hub.ActiveProfile(device);
        var current = device.Snapshot.Values.TryGetValue("currentMode", out var live) ? live : null;
        var items = field.Kind == "display-resolution"
            ? modes.Select(item => item.Resolution).Distinct().ToList()
            : field.Kind == "display-refresh"
                ? RefreshChoices(modes, MonitorFieldText(device, profile, "resolution") ?? ParseResolutionLabel(current))
                : modes.Select(item => item.Label).ToList();
        foreach (var item in items)
            combo.Items.Add(item);
        var stored = MonitorFieldText(device, profile, field.Key);
        if (field.Kind == "display-refresh" && stored is not null && !stored.EndsWith(" Hz", StringComparison.Ordinal))
            stored += " Hz";
        if (field.Kind == "display-resolution" && stored is null)
            stored = ParseResolutionLabel(current);
        if (field.Kind == "display-refresh" && stored is null)
            stored = ParseRefreshLabel(current);
        combo.SelectedItem = stored is not null && combo.Items.Contains(stored)
            ? stored
            : field.Kind == "display-mode" && current is not null && combo.Items.Contains(current)
                ? current
                : combo.Items.Cast<object>().FirstOrDefault();
        combo.SelectionChanged += async (_, _) =>
        {
            if (combo.SelectedItem is not string choice)
                return;
            if (field.Kind == "display-resolution")
            {
                _hub.UpdateSetting(device.Record.InstanceId, "resolution", JsonSerializer.SerializeToElement(choice));
                var refresh = BestRefresh(modes, choice, MonitorFieldText(device, profile, "refreshRate") ?? ParseRefreshLabel(current));
                if (refresh is not null)
                    _hub.UpdateSetting(device.Record.InstanceId, "refreshRate", JsonSerializer.SerializeToElement(refresh.Replace(" Hz", "", StringComparison.Ordinal)));
            }
            else if (field.Kind == "display-refresh")
            {
                var hz = choice.Replace(" Hz", "", StringComparison.Ordinal);
                _hub.UpdateSetting(device.Record.InstanceId, "refreshRate", JsonSerializer.SerializeToElement(hz));
                var resolution = MonitorFieldText(device, profile, "resolution") ?? ParseResolutionLabel(current);
                if (resolution is not null)
                    _hub.UpdateSetting(device.Record.InstanceId, "resolution", JsonSerializer.SerializeToElement(resolution));
            }
            else
                _hub.UpdateSetting(device.Record.InstanceId, field.Key, JsonSerializer.SerializeToElement(choice));
            ShowApply(await _hub.ApplyActiveAsync(device, field.Kind == "display-mode" ? "displayMode" : field.Key));
            if (field.Kind is "display-refresh" or "display-resolution")
                Render();
        };
        return combo;
    }

    private async Task ApplyMonitor(LiveDevice device, string key)
    {
        ShowApply(await _hub.ApplyActiveAsync(device, key));
        if (key is "vrr" or "uniformBrightness" or "frameRateBoost" or "elmb" or "gameVisual" or "inputSelect")
            Render();
    }

    private static List<(string Label, string Resolution, string Refresh)> DisplayModes(LiveDevice device)
    {
        var modes = new List<(string Label, string Resolution, string Refresh)>();
        if (device.Snapshot.Values.TryGetValue("displayModes", out var json) && !string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        var label = item.GetString() ?? "";
                        if (label.Length == 0)
                            continue;
                        modes.Add((label, ParseResolutionLabel(label) ?? label, ParseRefreshLabel(label) ?? ""));
                    }
                }
            }
            catch
            {
            }
        }

        if (modes.Count == 0)
        {
            modes.Add(("3840 × 2160 @ 240 Hz", "3840 × 2160", "240 Hz"));
            modes.Add(("3840 × 2160 @ 120 Hz", "3840 × 2160", "120 Hz"));
            modes.Add(("1920 × 1080 @ 480 Hz", "1920 × 1080", "480 Hz"));
            modes.Add(("1920 × 1080 @ 240 Hz", "1920 × 1080", "240 Hz"));
        }

        return modes;
    }

    private static List<string> RefreshChoices(List<(string Label, string Resolution, string Refresh)> modes, string? resolution)
    {
        var matches = modes
            .Where(item => resolution is null || item.Resolution == resolution)
            .Select(item => item.Refresh)
            .Where(item => item.Length > 0)
            .Distinct()
            .ToList();
        return matches.Count > 0 ? matches : modes.Select(item => item.Refresh).Distinct().ToList();
    }

    private static string? BestRefresh(List<(string Label, string Resolution, string Refresh)> modes, string resolution, string? wanted)
    {
        var matches = modes.Where(item => item.Resolution == resolution).ToList();
        if (wanted is not null)
        {
            var hz = wanted.Replace(" Hz", "", StringComparison.Ordinal);
            var exact = matches.FirstOrDefault(item => item.Refresh.StartsWith(hz, StringComparison.Ordinal));
            if (exact.Label is not null)
                return exact.Refresh;
        }

        return matches.OrderByDescending(item => int.TryParse(item.Refresh.Replace(" Hz", "", StringComparison.Ordinal), out var number) ? number : 0)
            .FirstOrDefault()
            .Refresh;
    }

    private static string? ParseResolutionLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return null;
        var at = label.IndexOf('@');
        var text = (at > 0 ? label[..at] : label).Trim();
        return text.Length == 0 ? null : text;
    }

    private static string? ParseRefreshLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return null;
        var at = label.IndexOf('@');
        var text = (at >= 0 ? label[(at + 1)..] : label).Trim();
        if (text.Length == 0)
            return null;
        return text.EndsWith(" Hz", StringComparison.OrdinalIgnoreCase) ? text : text + " Hz";
    }

    private void RenameDevice(string instanceId)
    {
        var device = _hub.Find(instanceId);
        if (device is null)
            return;
        var box = new TextBox { Text = device.Record.Nickname, MinWidth = 260, Margin = new Thickness(16, 16, 16, 8) };
        var save = new System.Windows.Controls.Button { Content = "Save", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 0, 16, 16), IsDefault = true };
        var window = new Window
        {
            Title = "Edit name",
            Width = 340,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = ThemeBrush("Bg"),
            Foreground = ThemeBrush("Ink"),
            Content = new StackPanel { Children = { box, save } },
        };
        save.Click += (_, _) =>
        {
            _hub.SetNickname(instanceId, (box.Text ?? "").Trim());
            window.DialogResult = true;
        };
        if (window.ShowDialog() == true)
            Render();
    }

    private void UpdateLiveDevice()
    {
        if (_page != "Devices" || string.IsNullOrWhiteSpace(_selectedInstance))
            return;
        var device = _hub.Find(_selectedInstance);
        if (device is null)
            return;
        if (_cardInstance != device.Record.InstanceId)
        {
            Render();
            return;
        }
        var mic = device.Snapshot.Values.TryGetValue("micUp", out var micValue) ? micValue : "";
        var profile = _hub.ActiveProfile(device);
        if (_muteToggle is not null)
        {
            var muted = profile?.Settings.TryGetValue("muted", out var mutedElement) == true && mutedElement.ValueKind == JsonValueKind.True;
            PaintToggle(_muteToggle, "Microphone mute", muted);
        }
        var choice = SurroundChoice(profile);
        var eqPreset = profile?.Settings.TryGetValue("eqPreset", out var presetElement) == true
            ? presetElement.GetString() ?? "Flat"
            : "Flat";
        var telemetry = string.Join(",", device.Snapshot.Values
            .Where(pair => !QuietLiveKey(pair.Key))
            .OrderBy(pair => pair.Key)
            .Select(pair => pair.Key + pair.Value));
        var linked = string.Join("|", _hub.LinkedMembers(device).Select(item =>
            item.Record.InstanceId + ":" + StatLine(item) + ":" + item.Snapshot.Firmware + ":"
            + string.Join(",", item.Snapshot.Values.Where(pair => !QuietLiveKey(pair.Key)).OrderBy(pair => pair.Key).Select(pair => pair.Key + pair.Value))));
        var signature = StatLine(device) + "|" + device.Snapshot.Firmware + "|" + choice + "|" + mic + "|" + eqPreset + "|" + ModeLabel(device) + "|" + (profile?.Name ?? "") + "|" + (device.Snapshot.BatteryPercent?.ToString() ?? "") + "|" + telemetry + "|" + linked;
        if (signature == _liveSignature)
            return;
        _liveSignature = signature;
        if (device.Module.HasBattery)
        {
            if (_batteryMeter is not null)
                PaintBatteryMeter(_batteryMeter, device);
            if (_batteryButton is not null)
            {
                _batteryButton.ToolTip = BatteryTip(device);
                _batteryButton.Opacity = device.Record.ShowTrayIcon ? 1 : 0.42;
            }
        }
        if (_modeButton is not null)
            PaintModeButton(_modeButton, device);
        if (_linkIcon is not null)
        {
            _linkIcon.Text = LinkGlyph(device);
            _linkIcon.Foreground = LinkBrush(device);
            if (_linkIcon.Parent is System.Windows.Controls.Button link)
                link.ToolTip = LinkTip(device);
        }
        if (_cardTitle is not null)
            _cardTitle.Text = CardTitle(device);
        if (_factsPanel is not null)
            PaintFacts(device);
        PaintTelemetry(device);
        PaintSpecTables(device);
        if (_nowPlaying is not null)
            _nowPlaying.Text = NowPlayingText(device);
        PaintBatteryBanner();
        if (_surroundButtons is not null)
        {
            foreach (var child in _surroundButtons.Children)
            {
                if (child is System.Windows.Controls.Button button)
                    button.BorderBrush = button.Tag as string == choice ? ThemeBrush("Accent") : ThemeBrush("Line");
            }
        }

        if (_eqPresetButtons is not null)
        {
            foreach (var child in _eqPresetButtons.Children)
            {
                if (child is System.Windows.Controls.Button button)
                    button.BorderBrush = string.Equals(button.Tag as string, eqPreset, StringComparison.OrdinalIgnoreCase)
                        ? ThemeBrush("Accent")
                        : ThemeBrush("Line");
            }
        }

        if (_eqSliders is not null)
        {
            var bands = ReadBands(profile);
            for (var i = 0; i < _eqSliders.Length && i < bands.Length; i++)
            {
                if (_eqSliders[i] is { } slider)
                    slider.Value = bands[i];
            }
        }

        if (_spatialButton is not null)
        {
            var endpoint = _hub.HeadsetPlaybackId(device);
            PaintToggle(_spatialButton, "Windows spatial sound", endpoint is not null && SpatialAudioControl.IsOn(endpoint));
        }
    }

    private static bool QuietLiveKey(string key) => key is
        "phase" or "settled" or "linkFeature" or "dumpDiag" or "dumpComplete" or "spyMap" or "spyMapOk"
        or "wheelMode" or "wheelNative" or "wheelIndex" or "wheelFeature"
        or "writesAllowed" or "profileFormat" or "sectorCount" or "sectorSize" or "buttonCount";

    private FeaturePage? _factsPage;

    private UIElement DeviceFactsView(LiveDevice device, FeaturePage page)
    {
        _factsPage = page;
        _factsPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 12) };
        _liveSignature = "";
        PaintFacts(device);
        return _factsPanel;
    }

    private void PaintFacts(LiveDevice device)
    {
        if (_factsPanel is null)
            return;
        _factsPanel.Children.Clear();
        _firmwareLine = null;
        _statLine = null;
        var members = new List<LiveDevice> { device };
        members.AddRange(_hub.LinkedMembers(device));
        members.Sort((left, right) =>
        {
            var primary = right.Record.LinkPrimary.CompareTo(left.Record.LinkPrimary);
            return primary != 0 ? primary : string.Compare(BaseSelectorName(left), BaseSelectorName(right), StringComparison.OrdinalIgnoreCase);
        });
        foreach (var member in members)
            _factsPanel.Children.Add(FactCard(member, _factsPage, members.Count > 1));
    }

    private UIElement FactCard(LiveDevice device, FeaturePage? page, bool grouped)
    {
        var card = new StackPanel { Margin = new Thickness(0, 0, 0, grouped ? 16 : 0) };
        var identify = page?.Id == "details" && device.Module.IsMonitor();
        if (grouped || identify)
        {
            var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (grouped)
            {
                header.Children.Add(new TextBlock
                {
                    Text = BaseSelectorName(device),
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            if (identify)
            {
                var button = new System.Windows.Controls.Button
                {
                    Content = "Identify",
                    HorizontalAlignment = HorizontalAlignment.Right,
                    MinWidth = 88,
                };
                var target = device;
                button.Click += (_, _) => IdentifyDevice(target);
                Grid.SetColumn(button, 1);
                header.Children.Add(button);
            }

            card.Children.Add(header);
        }

        foreach (var (label, value) in FactRows(device, page))
            card.Children.Add(FactLine(label, value, device.Module.IsSystem()));
        if (grouped && page?.Id == "details")
        {
            foreach (var field in page.Fields)
            {
                var value = device.Snapshot.Values.TryGetValue(field.Key, out var text) && !string.IsNullOrWhiteSpace(text)
                    ? text
                    : "Not read yet";
                card.Children.Add(FactLine(field.Label, value, device.Module.IsSystem()));
            }
        }

        if (!grouped && !identify)
            return card;
        return new Border
        {
            Background = ThemeBrush("Panel"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 12),
            Child = card,
        };
    }

    private readonly Dictionary<string, Window> _identify = new(StringComparer.OrdinalIgnoreCase);

    private void IdentifyDevice(LiveDevice device)
    {
        var label = DeviceSlot(device);
        if (label.Length == 0)
            label = device.Module.IsMonitor() ? "Screen 1" : "Unit 1";
        var path = device.Snapshot.Values.GetValueOrDefault("monitorPath") ?? "";
        var screen = Forms.Screen.AllScreens.FirstOrDefault(item =>
            item.DeviceName.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (screen is null && int.TryParse(device.Snapshot.Values.GetValueOrDefault("screenX"), out var x))
            screen = Forms.Screen.AllScreens.FirstOrDefault(item => item.Bounds.Left == x);
        if (screen is null)
            return;

        var id = device.Record.InstanceId;
        if (_identify.TryGetValue(id, out var open))
            open.Close();

        var bounds = screen.Bounds;
        var side = Math.Clamp(Math.Min(bounds.Width, bounds.Height) / 5, 210, 480);
        const int margin = 48;
        var placeX = bounds.Right - side - margin;
        var placeY = bounds.Bottom - side - margin;
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = Brushes.Black,
            ShowInTaskbar = false,
            Topmost = true,
            ShowActivated = true,
            Width = side,
            Height = side,
            Content = new TextBlock
            {
                Text = label,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Black,
                FontSize = 48,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        window.Cursor = System.Windows.Input.Cursors.Hand;
        window.MouseLeftButtonDown += (_, _) => window.Close();
        window.KeyDown += (_, eventArgs) =>
        {
            if (eventArgs.Key == Key.Escape)
                window.Close();
        };
        DispatcherTimer? timer = null;
        window.Closed += (_, _) =>
        {
            timer?.Stop();
            _identify.Remove(id);
        };
        void Place()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;
            SetWindowPos(hwnd, new IntPtr(-1), placeX, placeY, side, side, 0x0010);
        }
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr _, int msg, IntPtr _, IntPtr lParam, ref bool _) =>
            {
                if (msg == 0x0046)
                {
                    var pos = Marshal.PtrToStructure<IdentifyPos>(lParam);
                    pos.X = placeX;
                    pos.Y = placeY;
                    pos.Width = side;
                    pos.Height = side;
                    pos.Flags &= ~0x0003u;
                    Marshal.StructureToPtr(pos, lParam, false);
                }
                return IntPtr.Zero;
            });
            Place();
        };
        window.ContentRendered += (_, _) => Place();
        _identify[id] = window;
        window.Show();
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (window.IsLoaded)
                window.Close();
        };
        timer.Start();
    }

    private const int QueueRowsShown = 10;

    private void PaintQueues()
    {
        if (QueueList is null || QueueBar is null)
            return;
        QueueList.Children.Clear();
        var shown = 0;
        foreach (var device in _hub.Devices)
        {
            if (!HubRuntime.QueuesApplies(device))
                continue;
            foreach (var item in _hub.QueueFor(device.Record.InstanceId))
            {
                if (shown >= QueueRowsShown)
                    break;
                shown++;
                QueueList.Children.Add(QueueRow(BaseSelectorName(device), item));
            }
        }

        QueueBar.Visibility = shown == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private Border QueueRow(string deviceName, QueuedApply item)
    {
        var (state, color) = item.State switch
        {
            QueuedApplyState.Running => ("Applying", Color.FromRgb(0xE0, 0xA8, 0x00)),
            QueuedApplyState.Done => ("Done", Color.FromRgb(0x2E, 0xA0, 0x43)),
            QueuedApplyState.Failed => ("Failed", Color.FromRgb(0xD0, 0x3A, 0x3A)),
            _ => ("Waiting", Color.FromRgb(0xE0, 0xA8, 0x00)),
        };
        var row = new DockPanel { LastChildFill = true };
        var status = new TextBlock { Text = state, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 0, 0, 0) };
        DockPanel.SetDock(status, Dock.Right);
        row.Children.Add(status);
        row.Children.Add(new TextBlock
        {
            Text = deviceName + "  " + item.Label,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x40, color.R, color.G, color.B)),
            BorderBrush = new SolidColorBrush(color),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 0, 3),
            ToolTip = item.Error,
            Child = row,
        };
    }

    private UIElement FactLine(string label, string value, bool rule = false, string? valueTag = null)
    {
        var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 5, 0, 5) };
        var name = new TextBlock
        {
            Text = label,
            Width = 168,
            Foreground = ThemeBrush("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(name, Dock.Left);
        var text = new TextBlock
        {
            Text = value,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = valueTag,
        };
        if (label == "Firmware")
            _firmwareLine = text;
        if (label is "Battery" or "Connection")
            _statLine = text;
        row.Children.Add(name);
        row.Children.Add(text);
        return rule ? RowRule(row) : row;
    }

    // One physical pixel under a PC-module row. A 1 DIP border draws two or three pixels on this display.
    private UIElement RowRule(UIElement child)
    {
        var scale = 1d;
        if (PresentationSource.FromVisual(this) is { } source)
            scale = source.CompositionTarget.TransformToDevice.M22;
        if (scale < 1)
            scale = 1;
        var stack = new DockPanel { LastChildFill = true };
        var line = new System.Windows.Shapes.Rectangle
        {
            Height = 1d / scale,
            Fill = Brushes.Black,
            SnapsToDevicePixels = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        DockPanel.SetDock(line, Dock.Bottom);
        stack.Children.Add(line);
        stack.Children.Add(child);
        return stack;
    }

    private void PaintTelemetry(LiveDevice device)
    {
        if (Page.Content is not DependencyObject root)
            return;
        foreach (var line in FindTelemetryLines(root))
        {
            if (line.Tag is not string tag)
                continue;
            var valueOnly = tag.StartsWith("telemetry-value:", StringComparison.Ordinal);
            if (!valueOnly && !tag.StartsWith("telemetry:", StringComparison.Ordinal))
                continue;
            var key = tag[(valueOnly ? "telemetry-value:" : "telemetry:").Length..];
            var value = device.Snapshot.Values.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text)
                ? text
                : "Not read yet";
            line.Text = valueOnly ? value : line.Text.Split("  ")[0] + "  " + value;
        }
    }

    private UIElement SpecGroupView(LiveDevice device, string key)
    {
        var panel = new StackPanel { Tag = "spec-group:" + key, Margin = new Thickness(0, 0, 0, 8) };
        FillSpecGroups(panel, ReadInventoryGroup(device, key));
        return panel;
    }

    private UIElement SmartTableView(LiveDevice device)
    {
        var panel = new StackPanel { Tag = "smart-table", Margin = new Thickness(0, 0, 0, 8) };
        FillSmartTable(panel, ReadInventoryDisks(device));
        return panel;
    }

    private void PaintSpecTables(LiveDevice device)
    {
        if (Page.Content is not DependencyObject root)
            return;
        foreach (var panel in FindTaggedPanels(root, "spec-group:"))
        {
            var key = ((string)panel.Tag!)["spec-group:".Length..];
            FillSpecGroups(panel, ReadInventoryGroup(device, key));
        }

        foreach (var panel in FindTaggedPanels(root, "smart-table"))
            FillSmartTable(panel, ReadInventoryDisks(device));
    }

    private static IEnumerable<StackPanel> FindTaggedPanels(DependencyObject root, string prefix)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is StackPanel panel && panel.Tag is string tag && tag.StartsWith(prefix, StringComparison.Ordinal))
                yield return panel;
            foreach (var nested in FindTaggedPanels(child, prefix))
                yield return nested;
        }
    }

    private void FillSpecGroups(StackPanel panel, IReadOnlyList<(string Title, IReadOnlyList<(string Label, string Value)> Rows)> groups)
    {
        panel.Children.Clear();
        if (groups.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = Elevation.IsAdmin ? "Reading the hardware details." : "Hardware details need administrator rights: " + Elevation.Missing,
                Foreground = ThemeBrush("Muted"),
            });
            return;
        }

        foreach (var group in groups)
            panel.Children.Add(SpecCard(group.Title, group.Rows));
    }

    private void FillSmartTable(StackPanel panel, IReadOnlyList<(string Title, string Summary, IReadOnlyList<(string Title, IReadOnlyList<SmartStatRow> Rows)> Groups)> disks)
    {
        panel.Children.Clear();
        if (disks.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No disk S.M.A.R.T. data has been published yet.",
                Foreground = ThemeBrush("Muted"),
            });
            return;
        }

        foreach (var disk in disks)
        {
            var card = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            card.Children.Add(new TextBlock { Text = disk.Title, FontSize = 16, FontWeight = FontWeights.SemiBold });
            if (!string.IsNullOrWhiteSpace(disk.Summary))
                card.Children.Add(new TextBlock { Text = disk.Summary, Foreground = ThemeBrush("Muted"), Margin = new Thickness(0, 2, 0, 8) });
            foreach (var group in disk.Groups)
            {
                if (group.Title.Contains("S.M.A.R.T", StringComparison.OrdinalIgnoreCase) || group.Rows.Any(row => row.HasCompare))
                    card.Children.Add(SmartStatCard(group.Title, group.Rows));
                else
                    card.Children.Add(SpecCard(group.Title, group.Rows.Select(row => (row.Label, row.Value)).ToList()));
            }
            panel.Children.Add(card);
        }
    }

    private UIElement SmartStatCard(string title, IReadOnlyList<SmartStatRow> rows)
    {
        var body = new StackPanel();
        if (!string.IsNullOrWhiteSpace(title))
            body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 12, 12, 6) });
        body.Children.Add(SmartStatHeader());
        for (var i = 0; i < rows.Count; i++)
            body.Children.Add(SmartStatLine(rows[i], i));
        return new Border
        {
            Background = ThemeBrush("Panel"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 0, 10),
            Child = body,
        };
    }

    private UIElement SmartStatHeader()
    {
        var header = SmartStatGrid();
        header.Background = ThemeBrush("Input");
        header.Children.Add(SmartStatCell("Attribute", 0, muted: true, weight: FontWeights.SemiBold));
        header.Children.Add(SmartStatCell("Value", 1, muted: true, weight: FontWeights.SemiBold, right: true));
        header.Children.Add(SmartStatCell("Min", 2, muted: true, weight: FontWeights.SemiBold, right: true));
        header.Children.Add(SmartStatCell("Max", 3, muted: true, weight: FontWeights.SemiBold, right: true));
        header.Children.Add(SmartStatCell("Critical", 4, muted: true, weight: FontWeights.SemiBold, right: true));
        return header;
    }

    private UIElement SmartStatLine(SmartStatRow row, int index)
    {
        var line = SmartStatGrid();
        line.Background = row.Flag switch
        {
            "crit" => ThemeBrush("Danger"),
            "warn" => ThemeBrush("Warn"),
            _ => index % 2 == 1 ? ThemeBrush("Stripe") : Brushes.Transparent,
        };
        var alert = row.Flag is "crit" or "warn";
        line.Children.Add(SmartStatCell(row.Label, 0, muted: !alert, weight: alert ? FontWeights.SemiBold : FontWeights.Normal));
        line.Children.Add(SmartStatCell(row.Value, 1, muted: false, weight: alert ? FontWeights.SemiBold : FontWeights.Normal, right: true));
        line.Children.Add(SmartStatCell(row.Min, 2, muted: true, right: true));
        line.Children.Add(SmartStatCell(row.Max, 3, muted: true, right: true));
        line.Children.Add(SmartStatCell(row.Limit, 4, muted: !alert, weight: alert ? FontWeights.SemiBold : FontWeights.Normal, right: true));
        return RowRule(line);
    }

    private static Grid SmartStatGrid()
    {
        var grid = new Grid { Margin = new Thickness(0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.4, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        return grid;
    }

    private TextBlock SmartStatCell(string text, int column, bool muted = false, FontWeight? weight = null, bool right = false)
    {
        var cell = new TextBlock
        {
            Text = text,
            Margin = new Thickness(12, 5, 12, 5),
            FontWeight = weight ?? FontWeights.Normal,
            Foreground = muted ? ThemeBrush("Muted") : ThemeBrush("Ink"),
            TextAlignment = right ? TextAlignment.Right : TextAlignment.Left,
            HorizontalAlignment = right ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(cell, column);
        return cell;
    }

    private UIElement SpecCard(string title, IReadOnlyList<(string Label, string Value)> rows)
    {
        var body = new StackPanel { Margin = new Thickness(12) };
        if (!string.IsNullOrWhiteSpace(title))
            body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var row in rows)
        {
            var line = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
            line.Children.Add(new TextBlock
            {
                Text = row.Value,
                HorizontalAlignment = HorizontalAlignment.Right,
                TextAlignment = TextAlignment.Right,
                Margin = new Thickness(16, 0, 0, 0),
            });
            DockPanel.SetDock(line.Children[0], Dock.Right);
            line.Children.Add(new TextBlock { Text = row.Label, Foreground = ThemeBrush("Muted"), TextWrapping = TextWrapping.Wrap });
            body.Children.Add(RowRule(line));
        }

        return new Border
        {
            Background = ThemeBrush("Panel"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 0, 10),
            Child = body,
        };
    }

    private static IReadOnlyList<(string Title, IReadOnlyList<(string Label, string Value)> Rows)> ReadInventoryGroup(LiveDevice device, string key)
    {
        if (!TryInventory(device, out var root) || !root.TryGetProperty(key, out var section))
            return [];
        return ReadGroups(section);
    }

    private static IReadOnlyList<(string Title, string Summary, IReadOnlyList<(string Title, IReadOnlyList<SmartStatRow> Rows)> Groups)> ReadInventoryDisks(LiveDevice device)
    {
        if (!TryInventory(device, out var root) || !root.TryGetProperty("disks", out var disks) || disks.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<(string, string, IReadOnlyList<(string, IReadOnlyList<SmartStatRow>)>)>();
        foreach (var disk in disks.EnumerateArray())
        {
            list.Add((
                ReadJsonString(disk, "name", "Disk"),
                ReadJsonString(disk, "summary", ""),
                ReadSmartGroups(disk)));
        }

        return list;
    }

    private static IReadOnlyList<(string Title, IReadOnlyList<(string Label, string Value)> Rows)> ReadGroups(JsonElement section)
    {
        if (!section.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<(string, IReadOnlyList<(string, string)>)>();
        foreach (var group in groups.EnumerateArray())
        {
            var rows = new List<(string, string)>();
            if (group.TryGetProperty("rows", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 2)
                        rows.Add((item[0].GetString() ?? "", item[1].GetString() ?? item[1].ToString()));
                }
            }

            list.Add((ReadJsonString(group, "title", ""), rows));
        }

        return list;
    }

    private static IReadOnlyList<(string Title, IReadOnlyList<SmartStatRow> Rows)> ReadSmartGroups(JsonElement section)
    {
        if (!section.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<(string, IReadOnlyList<SmartStatRow>)>();
        foreach (var group in groups.EnumerateArray())
        {
            var rows = new List<SmartStatRow>();
            if (group.TryGetProperty("rows", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 2)
                        continue;
                    rows.Add(new SmartStatRow(
                        item[0].GetString() ?? "",
                        item[1].GetString() ?? item[1].ToString(),
                        Cell(item, 2),
                        Cell(item, 3),
                        Cell(item, 4),
                        Cell(item, 5)));
                }
            }

            list.Add((ReadJsonString(group, "title", ""), rows));
        }

        return list;
    }

    private static string Cell(JsonElement array, int index) =>
        array.GetArrayLength() > index
            ? array[index].ValueKind == JsonValueKind.String ? array[index].GetString() ?? "" : array[index].ToString()
            : "";

    private readonly record struct SmartStatRow(string Label, string Value, string Min, string Max, string Limit, string Flag)
    {
        public bool HasCompare => !string.IsNullOrWhiteSpace(Min) || !string.IsNullOrWhiteSpace(Max) || !string.IsNullOrWhiteSpace(Limit) || !string.IsNullOrWhiteSpace(Flag);
    }

    private static bool TryInventory(LiveDevice device, out JsonElement root)
    {
        root = default;
        if (!device.Snapshot.Values.TryGetValue("inventory", out var json) || string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ReadJsonString(JsonElement element, string name, string fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    private static IEnumerable<TextBlock> FindTelemetryLines(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock line && line.Tag is string tag
                && (tag.StartsWith("telemetry:", StringComparison.Ordinal) || tag.StartsWith("telemetry-value:", StringComparison.Ordinal)))
                yield return line;
            foreach (var nested in FindTelemetryLines(child))
                yield return nested;
        }
    }

    private IReadOnlyList<(string Label, string Value)> FactRows(LiveDevice device, FeaturePage? page = null)
    {
        var skip = new HashSet<string>(
            (page?.Fields ?? []).Where(field => field.Kind == "telemetry").Select(field => field.Key),
            StringComparer.OrdinalIgnoreCase);
        var rows = new List<(string, string)>();
        if (device.Module.HasBattery && !device.Module.IsSystem())
        {
            if (device.Snapshot.BatteryPercent is int battery)
            {
                var status = string.IsNullOrWhiteSpace(device.Snapshot.BatteryStatus) ? "" : " · " + device.Snapshot.BatteryStatus;
                rows.Add(("Battery", battery + "%" + status));
            }
            else if (device.Module.IsMouse())
                rows.Add(("Battery", "Not read"));
            else if (device.Module.IsHeadset())
                rows.Add(("Battery", "Waiting for headset status"));
        }

        if (!device.Module.IsSystem())
        {
            if (!device.Module.IsMouse())
                rows.Add(("Connection", string.IsNullOrWhiteSpace(device.Snapshot.Link) ? "Waiting for status" : TitleCase(device.Snapshot.Link)));
            rows.Add(("Firmware", string.IsNullOrWhiteSpace(device.Snapshot.Firmware) ? "Not read yet" : device.Snapshot.Firmware));
        }
        if (device.Module.IsMouse())
        {
            var interval = MouseReportRateMs(device);
            rows.Add(("Report rate", interval > 0 ? (1000 / interval) + " Hz" : "Not read"));
        }
        if (!device.Module.IsSystem() && !device.Module.UsesHid() && !string.IsNullOrWhiteSpace(device.LastError) && string.IsNullOrWhiteSpace(device.Snapshot.Firmware))
            rows.Add(("Read", device.LastError));

        if (device.Snapshot.Values.TryGetValue("micUp", out var mic) && !string.IsNullOrWhiteSpace(mic))
            rows.Add(("Microphone", string.Equals(mic, "True", StringComparison.OrdinalIgnoreCase) ? "Raised — muted" : "Lowered — live"));
        if (device.Snapshot.Values.TryGetValue("dpi", out var dpi) && !string.IsNullOrWhiteSpace(dpi))
            rows.Add(("DPI", dpi));
        if (device.Snapshot.Values.TryGetValue("onboardMode", out var mode) && !string.IsNullOrWhiteSpace(mode))
            rows.Add(("Profile", mode.Equals("onboard", StringComparison.OrdinalIgnoreCase) ? "Onboard" : "Software"));
        if (device.Snapshot.Values.TryGetValue("surround", out var surround) && !string.IsNullOrWhiteSpace(surround))
            rows.Add(("Surround", surround));
        if (device.Snapshot.Values.TryGetValue("playbackVolume", out var volume) && !string.IsNullOrWhiteSpace(volume))
            rows.Add(("Volume", volume + "%"));
        foreach (var pair in new (string Key, string Label)[]
        {
            ("liquidTemp", "Liquid"),
            ("cpuTemp", "Direct CPU"),
            ("pumpRpm", "Pump"),
            ("fanRpm", "Fan"),
            ("gpuTemp", "GPU temp"),
            ("gpuClock", "GPU clock"),
            ("memClock", "Memory clock"),
            ("power", "Load"),
        })
        {
            if (skip.Contains(pair.Key) || (device.Module.IsSystem() && pair.Key == "cpuTemp"))
                continue;
            if (device.Snapshot.Values.TryGetValue(pair.Key, out var fact) && !string.IsNullOrWhiteSpace(fact))
                rows.Add((pair.Label, fact));
        }

        return device.Module.IsSystem()
            ? rows
            : rows.Count == 0
                ? [("Status", "Waiting for device status")]
                : rows;
    }

    private static int MouseReportRateMs(LiveDevice device) =>
        device.Snapshot.Values.TryGetValue("reportRateMs", out var rate)
        && int.TryParse(rate, out var interval)
        && interval is 1 or 2 or 4 or 8
            ? interval
            : 0;

    private static string TitleCase(string value) =>
        string.IsNullOrWhiteSpace(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];

    private static string StatLine(LiveDevice device)
    {
        var parts = new List<string>();
        if (device.Snapshot.BatteryPercent is int battery)
            parts.Add(battery + "%" + (string.IsNullOrWhiteSpace(device.Snapshot.BatteryStatus) ? "" : " " + device.Snapshot.BatteryStatus));
        if (!string.IsNullOrWhiteSpace(device.Snapshot.Link))
            parts.Add(device.Snapshot.Link);
        if (device.Snapshot.Values.TryGetValue("dpi", out var dpi) && !string.IsNullOrWhiteSpace(dpi))
            parts.Add(dpi + " DPI");
        if (MouseReportRateMs(device) is > 0 and var interval)
            parts.Add((1000 / interval) + " Hz on mouse");
        if (device.Snapshot.Values.TryGetValue("micUp", out var mic))
            parts.Add(string.Equals(mic, "True", StringComparison.OrdinalIgnoreCase) ? "Microphone up" : "Microphone down");
        if (device.Snapshot.Values.TryGetValue("playbackVolume", out var volume) && !string.IsNullOrWhiteSpace(volume))
            parts.Add("Volume " + volume + "%");
        return parts.Count == 0 ? "Waiting for device status" : string.Join(" · ", parts);
    }

    private static Brush ThemeBrush(string key) => (Brush)System.Windows.Application.Current.FindResource(key);

    private Color GlowFor(string instanceId)
    {
        var device = _hub.Devices.FirstOrDefault(item => item.Record.InstanceId == instanceId);
        var profile = device is null ? null : _hub.ActiveProfile(device);
        var preset = profile?.Settings.TryGetValue("lightPreset", out var element) == true ? element.GetString() : "static";
        if (string.Equals(preset, "off", StringComparison.OrdinalIgnoreCase))
            return Color.FromRgb(40, 42, 46);
        var red = ReadChannel(profile, "lightR", 80);
        var green = ReadChannel(profile, "lightG", 160);
        var blue = ReadChannel(profile, "lightB", 255);
        return Color.FromRgb((byte)red, (byte)green, (byte)blue);
    }

    private static int ReadChannel(ProfileDocument? profile, string key, int fallback)
    {
        if (profile?.Settings.TryGetValue(key, out var element) == true && HubJson.TryInt32(element, out var number))
            return Math.Clamp(number, 0, 255);
        return fallback;
    }

    // Profiles from before a setting existed do not have it. The module then uses its default.
    private static string? DefaultText(LiveDevice device, SettingField field) =>
        !field.WaitForRead && device.Module.Caps().DefaultSettings.TryGetValue(field.Key, out var usual) ? usual : null;

    private static bool PageIsReady(LiveDevice device, FeaturePage page) =>
        page.NeedsValue.Length == 0 || (device.Snapshot.Values.TryGetValue(page.NeedsValue, out var ready) && ready == "true");

    private static IEnumerable<FeaturePage> OrderedPages(IReadOnlyList<FeaturePage> pages)
    {
        string[] leading = ["macros", "onboard"];
        foreach (var id in leading)
        {
            if (pages.FirstOrDefault(page => page.Id == id) is { } first)
                yield return first;
        }

        foreach (var page in pages)
        {
            if (!leading.Contains(page.Id))
                yield return page;
        }
    }

    private UIElement RatePicker(LiveDevice device)
    {
        int[] listed = [1, 2, 4, 8];
        if (device.Snapshot.Values.TryGetValue("rateList", out var text))
        {
            var reported = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(item => int.TryParse(item, out var ms) ? ms : 0)
                .Where(ms => ms is 1 or 2 or 4 or 8)
                .Distinct()
                .OrderBy(ms => ms)
                .ToArray();
            if (reported.Length > 0)
                listed = reported;
        }

        var profile = _hub.ActiveProfile(device);
        var current = profile?.Settings.TryGetValue("reportRateMs", out var stored) == true && HubJson.TryInt32(stored, out var number)
            ? ReportRate.NormalizeMs(number)
            : listed[0];
        if (!listed.Contains(current))
            current = listed[0];
        var panel = new StackPanel();
        var combo = new ComboBox { Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var ms in listed)
            combo.Items.Add(new ComboBoxItem { Content = (1000 / ms) + " Hz", Tag = ms });
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag is int tag && tag == current)
            ?? combo.Items.OfType<ComboBoxItem>().FirstOrDefault();
        var ready = false;
        combo.SelectionChanged += async (_, _) =>
        {
            if (!ready || combo.SelectedItem is not ComboBoxItem choice || choice.Tag is not int rate)
                return;
            _hub.UpdateSetting(device.Record.InstanceId, "reportRateMs", JsonSerializer.SerializeToElement(rate));
            ShowApply(await _hub.ApplyActiveAsync(device));
        };
        ready = true;
        panel.Children.Add(combo);
        var energy = profile?.Settings.TryGetValue("energyRate", out var energyFlag) == true
            && energyFlag.ValueKind is JsonValueKind.True;
        var energyBox = new CheckBox
        {
            IsChecked = energy,
            Content = "Energy saving",
            Margin = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        energyBox.Checked += (_, _) => SetEnergy(device, true);
        energyBox.Unchecked += (_, _) => SetEnergy(device, false);
        panel.Children.Add(energyBox);
        var description = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(22, 2, 0, 0),
        };
        description.Children.Add(new TextBlock
        {
            Text = "On the desktop, drop to",
            Foreground = (Brush)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var fallbackHz = profile?.Settings.TryGetValue(MouseEnergy.DesktopHzKey, out var hzElement) == true && hzElement.TryGetInt32(out var hz)
            ? hz
            : 250;
        if (fallbackHz is not (125 or 250 or 500))
            fallbackHz = 250;
        var fallback = new ComboBox { Width = 88, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
        foreach (var choice in new[] { 125, 250, 500 })
            fallback.Items.Add(new ComboBoxItem { Content = choice + " Hz", Tag = choice });
        fallback.SelectedItem = fallback.Items.OfType<ComboBoxItem>().First(item => item.Tag is int tag && tag == fallbackHz);
        var fallbackReady = false;
        fallback.SelectionChanged += async (_, _) =>
        {
            if (!fallbackReady || fallback.SelectedItem is not ComboBoxItem choice || choice.Tag is not int selectedHz)
                return;
            _hub.UpdateSetting(device.Record.InstanceId, MouseEnergy.DesktopHzKey, JsonSerializer.SerializeToElement(selectedHz));
            if (energyBox.IsChecked == true)
                ShowApply(await _hub.ApplyActiveAsync(device));
        };
        fallbackReady = true;
        description.Children.Add(fallback);
        description.Children.Add(new TextBlock
        {
            Text = ". Use the report rate above in a game or graphic/media editor. After 1 minute idle, drop to this rate until you move or click.",
            Foreground = (Brush)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(description);
        return panel;
    }

    private void SetEnergy(LiveDevice device, bool enabled)
    {
        _hub.UpdateSetting(device.Record.InstanceId, "energyRate", JsonSerializer.SerializeToElement(enabled));
        Observe(ApplyEnergy(device), "energy apply");
    }

    private async Task ApplyEnergy(LiveDevice device) =>
        ShowApply(await _hub.ApplyActiveAsync(device));

    private static string ModuleLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        var root = AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            return path[root.Length..].TrimStart('\\', '/');
        var marker = System.IO.Path.DirectorySeparatorChar + "modules" + System.IO.Path.DirectorySeparatorChar;
        var at = path.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return at >= 0 ? path[(at + 1)..] : System.IO.Path.GetFileName(path);
    }

    private void ToggleDeviceLink(LiveDevice device)
    {
        if (_hub.LinkedMembers(device).Count > 0)
        {
            _hub.UnlinkGroup(device.Record.InstanceId);
            return;
        }

        var others = _hub.LinkCandidates(device).ToList();
        if (others.Count == 0)
            return;
        if (others.Count == 1)
        {
            _hub.LinkDevices([device.Record.InstanceId, others[0].Record.InstanceId]);
            return;
        }

        var picks = new List<string> { device.Record.InstanceId };
        picks.AddRange(others.Select(item => item.Record.InstanceId));
        var window = new Window
        {
            Title = "Link devices",
            Width = 420,
            Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = ThemeBrush("Panel"),
        };
        var stack = new StackPanel { Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock
        {
            Text = "Choose other " + device.Module.DisplayName + " devices to share this card and its settings.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });
        foreach (var other in others)
        {
            var box = new CheckBox
            {
                Content = string.IsNullOrWhiteSpace(other.Record.Nickname) ? other.Hardware.Product : other.Record.Nickname,
                Tag = other.Record.InstanceId,
                Margin = new Thickness(0, 4, 0, 4),
                IsChecked = true,
            };
            box.Checked += (_, _) =>
            {
                if (!picks.Contains(other.Record.InstanceId))
                    picks.Add(other.Record.InstanceId);
            };
            box.Unchecked += (_, _) => picks.Remove(other.Record.InstanceId);
            stack.Children.Add(box);
        }

        var confirm = new System.Windows.Controls.Button
        {
            Content = "Link",
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
            Padding = new Thickness(16, 6, 16, 6),
        };
        confirm.Click += (_, _) =>
        {
            if (picks.Count >= 2)
                _hub.LinkDevices(picks);
            window.Close();
        };
        stack.Children.Add(confirm);
        window.Content = stack;
        window.ShowDialog();
    }

    private void ShowDeviceLog(LiveDevice device)
    {
        var dialog = OverlayWindow(OfficialName(device) + " log", 780, 560);
        var filter = new TextBox { Margin = new Thickness(0, 0, 0, 8) };
        var text = LogBox();
        text.Background = ThemeBrush("Input");
        void Fill() => text.Text = FilteredLog(_hub.DeviceLog(device.Record.InstanceId), filter.Text);
        filter.TextChanged += (_, _) => Fill();
        var body = new DockPanel { LastChildFill = true, Margin = new Thickness(20, 8, 20, 16) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        actions.Children.Add(Button("Clear", () =>
        {
            _hub.ClearLog(device.Record.InstanceId);
            Fill();
            return Task.CompletedTask;
        }));
        body.Children.Add(actions);
        var column = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(filter, Dock.Top);
        column.Children.Add(filter);
        column.Children.Add(text);
        body.Children.Add(column);
        dialog.Content = OverlayShell(OfficialName(device) + " log", body, dialog);
        Fill();
        dialog.ShowDialog();
    }

    private sealed record LogDeviceOption(string? InstanceId, string Label)
    {
        public override string ToString() => Label;
    }

    private static TextBox LogBox() => new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        FontFamily = new FontFamily("Consolas"),
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        BorderThickness = new Thickness(0),
    };

    private static string FilteredLog(IReadOnlyList<string> lines, string? filter)
    {
        var shown = string.IsNullOrWhiteSpace(filter)
            ? lines
            : lines.Where(line => line.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return shown.Count == 0 ? "No matching log lines." : string.Join(Environment.NewLine, shown);
    }

    private bool ViewControlLit(LiveDevice device, string controlId) =>
        device.Snapshot.HighlightControlId == controlId
        || (_viewGlow.TryGetValue(device.Record.InstanceId, out var glow)
            && glow.Until > DateTimeOffset.UtcNow
            && glow.ControlId == controlId);

    private void NoteViewPress(LiveDevice device, string controlId)
    {
        if (string.IsNullOrWhiteSpace(controlId))
            return;
        if (!_deviceTab.TryGetValue(device.Record.InstanceId, out var tab) || tab != "Device")
            return;
        _viewGlow[device.Record.InstanceId] = (controlId, DateTimeOffset.UtcNow.AddSeconds(2.5));
        PaintViewGlow(device);
        _viewGlowTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _viewGlowTimer.Tick -= OnViewGlowTick;
        _viewGlowTimer.Tick += OnViewGlowTick;
        _viewGlowTimer.Start();
    }

    private void OnViewGlowTick(object? sender, EventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        var expired = _viewGlow.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToList();
        foreach (var instanceId in expired)
        {
            _viewGlow.Remove(instanceId);
            if (_hub.Find(instanceId) is { } device)
                PaintViewGlow(device);
        }

        if (_viewGlow.Count == 0)
            _viewGlowTimer?.Stop();
    }

    private void PaintViewGlow(LiveDevice device)
    {
        if (!_viewShapes.TryGetValue(device.Record.InstanceId, out var shapes))
            return;
        foreach (var (controlId, shape) in shapes)
            PaintHotspot(shape, shape.IsMouseOver, ViewControlLit(device, controlId));
    }

    private UIElement HostPicker(LiveDevice device)
    {
        var panel = new StackPanel();
        var count = device.Snapshot.Values.TryGetValue("hostCount", out var countText) && int.TryParse(countText, out var parsed) ? parsed : 0;
        var current = device.Snapshot.Values.TryGetValue("currentHost", out var currentText) ? currentText : "";
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = count == 0
                ? "The mouse has not reported its host list yet."
                : "Current host index " + current + ". " + count + " hosts reported.",
        });
        return panel;
    }

    private void RunHostActions()
    {
        foreach (var device in _hub.Devices)
        {
            while (device.PendingInputs.TryDequeue(out var input))
            {
                if (input.Pressed)
                    RunControl(device, input.Control);
                else
                    ReleaseControl(device, input.Control);
            }

            var snapshotPress = device.Snapshot.HighlightControlId ?? "";
            if (!string.IsNullOrEmpty(snapshotPress))
                NoteViewPress(device, snapshotPress);
            if (_lastHighlight.TryGetValue(device.Record.InstanceId, out var previous) && previous == snapshotPress)
                continue;
            _lastHighlight[device.Record.InstanceId] = snapshotPress;
            if (string.IsNullOrEmpty(snapshotPress) || device.Module.IsMouse())
                continue;
            RunControl(device, snapshotPress);
        }
    }

    private void RunControl(LiveDevice device, string highlight)
    {
        if (string.IsNullOrEmpty(highlight))
            return;
        NoteViewPress(device, highlight);
        if (ButtonDisabled(device, highlight))
        {
            NoteMacro(device, highlight, "disabled");
            return;
        }
        var profile = _hub.ActiveProfile(device);
        JsonElement binding = default;
        var hasBinding = profile is not null && profile.Settings.TryGetValue("binding." + highlight, out binding);
        var action = hasBinding && binding.TryGetProperty("action", out var actionElement) ? actionElement.GetString() : null;
        if (!hasBinding)
            // Every control runs through the listener in software mode, so an unbound
            // control replays its natural action (back/forward/dpi/middle/scroll).
            // Controls with no natural action (g4-g9) return null and stay inert.
            action = device.Module.HostAction(highlight);
        if (action is null or "" or "dpi-cycle")
        {
            if (action is null or "")
            {
                NoteMacro(device, highlight, "no binding");
                return;
            }
        }
        if (action == "launch" && binding.TryGetProperty("launch", out var path) && path.GetString() is { Length: > 0 } file)
        {
            try
            {
                Launch.Open(file);
                ShowApply(ApplyResult.Applied(device.Record.Nickname, ["opened " + file]));
            }
            catch (Exception ex)
            {
                ShowApply(ApplyResult.NotApplied(device.Record.Nickname, ex.Message));
            }
        }
        else if (action == "dpi-shift")
        {
            Observe(ShiftDpi(device), "dpi shift");
        }
        else if (action is "dpi-cycle" or "dpi-up" or "dpi-down")
        {
            Observe(CycleDpi(device, action == "dpi-down" || highlight == "dpi-down" ? -1 : 1), "dpi cycle");
        }
        else if (action is "scroll-up" or "scroll-down" or "scroll-left" or "scroll-right")
        {
            NoteMacro(device, highlight, action);
            RunScroll(action);
        }
        else if (action == "headset")
        {
            var function = binding.TryGetProperty("headset", out var headset) ? headset.GetString() : null;
            Observe(_hub.RunHeadsetActionAsync(device, function), "headset action");
        }
        else if (action is "mouse-back" or "mouse-forward" or "middle-click" or "left-click" or "right-click")
        {
            var button = action switch
            {
                "mouse-back" => "back",
                "mouse-forward" => "forward",
                "left-click" => "left",
                "right-click" => "right",
                _ => "middle",
            };
            // Mice report the release, so the button stays down while it is held.
            if (device.Module.IsMouse())
                HeldInputs.PressMouse(MacroRunKey(device, highlight), button);
            else
                MacroEngine.ClickMouse(button);
        }
        else if (action == "key" && device.Module.IsMouse() && HostMacros.AssignedKey(profile, highlight) is int heldVk)
        {
            if (_hub.Settings.General.Paused)
            {
                NoteMacro(device, highlight, "paused");
                return;
            }
            NoteMacro(device, highlight, "holding key");
            device.LastMacroUtc = DateTime.UtcNow;
            HeldInputs.PressKey(MacroRunKey(device, highlight), heldVk, HostMacros.AssignedMods(profile, highlight), HostMacros.AssignedExt(profile, highlight));
        }
        else if (action is "macro" or "key" || binding.TryGetProperty("steps", out _))
        {
            if (_hub.Settings.General.Paused)
            {
                NoteMacro(device, highlight, "paused");
                return;
            }
            if (action == "macro")
            {
                var ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
                var alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
                var shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
                if (!HostMacros.ModsMatch(HostMacros.AssignedMods(profile, highlight), ctrl, alt, shift))
                {
                    NoteMacro(device, highlight, "modifier mismatch");
                    return;
                }
            }

            var parsed = HostMacros.StepsForControl(profile, highlight);
            if (parsed.Count > 0)
            {
                NoteMacro(device, highlight, "playing " + parsed.Count + " steps");
                device.LastMacroUtc = DateTime.UtcNow;
                PlayAssigned(device, highlight, parsed);
            }
            else
                NoteMacro(device, highlight, "binding has no steps");
        }
        else
            NoteMacro(device, highlight, "action " + (action ?? "none"));
    }

    private static void NoteMacro(LiveDevice device, string control, string note)
    {
        device.LastMacroNote = note;
        Serilog.Log.Information(
            "Macro {Name} {Control}: {Note}. Foreground {Foreground}.",
            device.Record.Nickname,
            control,
            note,
            ForegroundProcess.Name());
    }

    private void PlayAssigned(LiveDevice device, string controlId, IReadOnlyList<MacroStep> steps)
    {
        var key = MacroRunKey(device, controlId);
        var repeat = HostMacros.RepeatForControl(_hub.ActiveProfile(device), controlId);
        var now = Environment.TickCount64;
        if (repeat == HostMacros.RepeatToggle && _macroRepeat.ContainsKey(key))
        {
            // A second edge in the same press (or the same scroll flick) must not
            // cancel the repeat that the first edge just started.
            if (_repeatEdge.TryGetValue(key, out var started) && now - started < 80)
                return;
            StopMacroRepeat(key);
            _repeatEdge.Remove(key);
            return;
        }

        if (repeat == HostMacros.RepeatOnce)
        {
            if (_macroPlaying)
                return;
            Observe(PlayGuardedAsync(steps, CancellationToken.None), "macro play");
            return;
        }

        if (_macroRepeat.ContainsKey(key))
            return;
        _repeatEdge[key] = now;
        var cancel = new CancellationTokenSource();
        _macroRepeat[key] = cancel;
        Observe(RepeatMacroAsync(key, steps, cancel), "macro repeat");
    }

    private static string MacroRunKey(LiveDevice device, string controlId) =>
        device.Record.InstanceId + "\n" + controlId;

    private void StopMacroRepeat(string key)
    {
        if (!_macroRepeat.Remove(key, out var cancel))
            return;
        try { cancel.Cancel(); }
        catch { /* already closed */ }
        cancel.Dispose();
    }

    private void StopControlRepeat(LiveDevice device, string controlId) =>
        StopMacroRepeat(MacroRunKey(device, controlId));

    private void StopAllRepeats()
    {
        HeldInputs.ReleaseAll();
        foreach (var key in _macroRepeat.Keys.ToList())
            StopMacroRepeat(key);
    }

    private async Task RepeatMacroAsync(string key, IReadOnlyList<MacroStep> steps, CancellationTokenSource cancel)
    {
        _macroPlaying = true;
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                await MacroEngine.PlayAsync(steps, cancel.Token);
                if (cancel.IsCancellationRequested)
                    break;
                var gap = steps.Count > 0 && steps[^1].Op == "delay" ? 0 : 20;
                if (gap > 0)
                    await Task.Delay(gap, cancel.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _macroPlaying = false;
            if (_macroRepeat.TryGetValue(key, out var held) && ReferenceEquals(held, cancel))
                _macroRepeat.Remove(key);
            cancel.Dispose();
        }
    }

    private async Task PlayGuardedAsync(IReadOnlyList<MacroStep> steps, CancellationToken cancellationToken)
    {
        _macroPlaying = true;
        try
        {
            await MacroEngine.PlayAsync(steps, cancellationToken);
        }
        finally
        {
            _macroPlaying = false;
        }
    }

    private void ReleaseControl(LiveDevice device, string controlId)
    {
        if (HeldInputs.Release(MacroRunKey(device, controlId)))
            return;
        if (HostMacros.RepeatForControl(_hub.ActiveProfile(device), controlId) == HostMacros.RepeatHold)
            StopControlRepeat(device, controlId);
    }

    private static void RunScroll(string action)
    {
        var left = action == "scroll-left";
        var right = action == "scroll-right";
        var down = action == "scroll-down";
        Serilog.Log.Debug("Host scroll {Action}", action);
        MacroEngine.SendWheel(down || left ? -1 : 1, left || right);
    }

    private async Task ShiftDpi(LiveDevice device)
    {
        ShowApply(await _hub.ApplyActiveAsync(device, "dpi-shift"));
        await Task.Delay(2000);
        ShowApply(await _hub.ApplyActiveAsync(device, "dpi-restore"));
    }

    private async Task CycleDpi(LiveDevice device, int delta)
    {
        var profile = _hub.ActiveProfile(device);
        if (profile is null)
            return;
        var stages = ReadDpiStages(profile);
        if (stages.Length == 0)
            return;
        var index = (ReadDpiIndex(profile, stages.Length) + delta) % stages.Length;
        if (index < 0)
            index += stages.Length;
        _hub.UpdateSetting(device.Record.InstanceId, "dpiIndex", JsonSerializer.SerializeToElement(index));
        _hub.UpdateSetting(device.Record.InstanceId, "dpi", JsonSerializer.SerializeToElement(stages[index]));
        ShowApply(await _hub.ApplyActiveAsync(device));
        _shownDevices = "";
        Render();
    }

    private static readonly int[] DefaultDpiStages = [400, 800, 1600, 3200, 6400];

    private static int[] ReadDpiStages(ProfileDocument? profile)
    {
        if (profile?.Settings.TryGetValue("dpiStages", out var element) == true && element.ValueKind == JsonValueKind.Array)
        {
            var stages = element.EnumerateArray()
                .Select(item => HubJson.TryInt32(item, out var value) ? value : 0)
                .Where(value => value is >= 100 and <= 16000)
                .Distinct()
                .OrderBy(item => item)
                .ToArray();
            if (stages.Length > 0)
                return stages;
        }

        return DefaultDpiStages.ToArray();
    }

    private static int ReadDpiIndex(ProfileDocument? profile, int count)
    {
        if (count <= 0)
            return 0;
        if (profile?.Settings.TryGetValue("dpiIndex", out var element) == true && HubJson.TryInt32(element, out var index))
            return Math.Clamp(index, 0, count - 1);
        return 0;
    }

    private static readonly Color[] DpiStageColors =
    [
        Color.FromRgb(0x6B, 0x9B, 0xFF),
        Color.FromRgb(0xE0, 0xA8, 0x28),
        Color.FromRgb(0x3D, 0xC4, 0x8E),
        Color.FromRgb(0xE0, 0x6B, 0x5C),
        Color.FromRgb(0xC0, 0x84, 0xFC),
    ];

    private static readonly int[] DpiRulerMajor = [200, 1000, 2000, 4000, 6000, 8000, 16000];
    private static readonly int[] DpiRulerMinor = [400, 800, 3000, 5000, 7000, 10000, 12000];

    private static double DpiToT(int dpi)
    {
        var value = Math.Clamp(dpi, 100, 16000);
        if (value <= 2000)
            return 0.22 * (value - 100) / 1900.0;
        if (value <= 8000)
            return 0.22 + 0.56 * (value - 2000) / 6000.0;
        return 0.78 + 0.22 * (value - 8000) / 8000.0;
    }

    private static int TToDpi(double t)
    {
        t = Math.Clamp(t, 0, 1);
        double raw;
        if (t <= 0.22)
            raw = 100 + 1900.0 * (t / 0.22);
        else if (t <= 0.78)
            raw = 2000 + 6000.0 * ((t - 0.22) / 0.56);
        else
            raw = 8000 + 8000.0 * ((t - 0.78) / 0.22);
        return (int)(Math.Round(raw / 50.0) * 50);
    }

    private static Brush StageBrush(int index) =>
        new SolidColorBrush(DpiStageColors[Math.Clamp(index, 0, DpiStageColors.Length - 1)]);

    private UIElement DpiStagesEditor(LiveDevice device)
    {
        var trackLeft = 28.0;
        var trackWidth = 504.0;
        const double lineY = 42;
        var profile = _hub.ActiveProfile(device);
        var stages = ReadDpiStages(profile).ToList();
        var selected = ReadDpiIndex(profile, stages.Count);
        var panel = new StackPanel();
        var readout = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        var canvas = new Canvas { Width = 560, Height = 96, Background = Brushes.Transparent, Cursor = Cursors.Hand, Focusable = true, HorizontalAlignment = HorizontalAlignment.Left };
        var list = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var drag = -1;
        var editing = -1;
        var finishingEdit = false;

        double XOf(int dpi) => trackLeft + DpiToT(dpi) * trackWidth;

        int HitStage(Point point)
        {
            var best = -1;
            var bestDist = 16.0;
            if (selected >= 0 && selected < stages.Count)
            {
                var selectedDist = Math.Abs(point.X - XOf(stages[selected]));
                if (selectedDist <= 16 && point.Y is >= 20 and <= 70)
                    return selected;
            }

            for (var i = 0; i < stages.Count; i++)
            {
                var dist = Math.Abs(point.X - XOf(stages[i]));
                if (dist <= bestDist && point.Y is >= 20 and <= 70)
                {
                    bestDist = dist;
                    best = i;
                }
            }

            return best;
        }

        void Paint()
        {
            canvas.Children.Clear();
            void Tick(int dpi, bool major)
            {
                var x = XOf(dpi);
                canvas.Children.Add(new Line
                {
                    X1 = x,
                    Y1 = major ? 18 : 28,
                    X2 = x,
                    Y2 = lineY,
                    Stroke = ThemeBrush("Muted"),
                    StrokeThickness = major ? 1.5 : 1,
                    Opacity = major ? 0.85 : 0.45,
                });
                if (!major)
                    return;
                var text = new TextBlock
                {
                    Text = dpi.ToString(),
                    FontSize = 10,
                    Foreground = ThemeBrush("Muted"),
                    IsHitTestVisible = false,
                };
                text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(text, Math.Clamp(x - text.DesiredSize.Width / 2, 0, canvas.Width - text.DesiredSize.Width));
                Canvas.SetTop(text, 2);
                canvas.Children.Add(text);
            }

            foreach (var dpi in DpiRulerMinor)
                Tick(dpi, false);
            foreach (var dpi in DpiRulerMajor)
                Tick(dpi, true);

            canvas.Children.Add(new Line
            {
                X1 = trackLeft,
                Y1 = lineY,
                X2 = trackLeft + trackWidth,
                Y2 = lineY,
                Stroke = ThemeBrush("Line"),
                StrokeThickness = 3,
            });

            void AddStage(int i)
            {
                var x = XOf(stages[i]);
                var active = i == selected;
                var color = StageBrush(i);
                var marker = new Ellipse
                {
                    Width = active ? 16 : 12,
                    Height = active ? 16 : 12,
                    Fill = color,
                    Stroke = active ? ThemeBrush("Ink") : color,
                    StrokeThickness = active ? 2 : 1,
                    Tag = i,
                    Cursor = Cursors.SizeWE,
                };
                Canvas.SetLeft(marker, x - marker.Width / 2);
                Canvas.SetTop(marker, lineY - marker.Height / 2);
                Panel.SetZIndex(marker, active ? 4 : 2);
                canvas.Children.Add(marker);

                if (i == editing)
                {
                    var box = new TextBox
                    {
                        Text = stages[i].ToString(),
                        Width = 56,
                        FontSize = 11,
                        TextAlignment = TextAlignment.Center,
                        Tag = i,
                        CaretBrush = ThemeBrush("Ink"),
                    };
                    Canvas.SetLeft(box, Math.Clamp(x - 28, 0, canvas.Width - 56));
                    Canvas.SetTop(box, 58);
                    Panel.SetZIndex(box, 5);
                    box.KeyDown += (_, e) =>
                    {
                        if (e.Key == Key.Enter)
                        {
                            EndEdit(true);
                            e.Handled = true;
                        }
                        else if (e.Key == Key.Escape)
                        {
                            EndEdit(false);
                            e.Handled = true;
                        }
                    };
                    box.LostFocus += (_, _) => EndEdit(true);
                    canvas.Children.Add(box);
                    box.Loaded += (_, _) =>
                    {
                        box.Focus();
                        box.SelectAll();
                    };
                    return;
                }

                var index = i;
                var label = new TextBlock
                {
                    Text = stages[i].ToString(),
                    FontSize = 11,
                    FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = color,
                    Tag = i,
                    Cursor = Cursors.IBeam,
                    Padding = new Thickness(2, 0, 2, 0),
                };
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(label, Math.Clamp(x - label.DesiredSize.Width / 2, 0, canvas.Width - label.DesiredSize.Width));
                Canvas.SetTop(label, 58);
                Panel.SetZIndex(label, active ? 4 : 2);
                label.MouseLeftButtonDown += (_, e) =>
                {
                    selected = index;
                    if (e.ClickCount >= 2)
                        BeginEdit(index);
                    else
                        Paint();
                    e.Handled = true;
                };
                canvas.Children.Add(label);
            }

            for (var i = 0; i < stages.Count; i++)
            {
                if (i != selected)
                    AddStage(i);
            }

            if (selected >= 0 && selected < stages.Count)
                AddStage(selected);

            readout.Text = stages.Count == 0 ? "No DPI stages" : stages[Math.Clamp(selected, 0, stages.Count - 1)] + " DPI";
            readout.Foreground = stages.Count == 0 ? ThemeBrush("Muted") : StageBrush(Math.Clamp(selected, 0, stages.Count - 1));
            PaintList();
        }

        void PaintList()
        {
            list.Children.Clear();
            for (var i = 0; i < stages.Count; i++)
            {
                var index = i;
                var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };
                var drop = StageButton("Remove");
                drop.IsEnabled = stages.Count > 1;
                drop.Margin = new Thickness(0, 0, 8, 0);
                drop.Click += async (_, _) =>
                {
                    if (stages.Count <= 1)
                        return;
                    stages.RemoveAt(index);
                    selected = Math.Clamp(selected > index ? selected - 1 : selected, 0, stages.Count - 1);
                    await Commit();
                };
                DockPanel.SetDock(drop, Dock.Right);
                var box = new TextBox
                {
                    Text = stages[i].ToString(),
                    Width = 96,
                    MinWidth = 70,
                    MinHeight = 26,
                    Padding = new Thickness(6, 4, 6, 4),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                box.KeyDown += async (_, e) =>
                {
                    if (e.Key != Key.Enter)
                        return;
                    if (int.TryParse(box.Text.Trim(), out var typed))
                    {
                        stages[index] = Math.Clamp((int)(Math.Round(typed / 50.0) * 50), 100, 16000);
                        selected = index;
                        await Commit();
                    }
                    e.Handled = true;
                };
                box.LostFocus += async (_, _) =>
                {
                    if (!int.TryParse(box.Text.Trim(), out var typed))
                        return;
                    var next = Math.Clamp((int)(Math.Round(typed / 50.0) * 50), 100, 16000);
                    if (next == stages[index])
                        return;
                    stages[index] = next;
                    selected = index;
                    await Commit();
                };
                var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var name = new TextBlock
                {
                    Text = "Stage " + (i + 1),
                    Width = 80,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = i == selected ? StageBrush(i) : ThemeBrush("Ink"),
                    FontWeight = i == selected ? FontWeights.SemiBold : FontWeights.Normal,
                    Cursor = Cursors.Hand,
                    ToolTip = "Select this stage",
                };
                name.MouseLeftButtonUp += async (_, _) =>
                {
                    if (selected == index)
                        return;
                    selected = index;
                    await Commit();
                };
                line.Children.Add(name);
                line.Children.Add(box);
                line.Children.Add(new TextBlock
                {
                    Text = "DPI",
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = ThemeBrush("Muted"),
                });
                row.Children.Add(drop);
                row.Children.Add(line);
                list.Children.Add(row);
            }
        }

        void SizeScale()
        {
            var width = Math.Max(400, ActualWidth * 0.9);
            canvas.Width = width;
            trackWidth = Math.Max(240, width - 56);
            Paint();
        }

        void BeginEdit(int index)
        {
            if (index < 0 || index >= stages.Count)
                return;
            editing = index;
            selected = index;
            Paint();
        }

        void EndEdit(bool save)
        {
            if (finishingEdit || editing < 0)
                return;
            finishingEdit = true;
            var index = editing;
            var text = canvas.Children.OfType<TextBox>().FirstOrDefault()?.Text ?? "";
            editing = -1;
            if (save && int.TryParse(text.Trim(), out var typed))
            {
                stages[index] = Math.Clamp((int)(Math.Round(typed / 50.0) * 50), 100, 16000);
                selected = index;
                finishingEdit = false;
                Observe(Commit(), "dpi commit");
                return;
            }

            finishingEdit = false;
            Paint();
        }

        async Task Commit()
        {
            var current = stages[Math.Clamp(selected, 0, stages.Count - 1)];
            stages = stages.Distinct().OrderBy(item => item).ToList();
            selected = Math.Max(0, stages.IndexOf(current));
            _hub.UpdateSetting(device.Record.InstanceId, "dpiStages", JsonSerializer.SerializeToElement(stages));
            _hub.UpdateSetting(device.Record.InstanceId, "dpiIndex", JsonSerializer.SerializeToElement(selected));
            _hub.UpdateSetting(device.Record.InstanceId, "dpi", JsonSerializer.SerializeToElement(stages[selected]));
            Paint();
            ShowApply(await _hub.ApplyActiveAsync(device));
        }

        canvas.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is TextBox)
                return;
            if (editing >= 0)
            {
                EndEdit(true);
                return;
            }

            var hit = HitStage(e.GetPosition(canvas));
            if (hit < 0)
                return;
            drag = hit;
            selected = hit;
            canvas.CaptureMouse();
            Paint();
            e.Handled = true;
        };
        canvas.MouseMove += (_, e) =>
        {
            if (drag < 0 || !e.LeftButton.HasFlag(MouseButtonState.Pressed))
                return;
            stages[drag] = TToDpi((e.GetPosition(canvas).X - trackLeft) / trackWidth);
            selected = drag;
            Paint();
        };
        canvas.MouseLeftButtonUp += async (_, _) =>
        {
            if (drag < 0)
                return;
            drag = -1;
            canvas.ReleaseMouseCapture();
            await Commit();
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var add = StageButton("Add stage");
        add.Click += async (_, _) =>
        {
            if (stages.Count >= 5)
                return;
            var next = stages.Count == 0 ? 800 : Math.Min(16000, stages[^1] * 2);
            while (stages.Contains(next) && next < 16000)
                next = Math.Min(16000, next + 200);
            if (stages.Contains(next))
                return;
            stages.Add(next);
            selected = stages.Count - 1;
            await Commit();
        };
        var remove = StageButton("Remove stage");
        remove.Click += async (_, _) =>
        {
            if (stages.Count <= 1)
                return;
            stages.RemoveAt(Math.Clamp(selected, 0, stages.Count - 1));
            selected = Math.Clamp(selected, 0, stages.Count - 1);
            await Commit();
        };
        buttons.Children.Add(add);
        buttons.Children.Add(remove);
        SizeChangedEventHandler resize = (_, _) => SizeScale();
        SizeChanged += resize;
        canvas.Unloaded += (_, _) => SizeChanged -= resize;
        SizeScale();
        panel.Children.Add(readout);
        panel.Children.Add(canvas);
        panel.Children.Add(buttons);
        panel.Children.Add(list);
        return panel;
    }

    private static System.Windows.Controls.Button StageButton(string content) =>
        new()
        {
            Content = content,
            MinWidth = 128,
            Height = 32,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };

    private UIElement BindingsEditor(LiveDevice device)
    {
        var profile = _hub.ActiveProfile(device);
        var panel = new StackPanel();
        var targets = device.Module.Layout.Views
            .SelectMany(view => view.Targets)
            .Concat(device.Module.Layout.Targets)
            .Where(target => target.Programmable)
            .GroupBy(target => target.ControlId)
            .Select(group => group.First())
            .ToList();
        if (targets.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "This device has no programmable controls.",
                Foreground = ThemeBrush("Muted"),
            });
            return panel;
        }

        foreach (var target in targets)
        {
            var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 4) };
            var edit = new System.Windows.Controls.Button { Content = "Edit", MinWidth = 72, Margin = new Thickness(12, 0, 0, 0) };
            DockPanel.SetDock(edit, Dock.Right);
            edit.Click += (_, _) => EditBinding(device, target);
            row.Children.Add(edit);
            row.Children.Add(new TextBlock
            {
                Text = target.Label + " — " + BindingSummary(device, profile, target.ControlId),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(row);
        }

        return panel;
    }

    private string BindingSummary(LiveDevice device, ProfileDocument? profile, string controlId)
    {
        if (profile?.Settings.TryGetValue("binding." + controlId, out var stored) != true)
            return ButtonDisabled(device, controlId) ? "Disabled" : ControlLabel(device, controlId);
        if (ButtonDisabled(device, controlId))
            return "Disabled";
        var action = stored.TryGetProperty("action", out var actionElement) ? actionElement.GetString() : "key";
        if (action == "launch" && stored.TryGetProperty("launch", out var path) && path.GetString() is { Length: > 0 } file)
            return "Open " + file;
        if (action == "dpi-shift")
            return "DPI shift";
        if (action is "dpi-cycle" or "dpi-up")
            return "DPI up";
        if (action == "dpi-down")
            return "DPI down";
        if (action is "scroll-up" or "scroll-down" or "scroll-left" or "scroll-right")
            return ControlLabel(device, action);
        if (action is "left-click" or "right-click" or "middle-click" or "mouse-back" or "mouse-forward")
            return action switch
            {
                "left-click" => "Left click",
                "right-click" => "Right click",
                "middle-click" => "Wheel click",
                "mouse-back" => "Back",
                "mouse-forward" => "Forward",
                _ => action,
            };
        if (action == "headset")
            return HostMacros.HeadsetLabel(stored.TryGetProperty("headset", out var headset) ? headset.GetString() : null);
        if (action == "key" && stored.TryGetProperty("vk", out var key) && HubJson.TryInt32(key, out var vk) && vk != 0)
            return HostMacros.ChordName(vk, HostMacros.AssignedMods(profile, controlId), item => KeyName(item, HostMacros.AssignedExt(profile, controlId)));
        if (action == "macro")
        {
            var id = stored.TryGetProperty("macroId", out var macroId) ? macroId.GetString() : null;
            var name = HostMacros.Find(profile, id)?.Name;
            return string.IsNullOrWhiteSpace(name) ? "Macro" : name;
        }
        if (stored.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array && steps.GetArrayLength() > 0)
            return "Key macro";
        return "Unassigned";
    }

    private UIElement MacroLibraryEditor(LiveDevice device)
    {
        var panel = new StackPanel();
        var list = new StackPanel();
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 12) };
        var add = new System.Windows.Controls.Button
        {
            Content = "New macro",
            MinWidth = 108,
            Margin = new Thickness(12, 0, 0, 0),
        };
        DockPanel.SetDock(add, Dock.Right);
        header.Children.Add(add);
        void Paint()
        {
            var offset = PageHost.VerticalOffset;
            list.Children.Clear();
            var macros = HostMacros.Read(_hub.ActiveProfile(device));
            if (macros.Count == 0)
            {
                list.Children.Add(EmptyMacroHint());
                Dispatcher.BeginInvoke(() => PageHost.ScrollToVerticalOffset(offset));
                return;
            }

            foreach (var macro in macros)
                list.Children.Add(MacroRow(device, macro, Paint));
            Dispatcher.BeginInvoke(() => PageHost.ScrollToVerticalOffset(offset));
        }

        add.Click += (_, _) =>
        {
            if (EditMacroOverlay(device, null) is not null)
                Paint();
        };
        panel.Children.Add(header);
        panel.Children.Add(list);
        Paint();
        return panel;
    }

    private static UIElement EmptyMacroHint() =>
        new Border
        {
            Background = ThemeBrush("Card"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18),
            Child = new TextBlock
            {
                Text = "No macros.",
                Foreground = ThemeBrush("Muted"),
            },
        };

    private UIElement MacroRow(LiveDevice device, HostMacro macro, Action refresh)
    {
        var profile = _hub.ActiveProfile(device);
        var assigned = HostMacros.AssignedControls(profile, macro.Id);
        var targets = ProgrammableTargets(device);
        var card = new Border
        {
            Background = ThemeBrush("Card"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 10),
        };
        var body = new StackPanel();
        var top = new DockPanel { LastChildFill = true };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(actions, Dock.Right);
        var edit = new System.Windows.Controls.Button { Content = "Edit", MinWidth = 88 };
        var play = new System.Windows.Controls.Button { Content = "Play", MinWidth = 88 };
        var delete = new System.Windows.Controls.Button { Content = "Delete", MinWidth = 88 };
        edit.Click += (_, _) =>
        {
            if (EditMacroOverlay(device, macro) is not null)
                refresh();
        };
        play.Click += (_, _) =>
        {
            if (macro.Steps.Count > 0)
                Observe(MacroEngine.PlayAsync(macro.Steps, CancellationToken.None), "macro preview");
        };
        delete.Click += (_, _) =>
        {
            DeleteMacro(device, macro.Id);
            refresh();
        };
        actions.Children.Add(edit);
        actions.Children.Add(play);
        actions.Children.Add(delete);
        top.Children.Add(actions);
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock
        {
            Text = DisplayMacroName(macro),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
        });
        title.Children.Add(new TextBlock
        {
            Text = MacroSummary(macro),
            Foreground = ThemeBrush("Muted"),
            Margin = new Thickness(0, 2, 0, 0),
        });
        top.Children.Add(title);

        var keys = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        keys.Children.Add(new TextBlock
        {
            Text = assigned.Count == 0 ? "No keys assigned" : "Assigned",
            Foreground = ThemeBrush("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 4),
        });
        foreach (var controlId in assigned)
        {
            var label = AssignmentLabel(device, controlId, targets);
            var chip = new System.Windows.Controls.Button
            {
                Content = label,
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 4),
                Background = ThemeBrush("Accent"),
                Foreground = Brushes.White,
                BorderBrush = ThemeBrush("Accent"),
                ToolTip = "Remove " + label,
            };
            var onlyThis = controlId;
            chip.Tag = onlyThis;
            chip.Click += (_, _) =>
            {
                ClearBinding(device, onlyThis);
                refresh();
            };
            keys.Children.Add(chip);
        }

        var assign = new System.Windows.Controls.Button
        {
            Content = "Assign",
            MinWidth = 88,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 6, 4),
        };
        assign.Click += (_, _) =>
        {
            EditMacroAssignments(device, macro);
            refresh();
        };
        keys.Children.Add(assign);

        body.Children.Add(top);
        body.Children.Add(keys);
        card.Child = body;
        return card;
    }

    private void EditMacroAssignments(LiveDevice device, HostMacro macro)
    {
        var targets = ProgrammableTargets(device);
        var dialog = OverlayWindow("Assign " + DisplayMacroName(macro), 720, 640, true);
        var stack = new DockPanel { LastChildFill = true, Margin = new Thickness(20, 8, 20, 12) };
        var intro = new TextBlock
        {
            Text = "This macro can sit on more than one key. Click a key to add or remove it.",
            Foreground = ThemeBrush("Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        DockPanel.SetDock(intro, Dock.Top);
        var current = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(current, Dock.Top);
        var body = new Border { MinHeight = 0 };

        void Paint()
        {
            var assigned = HostMacros.AssignedControls(_hub.ActiveProfile(device), macro.Id);
            current.Children.Clear();
            current.Children.Add(new TextBlock
            {
                Text = assigned.Count == 0 ? "No keys assigned" : "Assigned",
                Foreground = ThemeBrush("Muted"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 4),
            });
            foreach (var controlId in assigned)
            {
                var label = AssignmentLabel(device, controlId, targets);
                var chip = new System.Windows.Controls.Button
                {
                    Content = label + "  ×",
                    Padding = new Thickness(10, 5, 10, 5),
                    Margin = new Thickness(0, 0, 6, 4),
                    Background = ThemeBrush("Accent"),
                    Foreground = Brushes.White,
                    BorderBrush = ThemeBrush("Accent"),
                    ToolTip = "Remove " + label,
                };
                var onlyThis = controlId;
                chip.Tag = onlyThis;
                chip.Click += (_, _) =>
                {
                    ClearBinding(device, onlyThis);
                    Paint();
                };
                current.Children.Add(chip);
            }

            void Toggle(string controlId)
            {
                if (HostMacros.AssignedId(_hub.ActiveProfile(device), controlId) == macro.Id)
                    ClearBinding(device, controlId);
                else
                    AssignMacro(device, controlId, macro.Id);
                Paint();
            }

            if (device.Module.IsKeyboard())
            {
                body.Child = StandardKeyPalette(vk => Toggle("key-" + vk.ToString("X2")));
                return;
            }

            var list = new WrapPanel();
            foreach (var target in targets)
            {
                var controlId = target.ControlId;
                var chosen = assigned.Contains(controlId, StringComparer.OrdinalIgnoreCase);
                var chip = new System.Windows.Controls.Button
                {
                    Content = ShortTargetLabel(target),
                    Padding = new Thickness(10, 5, 10, 5),
                    Margin = new Thickness(0, 0, 6, 4),
                    Background = chosen ? ThemeBrush("Accent") : ThemeBrush("Control"),
                    Foreground = chosen ? Brushes.White : ThemeBrush("Ink"),
                    BorderBrush = chosen ? ThemeBrush("Accent") : ThemeBrush("Line"),
                };
                chip.Click += (_, _) => Toggle(controlId);
                list.Children.Add(chip);
            }

            body.Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = list,
            };
        }

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var done = new System.Windows.Controls.Button { Content = "Done", MinWidth = 88 };
        done.Click += (_, _) => dialog.Close();
        footer.Children.Add(done);
        stack.Children.Add(intro);
        stack.Children.Add(current);
        stack.Children.Add(body);
        Paint();
        dialog.Content = OverlayShell("Assign " + DisplayMacroName(macro), stack, dialog, footer);
        dialog.ShowDialog();
    }

    private string AssignmentLabel(LiveDevice device, string controlId, IReadOnlyList<HitTarget>? targets = null)
    {
        var target = (targets ?? ProgrammableTargets(device))
            .FirstOrDefault(item => item.ControlId.Equals(controlId, StringComparison.OrdinalIgnoreCase));
        if (target is not null)
            return ShortTargetLabel(target);
        if (controlId.StartsWith("key-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(controlId[4..], System.Globalization.NumberStyles.HexNumber, null, out var vk))
            return KeyName(vk);
        return controlId;
    }

    private HostMacro? EditMacroOverlay(LiveDevice device, HostMacro? existing)
    {
        var creating = existing is null;
        var draft = existing is null
            ? new HostMacro { Id = Guid.NewGuid().ToString("N")[..12], Name = "New macro" }
            : CloneMacro(existing);
        var saved = false;
        var recording = false;
        var lastEvent = DateTime.UtcNow;
        var window = OverlayWindow(creating ? "New macro" : "Edit macro", 920, 760, true);
        var steps = new StackPanel();
        var stepScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = steps,
        };
        var record = new System.Windows.Controls.Button { Content = "Record", MinWidth = 88 };
        var name = new TextBox { Text = draft.Name, FontSize = 16, FontWeight = FontWeights.SemiBold };

        void PaintSteps()
        {
            var offset = stepScroll.VerticalOffset;
            steps.Children.Clear();
            if (draft.Steps.Count == 0)
            {
                steps.Children.Add(new TextBlock
                {
                    Text = recording
                        ? "Listening for keys and mouse buttons. Clicks outside this window are recorded."
                        : "Add keys from the list, or start recording.",
                    Foreground = ThemeBrush("Muted"),
                    Margin = new Thickness(4, 12, 4, 12),
                });
                return;
            }

            for (var index = 0; index < draft.Steps.Count; index++)
                steps.Children.Add(MacroStepRow(draft, index, PaintSteps));
            Dispatcher.BeginInvoke(() => stepScroll.ScrollToVerticalOffset(offset));
        }

        void StopRecord()
        {
            if (!recording)
                return;
            recording = false;
            _hub.CaptureActive = false;
            _recordKey = null;
            _recordMouse = null;
            _recordWheel = null;
            _recordHwnd = IntPtr.Zero;
            _recordHeld.Clear();
            _recordButtons.Clear();
            record.Content = "Record";
            record.Background = ThemeBrush("Control");
            record.Foreground = ThemeBrush("Ink");
        }

        record.Click += (_, _) =>
        {
            recording = !recording;
            if (recording)
            {
                lastEvent = DateTime.UtcNow;
                _recordHeld.Clear();
                _recordButtons.Clear();
                _recordHwnd = new WindowInteropHelper(window).Handle;
                _recordKey = (vk, down, ext) =>
                {
                    if (!recording)
                        return;
                    AppendRecorded(draft, new MacroStep { Op = "key", Vk = vk, Down = down, Ext = ext }, ref lastEvent);
                    PaintSteps();
                };
                _recordMouse = (button, down) =>
                {
                    if (!recording)
                        return;
                    AppendRecorded(draft, new MacroStep { Op = "mouse", Button = button, Down = down }, ref lastEvent);
                    PaintSteps();
                };
                _recordWheel = (notches, horizontal) =>
                {
                    if (!recording || notches == 0)
                        return;
                    AppendRecorded(draft, new MacroStep
                    {
                        Op = "wheel",
                        Ms = Math.Clamp(notches, -20, 20),
                        Button = horizontal ? "horizontal" : "",
                    }, ref lastEvent);
                    PaintSteps();
                };
            }
            else
            {
                _recordKey = null;
                _recordMouse = null;
                _recordWheel = null;
                _recordHwnd = IntPtr.Zero;
                _recordHeld.Clear();
                _recordButtons.Clear();
            }

            _hub.CaptureActive = recording;
            record.Content = recording ? "Stop" : "Record";
            record.Background = recording ? ThemeBrush("Accent") : ThemeBrush("Control");
            record.Foreground = recording ? Brushes.White : ThemeBrush("Ink");
            PaintSteps();
        };

        window.PreviewKeyDown += (_, e) =>
        {
            if (!recording || e.IsRepeat || _keyboardHook != IntPtr.Zero)
                return;
            AppendRecorded(draft, new MacroStep { Op = "key", Vk = VirtualKey(e), Down = true }, ref lastEvent);
            e.Handled = true;
            PaintSteps();
        };
        window.PreviewKeyUp += (_, e) =>
        {
            if (!recording || _keyboardHook != IntPtr.Zero)
                return;
            AppendRecorded(draft, new MacroStep { Op = "key", Vk = VirtualKey(e), Down = false }, ref lastEvent);
            e.Handled = true;
            PaintSteps();
        };

        var delay = new System.Windows.Controls.Button { Content = "Add delay", MinWidth = 88 };
        delay.Click += (_, _) =>
        {
            draft.Steps.Add(new MacroStep { Op = "delay", Ms = 50 });
            PaintSteps();
        };
        var delayAll = new TextBox
        {
            Text = "50",
            Width = 56,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Milliseconds for every delay already in this macro",
        };
        var setDelays = new System.Windows.Controls.Button { Content = "Set delays", MinWidth = 88, ToolTip = "Set every current delay to this time" };
        setDelays.Click += (_, _) =>
        {
            if (!int.TryParse(delayAll.Text, out var ms))
                ms = 50;
            ms = Math.Clamp(ms, 0, 5000);
            delayAll.Text = ms.ToString();
            foreach (var step in draft.Steps)
            {
                if (step.Op == "delay")
                    step.Ms = ms;
            }

            PaintSteps();
        };
        var play = new System.Windows.Controls.Button { Content = "Play", MinWidth = 88 };
        play.Click += (_, _) =>
        {
            if (draft.Steps.Count > 0)
                Observe(MacroEngine.PlayAsync(draft.Steps, CancellationToken.None), "macro preview");
        };
        var repeats = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        System.Windows.Controls.Button RepeatButton(string id, string label)
        {
            var button = new System.Windows.Controls.Button { Content = label, MinWidth = 88, Tag = id };
            button.Click += (_, _) =>
            {
                draft.Repeat = HostMacros.NormalizeRepeat(id);
                PaintRepeat();
            };
            return button;
        }
        void PaintRepeat()
        {
            foreach (var child in repeats.Children)
            {
                if (child is System.Windows.Controls.Button button)
                    button.BorderBrush = button.Tag as string == HostMacros.NormalizeRepeat(draft.Repeat)
                        ? ThemeBrush("Accent")
                        : ThemeBrush("Line");
            }
        }
        repeats.Children.Add(RepeatButton(HostMacros.RepeatOnce, "Once per press"));
        repeats.Children.Add(RepeatButton(HostMacros.RepeatHold, "Repeat until release"));
        repeats.Children.Add(RepeatButton(HostMacros.RepeatToggle, "Toggle repeat"));
        PaintRepeat();

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        tools.Children.Add(record);
        tools.Children.Add(delay);
        tools.Children.Add(delayAll);
        tools.Children.Add(setDelays);
        tools.Children.Add(play);

        var sequence = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(repeats, Dock.Top);
        DockPanel.SetDock(tools, Dock.Top);
        sequence.Children.Add(repeats);
        sequence.Children.Add(tools);
        sequence.Children.Add(stepScroll);

        var left = new Border
        {
            Background = ThemeBrush("Card"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 10, 0),
            MinHeight = 0,
            ClipToBounds = true,
            Child = sequence,
        };
        var right = new Border
        {
            Background = ThemeBrush("Card"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            MinHeight = 0,
            ClipToBounds = true,
            Child = StandardKeyPalette(vk =>
            {
                draft.Steps.AddRange(HostMacros.Chord(vk, 0));
                PaintSteps();
            }, addSteps: added =>
            {
                draft.Steps.AddRange(added);
                PaintSteps();
            }, addMouse: action =>
            {
                if (action is "left-click" or "right-click" or "middle-click" or "mouse-back" or "mouse-forward")
                {
                    var button = action switch
                    {
                        "left-click" => "left",
                        "right-click" => "right",
                        "middle-click" => "middle",
                        "mouse-back" => "back",
                        _ => "forward",
                    };
                    draft.Steps.Add(new MacroStep { Op = "mouse", Button = button, Down = true });
                    draft.Steps.Add(new MacroStep { Op = "mouse", Button = button, Down = false });
                }
                else
                    draft.Steps.Add(WheelStep(action));
                PaintSteps();
            }),
        };
        var columns = new Grid { MinHeight = 0, VerticalAlignment = VerticalAlignment.Stretch };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        columns.Children.Add(left);
        columns.Children.Add(right);

        var footer = new DockPanel();
        if (!creating)
        {
            var remove = new System.Windows.Controls.Button { Content = "Delete macro", MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
            DockPanel.SetDock(remove, Dock.Left);
            remove.Click += (_, _) =>
            {
                StopRecord();
                DeleteMacro(device, draft.Id);
                saved = true;
                window.Close();
            };
            footer.Children.Add(remove);
        }

        var done = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new System.Windows.Controls.Button { Content = "Cancel", MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
        var save = new System.Windows.Controls.Button
        {
            Content = "Save",
            MinWidth = 88,
            Margin = new Thickness(0),
            Background = ThemeBrush("Accent"),
            Foreground = Brushes.White,
            BorderBrush = ThemeBrush("Accent"),
        };
        cancel.Click += (_, _) => window.Close();
        save.Click += (_, _) =>
        {
            StopRecord();
            draft.Name = string.IsNullOrWhiteSpace(name.Text) ? "Untitled macro" : name.Text.Trim();
            draft.Repeat = HostMacros.NormalizeRepeat(draft.Repeat);
            SaveMacros(device, ReplaceMacro(device, draft));
            saved = true;
            window.Close();
        };
        done.Children.Add(cancel);
        done.Children.Add(save);
        footer.Children.Add(done);

        var form = new DockPanel { LastChildFill = true, Margin = new Thickness(20, 8, 20, 12), MinHeight = 0 };
        DockPanel.SetDock(name, Dock.Top);
        name.Margin = new Thickness(0, 0, 0, 8);
        form.Children.Add(name);
        form.Children.Add(columns);

        window.Content = OverlayShell(creating ? "New macro" : "Edit macro", form, window, footer);
        window.Closed += (_, _) => StopRecord();
        PaintSteps();
        window.ShowDialog();
        return saved ? draft : null;
    }

    private UIElement MacroStepRow(HostMacro draft, int index, Action refresh)
    {
        var step = draft.Steps[index];
        var row = new Border
        {
            Background = ThemeBrush("Panel"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 6),
        };
        var line = new DockPanel { LastChildFill = true };
        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(tools, Dock.Right);
        System.Windows.Controls.Button IconButton(string glyph, string tip, Action click)
        {
            var button = new System.Windows.Controls.Button
            {
                Content = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                Width = 32,
                Padding = new Thickness(0),
                Margin = new Thickness(6, 0, 0, 0),
                ToolTip = tip,
            };
            button.Click += (_, _) => click();
            return button;
        }

        tools.Children.Add(IconButton("\uE74A", "Move up", () =>
        {
            MoveMacroGroup(draft.Steps, index, -1);
            refresh();
        }));
        tools.Children.Add(IconButton("\uE74B", "Move down", () =>
        {
            MoveMacroGroup(draft.Steps, index, 1);
            refresh();
        }));
        tools.Children.Add(IconButton("\uE711", "Remove step", () =>
        {
            if (index >= 0 && index < draft.Steps.Count)
                draft.Steps.RemoveAt(index);
            refresh();
        }));
        line.Children.Add(tools);
        if (step.Op == "delay")
        {
            var delay = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            delay.Children.Add(new TextBlock
            {
                Text = "Delay",
                Width = 64,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var box = new TextBox { Text = step.Ms.ToString(), Width = 72, Margin = new Thickness(0) };
            box.LostFocus += (_, _) =>
            {
                if (!int.TryParse(box.Text, out var ms))
                    ms = step.Ms;
                step.Ms = Math.Clamp(ms, 0, 5000);
                box.Text = step.Ms.ToString();
            };
            delay.Children.Add(box);
            delay.Children.Add(new TextBlock
            {
                Text = "ms",
                Margin = new Thickness(8, 0, 0, 0),
                Foreground = ThemeBrush("Muted"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            line.Children.Add(delay);
        }
        else
        {
            line.Children.Add(new TextBlock
            {
                Text = StepLabel(step),
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold,
            });
        }

        row.Child = line;
        return row;
    }

    private static string StepLabel(MacroStep step)
    {
        if (step.Op == "wheel")
        {
            var down = step.Ms < 0;
            return step.Button.Equals("horizontal", StringComparison.OrdinalIgnoreCase)
                ? down ? "Scroll left" : "Scroll right"
                : down ? "Scroll down" : "Scroll up";
        }

        if (step.Op == "mouse")
        {
            var name = step.Button.ToLowerInvariant() switch
            {
                "left" => "Left click",
                "right" => "Right click",
                "middle" => "Wheel click",
                "back" or "x1" => "Back",
                "forward" or "x2" => "Forward",
                _ => step.Button,
            };
            return (step.Down ? "Press  " : "Release  ") + name;
        }
        return (step.Down ? "Press  " : "Release  ") + KeyName(step.Vk, step.Ext);
    }

    private static MacroStep WheelStep(string action) => action switch
    {
        "scroll-down" => new() { Op = "wheel", Ms = -1 },
        "scroll-left" => new() { Op = "wheel", Ms = -1, Button = "horizontal" },
        "scroll-right" => new() { Op = "wheel", Ms = 1, Button = "horizontal" },
        _ => new() { Op = "wheel", Ms = 1 },
    };

    private void AssignMouse(LiveDevice device, string controlId, string action)
    {
        _hub.UpdateSetting(device.Record.InstanceId, "binding." + controlId, JsonSerializer.SerializeToElement(new
        {
            action,
        }, HubJsonOptions.Indented));
    }

    private UIElement StandardKeyPalette(
        Action<int> add,
        int? selected = null,
        Action<IReadOnlyList<MacroStep>>? addSteps = null,
        Action<string>? addMouse = null,
        string? selectedMouse = null)
    {
        var root = new DockPanel { LastChildFill = true, MinHeight = 0 };
        var header = new StackPanel();
        header.Children.Add(new TextBlock
        {
            Text = "Keys",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        });
        var search = new TextBox { Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(search);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var groups = new StackPanel();

        void PaintGroups()
        {
            groups.Children.Clear();
            var query = (search.Text ?? "").Trim();
            bool Match(string label)
            {
                if (query.Length == 0)
                    return true;
                if (label.Contains(query, StringComparison.OrdinalIgnoreCase))
                    return true;
                return label.Replace(" ", "").Contains(query.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
            }

            if (addMouse is not null)
            {
                var mouse = new (string Label, string Action, string Hint)[]
                {
                    ("Left click", "left-click", "Left mouse button"),
                    ("Right click", "right-click", "Right mouse button"),
                    ("Wheel click", "middle-click", "Scroll wheel click"),
                    ("Back", "mouse-back", "Mouse back"),
                    ("Forward", "mouse-forward", "Mouse forward"),
                    ("Scroll up", "scroll-up", "Scroll wheel up"),
                    ("Scroll down", "scroll-down", "Scroll wheel down"),
                    ("Scroll left", "scroll-left", "Scroll wheel tilt left"),
                    ("Scroll right", "scroll-right", "Scroll wheel tilt right"),
                };
                var shown = mouse.Where(item => Match(item.Label) || Match(item.Hint)).ToList();
                if (shown.Count > 0)
                {
                    groups.Children.Add(new TextBlock
                    {
                        Text = "Mouse",
                        Foreground = ThemeBrush("Muted"),
                        FontSize = 12,
                        Margin = new Thickness(0, 0, 0, 4),
                    });
                    var wrap = new WrapPanel();
                    foreach (var item in shown)
                    {
                        var action = item.Action;
                        var button = new System.Windows.Controls.Button
                        {
                            Content = item.Label,
                            MinWidth = 88,
                            Padding = new Thickness(12, 7, 12, 7),
                            ToolTip = item.Hint,
                            Tag = action,
                            BorderBrush = selectedMouse == action ? ThemeBrush("Accent") : ThemeBrush("Line"),
                        };
                        button.Click += (_, _) => addMouse(action);
                        wrap.Children.Add(button);
                    }

                    groups.Children.Add(wrap);
                }
            }

            if (addSteps is not null)
            {
                var common = CommonMacroActions().Where(item => Match(item.Label) || Match(item.Hint)).ToList();
                if (common.Count > 0)
                {
                    groups.Children.Add(new TextBlock
                    {
                        Text = "Common",
                        Foreground = ThemeBrush("Muted"),
                        FontSize = 12,
                        Margin = new Thickness(0, 0, 0, 4),
                    });
                    var wrap = new WrapPanel();
                    foreach (var action in common)
                    {
                        var button = new System.Windows.Controls.Button
                        {
                            Content = action.Label,
                            MinWidth = 88,
                            Padding = new Thickness(12, 7, 12, 7),
                            ToolTip = action.Hint,
                        };
                        var steps = action.Steps;
                        button.Click += (_, _) => addSteps(steps);
                        wrap.Children.Add(button);
                    }

                    groups.Children.Add(wrap);
                }
            }

            foreach (var group in StandardKeys())
            {
                var keys = group.Keys.Where(key => (addSteps is not null || !key.Ext) && (Match(key.Label) || Match(group.Title))).ToList();
                if (keys.Count == 0)
                    continue;
                groups.Children.Add(new TextBlock
                {
                    Text = group.Title,
                    Foreground = ThemeBrush("Muted"),
                    FontSize = 12,
                    Margin = new Thickness(0, 6, 0, 4),
                });
                var wrap = new WrapPanel();
                foreach (var key in keys)
                {
                    var vk = key.Vk;
                    var extended = key.Ext;
                    var token = extended ? 0x10D : vk;
                    var chosen = selected == token;
                    var button = new System.Windows.Controls.Button
                    {
                        Content = key.Label,
                        MinWidth = key.Wide ? 88 : 40,
                        Padding = new Thickness(12, 7, 12, 7),
                        ToolTip = extended ? "Numpad Enter" : key.Label,
                        Tag = token,
                        BorderBrush = chosen ? ThemeBrush("Accent") : ThemeBrush("Line"),
                    };
                    button.Click += (_, _) =>
                    {
                        if (extended && addSteps is not null)
                            addSteps(HostMacros.Chord(vk, 0, true));
                        else
                            add(vk);
                    };
                    wrap.Children.Add(button);
                }

                groups.Children.Add(wrap);
            }

            if (groups.Children.Count == 0)
            {
                groups.Children.Add(new TextBlock
                {
                    Text = "No keys match.",
                    Foreground = ThemeBrush("Muted"),
                    Margin = new Thickness(0, 8, 0, 0),
                });
            }
        }

        search.TextChanged += (_, _) => PaintGroups();
        PaintGroups();
        root.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            Content = groups,
        });
        return root;
    }

    private static IReadOnlyList<(string Label, string Hint, IReadOnlyList<MacroStep> Steps)> CommonMacroActions() =>
    [
        ("Copy", "Ctrl + C", HostMacros.Chord(0x43, HostMacros.ModCtrl)),
        ("Paste", "Ctrl + V", HostMacros.Chord(0x56, HostMacros.ModCtrl)),
        ("Cut", "Ctrl + X", HostMacros.Chord(0x58, HostMacros.ModCtrl)),
        ("Undo", "Ctrl + Z", HostMacros.Chord(0x5A, HostMacros.ModCtrl)),
        ("Redo", "Ctrl + Y", HostMacros.Chord(0x59, HostMacros.ModCtrl)),
        ("Select all", "Ctrl + A", HostMacros.Chord(0x41, HostMacros.ModCtrl)),
        ("Save", "Ctrl + S", HostMacros.Chord(0x53, HostMacros.ModCtrl)),
        ("Find", "Ctrl + F", HostMacros.Chord(0x46, HostMacros.ModCtrl)),
    ];

    private void PaintKeyPaletteSelection(DependencyObject? root, int? selected)
    {
        if (root is null)
            return;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.Button button && button.Tag is int vk)
                button.BorderBrush = selected == vk ? ThemeBrush("Accent") : ThemeBrush("Line");
            PaintKeyPaletteSelection(child, selected);
        }
    }

    private void PaintMouseSelection(DependencyObject? root, string? selected)
    {
        if (root is null)
            return;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.Button button && button.Tag is string action)
                button.BorderBrush = selected == action ? ThemeBrush("Accent") : ThemeBrush("Line");
            PaintMouseSelection(child, selected);
        }
    }

    private static IReadOnlyList<(string Title, IReadOnlyList<(string Label, int Vk, bool Wide, bool Ext)> Keys)> StandardKeys()
    {
        (string Label, int Vk, bool Wide, bool Ext) Entry(string label, Key key, bool wide = false, bool ext = false) =>
            (label, KeyInterop.VirtualKeyFromKey(key), wide, ext);

        var letters = Enumerable.Range(0, 26).Select(i => Entry(((char)('A' + i)).ToString(), Key.A + i)).ToList();
        var digits = Enumerable.Range(0, 10).Select(i => Entry(i.ToString(), Key.D0 + i)).ToList();
        var function = Enumerable.Range(1, 24).Select(i => Entry("F" + i, Key.F1 + (i - 1), true)).ToList();
        return
        [
            ("Letters", letters),
            ("Numbers", digits),
            ("Function", function),
            ("Modifiers", new (string Label, int Vk, bool Wide, bool Ext)[]
            {
                Entry("Ctrl", Key.LeftCtrl, true),
                Entry("Shift", Key.LeftShift, true),
                Entry("Alt", Key.LeftAlt, true),
                Entry("Win", Key.LWin, true),
                Entry("RCtrl", Key.RightCtrl, true),
                Entry("RShift", Key.RightShift, true),
                Entry("RAlt", Key.RightAlt, true),
                Entry("RWin", Key.RWin, true),
                Entry("Caps", Key.CapsLock, true),
            }),
            ("Navigation", new (string Label, int Vk, bool Wide, bool Ext)[]
            {
                Entry("↑", Key.Up),
                Entry("↓", Key.Down),
                Entry("←", Key.Left),
                Entry("→", Key.Right),
                Entry("Home", Key.Home, true),
                Entry("End", Key.End, true),
                Entry("PgUp", Key.PageUp, true),
                Entry("PgDn", Key.PageDown, true),
                Entry("Ins", Key.Insert, true),
                Entry("Del", Key.Delete, true),
            }),
            ("Editing", new (string Label, int Vk, bool Wide, bool Ext)[]
            {
                Entry("Space", Key.Space, true),
                Entry("Enter", Key.Return, true),
                Entry("Tab", Key.Tab, true),
                Entry("Esc", Key.Escape, true),
                Entry("Bksp", Key.Back, true),
                Entry("Menu", Key.Apps, true),
                Entry("PrtSc", Key.PrintScreen, true),
                Entry("Pause", Key.Pause, true),
                Entry("ScrLk", Key.Scroll, true),
                Entry("NumLk", Key.NumLock, true),
                Entry("Sleep", Key.Sleep, true),
            }),
            ("Media", new (string Label, int Vk, bool Wide, bool Ext)[]
            {
                Entry("Vol +", Key.VolumeUp, true),
                Entry("Vol −", Key.VolumeDown, true),
                Entry("Mute", Key.VolumeMute, true),
                Entry("Play", Key.MediaPlayPause, true),
                Entry("Next", Key.MediaNextTrack, true),
                Entry("Prev", Key.MediaPreviousTrack, true),
                Entry("Stop", Key.MediaStop, true),
                Entry("Select", Key.SelectMedia, true),
                Entry("Mail", Key.LaunchMail, true),
                Entry("App 1", Key.LaunchApplication1, true),
                Entry("App 2", Key.LaunchApplication2, true),
            }),
            ("Browser", new (string Label, int Vk, bool Wide, bool Ext)[]
            {
                Entry("Back", Key.BrowserBack, true),
                Entry("Forward", Key.BrowserForward, true),
                Entry("Refresh", Key.BrowserRefresh, true),
                Entry("Stop", Key.BrowserStop, true),
                Entry("Search", Key.BrowserSearch, true),
                Entry("Fav", Key.BrowserFavorites, true),
                Entry("Home", Key.BrowserHome, true),
            }),
            ("Numpad", new (string Label, int Vk, bool Wide, bool Ext)[]
            {
                Entry("N0", Key.NumPad0),
                Entry("N1", Key.NumPad1),
                Entry("N2", Key.NumPad2),
                Entry("N3", Key.NumPad3),
                Entry("N4", Key.NumPad4),
                Entry("N5", Key.NumPad5),
                Entry("N6", Key.NumPad6),
                Entry("N7", Key.NumPad7),
                Entry("N8", Key.NumPad8),
                Entry("N9", Key.NumPad9),
                Entry("+", Key.Add),
                Entry("-", Key.Subtract),
                Entry("*", Key.Multiply),
                Entry("/", Key.Divide),
                Entry(".", Key.Decimal),
                Entry("Enter", Key.Return, true, true),
            }),
            ("Symbols", new (string Label, int Vk, bool Wide, bool Ext)[]
            {
                Entry("`", Key.OemTilde),
                Entry("-", Key.OemMinus),
                Entry("=", Key.OemPlus),
                Entry("[", Key.OemOpenBrackets),
                Entry("]", Key.Oem6),
                Entry("\\", Key.Oem5),
                Entry(";", Key.Oem1),
                Entry("'", Key.OemQuotes),
                Entry(",", Key.OemComma),
                Entry(".", Key.OemPeriod),
                Entry("/", Key.OemQuestion),
                Entry("<>", Key.Oem102, true),
            }),
        ];
    }

    private Window OverlayWindow(string title, double width, double height, bool resize = false) =>
        new()
        {
            Title = title,
            Width = width,
            Height = height,
            MinWidth = resize ? 720 : width,
            MinHeight = resize ? 520 : height,
            WindowStyle = WindowStyle.None,
            ResizeMode = resize ? ResizeMode.CanResizeWithGrip : ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = ThemeBrush("Bg"),
            Foreground = ThemeBrush("Ink"),
        };

    private UIElement OverlayShell(string title, UIElement body, Window window, UIElement? footer = null)
    {
        var bar = new Border
        {
            Background = ThemeBrush("Panel"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 10, 10, 10),
        };
        var row = new DockPanel { LastChildFill = true };
        var close = new System.Windows.Controls.Button
        {
            Content = "\uE8BB",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        DockPanel.SetDock(close, Dock.Right);
        close.Click += (_, _) => window.Close();
        row.Children.Add(close);
        row.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        bar.Child = row;
        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try
                {
                    window.DragMove();
                }
                catch (InvalidOperationException)
                {
                }
            }
        };
        var chrome = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(bar, Dock.Top);
        chrome.Children.Add(bar);
        if (footer is not null)
        {
            var foot = new Border
            {
                Background = ThemeBrush("Panel"),
                BorderBrush = ThemeBrush("Line"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(16, 10, 16, 10),
                Child = footer,
            };
            DockPanel.SetDock(foot, Dock.Bottom);
            chrome.Children.Add(foot);
        }

        chrome.Children.Add(body);
        return new Border
        {
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            Child = chrome,
        };
    }

    private static HostMacro CloneMacro(HostMacro source) =>
        new()
        {
            Id = source.Id,
            Name = source.Name,
            Repeat = HostMacros.NormalizeRepeat(source.Repeat),
            Steps = source.Steps.Select(step => new MacroStep
            {
                Op = step.Op,
                Vk = step.Vk,
                Down = step.Down,
                Ms = step.Ms,
                Button = step.Button,
                Ext = step.Ext,
            }).ToList(),
        };

    private static string DisplayMacroName(HostMacro macro) =>
        string.IsNullOrWhiteSpace(macro.Name) ? "Untitled macro" : macro.Name;

    private static string MacroSummary(HostMacro macro)
    {
        if (macro.Steps.Count == 0)
            return "Empty sequence";
        var delay = macro.Steps.Where(step => step.Op == "delay").Sum(step => step.Ms);
        var keys = macro.Steps.Count(step => step.Op == "key" && step.Down);
        return keys + (keys == 1 ? " key" : " keys") + " · " + macro.Steps.Count + " steps · " + delay + " ms · " + HostMacros.RepeatLabel(macro.Repeat);
    }

    private static string ShortTargetLabel(HitTarget target) => target.ControlId switch
    {
        "left" => "Left",
        "right" => "Right",
        "middle" => "Wheel",
        "scroll-up" => "Scroll +",
        "scroll-down" => "Scroll −",
        "g12" or "scroll-left" => "Tilt L",
        "g13" or "scroll-right" => "Tilt R",
        "dpi-up" => "DPI +",
        "dpi-down" => "DPI −",
        "g-shift" => "G-shift",
        "mute" => "Mute",
        "power" => "Power",
        "volume" => "Volume",
        _ => target.Label,
    };

    private List<HostMacro> ReplaceMacro(LiveDevice device, HostMacro macro)
    {
        var macros = HostMacros.Read(_hub.ActiveProfile(device));
        var index = macros.FindIndex(item => item.Id == macro.Id);
        if (index < 0)
            macros.Add(macro);
        else
            macros[index] = macro;
        return macros;
    }

    private void SaveMacros(LiveDevice device, List<HostMacro> macros)
    {
        _hub.UpdateSetting(device.Record.InstanceId, HostMacros.SettingsKey, JsonSerializer.SerializeToElement(macros, HubJsonOptions.Indented));
    }

    private void AssignMacro(LiveDevice device, string controlId, string macroId, int mods = 0)
    {
        _hub.UpdateSetting(device.Record.InstanceId, "binding." + controlId, JsonSerializer.SerializeToElement(new
        {
            action = "macro",
            macroId,
            mods,
        }, HubJsonOptions.Indented));
    }

    private void AssignKey(LiveDevice device, string controlId, int vk, int mods = 0, bool extended = false)
    {
        var payload = new Dictionary<string, object>
        {
            ["action"] = "key",
            ["vk"] = vk,
            ["mods"] = mods,
        };
        if (extended)
            payload["ext"] = true;
        _hub.UpdateSetting(device.Record.InstanceId, "binding." + controlId, JsonSerializer.SerializeToElement(payload, HubJsonOptions.Indented));
    }

    private void AssignHeadset(LiveDevice device, string controlId, string action)
    {
        _hub.UpdateSetting(device.Record.InstanceId, "binding." + controlId, JsonSerializer.SerializeToElement(new
        {
            action = "headset",
            headset = action,
        }, HubJsonOptions.Indented));
    }

    private void AssignKeyMacro(LiveDevice device, string controlId, int vk, int mods = 0, bool extended = false)
    {
        AssignKey(device, controlId, vk, mods, extended);
        SaveMacros(device, ReplaceMacro(device, new HostMacro
        {
            Id = HostMacros.BindingMacroId(controlId),
            Name = HostMacros.ChordName(vk, mods, key => KeyName(key, extended)),
            Steps = HostMacros.Chord(vk, mods, extended).ToList(),
        }));
    }

    private static void MoveMacroGroup(List<MacroStep> steps, int index, int direction)
    {
        if (index < 0 || index >= steps.Count || direction == 0)
            return;
        var (start, count) = MacroGroup(steps, index);
        if (direction < 0)
        {
            if (start == 0)
                return;
            var (prevStart, prevCount) = MacroGroup(steps, start - 1);
            var block = steps.GetRange(start, count);
            steps.RemoveRange(start, count);
            steps.InsertRange(prevStart, block);
            return;
        }

        var next = start + count;
        if (next >= steps.Count)
            return;
        var (_, nextCount) = MacroGroup(steps, next);
        var moving = steps.GetRange(start, count);
        steps.RemoveRange(start, count);
        steps.InsertRange(start + nextCount, moving);
    }

    private static (int Start, int Count) MacroGroup(List<MacroStep> steps, int index)
    {
        var step = steps[index];
        if (step.Op == "key" && step.Down)
        {
            var end = index + 1;
            while (end < steps.Count && steps[end].Op == "delay")
                end++;
            if (end < steps.Count && steps[end].Op == "key" && !steps[end].Down && steps[end].Vk == step.Vk)
                end++;
            return (index, end - index);
        }

        if (step.Op == "key" && !step.Down)
        {
            for (var i = index - 1; i >= 0; i--)
            {
                if (steps[i].Op == "key" && steps[i].Down && steps[i].Vk == step.Vk)
                    return MacroGroup(steps, i);
            }
        }

        return (index, 1);
    }

    private void ClearBinding(LiveDevice device, string controlId)
    {
        var profile = _hub.ActiveProfile(device);
        if (profile is null || string.IsNullOrWhiteSpace(controlId))
            return;
        var key = profile.Settings.Keys.FirstOrDefault(item =>
            item.Equals("binding." + controlId, StringComparison.OrdinalIgnoreCase));
        if (key is null || !profile.Settings.Remove(key))
            return;
        ProfileLibrary.Save(device.Record.InstanceId, profile);
        device.Record.Dirty = true;
        _hub.Save();
    }

    private void DeleteMacro(LiveDevice device, string macroId)
    {
        var profile = _hub.ActiveProfile(device);
        if (profile is null)
            return;
        var macros = HostMacros.Read(profile).Where(item => item.Id != macroId).ToList();
        profile.Settings[HostMacros.SettingsKey] = JsonSerializer.SerializeToElement(macros, HubJsonOptions.Indented);
        foreach (var target in ProgrammableTargets(device))
        {
            if (HostMacros.AssignedId(profile, target.ControlId) == macroId
                || HostMacros.BindingControlId(macroId) is string control
                    && control.Equals(target.ControlId, StringComparison.OrdinalIgnoreCase))
                profile.Settings.Remove("binding." + target.ControlId);
        }

        ProfileLibrary.Save(device.Record.InstanceId, profile);
        device.Record.Dirty = true;
        _hub.Save();
    }

    private static List<HitTarget> ProgrammableTargets(LiveDevice device) =>
        device.Module.Layout.Views
            .SelectMany(view => view.Targets)
            .Concat(device.Module.Layout.Targets)
            .Where(target => target.Programmable)
            .GroupBy(target => target.ControlId)
            .Select(group => group.First())
            .ToList();

    private static void AppendRecorded(HostMacro macro, MacroStep step, ref DateTime lastEvent)
    {
        if (step.Op == "key" && step.Vk == 0)
            return;
        if (step.Op == "wheel" && step.Ms == 0)
            return;
        var gap = (int)Math.Clamp((DateTime.UtcNow - lastEvent).TotalMilliseconds, 0, 5000);
        if (macro.Steps.Count > 0 && gap > 0)
            macro.Steps.Add(new MacroStep { Op = "delay", Ms = gap });
        macro.Steps.Add(step);
        lastEvent = DateTime.UtcNow;
    }

    private static int VirtualKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.ImeProcessed)
            key = e.ImeProcessedKey;
        return KeyInterop.VirtualKeyFromKey(key);
    }

    private static string KeyName(int vk, bool extended = false)
    {
        if (vk == 0)
            return "Key";
        if (extended && vk == 0x0D)
            return "Num Enter";
        var named = vk switch
        {
            0x2C => "PrtSc",
            0x13 => "Pause",
            0x5D => "Menu",
            0x5F => "Sleep",
            0x91 => "Scroll Lock",
            0x90 => "Num Lock",
            0xE2 => "<>",
            0xAD => "Mute",
            0xAE => "Volume down",
            0xAF => "Volume up",
            0xB0 => "Next track",
            0xB1 => "Previous track",
            0xB2 => "Stop",
            0xB3 => "Play/Pause",
            0xB4 => "Mail",
            0xB5 => "Media select",
            0xB6 => "App 1",
            0xB7 => "App 2",
            0xA6 => "Browser back",
            0xA7 => "Browser forward",
            0xA8 => "Browser refresh",
            0xA9 => "Browser stop",
            0xAA => "Browser search",
            0xAB => "Favorites",
            0xAC => "Browser home",
            _ => "",
        };
        if (named.Length > 0)
            return named;
        var key = KeyInterop.KeyFromVirtualKey(vk);
        return key == Key.None ? "VK " + vk : key.ToString();
    }

    private UIElement NumberSlider(LiveDevice device, SettingField field)
    {
        if (field.Key == "reportRateMs")
            return RatePicker(device);
        var gpuFans = device.Module.IsGpu() && field.Key == "gpuFanDuty";
        var min = field.Min ?? 0;
        var max = field.Max ?? 100;
        if (max <= min)
            max = min + 1;
        var profile = _hub.ActiveProfile(device);
        var current = min;
        if (!field.ProfileScoped)
            current = Math.Clamp(device.Record.PollMilliseconds <= 0 ? 250 : device.Record.PollMilliseconds, min, max);
        else if (MonitorFieldText(device, profile, field.Key) is { } live && int.TryParse(live, out var liveNumber))
            current = Math.Clamp(liveNumber, min, max);
        else if (profile?.Settings.TryGetValue(field.Key, out var element) == true && HubJson.TryInt32(element, out var number))
            current = Math.Clamp(number, min, max);
        else if (int.TryParse(DefaultText(device, field), out var usual))
            current = Math.Clamp(usual, min, max);
        if (gpuFans)
            current = SnapGpuDuty(current);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = current,
            Width = 320,
            TickFrequency = max - min > 1000 ? 100 : 1,
            IsSnapToTickEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var readout = new TextBlock { Text = ((int)slider.Value).ToString(), Width = 64, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        async Task Commit()
        {
            var value = gpuFans ? SnapGpuDuty((int)Math.Round(slider.Value)) : (int)Math.Round(slider.Value);
            if (gpuFans && (int)Math.Round(slider.Value) != value)
                slider.Value = value;
            readout.Text = value.ToString();
            if (!field.ProfileScoped)
            {
                device.Record.PollMilliseconds = value;
                device.NextPollUtc = DateTime.UtcNow;
                _hub.Save();
                ShowApply(ApplyResult.Saved(device.Record.Nickname));
                return;
            }

            _hub.UpdateSetting(device.Record.InstanceId, field.Key, JsonSerializer.SerializeToElement(value));
            if (gpuFans)
                _hub.UpdateSetting(device.Record.InstanceId, "gpuZeroDb", JsonSerializer.SerializeToElement(value <= 0));
            if (device.Module.IsMonitor())
                ShowApply(await _hub.ApplyActiveAsync(device, field.Key));
            else if (field.Key is "dpi" or "sidetone" or "brightness" or "contrast" || gpuFans)
                ShowApply(await _hub.ApplyActiveAsync(device));
            else if (field.Key == "captureVolume")
                ApplyCapture(device);
            else
                ShowApply(ApplyResult.Saved(device.Record.Nickname));
        }

        slider.ValueChanged += (_, _) =>
        {
            if (gpuFans)
            {
                var snapped = SnapGpuDuty((int)Math.Round(slider.Value));
                if (Math.Abs(slider.Value - snapped) > 0.01)
                {
                    slider.Value = snapped;
                    return;
                }
            }

            readout.Text = ((int)Math.Round(slider.Value)).ToString();
        };
        WatchSlider(slider, () => Observe(Commit(), "slider commit"));
        row.Children.Add(slider);
        row.Children.Add(readout);
        return row;
    }

    private UIElement FanCurveEditor(LiveDevice device, SettingField field)
    {
        var profile = _hub.ActiveProfile(device);
        var points = new List<int[]>();
        if (profile?.Settings.TryGetValue(field.Key, out var stored) == true)
        {
            var element = stored.ValueKind == JsonValueKind.String
                ? JsonSerializer.Deserialize<JsonElement>(stored.GetString() ?? "[]")
                : stored;
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 2)
                        points.Add([HubJson.TryInt32(item[0], out var temp) ? temp : 20, HubJson.TryInt32(item[1], out var duty) ? duty : 20]);
                }
            }
        }

        if (points.Count == 0)
        {
            points.AddRange(device.Module.IsGpu()
                ? [[40, 0], [50, 0], [60, 0], [70, 30], [80, 50], [90, 80]]
                : [[30, 20], [40, 25], [50, 40], [55, 55], [60, 75], [70, 100]]);
        }
        while (points.Count < 6)
            points.Add([Math.Min(100, points[^1][0] + 5), points[^1][1]]);
        if (points.Count > 6)
            points = points.Take(6).ToList();

        var box = new StackPanel();
        void Save()
        {
            for (var i = 1; i < points.Count; i++)
            {
                if (points[i][0] <= points[i - 1][0])
                    points[i][0] = Math.Min(100, points[i - 1][0] + 1);
            }
            if (device.Module.IsGpu())
            {
                for (var i = 0; i < points.Count; i++)
                {
                    var duty = SnapGpuDuty(points[i][1]);
                    points[i][1] = points[i][0] >= 70 ? Math.Max(30, duty) : duty;
                }
            }
            _hub.UpdateSetting(device.Record.InstanceId, field.Key, JsonSerializer.SerializeToElement(points.Select(item => new[] { item[0], item[1] }).ToArray()));
            ShowApply(ApplyResult.Saved(device.Record.Nickname));
        }

        for (var i = 0; i < points.Count; i++)
        {
            var index = i;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(new TextBlock { Text = "P" + (i + 1), Width = 28, VerticalAlignment = VerticalAlignment.Center });
            var temp = new Slider { Minimum = 0, Maximum = 100, Value = points[i][0], Width = 140, TickFrequency = 1, IsSnapToTickEnabled = true };
            var duty = new Slider { Minimum = field.Min ?? 20, Maximum = field.Max ?? 100, Value = points[i][1], Width = 140, TickFrequency = 1, IsSnapToTickEnabled = true, Margin = new Thickness(12, 0, 0, 0) };
            var readout = new TextBlock { Width = 90, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Text = points[i][0] + "°C / " + points[i][1] + "%" };
            void Paint() => readout.Text = (int)Math.Round(temp.Value) + "°C / " + (int)Math.Round(duty.Value) + "%";
            temp.ValueChanged += (_, _) => Paint();
            duty.ValueChanged += (_, _) =>
            {
                if (device.Module.IsGpu())
                {
                    var snapped = SnapGpuDuty((int)Math.Round(duty.Value));
                    if ((int)Math.Round(temp.Value) >= 70)
                        snapped = Math.Max(30, snapped);
                    if (Math.Abs(duty.Value - snapped) > 0.01)
                    {
                        duty.Value = snapped;
                        return;
                    }
                }

                Paint();
            };
            WatchSlider(temp, () =>
            {
                points[index][0] = (int)Math.Round(temp.Value);
                Save();
                temp.Value = points[index][0];
            });
            WatchSlider(duty, () => { points[index][1] = (int)Math.Round(duty.Value); Save(); });
            row.Children.Add(temp);
            row.Children.Add(duty);
            row.Children.Add(readout);
            box.Children.Add(row);
        }

        return box;
    }

    private static bool WantsOnboard(string? storage) =>
        storage is not null
        && (storage.Contains("onboard", StringComparison.OrdinalIgnoreCase)
            || storage.Replace(" ", "", StringComparison.Ordinal).Equals("onDevice", StringComparison.OrdinalIgnoreCase));

    private string ControlLabel(LiveDevice device, string controlId) =>
        ModuleParts.Surface(device.Module)?.ControlLabel(controlId) ?? "Unassigned";

    private static Dictionary<string, string> LightMap(ProfileDocument? profile)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (profile is null)
            return map;
        foreach (var pair in profile.Settings)
        {
            if (pair.Value.ValueKind == JsonValueKind.String && pair.Value.GetString() is { } text)
                map[pair.Key] = text;
            else if (pair.Value.ValueKind == JsonValueKind.Number && pair.Value.TryGetInt32(out var number))
                map[pair.Key] = number.ToString();
        }

        return map;
    }

    private async Task PersistLight(LiveDevice device, IReadOnlyDictionary<string, string> settings)
    {
        foreach (var key in new[] { "lightMode", "lightVariant", "lightSpeed", "lightPreset" })
        {
            if (settings.TryGetValue(key, out var value))
                _hub.UpdateSetting(device.Record.InstanceId, key, JsonSerializer.SerializeToElement(value));
        }

        _lampModeSent.Remove(device.Record.InstanceId);
        ShowApply(await _hub.ApplyActiveAsync(device));
    }

    private UIElement LightingEditor(LiveDevice device)
    {
        var surface = ModuleParts.Surface(device.Module);
        if (surface is not { HasLampEditor: true })
            return FlatLighting(device);

        var panel = new StackPanel();
        var swatch = new Border { Height = 36, Width = 360, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 0, 8) };
        var modes = new WrapPanel();
        var options = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        void Rebuild()
        {
            var selected = surface.SelectedMode(LightMap(_hub.ActiveProfile(device)));
            modes.Children.Clear();
            foreach (var item in surface.LightModes(LightMap(_hub.ActiveProfile(device))))
            {
                var id = item.Id;
                var button = new System.Windows.Controls.Button { Content = item.Label };
                if (id == selected)
                    button.BorderBrush = ThemeBrush("Accent");
                button.Click += async (_, _) =>
                {
                    var next = LightMap(_hub.ActiveProfile(device));
                    surface.ChooseMode(next, id);
                    await PersistLight(device, next);
                    Rebuild();
                };
                modes.Children.Add(button);
            }

            FillLightOptions(device, surface, options);
        }

        Rebuild();
        panel.Children.Add(swatch);
        panel.Children.Add(modes);
        panel.Children.Add(options);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) =>
        {
            var settings = LightMap(_hub.ActiveProfile(device));
            var time = Environment.TickCount64 / 1000.0;
            var left = surface.Preview(settings, time, 0);
            var right = surface.Preview(settings, time, 1);
            swatch.Background = new LinearGradientBrush(
                Color.FromRgb(left.R, left.G, left.B),
                Color.FromRgb(right.R, right.G, right.B),
                0);
        };
        _timers.Add(timer);
        timer.Start();
        panel.Children.Add(new TextBlock
        {
            Text = "Each mode shows only its own options. Alternating rapid and off beat use both colors. Fast, medium, and slow change the rate of the modes that move.",
            Foreground = (Brush)FindResource("Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        });
        return panel;
    }

    private void FillLightOptions(LiveDevice device, ModuleSurface surface, StackPanel options)
    {
        options.Children.Clear();
        var settings = LightMap(_hub.ActiveProfile(device));
        foreach (var group in surface.LightOptions(settings))
        {
            var key = group.Key;
            var choices = group.Options.Select(item => (item.Id, item.Label)).ToArray();
            options.Children.Add(ChoiceRow(group.Label, choices, group.Selected, async next =>
            {
                var updated = LightMap(_hub.ActiveProfile(device));
                surface.ChooseOption(updated, key, next);
                await PersistLight(device, updated);
                FillLightOptions(device, surface, options);
            }));
        }

        var profile = _hub.ActiveProfile(device);
        if (surface.ShowsColor(settings))
        {
            options.Children.Add(ChannelSlider(device, "lightR", "Color 1 red", ReadChannel(profile, "lightR", 80)));
            options.Children.Add(ChannelSlider(device, "lightG", "Color 1 green", ReadChannel(profile, "lightG", 160)));
            options.Children.Add(ChannelSlider(device, "lightB", "Color 1 blue", ReadChannel(profile, "lightB", 255)));
        }

        if (surface.ShowsSecondColor(settings))
        {
            options.Children.Add(ChannelSlider(device, "lightR2", "Color 2 red", ReadChannel(profile, "lightR2", 255)));
            options.Children.Add(ChannelSlider(device, "lightG2", "Color 2 green", ReadChannel(profile, "lightG2", 80)));
            options.Children.Add(ChannelSlider(device, "lightB2", "Color 2 blue", ReadChannel(profile, "lightB2", 20)));
        }
    }

    private UIElement ChoiceRow(string label, (string Id, string Label)[] choices, string selected, Func<string, Task> choose)
    {
        var row = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(new TextBlock { Text = label });
        var buttons = new WrapPanel();
        foreach (var item in choices)
        {
            var id = item.Id;
            var button = new System.Windows.Controls.Button { Content = item.Label };
            if (id == selected)
                button.BorderBrush = ThemeBrush("Accent");
            button.Click += async (_, _) =>
            {
                foreach (var child in buttons.Children)
                {
                    if (child is System.Windows.Controls.Button other)
                        other.BorderBrush = ThemeBrush("Line");
                }

                button.BorderBrush = ThemeBrush("Accent");
                await choose(id);
            };
            buttons.Children.Add(button);
        }

        row.Children.Add(buttons);
        return row;
    }

    private UIElement FlatLighting(LiveDevice device)
    {
        var profile = _hub.ActiveProfile(device);
        var preset = profile?.Settings.TryGetValue("lightPreset", out var stored) == true ? stored.GetString() ?? "static" : "static";
        var panel = new StackPanel();
        var buttons = new WrapPanel();
        foreach (var item in new[] { ("off", "Off"), ("static", "Static"), ("pulse", "Pulse"), ("breath", "Breath"), ("blink", "Blink"), ("wave", "Wave"), ("cycle", "Full RGB cycle"), ("shift", "Color shift") })
        {
            var id = item.Item1;
            var button = new System.Windows.Controls.Button { Content = item.Item2 };
            if (id == preset)
                button.BorderBrush = ThemeBrush("Accent");
            button.Click += async (_, _) =>
            {
                foreach (var child in buttons.Children)
                {
                    if (child is System.Windows.Controls.Button other)
                        other.BorderBrush = ThemeBrush("Line");
                }

                button.BorderBrush = ThemeBrush("Accent");
                _hub.UpdateSetting(device.Record.InstanceId, "lightPreset", JsonSerializer.SerializeToElement(id));
                var result = await _hub.ApplyActiveAsync(device);
                if (!result.Failed)
                    result = ApplyResult.Saved(device.Record.Nickname) with { Text = "Saved the preview. The device indicator was not changed." };
                ShowApply(result);
            };
            buttons.Children.Add(button);
        }

        panel.Children.Add(buttons);
        panel.Children.Add(new TextBlock { Text = "This device's indicator is not sent an effect until its layout is confirmed.", Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 4, 0, 0) });
        return panel;
    }

    private UIElement ChannelSlider(LiveDevice device, string key, string label, int value)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        row.Children.Add(new TextBlock { Text = label, Width = 60, VerticalAlignment = VerticalAlignment.Center });
        var slider = new Slider { Minimum = 0, Maximum = 255, Value = value, Width = 240, VerticalAlignment = VerticalAlignment.Center };
        async Task Commit()
        {
            _hub.UpdateSetting(device.Record.InstanceId, key, JsonSerializer.SerializeToElement((int)Math.Round(slider.Value)));
            if (device.Module.Caps().SoftwareLamps)
                ShowApply(await _hub.ApplyActiveAsync(device));
            else
                ShowApply(ApplyResult.Saved(device.Record.Nickname));
        }

        WatchSlider(slider, () => Observe(Commit(), "light color"));
        row.Children.Add(slider);
        return row;
    }

    private void EnsureLampPlayer()
    {
        if (_lampTimer is not null)
            return;
        _lampTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _lampTimer.Tick += (_, _) => Observe(SendLampFrames(), "headset lamps");
        _lampTimer.Start();
    }

    private async Task SendLampFrames()
    {
        if (_lampBusy)
            return;
        _lampBusy = true;
        try
        {
            var time = Environment.TickCount64 / 1000.0;
            foreach (var device in _hub.Devices.Where(item => item.Module.Caps().SoftwareLamps && item.ModuleActive && item.Snapshot.Connected))
            {
                var surface = ModuleParts.Surface(device.Module);
                if (surface is null)
                    continue;
                var settings = LightMap(_hub.ActiveProfile(device));
                if (!surface.ShouldAnimate(settings))
                    continue;
                var now = Environment.TickCount64;
                if (_lampSentAt.TryGetValue(device.Record.InstanceId, out var sent) && now - sent < 32)
                    continue;
                _lampSentAt[device.Record.InstanceId] = now;
                var frames = surface.LampReports(settings, time, _lampModeSent.Add(device.Record.InstanceId));
                if (frames.Count == 0)
                    continue;
                if (!await _hub.WriteOutputsAsync(device, frames.ToList()))
                    _lampModeSent.Remove(device.Record.InstanceId);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Headset lamp frame was not sent.");
        }
        finally
        {
            _lampBusy = false;
        }
    }

    private static System.Windows.Controls.Button Button(string label, Func<Task> action)
    {
        var button = new System.Windows.Controls.Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left };
        button.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception ex) { System.Windows.MessageBox.Show(ex.Message, "DeviceHub"); }
        };
        return button;
    }

    private void BuildTray()
    {
        foreach (var icon in _icons)
        {
            icon.Visible = false;
            var drawn = icon.Icon;
            icon.Icon = null;
            drawn?.Dispose();
            icon.Dispose();
        }
        _icons.Clear();
        _trayPicture = TrayPicture();
        if (_hub.Settings.Tray.Mode == "Off" && !_hub.Devices.Any(item => item.Record.ShowTrayIcon) && _trayPreviewInstance is null
            && !_hub.Settings.General.CloseToTray && !_hub.Settings.General.MinimizeToTray)
            return;
        var devices = TrayIconDevices();
        if (_hub.Settings.Tray.Mode == "PerDevice" && devices.Count > 0)
        {
            foreach (var device in devices)
                _icons.Add(MakeIcon(device.Record.Nickname, device));
            return;
        }

        _icons.Add(MakeIcon("DeviceHub", devices.Count == 1 ? devices[0] : null));
    }

    private Forms.NotifyIcon MakeIcon(string text, LiveDevice? device)
    {
        var icon = new Forms.NotifyIcon
        {
            Icon = IconFor(device),
            Visible = true,
            Text = TrimTip(Tip(device, text)),
            Tag = device?.Record.InstanceId,
        };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Right)
            {
                Dispatcher.BeginInvoke(() => ShowTrayMenu(icon, device));
                return;
            }
            if (e.Button != Forms.MouseButtons.Left)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                RevealWindow();
                if (device is not null)
                {
                    _selectedInstance = device.Record.InstanceId;
                    ShowDevices();
                }
            });
        };
        return icon;
    }

    private void ShowTrayMenu(Forms.NotifyIcon icon, LiveDevice? device)
    {
        try
        {
            CloseTrayMenu();
            var screen = TrayMenuPoint(icon);
            var dip = PhysicalToDip(screen.X, screen.Y);
            var host = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = true,
                Topmost = true,
                Width = 1,
                Height = 1,
                Left = dip.X,
                Top = dip.Y,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            _trayMenuHost = host;
            var anchor = new System.Windows.Controls.Border { Width = 1, Height = 1, Background = Brushes.Transparent };
            host.Content = anchor;
            var menu = TrayMenu();
            _trayMenu = menu;
            menu.Placement = PlacementMode.Top;
            menu.PlacementTarget = anchor;
            menu.Closed += (_, _) => CloseTrayMenu();
            host.Show();
            var hwnd = new WindowInteropHelper(host).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetForegroundWindow(hwnd);
                PostMessage(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            }

            menu.IsOpen = true;
        }
        catch (Exception ex)
        {
            CloseTrayMenu();
            Serilog.Log.Error(ex, "tray menu failed");
        }
    }

    private void CloseTrayMenu()
    {
        var menu = _trayMenu;
        var host = _trayMenuHost;
        _trayMenu = null;
        _trayMenuHost = null;
        if (menu is not null)
            menu.IsOpen = false;
        if (host is not null)
        {
            try { host.Close(); }
            catch { /* host may already be closing */ }
        }
    }

    private static System.Drawing.Point TrayMenuPoint(Forms.NotifyIcon icon)
    {
        if (TryNotifyIconRect(icon, out var rect) && rect.Right > rect.Left)
            return new System.Drawing.Point((rect.Left + rect.Right) / 2, rect.Top);
        if (GetCursorPos(out var cursor))
            return new System.Drawing.Point(cursor.X, cursor.Y);
        return Forms.Control.MousePosition;
    }

    private static Point PhysicalToDip(int x, int y)
    {
        var point = new NativePoint { X = x, Y = y };
        var monitor = MonitorFromPoint(point, 2);
        if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var dpiX, out var dpiY) == 0 && dpiX > 0 && dpiY > 0)
            return new Point(x * 96.0 / dpiX, y * 96.0 / dpiY);
        return new Point(x, y);
    }

    private static bool TryNotifyIconRect(Forms.NotifyIcon icon, out NativeRect rect)
    {
        rect = default;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(Forms.NotifyIcon);
        var window = type.GetField("window", flags)?.GetValue(icon)
            ?? type.GetField("_window", flags)?.GetValue(icon);
        var id = type.GetField("id", flags)?.GetValue(icon)
            ?? type.GetField("_id", flags)?.GetValue(icon);
        if (window is null || id is null)
            return false;

        var hwnd = window is Forms.NativeWindow native
            ? native.Handle
            : window.GetType().GetProperty("Handle")?.GetValue(window) is IntPtr handle ? handle : IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return false;

        var identifier = new NotifyIconIdentifier
        {
            CbSize = Marshal.SizeOf<NotifyIconIdentifier>(),
            Hwnd = hwnd,
            Uid = Convert.ToUInt32(id),
        };
        return Shell_NotifyIconGetRect(ref identifier, out rect) == 0;
    }

    private ContextMenu TrayMenu()
    {
        var menu = new ContextMenu
        {
            Background = ThemeBrush("Card"),
            Foreground = ThemeBrush("Ink"),
            BorderBrush = ThemeBrush("Line"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
        };
        menu.Items.Add(TrayItem("Open DeviceHub", OpenDeviceHub));

        var devices = _hub.DevicesForSelector()
            .Where(item => !_hub.IsHidden(item) && !_hub.IsSelectorHidden(item.Record.InstanceId))
            .ToList();
        if (devices.Count > 0)
            menu.Items.Add(new Separator());
        foreach (var item in devices)
            menu.Items.Add(TrayDeviceItem(item));

        var vendors = _hub.Conflicts
            .Select(item => item.Product)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (vendors.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var product in vendors)
                menu.Items.Add(new MenuItem { Header = product + " is running", IsEnabled = false });
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(TrayItem("Exit", () =>
        {
            _allowClose = true;
            Close();
        }));
        return menu;
    }

    private MenuItem TrayDeviceItem(LiveDevice device)
    {
        var instanceId = device.Record.InstanceId;
        var root = new MenuItem { Header = SelectorName(device) };
        root.Items.Add(TrayItem(TrayDeviceStatus(device), () => OpenDeviceSettings(instanceId)));
        var profiles = _hub.Profiles(instanceId).ToList();
        if (profiles.Count > 0)
            root.Items.Add(new Separator());
        foreach (var profile in profiles)
        {
            var profileId = profile.Id;
            var entry = new MenuItem
            {
                Header = profile.Name,
                IsChecked = profile.Id == device.Record.ActiveProfileId,
            };
            entry.Click += async (_, _) =>
            {
                var result = await _hub.SwitchProfileAsync(instanceId, profileId);
                if (IsVisible)
                    ShowApply(result);
            };
            root.Items.Add(entry);
        }

        return root;
    }

    private static string TrayDeviceStatus(LiveDevice device)
    {
        var link = string.IsNullOrWhiteSpace(device.Snapshot.Link)
            ? (device.Snapshot.Connected ? "Connected" : "Disconnected")
            : TitleCase(device.Snapshot.Link);
        if (device.Snapshot.BatteryPercent is int percent)
        {
            var charge = string.IsNullOrWhiteSpace(device.Snapshot.BatteryStatus) ? "" : " " + device.Snapshot.BatteryStatus;
            return link + " · " + percent + "%" + charge + BatteryHoursLine(device);
        }

        return link;
    }

    private void OpenDeviceHub()
    {
        RevealWindow();
        ShowDevices();
    }

    private void OpenDeviceSettings(string instanceId)
    {
        _selectedInstance = instanceId;
        RevealWindow();
        ShowDevices();
    }

    private static MenuItem TrayItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private static string Tip(LiveDevice? device, string fallback)
    {
        if (device is null)
            return fallback;
        var battery = device.Snapshot.BatteryPercent is int percent
            ? $"{percent}% {device.Snapshot.BatteryStatus}{BatteryHoursLine(device)}"
            : device.Snapshot.Link;
        return device.Record.Nickname + " " + battery;
    }

    private string TrayPicture()
    {
        var devices = TrayIconDevices();
        var body = string.Join(";", devices.Select(item =>
            item.Record.InstanceId + ":" + item.Snapshot.BatteryPercent + ":" + item.Snapshot.BatteryStatus));
        return _hub.Settings.Tray.Mode + "|" + _hub.Settings.Tray.BatteryStyle + "|" + _hub.Settings.Tray.BatteryHorizontal
            + "|" + (_trayPreviewInstance ?? "") + "|" + body;
    }

    private void UpdateTray()
    {
        var picture = TrayPicture();
        if (!TrayShapeMatches())
            BuildTray();
        if (_icons.Count == 0)
            return;
        var shown = TrayIconDevices();
        var combined = string.Join(" | ", shown.Select(item =>
        {
            var battery = item.Snapshot.BatteryPercent is int percent ? percent + "%" : item.Snapshot.Link;
            return item.Record.Nickname + " " + battery + BatteryHoursLine(item);
        }));
        var redraw = picture != _trayPicture;
        foreach (var icon in _icons)
        {
            var id = icon.Tag as string;
            var device = id is null ? null : _hub.Devices.FirstOrDefault(item => item.Record.InstanceId == id);
            if (redraw)
                AssignIcon(icon, IconFor(device));
            var text = TrimTip(device is null
                ? (combined.Length > 0 ? combined : "DeviceHub") + (_hub.Conflicts.Count > 0 ? " vendor software" : "")
                : Tip(device, device.Record.Nickname));
            if (!string.Equals(icon.Text, text, StringComparison.Ordinal))
                icon.Text = text;
            icon.ContextMenuStrip = null;
        }

        if (redraw)
            _trayPicture = picture;
    }

    private bool TrayShapeMatches()
    {
        if (_hub.Settings.Tray.Mode == "Off" && !_hub.Devices.Any(item => item.Record.ShowTrayIcon) && _trayPreviewInstance is null
            && !_hub.Settings.General.CloseToTray && !_hub.Settings.General.MinimizeToTray)
            return _icons.Count == 0;
        var devices = TrayIconDevices();
        var expected = _hub.Settings.Tray.Mode == "PerDevice" && devices.Count > 0
            ? devices.Select(item => (string?)item.Record.InstanceId).ToList()
            : [devices.Count == 1 ? devices[0].Record.InstanceId : null];
        if (_icons.Count != expected.Count)
            return false;
        for (var index = 0; index < expected.Count; index++)
        {
            if (!string.Equals(_icons[index].Tag as string, expected[index], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private IEnumerable<LiveDevice> BatteryDevices() =>
        _hub.Devices.Where(item => item.Module.HasBattery && item.Snapshot.BatteryPercent is not null)
            .OrderBy(item => item.Record.Nickname, StringComparer.OrdinalIgnoreCase);

    private List<LiveDevice> TrayIconDevices()
    {
        if (!string.IsNullOrWhiteSpace(_trayPreviewInstance))
        {
            var preview = _hub.Find(_trayPreviewInstance);
            return preview is null ? [] : [preview];
        }

        return _hub.Devices
            .Where(item => item.Module.HasBattery && item.Record.ShowTrayIcon && item.Snapshot.BatteryPercent is not null)
            .OrderBy(item => item.Record.Nickname, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
    }

    private System.Drawing.Icon IconFor(LiveDevice? device)
    {
        var style = _hub.Settings.Tray.BatteryStyle;
        var horizontal = _hub.Settings.Tray.BatteryHorizontal;
        if (device is not null && device.Snapshot.BatteryPercent is not null)
            return TrayIcons.Draw([CellFor(device)], style, horizontal);
        return TrayIcons.Draw(TrayIconDevices().Select(CellFor).ToList(), style, horizontal);
    }

    private static TrayIcons.Cell CellFor(LiveDevice device)
    {
        var status = device.Snapshot.BatteryStatus ?? "";
        var charging = status.Equals("charging", StringComparison.OrdinalIgnoreCase)
            || status.Equals("full", StringComparison.OrdinalIgnoreCase);
        return new TrayIcons.Cell(device.Snapshot.BatteryPercent, charging);
    }

    private static void AssignIcon(Forms.NotifyIcon target, System.Drawing.Icon next)
    {
        var previous = target.Icon;
        target.Icon = next;
        previous?.Dispose();
    }

    private static string TrimTip(string text) => text.Length <= 63 ? text : text[..63];

    private TextBox HotkeyBox(string current, Action<string> changed)
    {
        var box = new TextBox { Text = current, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Back || e.Key == Key.Delete)
            {
                box.Text = "";
                changed("");
                e.Handled = true;
                return;
            }

            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
                return;
            var parts = new List<string>();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                parts.Add("Ctrl");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
                parts.Add("Alt");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                parts.Add("Shift");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows))
                parts.Add("Win");
            parts.Add(key.ToString());
            box.Text = string.Join("+", parts);
            changed(box.Text);
            e.Handled = true;
        };
        return box;
    }

    private void RefreshHotkeys()
    {
        if (_source is null)
            return;
        foreach (var id in _hotkeys.Keys)
            UnregisterHotKey(_source.Handle, id);
        _hotkeys.Clear();
        var next = 1;
        Bind(ref next, _hub.Settings.General.PauseHotkey, () =>
        {
            _hub.Settings.General.Paused = !_hub.Settings.General.Paused;
            _hub.Save();
            Dispatcher.Invoke(Refresh);
        });
        foreach (var device in _hub.Devices)
        {
            foreach (var profile in _hub.Profiles(device.Record.InstanceId))
            {
                var instanceId = device.Record.InstanceId;
                var profileId = profile.Id;
                Bind(ref next, profile.Hotkey, () => Observe(Dispatcher.InvokeAsync(async () => ShowApply(await _hub.SwitchProfileAsync(instanceId, profileId))).Task.Unwrap(), "profile hotkey"));
            }
        }

        foreach (var scene in _hub.Settings.General.Scenes)
            scene.Hotkey = "";
    }

    private void Bind(ref int id, string gesture, Action action)
    {
        if (_source is null || !TryParseGesture(gesture, out var mods, out var vk))
            return;
        if (!RegisterHotKey(_source.Handle, id, mods, vk))
            return;
        _hotkeys[id] = action;
        id++;
    }

    private static bool TryParseGesture(string gesture, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(gesture))
            return false;
        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;
        foreach (var part in parts[..^1])
        {
            modifiers |= part.ToLowerInvariant() switch
            {
                "ctrl" or "control" => 2u,
                "alt" => 1u,
                "shift" => 4u,
                "win" => 8u,
                _ => 0u,
            };
        }

        if (!Enum.TryParse<Key>(parts[^1], true, out var key))
            return false;
        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        return virtualKey != 0;
    }

    private void PlayPrompts()
    {
        foreach (var device in _hub.Devices.Where(item => item.Module.IsHeadset()))
        {
            var profile = _hub.ActiveProfile(device);
            if (profile?.Settings.TryGetValue("prompts", out var enabled) != true || enabled.ValueKind != JsonValueKind.True)
                continue;
            var mic = device.Snapshot.Values.TryGetValue("micUp", out var micValue) ? micValue : "";
            var muted = profile.Settings.TryGetValue("muted", out var mutedValue) && mutedValue.ValueKind == JsonValueKind.True ? "muted" : "open";
            var promptEvent = device.Snapshot.Values.TryGetValue("promptEvent", out var eventValue) ? eventValue : "";
            var surround = SurroundChoice(profile);
            var signature = device.Snapshot.Link + "|" + device.Snapshot.BatteryStatus + "|" + mic + "|" + surround + "|" + muted + "|" + promptEvent;
            if (_heard.TryGetValue(device.Record.InstanceId, out var previous) && previous == signature)
                continue;
            var first = !_heard.ContainsKey(device.Record.InstanceId);
            _heard[device.Record.InstanceId] = signature;
            if (first || _hub.Settings.General.Paused)
                continue;
            if (!string.IsNullOrWhiteSpace(promptEvent))
                device.Snapshot.Values["promptEvent"] = "";
            var prompt = HeadsetPrompt(previous, signature);
            if (prompt.Wav == "LinkEstablished.wav" && DateTime.UtcNow < device.QuietLinkPromptUntilUtc)
                continue;
            if (prompt.Wav is null && string.IsNullOrWhiteSpace(prompt.Line))
                continue;
            var volume = PromptVolume(profile);
            var custom = prompt.Id is null ? null : PromptFile(profile, prompt.Id);
            if (custom is not null && PlayCue(custom, volume))
                continue;
            var folder = ModuleParts.Surface(device.Module)?.PromptFolder;
            var cue = prompt.Wav is null || folder is null ? null : System.IO.Path.Combine(folder, prompt.Wav);
            if (cue is not null && File.Exists(cue) && PlayCue(cue, volume))
                continue;
            if (!string.IsNullOrWhiteSpace(prompt.Line))
            {
                StopCue();
                Voice.Say(prompt.Line, volume);
            }
        }

        foreach (var device in _hub.Devices.Where(item => item.Module.Caps().HostEnergy))
        {
            var profile = _hub.ActiveProfile(device);
            if (profile?.Settings.TryGetValue("prompts", out var enabled) != true || enabled.ValueKind != JsonValueKind.True)
                continue;
            var signature = device.Snapshot.BatteryStatus + "|" + device.Snapshot.BatteryPercent;
            if (_heard.TryGetValue(device.Record.InstanceId, out var previous) && previous == signature)
                continue;
            var first = !_heard.ContainsKey(device.Record.InstanceId);
            _heard[device.Record.InstanceId] = signature;
            if (first || _hub.Settings.General.Paused)
                continue;
            var line = device.Snapshot.BatteryStatus switch
            {
                "low" or "critical" => "Mouse battery low",
                "charging" => "Mouse charging",
                "full" => "Mouse charged",
                _ => null,
            };
            if (line is not null)
            {
                StopCue();
                Voice.Say(line, PromptVolume(profile));
            }
        }
    }

    private static byte[]? _cueBuffer;

    private static bool PlayCue(string path, int volume)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 8)
                return false;
            var wav = bytes.Length > 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                ? bytes
                : WrapPcm(bytes, volume);
            StopCue();
            _cueBuffer = wav;
            return PlaySoundMemory(_cueBuffer, IntPtr.Zero, 0x0007);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Prompt file was not played.");
            return false;
        }
    }

    private static void StopCue()
    {
        PlaySoundStop(IntPtr.Zero, IntPtr.Zero, 0x40);
        Voice.Stop();
    }

    private static byte[] WrapPcm(byte[] pcm, int volume)
    {
        var length = pcm.Length - (pcm.Length % 4);
        var scale = Math.Clamp(volume, 0, 100) / 100.0;
        var data = new byte[length];
        for (var i = 0; i + 1 < length; i += 2)
        {
            var sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            sample = (short)Math.Clamp((int)Math.Round(sample * scale), short.MinValue, short.MaxValue);
            data[i] = (byte)sample;
            data[i + 1] = (byte)(sample >> 8);
        }

        const int rate = 44100;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + data.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(rate);
        writer.Write(rate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(data.Length);
        writer.Write(data);
        return stream.ToArray();
    }

    private readonly record struct PromptCue(string? Id, string? Wav, string? Line);

    private static PromptCue HeadsetPrompt(string? previous, string current)
    {
        var parts = current.Split('|');
        var link = parts.ElementAtOrDefault(0) ?? "";
        var battery = parts.ElementAtOrDefault(1) ?? "";
        var muted = parts.ElementAtOrDefault(4) ?? "";
        var promptEvent = parts.ElementAtOrDefault(5) ?? "";
        var before = (previous ?? "").Split('|');
        if (promptEvent == "shutdown")
            return new("shutdown", "AutoShutdown.wav", "Shutting down");
        if (promptEvent == "surround-on")
            return new("surround-on", "SurroundOn.wav", "Surround on");
        if (promptEvent == "surround-off")
            return new("surround-off", "SurroundOff.wav", "Stereo");
        if (muted is "muted" or "open" && muted != before.ElementAtOrDefault(4))
            return muted == "muted"
                ? new("mic-off", "MicOff.wav", "Microphone muted")
                : new("mic-on", "MicOn.wav", "Microphone open");
        if (battery == "critical" && before.ElementAtOrDefault(1) != battery)
            return new("battery-critical", "BatteryCritical.wav", "Headset battery critical");
        if (battery == "low" && before.ElementAtOrDefault(1) != battery)
            return new("battery-low", "BatteryLow.wav", "Headset battery low");
        if (battery == "charging" && before.ElementAtOrDefault(1) != "charging")
            return new("charging", "BatteryCharging.wav", "Headset charging");
        if (battery == "full" && before.ElementAtOrDefault(1) != "full")
            return new("charged", "ChargeCompleted.wav", "Headset charged");
        if (link.Contains("lost", StringComparison.OrdinalIgnoreCase) || link.Contains("disconnected", StringComparison.OrdinalIgnoreCase))
            return new("disconnected", null, "Headset disconnected");
        if (link is "connected" or "wired" && before.ElementAtOrDefault(0) is "lost" or "disconnected" or "searching" or "starting")
            return new("connected", "LinkEstablished.wav", "Headset connected");
        return new(null, null, null);
    }

    private static string? PromptFile(ProfileDocument profile, string id)
    {
        if (profile.Settings.TryGetValue("promptFile." + id, out var element) && element.GetString() is { Length: > 0 } path && File.Exists(path))
            return path;
        return null;
    }

    private static readonly (string Id, string Label)[] VoiceLines =
    [
        ("battery-critical", "Battery critical"),
        ("battery-low", "Battery low"),
        ("charging", "Charging"),
        ("charged", "Charged"),
        ("mic-off", "Microphone muted"),
        ("mic-on", "Microphone open"),
        ("surround-on", "Surround on"),
        ("surround-off", "Stereo"),
        ("shutdown", "Shutting down"),
        ("disconnected", "Disconnected"),
        ("connected", "Link established"),
    ];

    private void EditVoiceLines(LiveDevice device)
    {
        var profile = _hub.ActiveProfile(device);
        if (profile is null)
            return;
        var dialog = new Window
        {
            Title = "Voice lines",
            Width = 640,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = ThemeBrush("Bg"),
            Foreground = ThemeBrush("Ink"),
        };
        var grid = new Grid { Margin = new Thickness(16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var i = 0; i <= VoiceLines.Length; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var headLine = new TextBlock { Text = "Line", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 8) };
        var headFile = new TextBlock { Text = "Wav file", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 8) };
        Grid.SetColumn(headFile, 1);
        grid.Children.Add(headLine);
        grid.Children.Add(headFile);
        for (var i = 0; i < VoiceLines.Length; i++)
        {
            var line = VoiceLines[i];
            var row = i + 1;
            var label = new TextBlock { Text = line.Label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 8, 4) };
            var box = new TextBox
            {
                Text = profile.Settings.TryGetValue("promptFile." + line.Id, out var stored) ? stored.GetString() ?? "" : "",
                Margin = new Thickness(0, 4, 8, 4),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var browse = new System.Windows.Controls.Button { Content = "…", Width = 36, Margin = new Thickness(0, 4, 0, 4) };
            var id = line.Id;
            browse.Click += (_, _) =>
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Wav audio|*.wav|All files|*.*" };
                if (picker.ShowDialog(dialog) == true)
                    box.Text = picker.FileName;
            };
            box.LostFocus += (_, _) =>
            {
                _hub.UpdateSetting(device.Record.InstanceId, "promptFile." + id, JsonSerializer.SerializeToElement((box.Text ?? "").Trim()));
            };
            Grid.SetRow(label, row);
            Grid.SetRow(box, row);
            Grid.SetColumn(box, 1);
            Grid.SetRow(browse, row);
            Grid.SetColumn(browse, 2);
            grid.Children.Add(label);
            grid.Children.Add(box);
            grid.Children.Add(browse);
        }

        dialog.Content = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden };
        dialog.ShowDialog();
    }

    private void ShowBalloon(string text)
    {
        if (_icons.Count == 0)
            BuildTray();
        if (_icons.Count > 0)
            _icons[0].ShowBalloonTip(4000, "DeviceHub", text, Forms.ToolTipIcon.Info);
    }

    private void RegisterInput()
    {
        if (_source is null)
            return;
        var devices = new RawInputDevice[3];
        devices[0] = new RawInputDevice { UsagePage = 0x01, Usage = 0x06, Flags = 0x00000100, Target = _source.Handle };
        devices[1] = new RawInputDevice { UsagePage = 0x0C, Usage = 0x01, Flags = 0x00000100, Target = _source.Handle };
        devices[2] = new RawInputDevice { UsagePage = 0x01, Usage = 0x02, Flags = 0x00000100, Target = _source.Handle };
        if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RawInputDevice>()))
            Serilog.Log.Warning("RawInput register failed Win32 {Error}", Marshal.GetLastWin32Error());
        _keyboardProc = LowLevelKeyboard;
        _keyboardHook = SetWindowsHookEx(13, _keyboardProc, GetModuleHandle(null), 0);
        try
        {
            _mouseProc = LowLevelMouse;
            _mouseHook = SetWindowsHookExMouse(14, _mouseProc, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero)
                Serilog.Log.Warning("Mouse hook failed Win32 {Error}", Marshal.GetLastWin32Error());
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Mouse hook was not installed.");
        }
    }

    private IntPtr LowLevelKeyboard(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && _hub.CaptureActive)
            {
                var info = Marshal.PtrToStructure<KbdLlHook>(lParam);
                if ((info.Flags & 0x12) != 0)
                    return CallNextHookEx(_keyboardHook, code, wParam, lParam);
                var down = (info.Flags & 0x80) == 0;
                var extended = (info.Flags & 0x01) != 0 && info.VkCode == 0x0D;
                var token = info.VkCode | (extended ? 0x10000 : 0);
                if (down)
                {
                    if (!_recordHeld.Add(token))
                        return (IntPtr)1;
                }
                else
                    _recordHeld.Remove(token);
                var capture = _recordKey;
                if (capture is not null)
                {
                    var vk = info.VkCode;
                    Dispatcher.BeginInvoke(() => capture(vk, down, extended));
                }

                return (IntPtr)1;
            }

            if (code >= 0 && !_hub.Settings.General.Paused
                && _hub.Devices.Any(item => item.Module.Caps().ClaimsKeyboardHook))
            {
                var info = Marshal.PtrToStructure<KbdLlHook>(lParam);
                if ((info.Flags & 0x10) != 0)
                    return CallNextHookEx(_keyboardHook, code, wParam, lParam);
                var down = wParam == (IntPtr)0x0100 || wParam == (IntPtr)0x0104;
                var up = wParam == (IntPtr)0x0101 || wParam == (IntPtr)0x0105;
                if (down && TryPlayKeyboardBinding(info.VkCode))
                    return (IntPtr)1;
                if (up)
                    TryStopKeyboardHold(info.VkCode);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Keyboard hook did not handle a key.");
        }

        return CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }

    private IntPtr LowLevelMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && _hub.CaptureActive && (_recordMouse is not null || _recordWheel is not null))
            {
                var info = Marshal.PtrToStructure<MsLlHook>(lParam);
                if ((info.Flags & 0x03) != 0)
                    return CallNextHookEx(_mouseHook, code, wParam, lParam);
                GetCursorPos(out var cursor);
                var overEditor = PointerOverRecorder(cursor.X, cursor.Y);
                var message = (int)wParam;
                var button = message switch
                {
                    0x0201 or 0x0202 => "left",
                    0x0204 or 0x0205 => "right",
                    0x0207 or 0x0208 => "middle",
                    0x020B or 0x020C => (info.MouseData >> 16) == 2 ? "forward" : "back",
                    _ => null,
                };
                if (button is not null)
                {
                    var down = message is 0x0201 or 0x0204 or 0x0207 or 0x020B;
                    // Clicks on the editor stay clicks. A release is still recorded when the
                    // press happened outside, so the macro does not leave that button down.
                    if (overEditor && (down || !_recordButtons.Contains(button)))
                        return CallNextHookEx(_mouseHook, code, wParam, lParam);
                    if (down)
                        _recordButtons.Add(button);
                    else
                        _recordButtons.Remove(button);
                    var capture = _recordMouse;
                    var name = button;
                    if (capture is not null)
                        Dispatcher.BeginInvoke(() => capture(name, down));
                    return (IntPtr)1;
                }

                if (overEditor)
                    return CallNextHookEx(_mouseHook, code, wParam, lParam);

                if (message is 0x0203 or 0x0206 or 0x0209 or 0x020D)
                    return (IntPtr)1;

                if (message is 0x020A or 0x020E)
                {
                    var delta = (short)(info.MouseData >> 16);
                    var notches = delta / 120;
                    if (notches == 0)
                        notches = delta > 0 ? 1 : -1;
                    var horizontal = message == 0x020E;
                    var capture = _recordWheel;
                    if (capture is not null)
                        Dispatcher.BeginInvoke(() => capture(notches, horizontal));
                    return (IntPtr)1;
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Mouse hook did not record a button.");
        }

        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private bool PointerOverRecorder(int x, int y)
    {
        if (_recordHwnd == IntPtr.Zero || !GetWindowRect(_recordHwnd, out var rect))
            return true;
        return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    private bool TryPlayKeyboardBinding(int vk)
    {
        var ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
        var alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
        var shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
        foreach (var device in _hub.Devices.Where(item => item.ModuleActive && item.Present && item.Module.Caps().ClaimsKeyboardHook))
        {
            var profile = _hub.ActiveProfile(device);
            if (profile is null)
                continue;
            var controlId = "key-" + vk.ToString("X2");
            if (!HostMacros.HasAssignment(profile, controlId))
                continue;
            if (HostMacros.AssignedId(profile, controlId) is not null
                && !HostMacros.ModsMatch(HostMacros.AssignedMods(profile, controlId), ctrl, alt, shift))
                continue;
            var steps = HostMacros.StepsForControl(profile, controlId);
            if (steps.Count == 0)
                continue;
            if (_macroPlaying && HostMacros.RepeatForControl(profile, controlId) != HostMacros.RepeatToggle)
                continue;
            PlayAssigned(device, controlId, steps);
            return true;
        }

        return false;
    }

    private void TryStopKeyboardHold(int vk)
    {
        var controlId = "key-" + vk.ToString("X2");
        foreach (var device in _hub.Devices.Where(item => item.ModuleActive && item.Present && item.Module.Caps().ClaimsKeyboardHook))
        {
            if (HostMacros.RepeatForControl(_hub.ActiveProfile(device), controlId) == HostMacros.RepeatHold)
                StopControlRepeat(device, controlId);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x00FF)
            HandleRawInput(lParam);
        if (msg == 0x0312 && _hotkeys.TryGetValue(wParam.ToInt32(), out var action))
        {
            action();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void HandleRawInput(IntPtr handle)
    {
        if (_hub.Settings.General.Paused || _hub.CaptureActive)
            return;
        var size = 0;
        GetRawInputData(handle, 0x10000003, IntPtr.Zero, ref size, Marshal.SizeOf<RawInputHeader>());
        if (size <= 0)
            return;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetRawInputData(handle, 0x10000003, buffer, ref size, Marshal.SizeOf<RawInputHeader>()) < 0)
                return;
            var header = Marshal.PtrToStructure<RawInputHeader>(buffer);
            if (header.Type == 0)
            {
                // RAWMOUSE.usButtonFlags sits 4 bytes in; 0x0400 = vertical wheel.
                // Injected input (DeviceHub's own SendWheel) has no device handle.
                var buttonFlags = (ushort)Marshal.ReadInt16(buffer + Marshal.SizeOf<RawInputHeader>() + 4);
                if ((buttonFlags & 0x0400) != 0 && header.Device != IntPtr.Zero
                    && DevicePath(header.Device).Contains("VID_046D", StringComparison.OrdinalIgnoreCase))
                    HubRuntime.NoteHardwareWheel(Marshal.ReadInt16(buffer + Marshal.SizeOf<RawInputHeader>() + 6));
                return;
            }
            var path = DevicePath(header.Device);
            if (header.Type == 2)
            {
                DispatchDeviceInput(path, buffer + Marshal.SizeOf<RawInputHeader>());
                return;
            }
            var keyboard = Marshal.PtrToStructure<RawKeyboard>(buffer + Marshal.SizeOf<RawInputHeader>());
            var down = (keyboard.Flags & 1) == 0;
            if (OwnsDeviceInput(path))
            {
                NoteMediaKey(path, keyboard.VKey, down);
                return;
            }
            if (down)
                _heldKeys.Add(keyboard.VKey);
            else
                _heldKeys.Remove(keyboard.VKey);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Raw input was not read.");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int PromptVolume(ProfileDocument profile) => 100;

    private byte _mediaButtons;

    private bool OwnsDeviceInput(string path) =>
        _hub.Modules.Any(module => ModuleParts.Surface(module)?.OwnsInputPath(path) == true);

    private void DispatchDeviceInput(string path, IntPtr rawHid)
    {
        var size = Marshal.ReadInt32(rawHid);
        var count = Marshal.ReadInt32(rawHid + 4);
        if (size < 1 || count < 1)
            return;
        var payload = new byte[size * count];
        Marshal.Copy(rawHid + 8, payload, 0, payload.Length);
        foreach (var module in _hub.Modules)
        {
            var surface = ModuleParts.Surface(module);
            if (surface is null || !surface.TryReadButtons(path, payload, out var buttons))
                continue;
            if (buttons != 0)
                Serilog.Log.Information("Device raw keys {Buttons:X2} from {Path}", buttons, path);
            _hub.NoteHeadsetButtons(buttons);
            return;
        }
    }

    private void NoteMediaKey(string path, int virtualKey, bool down)
    {
        byte bit = 0;
        foreach (var module in _hub.Modules)
        {
            var surface = ModuleParts.Surface(module);
            if (surface is null || !surface.OwnsInputPath(path))
                continue;
            bit = surface.MediaBit(virtualKey);
            break;
        }

        if (bit == 0)
            return;
        _mediaButtons = down ? (byte)(_mediaButtons | bit) : (byte)(_mediaButtons & ~bit);
        _hub.NoteHeadsetButtons(_mediaButtons);
    }

    private static string DevicePath(IntPtr device)
    {
        var size = 0;
        GetRawInputDeviceInfo(device, 0x20000007, IntPtr.Zero, ref size);
        if (size <= 0)
            return "";
        var buffer = Marshal.AllocHGlobal(size * 2);
        try
        {
            GetRawInputDeviceInfo(device, 0x20000007, buffer, ref size);
            return Marshal.PtrToStringUni(buffer) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct IdentifyPos
    {
        public IntPtr Handle;
        public IntPtr InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out NativeRect iconLocation);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public int CbSize;
        public IntPtr Hwnd;
        public uint Uid;
        public Guid GuidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookEx", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExMouse(int idHook, LowLevelMouseProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHook
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHook
    {
        public int VkCode;
        public int ScanCode;
        public int Flags;
        public int Time;
        public IntPtr Extra;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
    private static extern bool PlaySoundStop(IntPtr sound, IntPtr module, uint flags);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
    private static extern bool PlaySoundMemory(byte[] sound, IntPtr module, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetRawInputData(IntPtr raw, uint command, IntPtr data, ref int size, int header);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, IntPtr data, ref int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public int Type;
        public int Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawKeyboard
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint Extra;
    }

}

static class Voice
{
    private static System.Speech.Synthesis.SpeechSynthesizer? _synth;
    private static bool _voiceChosen;

    public static void Stop()
    {
        try { _synth?.SpeakAsyncCancelAll(); }
        catch (Exception ex) { Serilog.Log.Debug(ex, "Voice prompt was not stopped."); }
    }

    public static void Say(string line, int volume = 100)
    {
        try
        {
            _synth ??= new System.Speech.Synthesis.SpeechSynthesizer();
            if (!_voiceChosen)
            {
                _voiceChosen = true;
                var female = _synth.GetInstalledVoices()
                    .Select(voice => voice.VoiceInfo)
                    .FirstOrDefault(info => info.Gender == System.Speech.Synthesis.VoiceGender.Female);
                if (female is not null)
                    _synth.SelectVoice(female.Name);
            }

            _synth.Volume = Math.Clamp(volume, 0, 100);
            _synth.SpeakAsyncCancelAll();
            _synth.SpeakAsync(line);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Voice prompt was not spoken.");
        }
    }
}
