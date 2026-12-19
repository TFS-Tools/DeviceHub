using System.Text.Json;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace DeviceHub.Core;

public static class HubLog
{
    private const int KeepRows = 20000;
    public static LoggingLevelSwitch LevelSwitch { get; } = new(LogEventLevel.Debug);

    // For functions that are new and not yet confirmed on the real device. Once they
    // work, log through Serilog.Log instead: there only warnings reach the disk.
    public static ILogger Trial { get; private set; } = Serilog.Core.Logger.None;

    internal static bool Writes(LogEventLevel entry, bool trial) =>
        entry >= LevelSwitch.MinimumLevel || (trial && entry >= LogEventLevel.Information);

    public static void Start(LoggingSettings settings)
    {
        settings.Upgrade();
        LevelSwitch.MinimumLevel = Parse(settings.Level);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(LevelSwitch)
            .Enrich.FromLogContext()
            .WriteTo.Sink(new SqliteLogSink())
            .CreateLogger();
        Trial = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .Filter.ByIncludingOnly(entry => Writes(entry.Level, trial: true))
            .WriteTo.Sink(new SqliteLogSink())
            .CreateLogger();

        Trial.Information("DeviceHub log started. Level {Level}.", settings.Level);
    }

    public static void SetLevel(string level)
    {
        LevelSwitch.MinimumLevel = Parse(level);
        Log.Information("Log level set to {Level}", level);
    }

    public static LogEventLevel Parse(string? level) => level?.ToLowerInvariant() switch
    {
        "verbose" => LogEventLevel.Verbose,
        "debug" => LogEventLevel.Debug,
        "information" => LogEventLevel.Information,
        "warning" => LogEventLevel.Warning,
        "error" => LogEventLevel.Error,
        _ => LogEventLevel.Debug,
    };

    // Log lines are kept in memory and written to the database in one
    // transaction per minute, so logging does not touch the disk per line.
    private static readonly object PendingGate = new();
    private static List<(DateTimeOffset Utc, string Level, string Message)> _pending = [];
    private static readonly Timer FlushTimer = new(_ => Flush(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    private const int MaxPending = 20000;

    static HubLog()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
    }

    public static IEnumerable<string> Tail(int maxLines = 400)
    {
        maxLines = Math.Max(maxLines, 1);
        List<(DateTimeOffset Utc, string Level, string Message)> pending;
        lock (PendingGate)
            pending = _pending.TakeLast(maxLines).ToList();
        var stored = maxLines - pending.Count <= 0 ? [] : HubDatabase.Read(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT utc, level, message FROM logs ORDER BY id DESC LIMIT $limit";
            command.Parameters.AddWithValue("$limit", maxLines - pending.Count);
            using var reader = command.ExecuteReader();
            var lines = new List<string>();
            while (reader.Read())
            {
                var utc = DateTimeOffset.Parse(reader.GetString(0));
                lines.Add(Format(utc, reader.GetString(1), reader.GetString(2)));
            }

            lines.Reverse();
            return lines;
        });
        return stored.Concat(pending.Select(item => Format(item.Utc, item.Level, item.Message))).ToList();
    }

    internal static void Write(DateTimeOffset utc, string level, string message)
    {
        lock (PendingGate)
        {
            _pending.Add((utc, level, message));
            if (_pending.Count > MaxPending)
                _pending.RemoveRange(0, _pending.Count - MaxPending);
        }
    }

    public static void Flush()
    {
        List<(DateTimeOffset Utc, string Level, string Message)> batch;
        lock (PendingGate)
        {
            if (_pending.Count == 0)
                return;
            batch = _pending;
            _pending = [];
        }

        try
        {
            HubDatabase.Use(connection =>
            {
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO logs (utc, level, message) VALUES ($utc, $level, $message)";
                var utcParam = command.Parameters.Add("$utc", Microsoft.Data.Sqlite.SqliteType.Text);
                var levelParam = command.Parameters.Add("$level", Microsoft.Data.Sqlite.SqliteType.Text);
                var messageParam = command.Parameters.Add("$message", Microsoft.Data.Sqlite.SqliteType.Text);
                foreach (var (utc, level, message) in batch)
                {
                    utcParam.Value = utc.ToString("o");
                    levelParam.Value = level;
                    messageParam.Value = message;
                    command.ExecuteNonQuery();
                }

                using var trim = connection.CreateCommand();
                trim.Transaction = transaction;
                trim.CommandText = "DELETE FROM logs WHERE id <= (SELECT MAX(id) - $keep FROM logs)";
                trim.Parameters.AddWithValue("$keep", KeepRows);
                trim.ExecuteNonQuery();
                transaction.Commit();
            });
        }
        catch
        {
            // A log write must not take the app down.
        }
    }

    private static string Format(DateTimeOffset utc, string level, string message)
    {
        var tag = level switch
        {
            "Verbose" => "VRB",
            "Debug" => "DBG",
            "Warning" => "WRN",
            "Error" => "ERR",
            "Fatal" => "FTL",
            _ => "INF",
        };
        return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz") + " [" + tag + "] " + message;
    }

    public static bool IsDeviceLine(string line) =>
        line.Contains("] [", StringComparison.Ordinal)
        || System.Text.RegularExpressions.Regex.IsMatch(line, @"[0-9A-Fa-f]{8,}(?:-[0-9A-Fa-f]{4,})+");

    public static bool IsForDevice(string line, string instanceId) =>
        !string.IsNullOrWhiteSpace(instanceId)
        && line.Contains(instanceId, StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> DeviceLines(string? instanceId = null, int maxLines = 800)
    {
        var lines = Tail(maxLines).Where(IsDeviceLine);
        if (!string.IsNullOrWhiteSpace(instanceId))
            lines = lines.Where(line => IsForDevice(line, instanceId));
        return lines.ToList();
    }

    public static IReadOnlyList<string> AppLines(int maxLines = 800) =>
        Tail(maxLines).Where(line => !IsDeviceLine(line)).ToList();

    public static void Clear(string? instanceId = null)
    {
        lock (PendingGate)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
                _pending.Clear();
            else
                _pending.RemoveAll(item => item.Message.Contains(instanceId, StringComparison.OrdinalIgnoreCase));
        }

        HubDatabase.Use(connection =>
        {
            using var command = connection.CreateCommand();
            if (string.IsNullOrWhiteSpace(instanceId))
                command.CommandText = "DELETE FROM logs";
            else
            {
                command.CommandText = "DELETE FROM logs WHERE message LIKE $id";
                command.Parameters.AddWithValue("$id", "%" + instanceId + "%");
            }

            command.ExecuteNonQuery();
        });
    }
}

sealed class SqliteLogSink : ILogEventSink
{
    public void Emit(LogEvent logEvent)
    {
        var message = logEvent.RenderMessage();
        if (logEvent.Exception is not null)
            message += Environment.NewLine + logEvent.Exception;
        HubLog.Write(logEvent.Timestamp, logEvent.Level.ToString(), message);
    }
}

public static class SingleInstance
{
    public const string MutexName = "Local\\DeviceHub.SingleInstance";
    public const string ShowEventName = "Local\\DeviceHub.Show";

    public static Mutex? TryAcquire()
    {
        Mutex mutex;
        bool created;
        try
        {
            mutex = new Mutex(false, MutexName, out created);
        }
        catch (UnauthorizedAccessException)
        {
            // DeviceHub already runs with administrator rights.
            Show();
            return null;
        }

        if (created)
            return mutex;
        Show();
        mutex.Dispose();
        return null;
    }

    private static void Show()
    {

        try
        {
            using var ev = EventWaitHandle.OpenExisting(ShowEventName);
            ev.Set();
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        {
        }
    }

    // A copy without administrator rights may wake one with them: the label lets it.
    public static EventWaitHandle CreateShowEvent()
    {
        try
        {
            var security = new System.Security.AccessControl.EventWaitHandleSecurity();
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            security.SetSecurityDescriptorSddlForm("D:(A;;0x1F0003;;;" + user + ")(A;;0x1F0003;;;SY)S:(ML;;NW;;;ME)");
            return System.Threading.EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, ShowEventName, out _, security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or IOException)
        {
            return new(false, EventResetMode.AutoReset, ShowEventName);
        }
    }
}

public sealed class LoggingSettings
{
    public string Level { get; set; } = "Warning";
    public int RetainedFiles { get; set; } = 7;
    public int Version { get; set; }

    // Before version 1 everything was written by default.
    public void Upgrade()
    {
        if (Version >= 1)
            return;
        Level = "Warning";
        Version = 1;
    }
}

public sealed class GeneralSettings
{
    public bool StartWithWindows { get; set; }
    public bool StartMinimized { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool MinimizeToTray { get; set; }
    public string Theme { get; set; } = "Dark";
    public string PauseHotkey { get; set; } = "";
    public bool Paused { get; set; }
    public string EqualizerApoDirectory { get; set; } = "";
    public bool DevicesReviewed { get; set; }
    public bool ShowHiddenDevices { get; set; }
    public bool SelectorRows { get; set; }
    public List<string> IgnoredInstances { get; set; } = [];
    public List<string> SelectorHidden { get; set; } = [];
    public List<string> DeviceOrder { get; set; } = [];
    public List<EqualizerPresetEntry> EqualizerPresets { get; set; } = [];
    public List<SceneSettings> Scenes { get; set; } = [];
}

public sealed class EqualizerPresetEntry
{
    public string Name { get; set; } = "";
    public int[] Bands { get; set; } = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    public bool Cycle { get; set; } = true;
}

public sealed class SceneSettings
{
    public string Name { get; set; } = "";
    public string Hotkey { get; set; } = "";
    public List<ScenePair> Pairs { get; set; } = [];
}

public sealed class ScenePair
{
    public string InstanceId { get; set; } = "";
    public string ProfileId { get; set; } = "";
}

public sealed class TraySettings
{
    public string Mode { get; set; } = "Combined";
    public string BatteryStyle { get; set; } = "Icon";
    public bool BatteryHorizontal { get; set; }
    public int LowBatteryPercent { get; set; } = 15;
    public bool Toasts { get; set; } = true;
    public List<string> DismissedLowBatteries { get; set; } = [];
}

public sealed class UpdateSettings
{
    public string Repository { get; set; } = "";
    public int CheckIntervalHours { get; set; } = 24;
    public string HubChannel { get; set; } = "stable";
    public string ModuleChannel { get; set; } = "stable";
    public DateTimeOffset? LastCheckUtc { get; set; }
    public string Status { get; set; } = "No remote is configured. Updates are local-only.";
}

public sealed class SecuritySettings
{
    public bool DeveloperMode { get; set; }
    public bool RawConsoleEnabled { get; set; }
    public List<string> TrustedPublicKeys { get; set; } = [];

    // The user's keys and DeviceHub's own.
    public IReadOnlyList<string> Keys() =>
        FirstPartyKey.PublicKey.Length == 32 ? [.. TrustedPublicKeys, Convert.ToBase64String(FirstPartyKey.PublicKey)] : TrustedPublicKeys;
}

public sealed class DeviceRecord
{
    public string InstanceId { get; set; } = "";
    public string ModuleId { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string Product { get; set; } = "";
    public int VendorId { get; set; }
    public int ProductId { get; set; }
    public string Nickname { get; set; } = "";
    public bool Enabled { get; set; }
    public bool ShowTrayIcon { get; set; }
    public string ActiveProfileId { get; set; } = "";
    public bool ProfileLocked { get; set; }
    public List<string> ProfileOrder { get; set; } = [];
    public bool Dirty { get; set; }
    public int PollMilliseconds { get; set; } = 250;
    public string LinkGroupId { get; set; } = "";
    public bool LinkPrimary { get; set; }
    public List<string> SplitSettings { get; set; } = [];
}

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = SettingsStore.CurrentSchema;
    public GeneralSettings General { get; set; } = new();
    public TraySettings Tray { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();
    public SecuritySettings Security { get; set; } = new();
    public LoggingSettings Logging { get; set; } = new();
    public List<DeviceRecord> Devices { get; set; } = [];
}

public static class SettingsStore
{
    public const int CurrentSchema = 1;

    public static AppSettings Load()
    {
        var json = HubDatabase.Read(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT json FROM settings WHERE id = 1";
            return command.ExecuteScalar() as string;
        });
        if (string.IsNullOrWhiteSpace(json))
        {
            var fresh = new AppSettings();
            Save(fresh);
            return fresh;
        }

        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(json, HubJsonOptions.Indented) ?? new AppSettings();
            if (settings.SchemaVersion != CurrentSchema)
                settings.SchemaVersion = CurrentSchema;
            settings.General ??= new();
            settings.General.IgnoredInstances ??= [];
            settings.General.SelectorHidden ??= [];
            settings.General.DeviceOrder ??= [];
            settings.General.EqualizerPresets ??= [];
            settings.Tray ??= new();
            settings.Updates ??= new();
            settings.Security ??= new();
            settings.Logging ??= new();
            settings.Devices ??= [];
            return settings;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Stored settings could not be read. Defaults were loaded.");
            var fresh = new AppSettings();
            Save(fresh);
            return fresh;
        }
    }

    public static void Save(AppSettings settings)
    {
        settings.SchemaVersion = CurrentSchema;
        var json = JsonSerializer.Serialize(settings, HubJsonOptions.Indented);
        HubDatabase.Use(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO settings (id, json) VALUES (1, $json) ON CONFLICT(id) DO UPDATE SET json = excluded.json";
            command.Parameters.AddWithValue("$json", json);
            command.ExecuteNonQuery();
        });
    }
}

public static class StartupRegistration
{
    private const string ValueName = "DeviceHub";

    public static void Apply(bool enabled, bool minimized = false)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
        if (key is null)
            return;

        if (!enabled)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        var exe = Environment.ProcessPath ?? "";
        var command = $"\"{exe}\"";
        if (minimized)
            command += " --minimized";
        key.SetValue(ValueName, command);
    }
}
