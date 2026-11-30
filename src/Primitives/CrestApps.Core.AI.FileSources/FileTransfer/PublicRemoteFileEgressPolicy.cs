using System.Net;
using System.Net.Sockets;
using CrestApps.Core.AI.Exceptions;

namespace CrestApps.Core.AI.FileSources.FileTransfer;

/// <summary>
/// Resolves the host of an FTP or SFTP connection and allows only public internet addresses, so these connections cannot
/// reach the host's own machine or network. It refuses unspecified, loopback, private (<c>10.0.0.0/8</c>,
/// <c>172.16.0.0/12</c>, <c>192.168.0.0/16</c>), shared (<c>100.64.0.0/10</c>), link-local (<c>169.254.0.0/16</c>,
/// <c>fe80::/10</c>), unique local (<c>fc00::/7</c>), site-local, multicast and reserved addresses. An IPv4-mapped IPv6
/// address is checked, and connected to, as the IPv4 address it carries.
/// </summary>
/// <remarks>
/// Nothing registers this policy by default. A host opts in with
/// <c>services.AddSingleton&lt;IRemoteFileEgressPolicy, PublicRemoteFileEgressPolicy&gt;()</c>.
/// </remarks>
public sealed class PublicRemoteFileEgressPolicy : IRemoteFileEgressPolicy
{
    private readonly DefaultRemoteFileEgressPolicy _resolver = new();

    /// <inheritdoc />
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        var addresses = await _resolver.ResolveAsync(host, port, cancellationToken);

        var allowed = addresses
            .Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
            .Where(IsPublic)
            .ToArray();

        if (allowed.Length == 0)
        {
            throw new RemoteFileEgressDeniedException($"The host '{host}' does not resolve to a public address.");
        }

        return allowed;
    }

    /// <summary>
    /// Gets whether an address is a public internet address this policy allows.
    /// </summary>
    /// <param name="address">The address to check.</param>
    /// <returns><see langword="true"/> when the address is public; otherwise, <see langword="false"/>.</returns>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();

            return bytes[0] switch
            {
                // "This network" (0.0.0.0 reaches the local machine), private and loopback.
                0 or 10 or 127 => false,
                100 => bytes[1] is < 64 or > 127,
                169 => bytes[1] != 254,
                172 => bytes[1] is < 16 or > 31,
                192 => bytes[1] != 168,

                // Multicast, reserved and broadcast.
                >= 224 => false,
                _ => true,
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return !address.Equals(IPAddress.IPv6Any)
                && !IPAddress.IsLoopback(address)
                && !address.IsIPv6LinkLocal
                && !address.IsIPv6SiteLocal
                && !address.IsIPv6UniqueLocal
                && !address.IsIPv6Multicast;
        }

        return false;
    }
}
