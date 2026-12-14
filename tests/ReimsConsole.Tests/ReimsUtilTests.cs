using ReimsConsole.Core.Vm;
using Xunit;

namespace ReimsConsole.Tests;

public sealed class ReimsUtilTests
{
    [Fact]
    public void ParsesOfflineInstallerCatalogJsonLines()
    {
        const string sample = """
            {"event":"step","message":"Reading Apple's software update catalog"}
            {"event":"step","message":"Reading each installer's details"}
            {"event":"done","result":[{"product":"142-54128","title":"macOS Tahoe","version":"26.7.3","build":"25G342","posted":"2026-11-16","size":18388869343},{"product":"142-54123","title":"macOS Sequoia","version":"15.8.3","build":"24H241","posted":"2026-11-16","size":15667278673}]}
            """;

        var list = ReimsUtilClient.ParseOfflineListJson(sample);
        Assert.Equal(2, list.Count);
        Assert.Equal("macOS Tahoe", list[0].Title);
        Assert.Equal("26.7.3", list[0].Version);
        Assert.Equal("25G342", list[0].Build);
        Assert.Equal("macOS-Tahoe-26.7.3-25G342-offline-installer.img", list[0].ExpectedFileName);
        Assert.Equal("15.8.3", list[1].Version);
    }

    [Fact]
    public void ParsesOnlineInstallerCatalogJsonLines()
    {
        const string sample = """
            {"event":"done","result":[{"name":"macOS Tahoe 26","slug":"tahoe","board_id":"Mac-CFF7D910A743CAAF"},{"name":"macOS Sequoia 15","slug":"sequoia","board_id":"Mac-7BA5B2D9E42DDD94"}]}
            """;

        var list = ReimsUtilClient.ParseOnlineListJson(sample);
        Assert.Equal(2, list.Count);
        Assert.Equal("tahoe", list[0].Slug);
        Assert.Equal("macOS Tahoe 26", list[0].Name);
        Assert.Equal("sequoia", list[1].Slug);
    }

    [Fact]
    public void ParsesProgressAndFallbackLinesSafely()
    {
        var step = ReimsUtilClient.ParseProgressLine("""{"event":"step","message":"Downloading InstallAssistant.pkg"}""");
        Assert.NotNull(step);
        Assert.Equal("step", step.Event);
        Assert.Equal("Downloading InstallAssistant.pkg", step.Message);

        var prog = ReimsUtilClient.ParseProgressLine("""{"event":"progress","done":5242880,"total":10485760}""");
        Assert.NotNull(prog);
        Assert.Equal("progress", prog.Event);
        Assert.Equal(5242880L, prog.BytesDone);
        Assert.Equal(10485760L, prog.BytesTotal);

        var done = ReimsUtilClient.ParseProgressLine("""{"event":"done","result":{"title":"macOS Tahoe 26","image":"/tmp/macOS-Tahoe.img"}}""");
        Assert.NotNull(done);
        Assert.Equal("done", done.Event);
        Assert.Equal("/tmp/macOS-Tahoe.img", done.OutputPath);

        var offlineDone = ReimsUtilClient.ParseProgressLine("""{"event":"done","result":{"installer":{"version":"15.8.3"},"image":"/tmp/macOS-Sequoia.img"}}""");
        Assert.NotNull(offlineDone);
        Assert.Equal("/tmp/macOS-Sequoia.img", offlineDone.OutputPath);

        var err = ReimsUtilClient.ParseProgressLine("""{"event":"error","message":"network timeout"}""");
        Assert.NotNull(err);
        Assert.Equal("error", err.Event);
        Assert.Equal("network timeout", err.Message);

        var plain = ReimsUtilClient.ParseProgressLine("plain stdout line");
        Assert.NotNull(plain);
        Assert.Equal("log", plain.Event);
        Assert.Equal("plain stdout line", plain.Message);
    }

    [Fact]
    public async Task DownloadInstallerUsesPayloadImageInsteadOfNewestFile()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        var dir = Directory.CreateTempSubdirectory("reims_util_image_").FullName;
        try
        {
            var outDir = Path.Combine(dir, "out");
            Directory.CreateDirectory(outDir);
            var requested = Path.Combine(outDir, "macOS-Sequoia-15.8.3-offline-installer.img");
            var newer = Path.Combine(outDir, "macOS-Tahoe-26.7.3-offline-installer.img");
            await File.WriteAllTextAsync(requested, "requested");
            await File.WriteAllTextAsync(newer, "newer");
            File.SetLastWriteTimeUtc(requested, DateTime.UtcNow.AddMinutes(-5));
            File.SetLastWriteTimeUtc(newer, DateTime.UtcNow);

            var stub = Path.Combine(dir, "stub-util.sh");
            await File.WriteAllTextAsync(
                stub,
                "#!/bin/sh\n" +
                "cat <<'EOF'\n" +
                $"{{\"event\":\"done\",\"result\":{{\"installer\":{{\"version\":\"15.8.3\"}},\"image\":\"{requested}\"}}}}\n" +
                "EOF\n");
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var client = new ReimsUtilClient(stub);
            var result = await client.DownloadInstallerAsync(offline: true, "sequoia", outDir);
            Assert.Equal(requested, result);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task DownloadInstallerThrowsWhenStubProducesNoImageFile()
    {
        var dir = Directory.CreateTempSubdirectory("reims_util_stub_").FullName;
        try
        {
            var stub = Path.Combine(dir, "stub-util.sh");
            await File.WriteAllTextAsync(stub, "#!/bin/sh\necho '{\"event\":\"done\"}'\nexit 0\n");
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var outDir = Path.Combine(dir, "out");
            var client = new ReimsUtilClient(stub);
            await Assert.ThrowsAsync<ReimsCtlException>(() =>
                client.DownloadInstallerAsync(offline: true, "26.7.3", outDir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
