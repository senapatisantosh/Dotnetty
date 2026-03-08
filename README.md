# DotNetty TCP Server with mTLS — Device-to-Server Communication

A production-ready TCP server built with **DotNetty** (the .NET port of Netty) featuring **mutual TLS (mTLS)** authentication, **Redis-backed session management**, and a **full-duplex binary protocol** for IoT device communication.

This project is designed as a learning reference for staff engineers new to DotNetty, demonstrating every core concept through working code with detailed inline documentation.

## Architecture Overview

```mermaid
graph TB
    subgraph "Device Fleet (1000+ devices)"
        D1[Device DEVICE-0001<br/>Console App + mTLS Cert]
        D2[Device DEVICE-0002<br/>Console App + mTLS Cert]
        DN[Device DEVICE-N<br/>Console App + mTLS Cert]
    end

    subgraph "TCP Server (ASP.NET Core Host)"
        subgraph "DotNetty Pipeline (per connection)"
            TLS[TlsHandler<br/>TLS 1.2/1.3 Encryption]
            CC[CertCapture Handler<br/>Extract Client Cert]
            MTLS[mTLS Verification<br/>Validate CA Chain + Extract UID]
            DEC[Message Decoder<br/>Bytes → DeviceMessage]
            ENC[Message Encoder<br/>DeviceMessage → Bytes]
            BIZ[Connection Handler<br/>Business Logic]
        end

        API[HTTP API Endpoints<br/>Management & Monitoring]
        REG[Channel Registry<br/>In-Memory Device Lookup]
        HBM[Heartbeat Monitor<br/>Stale Connection Cleanup]
    end

    subgraph "Infrastructure"
        REDIS[(Redis<br/>Session Store)]
        CERTS[Certificate Store<br/>CA + Server + Device Certs]
    end

    D1 -->|"TCP + mTLS"| TLS
    D2 -->|"TCP + mTLS"| TLS
    DN -->|"TCP + mTLS"| TLS
    TLS --> CC --> MTLS --> DEC --> BIZ
    BIZ --> ENC --> TLS
    BIZ --> REG
    BIZ --> REDIS
    API --> REG
    API --> REDIS
    HBM --> REG
    HBM --> REDIS
    MTLS -.->|"Validate against"| CERTS
```

## Project Structure

```
DotNettyTcp/
├── DotNettyTcp.sln
├── README.md
├── docs/
│   ├── ARCHITECTURE.md         # Detailed architecture documentation
│   ├── DOTNETTY_CONCEPTS.md    # DotNetty concepts explained
│   └── PROTOCOL.md             # Wire protocol specification
├── certs/                      # Generated certificates (gitignored)
│   ├── ca.pfx
│   ├── server.pfx
│   └── device-DEVICE-XXXX.pfx
└── src/
    ├── DotNettyTcp.Core/           # Shared library
    │   ├── Models/                 # DeviceSession, DeviceMessage
    │   ├── Codecs/                 # Encoder/Decoder (wire protocol)
    │   ├── Certificates/           # Certificate generation & validation
    │   ├── Session/                # Redis session store
    │   └── Protocol/               # Protocol constants
    ├── DotNettyTcp.Server/         # TCP Server + HTTP API
    │   ├── TcpServer/              # Server bootstrap, channel registry
    │   ├── Pipeline/               # mTLS handlers, cert capture
    │   ├── Handlers/               # Business logic handlers
    │   └── HostedServices/         # Background services
    └── DotNettyTcp.DeviceSimulator/  # Device simulator console app
```

## Quick Start

### Prerequisites

- .NET 8.0 SDK
- Redis server (local or Docker)

### 1. Start Redis

```bash
docker run -d --name redis -p 6379:6379 redis:latest
```

### 2. Start the TCP Server

```bash
cd src/DotNettyTcp.Server
dotnet run
```

The server will:
- Generate CA, server, and sample device certificates in `/certs`
- Start the DotNetty TCP server on port **8899**
- Start the HTTP API on port **5000**
- Connect to Redis at `localhost:6379`

### 3. Start the Device Simulator

```bash
cd src/DotNettyTcp.DeviceSimulator
dotnet run
```

The simulator will:
- Load the device certificate from `/certs/device-DEVICE-0001.pfx`
- Connect to the server with mTLS
- Register, send heartbeats, and transmit telemetry data

### 4. Monitor via HTTP API

```bash
# Health check
curl http://localhost:5000/health

# List all connected devices
curl http://localhost:5000/api/devices

# Get specific device session
curl http://localhost:5000/api/devices/DEVICE-0001

# Send data to a device (server → device push)
curl -X POST http://localhost:5000/api/devices/DEVICE-0001/send \
  -d '{"command": "reboot"}'

# Broadcast to all devices
curl -X POST http://localhost:5000/api/devices/broadcast \
  -d '{"firmware": "v2.1"}'

# Generate a new device certificate
curl -X POST http://localhost:5000/api/certificates/device/DEVICE-0050
```

## Key Concepts Demonstrated

| Concept | Where | Description |
|---------|-------|-------------|
| **ServerBootstrap** | `DotNettyTcpServer.cs` | Configures and starts the server with boss/worker thread pools |
| **EventLoopGroup** | `DotNettyTcpServer.cs` | Boss group (accepts connections) + Worker group (handles I/O) |
| **ChannelPipeline** | `DotNettyTcpServer.cs` | Ordered chain of handlers processing I/O events |
| **TlsHandler** | Pipeline position 1 | DotNetty's built-in TLS/SSL support |
| **ByteToMessageDecoder** | `DeviceMessageDecoder.cs` | Converts raw bytes to typed messages (handles TCP framing) |
| **MessageToByteEncoder** | `DeviceMessageEncoder.cs` | Converts typed messages to raw bytes |
| **SimpleChannelInboundHandler** | `DeviceConnectionHandler.cs` | Type-safe inbound message handling |
| **AttributeKey** | `ChannelAttributes.cs` | Per-channel key-value store for cross-handler data sharing |
| **Channel Options** | `DotNettyTcpServer.cs` | TCP socket tuning (backlog, keepalive, nodelay) |
| **Full Duplex** | Both handlers | Server and device can send/receive simultaneously |

## Configuration

```json
{
  "Redis": {
    "ConnectionString": "localhost:6379"
  },
  "TcpServer": {
    "Port": 8899,
    "Host": "0.0.0.0"
  }
}
```

## Scaling to 1000+ Devices

The architecture is designed for scale:

1. **mTLS Layer is Generic** — validates any certificate signed by the CA, extracts UID from CN. Zero code changes for new devices.
2. **Redis Session Store** — sessions survive restarts, enable horizontal scaling across multiple server instances.
3. **Event Loop Threading** — DotNetty's non-blocking I/O handles thousands of connections on a few threads.
4. **Backlog Queue** — `SO_BACKLOG=1024` prevents connection drops during burst connections.
5. **Heartbeat Monitoring** — automatically cleans up stale connections to prevent resource leaks.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the full deep dive.
