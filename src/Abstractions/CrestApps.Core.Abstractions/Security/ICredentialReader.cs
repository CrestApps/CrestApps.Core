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
    /// <remarks>
    /// Throw when a credential exists but can't be read, such as when a secret store is down. The caller then goes on
    /// without the credential, or fails when it can't. It never uses the stored value instead, except after a
    /// <see cref="CredentialDecryptionException"/>.
    /// </remarks>
    /// <exception cref="CredentialDecryptionException">
    /// The stored value can't be decrypted. A caller that accepts a value stored unprotected uses it as it is.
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
