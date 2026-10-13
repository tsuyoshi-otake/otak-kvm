using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OtakKvm.Transport.Native.Crypto;

/// <summary>
/// Self-signed X.509 certificates for QUIC / TLS. Peers trust each other by
/// SPKI pin, not by chain, so only the key matters: the service's own
/// certificate comes from <see cref="NativeIdentity"/>, whose key persists;
/// <see cref="Generate"/> makes a throwaway one with a new key for tests.
/// </summary>
public static class SelfSignedCertificate
{
    public const string DefaultSubject = "CN=otak-kvm";

    /// <summary>
    /// Generate a fresh RSA-2048 self-signed certificate valid for 30 days
    /// with both server and client authentication EKUs. Every call makes a
    /// new key, so a peer that pinned the previous one no longer matches.
    /// </summary>
    internal static X509Certificate2 Generate(string subject = DefaultSubject, TimeSpan? validity = null)
    {
        using var rsa = RSA.Create(2048);
        var request = CreateRequest(subject, rsa);
        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = notBefore + (validity ?? TimeSpan.FromDays(30));

        // Round-trip through PKCS#12 so the private key lands in a CNG
        // provider that MSQUIC can consume. <c>EphemeralKeySet</c> is
        // tempting for test isolation but MSQUIC on Windows rejects it with
        // "platform does not support ephemeral keys" — use <c>UserKeySet</c>
        // + <c>Exportable</c> + <c>PersistKeySet</c> instead. That leaves a
        // key file in the user's key store per call.
        var cert = request.CreateSelfSigned(notBefore, notAfter);
        var pfx = cert.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, password: null,
            keyStorageFlags: X509KeyStorageFlags.Exportable
                           | X509KeyStorageFlags.UserKeySet
                           | X509KeyStorageFlags.PersistKeySet);
    }

    /// <summary>
    /// The request both kinds of certificate are signed from: not a CA,
    /// digital signature and key encipherment, server and client
    /// authentication.
    /// </summary>
    internal static CertificateRequest CreateRequest(string subject, RSA rsa)
    {
        var request = new CertificateRequest(
            subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: false,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));

        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));

        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection
            {
                new("1.3.6.1.5.5.7.3.1"), // Server Authentication
                new("1.3.6.1.5.5.7.3.2"), // Client Authentication
            },
            critical: true));

        return request;
    }
}
