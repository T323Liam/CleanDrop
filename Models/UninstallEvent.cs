using System.Text.Json.Serialization;

namespace CleanDrop.Models;

public class UninstallProgressEvent
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "uninstall.progress";

    [JsonPropertyName("appId")]
    public string AppId { get; set; } = string.Empty;

    [JsonPropertyName("appName")]
    public string AppName { get; set; } = string.Empty;

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "queued"; // queued | closing | uninstalling | scanning | cleaning | completed | needs_manual | failed

    [JsonPropertyName("progress")]
    public int Progress { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("freedBytes")]
    public long FreedBytes { get; set; }

    [JsonPropertyName("leftoverCount")]
    public int LeftoverCount { get; set; }

    [JsonPropertyName("snapshotId")]
    public string? SnapshotId { get; set; }
}
