using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>The input attachments a trigger accepts, as stored.</summary>
public sealed class AcceptedAttachmentsResponse
{
    [JsonPropertyName("agent_id")]
    public string AgentId { get; set; } = string.Empty;

    [JsonPropertyName("trigger_id")]
    public string TriggerId { get; set; } = string.Empty;

    [JsonPropertyName("accepted_attachments")]
    public List<AcceptedAttachmentSlot> AcceptedAttachments { get; set; } = new();

    /// <summary>The version this request saved; null when it saved none.</summary>
    [JsonPropertyName("change_id")]
    public string? ChangeId { get; set; }

    /// <summary>The live version after this request.</summary>
    [JsonPropertyName("live_change_id")]
    public string? LiveChangeId { get; set; }

    /// <summary>Set when the save turned the latest version into an older one.</summary>
    [JsonPropertyName("version_warnings")]
    public List<string> VersionWarnings { get; set; } = new();
}
