using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OtakKvm.Transport.Native.Crypto;

/// <summary>
/// This machine's native identity (#29): a named RSA-2048 key in the CNG
/// key store of the account the service runs as, created once and opened on
/// every later start. Peers pin the SPKI fingerprint of that key, so a
/// restart, an update or a moved session agent keeps every pairing.
/// </summary>
/// <remarks>
/// <para>The key cannot be exported, and the store is per account: the
/// installed agent (SYSTEM) and a console run as a user have different
/// identities. The certificate around the key is rebuilt on each load; its
/// dates do not matter because neither side validates the chain, only the
/// pin.</para>
/// <para>A key that cannot be created or opened is an error: falling back to
/// a throwaway key would silently break every pairing.</para>
/// </remarks>
public static class NativeIdentity
{
    /// <summary>The key name the service uses.</summary>
    public const string DefaultKeyName = "otak-kvm-native-identity";

    private const int KeySizeBits = 2048;

    private static readonly TimeSpan Validity = TimeSpan.FromDays(3650);

    /// <summary>
    /// Open the key <paramref name="keyName"/>, creating it when it does not
    /// exist yet, and return a self-signed certificate for it.
    /// </summary>
    /// <exception cref="CryptographicException">The key store refused to create or open the key.</exception>
    public static X509Certificate2 LoadOrCreate(string keyName = DefaultKeyName, string subject = SelfSignedCertificate.DefaultSubject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        using var key = OpenOrCreateKey(keyName);
        using var rsa = new RSACng(key);
        var request = SelfSignedCertificate.CreateRequest(subject, rsa);
        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);

        // A persisted key stays attached by name, which MSQUIC accepts
        // (an ephemeral one it refuses).
        return request.CreateSelfSigned(notBefore, notBefore + Validity);
    }

    /// <summary>Whether the key <paramref name="keyName"/> exists in this account's store.</summary>
    public static bool Exists(string keyName = DefaultKeyName) =>
        CngKey.Exists(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);

    /// <summary>
    /// Delete the key <paramref name="keyName"/>; every peer that pinned it
    /// has to pair again. Returns false when there was none.
    /// </summary>
    public static bool Delete(string keyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        if (!Exists(keyName))
        {
            return false;
        }

        using var key = CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        key.Delete();
        return true;
    }

    private static CngKey OpenOrCreateKey(string keyName)
    {
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        if (CngKey.Exists(keyName, provider))
        {
            return CngKey.Open(keyName, provider);
        }

        var parameters = new CngKeyCreationParameters
        {
            Provider = provider,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.AllUsages,
        };
        parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(KeySizeBits), CngPropertyOptions.None));

        try
        {
            return CngKey.Create(CngAlgorithm.Rsa, keyName, parameters);
        }
        catch (CryptographicException) when (CngKey.Exists(keyName, provider))
        {
            // Another process created it between the check and the create.
            return CngKey.Open(keyName, provider);
        }
    }
}
