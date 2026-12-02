namespace CrestApps.Core.Security;

/// <summary>
/// How a record keeps the network address a request came from (see <see cref="IRemoteAddressProtector"/>).
/// </summary>
public enum RemoteAddressStorageMode
{
    /// <summary>
    /// No address is kept.
    /// </summary>
    Disabled = 0,

    /// <summary>
    /// Only a keyed hash of the address is kept (<see cref="IKeyedHasher"/>): it can confirm that a given address is the
    /// one recorded, but can't show the address.
    /// </summary>
    Hashed = 1,

    /// <summary>
    /// The address is kept as it is.
    /// </summary>
    PlainText = 2,

    /// <summary>
    /// The address is kept encrypted at rest with the application's data protection keys.
    /// </summary>
    Encrypted = 3,
}
