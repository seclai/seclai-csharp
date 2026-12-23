using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>Replaces the input attachments a trigger accepts.</summary>
public sealed class SetAcceptedAttachmentsRequest
{
    /// <summary>
    /// The input attachments the trigger accepts. <c>null</c> is sent as-is and accepts any files
    /// (one attachment named <c>files</c>). Only <c>dynamic_input</c> and <c>email_received</c>
    /// triggers take files.
    /// </summary>
    [JsonPropertyName("accepted_attachments")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public List<AcceptedAttachmentSlot>? AcceptedAttachments { get; set; }

    /// <summary>Whether the saved version becomes live at once. Null omits the field (server default true). False saves it as the latest version without changing what runs; it requires a plan with agent versioning and an <see cref="ExpectedChangeId"/>.</summary>
    [JsonPropertyName("auto_promote")]
    public bool? AutoPromote { get; set; }

    /// <summary>The latest version this change is based on, for optimistic locking. Left null, the change is made to the live version and made live.</summary>
    [JsonPropertyName("expected_change_id")]
    public string? ExpectedChangeId { get; set; }
}
