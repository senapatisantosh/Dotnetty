# Architecture Deep Dive

## System Context

```mermaid
C4Context
    title System Context — DotNetty TCP Server
    Person(operator, "Operator", "Monitors devices via HTTP API")
    System(server, "TCP Server", "DotNetty + ASP.NET Core<br/>mTLS, Redis, Full-Duplex")
    System_Ext(devices, "Device Fleet", "1000+ IoT devices<br/>Console apps with mTLS certs")
    System_Ext(redis, "Redis", "Session state store")

    Rel(devices, server, "TCP + mTLS", "Port 8899")
    Rel(operator, server, "HTTP REST API", "Port 5000")
    Rel(server, redis, "Session CRUD", "Port 6379")
```

## Connection Lifecycle

This sequence shows the complete lifecycle of a device connection — from TCP handshake through mTLS verification to data exchange and graceful disconnection.

```mermaid
sequenceDiagram
    participant D as Device Simulator
    participant TLS as TlsHandler
    participant CC as CertCapture
    participant MTLS as mTLS Verifier
    participant DEC as Decoder
    participant BIZ as ConnectionHandler
    participant REG as ChannelRegistry
    participant REDIS as Redis

    Note over D,REDIS: Phase 1 — Connection & TLS Handshake
    D->>TLS: TCP Connect
    TLS->>D: ServerHello + Server Certificate
    D->>TLS: Client Certificate (device-XXXX.pfx)
    TLS->>TLS: TLS handshake complete
    TLS->>CC: TlsHandshakeCompletionEvent

    Note over D,REDIS: Phase 2 — mTLS Verification
    CC->>CC: Extract client cert from TlsHandler
    CC->>MTLS: Store cert in channel attributes
    MTLS->>MTLS: Validate cert chain against CA
    MTLS->>MTLS: Check Client Auth EKU
    MTLS->>MTLS: Extract device UID from CN
    MTLS->>BIZ: ChannelActive (UID in attributes)

    Note over D,REDIS: Phase 3 — Device Registration
    D->>DEC: Register(deviceUid) bytes
    DEC->>BIZ: DeviceMessage.Register
    BIZ->>REDIS: Check existing session
    BIZ->>REDIS: Save new session
    BIZ->>REG: Register channel
    BIZ->>D: RegisterAck

    Note over D,REDIS: Phase 4 — Steady State (Full Duplex)
    loop Every 30 seconds
        D->>BIZ: Heartbeat
        BIZ->>REDIS: Update heartbeat timestamp
        BIZ->>D: HeartbeatAck
    end

    D->>BIZ: Data (telemetry bytes)
    BIZ->>REDIS: Increment message count
    BIZ->>D: DataAck (echo)

    BIZ->>D: Data (server push)
    D->>BIZ: DataAck

    Note over D,REDIS: Phase 5 — Disconnection
    D->>BIZ: Disconnect("shutdown")
    BIZ->>REG: Remove channel
    BIZ->>REDIS: Mark session disconnected
    BIZ->>D: Close channel
```

## DotNetty Channel Pipeline

The pipeline is the heart of DotNetty. Every byte that enters or leaves a channel passes through an ordered chain of handlers.

```mermaid
graph LR
    subgraph "Inbound Flow (Device → Server)"
        direction LR
        I1[Raw TCP Bytes] --> I2[TlsHandler<br/>Decrypt]
        I2 --> I3[CertCapture<br/>Extract Cert]
        I3 --> I4[mTLS Verify<br/>Validate + UID]
        I4 --> I5[Decoder<br/>Bytes→Message]
        I5 --> I6[Handler<br/>Business Logic]
    end

    subgraph "Outbound Flow (Server → Device)"
        direction RL
        O1[Handler<br/>Business Logic] --> O2[Encoder<br/>Message→Bytes]
        O2 --> O3[TlsHandler<br/>Encrypt]
        O3 --> O4[Raw TCP Bytes]
    end

    style I1 fill:#e1f5fe
    style I6 fill:#c8e6c9
    style O1 fill:#c8e6c9
    style O4 fill:#e1f5fe
```

### Pipeline Handler Details

| Position | Handler | Direction | Responsibility |
|----------|---------|-----------|----------------|
| 1 | `TlsHandler` | Both | TLS 1.2/1.3 encryption/decryption, certificate exchange |
| 2 | `ClientCertificateCaptureHandler` | Inbound | Captures client certificate after TLS handshake |
| 3 | `MtlsVerificationHandler` | Inbound | Validates certificate chain, extracts device UID |
| 4 | `DeviceMessageDecoder` | Inbound | Frame reassembly: bytes → `DeviceMessage` objects |
| 5 | `DeviceMessageEncoder` | Outbound | Frame serialization: `DeviceMessage` → bytes |
| 6 | `DeviceConnectionHandler` | Inbound | Registration, heartbeat, data routing, session mgmt |

## mTLS Certificate Hierarchy

```mermaid
graph TD
    CA[🔐 CA Root Certificate<br/>CN=DotNettyTcp-CA<br/>RSA 4096-bit, 10-year validity<br/>Self-signed trust anchor]

    SERVER[🖥️ Server Certificate<br/>CN=localhost<br/>RSA 2048-bit, 2-year validity<br/>EKU: Server Authentication<br/>SAN: localhost, 127.0.0.1]

    D1[📱 Device DEVICE-0001<br/>CN=DEVICE-0001<br/>RSA 2048-bit, 1-year validity<br/>EKU: Client Authentication]

    D2[📱 Device DEVICE-0002<br/>CN=DEVICE-0002<br/>RSA 2048-bit, 1-year validity<br/>EKU: Client Authentication]

    DN[📱 Device DEVICE-N<br/>CN=DEVICE-N<br/>RSA 2048-bit, 1-year validity<br/>EKU: Client Authentication]

    CA -->|signs| SERVER
    CA -->|signs| D1
    CA -->|signs| D2
    CA -->|signs| DN

    style CA fill:#fff3e0
    style SERVER fill:#e3f2fd
    style D1 fill:#e8f5e9
    style D2 fill:#e8f5e9
    style DN fill:#e8f5e9
```

### mTLS Verification Flow

```mermaid
flowchart TD
    START[Client Certificate Received] --> EXPIRED{Certificate<br/>expired?}
    EXPIRED -->|Yes| REJECT1[❌ Reject: Certificate expired]
    EXPIRED -->|No| CHAIN{Build chain<br/>against CA?}
    CHAIN -->|Failed| REJECT2[❌ Reject: Not signed by trusted CA]
    CHAIN -->|Success| EKU{Has Client<br/>Auth EKU?}
    EKU -->|No| REJECT3[❌ Reject: Missing Client Auth EKU]
    EKU -->|Yes| CN{Extract UID<br/>from CN?}
    CN -->|Empty| REJECT4[❌ Reject: No device UID in CN]
    CN -->|Found| ACCEPT[✅ Accept: Store UID in channel attributes]

    style REJECT1 fill:#ffcdd2
    style REJECT2 fill:#ffcdd2
    style REJECT3 fill:#ffcdd2
    style REJECT4 fill:#ffcdd2
    style ACCEPT fill:#c8e6c9
```

## Redis Session Store Schema

```mermaid
erDiagram
    DEVICE_SESSION {
        string deviceUid PK "From certificate CN"
        string channelId "DotNetty channel ID"
        string remoteEndpoint "IP:Port"
        string certificateThumbprint "SHA-1 hash"
        string certificateSubject "Full X.509 subject"
        datetime connectedAtUtc "First connection time"
        datetime lastHeartbeatUtc "Last heartbeat received"
        boolean isConnected "Current connection state"
        int reconnectCount "Times reconnected"
        long totalMessagesSent "Server → Device count"
        long totalMessagesReceived "Device → Server count"
    }

    REDIS_KEYS {
        string session_key "device:session:{uid} → JSON"
        set active_set "device:sessions:active → UIDs"
    }

    DEVICE_SESSION ||--o{ REDIS_KEYS : "stored as"
```

### Why Redis?

| Feature | Benefit |
|---------|---------|
| **Persistence** | Sessions survive server restarts — devices don't need to re-register |
| **TTL** | Automatic cleanup of stale sessions (24-hour TTL) |
| **Atomic Transactions** | Session save + active set update happen atomically |
| **Low Latency** | Sub-millisecond lookups for session data during message processing |
| **Horizontal Scaling** | Multiple server instances share session state |

## Thread Model

```mermaid
graph TD
    subgraph "Boss EventLoopGroup (1 thread)"
        BOSS[Boss Thread<br/>Accept connections<br/>Create channels]
    end

    subgraph "Worker EventLoopGroup (CPU × 2 threads)"
        W1[Worker Thread 1<br/>Device-0001, Device-0005, ...]
        W2[Worker Thread 2<br/>Device-0002, Device-0006, ...]
        W3[Worker Thread 3<br/>Device-0003, Device-0007, ...]
        WN[Worker Thread N<br/>Device-0004, Device-0008, ...]
    end

    BOSS -->|"assigns channel"| W1
    BOSS -->|"assigns channel"| W2
    BOSS -->|"assigns channel"| W3
    BOSS -->|"assigns channel"| WN

    subgraph "Key Principle"
        NOTE[Each channel is bound to exactly<br/>one worker thread for its lifetime.<br/>No locking needed within a channel.]
    end
```

DotNetty's threading model:
1. **Boss group** (1 thread) — accepts new TCP connections
2. **Worker group** (CPU cores × 2 threads) — handles all I/O for accepted connections
3. Each channel is pinned to one worker thread — **no synchronization needed** within a handler
4. Worker threads use non-blocking I/O — one thread can handle hundreds of connections

## Reconnection Strategy

```mermaid
stateDiagram-v2
    [*] --> Disconnected
    Disconnected --> Connecting: Device starts
    Connecting --> TLS_Handshake: TCP connected
    TLS_Handshake --> mTLS_Verify: Handshake OK
    TLS_Handshake --> Connecting: Handshake failed<br/>(exponential backoff)
    mTLS_Verify --> Registered: Certificate valid
    mTLS_Verify --> Disconnected: Certificate rejected
    Registered --> Connected: Registration ACK

    Connected --> Connected: Heartbeat/Data exchange
    Connected --> Disconnected: Network drop<br/>Heartbeat timeout<br/>Server disconnect

    Disconnected --> Connecting: Auto-reconnect<br/>(exponential backoff:<br/>2s, 4s, 8s... max 30s)

    state Connected {
        [*] --> Idle
        Idle --> SendingHeartbeat: Timer (30s)
        SendingHeartbeat --> Idle: ACK received
        Idle --> SendingData: Data available
        SendingData --> Idle: ACK received
        Idle --> ReceivingCommand: Server push
        ReceivingCommand --> Idle: Response sent
    }
```

## HTTP API for Device Management

```mermaid
graph LR
    subgraph "HTTP API (Port 5000)"
        H[GET /health]
        AD[GET /api/devices]
        GD[GET /api/devices/:uid]
        CD[GET /api/devices/connected]
        CC[GET /api/devices/count]
        SD[POST /api/devices/:uid/send]
        BD[POST /api/devices/broadcast]
        GC[POST /api/certificates/device/:uid]
    end

    subgraph "Data Sources"
        REDIS2[(Redis)]
        REG2[Channel Registry]
    end

    H --> |"health status"| RESPONSE[JSON Response]
    AD --> REDIS2
    GD --> REDIS2
    CC --> REDIS2
    CD --> REG2
    SD --> REG2
    BD --> REG2
    GC --> |"Generate cert"| CERTS2[Certificate Store]
```
