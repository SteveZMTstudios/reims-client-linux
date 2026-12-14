using ReimsConsole.Core.Config;
using Xunit;

namespace ReimsConsole.Tests;

public sealed class AppPathsTests
{
    [Fact]
    public void ResolvesReimsCtlDataDirLikeTheCli()
    {
        var home = Path.Combine(Path.GetTempPath(), "reims-home");

        Assert.Equal(
            Path.GetFullPath("/tmp/reims-data"),
            AppPaths.ResolveReimsCtlDataDir("/tmp/reims-data", "/tmp/xdg-data", home));

        Assert.Equal(
            Path.Combine("/tmp/xdg-data", "reims-ctl"),
            AppPaths.ResolveReimsCtlDataDir(null, "/tmp/xdg-data", home));

        Assert.Equal(
            Path.Combine(home, ".local", "share", "reims-ctl"),
            AppPaths.ResolveReimsCtlDataDir(null, "relative/xdg", home));

        Assert.Equal(
            Path.Combine(home, ".local", "share", "reims-ctl"),
            AppPaths.ResolveReimsCtlDataDir("  ", null, home));
    }

    [Fact]
    public void DetectsExecutableReimsRestoreBesideCtl()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Directory.CreateTempSubdirectory("reims_restore_detect_").FullName;
        try
        {
            var ctl = Path.Combine(root, "reims-ctl");
            var restore = Path.Combine(root, "reims-restore");
            File.WriteAllText(ctl, "");
            File.WriteAllText(restore, "");
            Assert.NotEqual(restore, AppPaths.DetectReimsRestore(ctl));

            File.SetUnixFileMode(restore, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.Equal(restore, AppPaths.DetectReimsRestore(ctl));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
