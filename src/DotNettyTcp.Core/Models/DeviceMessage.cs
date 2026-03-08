namespace DotNettyTcp.Core.Models;

/// <summary>
/// Represents a framed message exchanged between device and server.
/// Wire format: [MessageType:1][PayloadLength:4][Payload:N]
/// </summary>
public class DeviceMessage
{
    public MessageType Type { get; set; }
    public byte[] Payload { get; set; } = Array.Empty<byte>();

    public static DeviceMessage Heartbeat() =>
        new() { Type = MessageType.Heartbeat, Payload = Array.Empty<byte>() };

    public static DeviceMessage HeartbeatAck() =>
        new() { Type = MessageType.HeartbeatAck, Payload = Array.Empty<byte>() };

    public static DeviceMessage Data(byte[] data) =>
        new() { Type = MessageType.Data, Payload = data };

    public static DeviceMessage Register(string deviceUid) =>
        new() { Type = MessageType.Register, Payload = System.Text.Encoding.UTF8.GetBytes(deviceUid) };

    public static DeviceMessage RegisterAck() =>
        new() { Type = MessageType.RegisterAck, Payload = Array.Empty<byte>() };

    public static DeviceMessage Disconnect(string reason) =>
        new() { Type = MessageType.Disconnect, Payload = System.Text.Encoding.UTF8.GetBytes(reason) };
}

public enum MessageType : byte
{
    Heartbeat = 0x01,
    HeartbeatAck = 0x02,
    Register = 0x03,
    RegisterAck = 0x04,
    Data = 0x10,
    DataAck = 0x11,
    Command = 0x20,
    CommandResponse = 0x21,
    Disconnect = 0xFF
}
