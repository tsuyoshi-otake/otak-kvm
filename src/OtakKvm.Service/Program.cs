using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Service;
using Serilog;

var logDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
    "otak-kvm",
    "logs");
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

    builder.Logging.ClearProviders();
    builder.Services.AddSerilog();

    builder.Services.Configure<OtakKvmOptions>(
        builder.Configuration.GetSection(OtakKvmOptions.SectionName));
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
