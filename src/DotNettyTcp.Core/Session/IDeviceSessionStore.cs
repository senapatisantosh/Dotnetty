using DotNettyTcp.Core.Models;

namespace DotNettyTcp.Core.Session;

/// <summary>
/// Abstraction over the device session store.
/// Backed by Redis for distributed, persistent session tracking.
/// This enables the server to survive restarts and scale horizontally —
/// any server instance can look up any device's session from Redis.
/// </summary>
public interface IDeviceSessionStore
{
    Task<DeviceSession?> GetSessionAsync(string deviceUid);
    Task SaveSessionAsync(DeviceSession session);
    Task RemoveSessionAsync(string deviceUid);
    Task UpdateHeartbeatAsync(string deviceUid);
    Task IncrementMessagesSentAsync(string deviceUid);
    Task IncrementMessagesReceivedAsync(string deviceUid);
    Task<IReadOnlyList<DeviceSession>> GetAllSessionsAsync();
    Task<int> GetActiveConnectionCountAsync();
}
