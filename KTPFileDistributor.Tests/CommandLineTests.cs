using System.Diagnostics;
using KTPFileDistributor.Services;
using Xunit;

namespace KTPFileDistributor.Tests;

/// <summary>
/// Runs the built program. Every run gets a private watch and state directory, no servers.json and
/// no relay, so a run that wrongly starts the service watches an empty folder until it is killed.
/// </summary>
public class CommandLineTests
{
    private sealed record Outcome(int? Exit, string Output);

    private static ProcessStartInfo Command(TempTree tree, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = tree.Root };
        info.ArgumentList.Add(typeof(VerifyCommand).Assembly.Location);
        foreach (var a in args)
            info.ArgumentList.Add(a);
        info.Environment["AppSettings__WatchDirectory"] = tree.Watch;
        info.Environment["AppSettings__StateDirectory"] = Path.Combine(tree.Root, "state");
        info.Environment["Discord__Enabled"] = "false";
        return info;
    }

    /// <returns>A null exit code when the program was still running after the wait.</returns>
    private static async Task<Outcome> Run(ProcessStartInfo info, int seconds = 20)
    {
        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        int? exit = null;
        try
        {
            await p.WaitForExitAsync(limit.Token);
            exit = p.ExitCode;
        }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            await p.WaitForExitAsync();
        }
        return new Outcome(exit, await output + await error);
    }

    [Theory]
    [InlineData("--verfiy", "--all")]
    [InlineData("--re-send", "maps/")]
    [InlineData("-verify")]
    [InlineData("status")]
    [InlineData("--verify", "--prefix")]
    public async Task AnArgumentItDoesNotKnowPrintsUsageAndStartsNothing(params string[] args)
    {
        using var tree = new TempTree();

        var run = await Run(Command(tree, args));

        Assert.Equal(CommandLine.UsageExit, run.Exit);
        Assert.Contains("Usage:", run.Output);
        Assert.False(Directory.Exists(Path.Combine(tree.Root, "state")));
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("--help")]
    public async Task AProbeAnswersAndStartsNothing(string arg)
    {
        using var tree = new TempTree();

        var run = await Run(Command(tree, arg));

        Assert.Equal(0, run.Exit);
        Assert.NotEmpty(run.Output.Trim());
        Assert.False(Directory.Exists(Path.Combine(tree.Root, "state")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(true, "--resend", "maps/")]
    [InlineData(true, "--verify", "--prefix", "maps/", "--server", "KTP - Atlanta 1")]
    [InlineData(true, "--verify", "--all")]
    [InlineData(true, "--all", "--verify")]
    [InlineData(false, "--resend")]
    [InlineData(false, "--resend", "--verify")]
    [InlineData(false, "--resend", "maps/", "sound/")]
    [InlineData(false, "--resend", "maps/", "--verify")]
    [InlineData(false, "--verify", "--verify")]
    [InlineData(false, "--prefix", "maps/")]
    [InlineData(false, "--help", "--verify")]
    [InlineData(false, "")]
    public void OnlyTheDocumentedFormsAreAccepted(bool accepted, params string[] args) =>
        Assert.Equal(accepted, CommandLine.Error(args) == null);

    // The unit is what production runs: an argument added there must stay one the program accepts.
    [Fact]
    public void TheUnitsOwnCommandLineStartsTheService()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "install.sh")))
            root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar))!;
        var exec = File.ReadLines(Path.Combine(root, "KTPFileDistributor", "ktp-file-distributor.service"))
            .Single(l => l.StartsWith("ExecStart="))["ExecStart=".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);

        Assert.Empty(exec[1..]);
        Assert.Null(CommandLine.Error(exec[1..]));
    }

    [Fact]
    public async Task ASecondServiceRefusesToStartAndTheFirstKeepsRunning()
    {
        using var tree = new TempTree();
        using var first = Process.Start(Command(tree))!;
        var firstOutput = first.StandardOutput.ReadToEndAsync();
        _ = first.StandardError.ReadToEndAsync();
        try
        {
            var state = Path.Combine(tree.Root, "state");
            for (var i = 0; i < 200 && !Directory.Exists(state); i++)
                await Task.Delay(100);
            await Task.Delay(2000);

            var second = await Run(Command(tree));

            Assert.Equal(CommandLine.AlreadyRunningExit, second.Exit);
            Assert.Contains("another distributor is running", second.Output);
            Assert.False(first.HasExited);
        }
        finally
        {
            first.Kill(entireProcessTree: true);
            await first.WaitForExitAsync();
            await firstOutput;
        }

        // A killed service leaves the file but not the lock.
        using var after = InstanceLock.TryAcquire(Path.Combine(tree.Root, "state"), out _);
        Assert.NotNull(after);
    }

    [Theory]
    [InlineData("--resend", "maps/")]
    [InlineData("--verify", "--prefix", "maps/")]
    public async Task ACommandLeavesTheServicesStateFilesAlone(params string[] args)
    {
        using var tree = new TempTree();
        tree.Write("maps/a.bsp", "x");
        var state = Path.Combine(tree.Root, "state");
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, "delete-holds.json"), "{torn");

        await Run(Command(tree, args));

        Assert.Equal("{torn", File.ReadAllText(Path.Combine(state, "delete-holds.json")));
        Assert.Empty(Directory.GetFiles(state, "*.unreadable-*"));
    }

    [Fact]
    public async Task AResendQueuedUnderATightUmaskIsReadableByTheService()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var tree = new TempTree();
        tree.Write("maps/a.bsp", "x");
        var command = Command(tree, "--resend", "maps/");
        var quoted = string.Join(" ", command.ArgumentList.Select(a => $"'{a}'"));
        command.ArgumentList.Clear();
        command.FileName = "sh";
        command.ArgumentList.Add("-c");
        command.ArgumentList.Add($"umask 077; exec dotnet {quoted}");

        Assert.Equal(0, (await Run(command)).Exit);

        var request = Assert.Single(ResendCommand.Pending(Path.Combine(tree.Root, "state")));
        Assert.True(File.GetUnixFileMode(request).HasFlag(UnixFileMode.OtherRead));
    }
}
