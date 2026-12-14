using System.Text;
using ReimsConsole.Core.Clipboard;
using Xunit;

namespace ReimsConsole.Tests;

public sealed class X11ClipboardTests
{
    private static byte[] MakeLargeDummyBytes(int size)
    {
        var buf = new byte[size];
        // PNG signature + >280 KiB payload exercises X11 INCR write & read
        byte[] hdr = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
        hdr.CopyTo(buf, 0);
        uint state = 0x12345678u;
        for (int i = hdr.Length; i < buf.Length; i++)
        {
            state = state * 1664525u + 1013904223u;
            buf[i] = (byte)(state >> 24);
        }
        return buf;
    }

    [Fact]
    public void UriListRoundtripWorks()
    {
        var dir = Directory.CreateTempSubdirectory("reims_uri_test_").FullName;
        try
        {
            var file = Path.Combine(dir, "hello world.txt");
            File.WriteAllText(file, "hi");
            var uriBytes = X11ClipboardBackend.EncodeUriList([file]);
            Assert.Equal([file], X11ClipboardBackend.ParseFileUris(uriBytes));

            var gnomeBytes = X11ClipboardBackend.EncodeGnomeCopiedFiles([file]);
            Assert.Equal([file], X11ClipboardBackend.ParseFileUris(gnomeBytes, gnomeFormat: true));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    [Trait("Category", "LiveX11")]
    public void LiveX11TwoInstanceLoopbackTextIncrPngAndFiles()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            return; // xUnit 2.x has no working dynamic skip here; run with DISPLAY=:0.

        using var writer = new X11ClipboardBackend();
        using var reader = new X11ClipboardBackend();
        writer.Start();
        reader.Start();

        var orig = reader.Read();
        try
        {
            // 1. UTF-8 text (Chinese & emoji)
            writer.Write(ClipPayload.MakeText("Reims C# 控制台测试 🎉"));
            var gotText = reader.Read();
            Assert.Equal(ClipKind.Text, gotText.Kind);
            Assert.Equal("Reims C# 控制台测试 🎉", Encoding.UTF8.GetString(gotText.Data));

            // 2. Large PNG (>280 KiB exercises INCR write & read)
            var largePng = MakeLargeDummyBytes(300 * 1024);
            writer.Write(ClipPayload.MakePng(largePng));
            var gotPng = reader.Read();
            Assert.Equal(ClipKind.Png, gotPng.Kind);
            Assert.Equal(largePng, gotPng.Data);

            // 3. Files & ignored staging root echo suppression
            var dir = Directory.CreateTempSubdirectory("reims_x11_files_").FullName;
            try
            {
                var sample = Path.Combine(dir, "测试 文件.txt");
                File.WriteAllText(sample, "ok");
                writer.Write(ClipPayload.MakeFiles([sample]));

                var gotFiles = reader.Read();
                Assert.Equal(ClipKind.Files, gotFiles.Kind);
                Assert.Equal([sample], gotFiles.Files);

                reader.AddIgnoredRoot(dir);
                var suppressed = reader.Read();
                Assert.Equal(ClipKind.Empty, suppressed.Kind);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }
        finally
        {
            if (orig.Kind != ClipKind.Empty)
                writer.Write(orig);
        }
    }
}
