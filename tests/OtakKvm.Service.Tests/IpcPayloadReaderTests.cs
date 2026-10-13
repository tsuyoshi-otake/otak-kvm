using System.Net;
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

    // Test value only; not a real invitation code.
    private const string TestInvitationCode = "000000";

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

        // The code itself never comes back; only that one is stored.
        back.LegacySecurityCode.ShouldBeNull();
        back.LegacySecurityCodeSet.ShouldBeTrue();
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
    public void ToProfileBody_NeverReturnsCodes()
    {
        var stored = new OtakKvmOptions
        {
            LegacySecurityCode = TestSecurityCode,
            OutboundLegacyPeers =
            [
                new LegacyOutboundPeer { Host = "192.0.2.50", SecurityCode = "peer-code-0123456789" },
                new LegacyOutboundPeer { Host = "192.0.2.51" },
            ],
        };

        var body = IpcPayloadReader.ToProfileBody(stored);

        body.LegacySecurityCode.ShouldBeNull();
        body.LegacySecurityCodeSet.ShouldBeTrue();
        body.OutboundLegacyPeers.Select(p => p.SecurityCode).ShouldAllBe(c => c == null);
        body.OutboundLegacyPeers.Select(p => p.SecurityCodeSet).ShouldBe([true, false]);
        JsonSerializer.Serialize(body).ShouldNotContain("0123456789");
    }

    [Theory]
    [InlineData("short-code")]
    [InlineData("                    ")]
    [InlineData("code-with-tab\t0123456789")]
    public void ReadProfileOptions_UnacceptableSharedCode_IsRefusedWithoutEchoingIt(string code)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { legacySecurityCode = code }));

        var ex = Should.Throw<ArgumentException>(() => IpcPayloadReader.ReadProfileOptions(doc.RootElement));

        ex.Message.ShouldContain(SecurityCodeRules.MinLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (code.Trim().Length > 0)
        {
            ex.Message.ShouldNotContain(code);
        }
    }

    [Fact]
    public void ReadProfileOptions_UnacceptablePeerCode_IsRefused()
    {
        using var doc = JsonDocument.Parse("""
            {"outboundLegacyPeers":[{"host":"192.0.2.60","port":15101,"securityCode":"short"}]}
            """);

        Should.Throw<ArgumentException>(() => IpcPayloadReader.ReadProfileOptions(doc.RootElement));
    }

    [Fact]
    public void ReadProfileOptions_NullCodesWithSetFlags_KeepTheStoredCodes()
    {
        var existing = new OtakKvmOptions
        {
            LegacySecurityCode = TestSecurityCode,
            OutboundLegacyPeers =
            [
                new LegacyOutboundPeer { Host = "Peer-A.example", Port = 15101, SecurityCode = "peer-a-code-0123456789" },
            ],
        };
        using var doc = JsonDocument.Parse("""
            {"legacySecurityCode":null,"legacySecurityCodeSet":true,
             "outboundLegacyPeers":[{"host":"peer-a.example","port":15101,"securityCode":null,"securityCodeSet":true}]}
            """);

        var opts = IpcPayloadReader.ReadProfileOptions(doc.RootElement, existing);

        opts.LegacySecurityCode.ShouldBe(TestSecurityCode);
        // Host is matched case-insensitively, as DNS names are.
        opts.OutboundLegacyPeers.ShouldHaveSingleItem().SecurityCode.ShouldBe("peer-a-code-0123456789");
    }

    [Fact]
    public void ReadProfileOptions_SetFlagFalse_ClearsTheStoredCode()
    {
        var existing = new OtakKvmOptions { LegacySecurityCode = TestSecurityCode };
        using var doc = JsonDocument.Parse("""{"legacySecurityCode":null,"legacySecurityCodeSet":false}""");

        IpcPayloadReader.ReadProfileOptions(doc.RootElement, existing).LegacySecurityCode.ShouldBeNull();
    }

    [Fact]
    public void ReadProfileOptions_PeerMovedToAnotherPort_DoesNotInheritTheStoredCode()
    {
        var existing = new OtakKvmOptions
        {
            OutboundLegacyPeers =
            [
                new LegacyOutboundPeer { Host = "192.0.2.70", Port = 15101, SecurityCode = "peer-code-0123456789" },
            ],
        };
        using var doc = JsonDocument.Parse("""
            {"outboundLegacyPeers":[{"host":"192.0.2.70","port":16101,"securityCode":null,"securityCodeSet":true}]}
            """);

        var opts = IpcPayloadReader.ReadProfileOptions(doc.RootElement, existing);

        opts.OutboundLegacyPeers.ShouldHaveSingleItem().SecurityCode.ShouldBeNull();
    }

    [Fact]
    public void ReadProfileOptions_NewCode_ReplacesTheStoredOne()
    {
        var existing = new OtakKvmOptions { LegacySecurityCode = TestSecurityCode };
        using var doc = JsonDocument.Parse("""{"legacySecurityCode":"another-code-0123456789","legacySecurityCodeSet":true}""");

        IpcPayloadReader.ReadProfileOptions(doc.RootElement, existing).LegacySecurityCode.ShouldBe("another-code-0123456789");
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
            client => client.SaveMatrixAsync(sent),
            MatrixSaveResult.From(MatrixSaveOutcome.Saved, 1));

        matrix.Width.ShouldBe(2);
        matrix.Height.ShouldBe(1);
        matrix.At(0, 0).ShouldBe(new MachineId(0x11111111u));
        matrix.At(1, 0).ShouldBe(new MachineId(0x22222222u));
        matrix.Slots.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SaveMatrix_OverTheWire_KeepsTheRevision()
    {
        var sent = new MatrixSnapshot(1, 1, [new MatrixSlot(0, 0, 0x11111111u, "left", IsSelf: true)], Revision: 0x7000_0000_0000_0001);

        var revision = await RoundTripAsync("saveMatrix",
            p => IpcPayloadReader.ReadMatrixRevision(p.GetProperty("layout")),
            client => client.SaveMatrixAsync(sent),
            MatrixSaveResult.From(MatrixSaveOutcome.Saved, 1));

        revision.ShouldBe(0x7000_0000_0000_0001);
    }

    [Theory]
    [InlineData("""{"width":1,"height":1}""")]
    [InlineData("""{"width":1,"height":1,"revision":null}""")]
    public void ReadMatrixRevision_Missing_IsZero(string json)
    {
        using var doc = JsonDocument.Parse(json);

        IpcPayloadReader.ReadMatrixRevision(doc.RootElement).ShouldBe(0);
    }

    [Fact]
    public async Task JoinPeer_OverTheWire_ReadsEveryField()
    {
        var request = await RoundTripAsync("joinPeer",
            p => IpcPayloadReader.ReadJoinRequest(p, "SELF"),
            client => client.JoinPeerAsync("192.0.2.10", 15201, TestInvitationCode, "JOINER"),
            new JoinResult(false, null, null, "not paired (test)"));

        request.Remote.ShouldBe(new IPEndPoint(IPAddress.Parse("192.0.2.10"), 15201));
        request.Pin.ShouldBe(TestInvitationCode);
        request.DisplayName.ShouldBe("JOINER");
    }

    // #30: these used to escape joinPeer's error handling (GetInt32 on a
    // string, IPAddress.Parse on a name) instead of answering a JoinResult.
    [Theory]
    [InlineData("""{"host":"192.0.2.10","port":0,"pin":"000000"}""", "port")]
    [InlineData("""{"host":"192.0.2.10","port":65536,"pin":"000000"}""", "port")]
    [InlineData("""{"host":"192.0.2.10","port":"15201","pin":"000000"}""", "port")]
    [InlineData("""{"host":"192.0.2.10","port":15201.5,"pin":"000000"}""", "port")]
    [InlineData("""{"host":"192.0.2.10","pin":"000000"}""", "port")]
    [InlineData("""{"host":"peer-pc","port":15201,"pin":"000000"}""", "host")]
    [InlineData("""{"host":"","port":15201,"pin":"000000"}""", "host")]
    [InlineData("""{"host":7,"port":15201,"pin":"000000"}""", "host")]
    [InlineData("""{"port":15201,"pin":"000000"}""", "host")]
    [InlineData("""{"host":"192.0.2.10","port":15201,"pin":""}""", "invitation code")]
    [InlineData("""{"host":"192.0.2.10","port":15201,"pin":0}""", "invitation code")]
    [InlineData("""{"host":"192.0.2.10","port":15201}""", "invitation code")]
    public void ReadJoinRequest_BadInput_IsRefusedWithoutEchoingTheCode(string json, string named)
    {
        using var doc = JsonDocument.Parse(json);

        var ex = Should.Throw<ArgumentException>(() => IpcPayloadReader.ReadJoinRequest(doc.RootElement, "SELF"));

        ex.Message.ShouldStartWith("Refused joinPeer:");   // not a framework message from IPEndPoint
        ex.Message.ShouldContain(named);
        ex.Message.ShouldNotContain("000000");
    }

    [Fact]
    public void ReadJoinRequest_NoDisplayName_UsesTheDefault_AndToStringLeavesTheCodeOut()
    {
        using var doc = JsonDocument.Parse(
            """{"HOST":"192.0.2.10","Port":65535,"PIN":"000000","displayName":null}""");

        var request = IpcPayloadReader.ReadJoinRequest(doc.RootElement, "SELF");

        request.Remote.Port.ShouldBe(65535);
        request.DisplayName.ShouldBe("SELF");
        request.ToString().ShouldNotContain("000000");
        request.ToString().ShouldContain("SELF");
    }

    [Fact]
    public void ReadMatrix_MissingWidth_Throws()
    {
        using var doc = JsonDocument.Parse("""{"height":1,"slots":[]}""");

        Should.Throw<KeyNotFoundException>(() => IpcPayloadReader.ReadMatrix(doc.RootElement));
    }

    [Fact]
    public void ReadMatrix_TwoSlotsAtOnePlace_Throws_InsteadOfKeepingTheLast()
    {
        using var doc = JsonDocument.Parse(
            """{"width":2,"height":1,"slots":[{"x":0,"y":0,"machineId":1},{"x":0,"y":0,"machineId":2}]}""");

        Should.Throw<ArgumentException>(() => IpcPayloadReader.ReadMatrix(doc.RootElement))
            .Message.ShouldContain("(0,0)");
    }

    [Fact]
    public void ReadMatrix_OneMachineInTwoSlots_Throws()
    {
        using var doc = JsonDocument.Parse(
            """{"width":2,"height":1,"slots":[{"x":0,"y":0,"machineId":1},{"x":1,"y":0,"machineId":1}]}""");

        Should.Throw<ArgumentException>(() => IpcPayloadReader.ReadMatrix(doc.RootElement));
    }

    /// <summary>
    /// Sends one request through <see cref="OtakKvmServiceClient"/> to a pipe
    /// server whose handler parses the params with <paramref name="read"/>,
    /// and returns what the handler parsed.
    /// </summary>
    private static Task<T> RoundTripAsync<T>(
        string method,
        Func<JsonElement, T> read,
        Func<OtakKvmServiceClient, Task<bool>> send) =>
        RoundTripAsync(method, read, send, reply: true);

    /// <param name="reply">What the server answers; the client must get it back unchanged.</param>
    private static async Task<T> RoundTripAsync<T, TReply>(
        string method,
        Func<JsonElement, T> read,
        Func<OtakKvmServiceClient, Task<TReply>> send,
        TReply reply)
    {
        var pipe = $"otak-kvm-test-{Guid.NewGuid():N}";
        await using var server = new NdjsonRpcServer(pipe);
        var parsed = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RegisterMethod<TReply>(method, (p, _) =>
        {
            try
            {
                parsed.SetResult(read(p!.Value));
                return Task.FromResult(reply);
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
        (await send(client)).ShouldBe(reply);
        return await parsed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
