using System.Security.Cryptography.X509Certificates;
using DotNettyTcp.Core.Certificates;
using Microsoft.Extensions.Logging;

namespace DotNettyTcp.Server.TcpServer;

/// <summary>
/// Generates or loads certificates for the server at startup.
///
/// Development mode: auto-generates CA + server + sample device certs
/// Production mode: loads certificates from configured paths
///
/// Certificate files are stored in the /certs directory:
///   ca.pfx          → CA root certificate (trust anchor)
///   server.pfx      → Server TLS certificate
///   device-{uid}.pfx → Per-device client certificates
/// </summary>
public class CertificateBootstrapper
{
    private readonly CertificateManager _certManager;
    private readonly ILogger<CertificateBootstrapper> _logger;
    private readonly string _certsPath;

    public X509Certificate2 CaCertificate { get; private set; } = null!;
    public X509Certificate2 ServerCertificate { get; private set; } = null!;

    public CertificateBootstrapper(
        CertificateManager certManager,
        ILogger<CertificateBootstrapper> logger,
        string certsPath)
    {
        _certManager = certManager;
        _logger = logger;
        _certsPath = certsPath;
    }

    public void Initialize()
    {
        Directory.CreateDirectory(_certsPath);

        string caPath = Path.Combine(_certsPath, "ca.pfx");
        string serverPath = Path.Combine(_certsPath, "server.pfx");

        if (File.Exists(caPath) && File.Exists(serverPath))
        {
            _logger.LogInformation("Loading existing certificates from {Path}", _certsPath);
            CaCertificate = CertificateManager.LoadFromPfx(caPath);
            ServerCertificate = CertificateManager.LoadFromPfx(serverPath);
        }
        else
        {
            _logger.LogInformation("Generating new certificates in {Path}", _certsPath);

            CaCertificate = _certManager.GenerateCaCertificate();
            CertificateManager.ExportToPfx(CaCertificate, caPath);

            ServerCertificate = _certManager.GenerateServerCertificate(CaCertificate, "localhost");
            CertificateManager.ExportToPfx(ServerCertificate, serverPath);

            // Generate sample device certificates for testing
            for (int i = 1; i <= 3; i++)
            {
                string uid = $"DEVICE-{i:D4}";
                var deviceCert = _certManager.GenerateDeviceCertificate(CaCertificate, uid);
                CertificateManager.ExportToPfx(deviceCert, Path.Combine(_certsPath, $"device-{uid}.pfx"));
            }

            _logger.LogInformation("Generated CA, server, and 3 sample device certificates");
        }

        _logger.LogInformation("CA: {CaSubject} (thumbprint: {CaThumbprint})",
            CaCertificate.Subject, CaCertificate.Thumbprint);
        _logger.LogInformation("Server: {ServerSubject} (thumbprint: {ServerThumbprint})",
            ServerCertificate.Subject, ServerCertificate.Thumbprint);
    }

    /// <summary>
    /// Generates a new device certificate on demand (e.g., via API endpoint).
    /// </summary>
    public X509Certificate2 GenerateDeviceCertificate(string deviceUid)
    {
        var cert = _certManager.GenerateDeviceCertificate(CaCertificate, deviceUid);
        string path = Path.Combine(_certsPath, $"device-{deviceUid}.pfx");
        CertificateManager.ExportToPfx(cert, path);
        return cert;
    }
}
