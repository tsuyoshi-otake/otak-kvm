using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OtakKvm.Transport.Native.Crypto;

/// <summary>
/// Helpers for the short-lived self-signed X.509 certificates that QUIC /
/// TLS needs. Before pairing (M5-next), both sides generate a fresh
/// ephemeral cert on startup and the client accepts any server cert.
/// </summary>
/// <remarks>
/// After PIN pairing, the trust model flips to SPKI pinning — the peer's
/// public-key hash is recorded once and verified on every subsequent
/// connection. Do not ship the current "accept-any" policy in released
/// builds without pairing in place.
/// </remarks>
public static class SelfSignedCertificate
{
    public const string DefaultSubject = "CN=otak-kvm";

    /// <summary>
    /// Generate a fresh RSA-2048 self-signed certificate valid for 30 days
    /// with both server and client authentication EKUs. Safe to call once
    /// per process startup.
    /// </summary>
    public static X509Certificate2 Generate(string subject = DefaultSubject, TimeSpan? validity = null)
    {
        using var rsa = RSA.Create(2048);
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

        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = notBefore + (validity ?? TimeSpan.FromDays(30));

        // Round-trip through PKCS#12 so the private key lands in a CNG
        // provider that MSQUIC can consume. <c>EphemeralKeySet</c> is
        // tempting for test isolation but MSQUIC on Windows rejects it with
        // "platform does not support ephemeral keys" — use <c>UserKeySet</c>
        // + <c>Exportable</c> + <c>PersistKeySet</c> instead. The ephemeral
        // feel is preserved by the cert only living as long as this process
        // (no store is touched).
        var cert = request.CreateSelfSigned(notBefore, notAfter);
        var pfx = cert.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, password: null,
            keyStorageFlags: X509KeyStorageFlags.Exportable
                           | X509KeyStorageFlags.UserKeySet
                           | X509KeyStorageFlags.PersistKeySet);
    }
}
