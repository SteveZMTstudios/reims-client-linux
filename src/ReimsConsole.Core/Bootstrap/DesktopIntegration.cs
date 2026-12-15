namespace ReimsConsole.Core.Bootstrap;

public sealed record DesktopInstallResult(
    string ShareDirectory,
    string BinaryPath,
    string DesktopFilePath,
    string IconPath);

public sealed record DesktopUninstallResult(
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Failed,
    bool Refused = false);

/// <summary>
/// Copies the running app bundle into the user's local share/bin directories and
/// writes a desktop entry, so the app can be installed from its own GUI instead of
/// by a terminal command. The separately installed upstream checkout under
/// <c>bootstrap/</c> is never touched.
/// </summary>
public static class DesktopIntegration
{
    public const string ExecutableName = "reims-console";
    public const string DesktopFileName = "io.reims.Console.desktop";
    public const string IconFileName = "reims-macos.svg";
    private const string BootstrapDirectoryName = "bootstrap";

    public static string BuildDesktopEntry(string execPath, string iconPath) =>
        $"""
        [Desktop Entry]
        Type=Application
        Version=1.0
        Name=Reims macOS Console
        Name[zh_CN]=Reims macOS 虚拟机控制台
        GenericName=Virtual Machine Console
        Comment=Manage macOS VMs, Host Bridge clipboard, and Guest Tools (reims-vgpu)
        Comment[zh_CN]=管理 macOS 虚拟机、宿客剪贴板与共享目录（reims-vgpu）
        Exec={EscapeDesktopExec(execPath)}
        Icon={EscapeDesktopIcon(iconPath)}
        StartupWMClass=io.reims.Console
        Terminal=false
        StartupNotify=false
        Categories=System;Emulator;
        Keywords=macos;reims;vm;virtual;console;
        """ + "\n";

    public static string EscapeDesktopExec(string path) =>
        QuoteDesktopValue(path).Replace("%", "%%", StringComparison.Ordinal);

    public static string EscapeDesktopIcon(string path) => QuoteDesktopValue(path);

    private static string QuoteDesktopValue(string value)
    {
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal)
                           .Replace("\"", "\\\"", StringComparison.Ordinal)
                           .Replace("$", "\\$", StringComparison.Ordinal)
                           .Replace("`", "\\`", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    public static DesktopInstallResult Install(string sourceDirectory, string homeDirectory, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory))
            throw new ArgumentException("sourceDirectory is required", nameof(sourceDirectory));
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException($"app bundle not found: {sourceDirectory}");

        var shareDir = Path.Combine(homeDirectory, ".local", "share", "reims-console");
        var binDir = Path.Combine(homeDirectory, ".local", "bin");
        var appsDir = Path.Combine(homeDirectory, ".local", "share", "applications");
        var iconsDir = Path.Combine(homeDirectory, ".local", "share", "icons");

        var sourceFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        var shareFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(shareDir));
        var alreadyInShare = string.Equals(sourceFull, shareFull, StringComparison.Ordinal) ||
                             sourceFull.StartsWith(shareFull + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        if (!alreadyInShare)
        {
            log?.Invoke($"复制运行文件到 {shareDir}");
            if (Directory.Exists(shareDir))
                DeleteBundleContents(shareDir);
            CopyDirectory(sourceDirectory, shareDir);
        }
        else
        {
            log?.Invoke($"当前运行目录已是 {shareDir}，只修复桌面入口");
            Directory.CreateDirectory(shareDir);
        }

        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(appsDir);
        Directory.CreateDirectory(iconsDir);

        var binaryPath = Path.Combine(shareDir, ExecutableName);
        EnsureExecutable(binaryPath);
        var linkPath = Path.Combine(binDir, ExecutableName);
        ReplaceSymlink(linkPath, binaryPath);

        var sourceIcon = Path.Combine(sourceDirectory, IconFileName);
        if (!File.Exists(sourceIcon))
            throw new FileNotFoundException($"app icon not found beside the executable: {sourceIcon}");
        var iconPath = Path.Combine(iconsDir, IconFileName);
        File.Copy(sourceIcon, iconPath, overwrite: true);

        var desktopPath = Path.Combine(appsDir, DesktopFileName);
        File.WriteAllText(desktopPath, BuildDesktopEntry(binaryPath, iconPath));

        // Remove the pre-rename entry so stale launchers do not survive an update.
        foreach (var legacyName in new[] { "reims-console.desktop", "reims-mac.desktop" })
        {
            var legacyDesktop = Path.Combine(appsDir, legacyName);
            if (File.Exists(legacyDesktop))
                File.Delete(legacyDesktop);
        }

        log?.Invoke($"桌面入口: {desktopPath}");
        return new DesktopInstallResult(shareDir, binaryPath, desktopPath, iconPath);
    }

    public static DesktopUninstallResult Uninstall(string homeDirectory, string? runningDirectory = null)
    {
        var removed = new List<string>();
        var failed = new List<string>();
        var shareDir = Path.Combine(homeDirectory, ".local", "share", "reims-console");
        if (!string.IsNullOrWhiteSpace(runningDirectory))
        {
            var shareFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(shareDir));
            var runningFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runningDirectory));
            if (string.Equals(runningFull, shareFull, StringComparison.Ordinal) ||
                runningFull.StartsWith(shareFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return new DesktopUninstallResult([], [shareDir], Refused: true);
            }
        }

        var linkPath = Path.Combine(homeDirectory, ".local", "bin", ExecutableName);
        var appsDir = Path.Combine(homeDirectory, ".local", "share", "applications");
        var iconsDir = Path.Combine(homeDirectory, ".local", "share", "icons");

        TryDeleteFile(linkPath, removed, failed);
        if (Directory.Exists(shareDir))
        {
            DeleteBundleContents(shareDir, removed, failed);
            TryDeleteDirectoryIfEmpty(shareDir, removed, failed);
        }
        TryDeleteFile(Path.Combine(appsDir, DesktopFileName), removed, failed);
        TryDeleteFile(Path.Combine(appsDir, "reims-console.desktop"), removed, failed);
        TryDeleteFile(Path.Combine(appsDir, "reims-mac.desktop"), removed, failed);
        TryDeleteFile(Path.Combine(iconsDir, IconFileName), removed, failed);
        return new DesktopUninstallResult(removed, failed);
    }

    private static void DeleteBundleContents(string directory) =>
        DeleteBundleContents(directory, null, null);

    private static void DeleteBundleContents(
        string directory,
        List<string>? removed,
        List<string>? failed)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            TryDeleteFile(file, removed, failed, throwOnFailure: removed is null);
        }
        foreach (var dir in Directory.EnumerateDirectories(directory))
        {
            if (string.Equals(Path.GetFileName(dir), BootstrapDirectoryName, StringComparison.Ordinal))
                continue;
            try
            {
                Directory.Delete(dir, recursive: true);
                removed?.Add(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (removed is null)
                    throw;
                failed?.Add(dir);
            }
        }
    }

    private static void TryDeleteFile(
        string path,
        List<string>? removed,
        List<string>? failed,
        bool throwOnFailure = false)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                removed?.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (throwOnFailure)
                throw;
            failed?.Add(path);
        }
    }

    private static void TryDeleteDirectoryIfEmpty(
        string path,
        List<string> removed,
        List<string> failed)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
                removed.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failed.Add(path);
        }
    }

    public static void CopyDirectory(string source, string destination, Action<string>? log = null)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            Directory.CreateDirectory(Path.Combine(destination, rel));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            var dest = Path.Combine(destination, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
            PreserveUnixMode(file, dest);
        }
        log?.Invoke($"已复制 {Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).Count()} 个文件");
    }

    private static void PreserveUnixMode(string source, string destination)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
        }
        catch (PlatformNotSupportedException)
        {
        }
    }

    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
            return;
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static void ReplaceSymlink(string linkPath, string target)
    {
        try
        {
            try
            {
                File.Delete(linkPath);
            }
            catch (UnauthorizedAccessException) when (Directory.Exists(linkPath))
            {
                Directory.Delete(linkPath, recursive: true);
            }
            catch (FileNotFoundException)
            {
            }
            File.CreateSymbolicLink(linkPath, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Filesystems without symlink support: copy the launcher instead.
            File.Copy(target, linkPath, overwrite: true);
            EnsureExecutable(linkPath);
        }
    }
}
