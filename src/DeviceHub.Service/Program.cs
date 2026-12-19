using System.ServiceProcess;
using DeviceHub.Service;

// "--console" runs the same code in a window, for tests by an administrator.
if (args.Contains("--console"))
{
    using var service = new HubService();
    service.Begin();
    Console.WriteLine("DeviceHub Service runs. Press Enter to stop.");
    Console.ReadLine();
    service.End();
    return;
}

ServiceBase.Run(new HubService());
