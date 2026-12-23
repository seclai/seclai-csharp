using System.Text.Json.Serialization;

namespace Seclai.Models;

// The body of SetAgentVersionTagAsync, whose caller passes the version ID directly.
internal sealed class SetAgentVersionTagRequest
{
    [JsonPropertyName("version_id")]
    public string VersionId { get; set; } = string.Empty;
}
