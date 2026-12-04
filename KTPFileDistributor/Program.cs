using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Systemd;
using Serilog;

// Configure Serilog early for startup logging
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting KTP File Distributor...");

    var builder = Host.CreateApplicationBuilder(args);

    var resend = ResendCommand.Parse(args);
    if (resend != null)
    {
        // Read the install dir's appsettings.json, wherever this is run from: the request must land
        // in the state directory the running service reads.
        var installConfig = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var resendSettings = installConfig.GetSection("AppSettings").Get<AppSettings>() ?? new AppSettings();
        var stateDirectory = new SftpDistributorService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SftpDistributorService>.Instance,
            Microsoft.Extensions.Options.Options.Create(resendSettings),
            Microsoft.Extensions.Options.Options.Create(new List<ServerConfig>())).StateDirectory;
        return ResendCommand.Run(resend, resendSettings, stateDirectory, Console.Out, DateTime.UtcNow);
    }

    var verify = VerifyCommand.Parse(args);
    if (verify != null)
    {
        // Read-only drift check; runs beside the service and never starts the watcher.
        var verifySettings = builder.Configuration.GetSection("AppSettings").Get<AppSettings>() ?? new AppSettings();
        var verifyServers = ServerConfigLoader.Load(Path.Combine(AppContext.BaseDirectory, "servers.json"));
        using var loggers = new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger);
        return VerifyCommand.Run(verify, verifySettings, verifyServers, loggers, Console.Out);
    }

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
