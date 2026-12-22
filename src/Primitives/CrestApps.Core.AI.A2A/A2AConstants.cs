namespace CrestApps.Core.AI.A2A;

/// <summary>
/// Provides functionality for A 2 A Constants.
/// </summary>
public static class A2AConstants
{
    public const string DataProtectionPurpose = "A2AClientConnection";

    /// <summary>
    /// The name of the named <see cref="HttpClient"/> used by A2A services.
    /// </summary>
    public const string HttpClientName = "CrestApps.A2A";

    /// <summary>
    /// The most bytes of a remote A2A host's answer the client reads into memory: an agent card or a reply that is not
    /// streamed. A larger answer fails the request.
    /// </summary>
    public const long MaxResponseContentBytes = 4 * 1024 * 1024;
}
