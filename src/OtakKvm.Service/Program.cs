using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Runtime;
using OtakKvm.Ipc;
using OtakKvm.Service;
using OtakKvm.Service.SessionAgent;
using Serilog;

// One executable, three roles:
//   * installed Windows Service (session 0): only the session-agent launcher,
//     because hooks and SendInput cannot reach a user desktop from session 0;
//   * session agent (started by that launcher as SYSTEM in the console
//     session, recognised by its --agent-* arguments): the whole KVM;
//   * anything else (dotnet run during development): the whole KVM directly.
var logDir = DiagnosticsLogging.DefaultLogDirectory;
Directory.CreateDirectory(logDir);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(logDir, "service-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: DiagnosticsLogging.MainLogRetainedFileCount,
        shared: true)
    .CreateLogger();

const string AgentMutexName = @"Global\otak-kvm-agent";

try
{
    var agent = AgentCommandLine.Extract(args, out var hostArgs);
    if (agent is null && WindowsServiceHelpers.IsWindowsService())
    {
        await RunLauncherAsync(hostArgs);
        return 0;
    }

    if (agent is null)
    {
        await RunKvmAsync(hostArgs, agent: null);
        return 0;
    }

    // A previous agent may still be releasing the ports after a session move;
    // two agents must never run at once.
    using var single = new Mutex(initiallyOwned: false, AgentMutexName);
    bool owned;
    try
    {
        owned = single.WaitOne(TimeSpan.FromSeconds(15));
    }
    catch (AbandonedMutexException)
    {
        owned = true; // The previous agent died without releasing it.
    }

    if (!owned)
    {
        Log.Error("Another otak-kvm session agent is still running; this one exits");
        return 2;
    }

    // Never released explicitly: a Mutex is thread-affine and the host resumes
    // on another thread. Closing the handle at exit abandons it, which the
    // next agent treats as acquired (above).
    await RunKvmAsync(hostArgs, agent);
    return 0;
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

static async Task RunLauncherAsync(string[] args)
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(options => options.ServiceName = "otak-kvm");
    await UseDiagnosticsLoggingAsync(builder);
    SecureDataDirectory();
    builder.Services.AddSingleton<ISessionAgentHost, WtsSessionAgentHost>();
    builder.Services.AddHostedService(services => new SessionAgentLauncher(
        services.GetRequiredService<ISessionAgentHost>(),
        services.GetRequiredService<ILogger<SessionAgentLauncher>>(),
        new AgentRestartPolicy())
    {
        Probe = AgentLivenessProbe.QueryAsync,
        StatusChanged = status => LauncherStatusFile.Write(LauncherStatusFile.DefaultPath, status),
    });
    var runtime = SharedFrameworkWatch.ForThisProcess(WindowsInstallerActivity.IsRunning);
    builder.Services.AddHostedService(services => new SharedFrameworkMonitor(
        runtime.Check,
        runtime.Watched,
        services.GetRequiredService<IHostApplicationLifetime>(),
        code =>
        {
            if (services.GetRequiredService<IHostLifetime>() is WindowsServiceLifetime service)
            {
                service.ExitCode = code;
            }
        },
        services.GetRequiredService<ILogger<SharedFrameworkMonitor>>()));
    var host = builder.Build();

    // A failed launcher must not look like a clean stop to SCM, or the
    // service recovery never restarts it (#39).
    if (host.Services.GetRequiredService<IHostLifetime>() is WindowsServiceLifetime service)
    {
        LauncherFaultExitCode.Register(
            host.Services.GetRequiredService<IHostApplicationLifetime>(),
            host.Services.GetServices<IHostedService>().OfType<SessionAgentLauncher>().Single(),
            code => service.ExitCode = code);
    }

    await host.RunAsync();
}

static async Task RunKvmAsync(string[] args, AgentCommandLine? agent)
{
    var builder = Host.CreateApplicationBuilder(args);
    await UseDiagnosticsLoggingAsync(builder);
    SecureDataDirectory();

    // appsettings < active profile < environment < command line; see
    // ServiceConfiguration for why the overrides come back after the profile.
    void AddOverrides(IConfigurationBuilder config) =>
        config.AddEnvironmentVariables().AddCommandLine(args);

    var profileStore = new ProfileStore();
    var layer = ServiceConfiguration.AddActiveProfile(builder.Configuration, profileStore, AddOverrides);
    switch (layer.State)
    {
        case ProfileLayerState.Loaded:
            Log.Information("Loaded active profile '{Profile}' from {Directory}", layer.Name, profileStore.ProfilesDirectory);
            break;
        case ProfileLayerState.Missing:
            Log.Warning("Active profile '{Profile}' marker set, but its file is missing in {Directory}",
                layer.Name, profileStore.ProfilesDirectory);
            break;
        case ProfileLayerState.Unreadable:
            Log.Warning(layer.Error, "Active profile '{Profile}' could not be read; starting without it", layer.Name);
            break;
        case ProfileLayerState.NoneActive:
            break;
    }

    var locks = ServiceConfiguration.FindLocks(AddOverrides);
    if (locks.Keys.Count > 0)
    {
        Log.Information("Settings fixed by environment or command line (a profile cannot change them): {Keys}",
            string.Join(", ", locks.Keys));
    }

    builder.Services.Configure<OtakKvmOptions>(
        builder.Configuration.GetSection(OtakKvmOptions.SectionName));
    builder.Services.AddSingleton(profileStore);
    builder.Services.AddSingleton(locks);
    builder.Services.AddSingleton<MatrixStore>();
    builder.Services.AddSingleton<LegacyEndpointHistory>();
    builder.Services.AddSingleton<IOtakKvmClock, SystemClock>();
    builder.Services.AddSingleton<PacketRouter>();
    builder.Services.AddHostedService<KvmWorker>();
    if (agent is not null)
    {
        builder.Services.AddSingleton(agent);
        builder.Services.AddHostedService<AgentLifetimeWatcher>();
    }

    var host = builder.Build();
    using (var self = Process.GetCurrentProcess())
    {
        // Before the hooks and the transports start (#64).
        KvmProcessPriority.Raise(self, host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(KvmProcessPriority).FullName!));
    }

    if (agent is not null)
    {
        AgentToken.ReportCurrentProcess(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AgentToken).FullName!));
    }

    await host.RunAsync();
}

// Before anything is read from %ProgramData%\otak-kvm: see ProgramDataAcl.
static void SecureDataDirectory()
{
    var logs = DiagnosticsLogging.DefaultLogDirectory;
    var root = Path.GetDirectoryName(logs)!;
    var result = ProgramDataAcl.Secure(root, logs);
    if (result.AclError is not null)
    {
        Log.Warning(result.AclError, "Could not restrict access to {Directory}; it keeps its current permissions", root);
    }

    foreach (var file in result.Reclaimed)
    {
        Log.Information("{File} in {Directory} was owned by an administrator account; the Service took it over and it now has the folder's permissions",
            file, root);
    }

    foreach (var file in result.Quarantined)
    {
        Log.Warning("{File} in {Directory} is a link or is owned by an account outside SYSTEM and Administrators; it was renamed with {Suffix} and is not loaded",
            file, root, ProgramDataAcl.QuarantineSuffix);
    }
}

// Diagnostics settings come from appsettings / environment only (read before
// the active profile is layered on). The bootstrap logger is replaced by the
// full pipeline (console, service-*.log and, when enabled, diag-*.jsonl)
// before anything else logs. AddSerilog() routes MEL through Log.Logger and
// bypasses the "Logging:LogLevel" filters, so only the Serilog levels matter.
static async Task UseDiagnosticsLoggingAsync(HostApplicationBuilder builder)
{
    var diagnostics = builder.Configuration
        .GetSection(DiagnosticsOptions.SectionPath)
        .Get<DiagnosticsOptions>() ?? new DiagnosticsOptions();
    await Log.CloseAndFlushAsync();
    Log.Logger = DiagnosticsLogging
        .Configure(new LoggerConfiguration(), DiagnosticsLogging.DefaultLogDirectory, diagnostics)
        .CreateLogger();

    builder.Logging.ClearProviders();
    builder.Services.AddSerilog();
}
