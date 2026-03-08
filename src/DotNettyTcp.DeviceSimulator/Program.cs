using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DotNetty.Handlers.Tls;
using DotNetty.Transport.Bootstrapping;
using DotNetty.Transport.Channels;
using DotNetty.Transport.Channels.Sockets;
using DotNettyTcp.Core.Certificates;
using DotNettyTcp.Core.Codecs;
using DotNettyTcp.Core.Models;
using DotNettyTcp.Core.Protocol;
using Microsoft.Extensions.Logging;

// ═══════════════════════════════════════════════════════════════
// Device Simulator — Console Application
//
// Simulates one or more IoT devices connecting to the TCP server
// with mTLS authentication. Demonstrates:
// - DotNetty client bootstrap
// - TLS with client certificate (mTLS from the device side)
// - Device registration and heartbeat protocol
// - Full-duplex data exchange
// - Reconnection on connection loss
// ═══════════════════════════════════════════════════════════════

using var loggerFactory = LoggerFactory.Create(b => b.AddConsole().SetMinimumLevel(LogLevel.Debug));
var logger = loggerFactory.CreateLogger("DeviceSimulator");

string certsPath = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "certs");
string serverHost = args.Length > 1 ? args[1] : "127.0.0.1";
int serverPort = args.Length > 2 ? int.Parse(args[2]) : ProtocolConstants.DefaultServerPort;
int deviceCount = args.Length > 3 ? int.Parse(args[3]) : 1;

logger.LogInformation("╔══════════════════════════════════════════════════════════╗");
logger.LogInformation("║         DotNetty Device Simulator                       ║");
logger.LogInformation("╠══════════════════════════════════════════════════════════╣");
logger.LogInformation("║ Certs Path : {CertsPath}", certsPath);
logger.LogInformation("║ Server     : {Host}:{Port}", serverHost, serverPort);
logger.LogInformation("║ Devices    : {Count}", deviceCount);
logger.LogInformation("╚══════════════════════════════════════════════════════════╝");

// Load CA certificate (to verify server's certificate)
string caPath = Path.Combine(certsPath, "ca.pfx");
if (!File.Exists(caPath))
{
    logger.LogError("CA certificate not found at {Path}. Run the server first to generate certificates.", caPath);
    return;
}
var caCert = CertificateManager.LoadFromPfx(caPath);
logger.LogInformation("Loaded CA certificate: {Subject}", caCert.Subject);

// Launch simulated devices
var tasks = new List<Task>();
var cts = new CancellationTokenSource();

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    logger.LogInformation("Shutdown requested...");
    cts.Cancel();
};

for (int i = 1; i <= deviceCount; i++)
{
    string deviceUid = $"DEVICE-{i:D4}";
    tasks.Add(RunDeviceAsync(deviceUid, cts.Token));
}

logger.LogInformation("Press Ctrl+C to stop all devices");
await Task.WhenAll(tasks);
logger.LogInformation("All devices stopped");

// ─────────────────────────────────────────────────────────────
// Device simulation coroutine
// ─────────────────────────────────────────────────────────────
async Task RunDeviceAsync(string deviceUid, CancellationToken ct)
{
    var deviceLogger = loggerFactory.CreateLogger($"Device[{deviceUid}]");

    // Load device certificate for mTLS
    string deviceCertPath = Path.Combine(certsPath, $"device-{deviceUid}.pfx");
    if (!File.Exists(deviceCertPath))
    {
        deviceLogger.LogError("Device certificate not found at {Path}", deviceCertPath);
        return;
    }
    var deviceCert = CertificateManager.LoadFromPfx(deviceCertPath);
    deviceLogger.LogInformation("Loaded device certificate: {Subject}, Thumbprint={Thumbprint}",
        deviceCert.Subject, deviceCert.Thumbprint);

    int reconnectAttempt = 0;

    while (!ct.IsCancellationRequested)
    {
        try
        {
            await ConnectAndRunAsync(deviceUid, deviceCert, caCert, deviceLogger, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            break;
        }
        catch (Exception ex)
        {
            reconnectAttempt++;
            int delay = Math.Min(30, (int)Math.Pow(2, reconnectAttempt));
            deviceLogger.LogWarning(ex,
                "Connection lost (attempt {Attempt}). Reconnecting in {Delay}s...",
                reconnectAttempt, delay);
            await Task.Delay(TimeSpan.FromSeconds(delay), ct);
        }
    }
}

async Task ConnectAndRunAsync(
    string deviceUid,
    X509Certificate2 deviceCert,
    X509Certificate2 caCertificate,
    ILogger deviceLogger,
    CancellationToken ct)
{
    // DotNetty Client Bootstrap
    var group = new MultithreadEventLoopGroup(1);

    try
    {
        var completionSource = new TaskCompletionSource<DeviceMessage>();
        var handler = new DeviceSimulatorHandler(deviceLogger, completionSource);

        var bootstrap = new Bootstrap();
        bootstrap
            .Group(group)
            .Channel<TcpSocketChannel>()
            .Option(ChannelOption.TcpNodelay, true)
            .Option(ChannelOption.SoKeepalive, true)
            .Handler(new ActionChannelInitializer<IChannel>(channel =>
            {
                var pipeline = channel.Pipeline;

                // TLS with client certificate — this is the device side of mTLS
                var tlsSettings = new ClientTlsSettings(
                    targetHost: serverHost,
                    certificates: new List<X509Certificate> { deviceCert });

                pipeline.AddLast("tls", new TlsHandler(stream =>
                    new SslStream(stream, true, (sender, cert, chain, errors) =>
                    {
                        // In production, validate server cert against CA
                        // For dev, accept self-signed
                        return true;
                    }),
                    tlsSettings));

                pipeline.AddLast("decoder", new DeviceMessageDecoder());
                pipeline.AddLast("encoder", new DeviceMessageEncoder());
                pipeline.AddLast("handler", handler);
            }));

        deviceLogger.LogInformation("Connecting to {Host}:{Port}...", serverHost, serverPort);
        var channel = await bootstrap.ConnectAsync(new IPEndPoint(IPAddress.Parse(serverHost), serverPort));
        deviceLogger.LogInformation("Connected! Channel={ChannelId}", channel.Id);

        // Step 1: Register device
        deviceLogger.LogInformation("Sending registration for {DeviceUid}...", deviceUid);
        await channel.WriteAndFlushAsync(DeviceMessage.Register(deviceUid));

        // Step 2: Main loop — send heartbeats and data
        int messageCount = 0;
        while (channel.Active && !ct.IsCancellationRequested)
        {
            // Send heartbeat
            await channel.WriteAndFlushAsync(DeviceMessage.Heartbeat());

            // Send sample data every 10 seconds
            messageCount++;
            if (messageCount % 3 == 0)
            {
                string dataPayload = $"{{\"deviceUid\":\"{deviceUid}\",\"temperature\":{20 + Random.Shared.Next(15)},\"humidity\":{40 + Random.Shared.Next(40)},\"timestamp\":\"{DateTime.UtcNow:O}\"}}";
                byte[] data = Encoding.UTF8.GetBytes(dataPayload);
                await channel.WriteAndFlushAsync(DeviceMessage.Data(data));
                deviceLogger.LogInformation("Sent telemetry data ({Length} bytes)", data.Length);
            }

            await Task.Delay(TimeSpan.FromSeconds(ProtocolConstants.HeartbeatIntervalSeconds), ct);
        }

        // Graceful disconnect
        await channel.WriteAndFlushAsync(DeviceMessage.Disconnect("Simulator shutdown"));
        await channel.CloseAsync();
    }
    finally
    {
        await group.ShutdownGracefullyAsync(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
    }
}

/// <summary>
/// Client-side handler that processes messages from the server.
/// Demonstrates the device side of full-duplex communication.
/// </summary>
class DeviceSimulatorHandler : SimpleChannelInboundHandler<DeviceMessage>
{
    private readonly ILogger _logger;
    private readonly TaskCompletionSource<DeviceMessage> _registrationComplete;

    public DeviceSimulatorHandler(ILogger logger, TaskCompletionSource<DeviceMessage> registrationComplete)
    {
        _logger = logger;
        _registrationComplete = registrationComplete;
    }

    protected override void ChannelRead0(IChannelHandlerContext ctx, DeviceMessage msg)
    {
        switch (msg.Type)
        {
            case MessageType.RegisterAck:
                _logger.LogInformation("Registration acknowledged by server");
                _registrationComplete.TrySetResult(msg);
                break;

            case MessageType.HeartbeatAck:
                _logger.LogDebug("Heartbeat ACK received");
                break;

            case MessageType.DataAck:
                _logger.LogInformation("Data ACK received ({Length} bytes echoed back)", msg.Payload.Length);
                break;

            case MessageType.Data:
                _logger.LogInformation("Server pushed data: {Length} bytes", msg.Payload.Length);
                // Echo back as acknowledgment
                ctx.WriteAndFlushAsync(new DeviceMessage { Type = MessageType.DataAck, Payload = msg.Payload });
                break;

            case MessageType.Command:
                string command = Encoding.UTF8.GetString(msg.Payload);
                _logger.LogInformation("Server command received: {Command}", command);
                // Send command response
                ctx.WriteAndFlushAsync(new DeviceMessage
                {
                    Type = MessageType.CommandResponse,
                    Payload = Encoding.UTF8.GetBytes($"ACK:{command}")
                });
                break;

            case MessageType.Disconnect:
                string reason = msg.Payload.Length > 0 ? Encoding.UTF8.GetString(msg.Payload) : "unknown";
                _logger.LogWarning("Server requested disconnect: {Reason}", reason);
                ctx.CloseAsync();
                break;
        }
    }

    public override void ExceptionCaught(IChannelHandlerContext context, Exception exception)
    {
        _logger.LogError(exception, "Device handler error");
        context.CloseAsync();
    }

    public override void ChannelInactive(IChannelHandlerContext context)
    {
        _logger.LogWarning("Disconnected from server");
        base.ChannelInactive(context);
    }
}
