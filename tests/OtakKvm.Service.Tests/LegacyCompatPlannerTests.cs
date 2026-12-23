using System.Net;
using OtakKvm.Service;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Service.Tests;

public sealed class LegacyCompatPlannerTests
{
    [Fact]
    public void BuildCandidates_CompatUnset_TriesEveryScheme_OnTheControlPortOnly_DefaultFirst()
    {
        var entry = new LegacyOutboundPeer { Host = "192.0.2.10", Port = 15101 };

        var candidates = LegacyCompatPlanner.BuildCandidates(entry, MwbCompat.Garage);

        candidates.ShouldBe(
        [
            new LegacyConnectionCandidate(15101, MwbCompat.Garage),
            new LegacyConnectionCandidate(15101, MwbCompat.PowerToysAuthenticated),
            new LegacyConnectionCandidate(15101, MwbCompat.PowerToysSalted),
            new LegacyConnectionCandidate(15101, MwbCompat.PowerToys),
        ]);
    }

    [Fact]
    public void BuildCandidates_MwbBasePort_DialsTheControlPortAboveIt()
    {
        // 15100 is MWB's TcpPort: the clipboard server. Control is TcpPort + 1.
        var entry = new LegacyOutboundPeer { Host = "192.0.2.10", Port = 15100 };

        var candidates = LegacyCompatPlanner.BuildCandidates(entry, MwbCompat.PowerToys);

        candidates.ShouldBe(
        [
            new LegacyConnectionCandidate(15101, MwbCompat.PowerToys),
            new LegacyConnectionCandidate(15101, MwbCompat.PowerToysAuthenticated),
            new LegacyConnectionCandidate(15101, MwbCompat.PowerToysSalted),
            new LegacyConnectionCandidate(15101, MwbCompat.Garage),
        ]);
    }

    [Theory]
    [InlineData(15100, null)]
    [InlineData(15101, null)]
    [InlineData(15100, MwbCompat.PowerToysSalted)]
    [InlineData(15101, MwbCompat.Garage)]
    [InlineData(16000, null)]
    public void BuildCandidates_NeverDialsTheMwbClipboardPort(int port, MwbCompat? compat)
    {
        var entry = new LegacyOutboundPeer { Host = "192.0.2.10", Port = port, Compat = compat };

        var candidates = LegacyCompatPlanner.BuildCandidates(entry, MwbCompat.Garage);

        candidates.ShouldNotBeEmpty();
        candidates.ShouldAllBe(c => c.Port != 15100);
        candidates.Distinct().Count().ShouldBe(candidates.Count);
    }

    [Theory]
    [InlineData(MwbCompat.Garage)]
    [InlineData(MwbCompat.PowerToys)]
    [InlineData(MwbCompat.PowerToysSalted)]
    [InlineData(MwbCompat.PowerToysAuthenticated)]
    public void BuildCandidates_CompatUnset_CoversAllSchemesWithDefaultFirst(MwbCompat defaultCompat)
    {
        var entry = new LegacyOutboundPeer { Host = "192.0.2.10", Port = 16000 };

        var candidates = LegacyCompatPlanner.BuildCandidates(entry, defaultCompat);

        candidates[0].ShouldBe(new LegacyConnectionCandidate(16000, defaultCompat));
        candidates.Select(c => c.Port).ShouldAllBe(p => p == 16000);
        candidates.Select(c => c.Compat).ShouldBe(Enum.GetValues<MwbCompat>(), ignoreOrder: true);
    }

    // For 0.103 this is what keeps a disturbed connection from going on in a
    // scheme that does not notice changed data.
    [Theory]
    [InlineData(MwbCompat.PowerToysSalted)]
    [InlineData(MwbCompat.PowerToysAuthenticated)]
    public void BuildCandidates_CompatSet_TriesOnlyThatScheme(MwbCompat compat)
    {
        var entry = new LegacyOutboundPeer
        {
            Host = "192.0.2.10",
            Port = 15101,
            Compat = compat,
        };

        var candidates = LegacyCompatPlanner.BuildCandidates(entry, MwbCompat.Garage);

        candidates.ShouldBe([new LegacyConnectionCandidate(15101, compat)]);
    }

    [Fact]
    public void ForUpload_UsesSchemeOfLiveConnectionToSameAddress()
    {
        (string?, MwbCompat)[] connections =
        [
            ("192.0.2.20:15101", MwbCompat.Garage),
            ("192.0.2.30:51234", MwbCompat.PowerToysSalted),
        ];

        LegacyCompatPlanner.ForUpload(connections, IPAddress.Parse("192.0.2.30"), MwbCompat.Garage)
            .ShouldBe(MwbCompat.PowerToysSalted);
    }

    [Fact]
    public void ForUpload_MatchesIpv4MappedEndpoint()
    {
        (string?, MwbCompat)[] connections = [("[::ffff:192.0.2.30]:51234", MwbCompat.PowerToys)];

        LegacyCompatPlanner.ForUpload(connections, IPAddress.Parse("192.0.2.30"), MwbCompat.Garage)
            .ShouldBe(MwbCompat.PowerToys);
    }

    [Fact]
    public void ForUpload_NoMatchingConnection_FallsBack()
    {
        (string?, MwbCompat)[] connections =
        [
            (null, MwbCompat.PowerToys),
            ("not-an-endpoint", MwbCompat.PowerToys),
            ("192.0.2.20:15101", MwbCompat.PowerToys),
        ];

        LegacyCompatPlanner.ForUpload(connections, IPAddress.Parse("192.0.2.99"), MwbCompat.PowerToysSalted)
            .ShouldBe(MwbCompat.PowerToysSalted);
    }
}
