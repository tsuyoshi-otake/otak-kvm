using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using OtakKvm.Core;
using OtakKvm.Ipc;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Service;

/// <summary>
/// Reads the bodies of the App's write requests (<c>saveProfile</c>,
/// <c>saveMatrix</c>, <c>joinPeer</c>) into Service types, and builds the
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
    /// <param name="body">The request body.</param>
    /// <param name="existing">
    /// The profile currently stored under that name, if any. A code sent as
    /// null with its <c>*Set</c> flag true is taken from here (the App never
    /// sees stored codes, see <see cref="ProfileBody"/>).
    /// </param>
    /// <exception cref="ArgumentException">
    /// A code breaks <see cref="SecurityCodeRules"/>. The message never
    /// contains the code.
    /// </exception>
    public static OtakKvmOptions ReadProfileOptions(JsonElement body, OtakKvmOptions? existing = null)
    {
        var opts = new OtakKvmOptions
        {
            LegacySecurityCode = ReadCode(
                body,
                nameof(ProfileBody.LegacySecurityCode),
                nameof(ProfileBody.LegacySecurityCodeSet),
                () => existing?.LegacySecurityCode,
                "the shared security code"),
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

                var port = IntOr(entry, nameof(ProfileOutboundPeer.Port), DefaultLegacyPort);
                opts.OutboundLegacyPeers.Add(new LegacyOutboundPeer
                {
                    Host = host,
                    Port = port,
                    Compat = StrOrNull(entry, nameof(ProfileOutboundPeer.Compat)) is { } c
                        ? CompatOrDefault(c)
                        : null,
                    SecurityCode = ReadCode(
                        entry,
                        nameof(ProfileOutboundPeer.SecurityCode),
                        nameof(ProfileOutboundPeer.SecurityCodeSet),
                        () => existing?.OutboundLegacyPeers.FirstOrDefault(p =>
                            string.Equals(p.Host, host, StringComparison.OrdinalIgnoreCase) && p.Port == port)
                            ?.SecurityCode,
                        $"the security code of outbound peer {host}:{port}"),
                    DisplayName = StrOrNull(entry, nameof(ProfileOutboundPeer.DisplayName)),
                });
            }
        }

        return opts;
    }

    /// <summary>
    /// Options → the body <c>getProfile</c> returns. Codes are replaced by
    /// "is set" flags: the pipe is open to the logged-on user, and the codes
    /// are secrets of the machine, not of that user.
    /// </summary>
    public static ProfileBody ToProfileBody(OtakKvmOptions opts) =>
        new(
            LegacySecurityCode: null,
            LegacySecurityCodeSet: !SecurityCodeRules.IsUnset(opts.LegacySecurityCode),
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
                    SecurityCode: null,
                    DisplayName: e.DisplayName,
                    SecurityCodeSet: !SecurityCodeRules.IsUnset(e.SecurityCode)))],
            IpMappings: opts.IpMappings);

    /// <summary>
    /// Matrix layout (the <c>layout</c> member of <c>saveMatrix</c>) →
    /// <see cref="MachineMatrix"/>. Width, Height and each slot's X, Y and
    /// MachineId are required; a missing one throws
    /// <see cref="KeyNotFoundException"/>. Two slots at the same place, a
    /// machine in two slots or a slot outside the size throw
    /// <see cref="ArgumentException"/> (#12). A missing Slots member means an
    /// empty layout.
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
                if (builder.ContainsKey((x, y)))
                {
                    throw new ArgumentException($"Slot ({x},{y}) is listed more than once.");
                }

                builder[(x, y)] = new MachineId(id);
            }
        }

        return new MachineMatrix(width, height, builder.ToImmutable());
    }

    /// <summary>
    /// The names the App shows for the machines of a <c>saveMatrix</c> layout
    /// (<see cref="MatrixSlot.DisplayName"/>). Slots without a name, and with
    /// the hex id that stands in for an unknown one, are left out. Call after
    /// <see cref="ReadMatrix"/> accepted the layout.
    /// </summary>
    public static IReadOnlyDictionary<MachineId, string> ReadMatrixNames(JsonElement layout)
    {
        var names = new Dictionary<MachineId, string>();
        if (TryGetMember(layout, nameof(MatrixSnapshot.Slots), out var slots))
        {
            foreach (var s in slots.EnumerateArray())
            {
                var id = new MachineId(GetRequired(s, nameof(MatrixSlot.MachineId)).GetUInt32());
                if (TryGetMember(s, nameof(MatrixSlot.DisplayName), out var member)
                    && member.ValueKind == JsonValueKind.String
                    && member.GetString() is { } name
                    && !string.IsNullOrWhiteSpace(name)
                    && !string.Equals(name, MatrixIpcHandler.UnknownName(id), StringComparison.OrdinalIgnoreCase))
                {
                    names[id] = name;
                }
            }
        }

        return names;
    }

    /// <summary>
    /// The revision a <c>saveMatrix</c> layout was edited from
    /// (<see cref="MatrixSnapshot.Revision"/>); 0 when the member is missing,
    /// which <see cref="MatrixStore.Save"/> treats as unknown.
    /// </summary>
    public static long ReadMatrixRevision(JsonElement layout) =>
        TryGetMember(layout, nameof(MatrixSnapshot.Revision), out var revision)
            && revision.ValueKind != JsonValueKind.Null
            ? revision.GetInt64()
            : 0;

    /// <summary>
    /// The <c>joinPeer</c> body → where to dial and what to present.
    /// </summary>
    /// <param name="defaultName">The display name used when the body has none.</param>
    /// <exception cref="ArgumentException">
    /// The host is not an IP address, the port is not a JSON number from 1
    /// to 65535, or the invitation code is missing (#30). The message never
    /// contains the code.
    /// </exception>
    public static JoinRequest ReadJoinRequest(JsonElement body, string defaultName)
    {
        if (StringOrNull(body, "host") is not { } host || !IPAddress.TryParse(host, out var address))
        {
            throw new ArgumentException("Refused joinPeer: host must be an IP address.");
        }

        if (!TryGetMember(body, "port", out var portValue)
            || portValue.ValueKind is not JsonValueKind.Number
            || !portValue.TryGetInt32(out var port)
            || port is < 1 or > IPEndPoint.MaxPort)
        {
            throw new ArgumentException($"Refused joinPeer: port must be a number from 1 to {IPEndPoint.MaxPort}.");
        }

        if (string.IsNullOrEmpty(StringOrNull(body, "pin")))
        {
            throw new ArgumentException("Refused joinPeer: the invitation code is missing.");
        }

        return new JoinRequest(
            new IPEndPoint(address, port),
            StringOrNull(body, "pin")!,
            StringOrNull(body, "displayName") ?? defaultName);
    }

    /// <summary>
    /// A code member: a sent code is validated and used; none sent keeps the
    /// stored one when the <paramref name="setFlag"/> member is true and
    /// clears it otherwise.
    /// </summary>
    private static string? ReadCode(
        JsonElement obj, string codeMember, string setFlag, Func<string?> stored, string what)
    {
        var sent = StrOrNull(obj, codeMember);
        if (!SecurityCodeRules.IsUnset(sent))
        {
            if (!SecurityCodeRules.IsAcceptable(sent))
            {
                throw new ArgumentException(
                    $"Refused {what}: it must be at least {SecurityCodeRules.MinLength} printable ASCII characters.");
            }

            return sent;
        }

        return BoolOr(obj, setFlag, false) ? stored() : null;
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

    // Null for a member that is missing or not a string, where GetString would throw.
    private static string? StringOrNull(JsonElement e, string name) =>
        TryGetMember(e, name, out var v) && v.ValueKind is JsonValueKind.String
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
