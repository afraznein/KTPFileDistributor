using System.Text.Json;
using KTPFileDistributor.Config;

namespace KTPFileDistributor.Services;

/// <summary>
/// `--resend &lt;path or prefix&gt;`: asks the running service to send matching files again whether
/// or not the targets already hold them. The request is a file in the state directory, so the
/// send goes through the service's own batch gate, filters, held deletes and host-key pins.
/// </summary>
public static class ResendCommand
{
    public sealed class Request
    {
        public string Prefix { get; set; } = string.Empty;
        public DateTime RequestedAtUtc { get; set; }
    }

    internal const string FilePrefix = "resend-request-";

    /// <returns>Null without `--resend`; an empty string when the flag has no value.</returns>
    public static string? Parse(string[] args)
    {
        var i = Array.IndexOf(args, "--resend");
        if (i < 0)
            return null;
        return i + 1 < args.Length ? args[i + 1] : string.Empty;
    }

    public static string Normalize(string prefix) => prefix.Replace('\\', '/').Trim().TrimStart('/');

    /// <returns>0 queued, 1 refused or nothing matched.</returns>
    public static int Run(string prefix, AppSettings settings, string stateDirectory, TextWriter output, DateTime nowUtc)
    {
        prefix = Normalize(prefix);
        if (prefix.Length == 0)
        {
            output.WriteLine("Refused: name a path or a prefix such as maps/. A resend of the whole tree is not offered.");
            return 1;
        }

        if (!Directory.Exists(settings.WatchDirectory))
        {
            output.WriteLine($"Watch directory {settings.WatchDirectory} does not exist.");
            return 1;
        }

        var files = VerifyCommand.LocalFiles(settings, prefix);
        if (files.Count == 0)
        {
            output.WriteLine($"No watched file under {settings.WatchDirectory} starts with '{prefix}'. Nothing queued.");
            return 1;
        }

        var file = Write(stateDirectory, prefix, nowUtc);
        output.WriteLine($"Queued a resend of {files.Count} file(s) starting with '{prefix}':");
        foreach (var f in files.Take(50))
            output.WriteLine($"  {f}");
        if (files.Count > 50)
            output.WriteLine($"  ... (+{files.Count - 50} more)");
        output.WriteLine($"Request: {file}");
        output.WriteLine("The running service sends them within about 30 s, to every target that accepts each path.");
        return 0;
    }

    public static string Write(string stateDirectory, string prefix, DateTime nowUtc)
    {
        Directory.CreateDirectory(stateDirectory);
        var path = Path.Combine(stateDirectory, $"{FilePrefix}{nowUtc:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.json");
        // Often written by root; the service drops a request it cannot read.
        StateFiles.Save(path, new Request { Prefix = Normalize(prefix), RequestedAtUtc = nowUtc }, readableByAll: true);
        return path;
    }

    /// <summary>Pending request files, oldest first.</summary>
    public static List<string> Pending(string stateDirectory)
    {
        if (!Directory.Exists(stateDirectory))
            return new List<string>();
        return Directory.EnumerateFiles(stateDirectory, FilePrefix + "*")
            .Where(p => p.EndsWith(".json", StringComparison.Ordinal))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
    }

    public static Request? Read(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<Request>(File.ReadAllText(file), StateFiles.Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
