using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ReimsConsole.Core.Vm;

public sealed class QmpException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class QmpClient : IAsyncDisposable
{
    private static readonly Dictionary<char, (string QCode, bool Shift)> AsciiKeyMap = new()
    {
        [' '] = ("spc", false),
        ['\n'] = ("ret", false),
        ['\r'] = ("ret", false),
        ['\t'] = ("tab", false),
        ['-'] = ("minus", false),
        ['_'] = ("minus", true),
        ['='] = ("equal", false),
        ['+'] = ("equal", true),
        ['['] = ("bracket_left", false),
        ['{'] = ("bracket_left", true),
        [']'] = ("bracket_right", false),
        ['}'] = ("bracket_right", true),
        ['\\'] = ("backslash", false),
        ['|'] = ("backslash", true),
        [';'] = ("semicolon", false),
        [':'] = ("semicolon", true),
        ['\''] = ("apostrophe", false),
        ['"'] = ("apostrophe", true),
        [','] = ("comma", false),
        ['<'] = ("comma", true),
        ['.'] = ("dot", false),
        ['>'] = ("dot", true),
        ['/'] = ("slash", false),
        ['?'] = ("slash", true),
        ['`'] = ("grave_accent", false),
        ['~'] = ("grave_accent", true),
        ['!'] = ("1", true),
        ['@'] = ("2", true),
        ['#'] = ("3", true),
        ['$'] = ("4", true),
        ['%'] = ("5", true),
        ['^'] = ("6", true),
        ['&'] = ("7", true),
        ['*'] = ("8", true),
        ['('] = ("9", true),
        [')'] = ("0", true),
    };

    private readonly string _sockPath;
    private readonly TimeSpan _timeout;
    private Socket? _socket;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public QmpClient(string sockPath, TimeSpan? timeout = null)
    {
        _sockPath = sockPath;
        _timeout = timeout ?? TimeSpan.FromSeconds(3);
    }

    public static object[]? CharToQmpKeys(char ch)
    {
        if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            return [new { type = "qcode", data = ch.ToString() }];
        if (ch is >= 'A' and <= 'Z')
            return [new { type = "qcode", data = "shift" }, new { type = "qcode", data = char.ToLowerInvariant(ch).ToString() }];
        if (AsciiKeyMap.TryGetValue(ch, out var mapped))
        {
            return mapped.Shift
                ? [new { type = "qcode", data = "shift" }, new { type = "qcode", data = mapped.QCode }]
                : [new { type = "qcode", data = mapped.QCode }];
        }
        return null;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(_timeout);
        var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(_sockPath), linked.Token);
            _socket = sock;
            var ns = new NetworkStream(sock, ownsSocket: false);
            _reader = new StreamReader(ns, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            _writer = new StreamWriter(ns, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            using var greeting = await ReadMessageAsync(linked.Token);
            if (!greeting.RootElement.TryGetProperty("QMP", out _))
                throw new QmpException("Unexpected QMP greeting");

            await ExecuteAsync("qmp_capabilities", null, linked.Token);
        }
        catch (Exception ex) when (ex is not QmpException)
        {
            sock.Dispose();
            _socket = null;
            throw new QmpException($"Failed to connect QMP at {_sockPath}: {ex.Message}", ex);
        }
    }

    private async Task<JsonDocument> ReadMessageAsync(CancellationToken ct)
    {
        if (_reader is null)
            throw new QmpException("QMP not connected");
        var line = await _reader.ReadLineAsync(ct)
            ?? throw new QmpException("QMP socket closed unexpectedly");
        return JsonDocument.Parse(line);
    }

    public async Task<JsonElement?> ExecuteAsync(string command, object? arguments = null, CancellationToken ct = default)
    {
        if (_writer is null)
            throw new QmpException("QMP not connected");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(_timeout);

        var payload = arguments is null
            ? JsonSerializer.Serialize(new { execute = command })
            : JsonSerializer.Serialize(new { execute = command, arguments });

        await _writer.WriteLineAsync(payload.AsMemory(), linked.Token);

        while (true)
        {
            using var doc = await ReadMessageAsync(linked.Token);
            var root = doc.RootElement;
            if (root.TryGetProperty("event", out _))
                continue;
            if (root.TryGetProperty("error", out var err))
            {
                var desc = err.TryGetProperty("desc", out var d) ? d.GetString() : err.ToString();
                throw new QmpException($"QMP {command} failed: {desc}");
            }
            if (root.TryGetProperty("return", out var ret))
                return ret.Clone();
        }
    }

    public async Task<string> QueryStatusAsync(CancellationToken ct = default)
    {
        var ret = await ExecuteAsync("query-status", null, ct);
        if (ret is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("status", out var s))
            return s.GetString() ?? string.Empty;
        return string.Empty;
    }

    public Task SystemPowerdownAsync(CancellationToken ct = default) =>
        ExecuteAsync("system_powerdown", null, ct);

    public Task QuitAsync(CancellationToken ct = default) =>
        ExecuteAsync("quit", null, ct);

    public async Task<int> SendTextAsciiAsync(string text, int delayMs = 12, CancellationToken ct = default)
    {
        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        var sent = 0;
        foreach (var ch in normalized)
        {
            var keys = CharToQmpKeys(ch);
            if (keys is null)
                continue;
            await ExecuteAsync("send-key", new Dictionary<string, object>
            {
                ["keys"] = keys,
                ["hold-time"] = 12,
            }, ct);
            sent++;
            if (delayMs > 0)
                await Task.Delay(delayMs, ct);
        }
        return sent;
    }

    public ValueTask DisposeAsync()
    {
        _reader?.Dispose();
        _writer?.Dispose();
        _socket?.Dispose();
        _reader = null;
        _writer = null;
        _socket = null;
        return ValueTask.CompletedTask;
    }
}
