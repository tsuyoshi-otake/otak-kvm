using System.Text.Json;
using OtakKvm.Core;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;
using OtakKvm.Service;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The App's saveProfile / saveMatrix requests must reach the Service
/// intact. These tests send through the real client and pipe server, so the
/// oracle is the actual wire format rather than a hand-written JSON string
/// (observed: a camelCase body read with PascalCase names saved a profile
/// with no security code, default ports and no peers, and every matrix save
/// failed).
/// </summary>
public sealed class IpcPayloadReaderTests
{
    // Test value only; not a real security code.
    private const string TestSecurityCode = "test-code-0123456789abcdef";

    [Fact]
    public async Task SaveProfile_OverTheWire_KeepsEveryField()
    {
        var sent = new ProfileBody(
            LegacySecurityCode: TestSecurityCode,
            LegacyCompat: nameof(MwbCompat.PowerToys),
            LegacyListenPort: 16101,
            NativeListenPort: 16201,
            CaptureInput: true,
            AdvertiseMdns: false,
            SelfNameOverride: "desk-left",
            OutboundLegacyPeers:
            [
                new ProfileOutboundPeer("192.0.2.20", 16102, nameof(MwbCompat.Garage), "peer-code-0123456789", "laptop"),
            ],
            IpMappings: new Dictionary<string, string> { ["Laptop-A"] = "192.0.2.21" });

        var opts = await RoundTripAsync("saveProfile",
            p => IpcPayloadReader.ReadProfileOptions(p.GetProperty("body")),
            client => client.SaveProfileAsync("work", sent));

        opts.LegacySecurityCode.ShouldBe(TestSecurityCode);
        opts.LegacyCompat.ShouldBe(MwbCompat.PowerToys);
        opts.LegacyListenPort.ShouldBe(16101);
        opts.NativeListenPort.ShouldBe(16201);
        opts.CaptureInput.ShouldBeTrue();
        opts.AdvertiseMdns.ShouldBeFalse();
        opts.SelfNameOverride.ShouldBe("desk-left");
        var peer = opts.OutboundLegacyPeers.ShouldHaveSingleItem();
        peer.Host.ShouldBe("192.0.2.20");
        peer.Port.ShouldBe(16102);
        peer.Compat.ShouldBe(MwbCompat.Garage);
        peer.SecurityCode.ShouldBe("peer-code-0123456789");
        peer.DisplayName.ShouldBe("laptop");
        // Mapping keys are user-chosen machine names: case is preserved.
        opts.IpMappings.ShouldContainKeyAndValue("Laptop-A", "192.0.2.21");
    }

    [Fact]
    public async Task SaveProfile_ThenGetProfile_RoundTripsTheBody()
    {
        var sent = new ProfileBody(
            LegacySecurityCode: TestSecurityCode,
            LegacyCompat: nameof(MwbCompat.Garage),
            LegacyListenPort: 15101,
            NativeListenPort: 15201,
            CaptureInput: false,
            AdvertiseMdns: true,
            SelfNameOverride: null,
            OutboundLegacyPeers: [new ProfileOutboundPeer("192.0.2.30", 15101, null, null, null)]);

        var opts = await RoundTripAsync("saveProfile",
            p => IpcPayloadReader.ReadProfileOptions(p.GetProperty("body")),
            client => client.SaveProfileAsync("home", sent));
        var back = IpcPayloadReader.ToProfileBody(opts);

        back.LegacySecurityCode.ShouldBe(sent.LegacySecurityCode);
        back.LegacyCompat.ShouldBe(sent.LegacyCompat);
        back.LegacyListenPort.ShouldBe(sent.LegacyListenPort);
        back.NativeListenPort.ShouldBe(sent.NativeListenPort);
        back.CaptureInput.ShouldBe(sent.CaptureInput);
        back.AdvertiseMdns.ShouldBe(sent.AdvertiseMdns);
        back.OutboundLegacyPeers.ShouldBe(sent.OutboundLegacyPeers);
    }

    [Fact]
    public async Task SaveProfile_PowerToysSalted_SurvivesTheWireAndBack()
    {
        var sent = new ProfileBody(
            LegacySecurityCode: TestSecurityCode,
            LegacyCompat: nameof(MwbCompat.PowerToysSalted),
            LegacyListenPort: 15101,
            NativeListenPort: 15201,
            CaptureInput: false,
            AdvertiseMdns: true,
            SelfNameOverride: null,
            OutboundLegacyPeers:
            [
                new ProfileOutboundPeer("192.0.2.40", 15101, nameof(MwbCompat.PowerToysSalted), null, null),
            ]);

        var opts = await RoundTripAsync("saveProfile",
            p => IpcPayloadReader.ReadProfileOptions(p.GetProperty("body")),
            client => client.SaveProfileAsync("pt", sent));

        opts.LegacyCompat.ShouldBe(MwbCompat.PowerToysSalted);
        opts.OutboundLegacyPeers.ShouldHaveSingleItem().Compat.ShouldBe(MwbCompat.PowerToysSalted);
        var back = IpcPayloadReader.ToProfileBody(opts);
        back.LegacyCompat.ShouldBe("PowerToysSalted");
        back.OutboundLegacyPeers.ShouldHaveSingleItem().Compat.ShouldBe("PowerToysSalted");
    }

    [Fact]
    public void ReadProfileOptions_MissingMembers_KeepDefaults()
    {
        using var doc = JsonDocument.Parse("{}");

        var opts = IpcPayloadReader.ReadProfileOptions(doc.RootElement);

        opts.LegacySecurityCode.ShouldBeNull();
        opts.LegacyListenPort.ShouldBe(15101);
        opts.NativeListenPort.ShouldBe(15201);
        opts.AdvertiseMdns.ShouldBeTrue();
        opts.CaptureInput.ShouldBeFalse();
        opts.OutboundLegacyPeers.ShouldBeEmpty();
    }

    [Fact]
    public async Task SaveMatrix_OverTheWire_KeepsSizeAndSlots()
    {
        var sent = new MatrixSnapshot(2, 1,
        [
            new MatrixSlot(0, 0, 0x11111111u, "left", IsSelf: true),
            new MatrixSlot(1, 0, 0x22222222u, "right", IsSelf: false),
        ]);

        var matrix = await RoundTripAsync("saveMatrix",
            p => IpcPayloadReader.ReadMatrix(p.GetProperty("layout")),
            client => client.SaveMatrixAsync(sent));

        matrix.Width.ShouldBe(2);
        matrix.Height.ShouldBe(1);
        matrix.At(0, 0).ShouldBe(new MachineId(0x11111111u));
        matrix.At(1, 0).ShouldBe(new MachineId(0x22222222u));
        matrix.Slots.Count.ShouldBe(2);
    }

    [Fact]
    public void ReadMatrix_MissingWidth_Throws()
    {
        using var doc = JsonDocument.Parse("""{"height":1,"slots":[]}""");

        Should.Throw<KeyNotFoundException>(() => IpcPayloadReader.ReadMatrix(doc.RootElement));
    }

    /// <summary>
    /// Sends one request through <see cref="OtakKvmServiceClient"/> to a pipe
    /// server whose handler parses the params with <paramref name="read"/>,
    /// and returns what the handler parsed.
    /// </summary>
    private static async Task<T> RoundTripAsync<T>(
        string method,
        Func<JsonElement, T> read,
        Func<OtakKvmServiceClient, Task<bool>> send)
    {
        var pipe = $"otak-kvm-test-{Guid.NewGuid():N}";
        await using var server = new NdjsonRpcServer(pipe);
        var parsed = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RegisterMethod<bool>(method, (p, _) =>
        {
            try
            {
                parsed.SetResult(read(p!.Value));
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                parsed.SetException(ex);
                throw;
            }
        });
        server.Start();

        await using var client = await OtakKvmServiceClient.ConnectAsync(
            TimeSpan.FromSeconds(5), pipeName: pipe);
        (await send(client)).ShouldBeTrue();
        return await parsed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
