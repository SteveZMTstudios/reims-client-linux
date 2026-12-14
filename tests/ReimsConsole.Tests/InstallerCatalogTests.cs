using ReimsConsole.Core.Vm;
using Xunit;

namespace ReimsConsole.Tests;

public sealed class InstallerCatalogTests
{
    private static DownloadedInstaller Download(string name) => new(name, "1 GB", "", $"/tmp/{name}");

    [Fact]
    public void ReusableDownloadsExcludePartialAndWrongKind()
    {
        var downloads = new[]
        {
            Download("macOS-Sequoia-15.8.3-offline-installer.img"),
            Download("macOS-Tahoe-26.7.3-offline-installer.img.part"),
            Download("macOS-Sequoia-online-installer.dmg"),
            Download("macOS-Tahoe-online-installer.dmg.part"),
            Download("notes.txt"),
        };

        var offline = InstallerCatalog.ReusableDownloads(downloads, VmCreateSourceKind.OfflineInstaller).ToList();
        Assert.Equal(["macOS-Sequoia-15.8.3-offline-installer.img"], offline.Select(d => d.Name));

        var online = InstallerCatalog.ReusableDownloads(downloads, VmCreateSourceKind.OnlineInstaller).ToList();
        Assert.Equal(["macOS-Sequoia-online-installer.dmg"], online.Select(d => d.Name));

        var local = InstallerCatalog.ReusableDownloads(downloads, VmCreateSourceKind.LocalInstaller).ToList();
        Assert.Empty(local);
    }

    [Fact]
    public void ReusableDownloadRejectsEmptyAndPartialNames()
    {
        Assert.False(InstallerCatalog.IsReusableDownload(Download(""), VmCreateSourceKind.OfflineInstaller));
        Assert.False(InstallerCatalog.IsReusableDownload(Download("x.part"), VmCreateSourceKind.OfflineInstaller));
        Assert.False(InstallerCatalog.IsReusableDownload(Download("macOS-offline-installer.img.PART"),
            VmCreateSourceKind.OfflineInstaller));
        Assert.True(InstallerCatalog.IsReusableDownload(Download("macOS-offline-installer.img"),
            VmCreateSourceKind.OfflineInstaller));
    }
}
