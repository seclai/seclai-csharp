using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>A page of an agent's versions, newest first.</summary>
public sealed class AgentVersionListResponse
{
    /// <summary>Versions, newest first.</summary>
    [JsonPropertyName("data")]
    public List<AgentVersionResponse> Data { get; set; } = new();

    /// <summary>How the live version went live.</summary>
    [JsonPropertyName("live_promotion")]
    public AgentVersionPromotionResponse? LivePromotion { get; set; }

    /// <summary>Paging metadata.</summary>
    [JsonPropertyName("pagination")]
    public PaginationResponse Pagination { get; set; } = new();
}
