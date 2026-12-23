using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>A saved version of an agent.</summary>
public sealed class AgentVersionResponse
{
    /// <summary>Version ID. Pass it as <c>VersionId</c> to run, read or filter by it.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Whether this is the newest version.</summary>
    [JsonPropertyName("is_latest")]
    public bool IsLatest { get; set; }

    /// <summary>Whether this version runs when none is named.</summary>
    [JsonPropertyName("is_live")]
    public bool IsLive { get; set; }

    /// <summary>The version this one was saved from.</summary>
    [JsonPropertyName("parent_id")]
    public string? ParentId { get; set; }

    /// <summary>When this version was saved (ISO 8601).</summary>
    [JsonPropertyName("saved_at")]
    public string SavedAt { get; set; } = string.Empty;

    /// <summary>The name of the person who saved it, or their email when they have no name; null when they are no longer in the agent's account.</summary>
    [JsonPropertyName("saved_by_name")]
    public string? SavedByName { get; set; }

    /// <summary>The system writer that saved it instead of a person: <c>auto_rollback</c>.</summary>
    [JsonPropertyName("saved_by_system")]
    public string? SavedBySystem { get; set; }

    /// <summary>The person who saved this version, if a person did.</summary>
    [JsonPropertyName("saved_by_user_id")]
    public string? SavedByUserId { get; set; }

    /// <summary>The version tags on this version, by name.</summary>
    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = new();
}
