using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>A page of the moves of an agent's live version and version tags, newest first.</summary>
public sealed class AgentVersionLedgerResponse
{
    /// <summary>Moves, newest first.</summary>
    [JsonPropertyName("data")]
    public List<AgentVersionLedgerEntryResponse> Data { get; set; } = new();

    /// <summary>Paging metadata.</summary>
    [JsonPropertyName("pagination")]
    public PaginationResponse Pagination { get; set; } = new();
}
