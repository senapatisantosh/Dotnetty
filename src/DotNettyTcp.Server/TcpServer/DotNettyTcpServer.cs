using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using DotNetty.Handlers.Tls;
using DotNetty.Transport.Bootstrapping;
using DotNetty.Transport.Channels;
using DotNetty.Transport.Channels.Sockets;
using DotNettyTcp.Core.Certificates;
using DotNettyTcp.Core.Codecs;
using DotNettyTcp.Core.Protocol;
using DotNettyTcp.Core.Session;
using DotNettyTcp.Server.Handlers;
using DotNettyTcp.Server.Pipeline;
using Microsoft.Extensions.Logging;

namespace DotNettyTcp.Server.TcpServer;

/// <summary>
/// The main DotNetty TCP server with mTLS support.
///
/// DotNetty Concepts demonstrated:
///
/// 1. ServerBootstrap — configures and starts the server
/// 2. EventLoopGroup — thread pools that handle I/O and events
///    - BossGroup: accepts incoming connections (typically 1 thread)
///    - WorkerGroup: handles I/O for accepted connections (typically CPU count * 2)
/// 3. Channel — represents a TCP connection (socket + pipeline)
/// 4. ChannelPipeline — ordered chain of handlers that process I/O events
/// 5. ChannelOption — TCP socket configuration
///
/// Server Lifecycle:
///   Start → Bind to port → Accept connections → TLS handshake → mTLS verify → Handle messages
///   Stop  → Close channels → Shutdown event loops → Release resources
/// </summary>
public class DotNettyTcpServer : IDisposable
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<DotNettyTcpServer> _logger;
    private readonly IDeviceSessionStore _sessionStore;
    private readonly DeviceChannelRegistry _channelRegistry;
    private readonly CertificateManager _certificateManager;
    private readonly X509Certificate2 _serverCertificate;
    private readonly X509Certificate2 _caCertificate;

    private IEventLoopGroup? _bossGroup;
    private IEventLoopGroup? _workerGroup;
    private IChannel? _serverChannel;

    public DotNettyTcpServer(
        ILoggerFactory loggerFactory,
        IDeviceSessionStore sessionStore,
        DeviceChannelRegistry channelRegistry,
        CertificateManager certificateManager,
        X509Certificate2 serverCertificate,
        X509Certificate2 caCertificate)
    {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<DotNettyTcpServer>();
        _sessionStore = sessionStore;
        _channelRegistry = channelRegistry;
        _certificateManager = certificateManager;
        _serverCertificate = serverCertificate;
        _caCertificate = caCertificate;
    }

    /// <summary>
    /// Starts the TCP server and begins accepting connections.
    /// </summary>
    public async Task StartAsync(int port = ProtocolConstants.DefaultServerPort)
    {
        // Boss group: accepts incoming connections
        // Only needs 1 thread — accepting connections is lightweight
        _bossGroup = new MultithreadEventLoopGroup(1);

        // Worker group: handles I/O for all accepted connections
        // Default thread count = Environment.ProcessorCount * 2
        _workerGroup = new MultithreadEventLoopGroup();

        _logger.LogInformation("Starting TCP server on port {Port}...", port);
        _logger.LogInformation("Boss threads: 1, Worker threads: {Workers}", Environment.ProcessorCount * 2);

        var bootstrap = new ServerBootstrap();
        bootstrap
            // Assign event loop groups
            .Group(_bossGroup, _workerGroup)

            // Use TCP socket channels (NIO-style non-blocking I/O)
            .Channel<TcpServerSocketChannel>()

            // SO_BACKLOG: max pending connections in the accept queue
            // When 1000 devices connect simultaneously, this prevents connection drops
            .Option(ChannelOption.SoBacklog, 1024)

            // SO_REUSEADDR: allows rebinding to the port immediately after restart
            .Option(ChannelOption.SoReuseaddr, true)

            // TCP_NODELAY: disable Nagle's algorithm for low-latency messaging
            .ChildOption(ChannelOption.TcpNodelay, true)

            // SO_KEEPALIVE: detect dead connections at the TCP level
            .ChildOption(ChannelOption.SoKeepalive, true)

            // Configure the channel pipeline for each accepted connection
            .ChildHandler(new ActionChannelInitializer<IChannel>(channel =>
            {
                ConfigurePipeline(channel.Pipeline);
            }));

        // Bind and start accepting connections
        _serverChannel = await bootstrap.BindAsync(IPAddress.Parse(ProtocolConstants.DefaultServerHost), port);

        _logger.LogInformation("TCP server started on {Host}:{Port} with mTLS enabled",
            ProtocolConstants.DefaultServerHost, port);
    }

    /// <summary>
    /// Configures the channel pipeline for each new connection.
    ///
    /// Pipeline order is critical — handlers process events in order:
    ///
    /// INBOUND (device → server):  TLS → CertCapture → mTLS → Decoder → BusinessHandler
    /// OUTBOUND (server → device): BusinessHandler → Encoder → TLS
    ///
    /// DotNetty walks the pipeline:
    ///   - Inbound events: head → tail (top to bottom)
    ///   - Outbound events: tail → head (bottom to top)
    /// </summary>
    private void ConfigurePipeline(IChannelPipeline pipeline)
    {
        // 1. TLS Handler — encrypts/decrypts all traffic, performs TLS handshake
        //    ServerTlsSettings requires client certificate (mTLS)
        var tlsSettings = new ServerTlsSettings(
            _serverCertificate,
            negotiateClientCertificate: true,
            checkCertificateRevocation: false,
            enabledProtocols: System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13);

        pipeline.AddLast("tls", new TlsHandler(stream =>
            new SslStream(stream, true, MtlsVerificationHandler.ValidateClientCertificateCallback),
            tlsSettings));

        // 2. Client Certificate Capture — extracts cert from TLS handshake
        pipeline.AddLast("cert-capture",
            new ClientCertificateCaptureHandler(
                _loggerFactory.CreateLogger<ClientCertificateCaptureHandler>()));

        // 3. mTLS Verification — validates cert against CA, extracts device UID
        pipeline.AddLast("mtls-verify",
            new MtlsVerificationHandler(
                _caCertificate,
                _certificateManager,
                _loggerFactory.CreateLogger<MtlsVerificationHandler>()));

        // 4. Decoder — converts raw bytes into DeviceMessage objects
        //    (inbound only — ByteToMessageDecoder)
        pipeline.AddLast("decoder", new DeviceMessageDecoder());

        // 5. Encoder — converts DeviceMessage objects into raw bytes
        //    (outbound only — MessageToByteEncoder)
        pipeline.AddLast("encoder", new DeviceMessageEncoder());

        // 6. Business Logic Handler — processes DeviceMessage objects
        pipeline.AddLast("handler",
            new DeviceConnectionHandler(
                _sessionStore,
                _channelRegistry,
                _loggerFactory.CreateLogger<DeviceConnectionHandler>()));
    }

    /// <summary>
    /// Gracefully stops the TCP server.
    /// </summary>
    public async Task StopAsync()
    {
        _logger.LogInformation("Stopping TCP server...");

        if (_serverChannel != null)
        {
            await _serverChannel.CloseAsync();
        }

        // Graceful shutdown waits for in-flight operations to complete
        var quietPeriod = TimeSpan.FromMilliseconds(100);
        var timeout = TimeSpan.FromSeconds(5);

        if (_workerGroup != null)
            await _workerGroup.ShutdownGracefullyAsync(quietPeriod, timeout);

        if (_bossGroup != null)
            await _bossGroup.ShutdownGracefullyAsync(quietPeriod, timeout);

        _logger.LogInformation("TCP server stopped");
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
    }
}
