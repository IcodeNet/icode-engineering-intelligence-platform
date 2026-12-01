namespace ReviewHost.Contracts;

/// <summary>Values of <see cref="Finding.Status"/>.</summary>
public static class FindingStatus
{
    /// <summary>The fingerprint is not in the baseline, or no baseline was supplied.</summary>
    public const string New = "new";

    /// <summary>The fingerprint is in the baseline.</summary>
    public const string Existing = "existing";
}
