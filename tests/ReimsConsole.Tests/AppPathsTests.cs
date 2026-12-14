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
}
