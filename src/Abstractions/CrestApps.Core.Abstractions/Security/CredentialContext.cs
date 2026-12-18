namespace CrestApps.Core.Security;

/// <summary>
/// Describes a credential an <see cref="ICredentialReader"/> is asked to read.
/// </summary>
public sealed class CredentialContext
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CredentialContext"/> class.
    /// </summary>
    /// <param name="owner">The record the credential belongs to, or <see langword="null"/> when the caller doesn't know it.</param>
    /// <param name="name">The name of the credential, such as <c>ApiKey</c>.</param>
    /// <param name="storedValue">The value stored with the record, or <see langword="null"/> when none is stored.</param>
    /// <param name="dataProtectionPurpose">The Data Protection purpose the stored value is protected with.</param>
    public CredentialContext(
        ExtensibleEntity owner,
        string name,
        string storedValue,
        string dataProtectionPurpose)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(dataProtectionPurpose);

        Owner = owner;
        Name = name;
        StoredValue = storedValue;
        DataProtectionPurpose = dataProtectionPurpose;
    }

    /// <summary>
    /// Gets the record the credential belongs to, such as a connection or a tool instance. A host keeps its own reference
    /// to the credential in <see cref="ExtensibleEntity.Properties"/>. It is <see langword="null"/> when the caller only
    /// has the settings.
    /// </summary>
    public ExtensibleEntity Owner { get; }

    /// <summary>
    /// Gets the name of the credential, such as <c>ApiKey</c> or <c>OAuth2ClientSecret</c>. A credential nested deeper in
    /// the record's properties has its path, such as <c>Fallback:ApiKey</c>, so it isn't taken for the record's own.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the value stored with the record, protected with <see cref="DataProtectionPurpose"/>, or <see langword="null"/>
    /// when none is stored.
    /// </summary>
    public string StoredValue { get; }

    /// <summary>
    /// Gets the Data Protection purpose the stored value is protected with.
    /// </summary>
    public string DataProtectionPurpose { get; }
}
