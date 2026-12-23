using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>How a version went live.</summary>
public sealed class AgentVersionPromotionResponse
{
    /// <summary>The API key that made it live, if any.</summary>
    [JsonPropertyName("api_key_id")]
    public string? ApiKeyId { get; set; }

    /// <summary>The version live before.</summary>
    [JsonPropertyName("from_version_id")]
    public string? FromVersionId { get; set; }

    /// <summary>When it went live (ISO 8601).</summary>
    [JsonPropertyName("promoted_at")]
    public string PromotedAt { get; set; } = string.Empty;

    /// <summary>What made it live: <c>user</c>, <c>auto_promote</c> (a save), <c>auto_rollback</c> or <c>entitlement_loss</c>.</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    /// <summary>The version made live.</summary>
    [JsonPropertyName("to_version_id")]
    public string ToVersionId { get; set; } = string.Empty;

    /// <summary>The person who made it live, if any.</summary>
    [JsonPropertyName("user_id")]
    public string? UserId { get; set; }

    /// <summary>What this version left uncovered or broken when it was made live; empty for a save.</summary>
    [JsonPropertyName("warnings")]
    public List<Dictionary<string, JsonElement>> Warnings { get; set; } = new();
}
