using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Service;
using Serilog;

var logDir = DiagnosticsLogging.DefaultLogDirectory;
Directory.CreateDirectory(logDir);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(logDir, "service-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 7,
        shared: true)
    .CreateLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = "otak-kvm";
    });

    // Diagnostics settings come from appsettings / environment only (read before
    // the active profile is layered on). The bootstrap logger above is replaced
    // by the full pipeline (console, service-*.log and, when enabled, diag-*.jsonl)
    // before anything else logs. AddSerilog() routes MEL through Log.Logger and
    // bypasses the "Logging:LogLevel" filters, so only the Serilog levels matter.
    var diagnostics = builder.Configuration
        .GetSection(DiagnosticsOptions.SectionPath)
        .Get<DiagnosticsOptions>() ?? new DiagnosticsOptions();
    await Log.CloseAndFlushAsync();
    Log.Logger = DiagnosticsLogging
        .Configure(new LoggerConfiguration(), logDir, diagnostics)
        .CreateLogger();

    builder.Logging.ClearProviders();
    builder.Services.AddSerilog();

    // Layer the active named profile (if any) on top of appsettings.json.
    // Profile values override appsettings, so later-added layers win.
    var profileStore = new ProfileStore();
    var activeProfile = profileStore.ReadActiveName();
    if (activeProfile is not null)
    {
        var profilePath = Path.Combine(
            profileStore.ProfilesDirectory, activeProfile + ".json");
        if (File.Exists(profilePath))
        {
            // Profile files are plain OtakKvmOptions → nest them under the
            // section name so the existing binder picks them up.
            var wrapped = WrapProfileAsSectionedJson(profilePath);
            builder.Configuration.AddJsonStream(
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(wrapped)));
            Log.Information("Loaded active profile '{Profile}' from {Path}",
                activeProfile, profilePath);
        }
        else
        {
            Log.Warning("Active profile '{Profile}' marker set, but file is missing at {Path}",
                activeProfile, profilePath);
        }
    }

    builder.Services.Configure<OtakKvmOptions>(
        builder.Configuration.GetSection(OtakKvmOptions.SectionName));
    builder.Services.AddSingleton(profileStore);
    builder.Services.AddSingleton<MatrixStore>();
    builder.Services.AddSingleton<IOtakKvmClock, SystemClock>();
    builder.Services.AddSingleton<PacketRouter>();
    builder.Services.AddHostedService<KvmWorker>();

    await builder.Build().RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "otak-kvm service terminated unexpectedly");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}

static string WrapProfileAsSectionedJson(string profilePath)
{
    // Read the profile bytes and wrap them as `{ "OtakKvm": <body> }`
    // without re-parsing so we keep any authoring-only formatting.
    var body = File.ReadAllText(profilePath).Trim();
    return "{\"" + OtakKvmOptions.SectionName + "\":" + body + "}";
}
