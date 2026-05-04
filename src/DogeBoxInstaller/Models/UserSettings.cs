using System.Text.Json.Serialization;

namespace DogeBoxInstaller.Models;

public sealed class UserSettings
{
    [JsonPropertyName("installRoot")]
    public string InstallRoot { get; set; } = "";

    [JsonPropertyName("lastTag")]
    public string? LastTag { get; set; }

    [JsonPropertyName("lastAsset")]
    public string? LastAsset { get; set; }

    [JsonPropertyName("includePrereleases")]
    public bool IncludePrereleases { get; set; } = true;

    [JsonPropertyName("lastKnownLatestTag")]
    public string? LastKnownLatestTag { get; set; }

    /// <summary>When true, an existing VirtualBox VM with the same derived name is removed and recreated.</summary>
    [JsonPropertyName("overwriteExistingVm")]
    public bool OverwriteExistingVm { get; set; }

    /// <summary>First virtual disk in GB (SATA port 0, guest sda) for the DogeBox OS install.</summary>
    [JsonPropertyName("vmSystemDiskGb")]
    public int VmSystemDiskGb { get; set; } = 20;

    /// <summary>Second (data) virtual disk size in GB (guest sdb). Default leaves room for Dogecoin Core and other data.</summary>
    [JsonPropertyName("vmDataDiskGb")]
    public int VmDataDiskGb { get; set; } = 200;
}
