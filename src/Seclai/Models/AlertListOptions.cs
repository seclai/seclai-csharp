using System;

namespace Seclai.Models;

/// <summary>Filters and paging for <see cref="SeclaiClient.ListAlertsAsync(AlertListOptions, System.Threading.CancellationToken)"/>.</summary>
/// <remarks>A struct rather than a class so that a bare <c>null</c> argument cannot convert to it and binds to the method's original overload.</remarks>
public struct AlertListOptions
{
    /// <summary>1-indexed page number.</summary>
    public int? Page { get; set; }

    /// <summary>Items per page (server default 20).</summary>
    public int? Limit { get; set; }

    /// <summary>Only alerts in this status.</summary>
    public string? Status { get; set; }

    /// <summary>Only alerts for this agent.</summary>
    public string? AgentId { get; set; }

    /// <summary>Only alerts for this source connection.</summary>
    public string? SourceConnectionId { get; set; }

    /// <summary>Only alerts from this time on.</summary>
    public DateTimeOffset? TimeFrom { get; set; }

    /// <summary>Only alerts up to this time.</summary>
    public DateTimeOffset? TimeTo { get; set; }

    /// <summary>
    /// Only alerts about one run that started on this agent version, and consecutive-failure, error-rate and run-burst
    /// alerts that count only its runs. Some of the latter were not emailed and are left out of the unfiltered list.
    /// A version ID, not a tag.
    /// </summary>
    public string? VersionId { get; set; }
}
