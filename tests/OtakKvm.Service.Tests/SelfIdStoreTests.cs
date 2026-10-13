using System.Net.NetworkInformation;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service.Tests;

/// <summary>
/// This PC's own machine id is derived once and kept (#23): an adapter that
/// comes first later (VPN, Hyper-V) must not change it, a different host
/// name derives a new one, and a bad or unwritable file never stops the
/// start.
/// </summary>
public sealed class SelfIdStoreTests : IDisposable
{
    private const string Host = "PC-A";
    private static readonly NetworkInterface Ethernet = new FakeAdapter("00-11-22-33-44-55", OperationalStatus.Up);
    private static readonly NetworkInterface HyperV = new FakeAdapter("00-15-5D-00-00-01", OperationalStatus.Up);
    private static readonly NetworkInterface Unplugged = new FakeAdapter("AA-BB-CC-DD-EE-FF", OperationalStatus.Down);

    private readonly string _root;
    private readonly string _path;
    private int _listings;

    public SelfIdStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "machine-id.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private Func<IEnumerable<NetworkInterface>> Adapters(params NetworkInterface[] list) => () =>
    {
        _listings++;
        return list;
    };

    private static MachineId Derived(string host, NetworkInterface adapter) =>
        MachineId.FromMachine(host, adapter.GetPhysicalAddress());

    private MachineId Resolve(string host, Func<IEnumerable<NetworkInterface>> adapters, ILogger? log = null) =>
        SelfIdStore.Resolve(_path, host, adapters, log ?? NullLogger.Instance);

    [Fact]
    public void FirstStart_DerivesFromTheFirstAdapterThatIsUp_AndKeepsIt()
    {
        var log = new DiagnosticLogCapture<SelfIdStoreTests>();

        var id = Resolve(Host, Adapters(Unplugged, Ethernet, HyperV), log);

        id.ShouldBe(Derived(Host, Ethernet));
        File.Exists(_path).ShouldBeTrue();
        File.Exists(_path + ".tmp").ShouldBeFalse();
        var entry = log.WithId(KvmLogEvents.SelfIdentity.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<MachineId>("MachineId").ShouldBe(id);
        entry.Prop<string>("Source").ShouldBe("NewFile");
        entry.Prop<bool>("Saved").ShouldBeTrue();
        entry.Prop<string>("Path").ShouldBe(_path);
        entry.Exception.ShouldBeNull();
    }

    [Fact]
    public void NoAdapterUp_DerivesFromTheHostNameAlone()
    {
        Resolve(Host, Adapters(Unplugged)).ShouldBe(MachineId.FromMachine(Host, PhysicalAddress.None));
    }

    [Fact]
    public void VirtualAdapterAddedInFront_DoesNotChangeTheId()
    {
        var first = Resolve(Host, Adapters(Ethernet));
        var listings = _listings;
        var log = new DiagnosticLogCapture<SelfIdStoreTests>();

        var again = Resolve(Host, Adapters(HyperV, Ethernet), log);

        Derived(Host, HyperV).ShouldNotBe(first, "the derivation alone would have changed the id");
        again.ShouldBe(first);
        _listings.ShouldBe(listings, "a kept id is used without listing the adapters");
        var entry = log.WithId(KvmLogEvents.SelfIdentity.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<string>("Source").ShouldBe("Stored");
        entry.Prop<bool>("Saved").ShouldBeTrue();
    }

    [Fact]
    public void RenamedHost_DerivesANewId_AndKeepsThatOne()
    {
        var before = Resolve("PC-A", Adapters(Ethernet));
        var log = new DiagnosticLogCapture<SelfIdStoreTests>();

        var renamed = Resolve("PC-B", Adapters(Ethernet), log);

        renamed.ShouldBe(Derived("PC-B", Ethernet));
        renamed.ShouldNotBe(before);
        var entry = log.WithId(KvmLogEvents.SelfIdentity.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<string>("Source").ShouldBe("HostRenamed");
        entry.Prop<bool>("Saved").ShouldBeTrue();
        Resolve("PC-B", Adapters(HyperV)).ShouldBe(renamed);
    }

    [Fact]
    public void HostName_IsComparedIgnoringCase()
    {
        var id = Resolve("PC-A", Adapters(Ethernet));

        Resolve("pc-a", Adapters(HyperV)).ShouldBe(id);
    }

    [Fact]
    public void HostKey_InLowerCaseHex_IsTheSameKey()
    {
        File.WriteAllText(_path, $$"""{"MachineId":77,"HostKey":"{{SelfIdStore.HostKey(Host).ToLowerInvariant()}}"}""");

        Resolve(Host, Adapters(Ethernet)).ShouldBe(new MachineId(77));
    }

    [Fact]
    public void File_HoldsTheIdAndAHashOfTheHostName_NeverTheName()
    {
        const string name = "WORKSTATION-7Q";
        var id = Resolve(name, Adapters(Ethernet));

        var text = File.ReadAllText(_path);
        text.ShouldNotContain(name, Case.Insensitive);
        using var json = JsonDocument.Parse(text);
        json.RootElement.GetProperty("MachineId").GetUInt32().ShouldBe(id.Value);
        json.RootElement.GetProperty("HostKey").GetString().ShouldBe(SelfIdStore.HostKey(name));
        SelfIdStore.HostKey(name).Length.ShouldBe(64);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"MachineId":0,"HostKey":"{key}"}""")]
    [InlineData("""{"MachineId":5}""")]
    [InlineData("""{"MachineId":5,"HostKey":""}""")]
    [InlineData("""{"MachineId":-1,"HostKey":"{key}"}""")]
    public void UnreadableFile_DerivesAgain_ReplacesIt_AndWarns(string content)
    {
        File.WriteAllText(_path, content.Replace("{key}", SelfIdStore.HostKey(Host), StringComparison.Ordinal));
        var log = new DiagnosticLogCapture<SelfIdStoreTests>();

        var id = Resolve(Host, Adapters(Ethernet), log);

        id.ShouldBe(Derived(Host, Ethernet));
        var entry = log.WithId(KvmLogEvents.SelfIdentity.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Source").ShouldBe("Unreadable");
        entry.Prop<bool>("Saved").ShouldBeTrue();
        entry.Exception.ShouldNotBeNull();
        Resolve(Host, Adapters(HyperV)).ShouldBe(id);
    }

    [Fact]
    public void FolderCannotBeCreated_UsesTheDerivedId_Warns_AndDerivesAgainNextTime()
    {
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "a file where the folder would go");
        var path = Path.Combine(blocker, "machine-id.json");
        var log = new DiagnosticLogCapture<SelfIdStoreTests>();

        var id = SelfIdStore.Resolve(path, Host, Adapters(Ethernet), log);

        id.ShouldBe(Derived(Host, Ethernet));
        var entry = log.WithId(KvmLogEvents.SelfIdentity.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Source").ShouldBe("NewFile");
        entry.Prop<bool>("Saved").ShouldBeFalse();
        entry.Exception.ShouldNotBeNull();
        SelfIdStore.Resolve(path, Host, Adapters(HyperV), NullLogger.Instance).ShouldBe(Derived(Host, HyperV));
    }

    [Fact]
    public void MissingFolder_IsCreated()
    {
        var path = Path.Combine(_root, "new", "machine-id.json");

        var id = SelfIdStore.Resolve(path, Host, Adapters(Ethernet), NullLogger.Instance);

        SelfIdStore.Resolve(path, Host, Adapters(HyperV), NullLogger.Instance).ShouldBe(id);
    }

    [Fact]
    public void FailedRename_RemovesTheTemporaryFile()
    {
        // A folder where the file goes: the temporary file is written, the
        // rename over it fails.
        Directory.CreateDirectory(_path);
        var log = new DiagnosticLogCapture<SelfIdStoreTests>();

        var id = Resolve(Host, Adapters(Ethernet), log);

        id.ShouldBe(Derived(Host, Ethernet));
        log.WithId(KvmLogEvents.SelfIdentity.Id).ShouldHaveSingleItem().Prop<bool>("Saved").ShouldBeFalse();
        File.Exists(_path + ".tmp").ShouldBeFalse();
    }

    [Fact]
    public void FailedWrite_LeavesTheKeptFileAsItWas()
    {
        var kept = Resolve("PC-A", Adapters(Ethernet));
        var bytes = File.ReadAllBytes(_path);
        Directory.CreateDirectory(_path + ".tmp");
        var log = new DiagnosticLogCapture<SelfIdStoreTests>();

        var renamed = Resolve("PC-B", Adapters(Ethernet), log);

        renamed.ShouldBe(Derived("PC-B", Ethernet));
        var entry = log.WithId(KvmLogEvents.SelfIdentity.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Source").ShouldBe("HostRenamed");
        entry.Prop<bool>("Saved").ShouldBeFalse();
        File.ReadAllBytes(_path).ShouldBe(bytes);
        Resolve("PC-A", Adapters(HyperV)).ShouldBe(kept);
    }

    [Fact]
    public void DefaultPath_IsInTheProgramDataFolder()
    {
        SelfIdStore.DefaultPath.ShouldBe(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "otak-kvm", "machine-id.json"));
    }

    private sealed class FakeAdapter(string mac, OperationalStatus status) : NetworkInterface
    {
        public override OperationalStatus OperationalStatus => status;

        public override PhysicalAddress GetPhysicalAddress() => PhysicalAddress.Parse(mac);
    }
}
