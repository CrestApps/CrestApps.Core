using System.Text.Json.Serialization;

namespace CrestApps.Core.AI.Copilot.Models;

/// <summary>
/// Metadata specific to Copilot orchestrator sessions.
/// Stored on <see cref="AI.Models.ChatInteraction"/> or <see cref="AI.Models.AIProfile"/>
/// via <c>.Put()</c> and read by the orchestration pipeline.
/// </summary>
public sealed class CopilotSessionMetadata
{
    /// <summary>
    /// The Copilot model to use (e.g., gpt-4o, claude-3.5-sonnet).
    /// </summary>
    public string CopilotModel { get; set; }

    /// <summary>
    /// Whether the Copilot session approves every permission request it makes (the CLI's <c>--allow-all</c>). The
    /// default is <see langword="false"/>: every request is denied, because no person is there to answer it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only an <see cref="AI.Models.AIProfile"/>, which an administrator configures, can turn it on. It is ignored on a
    /// <see cref="AI.Models.ChatInteraction"/>, whose user must not be able to widen what the session may do.
    /// </para>
    /// <para>
    /// It is stored as <c>AllowAllPermissions</c>. Earlier versions stored it as <c>IsAllowAll</c> and turned it on by
    /// default, so that value is not read: an administrator turns allow-all on again where it is wanted.
    /// </para>
    /// </remarks>
    [JsonPropertyName("AllowAllPermissions")]
    public bool IsAllowAll { get; set; }

    /// <summary>
    /// The GitHub username associated with the stored credential.
    /// Only populated on AIProfile entities (not ChatInteraction).
    /// </summary>
    public string GitHubUsername { get; set; }

    /// <summary>
    /// The encrypted access token for GitHub Copilot.
    /// Stored on AIProfile entities so sessions can reuse the credential
    /// without requiring the chatting user to be individually authenticated.
    /// </summary>
    public string ProtectedAccessToken { get; set; }

    /// <summary>
    /// The encrypted refresh token for GitHub Copilot.
    /// </summary>
    public string ProtectedRefreshToken { get; set; }

    /// <summary>
    /// When the access token expires.
    /// </summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>
    /// The reasoning effort level for the session.
    /// </summary>
    public CopilotReasoningEffort ReasoningEffort { get; set; }
}
