using System.Text;
using DotNetty.Transport.Channels;
using DotNettyTcp.Core.Models;
using DotNettyTcp.Core.Session;
using DotNettyTcp.Server.Pipeline;
using DotNettyTcp.Server.TcpServer;
using Microsoft.Extensions.Logging;

namespace DotNettyTcp.Server.Handlers;

/// <summary>
/// Business logic handler for device communication.
///
/// DotNetty Concept — SimpleChannelInboundHandler{T}:
/// This is a typed inbound handler. DotNetty guarantees that ChannelRead0 is only
/// called with messages of type DeviceMessage (our decoder outputs these).
/// It also handles reference counting — the message is automatically released
/// after ChannelRead0 returns.
///
/// Handler Lifecycle:
///   ChannelActive   → device connected (after TLS + mTLS verification)
///   ChannelRead0    → message received from device (full duplex — server can also send)
///   ChannelInactive → device disconnected (network drop, graceful close, etc.)
///
/// The handler manages:
/// - Device registration (mapping certificate identity to session)
/// - Heartbeat responses (keeping connections alive through NAT/firewalls)
/// - Data relay (forwarding byte payloads to business logic)
/// - Session lifecycle (creating/updating/cleaning up Redis sessions)
/// - Connection tracking (enabling the server to push messages to specific devices)
/// </summary>
public class DeviceConnectionHandler : SimpleChannelInboundHandler<DeviceMessage>
{
    private readonly IDeviceSessionStore _sessionStore;
    private readonly DeviceChannelRegistry _channelRegistry;
    private readonly ILogger<DeviceConnectionHandler> _logger;
    private string? _deviceUid;

    public DeviceConnectionHandler(
        IDeviceSessionStore sessionStore,
        DeviceChannelRegistry channelRegistry,
        ILogger<DeviceConnectionHandler> logger)
    {
        _sessionStore = sessionStore;
        _channelRegistry = channelRegistry;
        _logger = logger;
    }

    public override void ChannelActive(IChannelHandlerContext context)
    {
        _deviceUid = context.Channel.GetAttribute(ChannelAttributes.DeviceUid).Get();
        _logger.LogInformation("Device connected: UID={DeviceUid}, Channel={ChannelId}, Remote={Remote}",
            _deviceUid, context.Channel.Id, context.Channel.RemoteAddress);

        base.ChannelActive(context);
    }

    /// <summary>
    /// Called when a complete DeviceMessage arrives from the device.
    /// This is the main dispatch point for all message types.
    /// </summary>
    protected override void ChannelRead0(IChannelHandlerContext ctx, DeviceMessage msg)
    {
        _logger.LogDebug("Received {MessageType} from device {DeviceUid} ({PayloadLen} bytes)",
            msg.Type, _deviceUid, msg.Payload.Length);

        switch (msg.Type)
        {
            case MessageType.Register:
                HandleRegistration(ctx, msg);
                break;

            case MessageType.Heartbeat:
                HandleHeartbeat(ctx);
                break;

            case MessageType.Data:
                HandleData(ctx, msg);
                break;

            case MessageType.Disconnect:
                HandleDisconnect(ctx, msg);
                break;

            default:
                _logger.LogWarning("Unknown message type {Type} from device {DeviceUid}",
                    msg.Type, _deviceUid);
                break;
        }
    }

    private void HandleRegistration(IChannelHandlerContext ctx, DeviceMessage msg)
    {
        string registeredUid = Encoding.UTF8.GetString(msg.Payload);

        // Verify the UID in the registration message matches the certificate CN
        if (_deviceUid != null && registeredUid != _deviceUid)
        {
            _logger.LogWarning(
                "Registration UID mismatch: cert={CertUid}, message={MsgUid} — rejecting",
                _deviceUid, registeredUid);
            ctx.WriteAndFlushAsync(DeviceMessage.Disconnect("UID mismatch with certificate"));
            ctx.CloseAsync();
            return;
        }

        // Check if this device was previously connected (reconnection scenario)
        var existingSession = _sessionStore.GetSessionAsync(_deviceUid!).GetAwaiter().GetResult();
        int reconnectCount = existingSession?.ReconnectCount ?? 0;

        if (existingSession != null && existingSession.IsConnected)
        {
            // Device reconnecting while old session still active — clean up old channel
            _logger.LogInformation("Device {DeviceUid} reconnecting (count={ReconnectCount})",
                _deviceUid, reconnectCount + 1);
            _channelRegistry.RemoveChannel(_deviceUid!);
            reconnectCount++;
        }

        // Create/update session in Redis
        var clientCert = ctx.Channel.GetAttribute(ChannelAttributes.ClientCertificate).Get();
        var session = new DeviceSession
        {
            DeviceUid = _deviceUid!,
            ChannelId = ctx.Channel.Id.AsShortText(),
            RemoteEndpoint = ctx.Channel.RemoteAddress?.ToString() ?? "unknown",
            CertificateThumbprint = clientCert?.Thumbprint ?? "unknown",
            CertificateSubject = clientCert?.Subject ?? "unknown",
            ConnectedAtUtc = DateTime.UtcNow,
            LastHeartbeatUtc = DateTime.UtcNow,
            IsConnected = true,
            ReconnectCount = reconnectCount
        };

        _sessionStore.SaveSessionAsync(session).GetAwaiter().GetResult();
        _channelRegistry.AddChannel(_deviceUid!, ctx.Channel);
        ctx.Channel.GetAttribute(ChannelAttributes.IsRegistered).Set("true");

        // Send registration acknowledgment
        ctx.WriteAndFlushAsync(DeviceMessage.RegisterAck());

        _logger.LogInformation("Device {DeviceUid} registered successfully (reconnects={ReconnectCount})",
            _deviceUid, reconnectCount);
    }

    private void HandleHeartbeat(IChannelHandlerContext ctx)
    {
        if (_deviceUid != null)
        {
            _sessionStore.UpdateHeartbeatAsync(_deviceUid).GetAwaiter().GetResult();
        }

        // Respond with heartbeat ACK — this keeps the connection alive
        ctx.WriteAndFlushAsync(DeviceMessage.HeartbeatAck());
    }

    private void HandleData(IChannelHandlerContext ctx, DeviceMessage msg)
    {
        if (_deviceUid != null)
        {
            _sessionStore.IncrementMessagesReceivedAsync(_deviceUid).GetAwaiter().GetResult();
        }

        _logger.LogInformation("Data from device {DeviceUid}: {Length} bytes",
            _deviceUid, msg.Payload.Length);

        // Echo data back as acknowledgment (in production, route to business logic)
        var ack = new DeviceMessage
        {
            Type = MessageType.DataAck,
            Payload = msg.Payload
        };
        ctx.WriteAndFlushAsync(ack);

        if (_deviceUid != null)
        {
            _sessionStore.IncrementMessagesSentAsync(_deviceUid).GetAwaiter().GetResult();
        }
    }

    private void HandleDisconnect(IChannelHandlerContext ctx, DeviceMessage msg)
    {
        string reason = msg.Payload.Length > 0 ? Encoding.UTF8.GetString(msg.Payload) : "no reason";
        _logger.LogInformation("Device {DeviceUid} disconnecting: {Reason}", _deviceUid, reason);
        ctx.CloseAsync();
    }

    /// <summary>
    /// Called when the channel closes (graceful or network drop).
    /// Cleans up the session and channel registry.
    /// </summary>
    public override void ChannelInactive(IChannelHandlerContext context)
    {
        _logger.LogInformation("Device {DeviceUid} disconnected, Channel={ChannelId}",
            _deviceUid, context.Channel.Id);

        if (_deviceUid != null)
        {
            _channelRegistry.RemoveChannel(_deviceUid);

            // Mark session as disconnected (don't delete — preserves history for reconnection)
            var session = _sessionStore.GetSessionAsync(_deviceUid).GetAwaiter().GetResult();
            if (session != null)
            {
                session.IsConnected = false;
                _sessionStore.SaveSessionAsync(session).GetAwaiter().GetResult();
            }
        }

        base.ChannelInactive(context);
    }

    public override void ExceptionCaught(IChannelHandlerContext context, Exception exception)
    {
        _logger.LogError(exception, "Error on device {DeviceUid} channel", _deviceUid);
        context.CloseAsync();
    }
}
