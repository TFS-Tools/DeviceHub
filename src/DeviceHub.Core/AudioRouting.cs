namespace DeviceHub.Core;

public static class AudioRouting
{
    public static AudioEndpoint? Resolve(IEnumerable<AudioEndpoint> endpoints, string? savedId, params string?[] hints)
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

        return Best(list, hints) ?? Default(list) ?? list[0];
    }

    public static AudioEndpoint? Best(IEnumerable<AudioEndpoint> endpoints, params string?[] hints)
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

        return bestScore > 0 ? best : null;
    }

    public static int Score(string name, IEnumerable<string?> hints)
    {
        if (string.IsNullOrWhiteSpace(name))
            return 0;
        var score = CorsairAudio.Score(name, hints);
        foreach (var hint in hints)
        {
            if (string.IsNullOrWhiteSpace(hint) || DeviceNaming.IsGeneric(hint))
                continue;
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                score += 40 + hint.Length;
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
