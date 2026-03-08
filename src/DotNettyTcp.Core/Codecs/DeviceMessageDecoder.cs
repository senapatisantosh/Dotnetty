using DotNetty.Buffers;
using DotNetty.Codecs;
using DotNetty.Transport.Channels;
using DotNettyTcp.Core.Models;
using DotNettyTcp.Core.Protocol;

namespace DotNettyTcp.Core.Codecs;

/// <summary>
/// Decodes raw bytes from the wire into DeviceMessage objects.
///
/// DotNetty Concept — ByteToMessageDecoder:
/// This is an inbound handler. When bytes arrive from the TCP socket, DotNetty
/// calls Decode(). The decoder accumulates bytes in the input buffer. We check
/// if enough bytes have arrived to form a complete frame (header + payload).
/// If not, we reset the reader index and wait for more data — DotNetty will
/// call us again when more bytes arrive.
///
/// This handles TCP's stream nature: a single message might arrive across
/// multiple TCP segments, or multiple messages might arrive in one segment.
/// The decoder correctly reassembles frames regardless.
/// </summary>
public class DeviceMessageDecoder : ByteToMessageDecoder
{
    protected override void Decode(IChannelHandlerContext context, IByteBuffer input, List<object> output)
    {
        // Need at least the header to determine frame size
        if (input.ReadableBytes < ProtocolConstants.HeaderSize)
            return;

        // Mark reader index so we can reset if frame is incomplete
        input.MarkReaderIndex();

        // Read message type (1 byte)
        byte typeByte = input.ReadByte();
        if (!Enum.IsDefined(typeof(MessageType), typeByte))
        {
            throw new CodecException($"Unknown message type: 0x{typeByte:X2}");
        }

        // Read payload length (4 bytes, big-endian)
        int payloadLength = input.ReadInt();
        if (payloadLength < 0 || payloadLength > ProtocolConstants.MaxFrameSize)
        {
            throw new TooLongFrameException($"Payload length {payloadLength} exceeds max {ProtocolConstants.MaxFrameSize}");
        }

        // Check if complete payload has arrived
        if (input.ReadableBytes < payloadLength)
        {
            // Not enough data yet — reset and wait for more bytes
            input.ResetReaderIndex();
            return;
        }

        // Read payload
        byte[] payload = new byte[payloadLength];
        if (payloadLength > 0)
        {
            input.ReadBytes(payload, 0, payloadLength);
        }

        // Emit decoded message to the next handler in the pipeline
        output.Add(new DeviceMessage
        {
            Type = (MessageType)typeByte,
            Payload = payload
        });
    }
}
