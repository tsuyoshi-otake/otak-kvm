using System.Collections.Immutable;
using System.Text.Json;
using OtakKvm.Core;
using OtakKvm.Ipc;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Service;

/// <summary>
/// Reads the bodies of the App's write requests (<c>saveProfile</c>,
/// <c>saveMatrix</c>) into Service types, and builds the
/// <see cref="ProfileBody"/> that <c>getProfile</c> returns.
/// </summary>
/// <remarks>
/// The App serializes requests with <see cref="JsonSerializerDefaults.Web"/>,
/// so member names arrive camelCase (<c>legacySecurityCode</c>,
/// <c>slots</c>, <c>machineId</c>). Every member lookup here is therefore
/// case-insensitive; a case-sensitive PascalCase lookup silently missed every
/// field, so a saved profile lost its security code, ports and peers, and
/// every matrix save failed.
/// </remarks>
public static class IpcPayloadReader
{
    private const int DefaultLegacyPort = 15101;
    private const int DefaultNativePort = 15201;

    /// <summary>
    /// Profile body (the <c>body</c> member of <c>saveProfile</c>) → options.
    /// A missing member keeps the option's default; a missing or empty
    /// outbound-peer host skips that peer.
    /// </summary>
    public static OtakKvmOptions ReadProfileOptions(JsonElement body)
    {
        var opts = new OtakKvmOptions
        {
            LegacySecurityCode = StrOrNull(body, nameof(ProfileBody.LegacySecurityCode)),
            LegacyCompat = CompatOrDefault(StrOrNull(body, nameof(ProfileBody.LegacyCompat))),
            LegacyListenPort = IntOr(body, nameof(ProfileBody.LegacyListenPort), DefaultLegacyPort),
            NativeListenPort = IntOr(body, nameof(ProfileBody.NativeListenPort), DefaultNativePort),
            CaptureInput = BoolOr(body, nameof(ProfileBody.CaptureInput), false),
            AdvertiseMdns = BoolOr(body, nameof(ProfileBody.AdvertiseMdns), true),
            SelfNameOverride = StrOrNull(body, nameof(ProfileBody.SelfNameOverride)),
        };

        if (TryGetMember(body, nameof(ProfileBody.IpMappings), out var mappings)
            && mappings.ValueKind == JsonValueKind.Object)
        {
            // Mapping keys are machine names chosen by the user, not member
            // names: keep them exactly as sent.
            foreach (var prop in mappings.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    opts.IpMappings[prop.Name] = prop.Value.GetString() ?? string.Empty;
                }
            }
        }

        if (TryGetMember(body, nameof(ProfileBody.OutboundLegacyPeers), out var peers)
            && peers.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in peers.EnumerateArray())
            {
                var host = StrOrNull(entry, nameof(ProfileOutboundPeer.Host));
                if (string.IsNullOrWhiteSpace(host))
                {
                    continue;
                }

                opts.OutboundLegacyPeers.Add(new LegacyOutboundPeer
                {
                    Host = host,
                    Port = IntOr(entry, nameof(ProfileOutboundPeer.Port), DefaultLegacyPort),
                    Compat = StrOrNull(entry, nameof(ProfileOutboundPeer.Compat)) is { } c
                        ? CompatOrDefault(c)
                        : null,
                    SecurityCode = StrOrNull(entry, nameof(ProfileOutboundPeer.SecurityCode)),
                    DisplayName = StrOrNull(entry, nameof(ProfileOutboundPeer.DisplayName)),
                });
            }
        }

        return opts;
    }

    /// <summary>Options → the body <c>getProfile</c> returns.</summary>
    public static ProfileBody ToProfileBody(OtakKvmOptions opts) =>
        new(
            LegacySecurityCode: opts.LegacySecurityCode,
            LegacyCompat: opts.LegacyCompat.ToString(),
            LegacyListenPort: opts.LegacyListenPort,
            NativeListenPort: opts.NativeListenPort,
            CaptureInput: opts.CaptureInput,
            AdvertiseMdns: opts.AdvertiseMdns,
            SelfNameOverride: opts.SelfNameOverride,
            OutboundLegacyPeers: [.. opts.OutboundLegacyPeers
                .Select(e => new ProfileOutboundPeer(
                    Host: e.Host,
                    Port: e.Port,
                    Compat: e.Compat?.ToString(),
                    SecurityCode: e.SecurityCode,
                    DisplayName: e.DisplayName))],
            IpMappings: opts.IpMappings);

    /// <summary>
    /// Matrix layout (the <c>layout</c> member of <c>saveMatrix</c>) →
    /// <see cref="MachineMatrix"/>. Width, Height and each slot's X, Y and
    /// MachineId are required; a missing one throws
    /// <see cref="KeyNotFoundException"/>, which the IPC server returns to
    /// the caller as an error. A missing Slots member means an empty layout.
    /// </summary>
    public static MachineMatrix ReadMatrix(JsonElement layout)
    {
        var width = GetRequired(layout, nameof(MatrixSnapshot.Width)).GetInt32();
        var height = GetRequired(layout, nameof(MatrixSnapshot.Height)).GetInt32();
        var builder = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        if (TryGetMember(layout, nameof(MatrixSnapshot.Slots), out var slots))
        {
            foreach (var s in slots.EnumerateArray())
            {
                var x = GetRequired(s, nameof(MatrixSlot.X)).GetInt32();
                var y = GetRequired(s, nameof(MatrixSlot.Y)).GetInt32();
                var id = GetRequired(s, nameof(MatrixSlot.MachineId)).GetUInt32();
                builder[(x, y)] = new MachineId(id);
            }
        }

        return new MachineMatrix(width, height, builder.ToImmutable());
    }

    private static bool TryGetMember(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static JsonElement GetRequired(JsonElement obj, string name) =>
        TryGetMember(obj, name, out var value)
            ? value
            : throw new KeyNotFoundException($"Required member '{name}' is missing.");

    private static string? StrOrNull(JsonElement e, string name) =>
        TryGetMember(e, name, out var v) && v.ValueKind is not JsonValueKind.Null
            ? v.GetString()
            : null;

    private static int IntOr(JsonElement e, string name, int fallback) =>
        TryGetMember(e, name, out var v) && v.ValueKind is JsonValueKind.Number
            ? v.GetInt32()
            : fallback;

    private static bool BoolOr(JsonElement e, string name, bool fallback) =>
        TryGetMember(e, name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : fallback;

    private static MwbCompat CompatOrDefault(string? raw) =>
        raw is not null && Enum.TryParse<MwbCompat>(raw, true, out var parsed)
            ? parsed
            : MwbCompat.Garage;
}
