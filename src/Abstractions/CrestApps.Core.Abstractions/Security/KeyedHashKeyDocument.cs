namespace CrestApps.Core.Security;

/// <summary>
/// The document the YesSql and EntityCore <see cref="IKeyedHashKeyStore"/> implementations keep the key in.
/// </summary>
public sealed class KeyedHashKeyDocument
{
    /// <summary>
    /// Gets or sets the key, protected by data protection.
    /// </summary>
    public string ProtectedKey { get; set; }
}
