namespace Seclai.Models;

/// <summary>Filters and paging for <see cref="SeclaiClient.ListAgentRunsAsync(string, AgentRunListOptions, System.Threading.CancellationToken)"/>.</summary>
/// <remarks>A struct rather than a class so that a bare <c>null</c> argument cannot convert to it and binds to the method's original overload.</remarks>
public struct AgentRunListOptions
{
    /// <summary>1-indexed page number.</summary>
    public int? Page { get; set; }

    /// <summary>Items per page (server default 50).</summary>
    public int? Limit { get; set; }

    /// <summary>Only runs in this status: <c>pending</c>, <c>processing</c>, <c>queued</c>, <c>waiting_human</c>, <c>waiting_scheduled</c>, <c>completed</c>, <c>failed</c> or <c>cancelled</c> (reported from API version <c>2026-11-08</c>).</summary>
    public string? Status { get; set; }

    /// <summary>Only runs that started on this agent version. A version ID, not a tag.</summary>
    public string? VersionId { get; set; }
}
