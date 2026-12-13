using Microsoft.Data.Sqlite;

namespace DeviceHub.Core;

internal static class HubDatabase
{
    private const string FileName = "devicehub.db";
    private static readonly object Gate = new();
    private static bool _ready;

    private static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeviceHub",
        FileName);

    private static string ConnectionString =>
        new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();

    public static void Use(Action<SqliteConnection> work)
    {
        lock (Gate)
        {
            Ensure();
            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();
            work(connection);
        }
    }

    public static T Read<T>(Func<SqliteConnection, T> work)
    {
        lock (Gate)
        {
            Ensure();
            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();
            return work(connection);
        }
    }

    private static void Ensure()
    {
        if (_ready)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                json TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS profiles (
                instance_id TEXT NOT NULL,
                profile_id TEXT NOT NULL,
                json TEXT NOT NULL,
                PRIMARY KEY (instance_id, profile_id)
            );
            CREATE TABLE IF NOT EXISTS backups (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                instance_id TEXT NOT NULL,
                created_utc TEXT NOT NULL,
                document TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS logs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                utc TEXT NOT NULL,
                level TEXT NOT NULL,
                message TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
        ImportLegacy(connection);
        _ready = true;
    }

    private static void ImportLegacy(SqliteConnection connection)
    {
        using (var count = connection.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM settings";
            if (Convert.ToInt32(count.ExecuteScalar()) == 0)
            {
                var path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "DeviceHub",
                    "settings.json");
                if (File.Exists(path))
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText = "INSERT INTO settings (id, json) VALUES (1, $json)";
                    insert.Parameters.AddWithValue("$json", File.ReadAllText(path));
                    insert.ExecuteNonQuery();
                }
            }
        }

        var settingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DeviceHub",
            "settings.json");
        if (!File.Exists(settingsPath))
            return;
        using var settings = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settingsPath));
        if (!settings.RootElement.TryGetProperty("devices", out var devices) || devices.ValueKind != System.Text.Json.JsonValueKind.Array)
            return;
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DeviceHub",
            "devices");
        foreach (var device in devices.EnumerateArray())
        {
            var instanceId = device.TryGetProperty("instanceId", out var idElement) ? idElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(instanceId))
                continue;
            using var exists = connection.CreateCommand();
            exists.CommandText = "SELECT COUNT(*) FROM profiles WHERE instance_id = $instance";
            exists.Parameters.AddWithValue("$instance", instanceId);
            if (Convert.ToInt32(exists.ExecuteScalar()) > 0)
                continue;
            var deviceDir = Path.Combine(root, ProfileLibrary.Sanitize(instanceId));
            ImportFiles(connection, instanceId, Path.Combine(deviceDir, "profiles"), profile: true);
            ImportFiles(connection, instanceId, Path.Combine(deviceDir, "backups"), profile: false);
        }
    }

    private static void ImportFiles(SqliteConnection connection, string instanceId, string directory, bool profile)
    {
        if (!Directory.Exists(directory))
            return;
        foreach (var file in Directory.GetFiles(directory, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                if (profile)
                {
                    using var document = System.Text.Json.JsonDocument.Parse(json);
                    var id = document.RootElement.TryGetProperty("id", out var stored) ? stored.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id))
                        id = Path.GetFileNameWithoutExtension(file);
                    using var insert = connection.CreateCommand();
                    insert.CommandText = "INSERT OR REPLACE INTO profiles (instance_id, profile_id, json) VALUES ($instance, $id, $json)";
                    insert.Parameters.AddWithValue("$instance", instanceId);
                    insert.Parameters.AddWithValue("$id", id);
                    insert.Parameters.AddWithValue("$json", json);
                    insert.ExecuteNonQuery();
                }
                else
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText = "INSERT INTO backups (instance_id, created_utc, document) VALUES ($instance, $utc, $document)";
                    insert.Parameters.AddWithValue("$instance", instanceId);
                    insert.Parameters.AddWithValue("$utc", File.GetLastWriteTimeUtc(file).ToString("o"));
                    insert.Parameters.AddWithValue("$document", json);
                    insert.ExecuteNonQuery();
                }
            }
            catch
            {
                // A damaged file is skipped. The database stays the source after this import.
            }
        }
    }
}
