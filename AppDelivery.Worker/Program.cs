using AppDelivery.Application;
using AppDelivery.Infrastructure;
using Microsoft.Extensions.Options;
using Serilog;

// ============================================================================
// Delivery worker. Separate process so API deploys don't kill running deliveries
// and the API can scale independently.
//
// Windows only (IntuneWinAppUtil.exe, signtool). Shares a work folder with the crawler,
// which drops downloaded installers there. Scale by running more instances, each with
// its own disk; the queue coordinates them.
//
// Only serves /health on an internal interface, not exposed through nginx.
// ============================================================================

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls(Health.Url(builder.Configuration, 5048));

builder.Logging.ClearProviders();

var logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "app-worker")
    .Enrich.WithProperty("Host", Environment.MachineName)
    .WriteTo.Console(
        outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .WriteTo.File("logs/appworker-.txt",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 7,
        buffered: true,
        flushToDiskInterval: TimeSpan.FromSeconds(10))
    .CreateLogger();

Log.Logger = logger;
builder.Logging.AddSerilog(logger);

// Reads tables, publishes to Intune, fetches/packages/signs. Queuing deliveries
// is done by the API and scheduler, not here.
builder.Services.AddAppDeliveryStores(builder.Configuration);
builder.Services.AddAppDeliveryIntune(builder.Configuration);
builder.Services.AddAppDeliveryBuilding(builder.Configuration);

// Queue only, not Deliveries. The worker must not enqueue its own work (could loop),
// and the duplicate check lives in the API and scheduler.
builder.Services.AddSingleton<JobQueue>();

// Review submission. Needed here because deliveries park at the scan step and request
// a scan; DeliveryWorker can't be constructed without it.
builder.Services.AddScanning(builder.Configuration);

builder.Services.AddHostedService<DeliveryWorker>();

// Writes scan results. Lives here, not in the test runner, because that machine runs
// untrusted installers as SYSTEM and has no DB credentials.
builder.Services.AddHostedService<ScanResultWorker>();

// After publish, keeps the package and its contents in the default package store (S3, MinIO, Azure),
// if one is connected. Nothing changes when none is.
builder.Services.AddSingleton<PackageKeeper>();

// Failed deliveries keep their files for debugging. This cleans up old ones.
builder.Services.AddHostedService<Housekeeping>();
// Real versions of the installers in App Registry apps' SharePoint folders and shares.
builder.Services.AddHostedService<RegistryFileVersions>();

// Package check: PSScriptAnalyzer, signatures, MSI validation and Intune limits on built packages.
builder.Services.AddSingleton<PackageCheckRunner>();
builder.Services.AddHostedService<PackageCheckWorker>();

var app = builder.Build();

// ---------------------------------------------------------------------------
// Health check: verifies the worker can actually work (e.g. packaging tool present),
// otherwise every job fails at the packaging step.
// ---------------------------------------------------------------------------
app.MapGet("/health", (IConfiguration configuration, IScriptSigner signer) =>
{
    var checks = new List<Check>
    {
        Health.FileThere(
            "packaging tool",
            configuration["Packaging:IntuneWinAppUtil"],
            "Install it from github.com/microsoft/Microsoft-Win32-Content-Prep-Tool " +
            "and set Packaging:IntuneWinAppUtil."),

        Health.FolderWritable("work folder", configuration["Packaging:WorkFolder"]),

        // Not a failure, most tenants run unsigned.
        new Check(
            "signing",
            true,
            signer.Enabled ? $"on, with {signer.Describe()}" : "off"),
    };

    var (status, body) = Health.Report("app-worker", checks);
    return Results.Json(body, statusCode: status);
});

Log.Information("The delivery worker is starting on {Host}", Environment.MachineName);

try
{
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "The delivery worker stopped unexpectedly");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}
