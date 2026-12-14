using ReimsConsole.Core.Bootstrap;
using Xunit;

namespace ReimsConsole.Tests;

public sealed class BootstrapTests
{
    [Fact]
    public void BuildsDesktopEntryWithExecAndIcon()
    {
        var entry = DesktopIntegration.BuildDesktopEntry(
            "/home/u/.local/share/reims-console/reims-console",
            "/home/u/.local/share/icons/reims-macos.svg");

        Assert.Contains("Type=Application", entry);
        Assert.Contains("Exec=\"/home/u/.local/share/reims-console/reims-console\"", entry);
        Assert.Contains("Icon=\"/home/u/.local/share/icons/reims-macos.svg\"", entry);
        Assert.Contains("Terminal=false", entry);
        Assert.EndsWith("\n", entry, StringComparison.Ordinal);
    }

    [Fact]
    public void EscapesDesktopEntryExecAndIconValues()
    {
        var entry = DesktopIntegration.BuildDesktopEntry(
            "/home/u/My Apps/reims%console",
            "/home/u/icons/reims%console.svg");

        Assert.Contains("Exec=\"/home/u/My Apps/reims%%console\"", entry);
        Assert.Contains("Icon=\"/home/u/icons/reims%console.svg\"", entry);

        var shellish = DesktopIntegration.BuildDesktopEntry("/home/u/$HOME/`x`", "/home/u/i.svg");
        Assert.Contains("Exec=\"/home/u/\\$HOME/\\`x\\`\"", shellish);
    }

    [Fact]
    public void InstallsBundleDesktopEntryAndLauncher()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Directory.CreateTempSubdirectory("reims_desktop_").FullName;
        try
        {
            var source = Path.Combine(root, "bundle");
            Directory.CreateDirectory(source);
            var exe = Path.Combine(source, "reims-console");
            File.WriteAllText(exe, "#!/bin/sh\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(source, "reims-macos.svg"), "<svg/>");
            var config = Path.Combine(source, "config.json");
            File.WriteAllText(config, "{}");
            File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var home = Path.Combine(root, "home");
            var staleShare = Path.Combine(home, ".local", "share", "reims-console");
            Directory.CreateDirectory(staleShare);
            File.WriteAllText(Path.Combine(staleShare, "stale.txt"), "old");

            var result = DesktopIntegration.Install(source, home);
            Assert.False(File.Exists(Path.Combine(staleShare, "stale.txt")));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(home, ".local", "share", "reims-console", "config.json")));

            Assert.True(File.Exists(result.BinaryPath));
            Assert.True(File.Exists(result.DesktopFilePath));
            Assert.True(File.Exists(result.IconPath));
            Assert.True(File.Exists(Path.Combine(home, ".local", "bin", "reims-console")));

            var entry = File.ReadAllText(result.DesktopFilePath);
            Assert.Contains($"Exec=\"{result.BinaryPath}\"", entry);
            Assert.Contains($"Icon=\"{result.IconPath}\"", entry);

            var mode = File.GetUnixFileMode(result.BinaryPath);
            Assert.True(mode.HasFlag(UnixFileMode.UserExecute));

            var removed = DesktopIntegration.Uninstall(home);
            Assert.NotEmpty(removed.Removed);
            Assert.Empty(removed.Failed);
            Assert.False(File.Exists(result.DesktopFilePath));
            Assert.False(Directory.Exists(result.ShareDirectory));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RefusesToUninstallWhileRunningFromTheInstalledDirectory()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Directory.CreateTempSubdirectory("reims_desktop_refuse_").FullName;
        try
        {
            var home = Path.Combine(root, "home");
            var share = Path.Combine(home, ".local", "share", "reims-console");
            Directory.CreateDirectory(share);
            File.WriteAllText(Path.Combine(share, "reims-console"), "#!/bin/sh\n");

            var result = DesktopIntegration.Uninstall(home, share);
            Assert.True(result.Refused);
            Assert.Empty(result.Removed);
            Assert.True(File.Exists(Path.Combine(share, "reims-console")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ReinstallingFromTheInstalledDirectoryDoesNotDeleteItself()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Directory.CreateTempSubdirectory("reims_desktop_self_").FullName;
        try
        {
            var home = Path.Combine(root, "home");
            var share = Path.Combine(home, ".local", "share", "reims-console");
            Directory.CreateDirectory(share);
            var exe = Path.Combine(share, "reims-console");
            File.WriteAllText(exe, "#!/bin/sh\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(share, "reims-macos.svg"), "<svg/>");

            var result = DesktopIntegration.Install(share, home);
            Assert.True(File.Exists(result.BinaryPath));
            Assert.True(File.Exists(result.DesktopFilePath));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PlansCloneThenInstallerAndReusesAnExistingCheckout()
    {
        var root = Directory.CreateTempSubdirectory("reims_bootstrap_").FullName;
        try
        {
            var checkout = Path.Combine(root, "reims-vgpu");
            var fresh = ReimsVgpuInstaller.BuildPlan(checkout);
            Assert.Equal(2, fresh.Count);
            Assert.Equal("git", fresh[0].Program);
            Assert.Contains(ReimsVgpuInstaller.RepositoryUrl, fresh[0].Arguments);
            Assert.Equal("bash", fresh[1].Program);
            Assert.Equal(checkout, fresh[1].WorkingDirectory);

            Directory.CreateDirectory(Path.Combine(checkout, ".git"));
            var reuse = ReimsVgpuInstaller.BuildPlan(checkout);
            Assert.Single(reuse);
            Assert.Equal("scripts/install-ctl.sh", reuse[0].Arguments[0]);
            Assert.Equal(checkout, reuse[0].WorkingDirectory);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RefusesToCloneOverANonEmptyForeignDirectory()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Directory.CreateTempSubdirectory("reims_bootstrap_guard_").FullName;
        try
        {
            var target = Path.Combine(root, "existing");
            Directory.CreateDirectory(target);
            var precious = Path.Combine(target, "user-data.txt");
            await File.WriteAllTextAsync(precious, "keep me");

            var plan = ReimsVgpuInstaller.BuildPlan(target);
            Assert.Equal("git", plan[0].Program);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReimsVgpuInstaller.RunAsync(plan));
            Assert.True(File.Exists(precious));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TimesOutHungBootstrapCommand()
    {
        if (OperatingSystem.IsWindows())
            return;

        var plan = new[] { new BootstrapCommand("bash", ["-c", "sleep 5"]) };
        await Assert.ThrowsAsync<TimeoutException>(() =>
            ReimsVgpuInstaller.RunAsync(plan, null, default, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task ClosesStdinSoInteractiveScriptsDoNotHang()
    {
        if (OperatingSystem.IsWindows())
            return;

        var capture = new CaptureProgress();
        var plan = new[] { new BootstrapCommand("bash", ["-c", "read x; echo stdin-eof"]) };
        await ReimsVgpuInstaller.RunAsync(plan, capture, default, TimeSpan.FromSeconds(10));
        Assert.Contains("stdin-eof", capture.Lines);
    }

    [Fact]
    public void DetectsInstalledTools()
    {
        Assert.False(ReimsVgpuInstaller.IsInstalled(null, null));
        Assert.False(ReimsVgpuInstaller.IsInstalled("/no/such/reims-ctl", null));
        Assert.False(ReimsVgpuInstaller.IsInstalled("/no/such/reims-ctl", "/no/such/reims-util"));

        var root = Directory.CreateTempSubdirectory("reims_tools_").FullName;
        try
        {
            var ctl = Path.Combine(root, "reims-ctl");
            var util = Path.Combine(root, "reims-util");
            File.WriteAllText(ctl, "");
            File.WriteAllText(util, "");
            Assert.False(ReimsVgpuInstaller.IsInstalled(ctl, util));

            if (!OperatingSystem.IsWindows())
            {
                var exec = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                File.SetUnixFileMode(ctl, exec);
                File.SetUnixFileMode(util, exec);
            }
            Assert.True(ReimsVgpuInstaller.IsInstalled(ctl, util));
            File.Delete(util);
            Assert.False(ReimsVgpuInstaller.IsInstalled(ctl, util));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RunsBootstrapCommandsAndReportsOutput()
    {
        if (OperatingSystem.IsWindows())
            return;

        var capture = new CaptureProgress();
        var plan = new[]
        {
            new BootstrapCommand("bash", ["-c", "echo bootstrap-ok"]),
        };

        await ReimsVgpuInstaller.RunAsync(plan, capture);
        Assert.Contains("bootstrap-ok", capture.Lines);
    }

    private sealed class CaptureProgress : IProgress<string>
    {
        public List<string> Lines { get; } = [];
        public void Report(string value) => Lines.Add(value);
    }
}
