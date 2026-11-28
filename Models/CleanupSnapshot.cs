using System.Text.Json.Serialization;

namespace CleanDrop.Models;

public class CleanupSnapshot
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    [JsonPropertyName("appName")]
    public string AppName { get; set; } = string.Empty;

    [JsonPropertyName("publisher")]
    public string Publisher { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonPropertyName("freedBytes")]
    public long FreedBytes { get; set; }

    [JsonPropertyName("recycledPaths")]
    public List<string> RecycledPaths { get; set; } = new();

    [JsonPropertyName("registryBackupFiles")]
    public List<string> RegistryBackupFiles { get; set; } = new();

    [JsonPropertyName("registryKeysRemoved")]
    public List<string> RegistryKeysRemoved { get; set; } = new();

    [JsonPropertyName("restored")]
    public bool Restored { get; set; }
}
