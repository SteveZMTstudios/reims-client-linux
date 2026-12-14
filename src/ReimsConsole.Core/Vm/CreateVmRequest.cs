namespace ReimsConsole.Core.Vm;

public enum VmCreateSourceKind
{
    OfflineInstaller,
    OnlineInstaller,
    LocalInstaller,
    ImportDisk,
}

/// <summary>
/// Input to <see cref="CreateVmPlan"/>. <see cref="MacOsVersion"/> is the
/// CLI-driven download path (<c>--macos</c>, plus <c>--offline</c> for an
/// offline release); the desktop wizard downloads with reims-util first and
/// passes the resulting file in <see cref="InstallerPath"/>.
/// </summary>
public sealed class CreateVmRequest
{
    public string Name { get; set; } = string.Empty;
    public int Cpus { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 16);
    public string Memory { get; set; } = "8G";
    public string DiskSize { get; set; } = "128G";
    public VmCreateSourceKind SourceKind { get; set; } = VmCreateSourceKind.OfflineInstaller;
    public string? InstallerPath { get; set; }
    public string? MacOsVersion { get; set; }
    public string? DiskPath { get; set; }
    public string DiskMode { get; set; } = "copy";
    public string? OpenCorePath { get; set; }
    public string? PrevLang { get; set; }
    /// <summary>Defaults to reims-ctl's own default: networking on.</summary>
    public bool NetworkEnabled { get; set; } = true;
    public string? Resolution { get; set; }

    public CreateVmRequest Clone() => (CreateVmRequest)MemberwiseClone();
}
