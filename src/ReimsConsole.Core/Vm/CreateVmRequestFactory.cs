namespace ReimsConsole.Core.Vm;

/// <summary>
/// The values the create wizard has collected on its source and hardware steps.
/// One place maps them to a <see cref="CreateVmRequest"/> so the preflight check
/// and the real create cannot drift.
/// </summary>
public sealed record VmSourceSelection(
    VmCreateSourceKind Kind,
    string? PickedFilePath = null,
    string? PickedOpenCorePath = null,
    string? CatalogLocalPath = null,
    string? CatalogVersionOrSlug = null,
    string? IpswPath = null);

public static class CreateVmRequestFactory
{
    /// <summary>Source fields only; name is a placeholder for preflight validation.</summary>
    public static CreateVmRequest BuildSource(VmSourceSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return new CreateVmRequest
        {
            Name = "preflight",
            SourceKind = selection.Kind,
            InstallerPath = selection.Kind switch
            {
                VmCreateSourceKind.LocalInstaller => selection.PickedFilePath,
                VmCreateSourceKind.OfflineInstaller or VmCreateSourceKind.OnlineInstaller => selection.CatalogLocalPath,
                _ => null,
            },
            MacOsVersion = selection.Kind is VmCreateSourceKind.OfflineInstaller or VmCreateSourceKind.OnlineInstaller &&
                           string.IsNullOrWhiteSpace(selection.CatalogLocalPath)
                ? selection.CatalogVersionOrSlug ?? "latest"
                : null,
            DiskPath = selection.Kind == VmCreateSourceKind.ImportDisk ? selection.PickedFilePath : null,
            OpenCorePath = selection.Kind == VmCreateSourceKind.ImportDisk &&
                           !string.IsNullOrWhiteSpace(selection.PickedOpenCorePath)
                ? selection.PickedOpenCorePath
                : null,
            IpswPath = selection.Kind == VmCreateSourceKind.Ipsw
                ? (string.IsNullOrWhiteSpace(selection.IpswPath) ? "latest" : selection.IpswPath)
                : null,
        };
    }

    public static CreateVmRequest Build(
        string vmName,
        VmSourceSelection selection,
        int cpus,
        string memory,
        string diskSize,
        string diskMode,
        string? prevLang,
        bool networkEnabled)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var request = BuildSource(selection);
        request.Name = vmName;
        request.Cpus = cpus;
        request.Memory = memory;
        request.DiskSize = diskSize;
        request.DiskMode = diskMode;
        request.PrevLang = selection.Kind is VmCreateSourceKind.ImportDisk or VmCreateSourceKind.Ipsw
            ? null
            : prevLang;
        request.NetworkEnabled = networkEnabled;
        return request;
    }
}
