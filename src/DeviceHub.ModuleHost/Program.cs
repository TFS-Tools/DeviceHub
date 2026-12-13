using System.Reflection;
using DeviceHub.ModuleSdk;

var pipe = "";
var nonce = "";
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--pipe" && i + 1 < args.Length)
        pipe = args[++i].Trim('"');
    else if (args[i] == "--nonce" && i + 1 < args.Length)
        nonce = args[++i];
}

if (string.IsNullOrWhiteSpace(pipe))
{
    Console.Error.WriteLine("DeviceHub.ModuleHost requires --pipe and --nonce.");
    return;
}

await using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipe, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
await client.ConnectAsync(8000);
await PipeFrames.WriteAsync(client, HubJson.Serialize(new HubMessage { Type = "hello", Nonce = nonce }), CancellationToken.None);

var modules = new Dictionary<string, IDeviceModule>(StringComparer.OrdinalIgnoreCase);
while (true)
{
    var json = await PipeFrames.ReadAsync(client, CancellationToken.None);
    if (json is null)
        break;
    var message = HubJson.Deserialize<HubMessage>(json);
    if (message is null)
        continue;

    try
    {
        if (message.Type == "load")
        {
            var path = message.Path ?? "";
            var assembly = Assembly.LoadFrom(path);
            var type = assembly.GetTypes().First(candidate =>
                typeof(IDeviceModule).IsAssignableFrom(candidate) && !candidate.IsAbstract && candidate.GetConstructor(Type.EmptyTypes) is not null);
            var module = (IDeviceModule)Activator.CreateInstance(type)!;
            modules[module.ModuleId] = module;
            await Reply(client, new HubMessage
            {
                Id = message.Id,
                Type = "loaded",
                ModuleId = module.ModuleId,
                DisplayName = module.DisplayName,
                Manufacturer = module.Manufacturer,
                MatchRules = module.MatchRules.ToList(),
                VendorProcesses = module.VendorProcesses.ToList(),
                Catalog = module.Catalog,
                Layout = module.Layout,
                HasBattery = module.HasBattery,
                Capabilities = module.Capabilities,
            });
        }
        else if (message.Type is "poll" or "apply")
        {
            if (message.ModuleId is null || !modules.TryGetValue(message.ModuleId, out var module) || message.Context is null)
            {
                await Reply(client, new HubMessage { Id = message.Id, Type = "turn", Error = "Module is not loaded." });
                continue;
            }

            var turn = message.Type == "poll" ? module.Poll(message.Context) : module.Apply(message.Context);
            await Reply(client, new HubMessage { Id = message.Id, Type = "turn", Turn = turn });
        }
    }
    catch (Exception ex)
    {
        await Reply(client, new HubMessage { Id = message.Id, Type = "error", Error = ex.Message });
    }
}

static Task Reply(Stream stream, HubMessage message) =>
    PipeFrames.WriteAsync(stream, HubJson.Serialize(message), CancellationToken.None);
