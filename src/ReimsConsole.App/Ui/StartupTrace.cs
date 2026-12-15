using System.Diagnostics;

namespace ReimsConsole.App.Ui;

internal static class StartupTrace
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();
    public static void Log(string message)
    {
        if (Environment.GetEnvironmentVariable("REIMS_STARTUP_TRACE") == "1")
            Console.Error.WriteLine($"[startup {Watch.ElapsedMilliseconds,5}ms] {message}");
    }
}
