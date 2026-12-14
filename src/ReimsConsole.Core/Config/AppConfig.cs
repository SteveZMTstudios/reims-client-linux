using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ReimsConsole.Core.Config;

public sealed class SharedFolderConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string HostPath { get; set; } = string.Empty;
    public bool Writable { get; set; }
    public bool Enabled { get; set; } = true;
    public long Generation { get; set; } = 1;
}

public static partial class SharedFolderHelper
{
    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,47}$")]
    private static partial Regex FolderIdRegex();

    public static bool IsValidFolderId(string? id) =>
        !string.IsNullOrEmpty(id) && FolderIdRegex().IsMatch(id);

    public static string NormalizeFolderId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var sb = new StringBuilder(48);
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (sb.Length >= 48)
                break;
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                sb.Append(ch);
            else if (ch is '-' or '_' or ' ' or '.' or '/')
            {
                if (sb.Length > 0 && sb[^1] != '-')
                    sb.Append('-');
            }
        }
        return sb.ToString().Trim('-', '_');
    }

    public static string SanitizeFolderName(string? raw, string fallback = "Shared")
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsControl(ch) || ch is '|' or '/' or '\\' or ':')
                continue;
            sb.Append(ch);
        }
        var name = sb.ToString().TrimStart('.', ' ', '\t').Trim();
        if (string.IsNullOrEmpty(name))
            return fallback;
        var lower = name.ToLowerInvariant();
        if (lower is "reimsshare" or "reimssharedfolders" or "reimshostdrives")
            return fallback;
        return name;
    }

    public static string MakeUniqueId(string desired, IEnumerable<string> existingIds)
    {
        var used = new HashSet<string>(existingIds, StringComparer.Ordinal);
        var baseId = NormalizeFolderId(desired);
        if (string.IsNullOrEmpty(baseId))
            baseId = "folder";
        if (!used.Contains(baseId))
            return baseId;
        for (int i = 2; i < 1000; i++)
        {
            var suffix = $"-{i}";
            var prefix = baseId.Length + suffix.Length > 48 ? baseId[..(48 - suffix.Length)] : baseId;
            var cand = prefix + suffix;
            if (!used.Contains(cand))
                return cand;
        }
        return $"folder-{RandomNumberGenerator.GetHexString(6, lowercase: true)}";
    }
}

public sealed class VmBridgeConfig
{
    internal readonly object VmGate = new();

    public string Name { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public string SharedDir { get; set; } = string.Empty;
    public bool ShareEnabled { get; set; } = true;
    public List<SharedFolderConfig> SharedFolders { get; set; } = [];
    public bool SharedFoldersMigrated { get; set; }
    public List<string> SharedDrives { get; set; } = [];
    public bool ClipboardEnabled { get; set; } = true;
    public bool ClipboardText { get; set; } = true;
    public bool ClipboardImage { get; set; } = true;
    public bool ClipboardFiles { get; set; } = true;
    public int ClipboardMaxFileMb { get; set; } = 128;
    public bool RecoveryBootPending { get; set; }
    public string InstallGuideMode { get; set; } = string.Empty;

    public void Normalize(string vmName)
    {
        lock (VmGate)
        {
            if (string.IsNullOrWhiteSpace(Name))
                Name = vmName;
            if (string.IsNullOrWhiteSpace(Token))
                Token = RandomNumberGenerator.GetHexString(64, lowercase: true);
            if (string.IsNullOrWhiteSpace(SharedDir))
                SharedDir = AppPaths.DefaultSharedDir(Name);

            SharedFolders ??= [];
            SharedDrives ??= [];

            if (!SharedFoldersMigrated && SharedFolders.Count == 0)
            {
                SharedFolders.Add(new SharedFolderConfig
                {
                    Id = "shared",
                    Name = "Shared",
                    HostPath = SharedDir,
                    Writable = true,
                    Enabled = ShareEnabled,
                    Generation = 1,
                });
            }
            SharedFoldersMigrated = true;

            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            var normalized = new List<SharedFolderConfig>(SharedFolders.Count);
            foreach (var f in SharedFolders)
            {
                if (f is null || string.IsNullOrWhiteSpace(f.HostPath))
                    continue;
                var expanded = AppPaths.ExpandHome(f.HostPath.Trim());
                var dirName = Path.GetFileName(expanded.TrimEnd(Path.DirectorySeparatorChar));
                var id = SharedFolderHelper.IsValidFolderId(f.Id) && !usedIds.Contains(f.Id)
                    ? f.Id
                    : SharedFolderHelper.MakeUniqueId(
                        string.IsNullOrWhiteSpace(f.Id) ? (string.IsNullOrWhiteSpace(f.Name) ? dirName : f.Name) : f.Id,
                        usedIds);
                usedIds.Add(id);
                f.Id = id;
                f.HostPath = expanded;
                f.Name = SharedFolderHelper.SanitizeFolderName(f.Name, string.IsNullOrWhiteSpace(dirName) ? id : dirName);
                if (f.Generation <= 0)
                    f.Generation = 1;
                normalized.Add(f);
            }
            SharedFolders = normalized;

            SharedDrives = SharedDrives
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            ClipboardMaxFileMb = Math.Clamp(ClipboardMaxFileMb, 1, 512);
        }
    }

    public IReadOnlyList<SharedFolderConfig> GetSharedFoldersSnapshot()
    {
        lock (VmGate)
        {
            SharedFolders ??= [];
            return SharedFolders
                .Where(f => f is not null)
                .Select(f => new SharedFolderConfig
                {
                    Id = f.Id,
                    Name = f.Name,
                    HostPath = f.HostPath,
                    Writable = f.Writable,
                    Enabled = f.Enabled,
                    Generation = f.Generation,
                })
                .ToArray();
        }
    }

    public IReadOnlyList<string> GetSharedDrivesSnapshot()
    {
        lock (VmGate)
        {
            SharedDrives ??= [];
            return SharedDrives.ToArray();
        }
    }

    public SharedFolderConfig AddSharedFolder(string hostPath, string? name = null, bool writable = false)
    {
        lock (VmGate)
        {
            SharedFolders ??= [];
            var expanded = Path.GetFullPath(AppPaths.ExpandHome(hostPath.Trim()));
            var dirName = Path.GetFileName(expanded.TrimEnd(Path.DirectorySeparatorChar));
            var safeName = SharedFolderHelper.SanitizeFolderName(
                string.IsNullOrWhiteSpace(name) ? dirName : name,
                "Shared");
            var id = SharedFolderHelper.MakeUniqueId(safeName, SharedFolders.Select(f => f.Id));
            var cfg = new SharedFolderConfig
            {
                Id = id,
                Name = safeName,
                HostPath = expanded,
                Writable = writable,
                Enabled = true,
                Generation = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            SharedFolders.Add(cfg);
            return cfg;
        }
    }

    public bool UpdateSharedFolder(string id, Action<SharedFolderConfig> mutate)
    {
        lock (VmGate)
        {
            SharedFolders ??= [];
            var folder = SharedFolders.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.Ordinal));
            if (folder is null)
                return false;
            mutate(folder);
            return true;
        }
    }

    public bool RemoveSharedFolder(string id)
    {
        lock (VmGate)
        {
            SharedFolders ??= [];
            return SharedFolders.RemoveAll(f => string.Equals(f.Id, id, StringComparison.Ordinal)) > 0;
        }
    }

    public void SetDriveEnabled(string mountPath, bool enabled)
    {
        lock (VmGate)
        {
            SharedDrives ??= [];
            if (enabled)
            {
                if (!SharedDrives.Contains(mountPath, StringComparer.Ordinal))
                    SharedDrives.Add(mountPath);
            }
            else
            {
                SharedDrives.RemoveAll(p => string.Equals(p, mountPath, StringComparison.Ordinal));
            }
        }
    }
}

public static class AppPaths
{
    public const int DefaultBridgePort = 19847;
    public const int MaxBridgePort = 19860;

    public static string HomeDir =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string XdgConfigDir
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var baseDir = !string.IsNullOrWhiteSpace(xdg) ? xdg : Path.Combine(HomeDir, ".config");
            return Path.Combine(baseDir, "reims-console");
        }
    }

    public static string XdgCacheDir
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            var baseDir = !string.IsNullOrWhiteSpace(xdg) ? xdg : Path.Combine(HomeDir, ".cache");
            return Path.Combine(baseDir, "reims-console");
        }
    }

    public static string ClipStagingDir => Path.Combine(XdgCacheDir, "clip-staging");
    public static string GuestImagesDir => Path.Combine(XdgCacheDir, "guest-tools");
    public static string DefaultConfigFile => Path.Combine(XdgConfigDir, "config.json");

    /// <summary>
    /// The data directory reims-ctl uses, following its precedence:
    /// <c>REIMS_CTL_DATA_DIR</c>, then an absolute <c>XDG_DATA_HOME</c>, then
    /// <c>~/.local/share</c>, each without the trailing <c>reims-ctl</c>.
    /// </summary>
    public static string ReimsCtlDataDir => ResolveReimsCtlDataDir(
        Environment.GetEnvironmentVariable("REIMS_CTL_DATA_DIR"),
        Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
        HomeDir);

    public static string ResolveReimsCtlDataDir(string? reimsCtlDataDir, string? xdgDataHome, string homeDir)
    {
        if (!string.IsNullOrWhiteSpace(reimsCtlDataDir))
            return Path.GetFullPath(reimsCtlDataDir.Trim());
        var baseDir = !string.IsNullOrWhiteSpace(xdgDataHome) && Path.IsPathRooted(xdgDataHome)
            ? xdgDataHome
            : Path.Combine(homeDir, ".local", "share");
        return Path.Combine(baseDir, "reims-ctl");
    }

    public static string InstallersDir => Path.Combine(ReimsCtlDataDir, "installers");
    public static string DefaultVmsDir => Path.Combine(ReimsCtlDataDir, "vms");

    public static string DefaultSharedDir(string vmName)
    {
        var root = Path.Combine(HomeDir, "Shared");
        return string.Equals(vmName, "mac", StringComparison.Ordinal)
            ? root
            : Path.Combine(root, vmName);
    }

    public static string ExpandHome(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        if (path == "~")
            return HomeDir;
        if (path.StartsWith("~/", StringComparison.Ordinal))
            return Path.Combine(HomeDir, path[2..]);
        return path;
    }

    public static string DetectReimsCtl(string? configured = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
            candidates.Add(ExpandHome(configured.Trim()));

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir, "reims-ctl"));

        candidates.Add(Path.Combine(HomeDir, ".cargo", "bin", "reims-ctl"));

        foreach (var cand in candidates)
        {
            try
            {
                if (File.Exists(cand))
                {
                    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
                        return cand;
                    var mode = File.GetUnixFileMode(cand);
                    if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                        return cand;
                }
            }
            catch
            {
                // Ignore inaccessible candidate entries
            }
        }

        return Path.Combine(HomeDir, ".cargo", "bin", "reims-ctl");
    }

    public static string? DetectReimsUtil(string? reimsCtlBinary = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(reimsCtlBinary))
        {
            var ctlDir = Path.GetDirectoryName(ExpandHome(reimsCtlBinary.Trim()));
            if (!string.IsNullOrEmpty(ctlDir))
                candidates.Add(Path.Combine(ctlDir, "reims-util"));
        }
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir, "reims-util"));
        candidates.Add(Path.Combine(HomeDir, ".cargo", "bin", "reims-util"));

        foreach (var cand in candidates)
        {
            try
            {
                if (!File.Exists(cand)) continue;
                if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
                    return cand;
                var mode = File.GetUnixFileMode(cand);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return cand;
            }
            catch { }
        }
        return null;
    }

    public static string? DetectReimsRestore(string? reimsCtlBinary = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(reimsCtlBinary))
        {
            var ctlDir = Path.GetDirectoryName(ExpandHome(reimsCtlBinary.Trim()));
            if (!string.IsNullOrEmpty(ctlDir))
                candidates.Add(Path.Combine(ctlDir, "reims-restore"));
        }
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir, "reims-restore"));
        candidates.Add(Path.Combine(HomeDir, ".cargo", "bin", "reims-restore"));

        foreach (var cand in candidates)
        {
            try
            {
                if (!File.Exists(cand)) continue;
                if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
                    return cand;
                var mode = File.GetUnixFileMode(cand);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return cand;
            }
            catch { }
        }
        return null;
    }
}

public sealed class AppConfig
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();

    public string ReimsCtlPath { get; set; } = string.Empty;
    public int BridgePort { get; set; } = AppPaths.DefaultBridgePort;
    public string ActiveVm { get; set; } = string.Empty;
    public Dictionary<string, VmBridgeConfig> Vms { get; set; } = new(StringComparer.Ordinal);

    public string ResolvedReimsCtl() => AppPaths.DetectReimsCtl(ReimsCtlPath);

    public VmBridgeConfig EnsureVm(string name)
    {
        lock (_gate)
        {
            if (!Vms.TryGetValue(name, out var vm))
            {
                vm = new VmBridgeConfig { Name = name };
                Vms[name] = vm;
            }
            vm.Normalize(name);
            return vm;
        }
    }

    public void RemoveVm(string name)
    {
        lock (_gate)
        {
            Vms.Remove(name);
            if (string.Equals(ActiveVm, name, StringComparison.Ordinal))
                ActiveVm = Vms.Keys.FirstOrDefault() ?? string.Empty;
        }
    }

    public VmBridgeConfig? MatchToken(string token, string? vmHint = null)
    {
        if (string.IsNullOrEmpty(token))
            return null;
        var tokenBytes = System.Text.Encoding.UTF8.GetBytes(token);
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(vmHint) && Vms.TryGetValue(vmHint, out var hinted))
            {
                var hBytes = System.Text.Encoding.UTF8.GetBytes(hinted.Token);
                if (CryptographicOperations.FixedTimeEquals(tokenBytes, hBytes))
                    return hinted;
            }

            foreach (var vm in Vms.Values)
            {
                var vBytes = System.Text.Encoding.UTF8.GetBytes(vm.Token);
                if (CryptographicOperations.FixedTimeEquals(tokenBytes, vBytes))
                    return vm;
            }
        }
        return null;
    }

    public static AppConfig Load(string? path = null)
    {
        var cfgPath = path ?? AppPaths.DefaultConfigFile;
        if (!File.Exists(cfgPath))
        {
            var fresh = new AppConfig { ReimsCtlPath = AppPaths.DetectReimsCtl() };
            fresh.Save(cfgPath);
            return fresh;
        }

        AppConfig cfg;
        try
        {
            var json = File.ReadAllText(cfgPath);
            cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts) ?? new AppConfig();
        }
        catch (Exception ex)
        {
            var bak = $"{cfgPath}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.bak";
            try
            {
                File.Copy(cfgPath, bak, overwrite: true);
                if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                    File.SetUnixFileMode(bak, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Console.Error.WriteLine($"Warning: failed to parse config '{cfgPath}' ({ex.Message}); backed up to '{bak}'.");
            }
            catch
            {
                Console.Error.WriteLine($"Warning: failed to parse config '{cfgPath}' ({ex.Message}).");
            }
            cfg = new AppConfig();
        }

        if (cfg.BridgePort is < 1024 or > 65535)
            cfg.BridgePort = AppPaths.DefaultBridgePort;
        cfg.Vms ??= new Dictionary<string, VmBridgeConfig>(StringComparer.Ordinal);
        foreach (var key in cfg.Vms.Keys.ToArray())
        {
            var vm = cfg.Vms[key];
            if (vm is null)
            {
                vm = new VmBridgeConfig { Name = key };
                cfg.Vms[key] = vm;
            }
            vm.Normalize(key);
        }
        return cfg;
    }

    public void Save(string? path = null)
    {
        var cfgPath = path ?? AppPaths.DefaultConfigFile;
        var dir = Path.GetDirectoryName(cfgPath)!;
        Directory.CreateDirectory(dir);

        string payload;
        lock (_gate)
        {
            var entered = new List<VmBridgeConfig>();
            try
            {
                foreach (var vm in Vms.Values)
                {
                    if (vm is null) continue;
                    Monitor.Enter(vm.VmGate);
                    entered.Add(vm);
                }
                payload = JsonSerializer.Serialize(this, JsonOpts) + "\n";
            }
            finally
            {
                for (int i = entered.Count - 1; i >= 0; i--)
                    Monitor.Exit(entered[i].VmGate);
            }
        }

        var tmp = Path.Combine(dir, $".config.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, payload);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, cfgPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
