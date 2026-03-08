namespace DotNettyTcp.Core.Protocol;

/// <summary>
/// Wire protocol constants.
/// Frame layout: [MessageType:1 byte][PayloadLength:4 bytes big-endian][Payload:N bytes]
/// Maximum frame size is capped to prevent unbounded memory allocation.
/// </summary>
public static class ProtocolConstants
{
    public const int HeaderSize = 5; // 1 byte type + 4 bytes length
    public const int MaxFrameSize = 1024 * 1024; // 1 MB max payload
    public const int HeartbeatIntervalSeconds = 30;
    public const int HeartbeatTimeoutSeconds = 90;
    public const int DefaultServerPort = 8899;
    public const string DefaultServerHost = "0.0.0.0";
}
