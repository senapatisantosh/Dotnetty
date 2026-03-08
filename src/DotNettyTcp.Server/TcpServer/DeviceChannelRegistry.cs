using System.Collections.Concurrent;
using DotNetty.Transport.Channels;
using DotNettyTcp.Core.Models;
using Microsoft.Extensions.Logging;

namespace DotNettyTcp.Server.TcpServer;

/// <summary>
/// In-memory registry of active device channels.
/// This is the "phone book" — given a device UID, you can look up its channel
/// and send messages to it (full-duplex: server → device push).
///
/// Why in-memory and not Redis?
/// - DotNetty channels are in-process objects — they can't be serialized
/// - Redis stores session metadata; this stores live channel references
/// - If the server restarts, channels are lost anyway (devices reconnect)
///
/// Thread-safe: uses ConcurrentDictionary since channels are added/removed
/// from different DotNetty event loop threads.
/// </summary>
public class DeviceChannelRegistry
{
    private readonly ConcurrentDictionary<string, IChannel> _channels = new();
    private readonly ILogger<DeviceChannelRegistry> _logger;

    public DeviceChannelRegistry(ILogger<DeviceChannelRegistry> logger)
    {
        _logger = logger;
    }

    public void AddChannel(string deviceUid, IChannel channel)
    {
        // If device already has a channel (reconnection), close the old one
        if (_channels.TryGetValue(deviceUid, out var existing) && existing.Id != channel.Id)
        {
            _logger.LogInformation("Replacing channel for device {DeviceUid}: old={OldChannel}, new={NewChannel}",
                deviceUid, existing.Id, channel.Id);
            existing.CloseAsync();
        }

        _channels[deviceUid] = channel;
    }

    public void RemoveChannel(string deviceUid)
    {
        _channels.TryRemove(deviceUid, out _);
    }

    public IChannel? GetChannel(string deviceUid)
    {
        _channels.TryGetValue(deviceUid, out var channel);
        return channel?.Active == true ? channel : null;
    }

    /// <summary>
    /// Send a message to a specific device by its UID.
    /// Returns false if the device is not connected.
    /// </summary>
    public async Task<bool> SendToDeviceAsync(string deviceUid, DeviceMessage message)
    {
        var channel = GetChannel(deviceUid);
        if (channel == null)
        {
            _logger.LogWarning("Cannot send to device {DeviceUid}: not connected", deviceUid);
            return false;
        }

        await channel.WriteAndFlushAsync(message);
        return true;
    }

    /// <summary>
    /// Broadcast a message to all connected devices.
    /// </summary>
    public async Task BroadcastAsync(DeviceMessage message)
    {
        foreach (var (uid, channel) in _channels)
        {
            if (channel.Active)
            {
                await channel.WriteAndFlushAsync(message);
            }
        }
    }

    public int ActiveCount => _channels.Count(kv => kv.Value.Active);

    public IReadOnlyList<string> GetConnectedDeviceUids() =>
        _channels.Where(kv => kv.Value.Active).Select(kv => kv.Key).ToList();
}
