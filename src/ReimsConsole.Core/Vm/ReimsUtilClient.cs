using System.Diagnostics;
using System.Text.Json;
using ReimsConsole.Core.Config;

namespace ReimsConsole.Core.Vm;

public sealed record OfflineInstallerRelease(
    string Product,
    string Title,
    string Version,
    string Build,
    string Posted,
    long SizeBytes)
{
    public string DisplayLabel => $"{Title} {Version} ({Build}) · {FormatSize(SizeBytes)}";

    public string ExpectedFileName
    {
        get
        {
            var shortName = Title.StartsWith("macOS ", StringComparison.OrdinalIgnoreCase)
                ? Title[6..].Trim().Replace(' ', '-')
                : Title.Trim().Replace(' ', '-');
            return $"macOS-{shortName}-{Version}-{Build}-offline-installer.img";
        }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "未知大小";
        double gb = bytes / (1024.0 * 1024.0 * 1024.0);
        if (gb >= 1.0) return $"{gb:F1} GB";
        double mb = bytes / (1024.0 * 1024.0);
        return $"{mb:F0} MB";
    }
}

public sealed record OnlineInstallerRelease(
    string Name,
    string Slug,
    string BoardId)
{
    public string DisplayLabel => $"{Name} ({Slug})";
}

public sealed record UtilProgressEvent(
    string Event,
    string Message,
    long? BytesDone,
    long? BytesTotal,
    string? OutputPath);

public sealed class ReimsUtilClient
{
    public string Binary { get; set; }

    public ReimsUtilClient(string? binary = null)
    {
        Binary = !string.IsNullOrWhiteSpace(binary)
            ? binary
            : AppPaths.DetectReimsUtil() ?? Path.Combine(AppPaths.HomeDir, ".cargo", "bin", "reims-util");
    }

    public static List<OfflineInstallerRelease> ParseOfflineListJson(string output)
    {
        var list = new List<OfflineInstallerRelease>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!raw.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (!root.TryGetProperty("event", out var evEl) || evEl.GetString() != "done")
                    continue;
                if (!root.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in resEl.EnumerateArray())
                {
                    var product = GetString(item, "product");
                    var title = GetString(item, "title");
                    var version = GetString(item, "version");
                    var build = GetString(item, "build");
                    var posted = GetString(item, "posted");
                    long size = item.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out var s) ? s : 0;
                    if (!string.IsNullOrEmpty(version))
                        list.Add(new OfflineInstallerRelease(product, title, version, build, posted, size));
                }
            }
            catch
            {
                // Ignore non-JSON or partial lines
            }
        }
        return list;
    }

    public static List<OnlineInstallerRelease> ParseOnlineListJson(string output)
    {
        var list = new List<OnlineInstallerRelease>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!raw.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (!root.TryGetProperty("event", out var evEl) || evEl.GetString() != "done")
                    continue;
                if (!root.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in resEl.EnumerateArray())
                {
                    var name = GetString(item, "name");
                    var slug = GetString(item, "slug");
                    var boardId = GetString(item, "board_id");
                    if (!string.IsNullOrEmpty(slug))
                        list.Add(new OnlineInstallerRelease(name, slug, boardId));
                }
            }
            catch
            {
                // Ignore malformed lines
            }
        }
        return list;
    }

    public static UtilProgressEvent? ParseProgressLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
            return new UtilProgressEvent("log", trimmed, null, null, null);

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            var ev = GetString(root, "event");
            if (string.IsNullOrEmpty(ev))
                ev = "log";

            var msg = GetString(root, "message");
            if (string.IsNullOrEmpty(msg))
                msg = GetString(root, "error");
            if (string.IsNullOrEmpty(msg))
                msg = GetString(root, "step");

            long? done = TryGetInt64(root, "bytes", "done", "written", "downloaded", "current");
            long? total = TryGetInt64(root, "total", "size", "bytes_total");
            string? output = TryGetOutputPath(root);

            if (string.IsNullOrEmpty(msg) && ev == "done")
                msg = output is not null ? $"完成: {Path.GetFileName(output)}" : "完成";

            return new UtilProgressEvent(ev, msg, done, total, output);
        }
        catch
        {
            return new UtilProgressEvent("log", trimmed, null, null, null);
        }
    }

    public async Task<List<OfflineInstallerRelease>> ListOfflineReleasesAsync(CancellationToken ct = default)
    {
        var output = await RunBufferedAsync(["--json", "offline-installer", "list"], TimeSpan.FromSeconds(45), ct);
        return ParseOfflineListJson(output);
    }

    public async Task<List<OnlineInstallerRelease>> ListOnlineReleasesAsync(CancellationToken ct = default)
    {
        var output = await RunBufferedAsync(["--json", "online-installer", "list"], TimeSpan.FromSeconds(30), ct);
        return ParseOnlineListJson(output);
    }

    public async Task<string> DownloadInstallerAsync(
        bool offline,
        string versionOrSlug,
        string outputDir,
        IProgress<UtilProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDir);
        var subcmd = offline ? "offline-installer" : "online-installer";
        var psi = new ProcessStartInfo(Binary)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--json");
        psi.ArgumentList.Add(subcmd);
        psi.ArgumentList.Add(versionOrSlug);
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outputDir);

        using var proc = Process.Start(psi)
            ?? throw new ReimsCtlException($"无法启动 {Binary}");

        string? resultPath = null;
        string? lastError = null;

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        });

        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        while (true)
        {
            var line = await proc.StandardOutput.ReadLineAsync(ct);
            if (line is null)
                break;
            var evt = ParseProgressLine(line);
            if (evt is null)
                continue;
            if (!string.IsNullOrEmpty(evt.OutputPath))
                resultPath = evt.OutputPath;
            if (evt.Event == "error" && !string.IsNullOrEmpty(evt.Message))
                lastError = evt.Message;
            progress?.Report(evt);
        }

        await proc.WaitForExitAsync(ct);
        var stderr = (await stderrTask).Trim();
        if (proc.ExitCode != 0)
        {
            var msg = !string.IsNullOrEmpty(lastError) ? lastError
                : !string.IsNullOrEmpty(stderr) ? stderr
                : $"reims-util 退出码 {proc.ExitCode}";
            throw new ReimsCtlException(msg);
        }

        if (!string.IsNullOrEmpty(resultPath))
        {
            if (!Path.IsPathRooted(resultPath))
                resultPath = Path.Combine(outputDir, resultPath);
            if (!File.Exists(resultPath))
            {
                throw new ReimsCtlException(
                    $"安装器下载完成，但 reims-util 报告的镜像不存在：{resultPath}");
            }
        }
        else
        {
            // Older reims-util output carried no path: find the newest matching file.
            var pattern = offline ? "*-offline-installer.img" : "*-online-installer.dmg";
            var latest = Directory.GetFiles(outputDir, pattern)
                .Where(f => !InstallerCatalog.IsPartial(f))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (latest is not null)
                resultPath = latest;
        }

        if (string.IsNullOrEmpty(resultPath) || !File.Exists(resultPath))
            throw new ReimsCtlException("安装器下载完成但未找到有效的本地镜像文件");

        return resultPath;
    }

    private async Task<string> RunBufferedAsync(string[] args, TimeSpan timeout, CancellationToken ct)
    {
        using var tcs = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, tcs.Token);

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
            ?? throw new ReimsCtlException($"无法启动 {Binary}");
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

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? string.Empty
            : string.Empty;

    private static long? TryGetInt64(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var num))
                return num;
        }
        return null;
    }

    private static string? TryGetOutputPath(JsonElement root)
    {
        foreach (var key in new[] { "path", "output", "file", "image" })
        {
            var s = GetString(root, key);
            if (!string.IsNullOrEmpty(s)) return s;
        }
        if (root.TryGetProperty("result", out var res))
        {
            if (res.ValueKind == JsonValueKind.String)
                return res.GetString();
            if (res.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "path", "output", "file", "image" })
                {
                    var s = GetString(res, key);
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
        }
        return null;
    }
}
