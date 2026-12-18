using System.Text.Json.Serialization;

namespace CleanDrop.Models;

public class InstalledApp
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("publisher")]
    public string Publisher { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("installDate")]
    public string InstallDate { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = "Desktop"; // Desktop | Store

    [JsonPropertyName("installerType")]
    public string InstallerType { get; set; } = "Unknown"; // MSI | Inno | NSIS | Squirrel | WiX | InstallShield | Store | Custom

    [JsonPropertyName("silentSupported")]
    public bool SilentSupported { get; set; }

    [JsonPropertyName("installLocation")]
    public string InstallLocation { get; set; } = string.Empty;

    [JsonPropertyName("uninstallString")]
    public string UninstallString { get; set; } = string.Empty;

    [JsonPropertyName("quietUninstallString")]
    public string QuietUninstallString { get; set; } = string.Empty;

    [JsonPropertyName("displayIcon")]
    public string DisplayIcon { get; set; } = string.Empty;

    [JsonPropertyName("registryKeyPath")]
    public string RegistryKeyPath { get; set; } = string.Empty;

    [JsonPropertyName("packageFullName")]
    public string PackageFullName { get; set; } = string.Empty;

    [JsonPropertyName("iconDataUrl")]
    public string? IconDataUrl { get; set; }

    [JsonIgnore]
    public bool InstallLocationInferred { get; set; }
}
