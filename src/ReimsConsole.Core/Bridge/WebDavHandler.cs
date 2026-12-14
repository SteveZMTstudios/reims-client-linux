using System.Globalization;
using System.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;

namespace ReimsConsole.Core.Bridge;

public sealed record ClipShareEntry(string Name, string HostPath, bool IsDir);

public static class WebDavHandler
{
    private const string DavMethods =
        "OPTIONS, PROPFIND, GET, HEAD, PUT, DELETE, MKCOL, MOVE, COPY, LOCK, UNLOCK";
    private const string DavReadOnlyMethods = "OPTIONS, PROPFIND, GET, HEAD";

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private static readonly XNamespace DavNs = "DAV:";

    public static string? ResolveConfinedPath(string rootDir, string[] relParts)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        var realRoot = fullRoot == "/" ? "/" : fullRoot.TrimEnd(Path.DirectorySeparatorChar);
        var cur = realRoot;
        foreach (var part in relParts)
        {
            if (string.IsNullOrEmpty(part) || part is "." or ".." ||
                part.Contains('/') || part.Contains('\\') || part.Contains('\0'))
                return null;
            var nxt = Path.Combine(cur, part);
            try
            {
                if (File.Exists(nxt) && File.GetAttributes(nxt).HasFlag(FileAttributes.ReparsePoint))
                    return null;
                if (Directory.Exists(nxt) && File.GetAttributes(nxt).HasFlag(FileAttributes.ReparsePoint))
                    return null;
            }
            catch
            {
                return null;
            }
            cur = nxt;
        }
        var full = Path.GetFullPath(cur);
        bool confined = realRoot == "/"
            ? full.StartsWith('/')
            : (full == realRoot || full.StartsWith(realRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        if (!confined)
            return null;
        return full;
    }

    private static bool IsSameOrDescendant(string candidate, string ancestor)
    {
        var c = Path.GetFullPath(candidate);
        var a = Path.GetFullPath(ancestor);
        if (string.Equals(c, a, StringComparison.Ordinal))
            return true;
        var prefix = a == "/" ? "/" : a.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return c.StartsWith(prefix, StringComparison.Ordinal);
    }

    public static string[]? SplitRelPath(string rawRelPath)
    {
        var decoded = Uri.UnescapeDataString(rawRelPath);
        if (decoded.Contains('\0'))
            return null;
        var parts = decoded.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
        {
            if (p is "." or ".." || p.Contains('\\'))
                return null;
        }
        return parts;
    }

    private static string HrefEncode(string path)
    {
        var segments = path.Split('/');
        for (int i = 0; i < segments.Length; i++)
            segments[i] = Uri.EscapeDataString(segments[i]);
        return string.Join('/', segments);
    }

    private static string GuessContentType(string fileName) =>
        ContentTypes.TryGetContentType(fileName, out var ct) ? ct : "application/octet-stream";

    private static byte[] BuildPropfindXml(
        IEnumerable<(string Href, bool IsDir, long Size, DateTimeOffset Mtime, string ContentType)> items,
        long? quotaAvailableBytes = null,
        long? quotaUsedBytes = null)
    {
        var root = new XElement(DavNs + "multistatus", new XAttribute(XNamespace.Xmlns + "D", DavNs.NamespaceName));
        foreach (var (href, isDir, size, mtime, ctype) in items)
        {
            var finalHref = isDir && !href.EndsWith('/') ? href + "/" : href;
            var disp = Path.GetFileName(finalHref.TrimEnd('/'));
            var supportedLock = new XElement(DavNs + "supportedlock",
                new XElement(DavNs + "lockentry",
                    new XElement(DavNs + "lockscope", new XElement(DavNs + "exclusive")),
                    new XElement(DavNs + "locktype", new XElement(DavNs + "write"))));

            var prop = new XElement(DavNs + "prop",
                !string.IsNullOrEmpty(disp) ? new XElement(DavNs + "displayname", disp) : null,
                new XElement(DavNs + "resourcetype", isDir ? new XElement(DavNs + "collection") : null),
                isDir ? null : new XElement(DavNs + "getcontentlength", size.ToString(CultureInfo.InvariantCulture)),
                !isDir && !string.IsNullOrEmpty(ctype) ? new XElement(DavNs + "getcontenttype", ctype) : null,
                new XElement(DavNs + "getlastmodified", mtime.UtcDateTime.ToString("R", CultureInfo.InvariantCulture)),
                new XElement(DavNs + "creationdate", mtime.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
                new XElement(DavNs + "lockdiscovery"),
                supportedLock,
                new XElement(DavNs + "getetag", $"\"{mtime.ToUnixTimeMilliseconds()}-{size}\""));

            if (isDir)
            {
                if (quotaAvailableBytes is long avail)
                    prop.Add(new XElement(DavNs + "quota-available-bytes", avail.ToString(CultureInfo.InvariantCulture)));
                if (quotaUsedBytes is long used)
                    prop.Add(new XElement(DavNs + "quota-used-bytes", used.ToString(CultureInfo.InvariantCulture)));
            }

            root.Add(new XElement(DavNs + "response",
                new XElement(DavNs + "href", HrefEncode(finalHref)),
                new XElement(DavNs + "propstat",
                    prop,
                    new XElement(DavNs + "status", "HTTP/1.1 200 OK"))));
        }
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
        using var ms = new MemoryStream();
        using (var xw = XmlWriter.Create(ms, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            OmitXmlDeclaration = false,
            Indent = false,
        }))
        {
            doc.Save(xw);
        }
        return ms.ToArray();
    }

    private static (long? Avail, long? Used) QueryQuota(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return (null, null);
            var di = new DriveInfo(root);
            long avail = Math.Max(0, di.AvailableFreeSpace);
            long used = Math.Max(0, di.TotalSize - di.AvailableFreeSpace);
            return (avail, used);
        }
        catch
        {
            return (100L * 1024 * 1024 * 1024, 0L);
        }
    }

    public static async Task HandleDirectoryAsync(
        HttpContext ctx,
        string rootDir,
        string mountPrefix,
        string relUrlPath,
        bool @readonly)
    {
        var method = ctx.Request.Method.ToUpperInvariant();
        if (method == "OPTIONS")
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers["DAV"] = @readonly ? "1" : "1, 2";
            ctx.Response.Headers["MS-Author-Via"] = "DAV";
            ctx.Response.Headers["Allow"] = @readonly ? DavReadOnlyMethods : DavMethods;
            return;
        }

        var parts = SplitRelPath(relUrlPath);
        if (parts is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!@readonly)
            Directory.CreateDirectory(rootDir);

        var target = ResolveConfinedPath(rootDir, parts);
        if (target is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var reqHref = mountPrefix.TrimEnd('/') + "/" + string.Join('/', parts);
        if (parts.Length == 0)
            reqHref = mountPrefix.TrimEnd('/') + "/";

        if (method == "PROPFIND")
        {
            var isDir = Directory.Exists(target);
            var isFile = !isDir && File.Exists(target);
            if (!isDir && !isFile)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            // Drain request XML body cleanly
            using (var sr = new StreamReader(ctx.Request.Body))
                await sr.ReadToEndAsync(ctx.RequestAborted);

            var depth = ctx.Request.Headers["Depth"].ToString().Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(depth)) depth = "1";

            var list = new List<(string, bool, long, DateTimeOffset, string)>();
            var fsi = isDir ? (FileSystemInfo)new DirectoryInfo(target) : new FileInfo(target);
            list.Add((
                reqHref,
                isDir,
                isDir ? 0 : ((FileInfo)fsi).Length,
                fsi.LastWriteTimeUtc,
                isDir ? "" : GuessContentType(fsi.Name)));

            if (isDir && depth != "0")
            {
                IEnumerable<FileSystemInfo> children;
                try
                {
                    children = new DirectoryInfo(target).EnumerateFileSystemInfos().OrderBy(c => c.Name, StringComparer.Ordinal);
                }
                catch
                {
                    children = [];
                }
                foreach (var child in children)
                {
                    try
                    {
                        if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        bool cDir = child is DirectoryInfo;
                        long cSize = child is FileInfo cf ? cf.Length : 0;
                        list.Add((
                            reqHref.TrimEnd('/') + "/" + child.Name,
                            cDir,
                            cSize,
                            child.LastWriteTimeUtc,
                            cDir ? "" : GuessContentType(child.Name)));
                    }
                    catch
                    {
                        // Skip unreadable entry so a single broken file does not fail PROPFIND
                    }
                }
            }

            var (avail, used) = QueryQuota(rootDir);
            var xml = BuildPropfindXml(list, avail, used);
            ctx.Response.StatusCode = StatusCodes.Status207MultiStatus;
            ctx.Response.Headers["DAV"] = "1, 2";
            ctx.Response.ContentType = "application/xml; charset=\"utf-8\"";
            ctx.Response.ContentLength = xml.Length;
            await ctx.Response.Body.WriteAsync(xml, ctx.RequestAborted);
            return;
        }

        if (method is "GET" or "HEAD")
        {
            if (Directory.Exists(target))
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                return;
            }
            if (!File.Exists(target))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var fi = new FileInfo(target);
            long size = fi.Length;
            long start = 0;
            long end = size > 0 ? size - 1 : -1;
            bool partial = false;

            var rangeHdr = ctx.Request.Headers.Range.ToString();
            if (rangeHdr.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && size > 0)
            {
                var spec = rangeHdr[6..].Split(',', 2)[0].Trim();
                var dash = spec.IndexOf('-');
                if (dash >= 0)
                {
                    var sStr = spec[..dash];
                    var eStr = spec[(dash + 1)..];
                    if (long.TryParse(sStr, out var sVal))
                    {
                        start = sVal;
                        end = long.TryParse(eStr, out var eVal) ? Math.Min(eVal, size - 1) : size - 1;
                        if (start >= 0 && start <= end) partial = true;
                    }
                    else if (long.TryParse(eStr, out var suffix) && suffix > 0)
                    {
                        start = Math.Max(0, size - suffix);
                        end = size - 1;
                        partial = true;
                    }
                }
            }

            long length = size > 0 && end >= start ? (end - start + 1) : 0;
            ctx.Response.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            ctx.Response.ContentType = GuessContentType(fi.Name);
            ctx.Response.Headers["Accept-Ranges"] = "bytes";
            ctx.Response.Headers["Last-Modified"] = fi.LastWriteTimeUtc.ToString("R", CultureInfo.InvariantCulture);
            ctx.Response.ContentLength = length;
            if (partial)
                ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{size}";

            if (method == "GET" && length > 0)
            {
                await using var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
                fs.Seek(start, SeekOrigin.Begin);
                await CopyExactAsync(fs, ctx.Response.Body, length, ctx.RequestAborted);
            }
            return;
        }

        if (@readonly)
        {
            ctx.Response.Headers["Allow"] = DavReadOnlyMethods;
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        switch (method)
        {
            case "MKCOL":
                if (parts.Length == 0 || Directory.Exists(target) || File.Exists(target))
                {
                    ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
                if (!Directory.Exists(Path.GetDirectoryName(target)!))
                {
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    return;
                }
                Directory.CreateDirectory(target);
                ctx.Response.StatusCode = StatusCodes.Status201Created;
                return;

            case "PUT":
                if (parts.Length == 0 || Directory.Exists(target) || !Directory.Exists(Path.GetDirectoryName(target)!))
                {
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    return;
                }
                bool existed = File.Exists(target);
                var tmp = Path.Combine(Path.GetDirectoryName(target)!, $".webdav.{Guid.NewGuid():N}.tmp");
                try
                {
                    await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                        await ctx.Request.Body.CopyToAsync(fs, ctx.RequestAborted);
                    File.Move(tmp, target, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    throw;
                }
                ctx.Response.StatusCode = existed ? StatusCodes.Status204NoContent : StatusCodes.Status201Created;
                return;

            case "DELETE":
                if (parts.Length == 0)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                else if (File.Exists(target))
                    File.Delete(target);
                else
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return;

            case "MOVE":
            case "COPY":
                if (parts.Length == 0)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                var destHdr = ctx.Request.Headers["Destination"].ToString();
                if (string.IsNullOrEmpty(destHdr) || (!File.Exists(target) && !Directory.Exists(target)))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                var destPathUrl = Uri.TryCreate(destHdr, UriKind.RelativeOrAbsolute, out var du)
                    ? (du.IsAbsoluteUri ? du.AbsolutePath : destHdr)
                    : destHdr;
                var prefix = mountPrefix.TrimEnd('/');
                if (!destPathUrl.StartsWith(prefix, StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                var destParts = SplitRelPath(destPathUrl[prefix.Length..]);
                if (destParts is null || destParts.Length == 0)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                var destFs = ResolveConfinedPath(rootDir, destParts);
                if (destFs is null || !Directory.Exists(Path.GetDirectoryName(destFs)!))
                {
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    return;
                }
                if (IsSameOrDescendant(destFs, target) || IsSameOrDescendant(target, destFs))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                bool overwrite = ctx.Request.Headers["Overwrite"].ToString().ToUpperInvariant() != "F";
                bool destExisted = File.Exists(destFs) || Directory.Exists(destFs);
                if (destExisted && !overwrite)
                {
                    ctx.Response.StatusCode = StatusCodes.Status412PreconditionFailed;
                    return;
                }
                if (destExisted)
                {
                    if (Directory.Exists(destFs)) Directory.Delete(destFs, true);
                    else File.Delete(destFs);
                }
                if (method == "MOVE")
                {
                    if (Directory.Exists(target)) Directory.Move(target, destFs);
                    else File.Move(target, destFs);
                }
                else
                {
                    if (Directory.Exists(target)) CopyDir(target, destFs);
                    else File.Copy(target, destFs, overwrite: true);
                }
                ctx.Response.StatusCode = destExisted ? StatusCodes.Status204NoContent : StatusCodes.Status201Created;
                return;

            case "LOCK":
                using (var sr = new StreamReader(ctx.Request.Body))
                    await sr.ReadToEndAsync(ctx.RequestAborted);
                var lockTok = $"opaquelocktoken:{Guid.NewGuid()}";
                var lockXml = Encoding.UTF8.GetBytes(
                    $"<?xml version=\"1.0\" encoding=\"utf-8\"?><D:prop xmlns:D=\"DAV:\"><D:lockdiscovery><D:activelock>" +
                    $"<D:locktype><D:write/></D:locktype><D:lockscope><D:exclusive/></D:lockscope><D:depth>0</D:depth>" +
                    $"<D:owner><D:href>reims</D:href></D:owner><D:timeout>Second-3600</D:timeout>" +
                    $"<D:locktoken><D:href>{SecurityElement.Escape(lockTok)}</D:href></D:locktoken>" +
                    $"</D:activelock></D:lockdiscovery></D:prop>");
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "application/xml; charset=\"utf-8\"";
                ctx.Response.Headers["Lock-Token"] = $"<{lockTok}>";
                ctx.Response.ContentLength = lockXml.Length;
                await ctx.Response.Body.WriteAsync(lockXml, ctx.RequestAborted);
                return;

            case "UNLOCK":
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return;

            default:
                ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
        }
    }

    public static async Task HandleClipShareAsync(
        HttpContext ctx,
        IReadOnlyDictionary<string, IReadOnlyList<ClipShareEntry>> entriesByDrop,
        string mountPrefix,
        string relUrlPath)
    {
        var method = ctx.Request.Method.ToUpperInvariant();
        if (method == "OPTIONS")
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers["DAV"] = "1";
            ctx.Response.Headers["Allow"] = "OPTIONS, PROPFIND, GET, HEAD";
            return;
        }

        if (method is not ("PROPFIND" or "GET" or "HEAD"))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var parts = SplitRelPath(relUrlPath);
        if (parts is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var basePrefix = mountPrefix.TrimEnd('/');
        var now = DateTimeOffset.UtcNow;

        if (parts.Length == 0)
        {
            if (method != "PROPFIND")
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return;
            }
            var depth = ctx.Request.Headers["Depth"].ToString().Trim();
            var list = new List<(string, bool, long, DateTimeOffset, string)> { (basePrefix + "/", true, 0, now, "") };
            if (depth != "0")
            {
                foreach (var dropId in entriesByDrop.Keys.OrderBy(k => k, StringComparer.Ordinal))
                    list.Add(($"{basePrefix}/{dropId}/", true, 0, now, ""));
            }
            var xml = BuildPropfindXml(list);
            ctx.Response.StatusCode = StatusCodes.Status207MultiStatus;
            ctx.Response.ContentType = "application/xml; charset=\"utf-8\"";
            ctx.Response.ContentLength = xml.Length;
            await ctx.Response.Body.WriteAsync(xml, ctx.RequestAborted);
            return;
        }

        var drop = parts[0];
        if (!entriesByDrop.TryGetValue(drop, out var entries))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (parts.Length == 1)
        {
            if (method != "PROPFIND")
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return;
            }
            var depth = ctx.Request.Headers["Depth"].ToString().Trim();
            var list = new List<(string, bool, long, DateTimeOffset, string)> { ($"{basePrefix}/{drop}/", true, 0, now, "") };
            if (depth != "0")
            {
                foreach (var ent in entries)
                {
                    if (!ent.IsDir && !File.Exists(ent.HostPath)) continue;
                    if (ent.IsDir && !Directory.Exists(ent.HostPath)) continue;
                    FileSystemInfo fsi = ent.IsDir ? new DirectoryInfo(ent.HostPath) : new FileInfo(ent.HostPath);
                    if (fsi.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    long sz = ent.IsDir ? 0 : ((FileInfo)fsi).Length;
                    list.Add(($"{basePrefix}/{drop}/{ent.Name}", ent.IsDir, sz, fsi.LastWriteTimeUtc, ent.IsDir ? "" : GuessContentType(ent.Name)));
                }
            }
            var xml = BuildPropfindXml(list);
            ctx.Response.StatusCode = StatusCodes.Status207MultiStatus;
            ctx.Response.ContentType = "application/xml; charset=\"utf-8\"";
            ctx.Response.ContentLength = xml.Length;
            await ctx.Response.Body.WriteAsync(xml, ctx.RequestAborted);
            return;
        }

        var entryName = parts[1];
        var entry = entries.FirstOrDefault(e => e.Name == entryName);
        if (entry is null || (!entry.IsDir && parts.Length > 2))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!entry.IsDir)
        {
            await HandleDirectoryAsync(
                ctx,
                Path.GetDirectoryName(entry.HostPath)!,
                $"{basePrefix}/{drop}",
                Path.GetFileName(entry.HostPath),
                @readonly: true);
            return;
        }

        var subRel = string.Join('/', parts.Skip(2));
        await HandleDirectoryAsync(
            ctx,
            entry.HostPath,
            $"{basePrefix}/{drop}/{entry.Name}",
            subRel,
            @readonly: true);
    }

    private static async Task CopyExactAsync(Stream src, Stream dst, long count, CancellationToken ct)
    {
        var buf = new byte[65536];
        long rem = count;
        while (rem > 0)
        {
            int n = await src.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, rem)), ct);
            if (n <= 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            rem -= n;
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
        {
            if (File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint)) continue;
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        }
        foreach (var d in Directory.EnumerateDirectories(src))
        {
            if (File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint)) continue;
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
        }
    }
}
