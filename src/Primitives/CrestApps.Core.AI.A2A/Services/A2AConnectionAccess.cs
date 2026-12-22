using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.A2A.Services;

/// <summary>
/// Decides whether a caller may use an A2A connection at all, before anything is asked of its remote agent: the
/// connection selection filter keeps a selected connection on it, and the tool registry fetches a connection's agent card
/// only on it, so a caller who may use none of its skills never makes the application call the remote host with the
/// connection's stored credentials.
/// </summary>
internal static class A2AConnectionAccess
{
    /// <summary>
    /// Determines whether the gate offers the caller the connection's rule. Every skill of the agent takes the
    /// connection's rule (an A2A connection has no override per skill), so the subject the agent list checks, named after
    /// the connection, decides for all of them.
    /// </summary>
    /// <param name="gate">The access gate.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the caller may use the connection.</returns>
    public static async ValueTask<bool> CanUseAsync(
        IAIToolAccessGate gate,
        A2AConnection connection,
        AIToolCaller caller,
        CancellationToken cancellationToken)
    {
        if (gate is null || connection is null || string.IsNullOrEmpty(connection.ItemId))
        {
            return false;
        }

        var subjectName = string.IsNullOrEmpty(connection.DisplayText)
            ? connection.ItemId
            : connection.DisplayText;

        return await gate.CanOfferAsync(connection.CreateAccessSubject(subjectName), caller, cancellationToken);
    }
}
