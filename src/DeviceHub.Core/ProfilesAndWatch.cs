using System.Security.Cryptography;
using System.Text.Json;
using DeviceHub.ModuleSdk;

namespace DeviceHub.Core;

public sealed class ProfileDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string ModuleId { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Activation { get; set; } = "manual";
    public string Hotkey { get; set; } = "";
    public string ForegroundExe { get; set; } = "";
    public Dictionary<string, JsonElement> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? "Profile" : Name;
}

public static class ProfileLibrary
{
    public static string Sanitize(string instanceId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(instanceId.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        if (cleaned.Length > 60)
            cleaned = cleaned[..60];
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(instanceId)))[..12];
        return cleaned + "_" + hash;
    }

    public static IReadOnlyList<ProfileDocument> List(string instanceId)
    {
        return HubDatabase.Read(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT json FROM profiles WHERE instance_id = $instance";
            command.Parameters.AddWithValue("$instance", instanceId);
            using var reader = command.ExecuteReader();
            var list = new List<ProfileDocument>();
            while (reader.Read())
            {
                try
                {
                    var profile = JsonSerializer.Deserialize<ProfileDocument>(reader.GetString(0), HubJsonOptions.Indented);
                    if (profile is not null)
                        list.Add(profile);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Skipped unreadable profile for {Instance}", instanceId);
                }
            }

            return (IReadOnlyList<ProfileDocument>)list;
        });
    }

    public static ProfileDocument CreateDefault(string instanceId, string moduleId)
    {
        var profile = new ProfileDocument
        {
            Id = Guid.NewGuid().ToString("N"),
            ModuleId = moduleId,
            Name = "Default",
            Activation = "manual",
        };
        Save(instanceId, profile);
        return profile;
    }

    public static void Save(string instanceId, ProfileDocument profile)
    {
        var json = JsonSerializer.Serialize(profile, HubJsonOptions.Indented);
        HubDatabase.Use(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO profiles (instance_id, profile_id, json) VALUES ($instance, $id, $json) ON CONFLICT(instance_id, profile_id) DO UPDATE SET json = excluded.json";
            command.Parameters.AddWithValue("$instance", instanceId);
            command.Parameters.AddWithValue("$id", profile.Id);
            command.Parameters.AddWithValue("$json", json);
            command.ExecuteNonQuery();
        });
    }

    public static ProfileDocument? Load(string instanceId, string profileId)
    {
        var json = HubDatabase.Read(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT json FROM profiles WHERE instance_id = $instance AND profile_id = $id";
            command.Parameters.AddWithValue("$instance", instanceId);
            command.Parameters.AddWithValue("$id", profileId);
            return command.ExecuteScalar() as string;
        });
        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<ProfileDocument>(json, HubJsonOptions.Indented);
    }

    public static bool TryDelete(string instanceId, string profileId, int remainingCount, out string? error)
    {
        if (remainingCount <= 1)
        {
            error = "The last profile on a device stays in place.";
            return false;
        }

        HubDatabase.Use(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM profiles WHERE instance_id = $instance AND profile_id = $id";
            command.Parameters.AddWithValue("$instance", instanceId);
            command.Parameters.AddWithValue("$id", profileId);
            command.ExecuteNonQuery();
        });
        error = null;
        return true;
    }

    public static void DeleteDevice(string instanceId)
    {
        HubDatabase.Use(connection =>
        {
            using var profiles = connection.CreateCommand();
            profiles.CommandText = "DELETE FROM profiles WHERE instance_id = $instance";
            profiles.Parameters.AddWithValue("$instance", instanceId);
            profiles.ExecuteNonQuery();
            using var backups = connection.CreateCommand();
            backups.CommandText = "DELETE FROM backups WHERE instance_id = $instance";
            backups.Parameters.AddWithValue("$instance", instanceId);
            backups.ExecuteNonQuery();
        });
    }

    public static void WriteBackup(string instanceId, string document)
    {
        HubDatabase.Use(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO backups (instance_id, created_utc, document) VALUES ($instance, $utc, $document)";
            command.Parameters.AddWithValue("$instance", instanceId);
            command.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
            command.Parameters.AddWithValue("$document", document);
            command.ExecuteNonQuery();
        });
        Serilog.Log.Information("Profile backup stored for {Instance}", instanceId);
    }

    public static IReadOnlyList<string> ListBackups(string instanceId)
    {
        return HubDatabase.Read(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT created_utc FROM backups WHERE instance_id = $instance ORDER BY id DESC";
            command.Parameters.AddWithValue("$instance", instanceId);
            using var reader = command.ExecuteReader();
            var list = new List<string>();
            while (reader.Read())
                list.Add(reader.GetString(0));
            return (IReadOnlyList<string>)list;
        });
    }

    public static string? LatestBackup(string instanceId)
    {
        return HubDatabase.Read(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT created_utc FROM backups WHERE instance_id = $instance ORDER BY id DESC LIMIT 1";
            command.Parameters.AddWithValue("$instance", instanceId);
            return command.ExecuteScalar() as string;
        });
    }
}

public sealed record VendorConflict(string Product, string ImageName, int Pid, string Manufacturer, string ModuleId = "", string Effect = "")
{
    public bool Concerns(DeviceRecord record) => ModuleId.Length > 0
        ? record.ModuleId.Equals(ModuleId, StringComparison.OrdinalIgnoreCase)
        : record.Manufacturer.Equals(Manufacturer, StringComparison.OrdinalIgnoreCase);
}

public sealed record RunningImage(string ImageName, int Pid);

public static class ManufacturerWatch
{
    // One maker can have several modules: a fan program must not disturb a monitor.
    public static IEnumerable<VendorProcessName> Owned(string moduleId, IEnumerable<VendorProcessName> names) =>
        names.Select(item => new VendorProcessName
        {
            Product = item.Product,
            ImageName = item.ImageName,
            BlocksDeviceAccess = item.BlocksDeviceAccess,
            Manufacturer = item.Manufacturer,
            Effect = item.Effect,
            ModuleId = moduleId,
        });

    public static List<VendorConflict> EvaluateScoped(
        IEnumerable<RunningImage> running,
        IEnumerable<DeviceRecord> records,
        IEnumerable<VendorProcessName> programs)
    {
        var tables = programs.GroupBy(entry => entry.ModuleId, StringComparer.OrdinalIgnoreCase).ToList();
        var conflicts = new List<VendorConflict>();
        foreach (var image in running)
        {
            // Two modules can name the same program. Each decides for its own devices,
            // and the first entry that fits counts.
            foreach (var table in tables)
            {
                if (table.FirstOrDefault(entry => ImageMatches(entry, image.ImageName)) is not { BlocksDeviceAccess: true } match)
                    continue;
                var conflict = new VendorConflict(match.Product, Normalize(image.ImageName), image.Pid, match.Manufacturer, match.ModuleId, match.Effect);
                if (records.Any(record => record.Enabled && conflict.Concerns(record)))
                    conflicts.Add(conflict);
            }
        }

        return conflicts;
    }

    public static string Normalize(string imageName)
    {
        var name = Path.GetFileName(imageName);
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
    }

    // A star stands for any text.
    private static bool ImageMatches(VendorProcessName entry, string running) =>
        System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(Normalize(entry.ImageName), Normalize(running), ignoreCase: true);
}
