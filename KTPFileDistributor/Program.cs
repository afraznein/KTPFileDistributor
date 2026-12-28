using System.Reflection;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Hosting.Systemd;
using Serilog;

// Before anything is built or logged: only an empty command line may start the service.
var usageError = CommandLine.Error(args);
if (usageError != null)
{
    Console.Error.WriteLine(usageError);
    Console.Error.WriteLine(CommandLine.Usage);
    return CommandLine.UsageExit;
}
if (args is ["--help"])
{
    Console.WriteLine(CommandLine.Usage);
    return 0;
}
if (args is ["--version"])
{
    Console.WriteLine(typeof(CommandLine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
    return 0;
}

// Configure Serilog early for startup logging
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateBootstrapLogger();

try
{
    var resend = ResendCommand.Parse(args);
    if (resend != null)
    {
        // The request must land in the state directory the running service reads.
        var resendSettings = AppSettings.LoadFromInstallDirectory(AppContext.BaseDirectory);
        var resendServers = ServerConfigLoader.Load(Path.Combine(AppContext.BaseDirectory, "servers.json"));
        return ResendCommand.Run(resend, resendSettings, resendServers, StateDirectory.Resolve(resendSettings), Console.Out,
            DateTime.UtcNow, dryRun: args.Contains("--dry-run"), confirmed: args.Contains("--yes"));
    }

    var verify = VerifyCommand.Parse(args);
    if (verify != null)
    {
        // Read-only drift check; runs beside the service and never starts the watcher.
        var verifySettings = AppSettings.LoadFromInstallDirectory(AppContext.BaseDirectory);
        var verifyServers = ServerConfigLoader.Load(Path.Combine(AppContext.BaseDirectory, "servers.json"));
        using var loggers = new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger);
        return VerifyCommand.Run(verify, verifySettings, verifyServers, loggers, Console.Out);
    }

    Log.Information("Starting KTP File Distributor...");

    // Taken before any state file is opened, and held until the process ends. Before the builder too:
    // that watches its content root, so a copy refused here must not have got that far.
    var lockSettings = AppSettings.LoadFromInstallDirectory(AppContext.BaseDirectory);
    using var instanceLock = InstanceLock.TryAcquire(StateDirectory.Resolve(lockSettings), out var lockRefused);
    if (instanceLock == null)
    {
        Log.Fatal("Not starting: {Reason}", lockRefused);
        return CommandLine.AlreadyRunningExit;
    }

    // The default content root is the current directory, which for a run from a shell can be anything.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory
    });

    // Configure Serilog from configuration
    builder.Services.AddSerilog((services, lc) => lc
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
        .WriteTo.File(
            path: Path.Combine(AppContext.BaseDirectory, "logs", "distributor-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 30,
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}"));

    // Load configuration
    builder.Services.Configure<AppSettings>(builder.Configuration.GetSection("AppSettings"));
    builder.Services.Configure<DiscordSettings>(builder.Configuration.GetSection("Discord"));

    // Load server configuration from servers.json
    var serversPath = Path.Combine(AppContext.BaseDirectory, "servers.json");
    var servers = ServerConfigLoader.Load(serversPath, msg => Log.Warning("{Message}", msg));
    builder.Services.Configure<List<ServerConfig>>(opt =>
    {
        opt.Clear();
        opt.AddRange(servers);
    });
    Log.Information("Loaded {Count} server(s) from servers.json", servers.Count);

    // Register services
    builder.Services.AddHttpClient<DiscordNotificationService>();
    builder.Services.AddSingleton<SftpDistributorService>();
    builder.Services.AddSingleton<DiscordNotificationService>();
    builder.Services.AddHostedService<FileWatcherWorker>();
    builder.Services.AddHostedService<DeferredWorkService>();

    // Add systemd integration on Linux
    builder.Services.AddSystemd();

    // Build and run
    var host = builder.Build();

    if (OperatingSystem.IsLinux())
    {
        Log.Information("Running on Linux with systemd integration");
    }

    await host.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

return 0;
