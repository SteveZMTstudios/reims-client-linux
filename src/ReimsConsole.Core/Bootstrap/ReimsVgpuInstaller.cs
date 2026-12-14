using System.Diagnostics;
using ReimsConsole.Core.Config;

namespace ReimsConsole.Core.Bootstrap;

public sealed record BootstrapCommand(
    string Program,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    bool IsClone = false);

/// <summary>
/// One-click bootstrap for the upstream reims-vgpu tools. It clones the public
/// repository and runs its own installer; the user never has to open a terminal.
/// </summary>
public static class ReimsVgpuInstaller
{
    public const string RepositoryUrl = "https://github.com/steelbrain/reims-vgpu";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(45);

    public static string DefaultCheckoutDirectory =>
        Path.Combine(AppPaths.HomeDir, ".local", "share", "reims-console", "bootstrap", "reims-vgpu");

    public static bool IsInstalled(string? ctlPath, string? utilPath) =>
        IsExecutable(ctlPath) && IsExecutable(utilPath);

    private static bool IsExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;
        if (OperatingSystem.IsWindows())
            return true;
        try
        {
            return File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute);
        }
        catch (PlatformNotSupportedException)
        {
            return true;
        }
    }

    public static IReadOnlyList<BootstrapCommand> BuildPlan(string checkoutDirectory)
    {
        if (string.IsNullOrWhiteSpace(checkoutDirectory))
            throw new ArgumentException("checkoutDirectory is required", nameof(checkoutDirectory));

        var plan = new List<BootstrapCommand>();
        if (!Directory.Exists(Path.Combine(checkoutDirectory, ".git")))
            plan.Add(new BootstrapCommand("git", ["clone", "--depth", "1", RepositoryUrl, checkoutDirectory], IsClone: true));
        plan.Add(new BootstrapCommand("bash", ["scripts/install-ctl.sh"], checkoutDirectory));
        return plan;
    }

    public static async Task RunAsync(
        IReadOnlyList<BootstrapCommand> plan,
        IProgress<string>? log = null,
        CancellationToken ct = default,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var timeoutCts = new CancellationTokenSource(timeout ?? DefaultTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var token = linked.Token;

        var freshClone = plan.Count > 0 && plan[0].IsClone;
        if (freshClone)
        {
            var target = plan[0].Arguments[^1];
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            {
                throw new InvalidOperationException(
                    $"安装目录已存在且不是本程序创建的克隆：{target}。请先移除它再重试。");
            }
        }

        try
        {
            foreach (var command in plan)
            {
                token.ThrowIfCancellationRequested();
                log?.Report($"$ {command.Program} {string.Join(' ', command.Arguments)}");
                await RunCommandAsync(command, log, token);
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"安装超时（{timeout ?? DefaultTimeout}）");
        }
    }

    private static async Task RunCommandAsync(
        BootstrapCommand command,
        IProgress<string>? log,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(command.Program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in command.Arguments)
            psi.ArgumentList.Add(arg);
        if (!string.IsNullOrWhiteSpace(command.WorkingDirectory))
            psi.WorkingDirectory = command.WorkingDirectory;

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 {command.Program}");
        proc.StandardInput.Close();
        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // best effort
            }
        });

        var stderr = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        while (true)
        {
            var line = await proc.StandardOutput.ReadLineAsync(ct);
            if (line is null)
                break;
            if (!string.IsNullOrWhiteSpace(line))
                log?.Report(line);
        }
        await proc.WaitForExitAsync(ct);
        var err = (await stderr).Trim();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrEmpty(err)
                    ? $"{command.Program} 退出码 {proc.ExitCode}"
                    : err);
        }
    }
}
