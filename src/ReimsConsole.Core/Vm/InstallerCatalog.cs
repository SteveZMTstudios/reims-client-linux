namespace ReimsConsole.Core.Vm;

/// <summary>
/// Pure rules for what the create wizard may offer as an already-downloaded
/// installer. Kept out of the GTK code-behind so they can be unit tested.
/// </summary>
public static class InstallerCatalog
{
    public static bool IsReusableDownload(DownloadedInstaller download, VmCreateSourceKind kind)
    {
        ArgumentNullException.ThrowIfNull(download);
        if (string.IsNullOrWhiteSpace(download.Name))
            return false;
        if (IsPartial(download.Name))
            return false;
        var token = SourceToken(kind);
        return token is not null && download.Name.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<DownloadedInstaller> ReusableDownloads(
        IEnumerable<DownloadedInstaller> downloads,
        VmCreateSourceKind kind)
    {
        ArgumentNullException.ThrowIfNull(downloads);
        return downloads.Where(d => IsReusableDownload(d, kind));
    }

    public static bool IsPartial(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);

    private static string? SourceToken(VmCreateSourceKind kind) => kind switch
    {
        VmCreateSourceKind.OfflineInstaller => "offline-installer",
        VmCreateSourceKind.OnlineInstaller => "online-installer",
        _ => null,
    };
}
