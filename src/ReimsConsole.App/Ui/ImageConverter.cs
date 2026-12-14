using GdkPixbuf;

namespace ReimsConsole.App.Ui;

public static class ImageConverter
{
    public static byte[]? ConvertToPng(byte[] raw, string mime)
    {
        if (mime.Equals("image/png", StringComparison.OrdinalIgnoreCase))
            return raw;
        try
        {
            var loader = PixbufLoader.New();
            loader.Write(raw);
            loader.Close();
            var pixbuf = loader.GetPixbuf();
            if (pixbuf is null)
                return null;
            using var mem = Gio.MemoryOutputStream.NewResizable();
            if (!pixbuf.SaveToStreamv(mem, "png", null, null, null))
                return null;
            mem.Close(null);
            using var bytes = mem.StealAsBytes();
            var span = bytes.GetRegionSpan<byte>(0, bytes.GetSize());
            return span.Length > 0 ? span.ToArray() : null;
        }
        catch
        {
            // Unsupported raster format or malformed bytes
        }
        return null;
    }
}
