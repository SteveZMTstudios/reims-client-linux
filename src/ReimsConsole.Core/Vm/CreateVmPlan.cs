using System.Text.RegularExpressions;
using ReimsConsole.Core.Config;

namespace ReimsConsole.Core.Vm;

/// <summary>
/// Turns a <see cref="CreateVmRequest"/> plus a base directory into the final VM
/// directory, validates everything <c>reims-ctl create</c> relies on, and builds
/// its argument list. The UI should construct a plan once and hand the same plan
/// to <see cref="ReimsCtlClient.CreateVmAsync"/>.
/// </summary>
public sealed partial class CreateVmPlan
{
    private const string CreatingMarker = ".reims-ctl-creating";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex VmNameRegex();

    private readonly CreateVmRequest _request;
    private readonly string[] _args;

    public string TargetDirectory { get; }
    public string Name => _request.Name;

    /// <summary>
    /// A defensive copy of the validated request. Mutating it cannot change the
    /// arguments this plan already holds.
    /// </summary>
    public CreateVmRequest Request => _request.Clone();

    private CreateVmPlan(CreateVmRequest request, string targetDirectory, string[] args)
    {
        _request = request;
        TargetDirectory = targetDirectory;
        _args = args;
    }

    public string[] ToArgs() => [.. _args];

    /// <summary>
    /// The same request and target directory after an installer has been downloaded
    /// or resolved. The pre-download <c>--macos</c>/<c>--offline</c> form becomes an
    /// explicit <c>--installer</c> plan; a target that stopped being usable fails
    /// validation instead of silently moving.
    /// </summary>
    public CreateVmPlan WithInstaller(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath))
            throw new ArgumentException("installerPath is required", nameof(installerPath));

        var req = Request;
        req.InstallerPath = installerPath;
        req.MacOsVersion = null;
        return Create(req, TargetDirectory);
    }

    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var trimmed = name.Trim();
        return trimmed.Length <= 64 && VmNameRegex().IsMatch(trimmed);
    }

    public static CreateVmPlan Build(CreateVmRequest request, string? baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);

        var req = request.Clone();
        req.Name = (req.Name ?? string.Empty).Trim();
        if (!IsValidName(req.Name))
        {
            throw new ArgumentException(
                "VM name must start with a letter or digit and contain only letters, digits, '.', '_' or '-' (max 64 characters)",
                nameof(CreateVmRequest.Name));
        }

        var resolvedBase = PrepareBaseDirectory(baseDirectory);
        var target = ResolveTargetDirectory(req.Name, resolvedBase);
        return Create(req, target);
    }

    private static CreateVmPlan Create(CreateVmRequest req, string target)
    {
        ValidateTargetDirectory(target);

        NormalizeSourcePaths(req);
        ValidateSource(req);
        ValidateOpenCore(req);
        ValidateConflicts(req);

        var args = BuildArgs(req, target);
        return new CreateVmPlan(req, target, args);
    }

    /// <summary>
    /// The base directory a request will create the VM under. A blank value means
    /// <see cref="AppPaths.DefaultVmsDir"/>; the returned path is absolute.
    /// </summary>
    public static string ResolveBaseDirectory(string? baseDirectory)
    {
        var value = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppPaths.DefaultVmsDir
            : AppPaths.ExpandHome(baseDirectory.Trim());
        if (string.IsNullOrEmpty(value))
            value = Path.DirectorySeparatorChar.ToString();
        return Path.GetFullPath(value);
    }

    /// <summary>
    /// The final directory for <paramref name="vmName"/>, without creating it. If the
    /// picked base directory already has the VM's name and is empty (or only holds an
    /// interrupted create's marker), it is used as-is instead of nesting the name twice.
    /// </summary>
    public static string ResolveTargetDirectory(string vmName, string? baseDirectory)
    {
        var cleanName = IsValidName(vmName) ? vmName.Trim() : "mac";
        var baseDir = ResolveBaseDirectory(baseDirectory);
        var leaf = Path.GetFileName(baseDir.TrimEnd(Path.DirectorySeparatorChar));
        if (string.Equals(leaf, cleanName, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(baseDir) ||
                    !Directory.EnumerateFileSystemEntries(baseDir).Any() ||
                    File.Exists(Path.Combine(baseDir, CreatingMarker)))
                {
                    return baseDir;
                }
            }
            catch
            {
                // Fall back to nesting under the picked directory.
            }
        }
        return Path.GetFullPath(Path.Combine(baseDir, cleanName));
    }

    public static void ValidateTargetDirectory(string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
            throw new InvalidOperationException("VM target directory is empty");

        var full = Path.GetFullPath(targetDirectory);
        if (File.Exists(full))
            throw new InvalidOperationException($"VM target is a file, not a directory: {full}");

        if (!Directory.Exists(full))
        {
            EnsureNoFileAncestor(full);
            return;
        }

        if (File.Exists(Path.Combine(full, "vm.toml")))
            throw new InvalidOperationException($"VM target already contains vm.toml: {full}");
        try
        {
            if (!Directory.EnumerateFileSystemEntries(full).Any())
                return;
            // reims-ctl marks a directory while it creates a VM. A marker without a
            // vm.toml is what an interrupted create left, and the next create reclaims
            // it. Refusing it here would make cancel/failed-create retries impossible.
            if (File.Exists(Path.Combine(full, CreatingMarker)))
                return;
            throw new InvalidOperationException(
                $"VM target directory is not empty: {full}. Delete that directory and retry.");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException($"VM target directory is not readable: {full}", ex);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"VM target directory cannot be read: {full}: {ex.Message}", ex);
        }
    }

    public static void ValidateSource(CreateVmRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.SourceKind == VmCreateSourceKind.Ipsw)
        {
            if (string.IsNullOrWhiteSpace(request.IpswPath))
                throw new InvalidOperationException("IpswPath is required for an arm64 VM");
            if (!string.Equals(request.IpswPath, "latest", StringComparison.OrdinalIgnoreCase) &&
                IsIpswPathLike(request.IpswPath))
            {
                var ipsw = AppPaths.ExpandHome(request.IpswPath.Trim());
                if (!File.Exists(ipsw))
                    throw new InvalidOperationException($"IPSW image not found: {request.IpswPath}");
            }
            return;
        }

        if (request.SourceKind == VmCreateSourceKind.ImportDisk)
        {
            if (string.IsNullOrWhiteSpace(request.DiskPath))
                throw new InvalidOperationException("DiskPath is required when importing an existing disk");
            var disk = AppPaths.ExpandHome(request.DiskPath.Trim());
            RejectIncompleteDownload(disk, "Disk image");
            if (!File.Exists(disk))
                throw new InvalidOperationException($"Disk image not found: {request.DiskPath}");
            return;
        }

        if (!string.IsNullOrWhiteSpace(request.InstallerPath))
        {
            var installer = AppPaths.ExpandHome(request.InstallerPath.Trim());
            RejectIncompleteDownload(installer, "Installer image");
            if (!File.Exists(installer))
                throw new InvalidOperationException($"Installer image not found: {request.InstallerPath}");
            return;
        }

        if (string.IsNullOrWhiteSpace(request.MacOsVersion))
            throw new InvalidOperationException("InstallerPath or MacOsVersion is required");
    }

    public static void ValidateOpenCore(CreateVmRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.OpenCorePath))
            return;

        var path = AppPaths.ExpandHome(request.OpenCorePath.Trim());
        if (!File.Exists(path))
            throw new InvalidOperationException($"OpenCore image not found: {request.OpenCorePath}");
        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        if (!File.Exists(Path.Combine(dir, "OVMF_CODE.fd")) ||
            !File.Exists(Path.Combine(dir, "OVMF_VARS.fd")))
        {
            throw new InvalidOperationException(
                $"OpenCore image must have OVMF_CODE.fd and OVMF_VARS.fd beside it: {request.OpenCorePath}");
        }
    }

    private static bool IsDirectoryWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".reims_write_probe_{Guid.NewGuid():N}");
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string PrepareBaseDirectory(string? baseDirectory)
    {
        var isDefault = string.IsNullOrWhiteSpace(baseDirectory);
        var resolved = ResolveBaseDirectory(baseDirectory);
        if (isDefault && !Directory.Exists(resolved))
        {
            try
            {
                Directory.CreateDirectory(resolved);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"VM storage directory cannot be created: {resolved}", ex);
            }
        }
        if (!Directory.Exists(resolved))
            throw new InvalidOperationException($"VM storage directory does not exist: {resolved}");
        if (File.Exists(Path.Combine(resolved, "vm.toml")))
        {
            throw new InvalidOperationException(
                $"VM storage directory is itself a VM: {resolved}. Pick its parent directory instead.");
        }
        if (!IsDirectoryWritable(resolved))
            throw new InvalidOperationException($"VM storage directory is not writable: {resolved}");
        return resolved;
    }

    private static void EnsureNoFileAncestor(string fullTarget)
    {
        for (var dir = Path.GetDirectoryName(fullTarget);
             !string.IsNullOrEmpty(dir);
             dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(dir))
                throw new InvalidOperationException($"VM target parent is a file, not a directory: {dir}");
            if (Directory.Exists(dir))
                return;
        }
    }

    private static void NormalizeSourcePaths(CreateVmRequest request)
    {
        request.InstallerPath = ExpandOrNull(request.InstallerPath);
        request.DiskPath = ExpandOrNull(request.DiskPath);
        request.OpenCorePath = ExpandOrNull(request.OpenCorePath);
        request.IpswPath = NormalizeIpsw(request.IpswPath);
    }

    private static string? NormalizeIpsw(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        if (string.Equals(trimmed, "latest", StringComparison.OrdinalIgnoreCase))
            return "latest";
        return IsIpswPathLike(trimmed) ? Path.GetFullPath(AppPaths.ExpandHome(trimmed)) : trimmed;
    }

    private static bool IsIpswPathLike(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Contains(Path.DirectorySeparatorChar) ||
               trimmed.Contains(Path.AltDirectorySeparatorChar) ||
               trimmed.StartsWith("~", StringComparison.Ordinal) ||
               trimmed.StartsWith(".", StringComparison.Ordinal) ||
               trimmed.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExpandOrNull(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(AppPaths.ExpandHome(path.Trim()));

    private static void RejectIncompleteDownload(string path, string what)
    {
        if (InstallerCatalog.IsPartial(path))
        {
            throw new InvalidOperationException(
                $"{what} is still downloading ({Path.GetFileName(path)}); wait for it to finish.");
        }
    }

    private static void ValidateConflicts(CreateVmRequest request)
    {
        if (request.SourceKind != VmCreateSourceKind.Ipsw &&
            !string.IsNullOrWhiteSpace(request.IpswPath))
        {
            throw new InvalidOperationException("IpswPath is only for an IPSW VM.");
        }

        if (request.SourceKind == VmCreateSourceKind.Ipsw)
        {
            if (!string.IsNullOrWhiteSpace(request.InstallerPath) ||
                !string.IsNullOrWhiteSpace(request.MacOsVersion) ||
                !string.IsNullOrWhiteSpace(request.DiskPath) ||
                !string.IsNullOrWhiteSpace(request.OpenCorePath) ||
                !string.IsNullOrWhiteSpace(request.PrevLang))
            {
                throw new InvalidOperationException(
                    "An IPSW VM takes neither an installer, a disk, OpenCore, nor PrevLang.");
            }
            return;
        }

        if (request.SourceKind == VmCreateSourceKind.ImportDisk)
        {
            if (!string.IsNullOrWhiteSpace(request.InstallerPath))
                throw new InvalidOperationException("InstallerPath is only for installer-based creation.");
            if (!string.IsNullOrWhiteSpace(request.MacOsVersion))
                throw new InvalidOperationException("MacOsVersion is only for installer-based creation.");
            if (!string.IsNullOrWhiteSpace(request.PrevLang))
                throw new InvalidOperationException("PrevLang is only for installer-based creation.");
        }
        else if (!string.IsNullOrWhiteSpace(request.InstallerPath) &&
                 !string.IsNullOrWhiteSpace(request.MacOsVersion))
        {
            throw new InvalidOperationException("Give macOS to download or an installer, not both.");
        }
        if (!string.IsNullOrWhiteSpace(request.PrevLang) &&
            !string.IsNullOrWhiteSpace(request.OpenCorePath))
        {
            throw new InvalidOperationException(
                "PrevLang is refused together with OpenCore; leave the language unset when using an OpenCore image.");
        }
    }

    private static string[] BuildArgs(CreateVmRequest req, string targetDirectory)
    {
        var args = new List<string> { "create", req.Name, "--dir", targetDirectory };
        if (req.Cpus > 0)
            args.AddRange(["--cpus", req.Cpus.ToString()]);
        if (!string.IsNullOrWhiteSpace(req.Memory))
            args.AddRange(["--memory", req.Memory.Trim()]);

        if (req.SourceKind == VmCreateSourceKind.Ipsw)
        {
            if (string.IsNullOrWhiteSpace(req.IpswPath))
                throw new ArgumentException("IpswPath is required for an IPSW VM", nameof(req));
            if (!string.IsNullOrWhiteSpace(req.DiskSize))
                args.AddRange(["--disk-size", req.DiskSize.Trim()]);
            args.AddRange(["--ipsw", req.IpswPath]);
        }
        else if (req.SourceKind == VmCreateSourceKind.ImportDisk)
        {
            if (string.IsNullOrWhiteSpace(req.DiskPath))
                throw new ArgumentException("DiskPath is required for ImportDisk", nameof(req));
            args.AddRange(["--disk", req.DiskPath]);
            args.AddRange(["--disk-mode", string.IsNullOrWhiteSpace(req.DiskMode) ? "copy" : req.DiskMode.Trim()]);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(req.DiskSize))
                args.AddRange(["--disk-size", req.DiskSize.Trim()]);
            if (!string.IsNullOrWhiteSpace(req.InstallerPath))
            {
                args.AddRange(["--installer", req.InstallerPath]);
            }
            else if (!string.IsNullOrWhiteSpace(req.MacOsVersion))
            {
                args.AddRange(["--macos", req.MacOsVersion.Trim()]);
                if (req.SourceKind == VmCreateSourceKind.OfflineInstaller)
                    args.Add("--offline");
            }
            else
            {
                throw new ArgumentException(
                    "InstallerPath or MacOsVersion is required for installer-based creation", nameof(req));
            }
            if (!string.IsNullOrWhiteSpace(req.PrevLang))
                args.AddRange(["--prev-lang", req.PrevLang.Trim()]);
        }

        if (!string.IsNullOrWhiteSpace(req.OpenCorePath))
            args.AddRange(["--opencore", req.OpenCorePath]);
        if (!req.NetworkEnabled)
            args.AddRange(["--network", "false"]);
        if (!string.IsNullOrWhiteSpace(req.Resolution))
            args.AddRange(["--resolution", req.Resolution.Trim()]);

        return [.. args];
    }
}
