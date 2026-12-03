using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;

namespace CrestApps.Core.Security;

/// <summary>
/// The <see cref="IRemoteAddressProtector"/>: a hash through the <see cref="IKeyedHasher"/>, a cipher through data
/// protection with the purposes <c>[ApplicationName, purpose]</c>, both for the purpose the caller names.
/// </summary>
public sealed class RemoteAddressProtector : IRemoteAddressProtector
{
    private readonly IKeyedHasher _keyedHasher;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly IHostEnvironment _hostEnvironment;

    /// <summary>
    /// Initializes a new instance of the <see cref="RemoteAddressProtector"/> class.
    /// </summary>
    /// <param name="keyedHasher">The keyed hasher of the hashed addresses.</param>
    /// <param name="dataProtectionProvider">The data protection provider of the encrypted addresses.</param>
    /// <param name="hostEnvironment">The host environment, whose application name is the first data protection purpose.</param>
    public RemoteAddressProtector(
        IKeyedHasher keyedHasher,
        IDataProtectionProvider dataProtectionProvider,
        IHostEnvironment hostEnvironment)
    {
        _keyedHasher = keyedHasher;
        _dataProtectionProvider = dataProtectionProvider;
        _hostEnvironment = hostEnvironment;
    }

    /// <summary>
    /// Keeps an address the given way.
    /// </summary>
    /// <param name="purpose">What the address is kept for.</param>
    /// <param name="address">The address as the request gave it; an IPv4 address mapped to IPv6 is kept as IPv4.</param>
    /// <param name="mode">How to keep it.</param>
    /// <returns>The kept address, or <see langword="null"/> when there is none or the mode keeps none.</returns>
    public StoredRemoteAddress? Store(string purpose, string? address, RemoteAddressStorageMode mode)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);

        var normalizedAddress = Normalize(address);

        if (normalizedAddress is null)
        {
            return null;
        }

        return mode switch
        {
            RemoteAddressStorageMode.PlainText => new StoredRemoteAddress { Mode = mode, Value = normalizedAddress },
            RemoteAddressStorageMode.Hashed => new StoredRemoteAddress { Mode = mode, Value = _keyedHasher.Hash(purpose, normalizedAddress) },
            RemoteAddressStorageMode.Encrypted => new StoredRemoteAddress { Mode = mode, Value = CreateProtector(purpose).Protect(normalizedAddress) },
            _ => null,
        };
    }

    /// <summary>
    /// Returns whether a kept address is the given one, whatever way it was kept.
    /// </summary>
    /// <param name="purpose">What the address was kept for.</param>
    /// <param name="stored">The kept address.</param>
    /// <param name="address">The address to check.</param>
    /// <returns><see langword="true"/> when they are the same address.</returns>
    public bool Matches(string purpose, StoredRemoteAddress? stored, string? address)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);

        var normalizedAddress = Normalize(address);

        if (normalizedAddress is null || stored is null || string.IsNullOrEmpty(stored.Value))
        {
            return false;
        }

        if (stored.Mode == RemoteAddressStorageMode.Hashed)
        {
            return string.Equals(stored.Value, _keyedHasher.Hash(purpose, normalizedAddress), StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(Normalize(Reveal(purpose, stored)), normalizedAddress, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns the address a record kept as it is or encrypted; a hash can't show it.
    /// </summary>
    /// <param name="purpose">What the address was kept for.</param>
    /// <param name="stored">The kept address.</param>
    /// <returns>The address, or <see langword="null"/> when it was hashed or can no longer be decrypted.</returns>
    public string? Reveal(string purpose, StoredRemoteAddress? stored)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);

        if (stored is null || string.IsNullOrEmpty(stored.Value))
        {
            return null;
        }

        return stored.Mode switch
        {
            RemoteAddressStorageMode.PlainText => stored.Value,
            RemoteAddressStorageMode.Encrypted => Decrypt(purpose, stored.Value),
            _ => null,
        };
    }

    /// <summary>
    /// Keeps an already kept address another way, as far as it can: an address kept as it is or encrypted can be kept any
    /// way; a hashed one stays hashed, since a hash can't give the address back, unless the new mode keeps none.
    /// </summary>
    /// <param name="purpose">What the address was kept for.</param>
    /// <param name="stored">The kept address.</param>
    /// <param name="mode">The new way.</param>
    /// <returns>The address kept the new way, or <see langword="null"/> when the new mode keeps none.</returns>
    public StoredRemoteAddress? Convert(string purpose, StoredRemoteAddress? stored, RemoteAddressStorageMode mode)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);

        if (stored is null || mode == RemoteAddressStorageMode.Disabled)
        {
            return null;
        }

        if (stored.Mode == mode)
        {
            return stored;
        }

        var address = Reveal(purpose, stored);

        // A hash can't give the address back, so it stays a hash; an address that can no longer be decrypted is gone.
        if (address is null)
        {
            return stored.Mode == RemoteAddressStorageMode.Hashed
                ? stored
                : null;
        }

        return Store(purpose, address, mode);
    }

    private string? Decrypt(string purpose, string cipher)
    {
        try
        {
            return CreateProtector(purpose).Unprotect(cipher);
        }
        catch (CryptographicException)
        {
            // The key that encrypted it is no longer in the key ring, or the cipher was made for another purpose.
            return null;
        }
    }

    private IDataProtector CreateProtector(string purpose)
        => _dataProtectionProvider.CreateProtector(_hostEnvironment.ApplicationName, purpose);

    private static string? Normalize(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var trimmedAddress = address.Trim();

        // IPAddress also reads shorthand IPv4 forms ("10.1" is 10.0.0.1, a leading zero is octal), so a value that isn't an
        // IPv4 address written the standard way is kept as it came. IPv6 addresses, which have many valid spellings, are
        // kept in their standard form.
        if (!IPAddress.TryParse(trimmedAddress, out var ipAddress) || (ipAddress.AddressFamily == AddressFamily.InterNetwork && !string.Equals(ipAddress.ToString(), trimmedAddress, StringComparison.Ordinal)))
        {
            return trimmedAddress;
        }

        return (ipAddress.IsIPv4MappedToIPv6 ? ipAddress.MapToIPv4() : ipAddress).ToString();
    }
}
