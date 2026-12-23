using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>A version tag name used on one of the account's agents.</summary>
public sealed class VersionTagNameResponse
{
    /// <summary>The tag name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}
