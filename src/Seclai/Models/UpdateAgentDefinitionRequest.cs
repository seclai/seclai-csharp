using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seclai.Models;

public sealed class UpdateAgentDefinitionRequest
{
    [JsonPropertyName("definition")]
    public Dictionary<string, JsonElement>? Definition { get; set; }

    /// <summary>The <see cref="AgentDefinitionResponse.LatestChangeId"/> from the last read, for optimistic locking. The API answers 409 when a newer version was saved since, including one that changed only a trigger's settings.</summary>
    [JsonPropertyName("expected_change_id")]
    public string? ExpectedChangeId { get; set; }

    /// <summary>
    /// When given, declared on the file-taking triggers in the version this save makes, so the steps may
    /// read its slots as <c>{{agent.attachments.&lt;slot&gt;}}</c>. Left null, the field is omitted and that
    /// version keeps its base version's slots.
    /// </summary>
    [JsonPropertyName("accepted_attachments")]
    public List<AcceptedAttachmentSlot>? AcceptedAttachments { get; set; }

    /// <summary>Whether the saved version becomes live at once. Null omits the field (server default true). False saves it as the latest version without changing what runs; it requires a plan with agent versioning.</summary>
    [JsonPropertyName("auto_promote")]
    public bool? AutoPromote { get; set; }
}
