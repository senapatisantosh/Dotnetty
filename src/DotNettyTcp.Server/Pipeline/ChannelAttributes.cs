using System.Security.Cryptography.X509Certificates;
using DotNetty.Common.Utilities;

namespace DotNettyTcp.Server.Pipeline;

/// <summary>
/// DotNetty Concept — AttributeKey:
/// Channel attributes are a type-safe key-value store attached to each channel.
/// They allow handlers at different positions in the pipeline to share data
/// without coupling to each other.
///
/// Example flow:
///   TLS handshake → stores client cert in ClientCertificate attribute
///   mTLS handler  → reads cert, validates, stores UID in DeviceUid attribute
///   Business handler → reads DeviceUid to know which device sent the message
/// </summary>
public static class ChannelAttributes
{
    public static readonly AttributeKey<X509Certificate2> ClientCertificate =
        AttributeKey<X509Certificate2>.ValueOf("ClientCertificate");

    public static readonly AttributeKey<string> DeviceUid =
        AttributeKey<string>.ValueOf("DeviceUid");

    public static readonly AttributeKey<string> IsRegistered =
        AttributeKey<string>.ValueOf("IsRegistered");
}
