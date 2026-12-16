using System.Text.RegularExpressions;

namespace MakeSpace.Core;

/// <summary>
/// The parts of <c>Dism /English /Online /Cleanup-Image /AnalyzeComponentStore</c> output that decide
/// whether the slow <c>/StartComponentCleanup</c> is worth running at all.
/// Every field is null when the report did not contain it, so callers can fall back to cleaning.
/// </summary>
public readonly record struct ComponentStoreAnalysis(bool? CleanupRecommended, int? ReclaimablePackages, string? LastCleanup)
{
    private static readonly Regex Recommended =
        new(@"Component Store Cleanup Recommended\s*:\s*(Yes|No)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Reclaimable =
        new(@"Number of Reclaimable Packages\s*:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LastCleanupDate =
        new(@"Date of Last Cleanup\s*:\s*(\S.*?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    public static ComponentStoreAnalysis Parse(string? report)
    {
        if (string.IsNullOrWhiteSpace(report)) return default;

        bool? recommended = Recommended.Match(report) is { Success: true } r
            ? r.Groups[1].Value.Equals("Yes", StringComparison.OrdinalIgnoreCase)
            : null;
        int? reclaimable = Reclaimable.Match(report) is { Success: true } n && int.TryParse(n.Groups[1].Value, out int count)
            ? count
            : null;
        string? last = LastCleanupDate.Match(report) is { Success: true } d ? d.Groups[1].Value : null;

        return new ComponentStoreAnalysis(recommended, reclaimable, last);
    }
}
