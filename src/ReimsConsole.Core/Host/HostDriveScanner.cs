using ReimsConsole.Core.Config;

namespace ReimsConsole.Core.Host;

public sealed record HostDriveEntry(
    string Id,
    string Name,
    string MountPath,
    string Device,
    string FsType);

public static class HostDriveScanner
{
    private static readonly HashSet<string> IgnoredFsTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "proc", "sysfs", "tmpfs", "devtmpfs", "devpts", "cgroup", "cgroup2",
        "pstore", "bpf", "debugfs", "tracefs", "securityfs", "configfs",
        "fusectl", "mqueue", "hugetlbfs", "squashfs", "overlay", "autofs",
        "nsfs", "efivarfs", "binfmt_misc", "ramfs", "rpc_pipefs", "selinuxfs",
        "fuse.portal", "fuse.gvfsd-fuse", "fuse.doc", "fuse.sshfs", "fuse.revokefs-fuse",
    };

    private static readonly string[] IgnoredMountPrefixes =
    [
        "/proc", "/sys", "/dev", "/boot", "/snap", "/var/lib/docker",
        "/var/lib/containers", "/var/lib/flatpak", "/run/user", "/run/docker",
    ];

    public static IReadOnlyList<HostDriveEntry> Scan()
    {
        const string mountsPath = "/proc/mounts";
        if (!File.Exists(mountsPath))
            return [];
        try
        {
            return ParseProcMounts(File.ReadAllText(mountsPath));
        }
        catch
        {
            return [];
        }
    }

    public static IReadOnlyList<HostDriveEntry> ParseProcMounts(string content)
    {
        var result = new List<HostDriveEntry>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var usedIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawLine in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
                continue;
            var device = UnescapeMountField(parts[0]);
            var mountPath = UnescapeMountField(parts[1]);
            var fsType = parts[2];

            if (IgnoredFsTypes.Contains(fsType))
                continue;
            if (!device.StartsWith("/dev/", StringComparison.Ordinal))
                continue;
            if (device.StartsWith("/dev/loop", StringComparison.Ordinal))
                continue;
            if (IsIgnoredMountPath(mountPath))
                continue;
            if (!seenPaths.Add(mountPath))
                continue;

            var (rawId, rawName) = BuildDriveLabel(mountPath, device);
            var id = SharedFolderHelper.MakeUniqueId(rawId, usedIds);
            usedIds.Add(id);
            result.Add(new HostDriveEntry(id, rawName, mountPath, device, fsType));
        }

        result.Sort((a, b) =>
        {
            if (a.MountPath == "/") return -1;
            if (b.MountPath == "/") return 1;
            return string.Compare(a.MountPath, b.MountPath, StringComparison.Ordinal);
        });
        return result;
    }

    private static bool IsIgnoredMountPath(string mountPath)
    {
        if (string.IsNullOrEmpty(mountPath) || !mountPath.StartsWith('/'))
            return true;
        if (mountPath == "/")
            return false;
        foreach (var prefix in IgnoredMountPrefixes)
        {
            if (mountPath == prefix || mountPath.StartsWith(prefix + "/", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static (string Id, string Name) BuildDriveLabel(string mountPath, string device)
    {
        if (mountPath == "/")
            return ("root", "Root");
        if (mountPath == "/home")
            return ("home", "Home");
        var baseName = Path.GetFileName(mountPath.TrimEnd('/'));
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = Path.GetFileName(device);
        var name = SharedFolderHelper.SanitizeFolderName(baseName, "Drive");
        var id = SharedFolderHelper.NormalizeFolderId(baseName);
        if (string.IsNullOrEmpty(id))
            id = "drive";
        return (id, name);
    }

    private static string UnescapeMountField(string field) =>
        field.Replace("\\040", " ")
             .Replace("\\011", "\t")
             .Replace("\\012", "\n")
             .Replace("\\134", "\\");
}
