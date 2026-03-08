using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using DotNetty.Handlers.Tls;
using DotNetty.Transport.Channels;
using Microsoft.Extensions.Logging;

namespace DotNettyTcp.Server.Pipeline;

/// <summary>
/// DotNetty Concept — Pipeline Handler Ordering:
///
/// This handler captures the client certificate from the TLS handshake and stores it
/// in the channel attributes so downstream handlers (MtlsVerificationHandler) can access it.
///
/// Pipeline order matters:
///   TlsHandler (does TLS handshake)
///   → ClientCertificateCaptureHandler (extracts client cert)
///   → MtlsVerificationHandler (validates cert, extracts UID)
///   → DeviceMessageDecoder (frame bytes → DeviceMessage)
///   → DeviceMessageEncoder (DeviceMessage → frame bytes)
///   → DeviceConnectionHandler (business logic)
/// </summary>
public class ClientCertificateCaptureHandler : ChannelHandlerAdapter
{
    private readonly ILogger<ClientCertificateCaptureHandler> _logger;

    public ClientCertificateCaptureHandler(ILogger<ClientCertificateCaptureHandler> logger)
    {
        _logger = logger;
    }

    public override void UserEventTriggered(IChannelHandlerContext context, object evt)
    {
        if (evt is TlsHandshakeCompletionEvent tlsEvent)
        {
            if (tlsEvent.IsSuccessful)
            {
                _logger.LogDebug("TLS handshake completed successfully on channel {ChannelId}",
                    context.Channel.Id);

                // The client certificate is available through the TlsHandler
                var tlsHandler = context.Channel.Pipeline.Get<TlsHandler>();
                if (tlsHandler != null)
                {
                    try
                    {
                        var remoteCert = tlsHandler.RemoteCertificate;
                        if (remoteCert != null)
                        {
                            var x509Cert = new X509Certificate2(remoteCert);
                            context.Channel.GetAttribute(ChannelAttributes.ClientCertificate).Set(x509Cert);
                            _logger.LogDebug("Captured client certificate: Subject={Subject}",
                                x509Cert.Subject);
                        }
                        else
                        {
                            _logger.LogWarning("No client certificate presented on channel {ChannelId}",
                                context.Channel.Id);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to capture client certificate on channel {ChannelId}",
                            context.Channel.Id);
                    }
                }
            }
            else
            {
                _logger.LogWarning("TLS handshake failed on channel {ChannelId}: {Error}",
                    context.Channel.Id, tlsEvent.Exception?.Message);
            }
        }

        base.UserEventTriggered(context, evt);
    }
}
