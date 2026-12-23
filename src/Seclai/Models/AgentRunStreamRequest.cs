using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seclai.Models;

public sealed class AgentRunStreamRequest
{
    [JsonPropertyName("input")]
    public string? Input { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, JsonElement>? Metadata { get; set; }

    /// <summary>
    /// Receive <c>stream_reasoning</c> events carrying the model's reasoning while it thinks. They are sent
    /// only for a <c>prompt_call</c> step whose <c>run_result</c> enables <c>show_reasoning</c>, and never when a
    /// governance policy redacts that step. Null omits the field (server default false). It applies to
    /// <see cref="SeclaiClient.RunStreamingAgentAsync"/>. <c>RunStreamingAgentAndWaitAsync</c>
    /// reads only the <c>init</c>, <c>result</c>, <c>done</c>, <c>error</c> and <c>timeout</c> events and does not send this field, so reasoning events never
    /// count against its timeout.
    /// </summary>
    [JsonPropertyName("include_reasoning")]
    public bool? IncludeReasoning { get; set; }

    /// <summary>
    /// Receive <c>stream_commentary</c> events carrying the text a model on OpenAI's Responses API writes outside
    /// its final answer, with its <c>phase</c> and <c>message</c> number. They are sent only for a
    /// <c>prompt_call</c> step whose <c>run_result</c> enables <c>show_commentary</c>, and never when a governance
    /// policy redacts that step. Null omits the field (server default false). It applies to
    /// <see cref="SeclaiClient.RunStreamingAgentAsync"/>. <c>RunStreamingAgentAndWaitAsync</c>
    /// reads only the <c>init</c>, <c>result</c>, <c>done</c>, <c>error</c> and <c>timeout</c> events and does not send this field, so commentary events never
    /// count against its timeout.
    /// </summary>
    [JsonPropertyName("include_commentary")]
    public bool? IncludeCommentary { get; set; }

    /// <summary>ID of a previously uploaded file to use as the run input for a dynamic-input trigger. Mutually exclusive with <see cref="InputUploadIds"/>; may be combined with <see cref="Input"/>. Must fit the trigger's <c>accepted_attachments</c>, as on <see cref="AgentRunRequest.InputUploadId"/>.</summary>
    [JsonPropertyName("input_upload_id")]
    public string? InputUploadId { get; set; }

    /// <summary>IDs of several previously uploaded files, at most 20. See <see cref="AgentRunRequest.InputUploadIds"/>: the batch must fit the trigger's <c>accepted_attachments</c> (else HTTP 400) and may be combined with <see cref="Input"/>.</summary>
    [JsonPropertyName("input_upload_ids")]
    public List<string>? InputUploadIds { get; set; }

    /// <summary>Re-run reusing a prior run's uploaded input files, re-resolved server-side from that run (which must belong to this account and agent). A fresh upload batch takes precedence. Files the trigger's <c>accepted_attachments</c> no longer accepts are left out.</summary>
    [JsonPropertyName("replay_of_run_id")]
    public string? ReplayOfRunId { get; set; }

    /// <summary>A version of this agent to run instead of the live one: a version ID, a version tag (runs the version the tag is on when the run starts), <c>latest</c>, or <c>live</c> (the same as leaving it null). Anything but <c>live</c> requires a plan with agent versioning.</summary>
    [JsonPropertyName("version_id")]
    public string? VersionId { get; set; }
}
