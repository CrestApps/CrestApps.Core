namespace CrestApps.Core.Security;

/// <summary>
/// Reads a credential a record uses, such as the API key of a connection. The default reads the value stored with the
/// record with Data Protection. A host that keeps credentials somewhere else, such as in a secret store, registers its own.
/// </summary>
public interface ICredentialReader
{
    /// <summary>
    /// Reads a credential in clear text. It is called even when the record stores no value, so a host can supply one it
    /// keeps somewhere else.
    /// </summary>
    /// <param name="context">The credential to read.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The credential in clear text, or <see langword="null"/> when there is none.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// The credential exists but can't be read. The caller decides whether to go on without it.
    /// </exception>
    ValueTask<string> ReadAsync(CredentialContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns whether a property of a record holds the host's own references to credentials, such as the names of
    /// secrets, so nothing in it is read as a credential.
    /// </summary>
    /// <param name="propertyName">The name of a property in <see cref="ExtensibleEntity.Properties"/>.</param>
    /// <returns><see langword="true"/> when the property holds references; otherwise, <see langword="false"/>.</returns>
    bool IsReferenceProperty(string propertyName) => false;
}
