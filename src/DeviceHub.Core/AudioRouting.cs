namespace DeviceHub.Core;

public static class AudioRouting
{
    public static AudioEndpoint? Resolve(IEnumerable<AudioEndpoint> endpoints, string? savedId, AudioNames names, params string?[] hints)
    {
        var list = endpoints as IList<AudioEndpoint> ?? endpoints.ToList();
        if (list.Count == 0)
            return null;
        if (!string.IsNullOrWhiteSpace(savedId))
        {
            var exact = list.FirstOrDefault(item => item.Id == savedId || item.Name == savedId);
            if (exact is not null)
                return exact;
        }

        return Best(list, names, hints) ?? Default(list) ?? list[0];
    }

    // The endpoint that belongs to a headset.
    public static AudioEndpoint? Find(LiveDevice device, IEnumerable<AudioEndpoint> endpoints, string? savedId) =>
        Resolve(endpoints, savedId, AudioNames.Of(device.Module),
            device.Record.Nickname,
            device.Record.Product,
            device.Hardware.Product,
            device.Hardware.BusReportedName,
            device.Module.OfficialName(device.Hardware.VendorId, device.Hardware.ProductId));

    public static AudioEndpoint? Best(IEnumerable<AudioEndpoint> endpoints, AudioNames names, params string?[] hints)
    {
        AudioEndpoint? best = null;
        var bestScore = 0;
        foreach (var endpoint in endpoints)
        {
            var score = Score(endpoint.Name, names, hints);
            if (score > bestScore)
            {
                bestScore = score;
                best = endpoint;
            }
        }

        return bestScore > 0 ? best : null;
    }

    public static int Score(string name, AudioNames names, IReadOnlyCollection<string?> hints)
    {
        if (string.IsNullOrWhiteSpace(name))
            return 0;
        var score = FamilyScore(name, names, hints);
        foreach (var hint in hints)
        {
            if (string.IsNullOrWhiteSpace(hint) || DeviceNaming.IsGeneric(hint))
                continue;
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                score += 40 + hint.Length;
        }

        return score;
    }

    private static int FamilyScore(string name, AudioNames names, IReadOnlyCollection<string?> hints)
    {
        var family = names.Tokens.Any(token => name.Contains(token, StringComparison.OrdinalIgnoreCase));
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

            // The maker's name alone does not tell two of its headsets apart.
            foreach (var token in names.Tokens.Where(token => !token.Equals(names.Maker, StringComparison.OrdinalIgnoreCase)))
            {
                if (hint.Contains(token, StringComparison.OrdinalIgnoreCase) && name.Contains(token, StringComparison.OrdinalIgnoreCase))
                    score += 30;
            }
        }

        return score;
    }

    private static AudioEndpoint? Default(IEnumerable<AudioEndpoint> endpoints)
    {
        var flow = endpoints.FirstOrDefault()?.Flow ?? "playback";
        var id = AudioEndpoints.DefaultId(flow);
        return string.IsNullOrWhiteSpace(id) ? null : endpoints.FirstOrDefault(item => item.Id == id);
    }
}

// How a module's headsets are called in the list of Windows audio devices.
public sealed record AudioNames(IReadOnlyList<string> Tokens, string Maker)
{
    public static AudioNames Of(LoadedModule module) => new(module.Caps().AudioNameTokens, module.Manufacturer);
}
