using DotNetty.Buffers;
using DotNetty.Codecs;
using DotNetty.Transport.Channels;
using DotNettyTcp.Core.Models;

namespace DotNettyTcp.Core.Codecs;

/// <summary>
/// Encodes a DeviceMessage into the wire format.
/// Wire format: [MessageType:1][PayloadLength:4 big-endian][Payload:N]
///
/// DotNetty Concept — MessageToByteEncoder:
/// This is an outbound handler. When you call channel.WriteAndFlushAsync(msg),
/// DotNetty walks the pipeline from tail to head looking for outbound handlers.
/// This encoder converts our high-level DeviceMessage object into raw bytes
/// that can be sent over the TCP socket.
/// </summary>
public class DeviceMessageEncoder : MessageToByteEncoder<DeviceMessage>
{
    protected override void Encode(IChannelHandlerContext context, DeviceMessage message, IByteBuffer output)
    {
        // Write message type (1 byte)
        output.WriteByte((byte)message.Type);

        // Write payload length (4 bytes, big-endian)
        output.WriteInt(message.Payload.Length);

        // Write payload
        if (message.Payload.Length > 0)
        {
            output.WriteBytes(message.Payload);
        }
    }
}
