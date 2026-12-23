using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>Where a version tag is after <see cref="SeclaiClient.SetAgentVersionTagAsync"/> or <see cref="SeclaiClient.RemoveAgentVersionTagAsync"/>.</summary>
public sealed class AgentVersionTagResponse
{
    /// <summary>The version the tag was on before; null when it was just added. Equal to <see cref="VersionId"/> when the tag was already there, which changes nothing.</summary>
    [JsonPropertyName("previous_version_id")]
    public string? PreviousVersionId { get; set; }

    /// <summary>The tag, lowercased.</summary>
    [JsonPropertyName("tag")]
    public string Tag { get; set; } = string.Empty;

    /// <summary>The version the tag is on now; null after a removal.</summary>
    [JsonPropertyName("version_id")]
    public string? VersionId { get; set; }

    /// <summary>What runs by the tag would find broken: governance or evaluation criteria scoped to a step the version lacks, deleted resources it references, and agents whose <c>call_agent</c> steps name the tag.</summary>
    [JsonPropertyName("warnings")]
    public List<Dictionary<string, JsonElement>> Warnings { get; set; } = new();
}
