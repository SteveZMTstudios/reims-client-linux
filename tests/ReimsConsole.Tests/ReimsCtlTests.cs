using ReimsConsole.Core.Config;
using ReimsConsole.Core.Vm;
using Xunit;

namespace ReimsConsole.Tests;

public sealed class ReimsCtlTests
{
    [Fact]
    public void ParseListAndShowRecognizesRunningWithPidAndStopped()
    {
        var listRaw = """
            NAME                 STATE      CPUS  MEMORY GRAPHICS    DIR
            mac                  running       8      6G reims-vgpu  ~/vms/mac
            test2                stopped       4      4G reims-vgpu  /tmp/test2
            """;
        var vms = ReimsCtlClient.ParseListOutput(listRaw);
        Assert.Equal(2, vms.Count);
        Assert.True(vms[0].IsRunning);
        Assert.False(vms[1].IsRunning);
        Assert.EndsWith("/vms/mac", vms[0].Directory);

        var detailRunning = new VmDetail { Name = "mac", State = "running (pid 49056)" };
        Assert.True(detailRunning.IsRunning);

        var detailStopped = new VmDetail { Name = "mac", State = "stopped" };
        Assert.False(detailStopped.IsRunning);
    }

    [Fact]
    public void AttachDetachToolsImageUsesXhciBusAndPreservesUnrelatedArgs()
    {
        string[] orig =
        [
            "-device", "virtio-serial-pci",
            "-chardev", "qemu-vdagent,id=vdagent,clipboard=on,mouse=off",
            "-device", "virtserialport,chardev=vdagent,name=com.redhat.spice.0",
            "-usb",
        ];
        var cleaned = ReimsCtlClient.StripLegacyVdagentArgs(orig);
        Assert.Equal(["-usb"], cleaned);

        var attached = ReimsCtlClient.AttachToolsImageArgs(cleaned, "/tmp/a,b/mac-tools.img");
        Assert.Equal("-usb", attached[0]);
        Assert.Contains(attached, a => a.Contains("id=reimstools,") && a.Contains("file=/tmp/a,,b/mac-tools.img"));
        Assert.Contains(attached, a => a == "usb-storage,id=reimstools-dev,drive=reimstools,bus=xhci.0");
        Assert.Equal("/tmp/a,b/mac-tools.img", ReimsCtlClient.ExtractToolsImagePath(attached));

        var detached = ReimsCtlClient.StripToolsImageArgs(attached);
        Assert.Equal(["-usb"], detached);
    }

    [Fact]
    public void UpdateVmTomlExtraArgsPreservesSectionsAndParseRoundtrips()
    {
        var dir = Directory.CreateTempSubdirectory("reims_toml_test_").FullName;
        try
        {
            var tomlPath = Path.Combine(dir, "vm.toml");
            File.WriteAllText(tomlPath, """
                name = "mac"
                cpus = 8
                memory_mib = 6144
                extra_args = [
                    "-usb",
                ]

                [display]
                resolution = "1280x800"
                borderless = true

                [network]
                enabled = true
                ssh_port = 2222
                """);

            var updated = ReimsCtlClient.AttachToolsImageArgs(["-usb"], "/tmp/mac-tools.img");
            ReimsCtlClient.UpdateVmTomlExtraArgs(dir, updated);

            var detail = new VmDetail { Name = "mac", Directory = dir };
            ReimsCtlClient.ParseVmTomlInto(File.ReadAllText(tomlPath), detail);
            Assert.Equal(8, detail.Cpus);
            Assert.Equal("1280x800", detail.Resolution);
            Assert.True(detail.Borderless);
            Assert.Equal(2222, detail.SshPort);
            Assert.True(detail.ToolsAttached);
            Assert.Equal("/tmp/mac-tools.img", detail.ToolsImagePath);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void QmpAsciiKeyMappingWorks()
    {
        Assert.NotNull(QmpClient.CharToQmpKeys('a'));
        Assert.NotNull(QmpClient.CharToQmpKeys('A'));
        Assert.NotNull(QmpClient.CharToQmpKeys('\n'));
        Assert.Null(QmpClient.CharToQmpKeys('中'));
    }

    [Fact]
    public void NetworkModeArgsRoundtripWorks()
    {
        var baseArgs = ReimsCtlClient.AttachToolsImageArgs([], "/tmp/mac-tools.img");

        // NAT: attaches dedicated management NIC (reimsgt0) on 203.0.113.0/24 alongside built-in net0
        var natArgs = ReimsCtlClient.ApplyNetworkModeArgs(baseArgs, VmNetworkMode.Nat, "52:54:00:aa:bb:cc", 2222, 19847);
        Assert.Contains(natArgs, a => a.Contains("id=reimsgt0") && a.Contains("net=203.0.113.0/24") && a.Contains("guestfwd=tcp:203.0.113.4:19847-tcp:127.0.0.1:19847") && !a.Contains("hostfwd="));
        Assert.Equal((VmNetworkMode.Nat, string.Empty), ReimsCtlClient.DetectNetworkMode(builtInNetworkEnabled: true, natArgs));

        // HostOnly: single restrict=on NIC on 203.0.113.0/24 + guestfwd + SSH hostfwd, preserves reimstools
        var hostOnly = ReimsCtlClient.ApplyNetworkModeArgs(natArgs, VmNetworkMode.HostOnly, "52:54:00:aa:bb:cc", 2222, 19847);
        Assert.Equal("/tmp/mac-tools.img", ReimsCtlClient.ExtractToolsImagePath(hostOnly));
        Assert.Single(hostOnly, a => a.StartsWith("user,id=reimsgt0", StringComparison.Ordinal));
        Assert.Contains(hostOnly, a => a.Contains("id=reimsgt0") && a.Contains("restrict=on") && a.Contains("host=203.0.113.2") && a.Contains("guestfwd=tcp:203.0.113.4:19847-tcp:127.0.0.1:19847") && a.Contains("hostfwd=tcp:127.0.0.1:2222-:22"));
        Assert.Equal((VmNetworkMode.HostOnly, string.Empty), ReimsCtlClient.DetectNetworkMode(builtInNetworkEnabled: false, hostOnly));

        // Bridged: primary bridge NIC (reimsnet0) + secondary Guest Tools NIC (reimsgt0)
        var bridged = ReimsCtlClient.ApplyNetworkModeArgs(hostOnly, VmNetworkMode.Bridged, "52:54:00:aa:bb:cc", 2222, 19847, "br0");
        Assert.Single(bridged, a => a.StartsWith("bridge,id=reimsnet0", StringComparison.Ordinal) && a.Contains("br=br0"));
        Assert.Single(bridged, a => a.StartsWith("user,id=reimsgt0", StringComparison.Ordinal) && a.Contains("restrict=on"));
        Assert.Equal((VmNetworkMode.Bridged, "br0"), ReimsCtlClient.DetectNetworkMode(builtInNetworkEnabled: false, bridged));

        // Disabled: strips both custom netdev and management NIC while preserving reimstools
        var disabled = ReimsCtlClient.ApplyNetworkModeArgs(bridged, VmNetworkMode.Disabled, "52:54:00:aa:bb:cc", 2222, 19847);
        Assert.Equal(baseArgs, disabled);
        Assert.Equal((VmNetworkMode.Disabled, string.Empty), ReimsCtlClient.DetectNetworkMode(false, disabled));
    }

    [Fact]
    public void DetectOpenCoreShowPickerReadsConfigPlistState()
    {
        var dir = Directory.CreateTempSubdirectory("reims_oc_test_").FullName;
        try
        {
            var ocTrue = Path.Combine(dir, "oc-true.qcow2");
            File.WriteAllText(ocTrue, "...<key>ShowPicker</key>\n\t\t\t<true/>...");
            Assert.True(ReimsCtlClient.DetectOpenCoreShowPicker(ocTrue));

            var ocFalse = Path.Combine(dir, "oc-false.qcow2");
            File.WriteAllText(ocFalse, "...<key>ShowPicker</key>\n\t\t\t<false/>...");
            Assert.False(ReimsCtlClient.DetectOpenCoreShowPicker(ocFalse));

            var ocEmpty = Path.Combine(dir, "oc-empty.qcow2");
            File.WriteAllText(ocEmpty, "no plist here");
            Assert.Null(ReimsCtlClient.DetectOpenCoreShowPicker(ocEmpty));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ParsesDoctorAndDownloadsOutput()
    {
        const string doctorSample = """
            ok   host: Linux on x86-64
            warn vulkan: llvmpipe only
            fail /dev/kvm: permission denied
            """;
        var doc = ReimsCtlClient.ParseDoctorOutput(doctorSample);
        Assert.Equal(3, doc.Count);
        Assert.Equal(("ok", "host", "Linux on x86-64"), (doc[0].Level, doc[0].Key, doc[0].Message));
        Assert.Equal(("warn", "vulkan", "llvmpipe only"), (doc[1].Level, doc[1].Key, doc[1].Message));
        Assert.Equal(("fail", "/dev/kvm", "permission denied"), (doc[2].Level, doc[2].Key, doc[2].Message));

        const string dlSample = """
            NAME                                                   SIZE  WHAT
            macOS-Sequoia-15.8.3-24H241-offline-installer.img   16.6 GB  macOS Sequoia 15.8.3 (24H241) offline installer
            macOS-Tahoe-online-installer.dmg                     1.1 GB  macOS Tahoe online installer

            17.7 GB in ~/.local/share/reims-ctl/installers. reims-ctl downloads delete NAME deletes one.
            """;
        var dls = ReimsCtlClient.ParseDownloadsOutput(dlSample, "/tmp/installers");
        Assert.Equal(2, dls.Count);
        Assert.Equal("macOS-Sequoia-15.8.3-24H241-offline-installer.img", dls[0].Name);
        Assert.Equal("16.6 GB", dls[0].SizeDisplay);
        Assert.Equal("/tmp/installers/macOS-Sequoia-15.8.3-24H241-offline-installer.img", dls[0].FullPath);
        Assert.Equal("macOS-Tahoe-online-installer.dmg", dls[1].Name);
    }

    [Fact]
    public void DetectsDefaultPrevLang()
    {
        Assert.Equal("zh-Hans:252", ReimsCtlClient.DetectDefaultPrevLang("zh_CN.UTF-8"));
        Assert.Equal("zh-Hant:253", ReimsCtlClient.DetectDefaultPrevLang("zh_TW.UTF-8"));
        Assert.Equal("en-US:0", ReimsCtlClient.DetectDefaultPrevLang("en_US.UTF-8"));
    }

    [Fact]
    public void BuildsDeleteYesArgsAndParsesUsbDevices()
    {
        Assert.Equal(["delete", "--yes", "mac-2"], ReimsCtlClient.BuildDeleteArgs("mac-2", keepFiles: false));
        Assert.Equal(["delete", "--yes", "mac-2", "--keep-files"], ReimsCtlClient.BuildDeleteArgs("mac-2", keepFiles: true));
        Assert.Equal(
            ["downloads", "delete", "--yes", "macOS-Sequoia-online-installer.dmg.part"],
            ReimsCtlClient.BuildDeleteDownloadArgs("macOS-Sequoia-online-installer.dmg.part"));

        // The console is non-interactive: every reims-ctl command that has a
        // confirmation prompt must receive --yes. This list is the audit of the
        // commands the console currently invokes.
        var promptingCommands = new[]
        {
            ReimsCtlClient.BuildDeleteArgs("mac-2", keepFiles: false),
            ReimsCtlClient.BuildDeleteArgs("mac-2", keepFiles: true),
            ReimsCtlClient.BuildDeleteDownloadArgs("macOS-Sequoia-online-installer.dmg.part"),
        };
        Assert.All(promptingCommands, args => Assert.Contains("--yes", args));

        const string usbSample = """
             1. [ ] HAILUCK CO.,LTD USB KEYBOARD  [258a:000c]  keyboard
             3. [*] Yubico YubiKey FIDO+CCID  [1050:0406]  smart card
             5. [ ] Integrated Camera  [2ef4:5820]  camera
            Give mac one with: reims-ctl usb mac --add NUMBER; take one back with --remove NUMBER
            """;

        var devices = ReimsCtlClient.ParseUsbListOutput(usbSample);
        Assert.Equal(3, devices.Count);
        Assert.False(devices[0].Attached);
        Assert.Equal("258a:000c", devices[0].VidPid);
        Assert.True(devices[1].Attached);
        Assert.Equal("Yubico YubiKey FIDO+CCID", devices[1].Name);
        Assert.Equal("1050:0406", devices[1].VidPid);
        Assert.Equal("smart card", devices[1].Kind);
        Assert.False(devices[2].Attached);
        Assert.Equal("2ef4:5820", devices[2].VidPid);
        Assert.Equal("camera", devices[2].Kind);
    }

    [Fact]
    public void CachesOpenCorePickerState()
    {
        var dir = Directory.CreateTempSubdirectory("reims_oc_cache_").FullName;
        try
        {
            var ocPath = Path.Combine(dir, "oc.qcow2");
            File.WriteAllText(ocPath, "<key>ShowPicker</key><false/>");
            Assert.False(ReimsCtlClient.DetectOpenCoreShowPicker(ocPath));

            // Modify content + size + mtime -> cache invalidates automatically
            File.WriteAllText(ocPath, "<key>ShowPicker</key>\n<true/>   ");
            File.SetLastWriteTimeUtc(ocPath, DateTime.UtcNow.AddSeconds(5));
            Assert.True(ReimsCtlClient.DetectOpenCoreShowPicker(ocPath));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task FinishEacsInvokesReorderToolBesideReimsCtl()
    {
        if (OperatingSystem.IsWindows())
            return;

        var dir = Directory.CreateTempSubdirectory("reims_eacs_stub_").FullName;
        try
        {
            var ctl = Path.Combine(dir, "reims-ctl");
            File.WriteAllText(ctl, "#!/bin/sh\n");
            var restore = Path.Combine(dir, "reims-restore");
            File.WriteAllText(restore, "#!/bin/sh\necho \"$1 $2\"\n");
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(ctl, mode);
            File.SetUnixFileMode(restore, mode);

            var client = new ReimsCtlClient(ctl);
            var lines = new List<string>();
            var progress = new SyncProgress(lines.Add);
            await client.FinishEacsAsync("/tmp/mac-arm", progress);
            Assert.Contains("finish-eacs /tmp/mac-arm", lines);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task FinishEacsFailureKeepsStdoutAndStderrTail()
    {
        if (OperatingSystem.IsWindows())
            return;

        var dir = Directory.CreateTempSubdirectory("reims_eacs_fail_").FullName;
        try
        {
            var ctl = Path.Combine(dir, "reims-ctl");
            var restore = Path.Combine(dir, "reims-restore");
            File.WriteAllText(ctl, "#!/bin/sh\n");
            File.WriteAllText(restore, "#!/bin/sh\necho stdout-line\necho stderr-line >&2\nexit 3\n");
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(ctl, mode);
            File.SetUnixFileMode(restore, mode);

            var client = new ReimsCtlClient(ctl);
            var ex = await Assert.ThrowsAsync<ReimsCtlException>(() =>
                client.FinishEacsAsync("/tmp/mac-arm"));
            Assert.Contains("stdout-line", ex.Message);
            Assert.Contains("stderr-line", ex.Message);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    [Fact]
    public async Task DoctorReportsTimeoutInsteadOfHanging()
    {
        if (OperatingSystem.IsWindows())
            return;

        var dir = Directory.CreateTempSubdirectory("reims_doctor_stub_").FullName;
        try
        {
            var stub = Path.Combine(dir, "reims-ctl");
            await File.WriteAllTextAsync(stub, "#!/bin/sh\nsleep 5\n");
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var client = new ReimsCtlClient(stub);
            var started = DateTime.UtcNow;
            var entries = await client.DoctorAsync(false, null, null, default, TimeSpan.FromMilliseconds(150));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
            Assert.Equal(1, entries.Count(e => e.Key == "reims-ctl doctor" && e.Level == "warn"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DoctorReportsKvmAndUdmabufPrerequisites()
    {
        var entries = ReimsCtlClient.HostPrerequisiteEntries();
        Assert.Equal(2, entries.Count);
        Assert.Equal(1, entries.Count(e => e.Key == "kvm"));
        Assert.Equal(1, entries.Count(e => e.Key == "udmabuf"));
        Assert.All(entries, e => Assert.True(e.Level is "ok" or "warn" or "fail"));
    }
}
