using System.Buffers.Binary;
using System.Text;
using ReimsConsole.Core.Guest;
using Xunit;

namespace ReimsConsole.Tests;

public sealed class HfsPlusImageTests
{
    [Fact]
    public void BuildsValidGptAndHfsPlusGuestToolsImageWithReadableConfig()
    {
        var dir = Directory.CreateTempSubdirectory("reims_hfs_test_").FullName;
        try
        {
            var imgPath = Path.Combine(dir, "mac-tools.img");
            var token = new string('a', 64);
            HfsPlusImageBuilder.BuildGuestToolsImage(imgPath, "mac", 19847, token, "Asia/Shanghai");

            var data = File.ReadAllBytes(imgPath);
            Assert.True(data.Length >= 16 * 1024 * 1024);

            // Protective MBR at sector 0
            Assert.Equal(0x55, data[510]);
            Assert.Equal(0xAA, data[511]);
            Assert.Equal(0xEE, data[446 + 4]);

            // Primary GPT header at sector 1 (offset 512)
            Assert.Equal("EFI PART", Encoding.ASCII.GetString(data, 512, 8));
            uint partEntriesOffset = 2 * 512;
            byte[] expectedAppleHfsGuid =
            [
                0x00, 0x53, 0x46, 0x48, 0x00, 0x00, 0xAA, 0x11,
                0xAA, 0x11, 0x00, 0x30, 0x65, 0x43, 0xEC, 0xAC,
            ];
            Assert.Equal(expectedAppleHfsGuid, data[(int)partEntriesOffset..((int)partEntriesOffset + 16)]);
            ulong firstLba = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan((int)partEntriesOffset + 32, 8));
            ulong lastLba = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan((int)partEntriesOffset + 40, 8));
            Assert.Equal(2048UL, firstLba);

            // HFS+ Volume Header at partOffset + 1024
            int partOffset = checked((int)(firstLba * 512));
            int vhOff = partOffset + 1024;
            Assert.Equal("H+", Encoding.ASCII.GetString(data, vhOff, 2));
            Assert.Equal(4u, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(vhOff + 2, 2)));
            Assert.Equal(4096u, BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(vhOff + 40, 4)));
            Assert.Equal(6u, BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(vhOff + 32, 4))); // 6 files

            // Alternate Volume Header at partition end - 1024
            long partEnd = ((long)lastLba + 1) * 512;
            Assert.Equal("H+", Encoding.ASCII.GetString(data, checked((int)(partEnd - 1024)), 2));

            // Walk Catalog Leaf Node (node 1 of catalogFile) and check POSIX modes & payloads
            uint catStartBlock = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(vhOff + 272 + 16, 4));
            int catLeafOff = partOffset + checked((int)catStartBlock * 4096) + 8192;
            Assert.Equal((byte)0xFF, data[catLeafOff + 8]); // kBTLeafNode
            ushort numRecs = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(catLeafOff + 10, 2));
            Assert.True(numRecs >= 8);

            var foundModes = new Dictionary<string, ushort>(StringComparer.Ordinal);
            var foundPayloads = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < numRecs; i++)
            {
                ushort recOff = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(catLeafOff + 8192 - 2 - 2 * i, 2));
                int pos = catLeafOff + recOff;
                ushort keyLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                uint parentId = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 2, 4));
                ushort nameLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 6, 2));
                int valOff = pos + 2 + keyLen;
                ushort recType = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(valOff, 2));
                if (parentId == 2 && recType == 2 && nameLen > 0)
                {
                    var chars = new char[nameLen];
                    for (int c = 0; c < nameLen; c++)
                        chars[c] = (char)BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 8 + 2 * c, 2));
                    var name = new string(chars);
                    ushort mode = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(valOff + 42, 2));
                    foundModes[name] = mode;

                    ulong fLen = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(valOff + 88, 8));
                    uint fBlock = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(valOff + 88 + 16, 4));
                    if (name is "config" or "guest-agent.sh")
                        foundPayloads[name] = Encoding.UTF8.GetString(data, partOffset + checked((int)fBlock * 4096), (int)fLen);
                }
            }

            Assert.Equal((ushort)0x81A4, foundModes["config"]); // 0o100644 readable by normal macOS user
            Assert.Equal((ushort)0x81ED, foundModes["Install-Tools.command"]); // 0o100755 executable
            Assert.Equal((ushort)0x81ED, foundModes["Uninstall-Tools.command"]);
            Assert.Equal((ushort)0x81ED, foundModes["guest-agent.sh"]);
            Assert.Equal((ushort)0x81A4, foundModes["pasteboard.js"]);
            Assert.Contains($"REIMS_TOKEN='{token}'", foundPayloads["config"]);
            Assert.Contains("REIMS_HOST_URL='http://203.0.113.4:19847'", foundPayloads["config"]);
            Assert.Contains("AGENT_VERSION=\"0.2.3\"", foundPayloads["guest-agent.sh"]);
            Assert.Contains("route_match=\"${2%/}\"", foundPayloads["guest-agent.sh"]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
