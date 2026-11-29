using HannesCloud.SmartHomeProxy;
using HannesCloud.SmartHomeProxy.Camera;
using HannesCloud.SmartHomeProxy.Cloud;
using HannesCloud.SmartHomeProxy.HomeAssistant;
using HannesCloud.SmartHomeProxy.LocalSensors;
using Serilog;

// A web host rather than a plain worker only for POST /local/states, which sensors on the
// LAN (the Raspberry Pi) post their readings to.
var builder = WebApplication.CreateBuilder(args);

Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .CreateLogger();

builder.Logging.ClearProviders();
builder.Logging.AddSerilog(Log.Logger);

builder.Services.Configure<HomeAssistantOptions>(
    builder.Configuration.GetSection("HomeAssistant"));

builder.Services.Configure<CloudOptions>(
    builder.Configuration.GetSection("Cloud"));

builder.Services.Configure<NatsOptions>(
    builder.Configuration.GetSection("Nats"));

builder.Services.Configure<LocalSensorOptions>(
    builder.Configuration.GetSection("LocalSensors"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LocalSensorThrottle>();

// HA REST client
builder.Services.AddHttpClient<HomeAssistantRestClient>((_, client) =>
{
    var opts = builder.Configuration.GetSection("HomeAssistant").Get<HomeAssistantOptions>()!;
    client.BaseAddress = new Uri(opts.BaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
});

// Cloud client — only registered when BaseUrl is configured
var cloudBaseUrl = builder.Configuration["Cloud:BaseUrl"];
if (!string.IsNullOrEmpty(cloudBaseUrl))
{
    builder.Services.AddHttpClient<SmartHomeCloudClient>((_, client) =>
    {
        client.BaseAddress = new Uri(cloudBaseUrl.TrimEnd('/') + "/");
        // Long enough for a camera clip over the home uplink; the state batches are tiny.
        client.Timeout = TimeSpan.FromMinutes(5);
    });
    builder.Services.AddSingleton<Auth0TokenProvider>();
    AddCamera(builder);
}
else
{
    Log.Information("Cloud:BaseUrl not configured — running in log-only mode");
}

builder.Services.AddHostedService<NatsConsumerService>();

builder.Services.AddSingleton<HomeAssistantWebSocketClient>();
builder.Services.AddHostedService<Worker>();

try
{
    Log.Information("Starting HannesCloud SmartHome Proxy");
    var app = builder.Build();
    app.MapLocalSensors();
    if (string.IsNullOrEmpty(app.Configuration["LocalSensors:ApiKey"]))
    {
        Log.Warning("LocalSensors:ApiKey not configured — POST /local/states turns every request away");
    }

    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
}
finally
{
    await Log.CloseAndFlushAsync();
}

// The front door camera: only when a host is configured, and only alongside the cloud
// client it reports to.
static void AddCamera(WebApplicationBuilder builder)
{
    builder.Services.Configure<CameraOptions>(builder.Configuration.GetSection("Camera"));
    if (string.IsNullOrEmpty(builder.Configuration["Camera:Host"]))
    {
        Log.Information("Camera:Host not configured — camera events off");
        return;
    }

    builder.Services.AddHttpClient<OnvifEventClient>(client => client.Timeout = TimeSpan.FromSeconds(20));
    builder.Services.AddHttpClient<CameraSnapshotClient>(client => client.Timeout = TimeSpan.FromSeconds(10))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            // The camera's own self-signed certificate; this client talks to nothing else.
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        });
    builder.Services.AddHostedService<CameraEventWorker>();

    // Live view signalling arrives over NATS, so it needs the NATS connection too.
    builder.Services.AddHttpClient(nameof(CameraLiveResponder), client => client.Timeout = TimeSpan.FromSeconds(10));
    if (!string.IsNullOrEmpty(builder.Configuration["Nats:Url"]))
    {
        builder.Services.AddHostedService<CameraLiveResponder>();
    }

    // Always registered; it does nothing without a record stream.
    builder.Services.AddSingleton<ClipRecorder>();
    if (string.IsNullOrEmpty(builder.Configuration["Camera:RecordStreamUrl"]))
    {
        Log.Information("Camera:RecordStreamUrl empty — no clips are recorded");
        return;
    }

    builder.Services.AddHostedService<SegmentBuffer>();
}
