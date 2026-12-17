using DeviceHub.ModuleSdk;

namespace DeviceHub.Core;

// Asks a module to let its device work on its own again, round by round, until it has
// no request left. A module only runs out of requests once every step was confirmed.
public static class HandBack
{
    private const int Rounds = 6;

    public static async Task<bool> RunAsync(
        Func<List<ProtocolExchange>, Task<ModuleTurn?>> apply,
        Func<IReadOnlyList<ProtocolRequest>, Task<List<ProtocolExchange>>> send)
    {
        List<ProtocolExchange> exchanges = [];
        var silent = 0;
        for (var round = 0; round < Rounds; round++)
        {
            var turn = await apply(exchanges).ConfigureAwait(false);
            if (turn is null || turn.Failed)
                return false;
            if (turn.Requests.Count == 0)
                return true;
            exchanges = await send(turn.Requests).ConfigureAwait(false);

            // A sleeping or absent mouse answers nothing. It starts with its own
            // button map when it wakes up, so there is no point in waiting on.
            silent = exchanges.Any(item => item.Success || item.Response.Length > 0) ? 0 : silent + 1;
            if (silent >= 2)
                return false;
        }

        return false;
    }
}
