using System.Runtime.InteropServices;
using ReimsConsole.App.Ui;
using ReimsConsole.Core.Bootstrap;
using ReimsConsole.Core.Bridge;
using ReimsConsole.Core.Clipboard;
using ReimsConsole.Core.Config;
using ReimsConsole.Core.Vm;

StartupTrace.Log("program start");
int? portOverride = null;
bool daemon = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--daemon":
            daemon = true;
            break;
        case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
            portOverride = p;
            i++;
            break;
        case "--install":
            var installed = DesktopIntegration.Install(AppContext.BaseDirectory, AppPaths.HomeDir, Console.WriteLine);
            Console.WriteLine($"已安装: {installed.DesktopFilePath}");
            return 0;
        case "--uninstall":
            var removed = DesktopIntegration.Uninstall(AppPaths.HomeDir, AppContext.BaseDirectory);
            if (removed.Refused)
            {
                Console.Error.WriteLine("当前正从安装目录运行，无法卸载；请退出后重试。");
                return 2;
            }
            Console.WriteLine($"已移除 {removed.Removed.Count} 项，失败 {removed.Failed.Count} 项。");
            return removed.Failed.Count > 0 ? 1 : 0;
        case "--help":
        case "-h":
            Console.WriteLine("Usage: reims-console [--daemon] [--port PORT] [--install] [--uninstall]");
            return 0;
    }
}

if (daemon)
{
    var cfg = AppConfig.Load();
    var ctl = new ReimsCtlClient(cfg.ResolvedReimsCtl());
    try
    {
        foreach (var vm in await ctl.ListVmsAsync())
            cfg.EnsureVm(vm.Name);
        cfg.Save();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Initial VM discovery warning: {ex.Message}");
    }

    using var clipboard = new X11ClipboardBackend(imageToPngConverter: ImageConverter.ConvertToPng);
    try
    {
        clipboard.Start();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"X11 clipboard unavailable: {ex.Message}");
    }

    await using var bridge = new HostBridgeServer(cfg, clipboard, portOverride ?? cfg.BridgePort);
    int port = await bridge.StartAsync();
    Console.WriteLine($"Host Bridge listening on 127.0.0.1:{port} (daemon mode)");

    using var stopEvent = new ManualResetEventSlim(false);
    using var termReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
    {
        ctx.Cancel = true;
        stopEvent.Set();
    });
    using var intReg = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
    {
        ctx.Cancel = true;
        stopEvent.Set();
    });
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stopEvent.Set();
    };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => stopEvent.Set();
    stopEvent.Wait();
    return 0;
}

var app = new ConsoleApplication(portOverride);
return app.Run();
