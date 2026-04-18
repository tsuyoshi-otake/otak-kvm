using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Pairing;

namespace OtakKvm.Transport.Native.Tests;

public class PairingTests
{
    [Fact]
    public void EcdhKeyExchange_BothSidesDeriveSameSharedSecret()
    {
        using var alice = EcdhKeyExchange.Generate();
        using var bob = EcdhKeyExchange.Generate();

        var aliceSharedWithBob = alice.DeriveSharedSecret(bob.ExportPublicKey());
        var bobSharedWithAlice = bob.DeriveSharedSecret(alice.ExportPublicKey());

        aliceSharedWithBob.ShouldBe(bobSharedWithAlice);
        aliceSharedWithBob.Length.ShouldBe(32);
    }

    [Fact]
    public void GeneratePin_IsSixDigitsZeroPadded()
    {
        for (var i = 0; i < 20; i++)
        {
            var pin = PairingPinService.GeneratePin();
            pin.Length.ShouldBe(6);
            pin.ShouldMatch(@"^\d{6}$");
        }
    }

    [Fact]
    public void ConfirmationMac_SymmetricAcrossSides()
    {
        using var alice = EcdhKeyExchange.Generate();
        using var bob = EcdhKeyExchange.Generate();

        const string pin = "123456";
        var aliceMac = PairingPinService.ComputeConfirmationMac(
            pin, alice.ExportPublicKey(), bob.ExportPublicKey());
        var bobMac = PairingPinService.ComputeConfirmationMac(
            pin, bob.ExportPublicKey(), alice.ExportPublicKey());

        aliceMac.ShouldBe(bobMac);
        aliceMac.Length.ShouldBe(16);
        PairingPinService.VerifyMac(aliceMac, bobMac).ShouldBeTrue();
    }

    [Fact]
    public void WrongPin_ProducesDifferentMac()
    {
        using var alice = EcdhKeyExchange.Generate();
        using var bob = EcdhKeyExchange.Generate();

        var correctMac = PairingPinService.ComputeConfirmationMac(
            "123456", alice.ExportPublicKey(), bob.ExportPublicKey());
        var wrongMac = PairingPinService.ComputeConfirmationMac(
            "654321", alice.ExportPublicKey(), bob.ExportPublicKey());

        PairingPinService.VerifyMac(correctMac, wrongMac).ShouldBeFalse();
    }

    [Fact]
    public async Task PeerCertificateStore_RoundTripsThroughFile()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"peers-test-{Guid.NewGuid():N}.json");
        try
        {
            var store = new PeerCertificateStore(tempFile);
            store.Upsert(new PairedPeer(
                Id: 0xAAAAu,
                Name: "Peer Alice",
                FingerprintHex: "AABBCCDD11223344",
                PairedAtUnixSeconds: DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            store.Upsert(new PairedPeer(
                Id: 0xBBBBu,
                Name: "Peer Bob",
                FingerprintHex: "DEADBEEFCAFEBABE",
                PairedAtUnixSeconds: DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            await store.SaveAsync();

            var loaded = new PeerCertificateStore(tempFile);
            await loaded.LoadAsync();

            loaded.Contains("AABBCCDD11223344").ShouldBeTrue();
            loaded.Contains("DEADBEEFCAFEBABE").ShouldBeTrue();
            loaded.Contains("missing").ShouldBeFalse();
            loaded.Snapshot().Count.ShouldBe(2);

            loaded.TryGet("AABBCCDD11223344", out var alice).ShouldBeTrue();
            alice!.Name.ShouldBe("Peer Alice");

            loaded.Remove("AABBCCDD11223344").ShouldBeTrue();
            loaded.Contains("AABBCCDD11223344").ShouldBeFalse();
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void ComputeFingerprint_IsDeterministic()
    {
        using var cert = SelfSignedCertificate.Generate("CN=test-fp-1");
        var a = PeerCertificateStore.ComputeFingerprint(cert);
        var b = PeerCertificateStore.ComputeFingerprint(cert);
        a.ShouldBe(b);
        a.Length.ShouldBe(64);   // SHA-256 hex = 64 chars
    }

    [Fact]
    public void ComputeFingerprint_DifferentCerts_DifferentFingerprints()
    {
        using var cert1 = SelfSignedCertificate.Generate("CN=fp-a");
        using var cert2 = SelfSignedCertificate.Generate("CN=fp-b");
        var fp1 = PeerCertificateStore.ComputeFingerprint(cert1);
        var fp2 = PeerCertificateStore.ComputeFingerprint(cert2);
        fp1.ShouldNotBe(fp2);
    }
}
