using Microsoft.AspNetCore.DataProtection;

namespace CrestApps.Core.Security;

/// <summary>
/// The default <see cref="ICredentialReader"/>. It reads the value stored with the record with Data Protection, so a
/// credential is only found where the record keeps it.
/// </summary>
public sealed class DataProtectionCredentialReader : ICredentialReader
{
    private readonly IDataProtectionProvider _dataProtectionProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="DataProtectionCredentialReader"/> class.
    /// </summary>
    /// <param name="dataProtectionProvider">The data protection provider the stored values were protected with.</param>
    public DataProtectionCredentialReader(IDataProtectionProvider dataProtectionProvider)
    {
        _dataProtectionProvider = dataProtectionProvider;
    }

    /// <inheritdoc />
    public ValueTask<string> ReadAsync(CredentialContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return ValueTask.FromResult(string.IsNullOrEmpty(context.StoredValue)
            ? null!
            : _dataProtectionProvider.CreateProtector(context.DataProtectionPurpose).Unprotect(context.StoredValue));
    }
}
