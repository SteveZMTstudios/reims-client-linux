using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace ReimsConsole.Core.Guest;

public sealed record HfsFileEntry(string Name, byte[] Data, ushort Mode = 0x81A4 /* 0o100644 */);

/// <summary>
/// Pure-C# single-partition GPT + HFS Plus disk image builder (Apple TN1150 layout),
/// compatible with macOS auto-mount on QEMU USB storage (`bus=xhci.0`).
/// </summary>
public static class HfsPlusImageBuilder
{
    private const int SectorSize = 512;
    private const int BlockSize = 4096;
    private const int NodeSize = 4096;
    private const int CatalogNodeSize = 2 * NodeSize;
    private const uint CatalogNodes = 64;
    private const uint ExtentsNodes = 128;
    private const uint AttributesNodes = 64;
    private const ulong FirstLba = 2048;
    private const long Epoch1904Delta = 2082844800;

    private static readonly byte[] AppleHfsPlusGuid =
    [
        0x00, 0x53, 0x46, 0x48, 0x00, 0x00, 0xAA, 0x11,
        0xAA, 0x11, 0x00, 0x30, 0x65, 0x43, 0xEC, 0xAC,
    ];

    public static void BuildImage(string destPath, string volumeLabel, IReadOnlyList<HfsFileEntry> files)
    {
        if (files.Count == 0)
            throw new ArgumentException("HFS+ image requires at least one file.", nameof(files));

        var dir = Path.GetDirectoryName(Path.GetFullPath(destPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        ulong fileBlocks = 0;
        foreach (var f in files)
        {
            if (f.Data.Length > 0)
                fileBlocks += (ulong)((f.Data.LongLength + BlockSize - 1) / BlockSize);
        }

        ulong metaBlocks = 1 + 4 + ExtentsNodes + 2 * AttributesNodes + 2 * CatalogNodes + 1;
        ulong partBytes = (metaBlocks + fileBlocks) * BlockSize + (16UL << 20);
        const ulong oneMiB = 1UL << 20;
        partBytes = ((partBytes + oneMiB - 1) / oneMiB) * oneMiB;
        if (partBytes < (8UL << 20))
            partBytes = 8UL << 20;

        uint totalBlocks = (uint)(partBytes / BlockSize);
        ulong partSectors = partBytes / SectorSize;
        ulong totalSectors = FirstLba + partSectors + 33;
        totalSectors = ((totalSectors + 2047) / 2048) * 2048;
        long diskBytes = checked((long)(totalSectors * SectorSize));

        var seedInput = new StringBuilder(volumeLabel);
        foreach (var f in files)
            seedInput.Append('|').Append(f.Name).Append(':').Append(f.Data.Length);
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes(seedInput.ToString()));

        var diskGuid = seed[0..16];
        var partGuid = seed[16..32];
        diskGuid[7] = (byte)((diskGuid[7] & 0x0F) | 0x40);
        diskGuid[8] = (byte)((diskGuid[8] & 0x3F) | 0x80);
        partGuid[7] = (byte)((partGuid[7] & 0x0F) | 0x40);
        partGuid[8] = (byte)((partGuid[8] & 0x3F) | 0x80);
        var volId = seed[0..8];

        var tmpPath = destPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                fs.SetLength(diskBytes);
                WriteGpt(fs, totalSectors, diskGuid, partGuid, FirstLba, FirstLba + partSectors - 1, volumeLabel);
                long partOffset = checked((long)(FirstLba * SectorSize));
                WriteHfsPlusVolume(fs, partOffset, totalBlocks, volumeLabel, volId, files);
                fs.Flush(flushToDisk: false);
            }
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(tmpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            File.Move(tmpPath, destPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public static string BuildGuestToolsImage(
        string outPath,
        string vmName,
        int port,
        string token,
        string hostTimezone = "")
    {
        var configContent = string.Join('\n',
            $"REIMS_VM='{vmName}'",
            $"REIMS_HOST_URL='http://{Vm.ReimsCtlClient.GuestToolsBridgeIp}:{port}'",
            $"REIMS_TOKEN='{token}'",
            $"REIMS_HOST_TZ='{hostTimezone}'",
            $"REIMS_INSTALL_ID='{RandomNumberGenerator.GetHexString(16, lowercase: true)}'") + "\n";

        var readmeContent =
            "Reims macOS Guest Tools\n" +
            "=======================\n\n" +
            "双击 Install-Tools.command 即可一键安装：\n" +
            "  1. 宿客双向剪贴板同步（纯文本、PNG/TIFF 图像、文件复制粘贴）\n" +
            "  2. 自定义共享文件夹自动挂载（~/Desktop/ReimsSharedFolders）\n" +
            "  3. 宿主机只读磁盘自动挂载（~/Desktop/ReimsHostDrives）\n\n" +
            "卸载请双击 Uninstall-Tools.command。\n";

        const ushort mode0644 = 0x81A4; // 0o100644
        const ushort mode0755 = 0x81ED; // 0o100755

        var entries = new List<HfsFileEntry>
        {
            // Keep 0o100644 on read-only media so normal macOS user (uid 501) can copy it;
            // Install-Tools.command sets chmod 600 on the installed copy.
            new("config", Encoding.UTF8.GetBytes(configContent), mode0644),
            new("Install-Tools.command", LoadAssetBytes("Install-Tools.command"), mode0755),
            new("Uninstall-Tools.command", LoadAssetBytes("Uninstall-Tools.command"), mode0755),
            new("guest-agent.sh", LoadAssetBytes("guest-agent.sh"), mode0755),
            new("pasteboard.js", LoadAssetBytes("pasteboard.js"), mode0644),
            new("README.txt", Encoding.UTF8.GetBytes(readmeContent), mode0644),
        };

        BuildImage(outPath, "REIMSTOOLS", entries);
        return Path.GetFullPath(outPath);
    }

    private static byte[] LoadAssetBytes(string fileName)
    {
        var asm = Assembly.GetExecutingAssembly();
        var resourceName = $"ReimsConsole.Core.Guest.Assets.{fileName}";
        using var stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Missing embedded guest asset: {resourceName}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static uint Crc32(ReadOnlySpan<byte> data) => Crc32Hash(data);

    private static uint Crc32Hash(ReadOnlySpan<byte> data)
    {
        // System.IO.Hashing is in Microsoft.AspNetCore.App / .NET or compute standard IEEE CRC32 cleanly.
        // Using a direct table ensures zero assembly ambiguity.
        uint crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xFF];
        return crc ^ 0xFFFFFFFFu;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static void WriteGpt(
        FileStream fs,
        ulong sectors,
        byte[] diskGuid,
        byte[] partGuid,
        ulong firstLba,
        ulong lastLba,
        string name)
    {
        ulong last = sectors - 1;
        const ulong entrySectors = 32;
        ulong lastUsable = sectors - 1 - entrySectors - 1;

        var mbr = new byte[SectorSize];
        var e = mbr.AsSpan(446, 16);
        e[1] = 0x00; e[2] = 0x02; e[3] = 0x00;
        e[4] = 0xEE;
        e[5] = 0xFF; e[6] = 0xFF; e[7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(e[8..12], 1);
        ulong mbrSize = sectors - 1;
        BinaryPrimitives.WriteUInt32LittleEndian(e[12..16], mbrSize > 0xFFFFFFFFUL ? 0xFFFFFFFFu : (uint)mbrSize);
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        WriteAt(fs, 0, mbr);

        var entries = new byte[128 * 128];
        AppleHfsPlusGuid.CopyTo(entries, 0);
        partGuid.CopyTo(entries, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(32, 8), firstLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(40, 8), lastLba);

        var nameChars = name.Length > 36 ? name[..36] : name;
        for (int i = 0; i < nameChars.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(entries.AsSpan(56 + 2 * i, 2), nameChars[i]);

        uint entriesCrc = Crc32(entries);

        byte[] MakeHdr(ulong myLba, ulong altLba, ulong entriesLba)
        {
            var hdr = new byte[SectorSize];
            Encoding.ASCII.GetBytes("EFI PART").CopyTo(hdr, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), 0x00010000u);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), 92u);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(24, 8), myLba);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(32, 8), altLba);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(40, 8), 2 + entrySectors);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(48, 8), lastUsable);
            diskGuid.CopyTo(hdr, 56);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(72, 8), entriesLba);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(80, 4), 128u);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(84, 4), 128u);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(88, 4), entriesCrc);
            uint crc = Crc32(hdr.AsSpan(0, 92));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(16, 4), crc);
            return hdr;
        }

        var priHdr = MakeHdr(1, last, 2);
        ulong backupEntriesLba = last - entrySectors;
        var bakHdr = MakeHdr(last, 1, backupEntriesLba);

        WriteAt(fs, SectorSize, priHdr);
        WriteAt(fs, 2 * SectorSize, entries);
        WriteAt(fs, checked((long)(backupEntriesLba * SectorSize)), entries);
        WriteAt(fs, checked((long)(last * SectorSize)), bakHdr);
    }

    private readonly record struct HfsFork(ulong Length, uint First, uint Blocks);

    private static byte[] EncodeHfsFork(HfsFork f, uint clump)
    {
        var d = new byte[80];
        BinaryPrimitives.WriteUInt64BigEndian(d.AsSpan(0, 8), f.Length);
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(8, 4), clump);
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(12, 4), f.Blocks);
        if (f.Blocks > 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(16, 4), f.First);
            BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(20, 4), f.Blocks);
        }
        return d;
    }

    private static void WriteHfsPlusVolume(
        FileStream fs,
        long partOff,
        uint totalBlocks,
        string label,
        byte[] volId,
        IReadOnlyList<HfsFileEntry> files)
    {
        uint date = (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Epoch1904Delta);
        uint nextBlock = 1;

        HfsFork Alloc(ulong bytesLen)
        {
            uint n = (uint)((bytesLen + BlockSize - 1) / BlockSize);
            uint first = nextBlock;
            if ((ulong)first + n >= totalBlocks)
                throw new InvalidOperationException("HFS+ volume out of space");
            nextBlock += n;
            return new HfsFork(bytesLen, first, n);
        }

        ulong bitmapBytes = (((ulong)totalBlocks + 7) / 8 + BlockSize - 1) / BlockSize * BlockSize;
        var allocFork = Alloc(bitmapBytes);
        var extentsFork = Alloc((ulong)ExtentsNodes * NodeSize);
        var attrsFork = Alloc((ulong)AttributesNodes * 2 * NodeSize);
        var catalogFork = Alloc((ulong)CatalogNodes * CatalogNodeSize);

        var entries = new List<(uint Id, ushort[] NameU16, string Fold, ushort Mode, HfsFork Fork)>(files.Count);
        for (int i = 0; i < files.Count; i++)
        {
            var f = files[i];
            HfsFork fk = default;
            if (f.Data.Length > 0)
            {
                fk = Alloc((ulong)f.Data.LongLength);
                long writeOff = partOff + (long)fk.First * BlockSize;
                WriteAt(fs, writeOff, f.Data);
            }
            ushort mode = f.Mode == 0 ? (ushort)0x81A4 : f.Mode;
            entries.Add(((uint)(16 + i), EncodeUtf16(f.Name), f.Name.ToLowerInvariant(), mode, fk));
        }

        uint usedBlocks = nextBlock + 1;
        var labelU16 = EncodeUtf16(label);

        var recs = new List<byte[]>
        {
            Concat(HfsKey(1, labelU16), HfsFolderRecord((uint)files.Count, date)),
            Concat(HfsKey(2, []), HfsThreadRecord(3, 1, labelU16)),
        };

        foreach (var e in entries.OrderBy(x => x.Fold, StringComparer.Ordinal))
            recs.Add(Concat(HfsKey(2, e.NameU16), HfsFileRecord(e.Id, date, e.Mode, e.Fork)));

        foreach (var e in entries)
            recs.Add(Concat(HfsKey(e.Id, []), HfsThreadRecord(4, 2, e.NameU16)));

        var leaf = HfsLeafNode(CatalogNodeSize, recs);
        var catHdr = HfsHeaderNode(CatalogNodeSize, CatalogNodes, 516, 2 | 4, 0xCF, (uint)recs.Count);
        WriteAt(fs, partOff + (long)catalogFork.First * BlockSize, catHdr);
        WriteAt(fs, partOff + (long)catalogFork.First * BlockSize + CatalogNodeSize, leaf);

        var extHdr = HfsHeaderNode(NodeSize, ExtentsNodes, 10, 2, 0, 0);
        WriteAt(fs, partOff + (long)extentsFork.First * BlockSize, extHdr);

        var attrHdr = HfsHeaderNode(2 * NodeSize, AttributesNodes, 266, 2 | 4, 0, 0);
        WriteAt(fs, partOff + (long)attrsFork.First * BlockSize, attrHdr);

        var bitmap = new byte[bitmapBytes];
        for (uint b = 0; b < nextBlock; b++)
            bitmap[b / 8] |= (byte)(0x80 >> (int)(b % 8));
        uint lastBlk = totalBlocks - 1;
        bitmap[lastBlk / 8] |= (byte)(0x80 >> (int)(lastBlk % 8));
        WriteAt(fs, partOff + (long)allocFork.First * BlockSize, bitmap);

        var vh = new byte[512];
        Encoding.ASCII.GetBytes("H+").CopyTo(vh, 0);
        BinaryPrimitives.WriteUInt16BigEndian(vh.AsSpan(2, 2), 4);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(4, 4), (1u << 8) | (1u << 31));
        Encoding.ASCII.GetBytes("10.0").CopyTo(vh, 8);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(16, 4), date);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(20, 4), date);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(28, 4), date);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(32, 4), (uint)files.Count);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(40, 4), BlockSize);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(44, 4), totalBlocks);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(48, 4), totalBlocks - usedBlocks);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(52, 4), nextBlock);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(56, 4), 65536u);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(60, 4), 65536u);
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(64, 4), (uint)(16 + files.Count));
        BinaryPrimitives.WriteUInt32BigEndian(vh.AsSpan(68, 4), 1u);
        BinaryPrimitives.WriteUInt64BigEndian(vh.AsSpan(72, 8), 1UL);
        volId.AsSpan(0, 8).CopyTo(vh.AsSpan(104, 8));

        EncodeHfsFork(allocFork, BlockSize).CopyTo(vh, 112);
        EncodeHfsFork(extentsFork, (uint)extentsFork.Length).CopyTo(vh, 192);
        EncodeHfsFork(catalogFork, (uint)catalogFork.Length).CopyTo(vh, 272);
        EncodeHfsFork(attrsFork, (uint)attrsFork.Length).CopyTo(vh, 352);

        WriteAt(fs, partOff + 1024, vh);
        long partEnd = partOff + (long)totalBlocks * BlockSize;
        WriteAt(fs, partEnd - 1024, vh);
    }

    private static byte[] HfsHeaderNode(int nodeSize, uint nodes, ushort maxKey, uint attrs, byte compare, uint leafRecs)
    {
        var n = new byte[nodeSize];
        n[8] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(n.AsSpan(10, 2), 3);
        uint used = 1;
        if (leafRecs > 0)
        {
            used = 2;
            BinaryPrimitives.WriteUInt16BigEndian(n.AsSpan(14, 2), 1);
            BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(16, 4), 1);
            BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(20, 4), leafRecs);
            BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(24, 4), 1);
            BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(28, 4), 1);
            n[248] = 0xC0;
        }
        else
        {
            n[248] = 0x80;
        }
        BinaryPrimitives.WriteUInt16BigEndian(n.AsSpan(32, 2), (ushort)nodeSize);
        BinaryPrimitives.WriteUInt16BigEndian(n.AsSpan(34, 2), maxKey);
        BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(36, 4), nodes);
        BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(40, 4), nodes - used);
        BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(46, 4), nodes * (uint)nodeSize);
        n[51] = compare;
        BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(52, 4), attrs);

        ushort[] offsets = [14, 120, 248, (ushort)(nodeSize - 8)];
        for (int i = 0; i < offsets.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(n.AsSpan(nodeSize - 2 - 2 * i, 2), offsets[i]);
        return n;
    }

    private static byte[] HfsLeafNode(int nodeSize, List<byte[]> recs)
    {
        var n = new byte[nodeSize];
        n[8] = 0xFF;
        n[9] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(n.AsSpan(10, 2), (ushort)recs.Count);
        var offsets = new List<ushort>(recs.Count + 1);
        int at = 14;
        foreach (var r in recs)
        {
            if (at + r.Length + 2 * (recs.Count + 1) > nodeSize)
                throw new InvalidOperationException("HFS+ catalog records exceed one leaf node");
            offsets.Add((ushort)at);
            r.CopyTo(n, at);
            at += r.Length;
        }
        offsets.Add((ushort)at);
        for (int i = 0; i < offsets.Count; i++)
            BinaryPrimitives.WriteUInt16BigEndian(n.AsSpan(nodeSize - 2 - 2 * i, 2), offsets[i]);
        return n;
    }

    private static byte[] HfsKey(uint parent, ushort[] name)
    {
        var k = new byte[8 + 2 * name.Length];
        BinaryPrimitives.WriteUInt16BigEndian(k.AsSpan(0, 2), (ushort)(6 + 2 * name.Length));
        BinaryPrimitives.WriteUInt32BigEndian(k.AsSpan(2, 4), parent);
        BinaryPrimitives.WriteUInt16BigEndian(k.AsSpan(6, 2), (ushort)name.Length);
        for (int i = 0; i < name.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(k.AsSpan(8 + 2 * i, 2), name[i]);
        return k;
    }

    private static byte[] HfsFolderRecord(uint valence, uint date)
    {
        var r = new byte[88];
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(4, 4), valence);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(8, 4), 2);
        for (int i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(12 + 4 * i, 4), date);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(32, 4), 99);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(36, 4), 99);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(42, 2), 0x41ED); // 0o040755
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(44, 4), 1);
        return r;
    }

    private static byte[] HfsFileRecord(uint id, uint date, ushort mode, HfsFork fork)
    {
        var r = new byte[248];
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(0, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(8, 4), id);
        for (int i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(12 + 4 * i, 4), date);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(32, 4), 99);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(36, 4), 99);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(42, 2), mode);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(44, 4), 1);
        EncodeHfsFork(fork, 0).CopyTo(r, 88);
        return r;
    }

    private static byte[] HfsThreadRecord(ushort kind, uint parent, ushort[] name)
    {
        var r = new byte[10 + 2 * name.Length];
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(0, 2), kind);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(4, 4), parent);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(8, 2), (ushort)name.Length);
        for (int i = 0; i < name.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(10 + 2 * i, 2), name[i]);
        return r;
    }

    private static ushort[] EncodeUtf16(string text)
    {
        var bytes = Encoding.Unicode.GetBytes(text);
        var u16 = new ushort[bytes.Length / 2];
        for (int i = 0; i < u16.Length; i++)
            u16[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2 * i, 2));
        return u16;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var res = new byte[a.Length + b.Length];
        a.CopyTo(res, 0);
        b.CopyTo(res, a.Length);
        return res;
    }

    private static void WriteAt(FileStream fs, long offset, byte[] data)
    {
        fs.Seek(offset, SeekOrigin.Begin);
        fs.Write(data, 0, data.Length);
    }
}
