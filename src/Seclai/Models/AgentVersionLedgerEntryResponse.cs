using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>One move of an agent's live version or of a version tag.</summary>
public sealed class AgentVersionLedgerEntryResponse
{
    /// <summary>The API key that moved it, if any.</summary>
    [JsonPropertyName("api_key_id")]
    public string? ApiKeyId { get; set; }

    /// <summary>The version it moved from; null when a tag was put on.</summary>
    [JsonPropertyName("from_version_id")]
    public string? FromVersionId { get; set; }

    /// <summary>Record ID.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>When it moved (ISO 8601).</summary>
    [JsonPropertyName("moved_at")]
    public string MovedAt { get; set; } = string.Empty;

    /// <summary>What moved it: <c>user</c> (a person or API key), or for live also <c>auto_promote</c>, <c>auto_rollback</c> or <c>entitlement_loss</c>.</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    /// <summary>The tag that moved; null when live moved (a promotion).</summary>
    [JsonPropertyName("tag")]
    public string? Tag { get; set; }

    /// <summary>The version it moved to; null when a tag was removed.</summary>
    [JsonPropertyName("to_version_id")]
    public string? ToVersionId { get; set; }

    /// <summary>The person who moved it, if any.</summary>
    [JsonPropertyName("user_id")]
    public string? UserId { get; set; }

    /// <summary>That person's name, or their email when they have no name; null when no person moved it or they are no longer in the agent's account.</summary>
    [JsonPropertyName("user_name")]
    public string? UserName { get; set; }

    /// <summary>What the move left uncovered or broken, as shown when it was made.</summary>
    [JsonPropertyName("warnings")]
    public List<Dictionary<string, JsonElement>> Warnings { get; set; } = new();
}
