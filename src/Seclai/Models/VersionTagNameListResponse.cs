using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Seclai.Models;

/// <summary>A page of the version tag names used on the account's agents, by name.</summary>
public sealed class VersionTagNameListResponse
{
    /// <summary>Tag names, by name.</summary>
    [JsonPropertyName("data")]
    public List<VersionTagNameResponse> Data { get; set; } = new();

    /// <summary>Paging metadata.</summary>
    [JsonPropertyName("pagination")]
    public PaginationResponse Pagination { get; set; } = new();
}
