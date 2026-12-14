using ReimsConsole.Core.Config;
using ReimsConsole.Core.Vm;
using Xunit;

namespace ReimsConsole.Tests;

public sealed class CreateVmPlanTests
{
    [Fact]
    public void ValidatesVmNames()
    {
        Assert.True(CreateVmPlan.IsValidName("mac-2"));
        Assert.True(CreateVmPlan.IsValidName("mac.2"));
        Assert.True(CreateVmPlan.IsValidName(" mac_2 "));
        Assert.False(CreateVmPlan.IsValidName(null));
        Assert.False(CreateVmPlan.IsValidName(""));
        Assert.False(CreateVmPlan.IsValidName(".."));
        Assert.False(CreateVmPlan.IsValidName("."));
        Assert.False(CreateVmPlan.IsValidName("-mac"));
        Assert.False(CreateVmPlan.IsValidName("mac/2"));
        Assert.False(CreateVmPlan.IsValidName(new string('a', 65)));
    }

    [Fact]
    public void ResolvesTargetDirectoryWithoutDoubleNesting()
    {
        Assert.Equal(
            Path.GetFullPath(Path.Combine(AppPaths.DefaultVmsDir, "mac-2")),
            CreateVmPlan.ResolveTargetDirectory("mac-2", null));
        Assert.Equal(
            Path.GetFullPath("/mnt/ssd/vms/mac-2"),
            CreateVmPlan.ResolveTargetDirectory("mac-2", "/mnt/ssd/vms/"));

        var tmp = Directory.CreateTempSubdirectory("reims_vmdir_").FullName;
        try
        {
            var emptyNamed = Path.Combine(tmp, "mac-2");
            Directory.CreateDirectory(emptyNamed);
            Assert.Equal(emptyNamed, CreateVmPlan.ResolveTargetDirectory("mac-2", emptyNamed));

            File.WriteAllText(Path.Combine(emptyNamed, "existing.txt"), "hi");
            Assert.Equal(
                Path.Combine(emptyNamed, "mac-2"),
                CreateVmPlan.ResolveTargetDirectory("mac-2", emptyNamed));

            var leftoverNamed = Path.Combine(tmp, "mac-3");
            Directory.CreateDirectory(leftoverNamed);
            File.WriteAllText(Path.Combine(leftoverNamed, ".reims-ctl-creating"), "");
            File.WriteAllText(Path.Combine(leftoverNamed, "disk.qcow2"), "x");
            Assert.Equal(leftoverNamed, CreateVmPlan.ResolveTargetDirectory("mac-3", leftoverNamed));
        }
        finally
        {
            Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void BuildsArgumentsForOfflineOnlineLocalAndImport()
    {
        var root = Directory.CreateTempSubdirectory("reims_plan_args_").FullName;
        try
        {
            var baseDir = Path.Combine(root, "vms");
            Directory.CreateDirectory(baseDir);
            var offline = Path.Combine(root, "offline.img");
            File.WriteAllText(offline, "x");
            var local = Path.Combine(root, "local.dmg");
            File.WriteAllText(local, "x");
            var disk = Path.Combine(root, "disk.qcow2");
            File.WriteAllText(disk, "x");
            var ocDir = Path.Combine(root, "oc");
            Directory.CreateDirectory(ocDir);
            var oc = Path.Combine(ocDir, "opencore.qcow2");
            File.WriteAllText(oc, "x");
            File.WriteAllText(Path.Combine(ocDir, "OVMF_CODE.fd"), "x");
            File.WriteAllText(Path.Combine(ocDir, "OVMF_VARS.fd"), "x");

            var offlinePlan = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = " mac-off ",
                Cpus = 8,
                Memory = "8G",
                DiskSize = "128G",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                InstallerPath = offline,
                PrevLang = "zh-Hans:252",
                NetworkEnabled = false,
            }, baseDir);
            Assert.Equal("mac-off", offlinePlan.Name);
            Assert.Equal(
                [
                    "create", "mac-off",
                    "--dir", Path.Combine(baseDir, "mac-off"),
                    "--cpus", "8", "--memory", "8G", "--disk-size", "128G",
                    "--installer", offline, "--prev-lang", "zh-Hans:252", "--network", "false",
                ],
                offlinePlan.ToArgs());

            var onlinePlan = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-on",
                Cpus = 4,
                Memory = "6G",
                DiskSize = "96G",
                SourceKind = VmCreateSourceKind.OnlineInstaller,
                MacOsVersion = "tahoe",
                NetworkEnabled = true,
            }, baseDir);
            Assert.Equal(
                [
                    "create", "mac-on",
                    "--dir", Path.Combine(baseDir, "mac-on"),
                    "--cpus", "4", "--memory", "6G", "--disk-size", "96G", "--macos", "tahoe",
                ],
                onlinePlan.ToArgs());

            var localPlan = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-local",
                SourceKind = VmCreateSourceKind.LocalInstaller,
                InstallerPath = local,
                DiskSize = "64G",
            }, baseDir);
            Assert.Contains("--installer", localPlan.ToArgs());
            Assert.Contains(local, localPlan.ToArgs());
            Assert.DoesNotContain("--network", localPlan.ToArgs());

            var importPlan = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-imp",
                Cpus = 6,
                Memory = "8G",
                SourceKind = VmCreateSourceKind.ImportDisk,
                DiskPath = disk,
                DiskMode = "in-place",
                OpenCorePath = oc,
                NetworkEnabled = true,
            }, baseDir);
            Assert.Equal(
                [
                    "create", "mac-imp",
                    "--dir", Path.Combine(baseDir, "mac-imp"),
                    "--cpus", "6", "--memory", "8G",
                    "--disk", disk, "--disk-mode", "in-place", "--opencore", oc,
                ],
                importPlan.ToArgs());

            var ipswPlan = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-arm",
                Cpus = 8,
                Memory = "16G",
                DiskSize = "256G",
                SourceKind = VmCreateSourceKind.Ipsw,
                IpswPath = "latest",
            }, baseDir);
            Assert.Equal(
                [
                    "create", "mac-arm",
                    "--dir", Path.Combine(baseDir, "mac-arm"),
                    "--cpus", "8", "--memory", "16G", "--disk-size", "256G", "--ipsw", "latest",
                ],
                ipswPlan.ToArgs());

            var localIpsw = Path.Combine(root, "UniversalMac.ipsw");
            File.WriteAllText(localIpsw, "x");
            var localIpswPlan = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-arm-local",
                SourceKind = VmCreateSourceKind.Ipsw,
                IpswPath = localIpsw,
            }, baseDir);
            Assert.Contains(localIpsw, localIpswPlan.ToArgs());
            Assert.Contains("--ipsw", localIpswPlan.ToArgs());

            var versionPlan = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-arm-version",
                SourceKind = VmCreateSourceKind.Ipsw,
                IpswPath = "26B131",
            }, baseDir);
            Assert.Contains("26B131", versionPlan.ToArgs());

            var clone = importPlan.Request;
            clone.Name = "changed";
            Assert.Equal(Path.Combine(baseDir, "mac-imp"), importPlan.TargetDirectory);
            Assert.Contains(Path.Combine(baseDir, "mac-imp"), importPlan.ToArgs());
            Assert.Contains("mac-imp", importPlan.ToArgs());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void BuildsOfflineMacOsArgsAndReplacesThemWithInstallerArgs()
    {
        var root = Directory.CreateTempSubdirectory("reims_plan_download_").FullName;
        try
        {
            var baseDir = Path.Combine(root, "vms");
            Directory.CreateDirectory(baseDir);
            var installer = Path.Combine(root, "downloaded.img");
            File.WriteAllText(installer, "x");

            var preDownload = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-off",
                Cpus = 6,
                Memory = "8G",
                DiskSize = "96G",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                MacOsVersion = "latest",
                PrevLang = "zh-Hans:252",
                NetworkEnabled = false,
            }, baseDir);
            Assert.Contains("--macos", preDownload.ToArgs());
            Assert.Contains("--offline", preDownload.ToArgs());

            var final = preDownload.WithInstaller(installer);
            Assert.Equal(preDownload.TargetDirectory, final.TargetDirectory);
            Assert.Equal(
                [
                    "create", "mac-off",
                    "--dir", Path.Combine(baseDir, "mac-off"),
                    "--cpus", "6", "--memory", "8G", "--disk-size", "96G",
                    "--installer", installer, "--prev-lang", "zh-Hans:252", "--network", "false",
                ],
                final.ToArgs());

            var namedBase = Path.Combine(root, "mac-named");
            Directory.CreateDirectory(namedBase);
            var namedPlan = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-named",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                MacOsVersion = "latest",
            }, namedBase);
            Assert.Equal(namedBase, namedPlan.WithInstaller(installer).TargetDirectory);
            File.WriteAllText(Path.Combine(namedBase, "late.txt"), "x");
            Assert.Throws<InvalidOperationException>(() => namedPlan.WithInstaller(installer));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RejectsBadTargetsSourcesOpenCoreAndConflicts()
    {
        var root = Directory.CreateTempSubdirectory("reims_plan_bad_").FullName;
        try
        {
            var baseDir = Path.Combine(root, "vms");
            Directory.CreateDirectory(baseDir);
            var disk = Path.Combine(root, "disk.qcow2");
            File.WriteAllText(disk, "x");
            var installer = Path.Combine(root, "installer.img");
            File.WriteAllText(installer, "x");
            var ocDir = Path.Combine(root, "oc");
            Directory.CreateDirectory(ocDir);
            var oc = Path.Combine(ocDir, "opencore.qcow2");
            File.WriteAllText(oc, "x");
            File.WriteAllText(Path.Combine(ocDir, "OVMF_CODE.fd"), "x");
            File.WriteAllText(Path.Combine(ocDir, "OVMF_VARS.fd"), "x");

            Assert.Throws<ArgumentException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "..",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                MacOsVersion = "latest",
            }, baseDir));

            Assert.Throws<ArgumentException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = null!,
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                MacOsVersion = "latest",
            }, baseDir));

            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
            }, baseDir));

            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.LocalInstaller,
                InstallerPath = Path.Combine(root, "missing.img"),
            }, baseDir));

            var bothSources = Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                InstallerPath = installer,
                MacOsVersion = "tahoe",
            }, baseDir));
            Assert.Contains("not both", bothSources.Message);

            var langAndOpenCore = Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                MacOsVersion = "tahoe",
                PrevLang = "zh-Hans:252",
                OpenCorePath = oc,
            }, baseDir));
            Assert.Contains("PrevLang", langAndOpenCore.Message);

            var importInstaller = Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.ImportDisk,
                DiskPath = disk,
                InstallerPath = installer,
            }, baseDir));
            Assert.Contains("InstallerPath", importInstaller.Message);

            var importMacos = Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.ImportDisk,
                DiskPath = disk,
                MacOsVersion = "tahoe",
            }, baseDir));
            Assert.Contains("MacOsVersion", importMacos.Message);

            var importPrevLang = Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.ImportDisk,
                DiskPath = disk,
                PrevLang = "zh-Hans:252",
            }, baseDir));
            Assert.Contains("PrevLang", importPrevLang.Message);

            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                MacOsVersion = "latest",
            }, Path.Combine(root, "missing-base")));

            var existingVmBase = Path.Combine(root, "existing-vm");
            Directory.CreateDirectory(existingVmBase);
            File.WriteAllText(Path.Combine(existingVmBase, "vm.toml"), "x");
            var baseIsVm = Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                MacOsVersion = "latest",
            }, existingVmBase));
            Assert.Contains("itself a VM", baseIsVm.Message);

            var nonEmptyTarget = Path.Combine(baseDir, "mac-2");
            Directory.CreateDirectory(nonEmptyTarget);
            File.WriteAllText(Path.Combine(nonEmptyTarget, "a.txt"), "x");
            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.ImportDisk,
                DiskPath = disk,
            }, baseDir));

            var vmDir = Path.Combine(baseDir, "mac-3");
            Directory.CreateDirectory(vmDir);
            File.WriteAllText(Path.Combine(vmDir, "vm.toml"), "x");
            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.ValidateTargetDirectory(vmDir));

            var fileTarget = Path.Combine(root, "file");
            File.WriteAllText(fileTarget, "x");
            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.ValidateTargetDirectory(fileTarget));

            var parentFile = Path.Combine(root, "parent-file");
            File.WriteAllText(parentFile, "x");
            Assert.Throws<InvalidOperationException>(() =>
                CreateVmPlan.ValidateTargetDirectory(Path.Combine(parentFile, "vm")));

            var badOcDir = Path.Combine(root, "badoc");
            Directory.CreateDirectory(badOcDir);
            var badOc = Path.Combine(badOcDir, "opencore.qcow2");
            File.WriteAllText(badOc, "x");
            File.WriteAllText(Path.Combine(badOcDir, "OVMF_CODE.fd"), "x");
            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-4",
                SourceKind = VmCreateSourceKind.ImportDisk,
                DiskPath = disk,
                OpenCorePath = badOc,
            }, baseDir));

            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-arm",
                SourceKind = VmCreateSourceKind.Ipsw,
                IpswPath = Path.Combine(root, "missing.ipsw"),
            }, baseDir));

            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-arm",
                SourceKind = VmCreateSourceKind.Ipsw,
                IpswPath = "latest",
                InstallerPath = installer,
            }, baseDir));

            Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-off",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                MacOsVersion = "latest",
                IpswPath = "latest",
            }, baseDir));

            var partInstaller = Path.Combine(root, "installer.img.part");
            File.WriteAllText(partInstaller, "x");
            var partError = Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-part",
                SourceKind = VmCreateSourceKind.OfflineInstaller,
                InstallerPath = partInstaller,
            }, baseDir));
            Assert.Contains("still downloading", partError.Message);

            var partDisk = Path.Combine(root, "disk.qcow2.part");
            File.WriteAllText(partDisk, "x");
            var partDiskError = Assert.Throws<InvalidOperationException>(() => CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-part-disk",
                SourceKind = VmCreateSourceKind.ImportDisk,
                DiskPath = partDisk,
            }, baseDir));
            Assert.Contains("still downloading", partDiskError.Message);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void AllowsLeftoverDirectoryFromInterruptedCreate()
    {
        var root = Directory.CreateTempSubdirectory("reims_plan_leftover_").FullName;
        try
        {
            var target = Path.Combine(root, "mac-2");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, ".reims-ctl-creating"), "");
            File.WriteAllText(Path.Combine(target, "disk.qcow2"), "x");
            var disk = Path.Combine(root, "disk.qcow2");
            File.WriteAllText(disk, "x");

            CreateVmPlan.ValidateTargetDirectory(target);

            var plan = CreateVmPlan.Build(new CreateVmRequest
            {
                Name = "mac-2",
                SourceKind = VmCreateSourceKind.ImportDisk,
                DiskPath = disk,
            }, target);
            Assert.Equal(target, plan.TargetDirectory);
            Assert.Contains(target, plan.ToArgs());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
