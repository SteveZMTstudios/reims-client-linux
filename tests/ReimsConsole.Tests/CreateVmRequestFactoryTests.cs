using ReimsConsole.Core.Vm;
using Xunit;

namespace ReimsConsole.Tests;

public sealed class CreateVmRequestFactoryTests
{
    [Fact]
    public void MapsCatalogDownloadAndLocalSelections()
    {
        var download = CreateVmRequestFactory.BuildSource(new VmSourceSelection(
            VmCreateSourceKind.OfflineInstaller,
            CatalogVersionOrSlug: "26.7.3"));
        Assert.Equal("preflight", download.Name);
        Assert.Null(download.InstallerPath);
        Assert.Equal("26.7.3", download.MacOsVersion);

        var cached = CreateVmRequestFactory.BuildSource(new VmSourceSelection(
            VmCreateSourceKind.OnlineInstaller,
            CatalogLocalPath: "/tmp/online.dmg"));
        Assert.Equal("/tmp/online.dmg", cached.InstallerPath);
        Assert.Null(cached.MacOsVersion);

        var local = CreateVmRequestFactory.BuildSource(new VmSourceSelection(
            VmCreateSourceKind.LocalInstaller,
            PickedFilePath: "/tmp/local.img"));
        Assert.Equal("/tmp/local.img", local.InstallerPath);
        Assert.Null(local.MacOsVersion);
    }

    [Fact]
    public void MapsIpswSelection()
    {
        var latest = CreateVmRequestFactory.BuildSource(new VmSourceSelection(VmCreateSourceKind.Ipsw));
        Assert.Equal("latest", latest.IpswPath);
        Assert.Null(latest.InstallerPath);
        Assert.Null(latest.DiskPath);

        var local = CreateVmRequestFactory.BuildSource(new VmSourceSelection(
            VmCreateSourceKind.Ipsw,
            IpswPath: "/tmp/UniversalMac.ipsw"));
        Assert.Equal("/tmp/UniversalMac.ipsw", local.IpswPath);
    }

    [Fact]
    public void MapsImportDiskWithoutInstallerOrLanguage()
    {
        var request = CreateVmRequestFactory.Build(
            "mac-import",
            new VmSourceSelection(
                VmCreateSourceKind.ImportDisk,
                PickedFilePath: "/tmp/disk.qcow2",
                PickedOpenCorePath: "/tmp/oc/opencore.qcow2"),
            cpus: 6,
            memory: "8G",
            diskSize: "128G",
            diskMode: "in-place",
            prevLang: "zh-Hans:252",
            networkEnabled: true);

        Assert.Equal("mac-import", request.Name);
        Assert.Equal("/tmp/disk.qcow2", request.DiskPath);
        Assert.Equal("in-place", request.DiskMode);
        Assert.Equal("/tmp/oc/opencore.qcow2", request.OpenCorePath);
        Assert.Null(request.InstallerPath);
        Assert.Null(request.MacOsVersion);
        Assert.Null(request.PrevLang);
        Assert.True(request.NetworkEnabled);
    }

    [Fact]
    public void MapsInstallerFieldsIncludingOfflineNetworkDefault()
    {
        var request = CreateVmRequestFactory.Build(
            "mac-off",
            new VmSourceSelection(
                VmCreateSourceKind.OfflineInstaller,
                CatalogLocalPath: "/tmp/offline.img"),
            cpus: 8,
            memory: "6G",
            diskSize: "96G",
            diskMode: "copy",
            prevLang: "zh-Hans:252",
            networkEnabled: false);

        Assert.Equal("/tmp/offline.img", request.InstallerPath);
        Assert.Equal("zh-Hans:252", request.PrevLang);
        Assert.False(request.NetworkEnabled);
        Assert.Null(request.DiskPath);
    }
}
