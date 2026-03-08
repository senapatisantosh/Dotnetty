using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using DotNetty.Transport.Channels;
using DotNettyTcp.Core.Certificates;
using Microsoft.Extensions.Logging;

namespace DotNettyTcp.Server.Pipeline;

/// <summary>
/// Pipeline handler that verifies the client certificate after TLS handshake completes.
///
/// DotNetty Concept — ChannelHandlerAdapter:
/// A handler that sits in the channel pipeline. When a channel becomes active
/// (after TLS handshake), this handler inspects the client certificate,
/// validates it against our CA, extracts the device UID, and either:
///   - Allows the connection (passes events to next handler)
///   - Rejects the connection (closes the channel)
///
/// Pipeline Position: This handler runs AFTER TlsHandler (which does the TLS handshake)
/// and BEFORE the codec/business handlers.
///
/// This is the "generic mTLS layer" — it doesn't care what the device does,
/// it only verifies identity. Scale to 1000+ devices with zero changes.
/// </summary>
public class MtlsVerificationHandler : ChannelHandlerAdapter
{
    private readonly X509Certificate2 _caCertificate;
    private readonly CertificateManager _certificateManager;
    private readonly ILogger<MtlsVerificationHandler> _logger;

    public MtlsVerificationHandler(
        X509Certificate2 caCertificate,
        CertificateManager certificateManager,
        ILogger<MtlsVerificationHandler> logger)
    {
        _caCertificate = caCertificate;
        _certificateManager = certificateManager;
        _logger = logger;
    }

    /// <summary>
    /// Called when a new channel becomes active (TLS handshake done).
    /// We extract the client cert, validate it, and store the device UID
    /// in the channel's attribute map for downstream handlers.
    /// </summary>
    public override void ChannelActive(IChannelHandlerContext context)
    {
        // The client certificate was already captured by TlsHandler during handshake.
        // We retrieve it from the channel attributes where our custom TLS config stored it.
        var clientCert = context.Channel.GetAttribute(ChannelAttributes.ClientCertificate).Get();

        if (clientCert == null)
        {
            _logger.LogWarning("Channel {ChannelId}: No client certificate presented — closing",
                context.Channel.Id);
            context.CloseAsync();
            return;
        }

        var (isValid, deviceUid, reason) = _certificateManager.ValidateClientCertificate(clientCert, _caCertificate);

        if (!isValid)
        {
            _logger.LogWarning(
                "Channel {ChannelId}: Client certificate validation FAILED — {Reason}. Subject={Subject}",
                context.Channel.Id, reason, clientCert.Subject);
            context.CloseAsync();
            return;
        }

        // Store device UID in channel attributes for downstream handlers
        context.Channel.GetAttribute(ChannelAttributes.DeviceUid).Set(deviceUid);

        _logger.LogInformation(
            "Channel {ChannelId}: mTLS verified — DeviceUID={DeviceUid}, Thumbprint={Thumbprint}",
            context.Channel.Id, deviceUid, clientCert.Thumbprint);

        // Pass the event to the next handler in the pipeline
        base.ChannelActive(context);
    }

    public override void ExceptionCaught(IChannelHandlerContext context, Exception exception)
    {
        _logger.LogError(exception, "Channel {ChannelId}: mTLS verification error", context.Channel.Id);
        context.CloseAsync();
    }

    /// <summary>
    /// Callback used by SslStream / TlsHandler to validate client certificates.
    /// This is invoked during the TLS handshake itself.
    /// </summary>
    public static bool ValidateClientCertificateCallback(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        // We do our own validation in ChannelActive, so accept the cert here
        // to let the handshake complete. The real validation happens above.
        return true;
    }
}
