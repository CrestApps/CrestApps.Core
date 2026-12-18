using CrestApps.Core.Security;

namespace CrestApps.Core.Tests.Support;

/// <summary>
/// An <see cref="ICredentialReader"/> that stands for a host with its own credentials, and records what it is asked for.
/// </summary>
internal sealed class RecordingCredentialReader : ICredentialReader
{
    /// <summary>
    /// The property the tests keep their references in.
    /// </summary>
    public const string ReferencePropertyName = "SecretReferences";

    private readonly Func<CredentialContext, string> _read;
    private readonly List<CredentialContext> _contexts = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="RecordingCredentialReader"/> class.
    /// </summary>
    /// <param name="read">Returns the credential for a context.</param>
    public RecordingCredentialReader(Func<CredentialContext, string> read)
    {
        _read = read;
    }

    /// <summary>
    /// Gets the credentials that were asked for, in order.
    /// </summary>
    public IReadOnlyList<CredentialContext> Contexts => _contexts;

    /// <inheritdoc />
    public ValueTask<string> ReadAsync(CredentialContext context, CancellationToken cancellationToken = default)
    {
        _contexts.Add(context);

        return ValueTask.FromResult(_read(context));
    }

    /// <inheritdoc />
    public bool IsReferenceProperty(string propertyName)
        => string.Equals(propertyName, ReferencePropertyName, StringComparison.OrdinalIgnoreCase);
}
