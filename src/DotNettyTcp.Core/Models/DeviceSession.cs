using System.Text.Json.Serialization;

namespace DotNettyTcp.Core.Models;

/// <summary>
/// Represents a connected device session tracked in Redis.
/// Each device is identified by a unique UID extracted from its client certificate.
/// </summary>
public class DeviceSession
{
    [JsonPropertyName("deviceUid")]
    public string DeviceUid { get; set; } = string.Empty;

    [JsonPropertyName("channelId")]
    public string ChannelId { get; set; } = string.Empty;

    [JsonPropertyName("remoteEndpoint")]
    public string RemoteEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("certificateThumbprint")]
    public string CertificateThumbprint { get; set; } = string.Empty;

    [JsonPropertyName("certificateSubject")]
    public string CertificateSubject { get; set; } = string.Empty;

    [JsonPropertyName("connectedAtUtc")]
    public DateTime ConnectedAtUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("lastHeartbeatUtc")]
    public DateTime LastHeartbeatUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("isConnected")]
    public bool IsConnected { get; set; }

    [JsonPropertyName("reconnectCount")]
    public int ReconnectCount { get; set; }

    [JsonPropertyName("totalMessagesSent")]
    public long TotalMessagesSent { get; set; }

    [JsonPropertyName("totalMessagesReceived")]
    public long TotalMessagesReceived { get; set; }
}
