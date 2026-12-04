using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using VpnControl.Security;

namespace VpnControl.Services;

internal static class NodeAddressPools
{
    internal static IReadOnlyDictionary<string, IPNetwork> Read(IConfiguration config)
    {
        var pools = new Dictionary<string, IPNetwork>(StringComparer.Ordinal);
        foreach (var entry in config.GetSection("VpnControl:NodePools").GetChildren())
        {
            if (!IPNetwork.TryParse(entry.Value, out var network) ||
                network.BaseAddress.AddressFamily != AddressFamily.InterNetwork ||
                network.PrefixLength is < 16 or > 30)
            {
                throw new InvalidOperationException($"Node {entry.Key} requires a canonical IPv4 pool between /16 and /30.");
            }
            if (pools.Values.Any(existing =>
                    existing.Contains(network.BaseAddress) || network.Contains(existing.BaseAddress)))
            {
                throw new InvalidOperationException($"Node {entry.Key} has an overlapping IPv4 pool.");
            }
            pools.Add(entry.Key, network);
        }
        if (pools.Count == 0 && SessionIdentity.Enabled(config))
        {
            throw new InvalidOperationException("User-authenticated deployments require per-node IPv4 pools.");
        }
        return pools;
    }

    internal static bool MatchesInterface(IPNetwork pool, string addressWithPrefix)
    {
        var fields = addressWithPrefix.Split('/');
        return fields.Length == 2 &&
            IPAddress.TryParse(fields[0], out var address) &&
            address.AddressFamily == AddressFamily.InterNetwork &&
            int.TryParse(fields[1], out var prefix) && prefix == pool.PrefixLength &&
            ToUInt32(address) == ToUInt32(pool.BaseAddress) + 1;
    }

    private static uint ToUInt32(IPAddress address) =>
        BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
}
