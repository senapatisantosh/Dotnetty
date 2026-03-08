using DotNettyTcp.Core.Protocol;
using DotNettyTcp.Server.TcpServer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotNettyTcp.Server.HostedServices;

/// <summary>
/// ASP.NET Core Hosted Service that manages the DotNetty TCP server lifecycle.
///
/// By implementing IHostedService, the TCP server starts and stops with the
/// ASP.NET Core host. This means:
/// - The TCP server starts when the web host starts
/// - The TCP server stops gracefully when the web host shuts down
/// - Health checks, API endpoints, and TCP server all run in the same process
///
/// This is the bridge between the ASP.NET Core world (DI, configuration, hosting)
/// and the DotNetty world (event loops, channels, pipelines).
/// </summary>
public class TcpServerHostedService : IHostedService
{
    private readonly DotNettyTcpServer _tcpServer;
    private readonly ILogger<TcpServerHostedService> _logger;
    private readonly IConfiguration _configuration;

    public TcpServerHostedService(
        DotNettyTcpServer tcpServer,
        ILogger<TcpServerHostedService> logger,
        IConfiguration configuration)
    {
        _tcpServer = tcpServer;
        _logger = logger;
        _configuration = configuration;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        int port = _configuration.GetValue("TcpServer:Port", ProtocolConstants.DefaultServerPort);
        _logger.LogInformation("TCP Server Hosted Service starting on port {Port}...", port);
        await _tcpServer.StartAsync(port);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("TCP Server Hosted Service stopping...");
        await _tcpServer.StopAsync();
    }
}
