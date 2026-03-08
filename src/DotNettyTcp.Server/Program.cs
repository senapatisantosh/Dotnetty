using DotNettyTcp.Core.Certificates;
using DotNettyTcp.Core.Session;
using DotNettyTcp.Server.HostedServices;
using DotNettyTcp.Server.TcpServer;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

// ───────────────────────────────────────────────────────────────
// Redis — distributed session store for device connections
// ───────────────────────────────────────────────────────────────
var redisConnectionString = builder.Configuration.GetValue<string>("Redis:ConnectionString") ?? "localhost:6379";
builder.Services.AddSingleton<IConnectionMultiplexer>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<Program>>();
    logger.LogInformation("Connecting to Redis at {ConnectionString}...", redisConnectionString);
    var connection = ConnectionMultiplexer.Connect(redisConnectionString);
    logger.LogInformation("Redis connected successfully");
    return connection;
});
builder.Services.AddSingleton<IDeviceSessionStore, RedisDeviceSessionStore>();

// ───────────────────────────────────────────────────────────────
// Certificate Management — mTLS certificate generation & validation
// ───────────────────────────────────────────────────────────────
builder.Services.AddSingleton<CertificateManager>();

string certsPath = Path.Combine(builder.Environment.ContentRootPath, "..", "..", "certs");
builder.Services.AddSingleton(sp =>
{
    var bootstrapper = new CertificateBootstrapper(
        sp.GetRequiredService<CertificateManager>(),
        sp.GetRequiredService<ILogger<CertificateBootstrapper>>(),
        certsPath);
    bootstrapper.Initialize();
    return bootstrapper;
});

// ───────────────────────────────────────────────────────────────
// DotNetty TCP Server components
// ───────────────────────────────────────────────────────────────
builder.Services.AddSingleton<DeviceChannelRegistry>();
builder.Services.AddSingleton(sp =>
{
    var certBootstrapper = sp.GetRequiredService<CertificateBootstrapper>();
    return new DotNettyTcpServer(
        sp.GetRequiredService<ILoggerFactory>(),
        sp.GetRequiredService<IDeviceSessionStore>(),
        sp.GetRequiredService<DeviceChannelRegistry>(),
        sp.GetRequiredService<CertificateManager>(),
        certBootstrapper.ServerCertificate,
        certBootstrapper.CaCertificate);
});

// ───────────────────────────────────────────────────────────────
// Hosted Services — manage TCP server lifecycle alongside ASP.NET Core
// ───────────────────────────────────────────────────────────────
builder.Services.AddHostedService<TcpServerHostedService>();
builder.Services.AddHostedService<HeartbeatMonitorService>();

var app = builder.Build();

// ═══════════════════════════════════════════════════════════════
// HTTP API Endpoints — management and monitoring
// ═══════════════════════════════════════════════════════════════

app.MapGet("/health", () => Results.Ok(new { status = "healthy", timestamp = DateTime.UtcNow }));

app.MapGet("/api/devices", async (IDeviceSessionStore store) =>
{
    var sessions = await store.GetAllSessionsAsync();
    return Results.Ok(sessions);
});

app.MapGet("/api/devices/{deviceUid}", async (string deviceUid, IDeviceSessionStore store) =>
{
    var session = await store.GetSessionAsync(deviceUid);
    return session != null ? Results.Ok(session) : Results.NotFound();
});

app.MapGet("/api/devices/count", async (IDeviceSessionStore store) =>
{
    var count = await store.GetActiveConnectionCountAsync();
    return Results.Ok(new { activeConnections = count });
});

app.MapPost("/api/devices/{deviceUid}/send", async (
    string deviceUid,
    HttpRequest request,
    DeviceChannelRegistry registry) =>
{
    using var memoryStream = new MemoryStream();
    await request.Body.CopyToAsync(memoryStream);
    byte[] payload = memoryStream.ToArray();

    var message = DotNettyTcp.Core.Models.DeviceMessage.Data(payload);
    bool sent = await registry.SendToDeviceAsync(deviceUid, message);

    return sent
        ? Results.Ok(new { status = "sent", deviceUid, payloadSize = payload.Length })
        : Results.NotFound(new { status = "device_not_connected", deviceUid });
});

app.MapPost("/api/devices/broadcast", async (
    HttpRequest request,
    DeviceChannelRegistry registry) =>
{
    using var memoryStream = new MemoryStream();
    await request.Body.CopyToAsync(memoryStream);
    byte[] payload = memoryStream.ToArray();

    var message = DotNettyTcp.Core.Models.DeviceMessage.Data(payload);
    await registry.BroadcastAsync(message);

    return Results.Ok(new
    {
        status = "broadcast_sent",
        connectedDevices = registry.ActiveCount,
        payloadSize = payload.Length
    });
});

app.MapPost("/api/certificates/device/{deviceUid}", (
    string deviceUid,
    CertificateBootstrapper bootstrapper) =>
{
    var cert = bootstrapper.GenerateDeviceCertificate(deviceUid);
    return Results.Ok(new
    {
        deviceUid,
        thumbprint = cert.Thumbprint,
        subject = cert.Subject,
        validFrom = cert.NotBefore,
        validTo = cert.NotAfter,
        pfxPath = Path.Combine("certs", $"device-{deviceUid}.pfx")
    });
});

app.MapGet("/api/devices/connected", (DeviceChannelRegistry registry) =>
{
    return Results.Ok(new
    {
        connectedDevices = registry.GetConnectedDeviceUids(),
        count = registry.ActiveCount
    });
});

app.Run();
