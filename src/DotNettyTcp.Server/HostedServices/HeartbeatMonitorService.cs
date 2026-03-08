using DotNettyTcp.Core.Models;
using DotNettyTcp.Core.Protocol;
using DotNettyTcp.Core.Session;
using DotNettyTcp.Server.TcpServer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotNettyTcp.Server.HostedServices;

/// <summary>
/// Background service that monitors device heartbeats.
/// Detects stale connections where the device has stopped sending heartbeats
/// (network drop, device crash, etc.) and cleans up the session.
///
/// This is critical for 1000+ device deployments:
/// - Without cleanup, stale sessions accumulate in Redis
/// - Channels hold memory — leaked channels cause memory pressure
/// - The channel registry must reflect actual connectivity
/// </summary>
public class HeartbeatMonitorService : BackgroundService
{
    private readonly IDeviceSessionStore _sessionStore;
    private readonly DeviceChannelRegistry _channelRegistry;
    private readonly ILogger<HeartbeatMonitorService> _logger;

    public HeartbeatMonitorService(
        IDeviceSessionStore sessionStore,
        DeviceChannelRegistry channelRegistry,
        ILogger<HeartbeatMonitorService> logger)
    {
        _sessionStore = sessionStore;
        _channelRegistry = channelRegistry;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Heartbeat monitor started (timeout={Timeout}s, check interval=30s)",
            ProtocolConstants.HeartbeatTimeoutSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckHeartbeats();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during heartbeat check");
            }

            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }

    private async Task CheckHeartbeats()
    {
        var sessions = await _sessionStore.GetAllSessionsAsync();
        var timeout = TimeSpan.FromSeconds(ProtocolConstants.HeartbeatTimeoutSeconds);
        int staleCount = 0;

        foreach (var session in sessions)
        {
            if (!session.IsConnected) continue;

            if (DateTime.UtcNow - session.LastHeartbeatUtc > timeout)
            {
                _logger.LogWarning("Device {DeviceUid} heartbeat timeout (last={LastHB})",
                    session.DeviceUid, session.LastHeartbeatUtc);

                // Close the channel and mark session as disconnected
                var channel = _channelRegistry.GetChannel(session.DeviceUid);
                if (channel != null)
                {
                    await channel.WriteAndFlushAsync(
                        DeviceMessage.Disconnect("Heartbeat timeout"));
                    await channel.CloseAsync();
                }

                _channelRegistry.RemoveChannel(session.DeviceUid);
                session.IsConnected = false;
                await _sessionStore.SaveSessionAsync(session);
                staleCount++;
            }
        }

        if (staleCount > 0)
        {
            _logger.LogInformation("Cleaned up {StaleCount} stale connections. Active: {ActiveCount}",
                staleCount, _channelRegistry.ActiveCount);
        }
    }
}
