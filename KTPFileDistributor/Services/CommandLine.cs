namespace KTPFileDistributor.Services;

/// <summary>
/// Decides whether the arguments ask for something this binary does. Only an empty command line
/// starts the service, so a typo or a probe can never start a second distributor.
/// </summary>
public static class CommandLine
{
    public const int UsageExit = 64;
    public const int AlreadyRunningExit = 75;

    public const string Usage = """
        Usage:
          KTPFileDistributor                              run the service (what the systemd unit does)
          KTPFileDistributor --resend <path or prefix> [--dry-run | --yes]
                                                          ask the running service to send files again;
                                                          --dry-run only lists them, --yes confirms a large one
          KTPFileDistributor --verify [--prefix <path or prefix>] [--server <name>] [--all]
                                                          report drift, read-only
          KTPFileDistributor --version | --help
        """;

    /// <returns>What is wrong with the arguments, or null when they are usable.</returns>
    public static string? Error(string[] args)
    {
        if (args.Length == 0 || (args.Length == 1 && args[0] is "--help" or "--version"))
            return null;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is not ("--resend" or "--verify" or "--prefix" or "--server" or "--all"
                or "--dry-run" or "--yes"))
                return $"Unknown argument '{arg}'.";
            if (!seen.Add(arg))
                return $"{arg} is given twice.";
            if (arg is not ("--resend" or "--prefix" or "--server"))
                continue;
            // An empty value, or a bare slash, would match the whole tree.
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)
                || args[i + 1].Trim().Trim('/', '\\').Length == 0)
                return $"{arg} needs a value.";
            i++;
        }

        if (seen.Contains("--resend"))
        {
            if (seen.Contains("--dry-run") && seen.Contains("--yes"))
                return "--dry-run and --yes contradict each other.";
            return seen.IsSubsetOf(new[] { "--resend", "--dry-run", "--yes" })
                ? null : "--resend takes only --dry-run or --yes.";
        }
        if (seen.Contains("--dry-run") || seen.Contains("--yes"))
            return "--dry-run and --yes only apply to --resend.";
        return seen.Contains("--verify") ? null : "--prefix, --server and --all only apply to --verify.";
    }
}
