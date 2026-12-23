using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>The settings an agent version runs with.</summary>
public sealed class RunSettingsResponse
{
    /// <summary>The input attachments the version accepts.</summary>
    [JsonPropertyName("accepted_attachments")]
    public List<Dictionary<string, JsonElement>>? AcceptedAttachments { get; set; }

    /// <summary>Whether a run may start with no input.</summary>
    [JsonPropertyName("allow_empty_input")]
    public bool AllowEmptyInput { get; set; }

    /// <summary>The input a run uses when it is given none.</summary>
    [JsonPropertyName("default_input")]
    public string? DefaultInput { get; set; }

    [JsonPropertyName("email_skips_parser_named_files")]
    public bool EmailSkipsParserNamedFiles { get; set; }

    /// <summary>A <c>template_input</c> trigger's input template.</summary>
    [JsonPropertyName("input")]
    public string? Input { get; set; }

    [JsonPropertyName("input_content_type")]
    public string? InputContentType { get; set; }

    /// <summary>Static metadata every run of the version carries.</summary>
    [JsonPropertyName("metadata")]
    public Dictionary<string, JsonElement>? Metadata { get; set; }

    /// <summary>The run metadata keys the version declares.</summary>
    [JsonPropertyName("metadata_keys")]
    public List<Dictionary<string, JsonElement>>? MetadataKeys { get; set; }

    /// <summary>Whether automatic rollback is enabled for upgraded models.</summary>
    [JsonPropertyName("prompt_model_auto_rollback_enabled")]
    public bool PromptModelAutoRollbackEnabled { get; set; }

    /// <summary>Failure signals that trigger rollback.</summary>
    [JsonPropertyName("prompt_model_auto_rollback_triggers")]
    public List<string>? PromptModelAutoRollbackTriggers { get; set; }

    /// <summary>Auto-upgrade strategy for the version's prompt models.</summary>
    [JsonPropertyName("prompt_model_auto_upgrade_strategy")]
    public string PromptModelAutoUpgradeStrategy { get; set; } = "none";

    /// <summary>The form a person fills in before a Slack run.</summary>
    [JsonPropertyName("slack_form")]
    public List<Dictionary<string, JsonElement>>? SlackForm { get; set; }

    /// <summary>Whether a Slack run's metadata carries the invoking person's email.</summary>
    [JsonPropertyName("slack_include_invoker_email")]
    public bool SlackIncludeInvokerEmail { get; set; }

    /// <summary>Whether a Slack run that fails after its answer was posted adds a note in the thread.</summary>
    [JsonPropertyName("slack_notify_failure_after_answer")]
    public bool SlackNotifyFailureAfterAnswer { get; set; }

    /// <summary>Where a Slack run replies: <c>channel</c> or <c>private</c>.</summary>
    [JsonPropertyName("slack_visibility")]
    public string SlackVisibility { get; set; } = "channel";
}
