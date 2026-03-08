# Wire Protocol Specification

## Frame Format

All messages between device and server follow a simple binary framing protocol:

```
┌──────────────┬────────────────────┬─────────────────────┐
│ Message Type │   Payload Length   │       Payload       │
│   (1 byte)   │  (4 bytes, BE)     │    (0..N bytes)     │
└──────────────┴────────────────────┴─────────────────────┘
```

| Field | Size | Encoding | Description |
|-------|------|----------|-------------|
| Message Type | 1 byte | Unsigned integer | Identifies the message purpose |
| Payload Length | 4 bytes | Big-endian unsigned int | Size of the payload in bytes |
| Payload | 0 to 1,048,576 bytes | Raw bytes | Message-specific data |

**Maximum frame size:** 1 MB (1,048,576 bytes) payload. Frames exceeding this are rejected with `TooLongFrameException`.

**Header size:** 5 bytes (1 + 4) — minimum bytes needed before the decoder can determine frame length.

## Message Types

```mermaid
graph LR
    subgraph "Device → Server"
        HB[0x01 Heartbeat]
        REG[0x03 Register]
        DATA_D[0x10 Data]
        CMDRESP[0x21 CommandResponse]
        DISC[0xFF Disconnect]
    end

    subgraph "Server → Device"
        HBA[0x02 HeartbeatAck]
        REGA[0x04 RegisterAck]
        DATAA[0x11 DataAck]
        DATA_S[0x10 Data]
        CMD[0x20 Command]
        DISCS[0xFF Disconnect]
    end

    subgraph "Bidirectional"
        DATA_BI[0x10 Data]
        DISC_BI[0xFF Disconnect]
    end
```

| Type | Hex | Direction | Payload | Description |
|------|-----|-----------|---------|-------------|
| Heartbeat | `0x01` | Device → Server | Empty | Keep-alive ping |
| HeartbeatAck | `0x02` | Server → Device | Empty | Keep-alive pong |
| Register | `0x03` | Device → Server | UTF-8 device UID | Device announces its identity |
| RegisterAck | `0x04` | Server → Device | Empty | Server confirms registration |
| Data | `0x10` | Bidirectional | Raw bytes | Application data payload |
| DataAck | `0x11` | Bidirectional | Raw bytes (echo) | Acknowledges received data |
| Command | `0x20` | Server → Device | UTF-8 command string | Server sends command to device |
| CommandResponse | `0x21` | Device → Server | UTF-8 response | Device responds to command |
| Disconnect | `0xFF` | Bidirectional | UTF-8 reason (optional) | Graceful disconnection |

## Protocol Flow

### Registration

```mermaid
sequenceDiagram
    participant D as Device
    participant S as Server

    Note over D,S: After mTLS handshake completes

    D->>S: Register [0x03] + UTF-8("DEVICE-0001")
    Note over S: Verify UID matches certificate CN
    Note over S: Create session in Redis
    Note over S: Add to channel registry
    S->>D: RegisterAck [0x04] + (empty)
```

**Security check:** The server compares the UID in the Register message with the CN from the client certificate. If they don't match, the connection is rejected. This prevents a device with certificate `CN=DEVICE-0001` from claiming to be `DEVICE-0002`.

### Heartbeat

```mermaid
sequenceDiagram
    participant D as Device
    participant S as Server

    loop Every 30 seconds
        D->>S: Heartbeat [0x01] + (empty)
        Note over S: Update lastHeartbeatUtc in Redis
        S->>D: HeartbeatAck [0x02] + (empty)
    end

    Note over S: If no heartbeat for 90s → timeout
    S->>D: Disconnect [0xFF] + "Heartbeat timeout"
    Note over S: Close channel, mark session disconnected
```

**Parameters:**
- Heartbeat interval: **30 seconds** (configured in `ProtocolConstants`)
- Heartbeat timeout: **90 seconds** (3 missed heartbeats)

### Data Exchange (Full Duplex)

```mermaid
sequenceDiagram
    participant D as Device
    participant S as Server

    Note over D,S: Device sends telemetry
    D->>S: Data [0x10] + JSON bytes
    Note over S: Process data, increment counters
    S->>D: DataAck [0x11] + echo bytes

    Note over D,S: Server pushes command
    S->>D: Command [0x20] + "firmware-update"
    D->>S: CommandResponse [0x21] + "ACK:firmware-update"

    Note over D,S: Server pushes data
    S->>D: Data [0x10] + config bytes
    D->>S: DataAck [0x11] + echo bytes
```

### Graceful Disconnect

```mermaid
sequenceDiagram
    participant D as Device
    participant S as Server

    D->>S: Disconnect [0xFF] + "Simulator shutdown"
    Note over S: Remove from channel registry
    Note over S: Mark session disconnected in Redis
    Note over S: Close TCP channel
```

## Example Wire Bytes

### Register message for "DEVICE-0001"

```
Hex: 03 00 00 00 0B 44 45 56 49 43 45 2D 30 30 30 31
     ── ──────────── ──────────────────────────────────
     │  │             └─ Payload: "DEVICE-0001" (11 bytes, UTF-8)
     │  └─ Length: 11 (0x0000000B, big-endian)
     └─ Type: Register (0x03)
```

### Heartbeat message (no payload)

```
Hex: 01 00 00 00 00
     ── ────────────
     │  └─ Length: 0
     └─ Type: Heartbeat (0x01)
```

### Data message with JSON telemetry

```
Hex: 10 00 00 00 2F 7B 22 74 65 6D 70 65 72 61 74 75 72 65 22 3A 32 35 ...
     ── ──────────── ──────────────────────────────────────────────────────
     │  │             └─ Payload: {"temperature":25,...}
     │  └─ Length: 47 (0x0000002F)
     └─ Type: Data (0x10)
```

## Frame Reassembly

TCP is a byte stream — frames may arrive fragmented or coalesced. The `DeviceMessageDecoder` handles this:

```mermaid
graph TD
    A[Bytes arrive] --> B{ReadableBytes >= 5?}
    B -->|No| WAIT1[Wait for more bytes]
    B -->|Yes| C[Read type + length]
    C --> D{ReadableBytes >= length?}
    D -->|No| E[Reset reader index]
    E --> WAIT2[Wait for more bytes]
    D -->|Yes| F[Read payload]
    F --> G[Emit DeviceMessage]
    G --> B

    style WAIT1 fill:#fff3e0
    style WAIT2 fill:#fff3e0
    style G fill:#c8e6c9
```

This is the standard **length-prefix framing** pattern in DotNetty. Alternative approaches:
- **Delimiter-based:** `DelimiterBasedFrameDecoder` — uses a byte pattern (e.g., `\n`) to split frames
- **Fixed-length:** `FixedLengthFrameDecoder` — every frame is exactly N bytes
- **Length-field:** `LengthFieldBasedFrameDecoder` — DotNetty's built-in version of what we wrote manually
