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

    /// <summary>Why a target was refused. An unpinned one names the key to pin once it is checked.</summary>
    public static string Refusal(string? pinned, string offered) =>
        Normalize(pinned).Length == 0
            ? $"not pinned, set hostKeySha256 (offered SHA256:{Normalize(offered)})"
            : $"host key does not match its pin (offered SHA256:{Normalize(offered)})";

    public static string Normalize(string? fingerprint)
    {
        var value = (fingerprint ?? "").Trim();
        if (value.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
            value = value[7..];
        return value.TrimEnd('=');
    }
}
