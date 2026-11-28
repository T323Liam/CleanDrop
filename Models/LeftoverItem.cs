using System.Text.Json.Serialization;

namespace CleanDrop.Models;

public class LeftoverItem
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "File"; // File | Directory | Registry

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }
}
