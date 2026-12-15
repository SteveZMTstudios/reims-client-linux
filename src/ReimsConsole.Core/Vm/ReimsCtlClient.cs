using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using ReimsConsole.Core.Config;

namespace ReimsConsole.Core.Vm;

public sealed class ReimsCtlException(string message) : Exception(message);

public enum VmNetworkMode
{
    Nat,
    HostOnly,
    Bridged,
    Disabled,
}

public sealed record DoctorEntry(string Level, string Key, string Message);

public sealed record UsbDeviceEntry(int Number, bool Attached, string Name, string VidPid, string Kind);

public sealed record DownloadedInstaller(string Name, string SizeDisplay, string Description, string FullPath);

public sealed record VmSummary(
    string Name,
    string State,
    int Cpus,
    string Memory,
    string Graphics,
    string Directory)
{
    public bool IsRunning => State.StartsWith("running", StringComparison.OrdinalIgnoreCase);
}

public sealed class VmDetail
{
    public string Name { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public int Cpus { get; set; }
    public string Memory { get; set; } = string.Empty;
    public int MemoryMib { get; set; }
    public string Disk { get; set; } = string.Empty;
    public string Graphics { get; set; } = string.Empty;
    public string Display { get; set; } = string.Empty;
    public string Resolution { get; set; } = string.Empty;
    public bool Borderless { get; set; }
    public string Gpu { get; set; } = string.Empty;
    public string Opencore { get; set; } = string.Empty;
    public string Installer { get; set; } = string.Empty;
    public string CpuModel { get; set; } = string.Empty;
    public bool Audio { get; set; } = true;
    public bool Network { get; set; } = true;
    public VmNetworkMode NetworkMode { get; set; } = VmNetworkMode.Nat;
    public string BridgeInterface { get; set; } = string.Empty;
    public string NetworkMac { get; set; } = string.Empty;
    public int SshPort { get; set; }
    public bool LogsEnabled { get; set; }
    public int StopTimeoutSecs { get; set; } = 90;
    public List<string> ExtraArgs { get; set; } = [];
    public string ToolsImagePath { get; set; } = string.Empty;
    public bool HasLegacyVdagent { get; set; }
    public bool BootPickerEnabled { get; set; }

    public bool IsRunning => State.StartsWith("running", StringComparison.OrdinalIgnoreCase);
    public bool ToolsAttached => !string.IsNullOrEmpty(ToolsImagePath);
    public bool HasInstaller => !string.IsNullOrWhiteSpace(Installer) &&
                                !Installer.Equals("none", StringComparison.OrdinalIgnoreCase);
    public string QmpSockPath => Path.Combine(Directory, "qmp.sock");
    public string LogPath => Path.Combine(Directory, "logs", "qemu.log");
}

public sealed partial class ReimsCtlClient
{
    public const string ToolsDriveId = "reimstools";
    public const string CustomNetId = "reimsnet0";
    public const string GuestToolsNetId = "reimsgt0";
    public const string GuestToolsSubnet = "203.0.113.0/24";
    public const string GuestToolsHostIp = "203.0.113.2";
    public const string GuestToolsBridgeIp = "203.0.113.4";
    public const string GuestToolsDhcpStart = "203.0.113.15";

    [GeneratedRegex(@"^(state|kind|directory|cpus|memory|disk|snapshots|graphics|display|gpu|opencore|installer|cpu model|audio|network|logs|stop timeout|extra args)\s+(.*)$")]
    private static partial Regex ShowLineRegex();

    [GeneratedRegex(@"^extra_args\s*=\s*\[(.*?)\]", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex ExtraArgsRegex();

    [GeneratedRegex(@"file=((?:[^,]|,,)+)")]
    private static partial Regex DriveFileRegex();

    public string Binary { get; set; }

    public ReimsCtlClient(string binary)
    {
        Binary = binary;
    }

    public static List<VmSummary> ParseListOutput(string output)
    {
        var list = new List<VmSummary>();
        foreach (var raw in output.Split('\n'))
        {
            var ln = raw.TrimEnd('\r', ' ');
            if (string.IsNullOrWhiteSpace(ln) || ln.StartsWith("NAME ") || ln.StartsWith("No "))
                continue;
            var parts = Regex.Split(ln.Trim(), @"\s+", RegexOptions.None);
            if (parts.Length < 6)
                continue;
            // Re-split max 6 columns in case path has spaces
            var cols = Regex.Split(ln.Trim(), @"\s{2,}|\s+");
            if (cols.Length < 6)
                continue;
            var name = parts[0];
            var state = parts[1];
            _ = int.TryParse(parts[2], out var cpus);
            var memory = parts[3];
            var graphics = parts[4];
            var dirIdx = ln.IndexOf(graphics, StringComparison.Ordinal);
            var rawDir = dirIdx >= 0 ? ln[(dirIdx + graphics.Length)..].Trim() : parts[5];
            list.Add(new VmSummary(name, state, cpus, memory, graphics, AppPaths.ExpandHome(rawDir)));
        }
        return list;
    }

    public static Dictionary<string, string> ParseShowOutput(string output)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in output.Split('\n'))
        {
            var ln = raw.TrimEnd('\r');
            if (!ln.StartsWith("  "))
                continue;
            var m = ShowLineRegex().Match(ln.Trim());
            if (m.Success)
                dict[m.Groups[1].Value] = m.Groups[2].Value.Trim();
        }
        return dict;
    }

    public static List<string> StripToolsImageArgs(IEnumerable<string> extraArgs)
    {
        var src = extraArgs.ToList();
        var result = new List<string>(src.Count);
        for (var i = 0; i < src.Count; i++)
        {
            var tok = src[i];
            if (tok is "-drive" or "-device" && i + 1 < src.Count)
            {
                var val = src[i + 1];
                if (val.Contains($"id={ToolsDriveId}", StringComparison.Ordinal) ||
                    val.Contains($"drive={ToolsDriveId}", StringComparison.Ordinal))
                {
                    i++;
                    continue;
                }
            }
            result.Add(tok);
        }
        return result;
    }

    public static List<string> AttachToolsImageArgs(IEnumerable<string> extraArgs, string imagePath)
    {
        var result = StripToolsImageArgs(extraArgs);
        var fullPath = Path.GetFullPath(AppPaths.ExpandHome(imagePath));
        var escaped = fullPath.Replace(",", ",,");
        result.Add("-drive");
        result.Add($"id={ToolsDriveId},if=none,format=raw,readonly=on,file={escaped}");
        result.Add("-device");
        result.Add($"usb-storage,id={ToolsDriveId}-dev,drive={ToolsDriveId},bus=xhci.0");
        return result;
    }

    public static List<string> StripLegacyVdagentArgs(IEnumerable<string> extraArgs)
    {
        var src = extraArgs.ToList();
        var result = new List<string>(src.Count);
        for (var i = 0; i < src.Count; i++)
        {
            var tok = src[i];
            if (tok is "-device" or "-chardev" && i + 1 < src.Count)
            {
                var val = src[i + 1];
                if (val == "virtio-serial-pci" ||
                    val.Contains("qemu-vdagent", StringComparison.Ordinal) ||
                    val.Contains("com.redhat.spice.0", StringComparison.Ordinal) ||
                    val.Contains("id=vdagent", StringComparison.Ordinal))
                {
                    i++;
                    continue;
                }
            }
            result.Add(tok);
        }
        return result;
    }

    public static string ExtractToolsImagePath(IEnumerable<string> extraArgs)
    {
        var list = extraArgs.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == "-drive" && i + 1 < list.Count &&
                list[i + 1].Contains($"id={ToolsDriveId}", StringComparison.Ordinal))
            {
                var m = DriveFileRegex().Match(list[i + 1]);
                if (m.Success)
                    return m.Groups[1].Value.Replace(",,", ",");
            }
        }
        return string.Empty;
    }

    public static bool HasLegacyVdagentArgs(IEnumerable<string> extraArgs)
    {
        return extraArgs.Any(tok =>
            tok.Contains("qemu-vdagent", StringComparison.Ordinal) ||
            tok.Contains("com.redhat.spice.0", StringComparison.Ordinal));
    }

    public static List<string> StripCustomNetworkArgs(IEnumerable<string> extraArgs)
    {
        var src = extraArgs.ToList();
        var result = new List<string>(src.Count);
        for (var i = 0; i < src.Count; i++)
        {
            var tok = src[i];
            if (tok is "-netdev" or "-device" && i + 1 < src.Count &&
                (src[i + 1].Contains(CustomNetId, StringComparison.Ordinal) ||
                 src[i + 1].Contains(GuestToolsNetId, StringComparison.Ordinal)))
            {
                i++;
                continue;
            }
            result.Add(tok);
        }
        return result;
    }

    private static void AppendGuestToolsNic(List<string> result, int bridgePort, int sshPort = 0)
    {
        var net = new StringBuilder(
            $"user,id={GuestToolsNetId},ipv6=off,restrict=on," +
            $"net={GuestToolsSubnet},host={GuestToolsHostIp},dhcpstart={GuestToolsDhcpStart}");
        if (bridgePort > 0)
            net.Append($",guestfwd=tcp:{GuestToolsBridgeIp}:{bridgePort}-tcp:127.0.0.1:{bridgePort}");
        if (sshPort > 0)
            net.Append($",hostfwd=tcp:127.0.0.1:{sshPort}-:22");
        result.Add("-netdev");
        result.Add(net.ToString());
        result.Add("-device");
        result.Add($"virtio-net-pci,netdev={GuestToolsNetId}");
    }

    public static List<string> ApplyNetworkModeArgs(
        IEnumerable<string> extraArgs,
        VmNetworkMode mode,
        string mac,
        int sshPort,
        int bridgePort,
        string? bridgeInterface = null)
    {
        var result = StripCustomNetworkArgs(extraArgs);
        var cleanMac = mac.Trim();
        var devArg = string.IsNullOrEmpty(cleanMac)
            ? $"virtio-net-pci,netdev={CustomNetId}"
            : $"virtio-net-pci,netdev={CustomNetId},mac={cleanMac}";

        switch (mode)
        {
            case VmNetworkMode.Nat:
                if (bridgePort > 0)
                    AppendGuestToolsNic(result, bridgePort);
                break;

            case VmNetworkMode.HostOnly:
                AppendGuestToolsNic(result, bridgePort, sshPort);
                break;

            case VmNetworkMode.Bridged:
            {
                var br = string.IsNullOrWhiteSpace(bridgeInterface) ? "br0" : bridgeInterface.Trim();
                if (br.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '/'))
                    throw new ArgumentException($"Invalid bridge interface name: '{br}'", nameof(bridgeInterface));
                result.Add("-netdev");
                result.Add($"bridge,id={CustomNetId},br={br}");
                result.Add("-device");
                result.Add(devArg);
                if (bridgePort > 0)
                    AppendGuestToolsNic(result, bridgePort);
                break;
            }
        }
        return result;
    }

    public static (VmNetworkMode Mode, string BridgeInterface) DetectNetworkMode(
        bool builtInNetworkEnabled,
        IEnumerable<string> extraArgs)
    {
        if (builtInNetworkEnabled)
            return (VmNetworkMode.Nat, string.Empty);

        var list = extraArgs as IReadOnlyList<string> ?? extraArgs.ToList();
        foreach (var tok in list)
        {
            if (tok.Contains($"id={CustomNetId}", StringComparison.Ordinal) &&
                tok.StartsWith("bridge,", StringComparison.Ordinal))
            {
                var br = string.Empty;
                foreach (var part in tok.Split(','))
                {
                    if (part.StartsWith("br=", StringComparison.Ordinal))
                        br = part[3..];
                }
                return (VmNetworkMode.Bridged, br);
            }
        }
        if (list.Any(tok =>
                tok.Contains($"id={GuestToolsNetId}", StringComparison.Ordinal) ||
                (tok.Contains($"id={CustomNetId}", StringComparison.Ordinal) && tok.StartsWith("user,", StringComparison.Ordinal))))
        {
            return (VmNetworkMode.HostOnly, string.Empty);
        }
        return (VmNetworkMode.Disabled, string.Empty);
    }

    public static IReadOnlyList<string> DetectHostBridges()
    {
        const string sysNet = "/sys/class/net";
        if (!Directory.Exists(sysNet))
            return [];
        var bridges = new List<string>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(sysNet))
            {
                if (Directory.Exists(Path.Combine(dir, "bridge")))
                    bridges.Add(Path.GetFileName(dir));
            }
        }
        catch
        {
            // Ignore sysfs read errors
        }
        bridges.Sort(StringComparer.Ordinal);
        return bridges;
    }

    public static void ParseVmTomlInto(string tomlText, VmDetail detail)
    {
        var section = string.Empty;
        var lines = tomlText.Replace("\r\n", "\n").Split('\n');
        var inExtraArgs = false;
        var extraBuf = new StringBuilder();
        var extraList = new List<string>();

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            if (inExtraArgs)
            {
                extraBuf.Append('\n').Append(line);
                if (line.Contains(']'))
                {
                    inExtraArgs = false;
                    extraList = ParseTomlStringArray(extraBuf.ToString());
                }
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();

            if (section == "" && key == "extra_args")
            {
                if (val.Contains(']'))
                    extraList = ParseTomlStringArray(val);
                else
                {
                    inExtraArgs = true;
                    extraBuf.Clear();
                    extraBuf.Append(val);
                }
                continue;
            }

            var unquoted = UnquoteToml(val);
            switch ((section, key))
            {
                case ("", "cpus") when int.TryParse(val, out var cpus):
                    detail.Cpus = cpus;
                    break;
                case ("", "memory_mib") when int.TryParse(val, out var mib):
                    detail.MemoryMib = mib;
                    if (string.IsNullOrEmpty(detail.Memory) && mib > 0)
                        detail.Memory = mib % 1024 == 0 ? $"{mib / 1024}G" : $"{mib}M";
                    break;
                case ("", "stop_timeout_secs") when int.TryParse(val, out var st):
                    detail.StopTimeoutSecs = st;
                    break;
                case ("display", "resolution"):
                    detail.Resolution = unquoted;
                    break;
                case ("display", "borderless"):
                    detail.Borderless = val == "true";
                    break;
                case ("network", "enabled"):
                    detail.Network = val == "true";
                    break;
                case ("network", "mac"):
                    detail.NetworkMac = unquoted;
                    break;
                case ("network", "ssh_port") when int.TryParse(val, out var sp):
                    detail.SshPort = sp;
                    break;
                case ("audio", "enabled"):
                    detail.Audio = val == "true";
                    break;
            }
        }

        detail.ExtraArgs = extraList;
        detail.ToolsImagePath = ExtractToolsImagePath(extraList);
        detail.HasLegacyVdagent = HasLegacyVdagentArgs(extraList);
        var (netMode, brIface) = DetectNetworkMode(detail.Network, extraList);
        detail.NetworkMode = netMode;
        detail.BridgeInterface = brIface;
    }

    private static string UnquoteToml(string v)
    {
        if (v.Length >= 2 && v.StartsWith('"') && v.EndsWith('"'))
            return v[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        if (v.Length >= 2 && v.StartsWith('\'') && v.EndsWith('\''))
            return v[1..^1];
        return v;
    }

    private static List<string> ParseTomlStringArray(string snippet)
    {
        var items = new List<string>();
        var i = snippet.IndexOf('[');
        if (i < 0)
            return items;
        i++;
        while (i < snippet.Length)
        {
            var ch = snippet[i];
            if (ch == ']')
                break;
            if (ch == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < snippet.Length)
                {
                    if (snippet[i] == '\\' && i + 1 < snippet.Length)
                    {
                        sb.Append(snippet[i + 1]);
                        i += 2;
                    }
                    else if (snippet[i] == '"')
                    {
                        i++;
                        break;
                    }
                    else
                    {
                        sb.Append(snippet[i++]);
                    }
                }
                items.Add(sb.ToString());
                continue;
            }
            if (ch == '\'')
            {
                i++;
                var sb = new StringBuilder();
                while (i < snippet.Length && snippet[i] != '\'')
                    sb.Append(snippet[i++]);
                if (i < snippet.Length) i++;
                items.Add(sb.ToString());
                continue;
            }
            i++;
        }
        return items;
    }

    public static void UpdateVmTomlExtraArgs(string vmDir, IReadOnlyList<string> newArgs)
    {
        var tomlPath = Path.Combine(vmDir, "vm.toml");
        var text = File.ReadAllText(tomlPath);

        string replacement;
        if (newArgs.Count == 0)
        {
            replacement = "extra_args = []";
        }
        else
        {
            var sb = new StringBuilder("extra_args = [\n");
            foreach (var item in newArgs)
            {
                var esc = item.Replace("\\", "\\\\").Replace("\"", "\\\"");
                sb.Append("    \"").Append(esc).Append("\",\n");
            }
            sb.Append(']');
            replacement = sb.ToString();
        }

        string updated;
        var m = ExtraArgsRegex().Match(text);
        if (m.Success)
        {
            updated = text[..m.Index] + replacement + text[(m.Index + m.Length)..];
        }
        else
        {
            var sec = Regex.Match(text, @"^\[", RegexOptions.Multiline);
            if (sec.Success)
                updated = text[..sec.Index] + replacement + "\n\n" + text[sec.Index..];
            else
                updated = (text.EndsWith('\n') ? text : text + "\n") + replacement + "\n";
        }

        var tmp = Path.Combine(vmDir, $".vm.toml.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, updated);
            File.Move(tmp, tomlPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private async Task<string> RunAsync(string[] args, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var psiLock = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, psiLock.Token);

        var psi = new ProcessStartInfo(Binary)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)
            ?? throw new ReimsCtlException($"Failed to start {Binary}");
        proc.StandardInput.Close();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(linked.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(linked.Token);
        await proc.WaitForExitAsync(linked.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (proc.ExitCode != 0)
        {
            var msg = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
            throw new ReimsCtlException(string.IsNullOrEmpty(msg) ? $"exit code {proc.ExitCode}" : msg);
        }
        return stdout;
    }

    public async Task<List<VmSummary>> ListVmsAsync(CancellationToken ct = default)
    {
        var output = await RunAsync(["list"], TimeSpan.FromSeconds(15), ct);
        return ParseListOutput(output);
    }

    public async Task<VmDetail> ShowVmAsync(string name, CancellationToken ct = default)
    {
        var output = await RunAsync(["show", name], TimeSpan.FromSeconds(15), ct);
        var fields = ParseShowOutput(output);
        var dir = AppPaths.ExpandHome(fields.GetValueOrDefault("directory", string.Empty));
        var detail = new VmDetail
        {
            Name = name,
            State = fields.GetValueOrDefault("state", "unknown"),
            Kind = fields.GetValueOrDefault("kind", string.Empty),
            Directory = dir,
            Disk = fields.GetValueOrDefault("disk", string.Empty),
            Graphics = fields.GetValueOrDefault("graphics", string.Empty),
            Display = fields.GetValueOrDefault("display", string.Empty),
            Gpu = fields.GetValueOrDefault("gpu", string.Empty),
            Opencore = AppPaths.ExpandHome(fields.GetValueOrDefault("opencore", string.Empty)),
            Installer = fields.GetValueOrDefault("installer", string.Empty),
            CpuModel = fields.GetValueOrDefault("cpu model", string.Empty),
            Memory = fields.GetValueOrDefault("memory", string.Empty),
            LogsEnabled = fields.GetValueOrDefault("logs", string.Empty).StartsWith("on", StringComparison.Ordinal),
        };
        if (int.TryParse(fields.GetValueOrDefault("cpus", "0"), out var cpus))
            detail.Cpus = cpus;

        var tomlPath = Path.Combine(dir, "vm.toml");
        if (!string.IsNullOrEmpty(dir) && File.Exists(tomlPath))
        {
            try
            {
                var toml = await File.ReadAllTextAsync(tomlPath, ct);
                ParseVmTomlInto(toml, detail);
            }
            catch
            {
                // Ignore transient read issues
            }
        }
        if (!string.IsNullOrEmpty(detail.Opencore))
        {
            var ocPath = Path.IsPathRooted(detail.Opencore) || string.IsNullOrEmpty(dir)
                ? detail.Opencore
                : Path.Combine(dir, detail.Opencore);
            detail.BootPickerEnabled = DetectOpenCoreShowPicker(ocPath) == true;
        }
        return detail;
    }

    private static readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, long Length, bool? ShowPicker)> OpenCorePickerCache =
        new(StringComparer.Ordinal);

    public static bool? DetectOpenCoreShowPicker(string opencorePath)
    {
        try
        {
            if (string.IsNullOrEmpty(opencorePath) || !File.Exists(opencorePath))
                return null;
            var fullPath = Path.GetFullPath(opencorePath);
            var fi = new FileInfo(fullPath);
            if (fi.Length <= 0 || fi.Length > 64L * 1024 * 1024)
                return null;
            var mtime = fi.LastWriteTimeUtc;
            if (OpenCorePickerCache.TryGetValue(fullPath, out var cached) &&
                cached.LastWriteUtc == mtime &&
                cached.Length == fi.Length)
            {
                return cached.ShowPicker;
            }
            var bytes = File.ReadAllBytes(fullPath);
            ReadOnlySpan<byte> span = bytes;
            ReadOnlySpan<byte> key = "<key>ShowPicker</key>"u8;
            int idx = span.IndexOf(key);
            bool? result = null;
            if (idx >= 0)
            {
                var tail = span[(idx + key.Length)..];
                int i = 0;
                while (i < tail.Length && tail[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                    i++;
                tail = tail[i..];
                if (tail.StartsWith("<true/>"u8))
                    result = true;
                else if (tail.StartsWith("<false/>"u8))
                    result = false;
            }
            OpenCorePickerCache[fullPath] = (mtime, fi.Length, result);
            return result;
        }
        catch
        {
            return null;
        }
    }

    public async Task StartAsync(string name, bool headless = false, CancellationToken ct = default)
    {
        try
        {
            var detail = await ShowVmAsync(name, ct);
            if (!string.IsNullOrEmpty(detail.Directory) &&
                detail.ExtraArgs.Any(a => a.Contains($"guestfwd=tcp:{GuestToolsHostIp}:", StringComparison.Ordinal)))
            {
                var migrated = detail.ExtraArgs
                    .Select(a => a.Replace($"guestfwd=tcp:{GuestToolsHostIp}:", $"guestfwd=tcp:{GuestToolsBridgeIp}:", StringComparison.Ordinal))
                    .ToList();
                UpdateVmTomlExtraArgs(detail.Directory, migrated);
            }
        }
        catch
        {
            // Let `reims-ctl start` handle missing/invalid VM errors directly
        }
        var args = headless ? new[] { "start", name, "--headless" } : new[] { "start", name };
        await RunAsync(args, TimeSpan.FromSeconds(60), ct);
    }

    public Task StopAsync(string name, CancellationToken ct = default) =>
        RunAsync(["stop", name], TimeSpan.FromSeconds(120), ct);

    public async Task ForceStopAsync(string name, CancellationToken ct = default)
    {
        var detail = await ShowVmAsync(name, ct);
        if (File.Exists(detail.QmpSockPath))
        {
            try
            {
                await using var qmp = new QmpClient(detail.QmpSockPath);
                await qmp.ConnectAsync(ct);
                await qmp.QuitAsync(ct);
                return;
            }
            catch
            {
                // Fallback to reims-ctl stop
            }
        }
        await RunAsync(["stop", name], TimeSpan.FromSeconds(30), ct);
    }

    public Task SetBootPickerAsync(string name, bool showPicker, CancellationToken ct = default) =>
        RunAsync(["update-opencore", name, "--boot-selection", showPicker ? "true" : "false"], TimeSpan.FromSeconds(60), ct);

    public Task InsertInstallerAsync(string name, string installerPath, CancellationToken ct = default) =>
        RunAsync(["insert", name, installerPath], TimeSpan.FromSeconds(30), ct);

    public Task EjectInstallerAsync(string name, CancellationToken ct = default) =>
        RunAsync(["eject", name], TimeSpan.FromSeconds(30), ct);

    public async Task StartRecoveryAsync(string name, bool windowed = false, CancellationToken ct = default)
    {
        var detail = await ShowVmAsync(name, ct);
        if (detail.IsRunning)
            throw new ReimsCtlException($"VM '{name}' is already running; stop it before recovery.");

        var prevBorderless = detail.Borderless;

        // Enable OpenCore's boot picker so it stops at the built-in Recovery picker instead of mounting an extra installer.
        await SetBootPickerAsync(name, showPicker: true, ct);
        try
        {
            if (windowed && prevBorderless)
                await RunAsync(["set", name, "--borderless", "false"], TimeSpan.FromSeconds(15), ct);
            await StartAsync(name, headless: false, ct);
        }
        finally
        {
            if (windowed && prevBorderless)
                try { await RunAsync(["set", name, "--borderless", "true"], TimeSpan.FromSeconds(15), ct); } catch { }
        }
    }

    public async Task SetConfigAsync(
        string name,
        int? cpus = null,
        string? memory = null,
        string? resolution = null,
        bool? borderless = null,
        int? sshPort = null,
        bool? audio = null,
        CancellationToken ct = default)
    {
        var args = new List<string> { "set", name };
        if (cpus is not null) args.AddRange(["--cpus", cpus.Value.ToString()]);
        if (!string.IsNullOrWhiteSpace(memory)) args.AddRange(["--memory", memory.Trim()]);
        if (!string.IsNullOrWhiteSpace(resolution)) args.AddRange(["--resolution", resolution.Trim()]);
        if (borderless is not null) args.AddRange(["--borderless", borderless.Value ? "true" : "false"]);
        if (sshPort is not null) args.AddRange(["--ssh-port", sshPort.Value.ToString()]);
        if (audio is not null) args.AddRange(["--audio", audio.Value ? "true" : "false"]);
        if (args.Count <= 2) return;
        await RunAsync([.. args], TimeSpan.FromSeconds(30), ct);
    }

    public async Task SetNetworkModeAsync(
        string name,
        VmNetworkMode mode,
        int bridgePort,
        string? bridgeInterface = null,
        CancellationToken ct = default)
    {
        var detail = await ShowVmAsync(name, ct);
        if (string.IsNullOrEmpty(detail.Directory))
            throw new ReimsCtlException($"VM '{name}' directory not found");

        await RunAsync(["set", name, "--network", mode == VmNetworkMode.Nat ? "true" : "false"], TimeSpan.FromSeconds(15), ct);
        // Re-read after `reims-ctl set` so any formatting updates to vm.toml are preserved.
        detail = await ShowVmAsync(name, ct);
        var updated = ApplyNetworkModeArgs(detail.ExtraArgs, mode, detail.NetworkMac, detail.SshPort, bridgePort, bridgeInterface);
        UpdateVmTomlExtraArgs(detail.Directory, updated);
    }

    public async Task AttachToolsImageAsync(
        string name,
        string imagePath,
        int bridgePort = 0,
        CancellationToken ct = default)
    {
        var detail = await ShowVmAsync(name, ct);
        if (string.IsNullOrEmpty(detail.Directory))
            throw new ReimsCtlException($"VM '{name}' directory not found");
        var updated = AttachToolsImageArgs(detail.ExtraArgs, imagePath);
        if (bridgePort > 0 &&
            detail.NetworkMode != VmNetworkMode.Disabled &&
            !updated.Any(a => a.Contains($"id={GuestToolsNetId}", StringComparison.Ordinal)))
        {
            updated = ApplyNetworkModeArgs(updated, detail.NetworkMode, detail.NetworkMac, detail.SshPort, bridgePort, detail.BridgeInterface);
        }
        UpdateVmTomlExtraArgs(detail.Directory, updated);
    }

    public async Task DetachToolsImageAsync(string name, CancellationToken ct = default)
    {
        var detail = await ShowVmAsync(name, ct);
        if (string.IsNullOrEmpty(detail.Directory))
            throw new ReimsCtlException($"VM '{name}' directory not found");
        var updated = StripToolsImageArgs(detail.ExtraArgs);
        UpdateVmTomlExtraArgs(detail.Directory, updated);
    }

    public async Task RemoveLegacyVdagentAsync(string name, CancellationToken ct = default)
    {
        var detail = await ShowVmAsync(name, ct);
        if (string.IsNullOrEmpty(detail.Directory))
            throw new ReimsCtlException($"VM '{name}' directory not found");
        var updated = StripLegacyVdagentArgs(detail.ExtraArgs);
        UpdateVmTomlExtraArgs(detail.Directory, updated);
    }

    // reims-ctl prompts for VM delete, snapshot restore/delete, and downloads
    // delete. The console has no interactive stdin, so every such invocation
    // must pass --yes; tests assert the builders that are in use.
    public static string[] BuildDeleteArgs(string name, bool keepFiles = false) =>
        keepFiles ? ["delete", "--yes", name, "--keep-files"] : ["delete", "--yes", name];

    public Task DeleteVmAsync(string name, bool keepFiles = false, CancellationToken ct = default) =>
        RunAsync(BuildDeleteArgs(name, keepFiles), TimeSpan.FromSeconds(30), ct);

    [GeneratedRegex(@"^\s*(\d+)\.\s+(?:\[([ *xX])\]\s+)?(.+?)\s+\[([0-9a-fA-F]{4}:[0-9a-fA-F]{4})\](?:\s+(.*))?$")]
    private static partial Regex UsbLineRegex();

    public static List<UsbDeviceEntry> ParseUsbListOutput(string output)
    {
        var list = new List<UsbDeviceEntry>();
        foreach (var raw in output.Split('\n'))
        {
            var ln = raw.TrimEnd('\r');
            var m = UsbLineRegex().Match(ln);
            if (!m.Success) continue;
            if (!int.TryParse(m.Groups[1].Value, out var num)) continue;
            var mark = m.Groups[2].Value;
            bool attached = !string.IsNullOrWhiteSpace(mark);
            var name = m.Groups[3].Value.Trim();
            var vidPid = m.Groups[4].Value.Trim();
            var kind = m.Groups[5].Value.Trim();
            list.Add(new UsbDeviceEntry(num, attached, name, vidPid, kind));
        }
        return list;
    }

    public async Task<List<UsbDeviceEntry>> ListUsbDevicesAsync(string vmName, CancellationToken ct = default)
    {
        var output = await RunAsync(["usb", vmName], TimeSpan.FromSeconds(15), ct);
        return ParseUsbListOutput(output);
    }

    public Task AddUsbDeviceAsync(string vmName, string deviceSpec, CancellationToken ct = default) =>
        RunAsync(["usb", vmName, "--add", deviceSpec], TimeSpan.FromSeconds(20), ct);

    public Task RemoveUsbDeviceAsync(string vmName, string deviceSpec, CancellationToken ct = default) =>
        RunAsync(["usb", vmName, "--remove", deviceSpec], TimeSpan.FromSeconds(20), ct);

    public async Task<string> ReadLogTailAsync(string name, int maxBytes = 48 * 1024, CancellationToken ct = default)
    {
        var detail = await ShowVmAsync(name, ct);
        if (!File.Exists(detail.LogPath))
            return string.Empty;
        await using var fs = new FileStream(detail.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > maxBytes)
            fs.Seek(fs.Length - maxBytes, SeekOrigin.Begin);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms, ct);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string? FindDefaultInstaller()
    {
        var dir = AppPaths.InstallersDir;
        if (!Directory.Exists(dir))
            return null;
        foreach (var ext in new[] { "*.img", "*.dmg" })
        {
            var matches = Directory.GetFiles(dir, ext).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            if (matches.Length > 0)
                return matches[^1];
        }
        return null;
    }

    public static List<DoctorEntry> ParseDoctorOutput(string output)
    {
        var entries = new List<DoctorEntry>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var m = Regex.Match(line, @"^(ok|warn|fail)\s+([^:]+):\s*(.*)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                entries.Add(new DoctorEntry(
                    m.Groups[1].Value.ToLowerInvariant(),
                    m.Groups[2].Value.Trim(),
                    m.Groups[3].Value.Trim()));
            }
            else
            {
                entries.Add(new DoctorEntry("info", "note", line));
            }
        }
        return entries;
    }

    public static List<DoctorEntry> HostPrerequisiteEntries()
    {
        return
        [
            DeviceEntry("/dev/kvm", "kvm"),
            DeviceEntry("/dev/udmabuf", "udmabuf"),
        ];
    }

    private static DoctorEntry DeviceEntry(string path, string key)
    {
        var label = key == "kvm" ? "KVM 加速" : "udmabuf 共享内存";
        if (!File.Exists(path))
            return new DoctorEntry("warn", key, $"{path} 不存在（{label}不可用）");
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return new DoctorEntry("ok", key, $"{path} 可读写（{label}）");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new DoctorEntry("warn", key, $"{path} 存在但当前用户不可读写（{label}不可用）");
        }
    }

    public async Task<List<DoctorEntry>> DoctorAsync(
        bool clipboardHealthy,
        string? clipboardError,
        string? reimsUtilPath,
        CancellationToken ct = default,
        TimeSpan? timeout = null)
    {
        var entries = new List<DoctorEntry>();
        bool ctlOk = File.Exists(Binary);
        entries.Add(new DoctorEntry(
            ctlOk ? "ok" : "fail",
            "reims-ctl",
            ctlOk ? Binary : $"未找到可执行文件: {Binary}"));
        entries.AddRange(HostPrerequisiteEntries());

        bool utilOk = !string.IsNullOrEmpty(reimsUtilPath) && File.Exists(reimsUtilPath);
        entries.Add(new DoctorEntry(
            utilOk ? "ok" : "warn",
            "reims-util",
            utilOk ? reimsUtilPath! : "未检测到 reims-util（在线/离线安装器下载功能将不可用）"));

        entries.Add(new DoctorEntry(
            clipboardHealthy ? "ok" : "warn",
            "clipboard",
            clipboardHealthy ? "X11/XWayland XFixes 剪贴板桥运行正常" : $"剪贴板降级: {clipboardError ?? "未检测到 X11 DISPLAY"}"));

        if (ctlOk)
        {
            using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(60));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            try
            {
                var psi = new ProcessStartInfo(Binary)
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("doctor");
                using var proc = Process.Start(psi)
                    ?? throw new ReimsCtlException($"Failed to start {Binary}");
                proc.StandardInput.Close();
                using var reg = linked.Token.Register(() =>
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
                var outTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
                var errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                await proc.WaitForExitAsync(linked.Token);
                var stdout = await outTask;
                var stderr = await errTask;
                var combined = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
                entries.AddRange(ParseDoctorOutput(combined));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                entries.Add(new DoctorEntry("warn", "reims-ctl doctor", "环境体检超时；可重试或查看 reims-ctl 日志"));
            }
        }

        return entries;
    }

    public static List<DownloadedInstaller> ParseDownloadsOutput(string output, string? installersDir = null)
    {
        var dir = string.IsNullOrWhiteSpace(installersDir) ? AppPaths.InstallersDir : installersDir;
        var list = new List<DownloadedInstaller>();
        foreach (var raw in output.Split('\n'))
        {
            var ln = raw.Trim();
            if (string.IsNullOrEmpty(ln) ||
                ln.StartsWith("NAME ", StringComparison.Ordinal) ||
                ln.StartsWith("No ", StringComparison.OrdinalIgnoreCase) ||
                ln.Contains("reims-ctl downloads delete", StringComparison.Ordinal))
                continue;

            var cols = Regex.Split(ln, @"\s{2,}");
            if (cols.Length < 2) continue;
            var name = cols[0].Trim();
            if (string.IsNullOrEmpty(name)) continue;
            var size = cols[1].Trim();
            var desc = cols.Length >= 3 ? string.Join(" ", cols.Skip(2)).Trim() : string.Empty;
            list.Add(new DownloadedInstaller(name, size, desc, Path.Combine(dir, name)));
        }
        return list;
    }

    public async Task<List<DownloadedInstaller>> ListDownloadsAsync(CancellationToken ct = default)
    {
        var output = await RunAsync(["downloads"], TimeSpan.FromSeconds(15), ct);
        return ParseDownloadsOutput(output, AppPaths.InstallersDir);
    }

    public static string[] BuildDeleteDownloadArgs(string name) =>
        ["downloads", "delete", "--yes", name];

    public Task DeleteDownloadAsync(string name, CancellationToken ct = default) =>
        RunAsync(BuildDeleteDownloadArgs(name), TimeSpan.FromSeconds(30), ct);

    public static string DetectDefaultPrevLang(string? langEnv = null)
    {
        var raw = langEnv
            ?? Environment.GetEnvironmentVariable("LC_ALL")
            ?? Environment.GetEnvironmentVariable("LANG")
            ?? string.Empty;
        var norm = raw.Trim().ToLowerInvariant();
        if (norm.StartsWith("zh_cn", StringComparison.Ordinal) ||
            norm.StartsWith("zh-hans", StringComparison.Ordinal) ||
            norm.StartsWith("zh_sg", StringComparison.Ordinal) ||
            norm.StartsWith("zh", StringComparison.Ordinal))
        {
            return norm.StartsWith("zh_tw", StringComparison.Ordinal) || norm.StartsWith("zh_hk", StringComparison.Ordinal) || norm.StartsWith("zh-hant", StringComparison.Ordinal)
                ? "zh-Hant:253"
                : "zh-Hans:252";
        }
        return "en-US:0";
    }

    public async Task FinishEacsAsync(
        string vmDirectory,
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        var restore = AppPaths.DetectReimsRestore(Binary)
            ?? throw new ReimsCtlException("未找到 reims-restore；请先完成 reims-vgpu 安装");
        var psi = new ProcessStartInfo(restore)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("finish-eacs");
        psi.ArgumentList.Add(vmDirectory);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var proc = Process.Start(psi)
            ?? throw new ReimsCtlException($"Failed to start {restore}");
        proc.StandardInput.Close();
        using var reg = linked.Token.Register(() =>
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

        var lines = new List<string>();
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        while (true)
        {
            var line = await proc.StandardOutput.ReadLineAsync(linked.Token);
            if (line is null)
                break;
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            lock (lines) lines.Add(trimmed);
            log?.Report(trimmed);
        }
        await proc.WaitForExitAsync(linked.Token);
        var stderr = (await stderrTask).Trim();
        if (proc.ExitCode != 0)
        {
            var parts = new List<string>();
            if (lines.Count > 0)
                parts.Add(string.Join("\n", lines.TakeLast(5)));
            if (!string.IsNullOrEmpty(stderr))
                parts.Add(stderr);
            var tail = string.Join("\n", parts);
            throw new ReimsCtlException(string.IsNullOrEmpty(tail) ? $"reims-restore 退出码 {proc.ExitCode}" : tail);
        }
    }

    public async Task CreateVmAsync(
        CreateVmPlan plan,
        IProgress<string>? logProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var args = plan.ToArgs();
        var psi = new ProcessStartInfo(Binary)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)
            ?? throw new ReimsCtlException($"Failed to start {Binary}");
        using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });

        var lines = new List<string>();
        async Task DrainAsync(StreamReader reader)
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                var trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    lock (lines) lines.Add(trimmed);
                    logProgress?.Report(trimmed);
                }
            }
        }

        await Task.WhenAll(
            DrainAsync(proc.StandardOutput),
            DrainAsync(proc.StandardError),
            proc.WaitForExitAsync(ct));

        if (proc.ExitCode != 0)
        {
            var tail = lines.Count > 0 ? string.Join("\n", lines.TakeLast(5)) : $"exit code {proc.ExitCode}";
            throw new ReimsCtlException(tail);
        }
    }
}
