namespace KTPFileDistributor.Services;

public enum HostKeyDecision
{
    Match,
    Mismatch,
    Unpinned,
    UnpinnedRefused
}

/// <summary>
/// Compares an offered SSH host key against a target's pinned SHA256 fingerprint.
/// </summary>
public static class HostKeyPolicy
{
    public static HostKeyDecision Decide(string? pinned, string offered, bool requirePinned)
    {
        var expected = Normalize(pinned);
        if (expected.Length == 0)
            return requirePinned ? HostKeyDecision.UnpinnedRefused : HostKeyDecision.Unpinned;

        // Base64 is case-sensitive, so this is an ordinal compare.
        return string.Equals(expected, Normalize(offered), StringComparison.Ordinal)
            ? HostKeyDecision.Match
            : HostKeyDecision.Mismatch;
    }

    public static string Normalize(string? fingerprint)
    {
        var value = (fingerprint ?? "").Trim();
        if (value.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
            value = value[7..];
        return value.TrimEnd('=');
    }
}
