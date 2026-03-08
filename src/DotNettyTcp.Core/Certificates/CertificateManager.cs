using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace DotNettyTcp.Core.Certificates;

/// <summary>
/// Manages certificate generation and validation for mTLS.
///
/// mTLS (Mutual TLS) Flow:
/// 1. Server presents its certificate to the client → client verifies server identity
/// 2. Client presents its certificate to the server → server verifies client identity
/// 3. Both sides are now authenticated — the TCP channel is encrypted and trusted
///
/// Certificate Hierarchy:
///   CA Root Certificate (self-signed, acts as trust anchor)
///     └── Server Certificate (signed by CA, used by TCP server)
///     └── Device Certificate (signed by CA, one per device, contains device UID in CN)
///
/// In production, the CA would be Let's Encrypt or your enterprise CA.
/// For development, we generate a self-signed CA and issue certs from it.
/// </summary>
public class CertificateManager
{
    private readonly ILogger<CertificateManager> _logger;

    public CertificateManager(ILogger<CertificateManager> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Generates a self-signed CA root certificate.
    /// This is the trust anchor — both server and devices trust certs signed by this CA.
    /// </summary>
    public X509Certificate2 GenerateCaCertificate(string subjectName = "CN=DotNettyTcp-CA")
    {
        using var rsa = RSA.Create(4096);
        var request = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        // CA constraints: this cert can sign other certs
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(
                certificateAuthority: true,
                hasPathLengthConstraint: true,
                pathLengthConstraint: 1,
                critical: true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                critical: true));

        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(10));

        _logger.LogInformation("Generated CA certificate: Subject={Subject}, Thumbprint={Thumbprint}",
            certificate.Subject, certificate.Thumbprint);

        return certificate;
    }

    /// <summary>
    /// Generates a server certificate signed by the CA.
    /// The server presents this during TLS handshake so devices can verify server identity.
    /// </summary>
    public X509Certificate2 GenerateServerCertificate(
        X509Certificate2 caCertificate,
        string serverHostname = "localhost")
    {
        using var rsa = RSA.Create(2048);
        var subject = $"CN={serverHostname}";
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                true));

        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, // Server Authentication
                false));

        // Subject Alternative Names — required for modern TLS
        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName(serverHostname);
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(System.Net.IPAddress.Loopback);
        request.CertificateExtensions.Add(sanBuilder.Build());

        // Serial number
        byte[] serialNumber = new byte[8];
        RandomNumberGenerator.Fill(serialNumber);

        var certificate = request.Create(
            caCertificate,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddYears(2),
            serialNumber);

        // Combine with private key (needed for TLS)
        var certWithKey = certificate.CopyWithPrivateKey(rsa);
        var exported = certWithKey.Export(X509ContentType.Pfx, "");
        var result = new X509Certificate2(exported, "", X509KeyStorageFlags.Exportable);

        _logger.LogInformation("Generated server certificate: Subject={Subject}, Thumbprint={Thumbprint}",
            result.Subject, result.Thumbprint);

        return result;
    }

    /// <summary>
    /// Generates a device client certificate signed by the CA.
    /// The device UID is embedded in the CN field — this is how the server identifies which device is connecting.
    /// Each device gets a unique certificate tied to its identity.
    /// </summary>
    public X509Certificate2 GenerateDeviceCertificate(
        X509Certificate2 caCertificate,
        string deviceUid)
    {
        using var rsa = RSA.Create(2048);
        var subject = $"CN={deviceUid}";
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                true));

        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.2") }, // Client Authentication
                false));

        byte[] serialNumber = new byte[8];
        RandomNumberGenerator.Fill(serialNumber);

        var certificate = request.Create(
            caCertificate,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddYears(1),
            serialNumber);

        var certWithKey = certificate.CopyWithPrivateKey(rsa);
        var exported = certWithKey.Export(X509ContentType.Pfx, "");
        var result = new X509Certificate2(exported, "", X509KeyStorageFlags.Exportable);

        _logger.LogInformation("Generated device certificate: DeviceUID={DeviceUid}, Thumbprint={Thumbprint}",
            deviceUid, result.Thumbprint);

        return result;
    }

    /// <summary>
    /// Validates a client certificate presented during mTLS handshake.
    /// Returns the device UID extracted from the certificate CN field.
    /// </summary>
    public (bool IsValid, string DeviceUid, string Reason) ValidateClientCertificate(
        X509Certificate2 clientCertificate,
        X509Certificate2 caCertificate)
    {
        // Check if certificate has expired
        if (clientCertificate.NotAfter < DateTime.UtcNow)
            return (false, string.Empty, "Certificate has expired");

        if (clientCertificate.NotBefore > DateTime.UtcNow)
            return (false, string.Empty, "Certificate is not yet valid");

        // Verify the certificate was signed by our CA
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        chain.ChainPolicy.ExtraStore.Add(caCertificate);

        bool chainValid = chain.Build(clientCertificate);

        // Check the chain terminates at our CA
        bool issuedByOurCa = false;
        foreach (var element in chain.ChainElements)
        {
            if (element.Certificate.Thumbprint == caCertificate.Thumbprint)
            {
                issuedByOurCa = true;
                break;
            }
        }

        if (!chainValid || !issuedByOurCa)
            return (false, string.Empty, "Certificate not issued by trusted CA");

        // Verify it has Client Authentication EKU
        bool hasClientAuth = false;
        foreach (var ext in clientCertificate.Extensions)
        {
            if (ext is X509EnhancedKeyUsageExtension ekuExt)
            {
                foreach (var oid in ekuExt.EnhancedKeyUsages)
                {
                    if (oid.Value == "1.3.6.1.5.5.7.3.2")
                    {
                        hasClientAuth = true;
                        break;
                    }
                }
            }
        }

        if (!hasClientAuth)
            return (false, string.Empty, "Certificate missing Client Authentication EKU");

        // Extract device UID from CN
        string deviceUid = ExtractDeviceUid(clientCertificate);
        if (string.IsNullOrWhiteSpace(deviceUid))
            return (false, string.Empty, "Could not extract device UID from certificate CN");

        return (true, deviceUid, "Valid");
    }

    /// <summary>
    /// Extracts the device UID from the certificate's Common Name (CN).
    /// </summary>
    public static string ExtractDeviceUid(X509Certificate2 certificate)
    {
        string subject = certificate.Subject;
        // Parse CN= from subject
        foreach (string part in subject.Split(','))
        {
            string trimmed = part.Trim();
            if (trimmed.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed.Substring(3).Trim();
            }
        }
        return string.Empty;
    }

    /// <summary>
    /// Exports a certificate to a PFX file on disk.
    /// </summary>
    public static void ExportToPfx(X509Certificate2 certificate, string filePath, string password = "")
    {
        byte[] pfxBytes = certificate.Export(X509ContentType.Pfx, password);
        File.WriteAllBytes(filePath, pfxBytes);
    }

    /// <summary>
    /// Loads a certificate from a PFX file on disk.
    /// </summary>
    public static X509Certificate2 LoadFromPfx(string filePath, string password = "")
    {
        return new X509Certificate2(filePath, password, X509KeyStorageFlags.Exportable);
    }
}
