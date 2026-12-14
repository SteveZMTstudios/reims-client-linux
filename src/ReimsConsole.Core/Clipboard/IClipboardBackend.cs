using System.Security.Cryptography;
using System.Text;

namespace ReimsConsole.Core.Clipboard;

public enum ClipKind
{
    Empty,
    Text,
    Png,
    Files,
}

public static class ClipKindExtensions
{
    public static string ToWireName(this ClipKind kind) => kind switch
    {
        ClipKind.Text => "text",
        ClipKind.Png => "png",
        ClipKind.Files => "files",
        _ => string.Empty,
    };
}

public sealed class ClipPayload
{
    public ClipKind Kind { get; init; } = ClipKind.Empty;
    public byte[] Data { get; init; } = [];
    public IReadOnlyList<string> Files { get; init; } = [];
    public int Seq { get; init; }
    public string Sha256 { get; init; } = string.Empty;

    public static ClipPayload MakeEmpty(int seq = 0) => new() { Seq = seq };

    public static ClipPayload MakeText(string text, int seq = 0)
    {
        var raw = Encoding.UTF8.GetBytes(text);
        var digest = Convert.ToHexStringLower(SHA256.HashData(raw));
        return new ClipPayload
        {
            Kind = ClipKind.Text,
            Data = raw,
            Seq = seq,
            Sha256 = digest,
        };
    }

    public static ClipPayload MakePng(byte[] pngBytes, int seq = 0)
    {
        var prefixed = new byte[4 + pngBytes.Length];
        "png:"u8.CopyTo(prefixed);
        pngBytes.CopyTo(prefixed, 4);
        var digest = Convert.ToHexStringLower(SHA256.HashData(prefixed));
        return new ClipPayload
        {
            Kind = ClipKind.Png,
            Data = pngBytes,
            Seq = seq,
            Sha256 = digest,
        };
    }

    public static ClipPayload MakeFiles(IEnumerable<string> paths, int seq = 0)
    {
        var list = paths.ToArray();
        using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        inc.AppendData(Encoding.UTF8.GetBytes($"files:{seq}\0"));
        foreach (var p in list)
        {
            inc.AppendData(Encoding.UTF8.GetBytes(p));
            inc.AppendData([0]);
        }
        return new ClipPayload
        {
            Kind = ClipKind.Files,
            Files = list,
            Seq = seq,
            Sha256 = Convert.ToHexStringLower(inc.GetHashAndReset()),
        };
    }
}

public interface IClipboardBackend : IDisposable
{
    event Action<int>? Changed;

    bool IsHealthy => true;
    string? LastError => null;

    void Start();
    void Stop();
    int SequenceNumber();

    ClipPayload Read(bool wantText = true, bool wantImage = true, bool wantFiles = true);
    void Write(ClipPayload payload);
    int WriteAndGetSeq(ClipPayload payload)
    {
        Write(payload);
        return SequenceNumber();
    }
    void AddIgnoredRoot(string path);
}
