namespace Seclai;

/// <summary>
/// Dated API versions known to this release, for use with
/// <see cref="SeclaiClientOptions.ApiVersion"/>.
/// </summary>
/// <remarks>
/// The API adds versions without an SDK release, so the server's set can be larger
/// than this one — <see cref="SeclaiClient.GetApiVersionAsync"/> reports what it
/// supports. <see cref="Known"/> is nonetheless the client's allowlist: a version
/// absent from it is rejected at construction unless
/// <see cref="SeclaiClientOptions.AllowUnknownApiVersion"/> is set.
/// </remarks>
public static class SeclaiApiVersion
{
    /// <summary>The <c>2026-07-01</c> API version.</summary>
    public const string V2026_07_01 = "2026-07-01";

    /// <summary>The <c>2026-07-27</c> API version.</summary>
    public const string V2026_07_27 = "2026-07-27";

    /// <summary>The <c>2026-08-03</c> API version.</summary>
    public const string V2026_08_03 = "2026-08-03";

    /// <summary>The <c>2026-08-21</c> API version.</summary>
    public const string V2026_08_21 = "2026-08-21";

    /// <summary>The <c>2026-09-28</c> API version.</summary>
    public const string V2026_09_28 = "2026-09-28";

    /// <summary>The <c>2026-09-30</c> API version.</summary>
    public const string V2026_09_30 = "2026-09-30";

    /// <summary>The <c>2026-10-03</c> API version.</summary>
    public const string V2026_10_03 = "2026-10-03";

    /// <summary>The <c>2026-10-05</c> API version.</summary>
    public const string V2026_10_05 = "2026-10-05";

    /// <summary>The <c>2026-10-13</c> API version.</summary>
    public const string V2026_10_13 = "2026-10-13";

    /// <summary>The <c>2026-10-16</c> API version.</summary>
    public const string V2026_10_16 = "2026-10-16";

    /// <summary>The <c>2026-10-18</c> API version.</summary>
    public const string V2026_10_18 = "2026-10-18";

    /// <summary>The <c>2026-10-19</c> API version.</summary>
    public const string V2026_10_19 = "2026-10-19";

    /// <summary>The <c>2026-10-21</c> API version.</summary>
    public const string V2026_10_21 = "2026-10-21";

    /// <summary>The <c>2026-10-28</c> API version.</summary>
    public const string V2026_10_28 = "2026-10-28";

    /// <summary>The <c>2026-11-02</c> API version.</summary>
    public const string V2026_11_02 = "2026-11-02";

    /// <summary>The <c>2026-11-04</c> API version.</summary>
    public const string V2026_11_04 = "2026-11-04";

    /// <summary>The <c>2026-11-08</c> API version.</summary>
    public const string V2026_11_08 = "2026-11-08";

    /// <summary>The <c>2026-11-09</c> API version.</summary>
    public const string V2026_11_09 = "2026-11-09";

    /// <summary>The <c>2026-11-14</c> API version.</summary>
    public const string V2026_11_14 = "2026-11-14";

    /// <summary>The <c>2026-11-19</c> API version.</summary>
    public const string V2026_11_19 = "2026-11-19";

    /// <summary>The <c>2026-12-04</c> API version.</summary>
    public const string V2026_12_04 = "2026-12-04";

    /// <summary>The <c>2026-12-05</c> API version.</summary>
    public const string V2026_12_05 = "2026-12-05";

    /// <summary>Every version this release was built against, oldest first.</summary>
    public static readonly string[] Known =
    {
        V2026_07_01, V2026_07_27, V2026_08_03, V2026_08_21, V2026_09_28, V2026_09_30, V2026_10_03,
        V2026_10_05, V2026_10_13, V2026_10_16, V2026_10_18, V2026_10_19, V2026_10_21,
        V2026_10_28, V2026_11_02, V2026_11_04, V2026_11_08, V2026_11_09, V2026_11_14,
        V2026_11_19, V2026_12_04, V2026_12_05,
    };

    /// <summary>Baseline applied to an unpinned, header-less caller.</summary>
    public const string Default = V2026_07_01;

    /// <summary>Newest version known to this SDK release. May lag the server.</summary>
    public const string Latest = V2026_12_05;
}
