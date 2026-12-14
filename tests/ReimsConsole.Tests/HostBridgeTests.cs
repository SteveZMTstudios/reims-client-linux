using System.Formats.Tar;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ReimsConsole.Core.Bridge;
using ReimsConsole.Core.Clipboard;
using ReimsConsole.Core.Config;
using ReimsConsole.Core.Host;
using Xunit;

namespace ReimsConsole.Tests;

internal sealed class MemoryClipboard : IClipboardBackend
{
    private readonly object _gate = new();
    private int _seq = 1;
    private ClipPayload _payload = ClipPayload.MakeEmpty(1);

    public event Action<int>? Changed;

    public bool IsHealthy { get; set; } = true;
    public string? LastError { get; set; }

    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
    public void AddIgnoredRoot(string path) { }

    public int SequenceNumber()
    {
        lock (_gate) return _seq;
    }

    public ClipPayload Read(bool wantText = true, bool wantImage = true, bool wantFiles = true)
    {
        lock (_gate)
        {
            return _payload.Kind switch
            {
                ClipKind.Text when !wantText => ClipPayload.MakeEmpty(_seq),
                ClipKind.Png when !wantImage => ClipPayload.MakeEmpty(_seq),
                ClipKind.Files when !wantFiles => ClipPayload.MakeEmpty(_seq),
                _ => _payload,
            };
        }
    }

    public void Write(ClipPayload payload) => _ = WriteAndGetSeq(payload);

    public int WriteAndGetSeq(ClipPayload payload)
    {
        int seq;
        lock (_gate)
        {
            _seq++;
            _payload = new ClipPayload
            {
                Kind = payload.Kind,
                Data = payload.Data,
                Files = payload.Files,
                Seq = _seq,
                Sha256 = payload.Sha256,
            };
            seq = _seq;
        }
        Changed?.Invoke(seq);
        return seq;
    }
}

public sealed class HostBridgeTests : IAsyncLifetime
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("reims_bridge_test_").FullName;
    private readonly string _token = new('b', 64);
    private AppConfig _cfg = null!;
    private MemoryClipboard _clip = null!;
    private HostBridgeServer _bridge = null!;
    private HttpClient _http = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        var shared = Path.Combine(_tmp, "shared");
        Directory.CreateDirectory(shared);
        _cfg = new AppConfig
        {
            Vms =
            {
                ["mac"] = new VmBridgeConfig { Name = "mac", Token = _token, SharedDir = shared },
            },
        };
        _cfg.Vms["mac"].Normalize("mac");
        _clip = new MemoryClipboard();
        _bridge = new HostBridgeServer(_cfg, _clip, port: 0, stagingDir: Path.Combine(_tmp, "staging"));
        _port = await _bridge.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _bridge.DisposeAsync();
        try { Directory.Delete(_tmp, true); } catch { }
    }

    private HttpRequestMessage BearerReq(HttpMethod method, string path, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, path) { Content = content };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return req;
    }

    private HttpRequestMessage BasicReq(HttpMethod method, string path, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, path) { Content = content };
        var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes($"reims:{_token}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", raw);
        return req;
    }

    [Fact]
    public async Task AuthAndPingWork()
    {
        using var unauth = await _http.GetAsync("/v1/ping");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        using var req = BearerReq(HttpMethod.Get, "/v1/ping");
        using var ok = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var doc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("mac", doc.RootElement.GetProperty("vm").GetString());
    }

    [Fact]
    public async Task ClipboardTextPngAndFilesRoundtripWorks()
    {
        // Host -> Guest text
        _clip.Write(ClipPayload.MakeText("你好 macOS"));
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Get, "/v1/clipboard?wait=0")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("text", r.Headers.GetValues("X-Clip-Kind").Single());
            Assert.Equal("你好 macOS", await r.Content.ReadAsStringAsync());
        }

        // Guest -> Host text & PNG
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Post, "/v1/clipboard",
                   new StringContent("from guest", Encoding.UTF8, "text/plain"))))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("from guest", Encoding.UTF8.GetString(_clip.Read().Data));

        byte[] fakePng = [0x89, (byte)'P', (byte)'N', (byte)'G', 1, 2, 3];
        var pngContent = new ByteArrayContent(fakePng);
        pngContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Post, "/v1/clipboard", pngContent)))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(ClipKind.Png, _clip.Read().Kind);
        Assert.Equal(fakePng, _clip.Read().Data);
    }

    [Fact]
    public async Task ClipboardFilesTarAndWebDavShareWork()
    {
        var sample = Path.Combine(_tmp, "sample.txt");
        await File.WriteAllTextAsync(sample, "file-content");
        _clip.Write(ClipPayload.MakeFiles([sample]));

        string dropId;
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Get, "/v1/clipboard?wait=0&accept=image,files")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("files", r.Headers.GetValues("X-Clip-Kind").Single());
            var json = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
            dropId = json.GetProperty("drop_id").GetString()!;
            Assert.Equal("sample.txt", json.GetProperty("items")[0].GetString());
        }

        using (var r = await _http.SendAsync(BasicReq(HttpMethod.Get, $"/dav-clip/mac/{dropId}/sample.txt")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("file-content", await r.Content.ReadAsStringAsync());
        }

        byte[] tarBytes;
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Get, $"/v1/clipboard?format=tar&drop_id={dropId}")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            tarBytes = await r.Content.ReadAsByteArrayAsync();
        }
        using (var reader = new TarReader(new MemoryStream(tarBytes)))
        {
            var entry = reader.GetNextEntry();
            Assert.NotNull(entry);
            Assert.Equal("sample.txt", entry!.Name);
        }

        var tarContent = new ByteArrayContent(tarBytes);
        tarContent.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Post, "/v1/clipboard", tarContent)))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var uploaded = _clip.Read();
        Assert.Equal(ClipKind.Files, uploaded.Kind);
        Assert.Equal("file-content", await File.ReadAllTextAsync(uploaded.Files[0]));

        // WebDAV shared dir PUT + PROPFIND + Range + LOCK + traversal guard
        using (var r = await _http.SendAsync(BasicReq(HttpMethod.Put, "/dav/mac/hello.txt", new StringContent("dav-ok"))))
            Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.NoContent);

        var rangeReq = BasicReq(HttpMethod.Get, "/dav/mac/hello.txt");
        rangeReq.Headers.Range = new RangeHeaderValue(0, 2);
        using (var r = await _http.SendAsync(rangeReq))
        {
            Assert.Equal(HttpStatusCode.PartialContent, r.StatusCode);
            Assert.Equal("dav", await r.Content.ReadAsStringAsync());
        }

        using (var r = await _http.SendAsync(BasicReq(new HttpMethod("MKCOL"), "/dav/mac/sub")))
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        using (var r = await _http.SendAsync(BasicReq(new HttpMethod("PROPFIND"), "/dav/mac/")))
        {
            Assert.Equal(HttpStatusCode.MultiStatus, r.StatusCode);
            var xml = await r.Content.ReadAsStringAsync();
            Assert.Contains("/dav/mac/hello.txt", xml);
            Assert.Contains("/dav/mac/sub/", xml);
        }
        using (var r = await _http.SendAsync(BasicReq(new HttpMethod("LOCK"), "/dav/mac/hello.txt")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Contains("opaquelocktoken:", r.Headers.GetValues("Lock-Token").Single());
        }
        // Encoded backslash traversal hits WebDavHandler directly -> 400 BadRequest
        using (var r = await _http.SendAsync(BasicReq(HttpMethod.Get, "/dav/mac/..%5c..%5cetc/passwd")))
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        // Dot-segment normalization never exposes host files even with Bearer
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Get, "/dav/mac/%2e%2e/%2e%2e/etc/passwd")))
            Assert.True(r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        Assert.Null(WebDavHandler.SplitRelPath("../etc/passwd"));
        Assert.Null(WebDavHandler.ResolveConfinedPath(_tmp, ["..", "etc", "passwd"]));
    }

    [Fact]
    public async Task HeartbeatAndCommandsQueueWork()
    {
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Post, "/v1/heartbeat",
                   new StringContent("{\"agent_version\":\"0.1.0\",\"ssh_enabled\":true}", Encoding.UTF8, "application/json"))))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        var st = _bridge.GetGuestStatus("mac");
        Assert.True(st.Connected);
        Assert.True(st.SshEnabled);

        var cid = _bridge.QueueCommand("mac", "ssh-off");
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Get, "/v1/commands?wait=0")))
        {
            var cmds = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("commands");
            Assert.Equal(cid, cmds[0].GetProperty("id").GetString());
            Assert.Equal("ssh-off", cmds[0].GetProperty("action").GetString());
        }
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Post, "/v1/commands/ack",
                   new StringContent($"{{\"id\":\"{cid}\",\"ok\":true,\"output\":\"stopped\"}}", Encoding.UTF8, "application/json"))))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("stopped", _bridge.GetGuestStatus("mac").LastCommandResult);
    }

    [Fact]
    public async Task CustomSharedFoldersAndReadOnlyDrivesWork()
    {
        var roDir = Path.Combine(_tmp, "ro-share");
        var rwDir = Path.Combine(_tmp, "rw-share");
        var drvDir = Path.Combine(_tmp, "fake-drive");
        Directory.CreateDirectory(roDir);
        Directory.CreateDirectory(rwDir);
        Directory.CreateDirectory(drvDir);
        await File.WriteAllTextAsync(Path.Combine(roDir, "readme.txt"), "ro-data");
        await File.WriteAllTextAsync(Path.Combine(drvDir, "disk.txt"), "drive-data");

        var vm = _cfg.EnsureVm("mac");
        var roCfg = vm.AddSharedFolder(roDir, "Docs", writable: false);
        var rwCfg = vm.AddSharedFolder(rwDir, "Work", writable: true);
        vm.SharedDrives.Add(drvDir);
        _bridge.DriveScannerOverride = () => [new HostDriveEntry("fakedrv", "FakeDrv", drvDir, "/dev/sdb1", "ext4")];

        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Get, "/v1/folders")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var body = await r.Content.ReadAsStringAsync();
            Assert.Contains($"{roCfg.Id}|ro|{roCfg.Generation}|Docs", body);
            Assert.Contains($"{rwCfg.Id}|rw|{rwCfg.Generation}|Work", body);
        }

        // Read-only folder allows GET, rejects PUT with 405
        using (var r = await _http.SendAsync(BasicReq(HttpMethod.Get, $"/dav-folders/mac/{roCfg.Id}/readme.txt")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("ro-data", await r.Content.ReadAsStringAsync());
        }
        using (var r = await _http.SendAsync(BasicReq(HttpMethod.Put, $"/dav-folders/mac/{roCfg.Id}/nope.txt", new StringContent("x"))))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, r.StatusCode);

        // Read-write folder allows PUT
        using (var r = await _http.SendAsync(BasicReq(HttpMethod.Put, $"/dav-folders/mac/{rwCfg.Id}/ok.txt", new StringContent("rw-data"))))
            Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.NoContent);

        // Host drive endpoint lists enabled drive and enforces read-only
        using (var r = await _http.SendAsync(BearerReq(HttpMethod.Get, "/v1/drives")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Contains("fakedrv|ro|FakeDrv", await r.Content.ReadAsStringAsync());
        }
        using (var r = await _http.SendAsync(BasicReq(HttpMethod.Get, "/dav/mac/drives/fakedrv/disk.txt")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("drive-data", await r.Content.ReadAsStringAsync());
        }
        using (var r = await _http.SendAsync(BasicReq(HttpMethod.Put, "/dav/mac/drives/fakedrv/nope.txt", new StringContent("x"))))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, r.StatusCode);

        // /proc/mounts parser filters virtual filesystems and keeps real disks
        const string sampleMounts = """
            proc /proc proc rw,nosuid 0 0
            tmpfs /run tmpfs rw 0 0
            /dev/nvme0n1p3 / btrfs rw 0 0
            /dev/nvme0n1p3 /home btrfs rw 0 0
            /dev/sda1 /run/media/steve/Data\040Disk exfat rw 0 0
            /dev/loop0 /snap/core squashfs ro 0 0
            """;
        var parsed = HostDriveScanner.ParseProcMounts(sampleMounts);
        Assert.Equal(3, parsed.Count);
        Assert.Equal("root", parsed[0].Id);
        Assert.Equal("home", parsed[1].Id);
        Assert.Equal("Data Disk", parsed[2].Name);
        Assert.Equal("/run/media/steve/Data Disk", parsed[2].MountPath);
    }

    [Fact]
    public async Task WebDavCopyMoveGuardsAndRootPathConfinementWork()
    {
        var sharedRoot = Path.Combine(_tmp, "shared");
        var keepDir = Path.Combine(sharedRoot, "a", "b");
        Directory.CreateDirectory(keepDir);
        var keepFile = Path.Combine(keepDir, "keep.txt");
        await File.WriteAllTextAsync(keepFile, "important");

        // B5: COPY into ancestor must not delete source or return 500
        var copyIntoParent = BasicReq(new HttpMethod("COPY"), "/dav/mac/a/b");
        copyIntoParent.Headers.Add("Destination", $"http://127.0.0.1:{_port}/dav/mac/a");
        using (var r = await _http.SendAsync(copyIntoParent))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.True(File.Exists(keepFile));

        // B5: COPY mount root into own child must be rejected
        var copyRoot = BasicReq(new HttpMethod("COPY"), "/dav/mac/");
        copyRoot.Headers.Add("Destination", $"http://127.0.0.1:{_port}/dav/mac/copy");
        using (var r = await _http.SendAsync(copyRoot))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(sharedRoot, "copy")));

        // B5: MOVE onto self must not delete source
        var moveSelf = BasicReq(new HttpMethod("MOVE"), "/dav/mac/a/b/keep.txt");
        moveSelf.Headers.Add("Destination", $"http://127.0.0.1:{_port}/dav/mac/a/b/keep.txt");
        using (var r = await _http.SendAsync(moveSelf))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.True(File.Exists(keepFile));

        // N12: ResolveConfinedPath("/") must confine under "/" instead of cwd
        Assert.Equal("/etc/hosts", WebDavHandler.ResolveConfinedPath("/", ["etc", "hosts"]));
        Assert.Null(WebDavHandler.ResolveConfinedPath("/", ["..", "etc", "hosts"]));
    }

    [Fact]
    public void TarExtractPreservesDotfilesAndRejectsTraversal()
    {
        using var goodMs = new MemoryStream();
        using (var w = new TarWriter(goodMs, TarEntryFormat.Ustar, leaveOpen: true))
        {
            var e1 = new PaxTarEntry(TarEntryType.RegularFile, ".env")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("KEY=1"))
            };
            w.WriteEntry(e1);
            var e2 = new PaxTarEntry(TarEntryType.RegularFile, "./.config/app/settings.json")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("{}"))
            };
            w.WriteEntry(e2);
        }

        var extractDir = Path.Combine(_tmp, "tar-extract");
        var top = HostBridgeServer.ExtractTarSafely(goodMs.ToArray(), extractDir, 1024 * 1024);
        Assert.True(File.Exists(Path.Combine(extractDir, ".env")));
        Assert.True(File.Exists(Path.Combine(extractDir, ".config", "app", "settings.json")));
        Assert.Contains(Path.Combine(extractDir, ".env"), top);

        using var badMs = new MemoryStream();
        using (var w = new TarWriter(badMs, TarEntryFormat.Ustar, leaveOpen: true))
        {
            var evil = new PaxTarEntry(TarEntryType.RegularFile, "../escaped.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("x"))
            };
            w.WriteEntry(evil);
        }
        Assert.Throws<InvalidOperationException>(() =>
            HostBridgeServer.ExtractTarSafely(badMs.ToArray(), extractDir, 1024 * 1024));
    }

    [Fact]
    public async Task UnhealthyClipboardReportsDegradedPingAndReturns503()
    {
        _clip.IsHealthy = false;
        _clip.LastError = "no X11 display";
        try
        {
            using (var r = await _http.SendAsync(BearerReq(HttpMethod.Get, "/v1/ping")))
            {
                Assert.Equal(HttpStatusCode.OK, r.StatusCode);
                var root = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
                Assert.False(root.GetProperty("clipboard_healthy").GetBoolean());
                Assert.Equal("no X11 display", root.GetProperty("clipboard_error").GetString());
                var caps = root.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString()).ToArray();
                Assert.DoesNotContain("clipboard", caps);
            }

            using (var r = await _http.SendAsync(BearerReq(HttpMethod.Get, "/v1/clipboard?wait=0")))
                Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        }
        finally
        {
            _clip.IsHealthy = true;
            _clip.LastError = null;
        }
    }

    [Fact]
    public async Task ConfigConcurrencyAndCorruptNullRecoveryWork()
    {
        var vm = _cfg.EnsureVm("mac");
        using var cts = new CancellationTokenSource();
        var ensureTask = Task.Run(() =>
        {
            for (int i = 0; i < 1000; i++)
                _cfg.EnsureVm("mac");
        }, cts.Token);
        var addTask = Task.Run(() =>
        {
            for (int i = 0; i < 200; i++)
                vm.AddSharedFolder(Path.Combine(_tmp, $"f{i}"), $"F{i}", writable: i % 2 == 0);
        }, cts.Token);
        await Task.WhenAll(ensureTask, addTask);
        Assert.True(vm.GetSharedFoldersSnapshot().Count >= 200);

        // N8: null lists inside valid JSON should normalize safely
        var nullCfgPath = Path.Combine(_tmp, "null-cfg.json");
        await File.WriteAllTextAsync(nullCfgPath,
            """{"vms":{"mac":{"token":"aaaa","shared_folders":null,"shared_drives":null}}}""");
        var loadedNull = AppConfig.Load(nullCfgPath);
        Assert.NotNull(loadedNull.Vms["mac"].SharedFolders);
        Assert.NotNull(loadedNull.Vms["mac"].SharedDrives);

        // N7: corrupt config JSON creates a .corrupt.*.bak backup
        var corruptPath = Path.Combine(_tmp, "corrupt-cfg.json");
        await File.WriteAllTextAsync(corruptPath, "{broken json");
        _ = AppConfig.Load(corruptPath);
        var baks = Directory.GetFiles(_tmp, "corrupt-cfg.json.corrupt.*.bak");
        Assert.Single(baks);
        Assert.Equal("{broken json", await File.ReadAllTextAsync(baks[0]));
    }

    [Fact]
    public async Task Clipboard204AndPostReturnExactSeq()
    {
        int initialSeq = _clip.SequenceNumber();
        using (var r204 = await _http.SendAsync(BearerReq(HttpMethod.Get, $"/v1/clipboard?since=&since_seq={initialSeq}&wait=0")))
        {
            Assert.Equal(HttpStatusCode.NoContent, r204.StatusCode);
            Assert.Equal(initialSeq.ToString(), r204.Headers.GetValues("X-Clip-Seq").Single());
        }

        var postContent = new StringContent("exact-seq-hello", Encoding.UTF8, "text/plain");
        using var rPost = await _http.SendAsync(BearerReq(HttpMethod.Post, "/v1/clipboard", postContent));
        Assert.Equal(HttpStatusCode.OK, rPost.StatusCode);
        var postedSeq = int.Parse(rPost.Headers.GetValues("X-Clip-Seq").Single());
        Assert.Equal(_clip.SequenceNumber(), postedSeq);
    }

    [Fact]
    public async Task CommandsStayQueuedUntilAcked()
    {
        var cmdId = _bridge.QueueCommand("mac", "remount-share");

        // First poll delivers command
        using (var r1 = await _http.SendAsync(BearerReq(HttpMethod.Get, "/v1/commands?wait=0")))
        {
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
            var root = JsonDocument.Parse(await r1.Content.ReadAsStringAsync()).RootElement;
            var arr = root.GetProperty("commands");
            Assert.Equal(1, arr.GetArrayLength());
            Assert.Equal(cmdId, arr[0].GetProperty("id").GetString());
        }

        // Immediately polling again before ACK does not re-send within retry window
        using (var r2 = await _http.SendAsync(BearerReq(HttpMethod.Get, "/v1/commands?wait=0")))
            Assert.Equal(HttpStatusCode.NoContent, r2.StatusCode);

        // ACK removes command cleanly
        var ackJson = new StringContent(
            JsonSerializer.Serialize(new { id = cmdId, ok = true, output = "remounted" }),
            Encoding.UTF8,
            "application/json");
        using (var rAck = await _http.SendAsync(BearerReq(HttpMethod.Post, "/v1/commands/ack", ackJson)))
            Assert.Equal(HttpStatusCode.OK, rAck.StatusCode);

        Assert.Contains($"[{cmdId}] OK: remounted", _bridge.GetGuestStatus("mac").LastCommandResult);
    }
}
