using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;

namespace OtakKvm.Core;

/// <summary>
/// 32-bit machine identifier. Mirrors the MWB machine id so otak-kvm peers
/// can appear in an MWB machine pool without losing fidelity.
/// </summary>
public readonly record struct MachineId(uint Value)
{
    public static readonly MachineId None = new(0);

    /// <summary>
    /// Derive a stable id from the primary physical MAC address and host name.
    /// Matches the spirit of MWB's id derivation so a given machine keeps the
    /// same id across otak-kvm and MWB builds.
    /// </summary>
    public static MachineId FromMachine(string hostName, PhysicalAddress mac)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostName);
        ArgumentNullException.ThrowIfNull(mac);

        Span<byte> buffer = stackalloc byte[64];
        var macBytes = mac.GetAddressBytes();
        macBytes.CopyTo(buffer);
        var nameBytes = Encoding.UTF8.GetBytes(hostName, buffer[macBytes.Length..]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buffer[..(macBytes.Length + nameBytes)], hash);
        return new MachineId(BitConverter.ToUInt32(hash));
    }

    public static MachineId NewRandom()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        return new MachineId(BitConverter.ToUInt32(bytes));
    }

    public override string ToString() => $"0x{Value:X8}";
}
