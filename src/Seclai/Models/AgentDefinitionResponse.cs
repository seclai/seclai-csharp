using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seclai.Models;

public sealed class AgentDefinitionResponse
{
    /// <summary>The version returned. To update the definition, pass <see cref="LatestChangeId"/> as <see cref="UpdateAgentDefinitionRequest.ExpectedChangeId"/>; the two are the same unless a version was named.</summary>
    [JsonPropertyName("change_id")]
    public string? ChangeId { get; set; }

    /// <summary>The newest version: the one an update is based on.</summary>
    [JsonPropertyName("latest_change_id")]
    public string? LatestChangeId { get; set; }

    /// <summary>The version that runs when a caller names none.</summary>
    [JsonPropertyName("live_change_id")]
    public string? LiveChangeId { get; set; }

    /// <summary>The settings this version runs with: its trigger input, metadata, declared keys and attachments, Slack form and reply settings, and model upgrade settings.</summary>
    [JsonPropertyName("run_settings")]
    public RunSettingsResponse? RunSettings { get; set; }

    [JsonPropertyName("definition")]
    public Dictionary<string, JsonElement>? Definition { get; set; }

    [JsonPropertyName("schema_version")]
    public string? SchemaVersion { get; set; }

    [JsonPropertyName("warnings")]
    public List<Dictionary<string, string>>? Warnings { get; set; }
}
