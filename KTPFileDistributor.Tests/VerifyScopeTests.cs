using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KTPFileDistributor.Tests;

public class VerifyScopeTests
{
    // Nothing listens on port 1, so a target that is connected to fails fast and shows as ERROR.
    private static ServerConfig Unreachable(params string[] include) => new()
    {
        Name = "unreachable", Host = "127.0.0.1", Port = 1, Username = "nobody", Password = "unused", Enabled = true,
        IncludePatterns = include.ToList()
    };

    private static (int Exit, string Output) Run(TempTree tree, VerifyCommand.Options options, params ServerConfig[] servers)
    {
        var settings = new AppSettings
        {
            WatchDirectory = tree.Watch,
            WatchPatterns = new() { "*.bsp", "*.cfg" },
            StateDirectory = Path.Combine(tree.Root, "state"),
            ConnectionTimeoutSeconds = 2
        };
        var output = new StringWriter();
        var exit = VerifyCommand.Run(options, settings, servers.ToList(), NullLoggerFactory.Instance, output);
        return (exit, output.ToString());
    }

    [Fact]
    public void ParseReadsAll()
    {
        Assert.True(VerifyCommand.Parse(new[] { "--verify", "--all" })!.All);
        Assert.False(VerifyCommand.Parse(new[] { "--verify", "--prefix", "maps/" })!.All);
    }

    [Fact]
    public void AnUnscopedRunIsRefusedWithoutAll()
    {
        using var tree = new TempTree();
        tree.Write("maps/a.bsp", "x");

        var (exit, output) = Run(tree, new VerifyCommand.Options(null, null), Unreachable());

        Assert.Equal(1, exit);
        Assert.Contains("Refused", output);
        Assert.DoesNotContain("Verifying", output);
    }

    [Fact]
    public void AllRunsTheWholeTree()
    {
        using var tree = new TempTree();
        tree.Write("maps/a.bsp", "x");

        var (_, output) = Run(tree, new VerifyCommand.Options(null, null, All: true), Unreachable());

        Assert.Contains("Verifying 1 file(s)", output);
        Assert.Contains("ERROR\tunreachable", output);
    }

    [Fact]
    public void ARunDoesNotTouchTheServicesStateFiles()
    {
        using var tree = new TempTree();
        tree.Write("maps/a.bsp", "x");
        var state = Path.Combine(tree.Root, "state");
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, "retry-queue.json"), "{torn");

        Run(tree, new VerifyCommand.Options("maps/", null), Unreachable());

        Assert.Equal(new[] { Path.Combine(state, "retry-queue.json") }, Directory.GetFiles(state));
    }

    [Fact]
    public void APrefixThatMatchesNothingIsNotClean()
    {
        using var tree = new TempTree();
        tree.Write("maps/a.bsp", "x");

        var (exit, output) = Run(tree, new VerifyCommand.Options("Maps/", null), Unreachable());

        Assert.Equal(1, exit);
        Assert.Contains("Nothing to verify", output);
        Assert.DoesNotContain("ERROR", output);
    }

    [Fact]
    public void FilesNoTargetTakesAreNotClean()
    {
        using var tree = new TempTree();
        tree.Write("dodserver.cfg", "x");

        var (exit, output) = Run(tree, new VerifyCommand.Options("dodserver.cfg", null), Unreachable("*.bsp"));

        Assert.Equal(1, exit);
        Assert.Contains("0 checked", output);
        Assert.DoesNotContain("ERROR", output);
    }

    [Fact]
    public void SettingsComeFromTheInstallDirectoryNotTheCurrentOne()
    {
        using var tree = new TempTree();
        var install = Path.Combine(tree.Root, "install");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, "appsettings.json"),
            "{ \"AppSettings\": { \"WatchDirectory\": \"/home/dod/distribute\", \"WatchPatterns\": [ \"*.bsp\" ] } }");

        var settings = AppSettings.LoadFromInstallDirectory(install);

        Assert.NotEqual(install, Directory.GetCurrentDirectory());
        Assert.Equal("/home/dod/distribute", settings.WatchDirectory);
        Assert.Equal(new[] { "*.bsp" }, settings.WatchPatterns);
    }
}
