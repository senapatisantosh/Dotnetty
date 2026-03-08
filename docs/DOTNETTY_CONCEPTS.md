# DotNetty Core Concepts — A Staff Engineer's Guide

This document maps every DotNetty concept used in this project to the actual code. If you're new to DotNetty (or Netty), start here.

## What is DotNetty?

DotNetty is the .NET port of [Netty](https://netty.io/), the most widely-used asynchronous event-driven network framework in the Java/JVM world. It provides:

- Non-blocking I/O (NIO) for high-throughput networking
- A pipeline-based handler architecture for protocol processing
- Built-in support for TLS, codecs, and common protocols
- Thread-safe, high-performance buffer management

## Concept Map

```mermaid
mindmap
  root((DotNetty))
    Bootstrap
      ServerBootstrap
        Binds to port
        Configures child channels
      Bootstrap (Client)
        Connects to remote
    EventLoopGroup
      Boss Group
        Accepts connections
        1 thread typical
      Worker Group
        Handles I/O
        CPU × 2 threads
    Channel
      Represents a connection
      Has a Pipeline
      Has Attributes
      Lifecycle events
    Pipeline
      Ordered handler chain
      Inbound handlers
      Outbound handlers
    Handlers
      ChannelHandlerAdapter
      SimpleChannelInboundHandler
      MessageToByteEncoder
      ByteToMessageDecoder
    Buffer
      IByteBuffer
      Pooled allocation
      Reference counting
```

---

## 1. ServerBootstrap — Starting the Server

**File:** `src/DotNettyTcp.Server/TcpServer/DotNettyTcpServer.cs`

```csharp
var bootstrap = new ServerBootstrap();
bootstrap
    .Group(_bossGroup, _workerGroup)           // Thread pools
    .Channel<TcpServerSocketChannel>()          // NIO socket type
    .Option(ChannelOption.SoBacklog, 1024)      // Server socket options
    .ChildOption(ChannelOption.TcpNodelay, true) // Child channel options
    .ChildHandler(new ActionChannelInitializer<IChannel>(channel =>
    {
        ConfigurePipeline(channel.Pipeline);    // Set up handler chain
    }));

_serverChannel = await bootstrap.BindAsync(IPAddress.Parse("0.0.0.0"), port);
```

### What's happening:

| Method | Purpose |
|--------|---------|
| `.Group(boss, worker)` | Assign event loop groups for accept and I/O |
| `.Channel<TcpServerSocketChannel>()` | Use non-blocking TCP server socket |
| `.Option(...)` | Configure the **server** socket (accept queue) |
| `.ChildOption(...)` | Configure **each accepted** client socket |
| `.ChildHandler(...)` | Define the pipeline for each new connection |
| `.BindAsync(...)` | Start listening on the port |

---

## 2. EventLoopGroup — Thread Pools

**File:** `src/DotNettyTcp.Server/TcpServer/DotNettyTcpServer.cs`

```csharp
_bossGroup = new MultithreadEventLoopGroup(1);   // 1 thread for accepting
_workerGroup = new MultithreadEventLoopGroup();    // Default: CPU cores × 2
```

```mermaid
graph TD
    subgraph "Boss EventLoopGroup"
        B1[Accept Thread]
    end

    subgraph "Worker EventLoopGroup"
        W1[I/O Thread 1]
        W2[I/O Thread 2]
        W3[I/O Thread N]
    end

    CLIENT[New Connection] --> B1
    B1 -->|"Register channel"| W1
    B1 -->|"Register channel"| W2
    B1 -->|"Register channel"| W3

    W1 -->|"Read/Write"| CH1[Channel A]
    W1 -->|"Read/Write"| CH2[Channel B]
    W2 -->|"Read/Write"| CH3[Channel C]
    W3 -->|"Read/Write"| CH4[Channel D]
```

**Key insight:** Each channel is permanently assigned to one event loop thread. This means handler code for a single channel never runs concurrently — **no locks needed** within a handler.

---

## 3. Channel — A TCP Connection

A Channel represents one TCP connection. It holds:
- The underlying socket
- The pipeline (handler chain)
- Attributes (cross-handler data)
- State (active, registered, open)

```mermaid
classDiagram
    class IChannel {
        +Id : IChannelId
        +Pipeline : IChannelPipeline
        +RemoteAddress : EndPoint
        +Active : bool
        +WriteAndFlushAsync(msg)
        +CloseAsync()
        +GetAttribute~T~(key)
    }

    class IChannelPipeline {
        +AddLast(name, handler)
        +Get~T~() : T
        +Remove(name)
    }

    class IAttribute~T~ {
        +Get() : T
        +Set(value)
    }

    IChannel --> IChannelPipeline
    IChannel --> IAttribute
```

**In our code:**
```csharp
// Store data in channel attributes (accessible by any handler)
context.Channel.GetAttribute(ChannelAttributes.DeviceUid).Set(deviceUid);

// Send a message through the pipeline (outbound: handler → encoder → TLS → wire)
ctx.WriteAndFlushAsync(DeviceMessage.HeartbeatAck());

// Close the connection
ctx.CloseAsync();
```

---

## 4. ChannelPipeline — The Handler Chain

**File:** `src/DotNettyTcp.Server/TcpServer/DotNettyTcpServer.cs` (`ConfigurePipeline` method)

The pipeline is an ordered list of handlers. Events flow through them in order:

```mermaid
graph LR
    subgraph "Pipeline (per channel)"
        direction LR
        A["tls<br/>(TlsHandler)"]
        B["cert-capture<br/>(CertCapture)"]
        C["mtls-verify<br/>(mTLS)"]
        D["decoder<br/>(ByteToMessage)"]
        E["encoder<br/>(MessageToByte)"]
        F["handler<br/>(Business)"]
    end

    IN[Inbound bytes] -->|"→"| A --> B --> C --> D --> F
    F -->|"←"| E --> A --> OUT[Outbound bytes]
```

```csharp
pipeline.AddLast("tls", new TlsHandler(...));              // Position 1
pipeline.AddLast("cert-capture", new CertCaptureHandler());// Position 2
pipeline.AddLast("mtls-verify", new MtlsVerifyHandler());  // Position 3
pipeline.AddLast("decoder", new DeviceMessageDecoder());    // Position 4
pipeline.AddLast("encoder", new DeviceMessageEncoder());    // Position 5
pipeline.AddLast("handler", new DeviceConnectionHandler()); // Position 6
```

**Why order matters:**
- `TlsHandler` must be first — it decrypts bytes before other handlers see them
- Decoder must come before the business handler — it converts bytes to messages
- Encoder must be in the pipeline — it converts messages to bytes on the way out

---

## 5. ByteToMessageDecoder — Handling TCP Framing

**File:** `src/DotNettyTcp.Core/Codecs/DeviceMessageDecoder.cs`

TCP is a **stream** protocol — it delivers bytes, not messages. A single message might arrive across multiple TCP segments, or multiple messages might arrive in one segment.

```mermaid
graph LR
    subgraph "TCP Reality"
        SEG1["Segment 1: [01 00 00 00 05 48 65"]
        SEG2["Segment 2: [6C 6C 6F]"]
    end

    subgraph "What we want"
        MSG["Message: type=0x01, payload='Hello'"]
    end

    SEG1 --> DECODER[ByteToMessage<br/>Decoder]
    SEG2 --> DECODER
    DECODER --> MSG
```

```csharp
protected override void Decode(IChannelHandlerContext context, IByteBuffer input, List<object> output)
{
    // Not enough bytes for a header? Wait for more.
    if (input.ReadableBytes < ProtocolConstants.HeaderSize)
        return;

    input.MarkReaderIndex();  // Save position in case we need to rollback

    byte typeByte = input.ReadByte();       // Read 1 byte
    int payloadLength = input.ReadInt();     // Read 4 bytes (big-endian)

    // Not enough bytes for the full payload? Rollback and wait.
    if (input.ReadableBytes < payloadLength)
    {
        input.ResetReaderIndex();
        return;
    }

    // Full frame available — read payload and emit message
    byte[] payload = new byte[payloadLength];
    input.ReadBytes(payload, 0, payloadLength);
    output.Add(new DeviceMessage { Type = (MessageType)typeByte, Payload = payload });
}
```

**Key pattern:** `MarkReaderIndex()` + `ResetReaderIndex()` — if we don't have enough bytes, we "put them back" and DotNetty will call us again when more arrive.

---

## 6. MessageToByteEncoder — Serializing Messages

**File:** `src/DotNettyTcp.Core/Codecs/DeviceMessageEncoder.cs`

The reverse of the decoder — converts our high-level `DeviceMessage` into wire bytes.

```csharp
protected override void Encode(IChannelHandlerContext context, DeviceMessage message, IByteBuffer output)
{
    output.WriteByte((byte)message.Type);      // 1 byte
    output.WriteInt(message.Payload.Length);     // 4 bytes (big-endian)
    output.WriteBytes(message.Payload);          // N bytes
}
```

This handler is **outbound** — it only activates when you call `WriteAndFlushAsync()`.

---

## 7. SimpleChannelInboundHandler — Business Logic

**File:** `src/DotNettyTcp.Server/Handlers/DeviceConnectionHandler.cs`

```csharp
public class DeviceConnectionHandler : SimpleChannelInboundHandler<DeviceMessage>
{
    protected override void ChannelRead0(IChannelHandlerContext ctx, DeviceMessage msg)
    {
        // Only called with DeviceMessage objects (from decoder)
        // Reference counting handled automatically
    }
}
```

`SimpleChannelInboundHandler<T>` does two things:
1. **Type filtering** — only passes messages of type `T` to your handler
2. **Reference counting** — automatically releases the message after `ChannelRead0`

---

## 8. Handler Lifecycle Events

```mermaid
stateDiagram-v2
    [*] --> ChannelRegistered: Channel created
    ChannelRegistered --> ChannelActive: Bound and ready
    ChannelActive --> ChannelRead: Data available
    ChannelRead --> ChannelReadComplete: Batch done
    ChannelReadComplete --> ChannelRead: More data
    ChannelActive --> ChannelInactive: Connection closed
    ChannelInactive --> ChannelUnregistered: Cleanup
    ChannelUnregistered --> [*]

    ChannelActive --> ExceptionCaught: Error
    ChannelRead --> ExceptionCaught: Error
    ExceptionCaught --> ChannelInactive: Close on error
```

| Event | When | Our Usage |
|-------|------|-----------|
| `ChannelActive` | Connection is ready | Extract device UID, log connection |
| `ChannelRead0` | Message decoded | Route to registration/heartbeat/data handlers |
| `ChannelInactive` | Connection closed | Update Redis session, remove from registry |
| `ExceptionCaught` | Error occurred | Log error, close channel |
| `UserEventTriggered` | Custom event | TLS handshake completion notification |

---

## 9. IByteBuffer — DotNetty's Buffer

DotNetty uses `IByteBuffer` instead of `byte[]` for performance:

```mermaid
graph LR
    subgraph "IByteBuffer"
        direction LR
        RI[ReaderIndex] --> DATA[Readable Bytes]
        DATA --> WI[WriterIndex]
        WI --> CAP[Writable Bytes]
        CAP --> MC[Max Capacity]
    end
```

- **Pooled** — buffers are reused, reducing GC pressure
- **Dual index** — separate reader and writer indexes (no `position` flipping like `ByteBuffer`)
- **Reference counted** — must be released when done (SimpleChannelInboundHandler does this for you)
- **Composite buffers** — zero-copy merging of multiple buffers

---

## 10. Client Bootstrap

**File:** `src/DotNettyTcp.DeviceSimulator/Program.cs`

```csharp
var bootstrap = new Bootstrap();
bootstrap
    .Group(new MultithreadEventLoopGroup(1))  // Single thread for client
    .Channel<TcpSocketChannel>()               // Client TCP socket
    .Option(ChannelOption.TcpNodelay, true)
    .Handler(new ActionChannelInitializer<IChannel>(channel =>
    {
        channel.Pipeline.AddLast("tls", new TlsHandler(...));  // mTLS client side
        channel.Pipeline.AddLast("decoder", new DeviceMessageDecoder());
        channel.Pipeline.AddLast("encoder", new DeviceMessageEncoder());
        channel.Pipeline.AddLast("handler", new DeviceSimulatorHandler());
    }));

var channel = await bootstrap.ConnectAsync(endpoint);
```

Note: Client uses `Bootstrap` (not `ServerBootstrap`) and `.ConnectAsync()` (not `.BindAsync()`).

---

## Summary: How It All Fits Together

```mermaid
graph TB
    subgraph "1. Startup"
        BOOT[ServerBootstrap] --> BIND[Bind port 8899]
        BIND --> BOSS[Boss EventLoop<br/>Listening...]
    end

    subgraph "2. New Connection"
        BOSS --> ACCEPT[Accept TCP connection]
        ACCEPT --> WORKER[Assign to Worker thread]
        WORKER --> INIT[Initialize Pipeline<br/>TLS→CertCapture→mTLS→Decoder→Encoder→Handler]
    end

    subgraph "3. TLS + mTLS"
        INIT --> TLS_HS[TLS Handshake]
        TLS_HS --> CERT_V[Validate Client Certificate]
        CERT_V --> UID[Extract Device UID]
    end

    subgraph "4. Message Processing"
        UID --> DECODE[Decode bytes → DeviceMessage]
        DECODE --> ROUTE{Message Type?}
        ROUTE -->|Register| REG_H[Create Redis session]
        ROUTE -->|Heartbeat| HB_H[Update timestamp]
        ROUTE -->|Data| DATA_H[Process + ACK]
        ROUTE -->|Disconnect| DISC_H[Cleanup + Close]
    end

    subgraph "5. Full Duplex"
        API[HTTP API] --> PUSH[Server → Device push]
        PUSH --> ENCODE[Encode DeviceMessage → bytes]
        ENCODE --> TLS_E[TLS encrypt]
        TLS_E --> WIRE[Send over TCP]
    end
```
