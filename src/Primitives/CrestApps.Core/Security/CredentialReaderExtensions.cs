using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Security;

/// <summary>
/// Provides extension methods for <see cref="ICredentialReader"/>.
/// </summary>
public static class CredentialReaderExtensions
{
#pragma warning disable CA2254 // The message template is intentionally caller-supplied.
    /// <summary>
    /// Reads a credential, or returns the stored value as it is when that value can't be decrypted, for example because it
    /// was stored unprotected. After any other failure there is no credential: the host meant to supply another value than
    /// the stored one. A failure is logged as a warning.
    /// </summary>
    /// <param name="credentialReader">The credential reader.</param>
    /// <param name="context">The credential to read.</param>
    /// <param name="logger">The logger used to record a failure.</param>
    /// <param name="errorMessage">The log message template used when the credential can't be read.</param>
    /// <param name="args">The arguments for the log message template.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The credential, the stored value when it can't be decrypted, or <see langword="null"/> when there is none.</returns>
    public static async ValueTask<string?> ReadOrStoredValueAsync(
        this ICredentialReader credentialReader,
        CredentialContext context,
        ILogger logger,
        string errorMessage,
        object?[] args,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentialReader);
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            return await credentialReader.ReadAsync(context, cancellationToken);
        }
        catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, errorMessage, args);

            return ex is CredentialDecryptionException
                ? context.StoredValue
                : null;
        }
    }

    /// <summary>
    /// Reads a credential, or returns <see langword="null"/> when it can't be read. A failure is logged as a warning.
    /// </summary>
    /// <param name="credentialReader">The credential reader.</param>
    /// <param name="context">The credential to read.</param>
    /// <param name="logger">The logger used to record a failure.</param>
    /// <param name="errorMessage">The log message template used when the credential can't be read.</param>
    /// <param name="args">The arguments for the log message template.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The credential, or <see langword="null"/> when there is none or it can't be read.</returns>
    public static async ValueTask<string?> ReadOrNullAsync(
        this ICredentialReader credentialReader,
        CredentialContext context,
        ILogger logger,
        string errorMessage,
        object?[] args,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentialReader);
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            return await credentialReader.ReadAsync(context, cancellationToken);
        }
        catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, errorMessage, args);

            return null;
        }
    }
#pragma warning restore CA2254

    /// <summary>
    /// Returns whether a record has a credential, stored with it or supplied by the host. One that can't be read counts,
    /// because it is set.
    /// </summary>
    /// <param name="credentialReader">The credential reader.</param>
    /// <param name="context">The credential to look for.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> when there is a credential; otherwise, <see langword="false"/>.</returns>
    public static async ValueTask<bool> HasCredentialAsync(
        this ICredentialReader credentialReader,
        CredentialContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentialReader);
        ArgumentNullException.ThrowIfNull(context);

        if (!string.IsNullOrWhiteSpace(context.StoredValue))
        {
            return true;
        }

        try
        {
            return !string.IsNullOrWhiteSpace(await credentialReader.ReadAsync(context, cancellationToken));
        }
        catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
        {
            return true;
        }
    }

    // A secret store that times out throws an OperationCanceledException too, although nobody cancelled.
    private static bool IsCancellation(Exception exception, CancellationToken cancellationToken)
        => exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
}
