namespace DeviceHub.Core;

public static class CorsairAudio
{
    public const int VendorId = 0x1B1C;
    public const string ModuleId = "corsair.void-pro";

    public static readonly int[] ProductIds =
    [
        0x0A14, 0x0A16, 0x0A17, 0x0A18, 0x0A1A, 0x0A1D, 0x0A1E, 0x0A1F,
        0x0A2B, 0x0A38, 0x0A4F, 0x0A50, 0x0A51, 0x0A52, 0x0A55, 0x0A56, 0x0A75,
        0x0A3D, 0x0A3E, 0x0A40, 0x0A42, 0x0A64, 0x0A69, 0x0A6B,
        0x1B1C, 0x1B23, 0x1B27, 0x1B29, 0x1B2A,
    ];

    public static readonly string[] NameTokens =
    [
        "void", "hs80", "hs70", "hs60", "hs55", "hs50", "virtuoso", "corsair",
    ];

    public static bool IsModule(string? moduleId) =>
        string.Equals(moduleId, ModuleId, StringComparison.OrdinalIgnoreCase);

    public static string LinkName(byte code) => code switch
    {
        16 => "wired",
        38 => "starting",
        49 => "lost",
        51 => "searching",
        52 => "disconnected",
        177 or 179 => "connected",
        _ => "code " + code,
    };

    public static bool LinkOnline(string? link) =>
        link is "connected" or "wired";

    public static bool IsHeadset(int vendorId, int productId, string? productName) =>
        vendorId == VendorId && (ProductIds.Contains(productId) || MatchesName(productName));

    public static bool IsCableInterface(int productId) =>
        productId is 0x0A50 or 0x0A52 or 0x0A55;

    public static string? Family(int vendorId, int productId, params string?[] names)
    {
        if (vendorId != VendorId)
            return null;
        if (productId is 0x0A50 or 0x0A51 or 0x0A52 or 0x0A55 or 0x0A56 or 0x0A75)
            return "void-elite";
        if (productId is 0x0A14 or 0x0A16 or 0x0A17 or 0x0A18 or 0x0A1A or 0x0A1D or 0x0A1E or 0x0A1F)
            return "void-pro";
        if (productId is 0x0A38 or 0x0A4F)
            return "hs70";
        if (productId is 0x0A64 or 0x0A69 or 0x0A6B)
            return "hs80";
        var text = string.Join(" ", names.Where(name => !string.IsNullOrWhiteSpace(name)));
        if (text.Contains("VOID ELITE", StringComparison.OrdinalIgnoreCase))
            return "void-elite";
        if (text.Contains("VOID PRO", StringComparison.OrdinalIgnoreCase))
            return "void-pro";
        if (text.Contains("VOID", StringComparison.OrdinalIgnoreCase))
            return "void";
        if (text.Contains("HS80", StringComparison.OrdinalIgnoreCase))
            return "hs80";
        if (text.Contains("HS70", StringComparison.OrdinalIgnoreCase))
            return "hs70";
        return IsHeadset(vendorId, productId, text) ? "corsair-headset" : null;
    }

    public static bool SameFamily(DeviceRecord left, DeviceRecord right) =>
        Family(left.VendorId, left.ProductId, left.Product, left.Nickname) is { } family
        && family == Family(right.VendorId, right.ProductId, right.Product, right.Nickname);

    public static bool SameFamily(DeviceRecord record, PhysicalHidDevice hardware) =>
        Family(record.VendorId, record.ProductId, record.Product, record.Nickname) is { } family
        && family == Family(hardware.VendorId, hardware.ProductId, hardware.Product, hardware.BusReportedName);

    public static bool IsHiddenCableRecord(DeviceRecord record, IEnumerable<DeviceRecord> all) =>
        IsModule(record.ModuleId)
        && IsCableInterface(record.ProductId)
        && all.Any(other =>
            !string.Equals(other.InstanceId, record.InstanceId, StringComparison.OrdinalIgnoreCase)
            && IsModule(other.ModuleId)
            && SameFamily(record, other)
            && !IsCableInterface(other.ProductId));

    public static bool MatchesName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && NameTokens.Any(token => name.Contains(token, StringComparison.OrdinalIgnoreCase));

    public static AudioEndpoint? Pick(IEnumerable<AudioEndpoint> endpoints, params string?[] hints)
    {
        AudioEndpoint? best = null;
        var bestScore = 0;
        foreach (var endpoint in endpoints)
        {
            var score = Score(endpoint.Name, hints);
            if (score > bestScore)
            {
                bestScore = score;
                best = endpoint;
            }
        }

        return best;
    }

    public static int Score(string name, IEnumerable<string?> hints)
    {
        if (string.IsNullOrWhiteSpace(name))
            return 0;
        var family = MatchesName(name);
        var headset = name.Contains("headset", StringComparison.OrdinalIgnoreCase)
            || name.Contains("headphone", StringComparison.OrdinalIgnoreCase);
        if (!family && !headset)
            return 0;

        var score = family ? 10 : 1;
        foreach (var hint in hints)
        {
            if (string.IsNullOrWhiteSpace(hint) || DeviceNaming.IsGeneric(hint))
                continue;
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                score += 50 + hint.Length;
                continue;
            }

            foreach (var token in NameTokens)
            {
                if (token == "corsair")
                    continue;
                if (hint.Contains(token, StringComparison.OrdinalIgnoreCase) && name.Contains(token, StringComparison.OrdinalIgnoreCase))
                    score += 30;
            }
        }

        return score;
    }
}
