using System.Text.Json;
using DotNettyTcp.Core.Models;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DotNettyTcp.Core.Session;

/// <summary>
/// Redis-backed implementation of the device session store.
///
/// Why Redis?
/// - Sessions survive server restarts (persistence)
/// - Multiple server instances share session state (horizontal scaling)
/// - Built-in TTL support for automatic cleanup of stale sessions
/// - Atomic operations prevent race conditions with concurrent access
/// - Sub-millisecond latency for session lookups
///
/// Redis Key Schema:
///   device:session:{deviceUid}   → JSON hash of DeviceSession
///   device:sessions:active       → Set of active device UIDs (for fast enumeration)
/// </summary>
public class RedisDeviceSessionStore : IDeviceSessionStore
{
    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisDeviceSessionStore> _logger;
    private readonly TimeSpan _sessionTtl = TimeSpan.FromHours(24);

    private const string SessionKeyPrefix = "device:session:";
    private const string ActiveSessionsSetKey = "device:sessions:active";

    public RedisDeviceSessionStore(IConnectionMultiplexer redis, ILogger<RedisDeviceSessionStore> logger)
    {
        _redis = redis;
        _logger = logger;
    }

    public async Task<DeviceSession?> GetSessionAsync(string deviceUid)
    {
        var db = _redis.GetDatabase();
        string key = SessionKeyPrefix + deviceUid;

        RedisValue value = await db.StringGetAsync(key);
        if (value.IsNullOrEmpty)
            return null;

        return JsonSerializer.Deserialize<DeviceSession>(value.ToString());
    }

    public async Task SaveSessionAsync(DeviceSession session)
    {
        var db = _redis.GetDatabase();
        string key = SessionKeyPrefix + session.DeviceUid;
        string json = JsonSerializer.Serialize(session);

        // Use a transaction to atomically save session and add to active set
        var transaction = db.CreateTransaction();
        _ = transaction.StringSetAsync(key, json, _sessionTtl);

        if (session.IsConnected)
            _ = transaction.SetAddAsync(ActiveSessionsSetKey, session.DeviceUid);
        else
            _ = transaction.SetRemoveAsync(ActiveSessionsSetKey, session.DeviceUid);

        await transaction.ExecuteAsync();

        _logger.LogDebug("Saved session for device {DeviceUid}, Connected={IsConnected}",
            session.DeviceUid, session.IsConnected);
    }

    public async Task RemoveSessionAsync(string deviceUid)
    {
        var db = _redis.GetDatabase();
        string key = SessionKeyPrefix + deviceUid;

        var transaction = db.CreateTransaction();
        _ = transaction.KeyDeleteAsync(key);
        _ = transaction.SetRemoveAsync(ActiveSessionsSetKey, deviceUid);
        await transaction.ExecuteAsync();

        _logger.LogInformation("Removed session for device {DeviceUid}", deviceUid);
    }

    public async Task UpdateHeartbeatAsync(string deviceUid)
    {
        var existing = await GetSessionAsync(deviceUid);
        if (existing != null)
        {
            existing.LastHeartbeatUtc = DateTime.UtcNow;
            await SaveSessionAsync(existing);
        }
    }

    public async Task IncrementMessagesSentAsync(string deviceUid)
    {
        var existing = await GetSessionAsync(deviceUid);
        if (existing != null)
        {
            existing.TotalMessagesSent++;
            await SaveSessionAsync(existing);
        }
    }

    public async Task IncrementMessagesReceivedAsync(string deviceUid)
    {
        var existing = await GetSessionAsync(deviceUid);
        if (existing != null)
        {
            existing.TotalMessagesReceived++;
            await SaveSessionAsync(existing);
        }
    }

    public async Task<IReadOnlyList<DeviceSession>> GetAllSessionsAsync()
    {
        var db = _redis.GetDatabase();
        var members = await db.SetMembersAsync(ActiveSessionsSetKey);
        var sessions = new List<DeviceSession>();

        foreach (var member in members)
        {
            var session = await GetSessionAsync(member.ToString());
            if (session != null)
                sessions.Add(session);
        }

        return sessions;
    }

    public async Task<int> GetActiveConnectionCountAsync()
    {
        var db = _redis.GetDatabase();
        return (int)await db.SetLengthAsync(ActiveSessionsSetKey);
    }
}
