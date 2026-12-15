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
        StartupTrace.Log("app ctor start");
        _portOverride = portOverride;
        Config = AppConfig.Load();
        Ctl = new ReimsCtlClient(Config.ResolvedReimsCtl());
        Clipboard = new X11ClipboardBackend(imageToPngConverter: ImageConverter.ConvertToPng);

        App = Adw.Application.New("io.reims.Console", Gio.ApplicationFlags.FlagsNone);
        App.OnActivate += (_, _) => OnActivate();
        App.OnShutdown += (_, _) => OnShutdown();
        StartupTrace.Log("app ctor done");
    }

    private void OnActivate()
    {
        StartupTrace.Log("activate start");
        if (Bridge is null)
        {
            try
            {
                Clipboard.Start();
            StartupTrace.Log("clipboard started");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"X11 clipboard unavailable: {ex.Message}");
            }

            Bridge = new HostBridgeServer(Config, Clipboard, _portOverride ?? Config.BridgePort);
            StartupTrace.Log("bridge created");
            Bridge.Start();
            StartupTrace.Log($"bridge started port {Bridge.Port}");
            Console.WriteLine($"Host Bridge listening on 127.0.0.1:{Bridge.Port}");
        }

        if (MainWin is null)
        {
            StartupTrace.Log("main window ctor start");
            MainWin = new MainWindow(App, Config, Ctl, Bridge);
            StartupTrace.Log("main window ctor done");
        }
        MainWin.Present();
        StartupTrace.Log("main window presented");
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
