using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>The result of <see cref="SeclaiClient.PromoteAgentVersionAsync"/>.</summary>
public sealed class AgentVersionPromoteResponse
{
    /// <summary>The newest version.</summary>
    [JsonPropertyName("latest_version_id")]
    public string? LatestVersionId { get; set; }

    /// <summary>The version now live.</summary>
    [JsonPropertyName("live_version_id")]
    public string LiveVersionId { get; set; } = string.Empty;

    /// <summary>What the promoted version leaves uncovered or broken, for example governance or evaluation criteria scoped to a step it lacks, deleted resources it references, or an agent calling it whose mapping no longer fits.</summary>
    [JsonPropertyName("warnings")]
    public List<Dictionary<string, JsonElement>> Warnings { get; set; } = new();
}
