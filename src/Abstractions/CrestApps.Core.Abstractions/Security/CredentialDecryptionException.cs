using System.Security.Cryptography;

namespace CrestApps.Core.Security;

/// <summary>
/// Thrown when the value stored with a record can't be decrypted, for example because it was stored unprotected. It tells
/// a caller that the stored value may be used as it is, which it may not after any other failure.
/// </summary>
public sealed class CredentialDecryptionException : CryptographicException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CredentialDecryptionException"/> class.
    /// </summary>
    /// <param name="credentialName">The name of the credential, such as <c>ApiKey</c>.</param>
    /// <param name="innerException">The reason the stored value can't be decrypted.</param>
    public CredentialDecryptionException(string credentialName, Exception innerException)
        : base($"The value stored for the credential '{credentialName}' can't be decrypted.", innerException)
    {
    }
}
