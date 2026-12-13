namespace DeviceHub.Core;

public static class BatteryEstimate
{
    public static string? HoursText(IReadOnlyList<BatterySample> history, int? percent, string? status)
    {
        if (percent is not int now || history.Count < 2)
            return null;
        var charging = string.Equals(status, "charging", StringComparison.OrdinalIgnoreCase);
        var window = DateTimeOffset.UtcNow.AddHours(-6);
        var samples = history.Where(item => item.Utc >= window).OrderBy(item => item.Utc).ToList();
        if (samples.Count < 2)
            samples = history.OrderBy(item => item.Utc).ToList();
        if (samples.Count < 2)
            return null;
        var first = samples[0];
        var last = samples[^1];
        var hours = (last.Utc - first.Utc).TotalHours;
        if (hours < 0.12)
            return null;
        var delta = last.Percent - first.Percent;
        if (charging)
        {
            if (delta <= 0 || now >= 100)
                return now >= 100 ? "full" : null;
            var remaining = (100 - now) / (delta / hours);
            return Format(remaining) + " to full";
        }

        if (delta >= 0)
            return null;
        var left = now / (-delta / hours);
        return Format(left) + " left";
    }

    public static string Format(double hours)
    {
        if (double.IsNaN(hours) || double.IsInfinity(hours) || hours < 0)
            return "";
        if (hours < 0.12)
            return "under 10 min";
        if (hours < 1)
            return Math.Max(1, (int)Math.Round(hours * 60)) + " min";
        if (hours >= 24)
            return "over 24 h";
        return hours.ToString(hours >= 10 ? "0" : "0.0") + " h";
    }
}
