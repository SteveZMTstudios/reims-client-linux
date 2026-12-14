using System.Runtime.InteropServices;
using ReimsConsole.Core.Bridge;
using ReimsConsole.Core.Clipboard;
using ReimsConsole.Core.Config;
using ReimsConsole.Core.Vm;

namespace ReimsConsole.App.Ui;

public sealed class ConsoleApplication
{
    public Adw.Application App { get; }
    public AppConfig Config { get; }
    public ReimsCtlClient Ctl { get; }
    public X11ClipboardBackend Clipboard { get; }
    public HostBridgeServer? Bridge { get; private set; }
    public MainWindow? MainWin { get; private set; }

    private readonly int? _portOverride;

    public ConsoleApplication(int? portOverride = null)
    {
        _portOverride = portOverride;
        Config = AppConfig.Load();
        Ctl = new ReimsCtlClient(Config.ResolvedReimsCtl());
        Clipboard = new X11ClipboardBackend(imageToPngConverter: ImageConverter.ConvertToPng);

        App = Adw.Application.New("io.reims.Console", Gio.ApplicationFlags.FlagsNone);
        App.OnActivate += (_, _) => OnActivate();
        App.OnShutdown += (_, _) => OnShutdown();
    }

    private void OnActivate()
    {
        if (Bridge is null)
        {
            try
            {
                var vms = Ctl.ListVmsAsync().GetAwaiter().GetResult();
                foreach (var vm in vms)
                    Config.EnsureVm(vm.Name);
                Config.Save();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Initial VM discovery warning: {ex.Message}");
            }

            try
            {
                Clipboard.Start();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"X11 clipboard unavailable: {ex.Message}");
            }

            Bridge = new HostBridgeServer(Config, Clipboard, _portOverride ?? Config.BridgePort);
            Bridge.Start();
            Console.WriteLine($"Host Bridge listening on 127.0.0.1:{Bridge.Port}");
        }

        MainWin ??= new MainWindow(App, Config, Ctl, Bridge);
        MainWin.Present();
    }

    private void OnShutdown()
    {
        var bridge = Bridge;
        Bridge = null;
        if (bridge is not null)
        {
            try
            {
                Task.Run(() => bridge.StopAsync()).Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Best effort bounded shutdown so GTK exits immediately
            }
        }
        Clipboard.Dispose();
    }

    public int Run()
    {
        void RequestQuit(PosixSignalContext ctx)
        {
            ctx.Cancel = true;
            GLib.Functions.IdleAdd(0, () =>
            {
                MainWin?.Window.Close();
                App.Quit();
                return false;
            });
        }

        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, RequestQuit);
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, RequestQuit);
        return App.RunWithSynchronizationContext([]);
    }
}
