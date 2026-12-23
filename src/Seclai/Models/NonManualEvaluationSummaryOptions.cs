namespace Seclai.Models;

/// <summary>Scope and period for <see cref="SeclaiClient.GetNonManualEvaluationSummaryAsync(NonManualEvaluationSummaryOptions, System.Threading.CancellationToken)"/>.</summary>
/// <remarks>A struct rather than a class so that a bare <c>null</c> argument cannot convert to it and binds to the method's original overload.</remarks>
public struct NonManualEvaluationSummaryOptions
{
    /// <summary>Scope the summary to a single agent. Leave null for account-wide.</summary>
    public string? AgentId { get; set; }

    /// <summary>Days back to cover, ending today (server default 30). Ignored when <see cref="StartDate"/> is set.</summary>
    public int? Days { get; set; }

    /// <summary>Start of the period, as an ISO 8601 date. Overrides <see cref="Days"/>; without <see cref="EndDate"/> the period runs to today. From API version <c>2026-12-04</c> a start after the end, or after today (UTC) without <see cref="EndDate"/>, is refused with a 400; older versions return an all-zero summary.</summary>
    public string? StartDate { get; set; }

    /// <summary>End of the period, as an ISO 8601 date. Ignored unless <see cref="StartDate"/> is also set.</summary>
    public string? EndDate { get; set; }
}
