using OtakKvm.Service;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Service.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly string _root;
    private readonly ProfileStore _store;

    public ProfileStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(),
            "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));
        _store = new ProfileStore(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }

    [Fact]
    public void EmptyStore_ListsNothing()
    {
        _store.ListNames().ShouldBeEmpty();
        _store.ReadActiveName().ShouldBeNull();
    }

    [Fact]
    public void Save_ThenLoad_RoundTripsAllFields()
    {
        var opts = new OtakKvmOptions
        {
            LegacySecurityCode = "Test-Code\\123456",
            LegacyCompat = MwbCompat.PowerToys,
            LegacyListenPort = 15111,
            NativeListenPort = 15211,
            CaptureInput = true,
            AdvertiseMdns = false,
            SelfNameOverride = "CI-BOX",
            OutboundLegacyPeers =
            [
                new LegacyOutboundPeer
                {
                    Host = "192.168.1.42",
                    Port = 15101,
                    Compat = MwbCompat.Garage,
                    SecurityCode = "peer-specific",
                    DisplayName = "Garage Box",
                },
            ],
        };

        _store.Save("home", opts);
        var loaded = _store.Load("home");

        loaded.ShouldNotBeNull();
        loaded!.LegacySecurityCode.ShouldBe("Test-Code\\123456");
        loaded.LegacyCompat.ShouldBe(MwbCompat.PowerToys);
        loaded.LegacyListenPort.ShouldBe(15111);
        loaded.NativeListenPort.ShouldBe(15211);
        loaded.CaptureInput.ShouldBeTrue();
        loaded.AdvertiseMdns.ShouldBeFalse();
        loaded.SelfNameOverride.ShouldBe("CI-BOX");
        loaded.OutboundLegacyPeers.Count.ShouldBe(1);
        loaded.OutboundLegacyPeers[0].Host.ShouldBe("192.168.1.42");
        loaded.OutboundLegacyPeers[0].Compat.ShouldBe(MwbCompat.Garage);
        loaded.OutboundLegacyPeers[0].SecurityCode.ShouldBe("peer-specific");
        loaded.OutboundLegacyPeers[0].DisplayName.ShouldBe("Garage Box");
    }

    [Fact]
    public void Load_MissingProfile_ReturnsNull()
    {
        _store.Load("not-there").ShouldBeNull();
    }

    [Fact]
    public void ListNames_ReturnsAllPersistedProfiles()
    {
        _store.Save("home", new OtakKvmOptions());
        _store.Save("office", new OtakKvmOptions());
        _store.Save("xp-lab", new OtakKvmOptions());

        _store.ListNames().ShouldBe(["home", "office", "xp-lab"], ignoreOrder: true);
    }

    [Fact]
    public void Delete_RemovesFile_ReturnsFalseIfMissing()
    {
        _store.Save("temp", new OtakKvmOptions());
        _store.Delete("temp").ShouldBeTrue();
        _store.Delete("temp").ShouldBeFalse();
        _store.Load("temp").ShouldBeNull();
    }

    [Fact]
    public void SetActive_PersistsAcrossStoreInstances()
    {
        _store.Save("home", new OtakKvmOptions());
        _store.SetActive("home");

        var reopened = new ProfileStore(_root);
        reopened.ReadActiveName().ShouldBe("home");
    }

    [Fact]
    public void SetActive_Null_ClearsMarker()
    {
        _store.Save("home", new OtakKvmOptions());
        _store.SetActive("home");
        _store.ReadActiveName().ShouldBe("home");

        _store.SetActive(null);
        _store.ReadActiveName().ShouldBeNull();
    }

    [Fact]
    public void SetActive_MissingProfile_Throws()
    {
        Should.Throw<FileNotFoundException>(() => _store.SetActive("ghost"));
    }

    [Fact]
    public void Delete_ActiveProfile_ClearsMarker()
    {
        _store.Save("home", new OtakKvmOptions());
        _store.SetActive("home");
        _store.Delete("home");

        _store.ReadActiveName().ShouldBeNull();
    }

    [Fact]
    public void Delete_InactiveProfile_LeavesMarkerAlone()
    {
        _store.Save("home", new OtakKvmOptions());
        _store.Save("office", new OtakKvmOptions());
        _store.SetActive("home");
        _store.Delete("office");

        _store.ReadActiveName().ShouldBe("home");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("has space")]
    [InlineData("has/slash")]
    [InlineData("has..dot")]
    [InlineData("日本語")]
    public void Save_InvalidName_Throws(string name)
    {
        Should.Throw<ArgumentException>(() => _store.Save(name, new OtakKvmOptions()));
    }

    [Fact]
    public void Save_NameTooLong_Throws()
    {
        var longName = new string('a', 33);
        Should.Throw<ArgumentException>(() => _store.Save(longName, new OtakKvmOptions()));
    }

    [Fact]
    public void Save_ValidName32Chars_Succeeds()
    {
        var maxName = new string('a', 32);
        Should.NotThrow(() => _store.Save(maxName, new OtakKvmOptions()));
        _store.ListNames().ShouldContain(maxName);
    }

    [Fact]
    public void Save_Overwrite_ReplacesContent()
    {
        _store.Save("home", new OtakKvmOptions { LegacyListenPort = 15101 });
        _store.Save("home", new OtakKvmOptions { LegacyListenPort = 15102 });

        _store.Load("home")!.LegacyListenPort.ShouldBe(15102);
    }
}
