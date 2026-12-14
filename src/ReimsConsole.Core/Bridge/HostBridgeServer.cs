using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReimsConsole.Core.Clipboard;
using ReimsConsole.Core.Config;
using ReimsConsole.Core.Host;

namespace ReimsConsole.Core.Bridge;

public sealed class GuestStatus
{
    public DateTimeOffset LastSeen { get; set; }
    public string AgentVersion { get; set; } = string.Empty;
    public string MountMode { get; set; } = string.Empty;
    public int MountedFolders { get; set; }
    public string MountError { get; set; } = string.Empty;
    public bool? SshEnabled { get; set; }
    public string Timezone { get; set; } = string.Empty;
    public string LastCommandResult { get; set; } = string.Empty;

    public bool Connected =>
        LastSeen != default && (DateTimeOffset.UtcNow - LastSeen) < TimeSpan.FromSeconds(35);

    public GuestStatus Clone() => new()
    {
        LastSeen = LastSeen,
        AgentVersion = AgentVersion,
        MountMode = MountMode,
        MountedFolders = MountedFolders,
        MountError = MountError,
        SshEnabled = SshEnabled,
        Timezone = Timezone,
        LastCommandResult = LastCommandResult,
    };
}

public sealed record GuestCommand(string Id, string Action);

internal sealed class AsyncSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task waitTask;
        lock (_gate) waitTask = _tcs.Task;
        return waitTask.WaitAsync(timeout, ct);
    }

    public void PulseAll()
    {
        TaskCompletionSource<bool> prev;
        lock (_gate)
        {
            prev = _tcs;
            _tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        prev.TrySetResult(true);
    }
}

internal sealed class NullHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class HostBridgeServer : IAsyncDisposable, IDisposable
{
    public const int ProtocolVersion = 1;
    public const int MaxClipboardBytes = 16 * 1024 * 1024;
    public const int MaxClipFiles = 256;
    public const int MaxClipArchiveEntries = 2000;
    public const int MaxRetainedBatches = 3;
    public static readonly TimeSpan StagingMaxAge = TimeSpan.FromMinutes(30);
    public const int MaxLongPollSecs = 25;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly AppConfig _config;
    private readonly IClipboardBackend _clipboard;
    private readonly int _requestedPort;
    private readonly string _stagingDir;
    private readonly object _lock = new();
    private readonly AsyncSignal _clipSignal = new();
    private readonly AsyncSignal _cmdSignal = new();

    private sealed class PendingGuestCommand(GuestCommand command, DateTimeOffset createdAt)
    {
        public GuestCommand Command { get; } = command;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public DateTimeOffset? LastSentAt { get; set; }
        public int Attempts { get; set; }
    }

    private readonly Dictionary<string, GuestStatus> _guestStatus = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PendingGuestCommand>> _commands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, IReadOnlyList<ClipShareEntry>>> _clipShares = new(StringComparer.Ordinal);
    private readonly List<(string BatchId, string Dir, DateTimeOffset Created)> _stagingBatches = [];

    private WebApplication? _app;

    public int Port { get; private set; }
    public bool ClipboardHealthy => _clipboard.IsHealthy;
    public string? ClipboardError => _clipboard.LastError;

    public HostBridgeServer(
        AppConfig config,
        IClipboardBackend clipboard,
        int port = AppPaths.DefaultBridgePort,
        string? stagingDir = null)
    {
        _config = config;
        _clipboard = clipboard;
        _requestedPort = port;
        _stagingDir = Path.GetFullPath(stagingDir ?? AppPaths.ClipStagingDir);
        _clipboard.AddIgnoredRoot(_stagingDir);
        _clipboard.Changed += _ => _clipSignal.PulseAll();
    }

    public async Task<int> StartAsync(CancellationToken ct = default)
    {
        if (_app is not null)
            return Port;

        Directory.CreateDirectory(_stagingDir);

        IEnumerable<int> candidates = _requestedPort == 0
            ? [0]
            : new[] { _requestedPort }.Concat(
                Enumerable.Range(AppPaths.DefaultBridgePort, AppPaths.MaxBridgePort - AppPaths.DefaultBridgePort + 1)
                    .Where(p => p != _requestedPort));

        Exception? lastErr = null;
        foreach (var cand in candidates)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<IHostLifetime, NullHostLifetime>();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Limits.MaxRequestBodySize = 516L * 1024 * 1024;
                k.Listen(IPAddress.Loopback, cand);
            });

            var app = builder.Build();
            app.Run(HandleRequestAsync);
            try
            {
                await app.StartAsync(ct).ConfigureAwait(false);
                var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
                var bound = addresses?.Addresses.FirstOrDefault();
                if (bound is not null && Uri.TryCreate(bound, UriKind.Absolute, out var uri))
                    Port = uri.Port;
                else
                    Port = cand;
                _app = app;
                return Port;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                await app.DisposeAsync().ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"Cannot bind Host Bridge port: {lastErr?.Message}", lastErr);
    }

    public int Start() => Task.Run(() => StartAsync()).GetAwaiter().GetResult();

    public async Task StopAsync()
    {
        var app = _app;
        _app = null;
        _clipSignal.PulseAll();
        _cmdSignal.PulseAll();
        if (app is not null)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            try { await app.StopAsync(cts.Token).ConfigureAwait(false); } catch { }
            try { await app.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    public void Stop() => Task.Run(StopAsync).GetAwaiter().GetResult();
    public void Dispose() => Stop();
    public ValueTask DisposeAsync() => new(StopAsync());

    public GuestStatus GetGuestStatus(string vmName)
    {
        lock (_lock)
        {
            return _guestStatus.TryGetValue(vmName, out var st) ? st.Clone() : new GuestStatus();
        }
    }

    public string QueueCommand(string vmName, string action)
    {
        var id = RandomNumberGenerator.GetHexString(16, lowercase: true);
        lock (_lock)
        {
            if (!_commands.TryGetValue(vmName, out var list))
            {
                list = [];
                _commands[vmName] = list;
            }
            list.Add(new PendingGuestCommand(new GuestCommand(id, action), DateTimeOffset.UtcNow));
        }
        _cmdSignal.PulseAll();
        return id;
    }

    // ---------------- Request Routing ----------------

    private async Task HandleRequestAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "/";

        if (path.StartsWith("/dav-folders/", StringComparison.Ordinal))
        {
            var rest = path[13..];
            var slash = rest.IndexOf('/');
            var vmName = slash >= 0 ? rest[..slash] : rest;
            var afterVm = slash >= 0 ? rest[(slash + 1)..] : string.Empty;
            var idSlash = afterVm.IndexOf('/');
            var folderId = idSlash >= 0 ? afterVm[..idSlash] : afterVm;
            var rel = idSlash >= 0 ? afterVm[(idSlash + 1)..] : string.Empty;

            var vm = Authenticate(ctx, allowBasic: true, vmHint: vmName);
            if (vm is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                ctx.Response.Headers["WWW-Authenticate"] = "Basic realm=\"ReimsSharedFolders\"";
                return;
            }
            var folder = vm.GetSharedFoldersSnapshot().FirstOrDefault(
                f => f.Enabled && string.Equals(f.Id, folderId, StringComparison.Ordinal));
            if (folder is null || string.IsNullOrWhiteSpace(folder.HostPath))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var hostDir = AppPaths.ExpandHome(folder.HostPath);
            if (!Directory.Exists(hostDir))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            try
            {
                await WebDavHandler.HandleDirectoryAsync(
                    ctx,
                    hostDir,
                    $"/dav-folders/{vm.Name}/{folder.Id}",
                    rel,
                    @readonly: !folder.Writable);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"WebDAV folder '{folder.Id}' error: {ex.Message}");
                throw;
            }
            return;
        }

        if (path.StartsWith("/dav/", StringComparison.Ordinal))
        {
            var rest = path[5..];
            var slash = rest.IndexOf('/');
            var vmName = slash >= 0 ? rest[..slash] : rest;
            var rel = slash >= 0 ? rest[(slash + 1)..] : string.Empty;
            var vm = Authenticate(ctx, allowBasic: true, vmHint: vmName);
            if (vm is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                ctx.Response.Headers["WWW-Authenticate"] = "Basic realm=\"ReimsShare\"";
                return;
            }
            if (rel.StartsWith("drives/", StringComparison.Ordinal))
            {
                var driveRest = rel[7..];
                var dSlash = driveRest.IndexOf('/');
                var driveId = dSlash >= 0 ? driveRest[..dSlash] : driveRest;
                var dRel = dSlash >= 0 ? driveRest[(dSlash + 1)..] : string.Empty;
                var entry = ResolveEnabledDrives(vm).FirstOrDefault(
                    d => string.Equals(d.Id, driveId, StringComparison.Ordinal));
                if (entry is null)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                if (!Directory.Exists(entry.MountPath))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                try
                {
                    await WebDavHandler.HandleDirectoryAsync(
                        ctx,
                        entry.MountPath,
                        $"/dav/{vm.Name}/drives/{entry.Id}",
                        dRel,
                        @readonly: true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Console.Error.WriteLine($"WebDAV drive '{entry.Id}' error: {ex.Message}");
                    throw;
                }
                return;
            }
            var folders = vm.GetSharedFoldersSnapshot();
            var fallback = folders.FirstOrDefault(f => f.Enabled && f.Id == "shared")
                ?? folders.FirstOrDefault(f => f.Enabled);
            if (fallback is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await WebDavHandler.HandleDirectoryAsync(
                ctx,
                AppPaths.ExpandHome(fallback.HostPath),
                $"/dav/{vm.Name}",
                rel,
                @readonly: !fallback.Writable);
            return;
        }

        if (path.StartsWith("/dav-clip/", StringComparison.Ordinal))
        {
            var rest = path[10..];
            var slash = rest.IndexOf('/');
            var vmName = slash >= 0 ? rest[..slash] : rest;
            var rel = slash >= 0 ? rest[(slash + 1)..] : string.Empty;
            var vm = Authenticate(ctx, allowBasic: true, vmHint: vmName);
            if (vm is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                ctx.Response.Headers["WWW-Authenticate"] = "Basic realm=\"ReimsClip\"";
                return;
            }
            if (!(vm.ClipboardEnabled && vm.ClipboardFiles))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            IReadOnlyDictionary<string, IReadOnlyList<ClipShareEntry>> shares;
            lock (_lock)
            {
                shares = _clipShares.TryGetValue(vm.Name, out var dict)
                    ? new Dictionary<string, IReadOnlyList<ClipShareEntry>>(dict, StringComparer.Ordinal)
                    : new Dictionary<string, IReadOnlyList<ClipShareEntry>>();
            }
            await WebDavHandler.HandleClipShareAsync(ctx, shares, $"/dav-clip/{vm.Name}", rel);
            return;
        }

        var apiVm = Authenticate(ctx, allowBasic: false, vmHint: null);
        if (apiVm is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var method = ctx.Request.Method.ToUpperInvariant();
        if (path == "/v1/ping" && method == "GET")
        {
            var caps = new List<string> { "webdav", "folders", "drives", "commands" };
            if (_clipboard.IsHealthy)
            {
                caps.Insert(0, "clipboard");
                caps.Add("clip-files");
            }
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, new
            {
                ok = true,
                protocol = ProtocolVersion,
                vm = apiVm.Name,
                clipboard_healthy = _clipboard.IsHealthy,
                clipboard_error = _clipboard.LastError,
                capabilities = caps,
            });
            return;
        }

        if (path == "/v1/folders" && method == "GET")
        {
            var sb = new StringBuilder();
            foreach (var f in apiVm.GetSharedFoldersSnapshot()
                .Where(f => f.Enabled && SharedFolderHelper.IsValidFolderId(f.Id) && !string.IsNullOrWhiteSpace(f.HostPath))
                .OrderBy(f => f.Id, StringComparer.Ordinal))
            {
                var mode = f.Writable ? "rw" : "ro";
                var name = SharedFolderHelper.SanitizeFolderName(f.Name, f.Id);
                sb.Append(f.Id).Append('|').Append(mode).Append('|').Append(f.Generation).Append('|').Append(name).Append('\n');
            }
            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            ctx.Response.ContentLength = bytes.Length;
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
            return;
        }

        if (path == "/v1/drives" && method == "GET")
        {
            var sb = new StringBuilder();
            foreach (var d in ResolveEnabledDrives(apiVm).OrderBy(d => d.Id, StringComparer.Ordinal))
            {
                sb.Append(d.Id).Append("|ro|").Append(d.Name).Append('\n');
            }
            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            ctx.Response.ContentLength = bytes.Length;
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
            return;
        }

        if (path == "/v1/heartbeat" && method == "POST")
        {
            var doc = await ReadJsonAsync(ctx, 65536);
            if (doc is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using (doc)
                UpdateHeartbeat(apiVm.Name, doc.RootElement);

            var enabledFolders = apiVm.GetSharedFoldersSnapshot()
                .Count(f => f.Enabled && SharedFolderHelper.IsValidFolderId(f.Id));
            var enabledDrives = ResolveEnabledDrives(apiVm).Select(d => d.Id).ToArray();
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, new
            {
                ok = true,
                share_enabled = enabledFolders > 0,
                shared_folders_count = enabledFolders,
                shared_drives = enabledDrives,
                clipboard_enabled = apiVm.ClipboardEnabled,
                clipboard_healthy = _clipboard.IsHealthy,
                clipboard_text = apiVm.ClipboardText,
                clipboard_image = apiVm.ClipboardImage,
                clipboard_files = apiVm.ClipboardFiles,
                clipboard_max_file_bytes = (long)apiVm.ClipboardMaxFileMb * 1024 * 1024,
            });
            return;
        }

        if (path == "/v1/clipboard")
        {
            if (method == "GET")
            {
                await HandleGetClipboardAsync(ctx, apiVm);
                return;
            }
            if (method is "POST" or "PUT")
            {
                await HandlePostClipboardAsync(ctx, apiVm);
                return;
            }
        }

        if (path == "/v1/commands" && method == "GET")
        {
            _ = int.TryParse(ctx.Request.Query["wait"].FirstOrDefault(), out var w);
            int waitSec = Math.Clamp(w, 0, MaxLongPollSecs);
            var cmds = await PollCommandsAsync(apiVm.Name, waitSec, ctx.RequestAborted);
            if (cmds.Count == 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, new
            {
                commands = cmds.Select(c => new { id = c.Id, action = c.Action }),
            });
            return;
        }

        if (path == "/v1/commands/ack" && method == "POST")
        {
            var doc = await ReadJsonAsync(ctx, 65536);
            if (doc is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using (doc)
            {
                var root = doc.RootElement;
                var cid = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var ok = !root.TryGetProperty("ok", out var okEl) || okEl.GetBoolean();
                var output = root.TryGetProperty("output", out var outEl) ? outEl.GetString() ?? "" : "";
                AckCommand(apiVm.Name, cid, ok, output);
            }
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, new { ok = true });
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private VmBridgeConfig? Authenticate(HttpContext ctx, bool allowBasic, string? vmHint)
    {
        var auth = ctx.Request.Headers.Authorization.ToString();
        string token = string.Empty;
        if (auth.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            token = auth[7..].Trim();
        }
        else if (allowBasic && auth.StartsWith("Basic ", StringComparison.Ordinal))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..].Trim()));
                var colon = decoded.IndexOf(':');
                token = colon >= 0 ? decoded[(colon + 1)..] : decoded;
            }
            catch
            {
                token = string.Empty;
            }
        }
        return _config.MatchToken(token, vmHint);
    }

    private void UpdateHeartbeat(string vmName, JsonElement root)
    {
        lock (_lock)
        {
            if (!_guestStatus.TryGetValue(vmName, out var st))
            {
                st = new GuestStatus();
                _guestStatus[vmName] = st;
            }
            st.LastSeen = DateTimeOffset.UtcNow;
            if (root.TryGetProperty("agent_version", out var av) && av.ValueKind == JsonValueKind.String)
                st.AgentVersion = av.GetString() ?? string.Empty;
            if (root.TryGetProperty("mount_mode", out var mm) && mm.ValueKind == JsonValueKind.String)
                st.MountMode = mm.GetString() ?? string.Empty;
            if (root.TryGetProperty("mounted_folders", out var mf) && mf.ValueKind == JsonValueKind.Number && mf.TryGetInt32(out var mfVal))
                st.MountedFolders = mfVal;
            if (root.TryGetProperty("mount_error", out var me) && me.ValueKind == JsonValueKind.String)
                st.MountError = me.GetString() ?? string.Empty;
            if (root.TryGetProperty("ssh_enabled", out var ssh) && ssh.ValueKind is JsonValueKind.True or JsonValueKind.False)
                st.SshEnabled = ssh.GetBoolean();
            if (root.TryGetProperty("timezone", out var tz) && tz.ValueKind == JsonValueKind.String)
                st.Timezone = tz.GetString() ?? string.Empty;
        }
    }

    private void AckCommand(string vmName, string cmdId, bool ok, string output)
    {
        lock (_lock)
        {
            if (_commands.TryGetValue(vmName, out var pending) && !string.IsNullOrEmpty(cmdId))
            {
                pending.RemoveAll(p => string.Equals(p.Command.Id, cmdId, StringComparison.Ordinal));
            }
            if (!_guestStatus.TryGetValue(vmName, out var st))
            {
                st = new GuestStatus();
                _guestStatus[vmName] = st;
            }
            st.LastSeen = DateTimeOffset.UtcNow;
            var msg = $"[{cmdId}] {(ok ? "OK" : "ERR")}: {output.Trim()}";
            st.LastCommandResult = msg.Length > 400 ? msg[..400] : msg;
        }
    }

    private async Task<List<GuestCommand>> PollCommandsAsync(string vmName, int waitSecs, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(waitSecs);
        while (true)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                if (_commands.TryGetValue(vmName, out var pending) && pending.Count > 0)
                {
                    pending.RemoveAll(p =>
                        (now - p.CreatedAt) > TimeSpan.FromMinutes(5) ||
                        p.Attempts >= 5);

                    var due = new List<GuestCommand>();
                    foreach (var item in pending)
                    {
                        if (item.LastSentAt is null || (now - item.LastSentAt.Value) >= TimeSpan.FromSeconds(30))
                        {
                            item.LastSentAt = now;
                            item.Attempts++;
                            due.Add(item.Command);
                        }
                    }
                    if (due.Count > 0)
                        return due;
                }
            }
            var rem = deadline - DateTime.UtcNow;
            if (rem <= TimeSpan.Zero)
                return [];
            try { await _cmdSignal.WaitAsync(rem, ct); }
            catch (TimeoutException) { return []; }
            catch (OperationCanceledException) { return []; }
        }
    }

    private async Task HandleGetClipboardAsync(HttpContext ctx, VmBridgeConfig vm)
    {
        if (!_clipboard.IsHealthy)
        {
            await WriteJsonAsync(ctx, StatusCodes.Status503ServiceUnavailable, new
            {
                ok = false,
                error = _clipboard.LastError ?? "clipboard backend unavailable",
            });
            return;
        }
        var fmt = ctx.Request.Query["format"].FirstOrDefault() ?? "";
        if (fmt == "tar")
        {
            var dropId = ctx.Request.Query["drop_id"].FirstOrDefault() ?? "";
            var tarBytes = ExportClipTar(vm, dropId);
            if (tarBytes is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/x-tar";
            ctx.Response.ContentLength = tarBytes.Length;
            await ctx.Response.Body.WriteAsync(tarBytes, ctx.RequestAborted);
            return;
        }

        var since = ctx.Request.Query["since"].FirstOrDefault() ?? "";
        var sinceSeqStr = ctx.Request.Query["since_seq"].FirstOrDefault() ?? "";
        int? sinceSeq = int.TryParse(sinceSeqStr, out var parsedSeq) ? parsedSeq : null;
        _ = int.TryParse(ctx.Request.Query["wait"].FirstOrDefault(), out var w);
        int waitSec = Math.Clamp(w, 0, MaxLongPollSecs);
        var accept = ctx.Request.Query["accept"].FirstOrDefault() ?? "image,files";
        bool wantImage = accept.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                         ctx.Request.Headers.Accept.ToString().Contains("image/png", StringComparison.OrdinalIgnoreCase);
        bool wantFiles = accept.Contains("files", StringComparison.OrdinalIgnoreCase);

        var (payload, observedSeq) = await PollClipboardAsync(vm, since, sinceSeq, waitSec, wantImage, wantFiles, ctx.RequestAborted);
        if (payload is null || payload.Kind == ClipKind.Empty)
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            ctx.Response.Headers["X-Clip-Seq"] = observedSeq.ToString(CultureInfo.InvariantCulture);
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = payload.Kind switch
        {
            ClipKind.Text => "text/plain; charset=utf-8",
            ClipKind.Png => "image/png",
            ClipKind.Files => "application/json; charset=utf-8",
            _ => "application/octet-stream",
        };
        ctx.Response.ContentLength = payload.Data.Length;
        ctx.Response.Headers["X-Clip-Kind"] = payload.Kind.ToWireName();
        ctx.Response.Headers["X-Clip-Hash"] = payload.Sha256;
        ctx.Response.Headers["X-Clip-Seq"] = payload.Seq.ToString(CultureInfo.InvariantCulture);
        await ctx.Response.Body.WriteAsync(payload.Data, ctx.RequestAborted);
    }

    private async Task<(ClipPayload? Payload, int ObservedSeq)> PollClipboardAsync(
        VmBridgeConfig vm,
        string sinceHash,
        int? sinceSeq,
        int waitSecs,
        bool wantImage,
        bool wantFiles,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(waitSecs);
        int lastObservedSeq = _clipboard.SequenceNumber();
        while (true)
        {
            int curSeq = _clipboard.SequenceNumber();
            lastObservedSeq = curSeq;
            if (sinceSeq is null || curSeq != sinceSeq.Value)
            {
                var cand = ReadForGuest(vm, wantImage, wantFiles);
                lastObservedSeq = cand.Seq != 0 ? cand.Seq : curSeq;
                if (cand.Kind != ClipKind.Empty && !string.Equals(cand.Sha256, sinceHash, StringComparison.Ordinal))
                    return (cand, lastObservedSeq);
            }
            var rem = deadline - DateTime.UtcNow;
            if (rem <= TimeSpan.Zero)
                return (null, lastObservedSeq);
            try
            {
                if (_clipboard.SequenceNumber() == curSeq)
                    await _clipSignal.WaitAsync(rem < TimeSpan.FromSeconds(1) ? rem : TimeSpan.FromSeconds(1), ct);
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { return (null, lastObservedSeq); }
        }
    }

    private ClipPayload ReadForGuest(VmBridgeConfig vm, bool wantImage, bool wantFiles)
    {
        if (!vm.ClipboardEnabled)
            return ClipPayload.MakeEmpty(_clipboard.SequenceNumber());
        var raw = _clipboard.Read(
            wantText: vm.ClipboardText,
            wantImage: wantImage && vm.ClipboardImage,
            wantFiles: wantFiles && vm.ClipboardFiles);

        if (raw.Kind == ClipKind.Files && raw.Files.Count > 0)
        {
            var entries = PrepareClipboardEntries(raw.Files);
            return entries.Count == 0
                ? ClipPayload.MakeEmpty(raw.Seq)
                : RegisterClipShare(vm.Name, raw.Seq, entries);
        }
        if (raw.Data.Length > MaxClipboardBytes)
            return ClipPayload.MakeEmpty(raw.Seq);
        return raw;
    }

    private async Task HandlePostClipboardAsync(HttpContext ctx, VmBridgeConfig vm)
    {
        if (!_clipboard.IsHealthy)
        {
            await WriteJsonAsync(ctx, StatusCodes.Status503ServiceUnavailable, new
            {
                ok = false,
                error = _clipboard.LastError ?? "clipboard backend unavailable",
            });
            return;
        }
        if (!vm.ClipboardEnabled)
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        var ctype = (ctx.Request.ContentType ?? "").Split(';', 2)[0].Trim().ToLowerInvariant();
        long limit = ctype == "application/x-tar"
            ? (long)vm.ClipboardMaxFileMb * 1024 * 1024 + (4L * 1024 * 1024)
            : MaxClipboardBytes;

        var body = await ReadBodyExactLimitAsync(ctx, limit);
        if (body is null)
            return;

        if (ctype == "application/x-tar")
        {
            if (!vm.ClipboardFiles || body.Length == 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            var batchId = $"clip-{RandomNumberGenerator.GetHexString(16, lowercase: true)}";
            var destDir = Path.Combine(_stagingDir, batchId);
            List<string> topPaths;
            try
            {
                topPaths = ExtractTarSafely(body, destDir, (long)vm.ClipboardMaxFileMb * 1024 * 1024);
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); } catch { }
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync(ex.Message);
                return;
            }
            if (topPaths.Count == 0)
            {
                try { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); } catch { }
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            lock (_lock)
            {
                _stagingBatches.Add((batchId, destDir, DateTimeOffset.UtcNow));
                PruneStagingLocked();
            }
            var payload = ClipPayload.MakeFiles(topPaths, _clipboard.SequenceNumber() + 1);
            int seq = _clipboard.WriteAndGetSeq(payload);
            _clipSignal.PulseAll();
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers["X-Clip-Hash"] = payload.Sha256;
            ctx.Response.Headers["X-Clip-Seq"] = seq.ToString(CultureInfo.InvariantCulture);
            return;
        }

        if (ctype == "image/png")
        {
            if (!vm.ClipboardImage || body.Length == 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            var payload = ClipPayload.MakePng(body, _clipboard.SequenceNumber() + 1);
            int seq = _clipboard.WriteAndGetSeq(payload);
            _clipSignal.PulseAll();
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers["X-Clip-Hash"] = payload.Sha256;
            ctx.Response.Headers["X-Clip-Seq"] = seq.ToString(CultureInfo.InvariantCulture);
            return;
        }

        // Default: UTF-8 plain text
        if (!vm.ClipboardText || body.Length == 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        var text = Encoding.UTF8.GetString(body).Replace("\r\n", "\n").Replace("\r", "\n");
        var txtPayload = ClipPayload.MakeText(text, _clipboard.SequenceNumber() + 1);
        int txtSeq = _clipboard.WriteAndGetSeq(txtPayload);
        _clipSignal.PulseAll();
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.Headers["X-Clip-Hash"] = txtPayload.Sha256;
        ctx.Response.Headers["X-Clip-Seq"] = txtSeq.ToString(CultureInfo.InvariantCulture);
    }

    // ---------------- Clip File Staging & Tar Helpers ----------------

    public static List<ClipShareEntry> PrepareClipboardEntries(IEnumerable<string> rawPaths)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<ClipShareEntry>();
        foreach (var raw in rawPaths.Take(MaxClipFiles))
        {
            if (!Path.IsPathRooted(raw)) continue;
            bool isDir = Directory.Exists(raw);
            bool isFile = !isDir && File.Exists(raw);
            if (!isDir && !isFile) continue;

            var attrs = File.GetAttributes(raw);
            if (attrs.HasFlag(FileAttributes.ReparsePoint)) continue;

            var baseName = Path.GetFileName(raw);
            if (string.IsNullOrEmpty(baseName) || baseName is "." or "..") continue;

            var ext = isDir ? string.Empty : Path.GetExtension(baseName);
            var stem = ext.Length > 0 ? baseName[..^ext.Length] : baseName;
            var alias = baseName;
            int idx = 1;
            while (!used.Add(alias))
            {
                alias = $"{stem} ({idx++}){ext}";
            }
            entries.Add(new ClipShareEntry(alias, raw, isDir));
        }
        return entries;
    }

    private ClipPayload RegisterClipShare(string vmName, int seq, List<ClipShareEntry> entries)
    {
        using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        inc.AppendData(Encoding.UTF8.GetBytes($"files:{seq}\0"));
        var items = new List<string>(entries.Count);
        foreach (var e in entries)
        {
            items.Add(e.Name);
            inc.AppendData(Encoding.UTF8.GetBytes($"{e.HostPath}\0{e.Name}\0"));
        }
        var digest = Convert.ToHexStringLower(inc.GetHashAndReset());
        var dropId = "clip-" + digest[..16];

        lock (_lock)
        {
            if (!_clipShares.TryGetValue(vmName, out var vmDict))
            {
                vmDict = new Dictionary<string, IReadOnlyList<ClipShareEntry>>(StringComparer.Ordinal);
                _clipShares[vmName] = vmDict;
            }
            while (vmDict.Count >= MaxRetainedBatches && !vmDict.ContainsKey(dropId))
            {
                var firstKey = vmDict.Keys.First();
                vmDict.Remove(firstKey);
            }
            vmDict[dropId] = entries;
        }

        var manifest = JsonSerializer.SerializeToUtf8Bytes(new { drop_id = dropId, items }, JsonOpts);
        return new ClipPayload
        {
            Kind = ClipKind.Files,
            Data = manifest,
            Files = items,
            Seq = seq,
            Sha256 = digest,
        };
    }

    public byte[]? ExportClipTar(VmBridgeConfig vm, string dropId)
    {
        if (!(vm.ClipboardEnabled && vm.ClipboardFiles))
            return null;
        IReadOnlyList<ClipShareEntry>? entries;
        lock (_lock)
        {
            if (!_clipShares.TryGetValue(vm.Name, out var vmDict) ||
                !vmDict.TryGetValue(dropId, out entries))
                return null;
        }
        try
        {
            return BuildTarArchive(entries, (long)vm.ClipboardMaxFileMb * 1024 * 1024);
        }
        catch
        {
            return null;
        }
    }

    public static byte[] BuildTarArchive(IReadOnlyList<ClipShareEntry> entries, long maxBytes)
    {
        using var ms = new MemoryStream();
        using var writer = new TarWriter(ms, TarEntryFormat.Ustar, leaveOpen: true);
        long totalPayload = 0;
        int count = 0;

        void AddFile(string hostFile, string arcName)
        {
            count++;
            if (count > MaxClipArchiveEntries)
                throw new InvalidOperationException("Archive exceeds entry limit");
            var fi = new FileInfo(hostFile);
            if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            totalPayload += fi.Length;
            if (totalPayload > maxBytes)
                throw new InvalidOperationException("Archive exceeds size limit");

            var entry = new UstarTarEntry(TarEntryType.RegularFile, arcName)
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                ModificationTime = fi.LastWriteTimeUtc,
            };
            using var fs = new FileStream(hostFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            entry.DataStream = fs;
            writer.WriteEntry(entry);
        }

        void AddDir(string hostDir, string arcDir)
        {
            count++;
            if (count > MaxClipArchiveEntries)
                throw new InvalidOperationException("Archive exceeds entry limit");
            var dirEntry = new UstarTarEntry(TarEntryType.Directory, arcDir)
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                       UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                       UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
            };
            writer.WriteEntry(dirEntry);

            foreach (var sub in Directory.EnumerateDirectories(hostDir).OrderBy(x => x, StringComparer.Ordinal))
            {
                if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint)) continue;
                AddDir(sub, $"{arcDir}/{Path.GetFileName(sub)}");
            }
            foreach (var file in Directory.EnumerateFiles(hostDir).OrderBy(x => x, StringComparer.Ordinal))
                AddFile(file, $"{arcDir}/{Path.GetFileName(file)}");
        }

        foreach (var ent in entries)
        {
            if (ent.IsDir) AddDir(ent.HostPath, ent.Name);
            else AddFile(ent.HostPath, ent.Name);
        }
        return ms.ToArray();
    }

    public static List<string> ExtractTarSafely(byte[] rawTar, string destDir, long maxBytes)
    {
        if (rawTar.LongLength > maxBytes + (4L * 1024 * 1024))
            throw new InvalidOperationException("Uploaded archive too large");

        Directory.CreateDirectory(destDir);
        var realDest = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar);
        var topPaths = new List<string>();
        var seenTop = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        int count = 0;

        using var ms = new MemoryStream(rawTar, writable: false);
        using var reader = new TarReader(ms);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry()) is not null)
        {
            count++;
            if (count > MaxClipArchiveEntries)
                throw new InvalidOperationException("Too many archive entries");
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.Directory or TarEntryType.V7RegularFile))
                throw new InvalidOperationException($"Unsupported tar entry type: {entry.EntryType}");
            if (entry.Length < 0 || total + entry.Length > maxBytes)
                throw new InvalidOperationException("Archive payload exceeds limit");
            total += entry.Length;

            var rawName = entry.Name.Replace('\\', '/');
            while (rawName.StartsWith("./", StringComparison.Ordinal))
                rawName = rawName[2..];
            rawName = rawName.TrimStart('/').TrimEnd('/');
            if (string.IsNullOrEmpty(rawName) || rawName == ".")
                continue;
            var parts = rawName.Split('/');
            if (parts.Length > 32 || parts.Any(p => !IsSafeName(p)))
                throw new InvalidOperationException($"Unsafe tar entry path: {entry.Name}");

            var target = Path.GetFullPath(Path.Combine(realDest, Path.Combine(parts)));
            if (target != realDest && !target.StartsWith(realDest + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("Tar path escapes staging dir");

            if (seenTop.Add(parts[0]))
                topPaths.Add(Path.Combine(realDest, parts[0]));

            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var outFs = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
                entry.DataStream?.CopyTo(outFs);
            }
        }
        return topPaths;
    }

    private static bool IsSafeName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.Contains('\\') || name.Contains('/'))
            return false;
        if (Encoding.UTF8.GetByteCount(name) > 240)
            return false;
        foreach (var ch in name)
        {
            if (char.IsControl(ch))
                return false;
        }
        return true;
    }

    private void PruneStagingLocked()
    {
        var now = DateTimeOffset.UtcNow;
        var kept = new List<(string BatchId, string Dir, DateTimeOffset Created)>();
        foreach (var item in _stagingBatches)
        {
            if (now - item.Created > StagingMaxAge)
                try { if (Directory.Exists(item.Dir)) Directory.Delete(item.Dir, true); } catch { }
            else
                kept.Add(item);
        }
        while (kept.Count > MaxRetainedBatches)
        {
            var old = kept[0];
            kept.RemoveAt(0);
            try { if (Directory.Exists(old.Dir)) Directory.Delete(old.Dir, true); } catch { }
        }
        _stagingBatches.Clear();
        _stagingBatches.AddRange(kept);
    }

    private static async Task<byte[]?> ReadBodyExactLimitAsync(HttpContext ctx, long limit)
    {
        if (ctx.Request.ContentLength is long clen && clen > limit)
        {
            ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return null;
        }
        using var ms = new MemoryStream();
        var buf = new byte[65536];
        int n;
        while ((n = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
        {
            if (ms.Length + n > limit)
            {
                ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return null;
            }
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    public Func<IReadOnlyList<HostDriveEntry>>? DriveScannerOverride { get; set; }

    private List<HostDriveEntry> ResolveEnabledDrives(VmBridgeConfig vm)
    {
        var drives = vm.GetSharedDrivesSnapshot();
        if (drives.Count == 0)
            return [];
        var selected = new HashSet<string>(drives, StringComparer.Ordinal);
        var scanned = DriveScannerOverride is not null ? DriveScannerOverride() : HostDriveScanner.Scan();
        return scanned.Where(d => selected.Contains(d.MountPath)).ToList();
    }

    private static async Task<JsonDocument?> ReadJsonAsync(HttpContext ctx, long limit)
    {
        var bytes = await ReadBodyExactLimitAsync(ctx, limit);
        if (bytes is null) return null;
        try
        {
            return bytes.Length == 0 ? JsonDocument.Parse("{}") : JsonDocument.Parse(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteJsonAsync(HttpContext ctx, int status, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOpts);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength = bytes.Length;
        await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
    }
}
