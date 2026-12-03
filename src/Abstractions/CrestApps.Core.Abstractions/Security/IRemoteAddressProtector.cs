namespace CrestApps.Core.Security;

/// <summary>
/// Keeps the network address a request came from the way a setting says (<see cref="RemoteAddressStorageMode"/>): not at
/// all, as a keyed hash (<see cref="IKeyedHasher"/>), as it is, or encrypted with the application's data protection keys.
/// Every feature that records request addresses, such as the AI chat's visitor identity, keeps them through it.
/// </summary>
/// <remarks>
/// A hash is made for the purpose as given, so a caller that already has hashes keeps matching them by passing the same
/// purpose. A cipher is made with the data protection purposes <c>[ApplicationName, purpose]</c>.
/// </remarks>
public interface IRemoteAddressProtector
{
    /// <summary>
    /// Keeps an address the given way.
    /// </summary>
    /// <param name="purpose">What the address is kept for; a hash or a cipher of one purpose is never read for another.</param>
    /// <param name="address">The address as the request gave it; an IPv4 address mapped to IPv6 is kept as IPv4.</param>
    /// <param name="mode">How to keep it.</param>
    /// <returns>The kept address, or <see langword="null"/> when there is none or the mode keeps none.</returns>
    StoredRemoteAddress Store(string purpose, string address, RemoteAddressStorageMode mode);

    /// <summary>
    /// Returns whether a kept address is the given one, whatever way it was kept.
    /// </summary>
    /// <param name="purpose">What the address was kept for.</param>
    /// <param name="stored">The kept address.</param>
    /// <param name="address">The address to check.</param>
    /// <returns><see langword="true"/> when they are the same address.</returns>
    bool Matches(string purpose, StoredRemoteAddress stored, string address);

    /// <summary>
    /// Returns the address a record kept as it is or encrypted; a hash can't show it.
    /// </summary>
    /// <param name="purpose">What the address was kept for.</param>
    /// <param name="stored">The kept address.</param>
    /// <returns>The address, or <see langword="null"/> when it was hashed or can no longer be decrypted.</returns>
    string Reveal(string purpose, StoredRemoteAddress stored);

    /// <summary>
    /// Keeps an already kept address another way, as far as it can: an address kept as it is or encrypted can be kept any
    /// way; a hashed one stays hashed, since a hash can't give the address back, unless the new mode keeps none.
    /// </summary>
    /// <param name="purpose">What the address was kept for.</param>
    /// <param name="stored">The kept address.</param>
    /// <param name="mode">The new way.</param>
    /// <returns>The address kept the new way, or <see langword="null"/> when the new mode keeps none.</returns>
    StoredRemoteAddress Convert(string purpose, StoredRemoteAddress stored, RemoteAddressStorageMode mode);
}
